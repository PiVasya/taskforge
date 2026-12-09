#!/usr/bin/env python3
"""Executed with sudo on a deliberately empty host by bootstrap.py."""
import json
import os
from pathlib import Path
import shutil
import socket
import subprocess
import sys
from urllib.parse import urlsplit


def main():
    if os.geteuid() != 0:
        raise ValueError('Run the reviewed node installer with sudo')
    stage = Path(__file__).resolve().parent
    settings = json.loads((stage / 'install.json').read_text())
    for path in ('/etc/rancher/k3s', '/var/lib/rancher/k3s', '/etc/systemd/system/k3s.service', '/etc/systemd/system/k3s-agent.service'):
        if Path(path).exists():
            raise ValueError('Existing K3s state; refusing to overwrite or join another cluster')
    addresses = json.loads(subprocess.check_output(['ip', '-j', 'address', 'show', 'dev', settings['vpnInterface']]))
    if not any(a.get('local') == settings['address'] for link in addresses for a in link.get('addr_info', [])):
        raise ValueError('The configured VPN interface/address is absent; no new VPN is created')
    if not os.environ.get('SUDO_UID') or not os.environ.get('SUDO_GID'):
        raise ValueError('Invoke through sudo as the SSH operator; private exported files need a known owner')
    node_config = json.loads((stage / 'config.json').read_text())
    if node_config.get('server'):
        endpoint = urlsplit(node_config['server'])
        try:
            with socket.create_connection((endpoint.hostname, endpoint.port), timeout=10):
                pass
        except OSError:
            raise ValueError('The shared K3s API is not reachable over the existing VPN. SSH port-forwarding on the operator device does not connect cluster nodes.') from None
    # Download before touching the destination. The official installer checks
    # the pinned K3s release binary checksum. No branch/latest version is used.
    installer = stage / 'k3s-install.sh'
    subprocess.run(['curl', '--fail', '--silent', '--show-error', '--location', '--proto', '=https', '--tlsv1.2',
                    '--max-time', '60', 'https://get.k3s.io', '-o', str(installer)], check=True)
    os.umask(0o077)
    root = Path('/etc/rancher/k3s')
    root.mkdir(mode=0o700, parents=True)
    shutil.copyfile(stage / 'config.json', root / 'config.yaml')  # JSON is valid YAML.
    shutil.copyfile(stage / 'token', root / 'taskforge-token')
    (root / 'config.yaml').chmod(0o600)
    (root / 'taskforge-token').chmod(0o600)
    env = os.environ.copy()
    env.update(INSTALL_K3S_VERSION=settings['version'], INSTALL_K3S_EXEC='server' if settings['server'] else 'agent')
    subprocess.run(['sh', str(installer)], check=True, env=env)
    if settings['server']:
        subprocess.run(['k3s', 'kubectl', '--kubeconfig=/etc/rancher/k3s/k3s.yaml', '--server=https://' + settings['address'] + ':6443',
                        'wait', '--for=condition=Ready', 'node/' + settings['node'], '--timeout=180s'], check=True)
        for source, target in (('/etc/rancher/k3s/k3s.yaml', 'kubeconfig'), ('/var/lib/rancher/k3s/server/token', 'server-token')):
            shutil.copyfile(source, stage / target)
            (stage / target).chmod(0o600)
            os.chown(stage / target, int(os.environ['SUDO_UID']), int(os.environ['SUDO_GID']))
    (root / 'taskforge-owner.json').write_text(json.dumps({'clusterId': settings['clusterId']}))
    print('Node joined the configured K3s cluster; no other services or data were removed.')


if __name__ == '__main__':
    try:
        main()
    except (ValueError, KeyError, OSError, subprocess.SubprocessError) as error:
        print('BLOCKED: ' + str(error), file=sys.stderr)
        raise SystemExit(2)
