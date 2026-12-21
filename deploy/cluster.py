#!/usr/bin/env python3
"""Two-entrypoint TaskForge installer: bootstrap embedded etcd or join a node."""
from __future__ import annotations

import argparse
import copy
import hashlib
import json
import os
import shutil
import socket
import subprocess
import sys
import tempfile
import time
from pathlib import Path
from urllib.parse import urlsplit

from config import effective, labels, load, load_images, node, require
from enforce import discover, execute
from kube import Kube
from secrets import Secrets, private, write_private

HERE = Path(__file__).resolve().parent
STATE = Path(os.environ.get("TASKFORGE_STATE_DIR", "/var/lib/taskforge"))
K3S_ROOT = Path("/etc/rancher/k3s")
K3S_DATA = Path("/var/lib/rancher/k3s")


def run(command, *, env=None, timeout=120, capture=False):
    try:
        result = subprocess.run(command, env=env, text=True, stdout=subprocess.PIPE if capture else None,
                                stderr=subprocess.PIPE if capture else None, timeout=timeout)
    except (OSError, subprocess.TimeoutExpired) as error:
        raise ValueError("Host command failed: " + command[0]) from error
    if result.returncode:
        detail = (result.stderr or "").strip() if capture else ""
        raise ValueError("Host command failed: " + command[0] + (": " + detail if detail else ""))
    return result.stdout if capture else ""


def local_vpn(c, n):
    raw = run(["ip", "-j", "address", "show", "dev", c["vpnInterface"]], capture=True, timeout=10)
    addresses = json.loads(raw)
    require(any(a.get("local") == n["vpnAddress"] for link in addresses for a in link.get("addr_info", [])),
            "WireGuard interface/address does not match this node; finish mesh enrollment first")


def installer(c):
    require(shutil.which("curl") is not None, "curl is required")
    temporary = Path(tempfile.mkdtemp(prefix="taskforge-k3s-installer-"))
    script = temporary / "install.sh"
    try:
        run(["curl", "--fail", "--location", "--silent", "--show-error", "--max-time", "60",
             "https://get.k3s.io", "--output", str(script)], timeout=90)
        digest = hashlib.sha256(script.read_bytes()).hexdigest()
        require(digest == c["k3sInstallScriptSha256"], "K3s install script SHA-256 differs from reviewed configuration")
        return temporary, script
    except Exception:
        shutil.rmtree(temporary, ignore_errors=True)
        raise


def install_k3s(c, mode):
    temporary, script = installer(c)
    try:
        env = {**os.environ, "INSTALL_K3S_VERSION": c["k3sVersion"], "INSTALL_K3S_EXEC": mode}
        run(["sh", str(script)], env=env, timeout=900)
    finally:
        shutil.rmtree(temporary, ignore_errors=True)


def identity_path():
    return STATE / "cluster-identity.json"


def guard_host(c, n, mode):
    marker = identity_path()
    existing = K3S_ROOT.exists() or K3S_DATA.exists() or Path("/etc/systemd/system/k3s.service").exists() or Path(
        "/etc/systemd/system/k3s-agent.service").exists()
    if marker.exists():
        private(marker)
        value = json.loads(marker.read_text())
        require(value.get("clusterId") == c["clusterId"] and value.get("node") == n["name"] and value.get("mode") == mode,
                "This host belongs to another TaskForge installation")
    else:
        require(not existing, "Existing K3s state without matching TaskForge identity; refusing adoption, merge or uninstall")
        write_private(marker, {"clusterId": c["clusterId"], "node": n["name"], "mode": mode})


