"""Clean-node K3s enrollment. Never uninstalls or merges existing clusters."""
from __future__ import annotations

import json
import os
from pathlib import Path
import re
import shlex
import shutil
import socket
import subprocess
import tempfile
from urllib.parse import urlsplit

from config import node_labels, require


def k3s_config(c, node, first):
    value = {'node-name': node['name'], 'node-ip': node['vpnAddress'],
             'flannel-iface': node.get('vpnInterface', c['vpnInterface']), 'token-file': '/etc/rancher/k3s/taskforge-token',
             'node-label': [f'{key}={value}' for key, value in node_labels(c, node).items()]}
    if node['roles']['server']:
        value.update({'bind-address': node['vpnAddress'], 'advertise-address': node['vpnAddress'],
                      'write-kubeconfig-mode': '0600', 'cluster-cidr': c['podCIDR'],
                      'service-cidr': c['serviceCIDR'], 'cluster-dns': c['clusterDNS'],
                      'cluster-domain': c['clusterDomain'], 'flannel-backend': 'vxlan',
                      'secrets-encryption': True, 'disable': ['traefik', 'servicelb'],
                      'tls-san': list(dict.fromkeys([c['apiEndpoint'].split('://')[1].split(':')[0],
                                                     *[n['vpnAddress'] for n in c['nodes'] if n['roles']['server']]]))})
        if first and sum(n['roles']['server'] for n in c['nodes']) > 1:
            value['cluster-init'] = True
        elif not first:
            value['server'] = c['apiEndpoint']
    else:
        value['server'] = c['apiEndpoint']
    return value


def bootstrap_server(c):
    servers = [n for n in c['nodes'] if n['roles']['server']]
    endpoint = urlsplit(c['apiEndpoint']).hostname
    # When a concrete server IP is the registration endpoint, initialize that
    # server first even if the JSON inventory is ordered differently.
    return next((n for n in servers if n['vpnAddress'] == endpoint), servers[0])


def remote_preflight(host, port=None):
    # Tests do not need sudo, passwords, or access to Kubernetes credentials.
    # Even a stopped or partly installed legacy cluster is a conflict.
    script = '''set -eu
for path in /etc/rancher/k3s /var/lib/rancher/k3s /etc/systemd/system/k3s.service /etc/systemd/system/k3s-agent.service; do
  if [ -e "$path" ]; then
    echo "BLOCKED: existing K3s state on this host. No uninstall, overwrite or cluster merge is performed." >&2
    exit 42
  fi
done
command -v python3 >/dev/null
command -v curl >/dev/null
command -v systemctl >/dev/null
'''
    ssh = ['ssh', '-o', 'ConnectTimeout=10'] + (['-p', str(port)] if port is not None else [])
    subprocess.run([*ssh, host, 'sh', '-s'], input=script, text=True, check=True, timeout=30)


def local_preflight(c, node):
    require(not node['roles']['server'], 'Local installation currently supports an agent only')
    require(socket.gethostname() == node['name'], 'Local hostname does not match the reviewed node')
    interface = node.get('vpnInterface', c['vpnInterface'])
    addresses = json.loads(subprocess.check_output(['ip', '-j', 'address', 'show', 'dev', interface], text=True, timeout=10))
    require(any(a.get('local') == node['vpnAddress'] for link in addresses for a in link.get('addr_info', [])),
            'Local VPN interface or address does not match')
    for path in ('/etc/rancher/k3s', '/var/lib/rancher/k3s', '/etc/systemd/system/k3s.service', '/etc/systemd/system/k3s-agent.service'):
        require(not Path(path).exists(), 'Existing local K3s state; refusing to overwrite or join another cluster')
    for name in ('python3', 'curl', 'systemctl', 'sudo'):
        require(shutil.which(name) is not None, 'Missing local dependency: ' + name)


