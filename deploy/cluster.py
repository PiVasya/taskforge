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
from urllib import error as urlerror, parse as urlparse, request as urlrequest
from urllib.parse import urlsplit

from config import effective, labels, load, load_images, node, require
from enforce import discover, execute
from edge_firewall import install as install_edge_firewall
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


def verify_registry_images(images):
    accept = ("application/vnd.oci.image.index.v1+json, application/vnd.oci.image.manifest.v1+json, "
              "application/vnd.docker.distribution.manifest.list.v2+json, "
              "application/vnd.docker.distribution.manifest.v2+json")
    for name, image in sorted(images.items()):
        reference = image.removeprefix("ghcr.io/")
        if "@" in reference:
            repository, digest = reference.split("@", 1)
            tag = digest
        else:
            repository, tag = reference.rsplit(":", 1)
        token_url = "https://ghcr.io/token?" + urlparse.urlencode({
            "service": "ghcr.io", "scope": "repository:" + repository + ":pull"})
        try:
            with registry_open(token_url) as response:
                token = json.load(response).get("token")
            require(isinstance(token, str) and token, "GHCR did not issue a pull token for " + name)
            request = urlrequest.Request(
                "https://ghcr.io/v2/" + repository + "/manifests/" + tag, method="HEAD",
                headers={"Authorization": "Bearer " + token, "Accept": accept})
            with registry_open(request) as response:
                require(response.status == 200, "GHCR returned HTTP " + str(response.status) + " for " + name)
        except urlerror.HTTPError as error:
            if error.code == 404:
                raise ValueError("Immutable GHCR image reference does not exist: " + name + " -> " + image) from error
            raise ValueError("GHCR image preflight failed for " + name + " with HTTP " + str(error.code)) from error
        except (urlerror.URLError, TimeoutError, OSError) as error:
            raise ValueError("Could not verify GHCR image " + name + ": " + str(error)) from error


def registry_open(request):
    last_error = None
    for attempt in range(3):
        try:
            return urlrequest.urlopen(request, timeout=20)
        except urlerror.HTTPError:
            raise
        except (urlerror.URLError, TimeoutError, OSError) as error:
            last_error = error
            if attempt < 2:
                time.sleep(attempt + 1)
    raise last_error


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
        # Mutable roles are managed through the Kubernetes API. Keeping them in
        # the kubelet config makes a restart restore stale bootstrap values.
        "node-label": [f"{k}={v}" for k, v in sorted(labels(c, n).items())
                       if k not in {"taskforge.io/full-api", "taskforge.io/compute", "taskforge.io/database"}],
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
    content = "\n".join(lines) + "\n"
    if target.is_file() and target.read_text(encoding="utf-8") == content:
        target.chmod(0o600)
        return False
    temporary = target.with_name(".config.yaml.tmp")
    temporary.write_text(content)
    temporary.chmod(0o600)
    os.replace(temporary, target)
    return True


def write_host_file(path, content, ownership_marker):
    path = Path(path)
    require(not path.is_symlink(), "Refusing to replace a symlink: " + str(path))
    if path.exists():
        require(path.is_file(), "Refusing to replace a non-file: " + str(path))
        existing = path.read_text(encoding="utf-8")
        require(ownership_marker in existing, "Refusing to replace unmanaged host configuration: " + str(path))
        if existing == content:
            return False
    fd, temporary = tempfile.mkstemp(prefix="." + path.name + ".", dir=str(path.parent))
    try:
        os.fchmod(fd, 0o644)
        with os.fdopen(fd, "w", encoding="utf-8") as stream:
            stream.write(content)
            stream.flush()
            os.fsync(stream.fileno())
        os.replace(temporary, path)
    finally:
        if os.path.exists(temporary):
            os.unlink(temporary)
    return True