def write_k3s_config(c, n, mode):
    K3S_ROOT.mkdir(mode=0o700, parents=True, exist_ok=True)
    token = STATE / "k3s-token"
    if mode == "server" and not token.exists():
        write_private(token, os.urandom(32).hex() + "\n")
    private(token)
    values = {
        "node-name": n["name"], "node-ip": n["vpnAddress"], "flannel-iface": c["vpnInterface"],
        "flannel-backend": "vxlan", "token-file": str(token), "write-kubeconfig-mode": "0600",
        "node-label": [f"{k}={v}" for k, v in sorted(labels(c, n).items())],
    }
    if mode == "server":
        values.update({"bind-address": n["vpnAddress"], "advertise-address": n["vpnAddress"],
                       "cluster-cidr": c["podCIDR"], "service-cidr": c["serviceCIDR"],
                       "cluster-dns": c["clusterDNS"], "cluster-domain": c["clusterDomain"],
                       "secrets-encryption": True, "disable": ["traefik", "servicelb", "metrics-server"],
                       "tls-san": sorted({urlsplit(c["apiEndpoint"]).hostname,
                                          *[x["vpnAddress"] for x in c["nodes"] if x["roles"]["controlPlane"]]})})
        if n["name"] == c["controlPlaneNode"]:
            values["cluster-init"] = True
        else:
            values["server"] = c["apiEndpoint"]
    else:
        values["server"] = c["apiEndpoint"]
    lines = []
    for key, value in values.items():
        if isinstance(value, bool):
            lines.append(f"{key}: {'true' if value else 'false'}")
        elif isinstance(value, list):
            lines.append(key + ":")
            lines.extend("  - " + json.dumps(str(v)) for v in value)
        else:
            lines.append(f"{key}: {json.dumps(str(value))}")
    target = K3S_ROOT / "config.yaml"
    temporary = target.with_name(".config.yaml.tmp")
    temporary.write_text("\n".join(lines) + "\n")
    temporary.chmod(0o600)
    os.replace(temporary, target)


def setup_kubeconfig(c):
    source = K3S_ROOT / "k3s.yaml"
    require(source.is_file(), "K3s kubeconfig was not created")
    target = STATE / "kubeconfig"
    if not target.exists():
        write_private(target, source.read_text())
    private(target)
    kube = Kube(c, target)
    cluster = kube.run("config", "view", "--minify", "-o", "jsonpath={.contexts[0].context.cluster}").strip()
    kube.run("config", "set-cluster", cluster, "--server=" + c["apiEndpoint"])
    return kube


def ensure_namespace(c, kube, namespace):
    current = kube.get("namespace", namespace)
    if current:
        require(current["metadata"].get("annotations", {}).get("taskforge.io/cluster-id") == c["clusterId"],
                "Refusing to adopt existing namespace " + namespace)
        return
    kube.create({"apiVersion": "v1", "kind": "Namespace", "metadata": {"name": namespace,
        "labels": {"taskforge.io/member": "true", "taskforge.io/cluster-id": c["clusterId"],
                   "app.kubernetes.io/part-of": "taskforge"},
        "annotations": {"taskforge.io/cluster-id": c["clusterId"]}}})


def reconcile_node_labels(c, kube):
    live = json.loads(kube.run("get", "nodes", "-o", "json"))["items"]
    by_name = {n["metadata"]["name"]: n for n in live}
    require(set(by_name) <= {n["name"] for n in c["nodes"]}, "Unexpected Kubernetes Node outside reviewed inventory")
    for n in c["nodes"]:
        current = by_name.get(n["name"])
        if not current:
            continue
        desired = labels(c, n)
        actual = current["metadata"].get("labels", {})
        if any(actual.get(k) != v for k, v in desired.items()):
            args = ["label", "node", n["name"], "--overwrite", *[f"{k}={v}" for k, v in sorted(desired.items())]]
            kube.run(*args)


def require_ready_control_planes(c, kube):
    live = json.loads(kube.run("get", "nodes", "-o", "json"))["items"]
    by_name = {n["metadata"]["name"]: n for n in live}
    for n in c["nodes"]:
        if not n["roles"]["controlPlane"]:
            continue
        current = by_name.get(n["name"])
        require(current is not None, "Control-plane node has not joined: " + n["name"])
        node_labels = current["metadata"].get("labels", {})
        require(node_labels.get("node-role.kubernetes.io/control-plane") == "true" and
                node_labels.get("node-role.kubernetes.io/etcd") == "true",
                "Node is not an embedded-etcd K3s server: " + n["name"])
        conditions = current.get("status", {}).get("conditions", [])
        require(any(x.get("type") == "Ready" and x.get("status") == "True" for x in conditions),
                "Control-plane node is not Ready: " + n["name"])


def render(c, images, output):
    output = Path(output)
    require(not output.exists() or not any(output.iterdir()), "Render output directory must be empty")
    output.mkdir(parents=True, exist_ok=True)
    resolved = output / "cluster.resolved.json"
    resolved.write_text(json.dumps(c, indent=2) + "\n")
    image_path = output / "images.json"
    image_path.write_text(json.dumps(images, indent=2) + "\n")
    desired = output / "desired"
    desired.mkdir()
    run(["node", str(HERE / "render.mjs"), str(resolved), str(image_path), str(desired)], timeout=120)
    return desired


