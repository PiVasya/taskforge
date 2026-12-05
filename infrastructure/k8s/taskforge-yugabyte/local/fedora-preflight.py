#!/usr/bin/env python3
"""Host/cluster safety and transactional, narrow Fedora CNI setup for the RF1 lab."""
import argparse
import configparser
import ipaddress
import json
import os
import signal
import shutil
import subprocess
import sys
import uuid
from pathlib import Path

PODS = ipaddress.ip_network('10.42.0.0/16')
SERVICES = ipaddress.ip_network('10.43.0.0/16')
ZONE = 'FedoraWorkstation'
LABS = {'taskforge-k3s-lab': 'k3s-isolated-lab',
        'taskforge-k3s-lab-db': 'k3s-isolated-db'}
SYSTEM = {'default', 'kube-system', 'kube-public', 'kube-node-lease'}
PROBE_LABEL = 'k3s-isolated-netcheck'
PROBE_PREFIX = 'taskforge-k3s-netcheck-'


class Blocked(RuntimeError):
    pass


def run(args, *, check=True, data=None, timeout=30):
    p = subprocess.run(args, text=True, input=data, capture_output=True, timeout=timeout)
    if check and p.returncode:
        raise Blocked(f'{" ".join(args)} failed ({p.returncode}): {p.stderr.strip() or p.stdout.strip()}')
    return p


def kube(*args, **kwargs):
    return run(['kubectl', '--request-timeout=20s', *args], **kwargs)


def obj(*args):
    return json.loads(kube(*args, '-o', 'json').stdout)


def route_conflicts(routes, *, existing=False):
    conflicts = []
    for r in routes:
        dst = r.get('dst', 'default')
        if dst == 'default':
            continue
        try:
            net = ipaddress.ip_network(dst, strict=False)
        except ValueError:
            continue
        if net.version != 4 or net.prefixlen == 0:
            continue
        if existing and r.get('dev') in ('cni0', 'flannel.1') and net.subnet_of(PODS):
            continue
        if net.overlaps(PODS) or net.overlaps(SERVICES):
            conflicts.append(f'{dst} dev {r.get("dev", "-")} table {r.get("table", "main")}')
    return conflicts


def check_routes(existing):
    routes = json.loads(run(['ip', '-j', '-4', 'route', 'show', 'table', 'all']).stdout)
    conflicts = route_conflicts(routes, existing=existing)
    if conflicts:
        raise Blocked('Overlapping K3s networks; no route was changed: ' + '; '.join(conflicts))
    print('PASS: no conflicting IPv4 host routes for default K3s networks', flush=True)


def check_docker_networks():
    # The installer exports a fixed local socket; do not query remote contexts.
    cli = ['docker', '--host', 'unix:///var/run/docker.sock']
    if os.environ.get('TASKFORGE_LOCAL_DOCKER_SUDO') == '1':
        cli.insert(0, 'sudo')
    ids = run(cli + ['network', 'ls', '-q']).stdout.split()
    for net_id in ids:
        records = json.loads(run(cli + ['network', 'inspect', '--format', '{{json .IPAM.Config}}', net_id]).stdout)
        for record in records or []:
            raw = record.get('Subnet')
            if not raw:
                continue
            net = ipaddress.ip_network(raw, strict=False)
            if net.version == 4 and (net.overlaps(PODS) or net.overlaps(SERVICES)):
                raise Blocked(f'Docker network {net_id} overlaps K3s: {net}. Existing network retained.')
    print('PASS: no overlapping Docker networks (including inactive networks)', flush=True)


def validate_namespaces(items):
    for item in items:
        meta = item['metadata']
        name = meta['name']
        use = meta.get('labels', {}).get('taskforge.io/use')
        if name in SYSTEM:
            continue
        if name in LABS and use == LABS[name]:
            continue
        if name.startswith(PROBE_PREFIX) and use == PROBE_LABEL:
            continue
        raise Blocked(f'Foreign or unowned namespace {name}; refusing to adopt this K3s cluster')