def ensure_ufw_flannel(c, n):
    ufw = shutil.which("ufw")
    if not ufw:
        return
    status = subprocess.run([ufw, "status"], text=True, stdout=subprocess.PIPE,
                            stderr=subprocess.PIPE, check=False, timeout=30)
    if status.returncode or not status.stdout.startswith("Status: active"):
        return
    for peer in c["nodes"]:
        if peer["name"] == n["name"] or not peer.get("enabled", True):
            continue
        # `ufw status` prints peer rules in a different order than the CLI
        # arguments (and drops the optional comment), so match the actual
        # interface, UDP port, allow action, and peer address as tokens.
        expected = f'8472/udp on {c["vpnInterface"]}'
        present = any(expected in line and "ALLOW" in line and
                      any(peer["vpnAddress"] in token for token in line.split())
                      for line in status.stdout.splitlines())
        if present:
            continue
        run([ufw, "allow", "in", "on", c["vpnInterface"], "proto", "udp", "from", peer["vpnAddress"],
             "to", "any", "port", "8472", "comment", "TaskForge K3s Flannel"], timeout=30)
        status.stdout += f'\n{expected} ALLOW {peer["vpnAddress"]}'


def ensure_ufw_control_plane(c, n):
    if not n['roles']['controlPlane']:
        return
    ufw = shutil.which('ufw')
    if not ufw:
        return
    status = subprocess.run([ufw, 'status'], text=True, stdout=subprocess.PIPE,
                            stderr=subprocess.PIPE, check=False, timeout=30)
    if status.returncode or not status.stdout.startswith('Status: active'):
        return
    for peer in c['nodes']:
        if peer['name'] == n['name'] or not peer.get('enabled', True):
            continue
        ports = [6443] + ([2379, 2380] if peer['roles']['controlPlane'] else [])
        for port in ports:
            expected = f'{port}/tcp on {c["vpnInterface"]}'
            present = any(expected in line and 'ALLOW' in line and
                          peer['vpnAddress'] in line.split() and n['vpnAddress'] in line.split()
                          for line in status.stdout.splitlines())
            if present:
                continue
            run([ufw, 'allow', 'in', 'on', c['vpnInterface'], 'proto', 'tcp',
                 'from', peer['vpnAddress'], 'to', n['vpnAddress'], 'port', str(port),
                 'comment', 'TaskForge K3s control plane'], timeout=30)
            status.stdout += f'\n{n["vpnAddress"]} {expected} ALLOW {peer["vpnAddress"]}'


def ensure_firewalld_pod_mesh(c):
    firewall = shutil.which("firewall-cmd")
    if not firewall:
        return
    state = subprocess.run([firewall, "--state"], text=True, stdout=subprocess.PIPE,
                           stderr=subprocess.PIPE, check=False, timeout=30)
    if state.returncode or state.stdout.strip() != "running":
        return
    policies = run([firewall, "--get-policies"], capture=True, timeout=30).split()
    permanent = run([firewall, "--permanent", "--get-policies"], capture=True, timeout=30).split()
    policy = ("taskforge-k3s-db" if "taskforge-k3s-db" in policies or "taskforge-k3s-db" in permanent
              else "taskforge-k3s-pod-mesh")
    policy_needs_reload = False
    if policy not in permanent:
        run([firewall, "--permanent", "--new-policy=" + policy], timeout=30)
        zone = run([firewall, "--get-default-zone"], capture=True, timeout=30).strip()
        require(zone, "firewalld returned an empty default zone")
        run([firewall, "--permanent", "--policy=" + policy, "--add-ingress-zone=" + zone], timeout=30)
        run([firewall, "--permanent", "--policy=" + policy, "--add-egress-zone=" + zone], timeout=30)
        policy_needs_reload = True
    elif policy not in policies:
        policy_needs_reload = True
    rules = [(f'rule family="ipv4" source address="{c["podCIDR"]}" '
              f'destination address="{c["podCIDR"]}" accept')]
    # The per-Pod NetworkPolicy narrows these host firewall exceptions to the
    # node agent. Enumerate configured control-plane nodes without a size cap.
    for node in c["nodes"]:
        if node.get("enabled", True) and node["roles"]["controlPlane"]:
            for port in (2379, 6443):
                rules.append(f'rule family="ipv4" source address="{c["podCIDR"]}" '
                             f'destination address="{node["vpnAddress"]}/32" '
                             f'port port="{port}" protocol="tcp" accept')
    permanent_rules = run([firewall, "--permanent", "--policy=" + policy, "--list-rich-rules"],
                          capture=True, timeout=30).splitlines()
    for rule in rules:
        if rule not in permanent_rules:
            run([firewall, "--permanent", "--policy=" + policy, "--add-rich-rule=" + rule], timeout=30)
    if policy_needs_reload:
        run([firewall, "--reload"], timeout=30)
    runtime_rules = run([firewall, "--policy=" + policy, "--list-rich-rules"],
                        capture=True, timeout=30).splitlines()
    for rule in rules:
        if rule not in runtime_rules:
            run([firewall, "--policy=" + policy, "--add-rich-rule=" + rule], timeout=30)


