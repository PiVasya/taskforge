#!/usr/bin/env bash
# Convert an existing TaskForge K3s agent into a joining server, without uninstalling K3s.
set -Eeuo pipefail
[[ $(id -u) -eq 0 ]] || { echo 'Run as root.' >&2; exit 1; }
here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
config=${1:-$here/cluster.json}
check_only=${2:-}
[[ -z "$check_only" || "$check_only" == '--preflight' || "$check_only" == '--finalize' ]] || {
  echo 'Usage: promote-agent.sh [config] [--preflight|--finalize]' >&2; exit 1;
}
state=/var/lib/taskforge
identity=$state/cluster-identity.json
agent_unit=/etc/systemd/system/k3s-agent.service
server_unit=/etc/systemd/system/k3s.service
agent_config=/etc/rancher/k3s/config.yaml
finalize() {
  python3 - "$here" "$config" <<'PY'
import json, os, socket, subprocess, sys, tempfile
from pathlib import Path
sys.path.insert(0, sys.argv[1])
from config import load, node, require
c = load(sys.argv[2])
n = node(c, socket.gethostname())
path = Path('/var/lib/taskforge/cluster-identity.json')
identity = json.loads(path.read_text())
require(identity.get('clusterId') == c['clusterId'] and identity.get('node') == n['name']
        and identity.get('mode') in ('agent', 'server') and n['roles']['controlPlane'],
        'Expected matching TaskForge identity and a control-plane target')
subprocess.run(['systemctl', 'is-active', '--quiet', 'k3s'], check=True, timeout=10)
result = subprocess.check_output(['/usr/local/bin/k3s', 'kubectl', 'get', 'node', n['name'], '-o', 'json'],
                                 text=True, timeout=15)
live = json.loads(result)
labels = live['metadata'].get('labels', {})
require(labels.get('node-role.kubernetes.io/etcd') == 'true' and
        labels.get('node-role.kubernetes.io/control-plane') == 'true' and
        any(x.get('type') == 'Ready' and x.get('status') == 'True'
            for x in live.get('status', {}).get('conditions', [])),
        'The promoted node is not a Ready control-plane/etcd node')
identity['mode'] = 'server'
fd, temporary = tempfile.mkstemp(prefix='.cluster-identity.', dir=str(path.parent))
try:
    os.fchmod(fd, 0o600)
    with os.fdopen(fd, 'w') as stream:
        json.dump(identity, stream, indent=2)
        stream.write('\n')
        stream.flush()
        os.fsync(stream.fileno())
    os.replace(temporary, path)
finally:
    if os.path.exists(temporary):
        os.unlink(temporary)
print('Promotion recorded: server is Ready with control-plane and etcd roles.')
PY
}
if [[ "$check_only" == '--finalize' ]]; then
  finalize
  exit 0
fi
[[ -f "$agent_unit" && ! -e "$server_unit" && -f "$identity" && -f "$agent_config" ]] || {
  echo 'Expected an existing TaskForge agent without a K3s server service.' >&2; exit 1;
}
[[ ! -e /var/lib/rancher/k3s/server/db/etcd ]] || { echo 'Existing server datastore; inspect manually.' >&2; exit 1; }
systemctl is-active --quiet k3s-agent
python3 - "$here" "$config" <<'PY'
import json, socket, subprocess, sys
from pathlib import Path
sys.path.insert(0, sys.argv[1])
from config import load, node, require
from cluster import local_vpn
c = load(sys.argv[2])
n = node(c, socket.gethostname())
identity = json.loads(Path('/var/lib/taskforge/cluster-identity.json').read_text())
require(identity.get('clusterId') == c['clusterId'] and identity.get('node') == n['name']
        and identity.get('mode') == 'agent', 'Expected the matching TaskForge agent identity')
require(n['roles']['controlPlane'] and n['name'] != c['controlPlaneNode'],
        'The promoted node must be a non-bootstrap control-plane node')
version = subprocess.check_output(['/usr/local/bin/k3s', '--version'], text=True).splitlines()[0].split()[2]
require(version == c['k3sVersion'], 'Installed K3s version does not match the cluster configuration')
local_vpn(c, n)
for address in ('127.0.0.1', n['vpnAddress']):
    for port in (2379, 2380, 6443):
        with socket.socket() as s:
            try: s.bind((address, port))
            except OSError as e: raise ValueError(f'Cannot bind {address}:{port}: {e}') from e
PY
if [[ "$check_only" == '--preflight' ]]; then
  echo 'Agent promotion preflight passed.'
  exit 0
fi
python3 - "$here" "$config" <<'PY'
import socket, sys
sys.path.insert(0, sys.argv[1])
from config import load, node
from cluster import ensure_ufw_control_plane
c = load(sys.argv[2])
ensure_ufw_control_plane(c, node(c, socket.gethostname()))
PY
backup_dir=$(mktemp -d "$state/promotion-backup.XXXXXXXX")
chmod 0700 "$backup_dir"
cp -p "$identity" "$agent_config" "$agent_unit" "$backup_dir/"
if [[ -f /etc/systemd/system/k3s-agent.service.env ]]; then
  cp -p /etc/systemd/system/k3s-agent.service.env "$backup_dir/"
  cp -p /etc/systemd/system/k3s-agent.service.env /etc/systemd/system/k3s.service.env
fi
python3 - "$agent_unit" "$server_unit" <<'PY'
from pathlib import Path
import sys
source, target = map(Path, sys.argv[1:])
text = source.read_text()
old = 'ExecStart=/usr/local/bin/k3s \\\n    agent \\\n'
new = 'ExecStart=/usr/local/bin/k3s \\\n    server \\\n'
if text.count(old) != 1:
    raise ValueError('Unexpected K3s agent unit; refusing to generate server unit')
text = text.replace(old, new).replace('k3s-agent.service.env', 'k3s.service.env')
target.write_text(text)
target.chmod(0o644)
PY
python3 - "$here" "$config" <<'PY'
import socket, sys
sys.path.insert(0, sys.argv[1])
from config import load, node
from cluster import write_k3s_config
c = load(sys.argv[2])
write_k3s_config(c, node(c, socket.gethostname()), 'server')
PY
systemctl daemon-reload
systemctl stop k3s-agent
systemctl disable k3s-agent
systemctl enable k3s
systemctl start --no-block k3s
echo "K3s server started asynchronously; previous agent configuration: $backup_dir"
for _ in $(seq 1 90); do
  if finalize 2>/dev/null; then
    exit 0
  fi
  sleep 2
done
echo 'Server was started but is not Ready; inspect etcd membership and retry with --finalize.' >&2
exit 1