def check_cluster():
    # Called only against a copy of the local system K3s admin kubeconfig.
    nodes = obj('get', 'nodes')['items']
    if len(nodes) != 1:
        raise Blocked('The Fedora lab requires exactly one K3s node')
    node = nodes[0]
    if '+k3s' not in node.get('status', {}).get('nodeInfo', {}).get('kubeletVersion', ''):
        raise Blocked('Not a K3s node')
    if node.get('spec', {}).get('unschedulable') or not any(
            c.get('type') == 'Ready' and c.get('status') == 'True'
            for c in node.get('status', {}).get('conditions', [])):
        raise Blocked('K3s node not Ready or unschedulable')
    cidrs = node['spec'].get('podCIDRs') or [node['spec'].get('podCIDR')]
    if len(cidrs) != 1 or not cidrs[0] or not ipaddress.ip_network(cidrs[0]).subnet_of(PODS):
        raise Blocked(f'Unsupported Pod CIDR {cidrs}; this installer uses default IPv4 Flannel networks')
    svc = obj('-n', 'default', 'get', 'svc', 'kubernetes')
    if svc['spec'].get('clusterIP') != '10.43.0.1':
        raise Blocked('Unsupported Kubernetes service CIDR; no host configuration changed')
    validate_namespaces(obj('get', 'namespaces')['items'])
    default = obj('-n', 'default', 'get', 'deployments,statefulsets,daemonsets,jobs,cronjobs,pods,services,pvc')['items']
    for item in default:
        if item['kind'] != 'Service' or item['metadata']['name'] != 'kubernetes':
            raise Blocked('Foreign workload or storage in namespace default: ' + item['metadata']['name'])
    check_routes(True)
    print('PASS: isolated local K3s, default IPv4 networks, owned lab namespaces', flush=True)


def compare_configs(old, new):
    def ca(path):
        if Path(path).is_symlink():
            raise Blocked('Refusing symlinked lab kubeconfig')
        cfg = json.loads(run(['kubectl', '--kubeconfig', path, 'config', 'view', '--raw', '--minify', '-o', 'json']).stdout)
        clusters = cfg.get('clusters', [])
        if len(clusters) != 1:
            raise Blocked('Ambiguous lab kubeconfig')
        cluster = clusters[0]['cluster']
        from urllib.parse import urlparse
        url = urlparse(cluster.get('server', ''))
        if url.scheme != 'https' or url.hostname not in ('127.0.0.1', 'localhost', '::1') or url.port != 6443:
            raise Blocked('Existing lab kubeconfig is not the local API; not overwritten')
        if cluster.get('insecure-skip-tls-verify') or not cluster.get('certificate-authority-data'):
            raise Blocked('Existing kubeconfig lacks a trusted embedded CA; not overwritten')
        return cluster['certificate-authority-data']
    if ca(old) != ca(new):
        raise Blocked('Existing lab kubeconfig belongs to a different cluster; not overwritten')


class Firewall:
    """Only reconcile the exact, experimentally validated cni0 binding.

    Never reload firewalld (would discard unrelated runtime configuration).
    Other zones and old rules are preserved; foreign bindings are not moved.
    """
    def __init__(self):
        self.added_runtime = False
        self.added_permanent = False
        self.persist = False

    def fw(self, *args, check=True):
        return run(['sudo', 'firewall-cmd', *args], check=check)

    def binding(self, permanent=False):
        prefix = ['--permanent'] if permanent else []
        p = self.fw(*prefix, '--get-zone-of-interface=cni0', check=False)
        value, error = p.stdout.strip(), p.stderr.strip()
        # firewall-cmd calls fail("no zone") for an unbound interface, which
        # writes to STDERR and exits 2. Older clients/test environments may
        # return the same sentinel on STDOUT. Absence of a permanent binding
        # is normal even when the runtime binding already exists.
        if p.returncode in (0, 1, 2) and (value, error) in (
                ('no zone', ''), ('', 'no zone')):
            return None
        if p.returncode == 0 and value and not error and all(
                c.isascii() and (c.isalnum() or c in '_-') for c in value):
            return value
        scope = 'permanent' if permanent else 'runtime'
        raise Blocked(f'Cannot determine cni0 firewall zone ({scope}, exit {p.returncode}): '
                      f'{error or value or "empty response"}')

    def prepare(self):
        if shutil.which('firewall-cmd') is None:
            if run(['systemctl', 'is-active', '--quiet', 'firewalld'], check=False).returncode == 0:
                raise Blocked('Active firewalld without firewall-cmd')
            print('No firewalld client; no host firewall changes', flush=True)
            return
        state = self.fw('--state', check=False)
        if (state.stdout.strip() or state.stderr.strip()) == 'not running':
            print('firewalld not running; retaining host configuration', flush=True)
            return
        if state.returncode or state.stdout.strip() != 'running':
            raise Blocked('Cannot determine firewalld state')
        current, saved = self.binding(), self.binding(True)
        default = self.fw('--get-default-zone').stdout.strip()
        print(f'firewalld: cni0 runtime={current}, permanent={saved}, default={default}', flush=True)
        # Do not silently override an administrator's binding or custom default zone.
        if current not in (None, ZONE) or saved not in (None, ZONE) or default != ZONE:
            print('Custom zone configuration retained; network probe will validate it.', flush=True)
            return
        if self.fw(f'--zone={ZONE}', '--query-forward', check=False).returncode:
            print('Intra-zone forwarding is disabled; not changing a whole existing zone.', flush=True)
            return
        if not current:
            self.fw(f'--zone={ZONE}', '--add-interface=cni0')
            self.added_runtime = True
        self.persist = saved is None

    def commit(self):
        if self.persist:
            self.fw('--permanent', f'--zone={ZONE}', '--add-interface=cni0')
            self.added_permanent = True
            if self.binding(True) != ZONE:
                raise Blocked('Permanent cni0 binding could not be verified')
        self.added_runtime = self.added_permanent = False
        print('PASS: network configuration verified; no firewall reload', flush=True)

    def rollback(self):
        for permanent, added in ((True, self.added_permanent), (False, self.added_runtime)):
            if added:
                args = ['--permanent'] if permanent else []
                try:
                    p = self.fw(*args, f'--zone={ZONE}', '--remove-interface=cni0', check=False)
                    if p.returncode:
                        print('WARNING: automatic cni0 rollback failed: ' + p.stderr.strip(), file=sys.stderr)
                except Exception as exc:
                    print(f'WARNING: automatic cni0 rollback failed: {exc}', file=sys.stderr)