def k3s_wireguard_dropin(vpn_interface):
    require(isinstance(vpn_interface, str) and vpn_interface and
            all(ch.isalnum() or ch in "_.-" for ch in vpn_interface), "Invalid WireGuard interface")
    vpn_unit = f"wg-quick@{vpn_interface}.service"
    return ("# Managed by TaskForge deploy/cluster.py\n"
            "[Unit]\n"
            f"Requires={vpn_unit}\n"
            f"After={vpn_unit}\n"
            f"PartOf={vpn_unit}\n")


def ensure_host_network(c, n):
    nft = shutil.which("nft")
    require(nft is not None, "nft is required to restrict K3s Flannel VXLAN")
    peers = sorted(x["vpnAddress"] for x in c["nodes"]
                   if x["name"] != n["name"] and x.get("enabled", True))
    require(peers, "K3s Flannel needs at least one enabled peer")
    peer_set = ", ".join(peers)
    guard = ("table inet taskforge_flannel_guard {\n"
             "  chain input {\n"
             "    type filter hook input priority -10; policy accept;\n"
             f'    iifname "{c["vpnInterface"]}" ip saddr {{ {peer_set} }} '
             f'ip daddr {n["vpnAddress"]} udp dport 8472 accept\n'
             "    udp dport 8472 drop\n"
             "  }\n"
             "}\n")
    unit = ("[Unit]\n"
            "Description=TaskForge VPN-only Flannel input guard\n"
            "Before=k3s.service k3s-agent.service\n"
            "\n[Service]\n"
            "Type=oneshot\n"
            "RemainAfterExit=yes\n"
            f"ExecStart={nft} -f /etc/taskforge-flannel-guard.nft\n"
            f"ExecStop=-{nft} delete table inet taskforge_flannel_guard\n"
            "\n[Install]\n"
            "WantedBy=multi-user.target\n")
    config_changed = write_host_file("/etc/taskforge-flannel-guard.nft", guard,
                                     "table inet taskforge_flannel_guard")
    unit_changed = write_host_file("/etc/systemd/system/taskforge-flannel-guard.service", unit,
                                   "Description=TaskForge VPN-only Flannel input guard")
    # wg-quick removes the underlay link on restart; embedded Flannel must rebuild
    # the remote pod routes, neighbors, and VXLAN FDB after the link returns.
    vpn_dropin = k3s_wireguard_dropin(c["vpnInterface"])
    systemd_changed = unit_changed
    systemd_root = Path("/etc/systemd/system")
    for service in ("k3s.service", "k3s-agent.service"):
        dropin_dir = systemd_root / (service + ".d")
        dropin_dir.mkdir(mode=0o755, parents=True, exist_ok=True)
        systemd_changed |= write_host_file(dropin_dir / "taskforge-wireguard.conf", vpn_dropin,
                                           "# Managed by TaskForge deploy/cluster.py")
    if systemd_changed:
        run(["systemctl", "daemon-reload"], timeout=30)
    service = "taskforge-flannel-guard.service"
    active = subprocess.run(["systemctl", "is-active", "--quiet", service], check=False).returncode == 0
    loaded = subprocess.run([nft, "list", "table", "inet", "taskforge_flannel_guard"],
                            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, check=False).returncode == 0
    if active and (config_changed or unit_changed or not loaded):
        run(["systemctl", "restart", service], timeout=30)
    elif not active:
        if loaded:
            subprocess.run([nft, "delete", "table", "inet", "taskforge_flannel_guard"],
                           stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, check=False, timeout=15)
        run(["systemctl", "enable", "--now", service], timeout=30)
    else:
        run(["systemctl", "enable", service], timeout=30)
    ensure_ufw_flannel(c, n)
    ensure_ufw_control_plane(c, n)
    ensure_firewalld_pod_mesh(c)
    install_edge_firewall(c, n)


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
        mutable = {"taskforge.io/full-api", "taskforge.io/compute", "taskforge.io/database"}
        changes = {k: v for k, v in desired.items() if actual.get(k) != v and (k not in mutable or k not in actual)}
        if changes:
            args = ["label", "node", n["name"], "--overwrite", *[f"{k}={v}" for k, v in sorted(changes.items())]]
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


