#!/usr/bin/env python3
"""Prepare the existing K3s cluster for the reviewed node-agent rollout.

Default is read-only. --apply creates only the node-agent prerequisites and
extends the existing updater role after verifying ownership and existing rules.
"""
from __future__ import annotations

import argparse
import json
from pathlib import Path
import re
import shlex
import subprocess
import sys
import tempfile

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent

COORDINATOR = r'''
import base64, json, os, re, secrets, stat, subprocess, sys
from pathlib import Path
x=json.load(sys.stdin)
identity=Path('/var/lib/taskforge/cluster-identity.json')
assert identity.is_file() and not identity.is_symlink(), 'coordinator identity missing'
y=json.loads(identity.read_text())
assert y.get('clusterId')==x['clusterId'] and y.get('node')==x['coordinatorNode'], 'coordinator identity mismatch'
assert re.fullmatch(r'[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?',x['namespace']), 'invalid namespace'
p=Path('/var/lib/taskforge/host-node-metrics-credentials.json')
command=['/usr/local/bin/k3s','kubectl','-n',x['namespace']]
result=subprocess.run(command+['get','secret','taskforge-host-node-metrics','-o','json','--ignore-not-found'],capture_output=True,text=True,timeout=20)
assert result.returncode==0, 'cannot check metrics secret'
old=json.loads(result.stdout) if result.stdout.strip() else None
if not p.exists() and not p.is_symlink():
 assert old is None, 'restore the original metrics credential'
 fd=os.open(str(p),os.O_CREAT|os.O_EXCL|os.O_WRONLY|os.O_NOFOLLOW,0o600)
 os.fchmod(fd,0o600)
 with os.fdopen(fd,'w') as f:
  json.dump({'password':secrets.token_hex(32)},f);f.write('\n');f.flush();os.fsync(f.fileno())
assert not p.is_symlink() and p.is_file(), 'invalid credential file'
st=p.stat(); assert st.st_uid==0 and stat.S_IMODE(st.st_mode)==0o600, 'unsafe credential file'
value=json.loads(p.read_text());assert set(value)=={'password'} and re.fullmatch(r'[a-f0-9]{64}',value['password']), 'invalid credential'
encoded=base64.b64encode(value['password'].encode()).decode()
if old:
 assert old.get('metadata',{}).get('annotations',{}).get('taskforge.io/cluster-id')==x['clusterId'] and old.get('data',{}).get('token')==encoded, 'metrics secret differs; rotation refused'
else:
 secret={'apiVersion':'v1','kind':'Secret','type':'Opaque','metadata':{'name':'taskforge-host-node-metrics','namespace':x['namespace'],'annotations':{'taskforge.io/cluster-id':x['clusterId'],'taskforge.io/reviewed':'true'}},'data':{'token':encoded}}
 result=subprocess.run(command+['create','-f','-'],input=json.dumps(secret),capture_output=True,text=True,timeout=20)
 assert result.returncode==0, 'cannot create metrics secret'
print(json.dumps(value))
'''


def run(command, *, data=None, timeout=40):
    p = subprocess.run(command, input=data, text=True, capture_output=True, timeout=timeout)
    if p.returncode:
        raise ValueError(f"command failed ({p.returncode}): {p.stderr.strip()[:400]}")
    return p.stdout


def ssh(host, args, data=None):
    command = " ".join(shlex.quote(x) for x in args)
    return run(["ssh", "-o", "BatchMode=yes", "-o", "ConnectTimeout=10", "--", host, command], data=data)


def kubectl(host, args, data=None):
    return ssh(host, ["sudo", "-n", "k3s", "kubectl", *args], data)