def pod_manifest(ns, name):
    return {'apiVersion': 'v1', 'kind': 'Pod', 'metadata': {'namespace': ns, 'name': name,
            'labels': {'taskforge-netcheck': name}}, 'spec': {
        'restartPolicy': 'Never', 'automountServiceAccountToken': False,
        'activeDeadlineSeconds': 600, 'terminationGracePeriodSeconds': 1,
        'securityContext': {'runAsNonRoot': True, 'runAsUser': 65534, 'seccompProfile': {'type': 'RuntimeDefault'}},
        'containers': [{'name': 'probe', 'image': 'docker.io/library/busybox:1.37.0', 'imagePullPolicy': 'IfNotPresent',
            'command': ['sh', '-ec', 'printf taskforge-netcheck > /tmp/health; exec httpd -f -p 8080 -h /tmp'],
            'securityContext': {'allowPrivilegeEscalation': False, 'capabilities': {'drop': ['ALL']}},
            'resources': {'requests': {'cpu': '10m', 'memory': '8Mi'}, 'limits': {'cpu': '100m', 'memory': '32Mi'}},
            'readinessProbe': {'tcpSocket': {'port': 8080}, 'periodSeconds': 2}}]}}


def create(resource):
    kube('create', '-f', '-', data=json.dumps(resource))


def network_probe():
    ns = PROBE_PREFIX + uuid.uuid4().hex[:12]
    created = False
    try:
        create({'apiVersion': 'v1', 'kind': 'Namespace', 'metadata': {'name': ns,
                    'labels': {'taskforge.io/use': PROBE_LABEL}}})
        created = True
        for name in ('probe-a', 'probe-b'):
            create(pod_manifest(ns, name))
        create({'apiVersion': 'v1', 'kind': 'Service', 'metadata': {'namespace': ns, 'name': 'probe'},
                'spec': {'type': 'ClusterIP', 'selector': {'taskforge-netcheck': 'probe-a'},
                         'ports': [{'port': 8080, 'targetPort': 8080}]}})
        # kubectl wait's request timeout must be longer than its watch timeout.
        run(['kubectl', '-n', ns, 'wait', '--for=condition=Ready', 'pod/probe-a', 'pod/probe-b', '--timeout=150s'], timeout=165)
        a, b = [obj('-n', ns, 'get', 'pod', name)['status']['podIP'] for name in ('probe-a', 'probe-b')]
        if a == b or any(ipaddress.ip_address(x) not in PODS for x in (a, b)):
            raise Blocked('Probe pods did not obtain distinct expected CNI addresses')
        service = obj('-n', ns, 'get', 'svc', 'probe')['spec']['clusterIP']
        if ipaddress.ip_address(service) not in SERVICES:
            raise Blocked('Probe Service address is outside expected service network')
        # CoreDNS may still be starting on a clean cluster. Check its actual
        # rollout before testing DNS (and after applying the temporary binding).
        run(['kubectl', '-n', 'kube-system', 'rollout', 'status', 'deployment/coredns', '--timeout=120s'], timeout=135)
        # Retry only bounded convergence of service endpoints/DNS, not an arbitrary sleep.
        for source, target in [('probe-b', a), ('probe-a', b), ('probe-b', service), ('probe-b', f'probe.{ns}.svc.cluster.local')]:
            p = None
            for _ in range(4):
                p = kube('-n', ns, 'exec', source, '--', 'wget', '-T', '4', '-qO-', f'http://{target}:8080/health', check=False)
                if p.returncode == 0 and p.stdout.strip() == 'taskforge-netcheck':
                    break
                import time
                time.sleep(2)
            else:
                raise Blocked(f'Network probe {source} -> {target}:8080 failed: {p.stderr.strip()}')
            print(f'PASS: {source} -> {target}:8080', flush=True)
        kube('-n', ns, 'exec', 'probe-b', '--', 'nslookup', 'kubernetes.default.svc.cluster.local')
        print('PASS: Kubernetes DNS and ClusterIP', flush=True)
    except BaseException:
        if created:
            for args in [('get', 'pods,svc,endpoints', '-o', 'wide'), ('get', 'events', '--sort-by=.lastTimestamp')]:
                try:
                    print(kube('-n', ns, *args, check=False).stdout, file=sys.stderr)
                except Exception:
                    pass
        raise
    finally:
        if created:
            try:
                p = kube('delete', 'namespace', ns, '--wait=false', check=False)
                if p.returncode:
                    print(f'WARNING: could not clean up owned probe namespace {ns}', file=sys.stderr)
            except Exception:
                print(f'WARNING: could not clean up owned probe namespace {ns}', file=sys.stderr)