def apply_migration_jobs(c, kube, desired):
    raw = (desired / "02-migrations.json.yaml").read_text(encoding="utf-8")
    jobs = [json.loads(document) for document in raw.split("\n---\n") if document.strip()]
    jobs = [x for x in jobs if x["kind"] == "Job" and x.get("metadata", {}).get("namespace") == c["namespace"]]
    pending = []
    for wanted in jobs:
        name = wanted["metadata"]["name"]
        current = kube.get("job", name, c["namespace"])
        if current is None:
            pending.append(wanted)
            continue
        current_metadata = current.get("metadata", {})
        current_labels = current_metadata.get("labels", {})
        expected_labels = wanted["metadata"].get("labels", {})
        require(all(current_labels.get(key) == value for key, value in expected_labels.items()),
                "Refusing to adopt a foreign migration Job: " + name)
        conditions = current.get("status", {}).get("conditions", [])
        failed = any(x.get("type") in ("Failed", "FailureTarget") and x.get("status") == "True"
                     for x in conditions)
        if failed:
            require(current_metadata.get("uid"), "Failed migration Job has no UID: " + name)
            kube.delete_exact({"apiVersion": current.get("apiVersion", "batch/v1"), "kind": "Job",
                               "resource": "jobs", "namespace": c["namespace"], "name": name,
                               "uid": current_metadata.get("uid")})
            deadline = time.monotonic() + 60
            while kube.get("job", name, c["namespace"]) is not None:
                require(time.monotonic() < deadline, "Failed migration Job did not delete: " + name)
                time.sleep(1)
            pending.append(wanted)
    if pending:
        payload = {"apiVersion": "v1", "kind": "List", "items": pending}
        kube.run("apply", "-f", "-", data=json.dumps(payload), timeout=300)


def wait_ready(c, kube, desired, *, workloads=True):
    inventory = json.loads((desired / "inventory.json").read_text())
    for job in [x for x in inventory["resources"] if x["kind"] == "Job"]:
        name = job["name"]
        deadline = time.monotonic() + 15 * 60
        while True:
            try:
                kube.run("-n", c["namespace"], "wait", "--for=condition=Complete", "job/" + name,
                         "--timeout=2s", timeout=5)
                break
            except ValueError:
                observed = json.loads(kube.run("-n", c["namespace"], "get", "job", name, "-o", "json"))
            conditions = observed.get("status", {}).get("conditions", [])
            failed = next((x for x in conditions
                           if x.get("type") in ("Failed", "FailureTarget") and x.get("status") == "True"), None)
            if failed:
                reason = failed.get("reason", "JobFailed")
                message = failed.get("message", "No failure details from the Job controller")
                raise ValueError(f'Kubernetes Job {name} failed ({reason}): {message}')
            complete = any(x.get("type") == "Complete" and x.get("status") == "True" for x in conditions)
            if complete:
                break
            if time.monotonic() >= deadline:
                raise ValueError(f'Kubernetes Job {name} did not complete within 15 minutes')
            time.sleep(1)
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