def objects(desired):
    return json.loads((desired / "inventory.json").read_text())["resources"]


def wait_ready(c, kube, desired, *, workloads=True):
    inventory = json.loads((desired / "inventory.json").read_text())
    for job in [x for x in inventory["resources"] if x["kind"] == "Job"]:
        kube.run("-n", c["namespace"], "wait", "--for=condition=Complete", "job/" + job["name"],
                 "--timeout=15m", timeout=960)
    if workloads:
        for item in inventory["resources"]:
            if item["kind"] in ("Deployment", "DaemonSet") and item.get("namespace") == c["namespace"]:
                kube.run("-n", c["namespace"], "rollout", "status", item["kind"].lower() + "/" + item["name"],
                         "--timeout=10m", timeout=660)


def audit_system(kube):
    allow = json.loads((HERE / "system" / "allowlist.json").read_text())
    observed = discover(kube, "kube-system")
    unexpected = []
    for item in observed:
        kind, name = item["kind"], item["name"]
        if kind in ("Pod", "ReplicaSet", "EndpointSlice", "Endpoints", "Event", "Lease", "Secret"):
            continue
        allowed = allow.get(kind, [])
        if name not in allowed:
            unexpected.append({"kind": kind, "name": name, "uid": item.get("uid")})
    require(not unexpected, "Unexpected kube-system root resources: " +
            ", ".join(x["kind"] + "/" + x["name"] for x in unexpected[:20]))
    roots = {(x["kind"], x["name"]) for x in observed}
    for kind, name in (("Deployment", "coredns"), ("Service", "kube-dns")):
        require((kind, name) in roots, "Missing minimal K3s component " + kind + "/" + name)
    return unexpected


def await_system(kube):
    deadline = time.monotonic() + 180
    while True:
        try:
            audit_system(kube)
            return
        except ValueError:
            # API discovery and the minimal K3s manifests can converge after the
            # API starts responding. The same allowlist remains mandatory.
            if time.monotonic() >= deadline:
                raise
            time.sleep(3)


def command_init(args):
    require(os.geteuid() == 0, "init-master must run as root")
    c = load(args.config)
    control = node(c, c["controlPlaneNode"])
    require(socket.gethostname() == control["name"], "Run init-master only on the configured control-plane host")
    local_vpn(c, control)
    images = None if args.host_only else load_images(args.images)
    for command in ("python3", "node", "kubectl", "helm", "openssl", "systemctl"):
        require(shutil.which(command) is not None, "Missing dependency: " + command)
    guard_host(c, control, "server")
    write_k3s_config(c, control, "server")
    if subprocess.run(["systemctl", "is-active", "--quiet", "k3s"], check=False).returncode != 0:
        install_k3s(c, "server")
    else:
        run(["systemctl", "restart", "k3s"], timeout=120)
    kube = setup_kubeconfig(c)
    deadline = time.monotonic() + 180
    while True:
        try:
            kube.run("get", "namespace", "kube-system", "-o", "name", timeout=15)
            break
        except ValueError:
            if time.monotonic() >= deadline:
                raise
            time.sleep(2)
    ensure_namespace(c, kube, c["namespace"])
    ensure_namespace(c, kube, c["dbNamespace"])
    reconcile_node_labels(c, kube)
    await_system(kube)
    if args.host_only:
        print("PASS: embedded-etcd bootstrap server is ready. Join the other control-plane servers and agents, then rerun without --host-only.")
        return
    require_ready_control_planes(c, kube)
    Secrets(c, kube, STATE).ensure_all()
    database_config = copy.deepcopy(c)
    database_config["kubeconfig"] = str(STATE / "kubeconfig")
    resolved_db = STATE / "database-config.json"
    resolved_db.write_text(json.dumps(database_config, indent=2) + "\n")
    resolved_db.chmod(0o600)
    run([sys.executable, str(HERE / "database" / "manage.py"), "ensure", str(resolved_db),
         str(STATE / "db-credentials.json")], timeout=3600)
    with tempfile.TemporaryDirectory(prefix="taskforge-render-") as temporary:
        desired = render(effective(c), images, Path(temporary))
        kube.apply(desired / "01-infra.json.yaml")
        kube.apply(desired / "02-migrations.json.yaml")
        wait_ready(c, kube, desired, workloads=False)
        kube.apply(desired / "03-apis.json.yaml")
        kube.apply(desired / "04-web.json.yaml")
        wait_ready(c, kube, desired)
        result = execute(kube, c, objects(desired), apply_deletes=True)
    print("PASS: desired applied; deleted stale stateless roots=" + str(len(result["delete"])) +
          "; protected database/stateful objects=" + str(len(result["protected"])))