def configure_network(firewall, probe):
    try:
        firewall.prepare()
        probe()
        firewall.commit()
    except BaseException:
        firewall.rollback()
        raise


def check_resume_repo():
    paths = list(Path('/etc/yum.repos.d').glob('rancher-k3s-common*.repo'))
    if len(paths) != 1 or paths[0].name != 'rancher-k3s-common.repo' or paths[0].is_symlink():
        raise Blocked('Ambiguous old Rancher repo configuration; not overwriting it')
    cfg = configparser.ConfigParser(interpolation=None)
    cfg.read(paths[0])
    expected = {'name': 'Rancher K3s Common (stable)',
                'baseurl': 'https://rpm.rancher.io/k3s/stable/common/centos/8/noarch',
                'enabled': '1', 'gpgcheck': '1', 'repo_gpgcheck': '0',
                'gpgkey': 'https://rpm.rancher.io/public.key'}
    if cfg.sections() != ['rancher-k3s-common-stable'] or dict(cfg[cfg.sections()[0]]) != expected:
        raise Blocked('Custom Rancher repo configuration; not overwriting it')


def diagnose_host():
    # Read-only diagnostics with bounded output. No automatic flush/reload or
    # modifications to VPN, Docker, iptables or nftables chains.
    print('=== Fedora network diagnostics (read-only) ===', file=sys.stderr)
    commands = [['ip', '-br', 'addr'], ['ip', '-4', 'rule', 'show'],
                ['sysctl', 'net.ipv4.ip_forward', 'net.bridge.bridge-nf-call-iptables'],
                ['sudo', 'firewall-cmd', '--get-active-zones'],
                ['sudo', 'firewall-cmd', '--get-policies'],
                ['sudo', 'iptables', '-vnL', 'FORWARD', '--line-numbers']]
    for args in commands:
        if shutil.which(args[0]) is None:
            continue
        try:
            p = run(args, check=False, timeout=10)
            print('$ ' + ' '.join(args), file=sys.stderr)
            print((p.stdout or p.stderr)[:8000], file=sys.stderr)
        except (OSError, subprocess.TimeoutExpired):
            pass


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('stage', choices=['fresh-routes', 'docker-networks', 'cluster', 'network', 'compare-configs', 'resume-repo'])
    parser.add_argument('paths', nargs='*')
    args = parser.parse_args()
    if args.stage == 'fresh-routes':
        check_routes(False)
    elif args.stage == 'docker-networks':
        check_docker_networks()
    elif args.stage == 'resume-repo':
        check_resume_repo()
    elif args.stage == 'compare-configs':
        if len(args.paths) != 2:
            raise Blocked('Expected two kubeconfig paths')
        compare_configs(*args.paths)
    elif args.stage == 'cluster':
        check_cluster()
    elif args.stage == 'network':
        check_cluster()
        run(['ip', 'link', 'show', 'cni0'])
        if run(['sysctl', '-n', 'net.ipv4.ip_forward']).stdout.strip() != '1':
            raise Blocked('IPv4 forwarding is disabled; no sysctl changed')
        try:
            configure_network(Firewall(), network_probe)
        except (Blocked, OSError, subprocess.TimeoutExpired):
            diagnose_host()
            raise


if __name__ == '__main__':
    def interrupt(signum, frame):
        raise KeyboardInterrupt()
    signal.signal(signal.SIGTERM, interrupt)
    try:
        main()
    except (Blocked, ValueError, KeyError, OSError, configparser.Error, subprocess.TimeoutExpired) as exc:
        print(f'BLOCKED: {exc}', file=sys.stderr)
        sys.exit(2)
    except KeyboardInterrupt:
        sys.exit(130)
