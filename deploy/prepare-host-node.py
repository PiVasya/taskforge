#!/usr/bin/env python3
"""Stage the independent host-node unit and metrics credential without stopping K3s."""
from __future__ import annotations

import argparse
import json
import re
import shlex
import subprocess
import sys
from pathlib import Path

from config import load, require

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


REMOTE = r'''
import json, os, re, socket, stat, sys
from pathlib import Path
x=json.load(sys.stdin)
assert os.geteuid()==0 and socket.gethostname()==x["name"], "host identity mismatch"
identity=Path("/var/lib/taskforge/cluster-identity.json")
assert identity.is_file() and not identity.is_symlink(), "node identity missing"
y=json.loads(identity.read_text())
assert y.get("clusterId")==x["clusterId"] and y.get("node")==x["name"] and y.get("mode")=="server", "cluster identity mismatch"
assert re.fullmatch(r"[a-f0-9]{64}",x["token"]), "invalid credential"
assert Path("/etc/rancher/k3s/config.yaml").is_file(), "K3s server configuration missing"
assert Path("/var/lib/taskforge/k3s-token").is_file(), "K3s token missing"

def create_or_match(path, content, mode):
 p=Path(path); p.parent.mkdir(parents=True,exist_ok=True)
 if p.exists() or p.is_symlink():
  assert not p.is_symlink() and p.is_file() and p.read_text()==content, "existing file differs: "+str(p)
  info=p.stat(); assert info.st_uid==0 and stat.S_IMODE(info.st_mode)==mode, "unsafe file permissions: "+str(p)
  return
 fd=os.open(str(p),os.O_CREAT|os.O_EXCL|os.O_WRONLY|os.O_NOFOLLOW,mode)
 os.fchmod(fd,mode)
 with os.fdopen(fd,"w") as f:
  f.write(content);f.flush();os.fsync(f.fileno())

create_or_match("/var/lib/taskforge/host-node-metrics.token",x["token"]+"\n",0o600)
create_or_match("/etc/taskforge/host-node.env",x["env"],0o600)
create_or_match("/etc/systemd/system/taskforge-host-node.service",x["unit"],0o644)
print("prepared; podman="+("available" if any(os.access(p,os.X_OK) for p in ("/usr/bin/podman","/usr/local/bin/podman")) else "missing"))
'''


def ssh(host: str, command: str, input_text: str | None = None) -> str:
    result = subprocess.run(["ssh", "-o", "BatchMode=yes", "-o", "ConnectTimeout=10", "--", host, command],
                            input=input_text, text=True, capture_output=True, timeout=40)
    if result.returncode:
        raise ValueError(f"SSH preparation failed on {host}: {result.stderr.strip()[:400]}")
    return result.stdout.strip()


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--config", default=str(Path(__file__).with_name("cluster.json")))
    parser.add_argument("--coordinator", required=True, help="SSH host owning TaskForge credentials")
    parser.add_argument("--image", required=True, help="Immutable ghcr.io/.../taskforge-host-node:<commit SHA>")
    parser.add_argument("--ssh-target", action="append", default=[], metavar="NODE=HOST",
                        help="Override a node SSH target with a configured SSH alias; repeat for each node")
    parser.add_argument("--dry-run", action="store_true")
    args = parser.parse_args()
    require(re.fullmatch(r"ghcr\.io/[a-z0-9][a-z0-9._-]*/taskforge-host-node:[a-f0-9]{40}", args.image),
            "Expected immutable host-node image with a full commit SHA")
    c = load(args.config)
    nodes = [n for n in c["nodes"] if n.get("enabled", True)]
    require(all(n["roles"]["controlPlane"] for n in nodes), "Every enabled host must have the etcd control-plane role")
    targets = {}
    for mapping in args.ssh_target:
        require("=" in mapping, "SSH override must be NODE=HOST")
        name, target = mapping.split("=", 1)
        require(name in {n["name"] for n in nodes} and name not in targets and
                re.fullmatch(r"[A-Za-z0-9_][A-Za-z0-9_.@:-]*", target) is not None, "Invalid SSH target override")
        targets[name] = target
    unit = Path(__file__).with_name("taskforge-host-node.service").read_text()
    if args.dry_run:
        for n in nodes:
            print(f"Would prepare {n['name']} at {targets.get(n['name'], n['sshHost'])} ({n['vpnAddress']})")
        return
    coordinator_payload = json.dumps({"clusterId": c["clusterId"], "coordinatorNode": c["controlPlaneNode"], "namespace": c["namespace"]})
    raw = ssh(args.coordinator, "sudo -n python3 -c " + shlex.quote(COORDINATOR), coordinator_payload)
    credential = json.loads(raw)
    require(set(credential) == {"password"} and re.fullmatch(r"[a-f0-9]{64}", credential["password"]),
            "Invalid host metrics credential")
    for n in nodes:
        env = (f"TASKFORGE_NODE_IMAGE={args.image}\nTASKFORGE_NODE_NAME={n['name']}\n"
               f"TASKFORGE_METRICS_LISTEN={n['vpnAddress']}:9100\n"
               "TASKFORGE_METRICS_TOKEN_FILE=/run/taskforge-node/metrics.token\n")
        payload = json.dumps({"name": n["name"], "clusterId": c["clusterId"], "token": credential["password"],
                              "env": env, "unit": unit})
        command = "sudo -n python3 -c " + shlex.quote(REMOTE)
        print(n["name"] + ": " + ssh(targets.get(n["name"], n["sshHost"]), command, payload))


if __name__ == "__main__":
    try:
        main()
    except (ValueError, KeyError, json.JSONDecodeError, OSError, subprocess.SubprocessError) as error:
        print(str(error), file=sys.stderr)
        sys.exit(1)