def canonical(value):
    return json.dumps(value, sort_keys=True, separators=(",", ":"))


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--config", default=str(HERE / "cluster.json"))
    p.add_argument("--coordinator", required=True, help="SSH alias of the configured coordinator")
    p.add_argument("--control", required=True, help="SSH alias of a healthy K3s server")
    p.add_argument("--apply", action="store_true", help="apply the reviewed prerequisites")
    args = p.parse_args()
    for value in (args.coordinator, args.control):
        if not re.fullmatch(r"[A-Za-z0-9_][A-Za-z0-9_.@:-]*", value):
            raise ValueError("invalid SSH target")
    with tempfile.TemporaryDirectory(prefix="taskforge-agent-bootstrap-") as temp:
        run([sys.executable, str(HERE / "cluster.py"), "render", "--config", args.config,
             "--images", str(HERE / "images.example.json"), "--output", temp], timeout=120)
        resolved = json.loads((Path(temp) / "cluster.resolved.json").read_text())
        ns, cluster, cluster_id = resolved["namespace"], resolved["clusterName"], resolved["clusterId"]
        parts = (Path(temp) / "desired" / "01-infra.json.yaml").read_text().split("\n---\n")
        docs = [json.loads(part) for part in parts if part.strip()]
        expected = {
            ("ServiceAccount", "taskforge-node-agent"),
            ("Role", "taskforge-node-agent-etcd"),
            ("RoleBinding", "taskforge-node-agent-etcd"),
            ("ClusterRole", "taskforge-node-agent-nodes"),
            ("ClusterRoleBinding", "taskforge-node-agent-nodes"),
            ("Lease", "taskforge-etcd-operation"),
            ("NetworkPolicy", "node-exporter-isolation"),
            ("Role", f"{ns}-cluster-updater"),
            ("ClusterRole", f"{ns}-updater-nodes"),
            ("ClusterRoleBinding", f"{ns}-updater-nodes"),
        }
        selected = [d for d in docs if (d.get("kind"), d.get("metadata", {}).get("name")) in expected]
        if {(d["kind"], d["metadata"]["name"]) for d in selected} != expected:
            raise ValueError("rendered prerequisite inventory is incomplete")
        if kubectl(args.control, ["get", "--raw=/readyz"]).strip() != "ok":
            raise ValueError("K3s API is not ready")
        operations = []
        for obj in selected:
            kind, meta = obj["kind"], obj["metadata"]
            name = meta["name"]
            scope = [] if kind.startswith("Cluster") else ["-n", ns]
            output = kubectl(args.control, [*scope, "get", kind.lower(), name, "--ignore-not-found", "-o", "json"])
            if not output.strip():
                operations.append(("create", obj, None))
                continue
            old = json.loads(output)
            if old.get("metadata", {}).get("labels", {}).get("taskforge.io/cluster") != cluster:
                raise ValueError(f"existing {kind}/{name} is not owned by this cluster")
            version = old["metadata"].get("resourceVersion")
            if not version:
                raise ValueError(f"existing {kind}/{name} has no resource version")
            if (kind == "Role" and name in (f"{ns}-cluster-updater", "taskforge-node-agent-etcd")) or (kind == "ClusterRole" and name == f"{ns}-updater-nodes"):
                desired_rules = {canonical(x) for x in obj.get("rules", [])}
                if not {canonical(x) for x in old.get("rules", [])}.issubset(desired_rules):
                    raise ValueError(f"{kind}/{name} has unexpected rules; refusing to overwrite")
                if canonical(old.get("rules", [])) == canonical(obj["rules"]):
                    operations.append(("keep", obj, None))
                else:
                    operations.append(("patch", obj, {"metadata":{"resourceVersion":version},"rules":obj["rules"]}))
            elif kind == "NetworkPolicy":
                old_spec, new_spec = dict(old.get("spec", {})), dict(obj["spec"])
                old_egress, new_egress = old_spec.pop("egress", []), new_spec.pop("egress", [])
                if canonical(old_spec) != canonical(new_spec) or not {canonical(x) for x in old_egress}.issubset({canonical(x) for x in new_egress}):
                    raise ValueError("node-agent network policy differs; refusing to overwrite")
                if canonical(old_egress) == canonical(new_egress):
                    operations.append(("keep", obj, None))
                else:
                    operations.append(("patch", obj, {"metadata":{"resourceVersion":version},"spec":{"egress":obj["spec"]["egress"]}}))
            elif kind == "Lease":
                operations.append(("keep", obj, None))
            else:
                fields = {"Role": ("rules",), "ClusterRole": ("rules",), "RoleBinding": ("roleRef", "subjects"),
                          "ClusterRoleBinding": ("roleRef", "subjects"), "ServiceAccount": ("automountServiceAccountToken",)}[kind]
                if any(canonical(old.get(field)) != canonical(obj.get(field)) for field in fields):
                    raise ValueError(f"existing {kind}/{name} differs; refusing to overwrite")
                operations.append(("keep", obj, None))
        print(f"Prerequisites for {cluster}: " + ", ".join(f"{op} {obj['kind']}/{obj['metadata']['name']}" for op,obj,_ in operations))
        if not args.apply:
            print("Read-only preflight; no resources changed.")
            return
        # Reuse the root-only coordinator credential provisioning. Capture its
        # output internally; the bearer token is never printed or passed as an argument.
        payload = json.dumps({"clusterId":cluster_id,"coordinatorNode":resolved["controlPlaneNode"],"namespace":ns})
        raw = ssh(args.coordinator, ["sudo", "-n", "python3", "-c", COORDINATOR], payload)
        credential = json.loads(raw)
        if set(credential) != {"password"} or not re.fullmatch(r"[a-f0-9]{64}", credential["password"]):
            raise ValueError("coordinator returned an invalid credential")
        del credential, raw
        for op, obj, patch in operations:
            if op == "keep":
                continue
            kind, name = obj["kind"], obj["metadata"]["name"]
            scope = [] if kind.startswith("Cluster") else ["-n", ns]
            if op == "create":
                kubectl(args.control, ["create", "-f", "-"], json.dumps(obj))
            else:
                kubectl(args.control, [*scope, "patch", kind.lower(), name, "--type=merge", "-p", json.dumps(patch)])
            print(f"{op}: {kind}/{name}")
        print("Node-agent prerequisites are prepared; no workload was restarted.")


if __name__ == "__main__":
    try:
        main()
    except (ValueError, KeyError, OSError, json.JSONDecodeError, subprocess.SubprocessError) as exc:
        print(f"Node-agent bootstrap stopped: {exc}", file=sys.stderr)
        sys.exit(1)