def reconcile_core_dns(c, kube):
    api_nodes = [n for n in effective(c)["nodes"] if n["roles"]["fullApi"]]
    replicas = len(api_nodes)
    require(replicas > 0, "CoreDNS needs at least one active full-API node")
    node_selector = {"kubernetes.io/os": "linux", "taskforge.io/full-api": "true"}
    current = json.loads(kube.run("-n", "kube-system", "get", "deployment", "coredns", "-o", "json"))
    spec = current.get("spec", {})
    template_spec = spec.get("template", {}).get("spec", {})
    existing_selector = template_spec.get("nodeSelector", {})
    topology_spread = copy.deepcopy(template_spec.get("topologySpreadConstraints", []))
    host_spread = {"labelSelector": {"matchLabels": {"k8s-app": "kube-dns"}}, "maxSkew": 1,
                   "minDomains": replicas, "topologyKey": "kubernetes.io/hostname",
                   "whenUnsatisfiable": "DoNotSchedule"}
    host_index = next((i for i, constraint in enumerate(topology_spread)
                       if constraint.get("topologyKey") == "kubernetes.io/hostname"), None)
    if host_index is None:
        topology_spread.append(host_spread)
    else:
        topology_spread[host_index] = host_spread
    if (spec.get("replicas") != replicas or
            any(existing_selector.get(k) != v for k, v in node_selector.items()) or
            template_spec.get("topologySpreadConstraints", []) != topology_spread):
        patch = {"spec": {"replicas": replicas,
                          "template": {"spec": {"nodeSelector": {**existing_selector, **node_selector},
                                                  "topologySpreadConstraints": topology_spread}}}}
        kube.run("-n", "kube-system", "patch", "deployment", "coredns", "--type=merge",
                 "--patch", json.dumps(patch, separators=(",", ":")))
    kube.run("-n", "kube-system", "rollout", "status", "deployment/coredns", "--timeout=3m", timeout=195)
    current = json.loads(kube.run("-n", "kube-system", "get", "deployment", "coredns", "-o", "json"))
    ready = current.get("status", {}).get("readyReplicas", 0)
    require(ready >= replicas, f"CoreDNS has {ready} Ready replicas; expected {replicas}")
    return {"replicas": replicas, "ready": ready}


def command_init(args):
    require(os.geteuid() == 0, "init-master must run as root")
    c = load(args.config)
    control = node(c, c["controlPlaneNode"])
    require(socket.gethostname() == control["name"], "Run init-master only on the configured control-plane host")
    local_vpn(c, control)
    images = None if args.host_only else load_images(args.images)
    for command in ("python3", "node", "kubectl", "helm", "openssl", "systemctl"):
        require(shutil.which(command) is not None, "Missing dependency: " + command)
    if images is not None:
        verify_registry_images(images)
    guard_host(c, control, "server")
    ensure_host_network(c, control)
    config_changed = write_k3s_config(c, control, "server")
    active = subprocess.run(["systemctl", "is-active", "--quiet", "k3s"], check=False).returncode == 0
    if not active:
        install_k3s(c, "server")
    elif config_changed:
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
    dns = reconcile_core_dns(c, kube)
    Secrets(c, kube, STATE).ensure_all()
    database_config = copy.deepcopy(c)
    database_config["kubeconfig"] = str(STATE / "kubeconfig")
    resolved_db = STATE / "database-config.json"
    resolved_db.write_text(json.dumps(database_config, indent=2) + "\n")
    resolved_db.chmod(0o600)
    run([sys.executable, str(HERE / "database" / "manage.py"), "ensure", str(resolved_db),
         str(STATE / "db-credentials.json")], timeout=3 * 60 * 60)
    with tempfile.TemporaryDirectory(prefix="taskforge-render-") as temporary:
        desired = render(effective(c), images, Path(temporary))
        kube.apply(desired / "01-infra.json.yaml")
        apply_migration_jobs(c, kube, desired)
        wait_ready(c, kube, desired, workloads=False)
        kube.apply(desired / "03-apis.json.yaml")
        kube.apply(desired / "04-web.json.yaml")
        wait_ready(c, kube, desired)
        result = execute(kube, c, objects(desired), apply_deletes=True)
    print("PASS: CoreDNS Ready replicas=" + str(dns["ready"]) + "; desired applied; deleted stale stateless roots=" + str(len(result["delete"])) +
          "; protected database/stateful objects=" + str(len(result["protected"])))