def command_join(args):
    require(os.geteuid() == 0, "join-node must run as root")
    c = load(args.config)
    n = node(c, socket.gethostname())
    require(n["name"] != c["controlPlaneNode"], "The bootstrap control-plane host must use init-master")
    local_vpn(c, n)
    mode = "server" if n["roles"]["controlPlane"] else "agent"
    guard_host(c, n, mode)
    coordinator = args.coordinator or c["controlPlaneNode"] + "@" + c["controlPlaneNode"]
    if "@" not in coordinator:
        coordinator = args.ssh_user + "@" + next(x["vpnAddress"] for x in c["nodes"] if x["name"] == c["controlPlaneNode"])
    token = run(["ssh", "-o", "BatchMode=yes", "-o", "ConnectTimeout=10", "-p", str(args.coordinator_port),
                 coordinator, "sudo", "-n", "cat", "/var/lib/rancher/k3s/server/token"], capture=True, timeout=45).strip()
    require(token.startswith("K10") and "\n" not in token and len(token) < 4096, "Coordinator returned an invalid K3s token")
    token_path = STATE / "k3s-token"
    if token_path.exists():
        private(token_path)
        require(token_path.read_text().strip() == token, "Existing K3s token differs; refusing cluster merge")
    else:
        write_private(token_path, token + "\n")
    write_k3s_config(c, n, mode)
    service = "k3s" if mode == "server" else "k3s-agent"
    if subprocess.run(["systemctl", "is-active", "--quiet", service], check=False).returncode != 0:
        install_k3s(c, mode)
    else:
        run(["systemctl", "restart", service], timeout=120)
    run(["systemctl", "is-active", "--quiet", service], timeout=30)
    role = "embedded-etcd control-plane server" if mode == "server" else "agent"
    print("PASS: K3s " + role + " is active. No TaskForge workload was applied by this node.")


def command_render(args):
    c = effective(load(args.config))
    images = load_images(args.images)
    desired = render(c, images, Path(args.output))
    print("Rendered " + str(len(objects(desired))) + " approved resources")


def command_audit(args):
    c = load(args.config)
    kube = Kube(c, args.kubeconfig)
    desired_path = Path(args.inventory)
    desired = json.loads(desired_path.read_text())["resources"]
    result = execute(kube, c, desired, apply_deletes=False)
    print(json.dumps(result, indent=2, sort_keys=True))


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest="command", required=True)
    for name, handler in (("init", command_init), ("join", command_join), ("render", command_render), ("audit", command_audit)):
        p = sub.add_parser(name)
        p.set_defaults(handler=handler)
        p.add_argument("--config", default=str(HERE / "cluster.json"))
        if name in ("init", "render"):
            p.add_argument("--images", default=str(HERE / "images.json"))
        if name == "init":
            p.add_argument("--host-only", action="store_true",
                           help="Fresh bootstrap only: install minimal K3s/namespaces, no TaskForge/pgEdge apply")
        if name == "join":
            p.add_argument("--coordinator"); p.add_argument("--coordinator-port", type=int, default=22)
            p.add_argument("--ssh-user", default="root")
        if name == "render": p.add_argument("--output", required=True)
        if name == "audit":
            p.add_argument("--kubeconfig", default=str(STATE / "kubeconfig")); p.add_argument("--inventory", required=True)
    args = parser.parse_args(argv)
    try:
        args.handler(args)
        return 0
    except (ValueError, KeyError, OSError, subprocess.CalledProcessError, subprocess.TimeoutExpired, json.JSONDecodeError) as error:
        print("BLOCKED: " + (str(error) if isinstance(error, ValueError) else type(error).__name__), file=sys.stderr)
        return 2


if __name__ == "__main__":
    raise SystemExit(main())