def install(c, state, selected=None):
    selected_nodes = [n for n in c['nodes'] if selected is None or n['name'] == selected]
    require(selected_nodes, 'Unknown node name')
    first = bootstrap_server(c)
    fresh = not Path(c['kubeconfig']).exists()
    token_file = state / 'server-token'
    if fresh and token_file.exists():
        require(not token_file.read_text().startswith('K10'), 'Restore the kubeconfig for the existing secure cluster before bootstrap')
    if selected and (selected != first['name'] or not fresh):
        require(token_file.is_file(), 'Bootstrap the first server and retain its private server-token before joining nodes')
    # Validate every selected host BEFORE changing the first one. This refuses
    # today's three independent clusters as a group rather than partially joining.
    for node in selected_nodes:
        print(f"Checking clean host: {node['name']}", flush=True)
        if node.get('local', False):
            local_preflight(c, node)
        else:
            remote_preflight(node['sshHost'], node.get('sshPort'))
    import secrets
    if not token_file.exists():
        fd = os.open(token_file, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600)
        with os.fdopen(fd, 'w') as stream:
            stream.write(secrets.token_hex(32) + '\n')
    require(not token_file.is_symlink() and token_file.stat().st_uid == os.getuid() and token_file.stat().st_mode & 0o077 == 0,
            'Private server-token must be owned by the operator with mode 0600')
    for node in sorted(selected_nodes, key=lambda n: (n != first, not n['roles']['server'])):
        is_first = node == first and fresh
        port = node.get('sshPort')
        ssh = ['ssh'] + (['-p', str(port)] if port is not None else [])
        scp = ['scp', '-q'] + (['-P', str(port)] if port is not None else [])
        if not is_first:
            require(re.fullmatch(r'K10[0-9a-f]{64}::server:[^\s]+', token_file.read_text().strip()),
                    'Joining requires the secure CA-bound server token returned by the first server')
        with tempfile.TemporaryDirectory(prefix='taskforge-enroll-', dir=state) as temporary:
            stage = Path(temporary)
            (stage / 'config.json').write_text(json.dumps(k3s_config(c, node, is_first)))
            shutil.copyfile(token_file, stage / 'token')
            (stage / 'install.json').write_text(json.dumps({'clusterId': c['clusterId'], 'vpnInterface': node.get('vpnInterface', c['vpnInterface']),
                                                          'address': node['vpnAddress'], 'node': node['name'],
                                                          'version': c['k3sVersion'], 'server': node['roles']['server']}))
            shutil.copyfile(Path(__file__).with_name('install-node.py'), stage / 'install-node.py')
            for file in stage.iterdir():
                file.chmod(0o600)
            if node.get('local', False):
                # The operator enters sudo locally; no SSH or new credentials.
                subprocess.run(['sudo', 'python3', str(stage / 'install-node.py')], check=True)
                continue
            remote = subprocess.check_output([*ssh, node['sshHost'], 'umask 077; mktemp -d /tmp/taskforge-enroll.XXXXXXXX'], text=True, timeout=30).strip()
            require(re.fullmatch(r'/tmp/taskforge-enroll\.[A-Za-z0-9]{8}', remote), 'Unexpected remote temporary path')
            try:
                subprocess.run([*scp, *[str(p) for p in stage.iterdir()], f"{node['sshHost']}:{remote}/"], check=True, timeout=90)
                # The TTY is only for the human's sudo prompt; no credentials are
                # interpolated into this command or transferred through its output.
                subprocess.run([*ssh, '-t', node['sshHost'], 'sudo', 'python3', shlex.quote(remote + '/install-node.py')], check=True)
                if node['roles']['server']:
                    received = stage / 'secure-server-token'
                    subprocess.run([*scp, f"{node['sshHost']}:{remote}/server-token", str(received)], check=True, timeout=30)
                    secure = received.read_text().strip()
                    require(re.fullmatch(r'K10[0-9a-f]{64}::server:[^\s]+', secure), 'Server did not return a secure CA-bound join token')
                    received.chmod(0o600)
                    os.replace(received, token_file)
                if is_first:
                    kube = Path(c['kubeconfig'])
                    require(not kube.exists(), 'kubeconfig already exists; preserve it and choose a new dedicated path before bootstrap')
                    kube.parent.mkdir(mode=0o700, parents=True, exist_ok=True)
                    subprocess.run([*scp, f"{node['sshHost']}:{remote}/kubeconfig", str(kube)], check=True, timeout=30)
                    kube.chmod(0o600)
                    cluster = subprocess.check_output(['kubectl', '--kubeconfig', str(kube), 'config', 'view', '--minify', '-o', 'jsonpath={.contexts[0].context.cluster}'], text=True).strip()
                    subprocess.run(['kubectl', '--kubeconfig', str(kube), 'config', 'set-cluster', cluster, '--server=' + c['apiEndpoint']], check=True)
            finally:
                subprocess.run([*ssh, node['sshHost'], 'rm', '-rf', '--', shlex.quote(remote)], check=False, timeout=30)
    print('K3s enrollment completed. Run tf status, then tf up with the approved release.')