def command_join(args):
    require(os.geteuid() == 0, "join-node must run as root")
    c = load(args.config)
    n = node(c, socket.gethostname())
    require(n["name"] != c["controlPlaneNode"], "The bootstrap control-plane host must use init-master")
    local_vpn(c, n)
    mode = "server" if n["roles"]["controlPlane"] else "agent"
    service = "k3s" if mode == "server" else "k3s-agent"
    active = subprocess.run(["systemctl", "is-active", "--quiet", service], check=False).returncode == 0
    if mode == "server" and not active:
        # Check every local address before writing TaskForge identity or
        # firewall/config state. A legacy Docker listener may bind the public
        # interface rather than localhost or the VPN address.
        for port in (2379, 2380, 6443):
            listeners = run(["ss", "-H", "-ltn", f"sport = :{port}"], capture=True, timeout=10).strip()
            require(not listeners, f"TCP {port} is already listening on this host; inspect it before joining this control-plane")
    guard_host(c, n, mode)
    ensure_host_network(c, n)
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
    config_changed = write_k3s_config(c, n, mode)
    if not active:
        install_k3s(c, mode)
    elif config_changed:
        run(["systemctl", "restart", service], timeout=120)
    run(["systemctl", "is-active", "--quiet", service], timeout=30)
    deadline = time.monotonic() + 180
    last_issue = "Kubernetes has not registered the node yet"
    while True:
        try:
            raw = run(["ssh", "-o", "BatchMode=yes", "-o", "ConnectTimeout=10", "-p",
                       str(args.coordinator_port), coordinator, "sudo", "-n", "k3s", "kubectl",
                       "get", "node", n["name"], "-o", "json"], capture=True, timeout=30)
            current = json.loads(raw)
            conditions = current.get("status", {}).get("conditions", [])
            ready = any(item.get("type") == "Ready" and item.get("status") == "True" for item in conditions)
            has_expected_ip = any(item.get("type") == "InternalIP" and item.get("address") == n["vpnAddress"]
                                  for item in current.get("status", {}).get("addresses", []))
            node_labels = current.get("metadata", {}).get("labels", {})
            roles_ready = (mode != "server" or
                           node_labels.get("node-role.kubernetes.io/control-plane") == "true" and
                           node_labels.get("node-role.kubernetes.io/etcd") == "true")
            if ready and has_expected_ip and roles_ready:
                # Set initial roles only once; subsequent role changes belong to
                # cluster management and must survive joining or restarting.
                initial = {k: v for k, v in labels(c, n).items()
                           if k in {"taskforge.io/full-api", "taskforge.io/compute", "taskforge.io/database"} and k not in node_labels}
                if initial:
                    run(["ssh", "-o", "BatchMode=yes", "-o", "ConnectTimeout=10", "-p",
                         str(args.coordinator_port), coordinator, "sudo", "-n", "k3s", "kubectl", "label",
                         "node", n["name"], *[f"{k}={v}" for k, v in sorted(initial.items())]], timeout=30)
                role = "embedded-etcd control-plane server" if mode == "server" else "agent"
                print("PASS: K3s " + role + " joined and the Kubernetes Node is Ready. "
                      "No TaskForge workload was applied by this node.")
                return
            if not ready:
                last_issue = "Kubernetes Node is not Ready"
            elif not has_expected_ip:
                last_issue = "Kubernetes Node has no expected VPN InternalIP"
            else:
                last_issue = "control-plane/etcd role labels are missing"
        except (ValueError, json.JSONDecodeError) as error:
            last_issue = str(error)[:300]
        if time.monotonic() >= deadline:
            role = "control-plane/etcd" if mode == "server" else "agent"
            raise ValueError(f"K3s {role} service is active, but {n['name']} did not join Ready within 180 seconds: {last_issue}")
        time.sleep(2)


def command_host_network(args):
    require(os.geteuid() == 0, "host-network must run as root")
    c = load(args.config)
    n = node(c, socket.gethostname())
    local_vpn(c, n)
    mode = "server" if n["roles"]["controlPlane"] else "agent"
    marker = identity_path()
    require(marker.is_file(), "TaskForge K3s identity is missing; use init-master or join-node first")
    private(marker)
    identity = json.loads(marker.read_text())
    require(identity.get("clusterId") == c["clusterId"] and identity.get("node") == n["name"] and
            identity.get("mode") == mode, "This host belongs to another TaskForge K3s installation")
    ensure_host_network(c, n)
    print("PASS: TaskForge Flannel guard and host firewall rules reconciled for " + n["name"])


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
    for name, handler in (("init", command_init), ("join", command_join), ("host-network", command_host_network),
                          ("render", command_render), ("audit", command_audit)):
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
        if isinstance(error, ValueError):
            detail = str(error)
        elif isinstance(error, KeyError):
            detail = "missing field " + repr(error.args[0])
        else:
            detail = type(error).__name__
        print("BLOCKED: " + detail, file=sys.stderr)
        return 2


if __name__ == "__main__":
    raise SystemExit(main())
