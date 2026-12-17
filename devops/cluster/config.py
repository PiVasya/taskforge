"""One Kubernetes cluster contract shared by source and deploy-only bundles."""
from __future__ import annotations

import copy
import hashlib
import ipaddress
import json
from pathlib import Path
import re
from urllib.parse import urlsplit
import uuid

LABELS = {'fullApi': 'taskforge.io/full-api', 'compute': 'taskforge.io/compute',
          'database': 'taskforge.io/db-node'}
CLUSTER_LABEL = 'taskforge.io/cluster-id'
OWNER_LABEL = 'taskforge.io/use'
OWNER = 'k3s-v2'
NAME = re.compile(r'[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\Z')
PIN = re.compile(r'ghcr\.io/[a-z0-9._/-]+(?:@sha256:[0-9a-f]{64}|:[0-9a-f]{40})\Z')


def require(condition, message):
    if not condition:
        raise ValueError(message)


def validate(raw):
    c = copy.deepcopy(raw)
    require(c.get('schemaVersion') == 1, 'Expected single-cluster schemaVersion=1')
    require('sites' not in c, 'Three separate Kubernetes sites cannot be used as one cluster')
    require(type(c.get('minecraftEnabled', False)) is bool, 'minecraftEnabled must be a boolean')
    require(str(uuid.UUID(c['clusterId'])) == c['clusterId'], 'Invalid clusterId UUID')
    for key in ('clusterName', 'namespace', 'dbNamespace'):
        require(isinstance(c.get(key), str) and NAME.fullmatch(c[key]), f'Invalid {key}')
    require(c['namespace'].startswith('taskforge-v2') and c['dbNamespace'].startswith('taskforge-v2'),
            'Use dedicated taskforge-v2 namespaces; legacy namespaces are not adopted')
    require(c['namespace'] != c['dbNamespace'], 'App and database namespaces must differ')
    require(re.fullmatch(r'v\d+\.\d+\.\d+\+k3s\d+', c['k3sVersion']), 'Pin an exact K3s version')
    require(re.fullmatch(r'[A-Za-z0-9_.-]{1,15}', c['vpnInterface']), 'Invalid existing VPN interface')
    require(re.fullmatch(r'[a-z0-9][a-z0-9.-]+', c['clusterDomain']), 'Invalid clusterDomain')
    pod = ipaddress.ip_network(c['podCIDR'], strict=True)
    svc = ipaddress.ip_network(c['serviceCIDR'], strict=True)
    dns = ipaddress.ip_address(c['clusterDNS'])
    require(pod.version == svc.version == dns.version == 4, 'This deployment currently supports IPv4 only')
    require(not pod.overlaps(svc), 'Pod and Service CIDRs overlap')
    require(dns in svc and dns != svc.network_address + 1, 'clusterDNS must be inside serviceCIDR, separate from API Service')
    endpoint = urlsplit(c['apiEndpoint'])
    require(endpoint.scheme == 'https' and endpoint.hostname and endpoint.port == 6443
            and not endpoint.username and not endpoint.query and not endpoint.fragment
            and endpoint.path in ('', '/'), 'apiEndpoint must be one https://host:6443 endpoint')
    public = urlsplit(c['publicUrl'])
    require((public.scheme == 'https' or public.scheme == 'http' and public.hostname in ('127.0.0.1', 'localhost', '::1')) and public.hostname and not public.username
            and not public.query and not public.fragment and public.path in ('', '/'), 'publicUrl must be an origin')
    if 'gatewayVpnPort' in c:
        require(type(c['gatewayVpnPort']) is int and 1024 <= c['gatewayVpnPort'] <= 65535,
                'Invalid gatewayVpnPort')
        require('gatewayNodePort' not in c, 'Choose VPN hostPort or external NodePort, not both')
        require(public.scheme == 'http' and public.hostname in ('127.0.0.1', 'localhost'),
                'VPN HTTP access is for an isolated loopback-configured lab only')
    require(isinstance(c.get('nodes'), list) and len(c['nodes']) >= 3, 'At least three physical nodes are required for RF3')
    names, addresses = set(), set()
    for node in c['nodes']:
        require(NAME.fullmatch(node['name']) and node['name'] not in names, 'Duplicate or invalid node name')
        require(isinstance(node.get('vpnInterface', c['vpnInterface']), str)
                and re.fullmatch(r'[A-Za-z0-9_.-]{1,15}', node.get('vpnInterface', c['vpnInterface'])),
                'Invalid node VPN interface')
        address = ipaddress.ip_address(node['vpnAddress'])
        if 'gatewayVpnPort' in c:
            require(any(address in ipaddress.ip_network(net) for net in ('10.0.0.0/8', '172.16.0.0/12', '192.168.0.0/16')), 'VPN gateway requires RFC1918 addresses')
        require(address.version == 4 and address.is_private and not address.is_loopback
                and address not in pod and address not in svc and str(address) not in addresses,
                'Each node needs its own private VPN IP outside Pod/Service CIDRs')
        require(re.fullmatch(r'(?:[a-z_][a-z0-9_-]*@)?[A-Za-z0-9][A-Za-z0-9.-]*', node['sshHost']), 'Invalid SSH host')
        require('sshPort' not in node or type(node['sshPort']) is int and 1 <= node['sshPort'] <= 65535,
                'Invalid node SSH port')
        require('local' not in node or type(node['local']) is bool, 'Invalid local-node setting')
        require(set(node['roles']) == {'server', 'fullApi', 'compute', 'database'}
                and all(isinstance(v, bool) for v in node['roles'].values()), 'Node roles must be explicit booleans')
        names.add(node['name'])
        addresses.add(str(address))
    require(sum(node.get('local', False) for node in c['nodes']) <= 1, 'At most one node may use local installation')
    servers = [n for n in c['nodes'] if n['roles']['server']]
    require(len(servers) == 1 or len(servers) >= 3 and len(servers) % 2 == 1,
            'Use one control-plane server (no HA), or an odd number >=3 for embedded etcd')
    require(sum(n['roles']['database'] for n in c['nodes']) >= 3, 'RF3 requires at least three database nodes')
    require(any(n['roles']['fullApi'] for n in c['nodes']), 'At least one full-API node is required')
    require(any(n['roles']['compute'] for n in c['nodes']), 'At least one compute node is required')
    require(c['storageNode'] in names, 'storageNode must be a configured physical node')
    require(all(n['roles']['database'] for n in c['nodes'] if n['roles']['fullApi']),
            'Every full-API node requires a local database TServer')
    require(any(n['name'] == c['storageNode'] and n['roles']['database'] for n in c['nodes']),
            'storageNode requires a local database TServer for rating-worker')
    db = c['database']
    require(db.get('mode') in ('new', 'existing'), 'database.mode must be new or existing')
    engine = db.get('engine')
    require(engine in ('yugabyte', 'pgedge'), 'database.engine must be yugabyte or pgedge')
    db['engine'] = engine
    if engine == 'pgedge':
        require(type(db.get('release')) is str and NAME.fullmatch(db['release']), 'Invalid pgEdge Helm release')
        require(type(db.get('appName')) is str and NAME.fullmatch(db['appName']) and len(db['appName']) <= 26,
                'database.appName must be a DNS name up to 26 characters')
        require(db.get('chartVersion') == '1.2.0', 'Use the reviewed pgEdge chart 1.2.0')
        require(db.get('cnpgChartVersion') == '0.30.0', 'Use the reviewed CloudNativePG chart 0.30.0')
        require(db.get('certManagerVersion') == 'v1.21.3', 'Use the reviewed cert-manager v1.21.3')
        require(NAME.fullmatch(db.get('storageClass', '')),
                'Invalid PostgreSQL storageClass')
        require(re.fullmatch(r'[1-9][0-9]*(?:Mi|Gi|Ti)', db.get('storage', '')),
                'Invalid PostgreSQL storage size')
        require(sum(node['roles']['database'] for node in c['nodes']) == 3,
                'pgEdge requires exactly three PostgreSQL primary nodes')
    else:
        require(db['chartVersion'] == '2026.1.2', 'Use the reviewed Yugabyte chart 2026.1.2')
        require(NAME.fullmatch(db['release']) and NAME.fullmatch(db['prefix']), 'Invalid Yugabyte release or prefix')
        for key in ('storageClass',):
            require(isinstance(db[key], str) and NAME.fullmatch(db[key]), 'Invalid database '+key)
        require(len(db['prefix']) <= 43, 'Yugabyte chart truncates longer prefixes')
        for key in ('masterStorage', 'tserverStorage'):
            require(isinstance(db[key], str) and re.fullmatch(r'[1-9][0-9]*(?:Mi|Gi|Ti)', db[key]), 'Invalid database '+key)
    for runtime in ('postgres', 'mysql'):
        require(re.fullmatch(r'(?:docker.io/library/)?' + runtime + r'@sha256:[0-9a-f]{64}', c['sqlImages'][runtime]),
                f'sqlImages.{runtime} must contain a registry digest')
    require(isinstance(c['kubeconfig'], str) and bool(c['kubeconfig']) and ':' not in c['kubeconfig'],
            'Use exactly one kubeconfig file, not a colon-separated context list')
    if c.get('imagePullSecret'):
        require(isinstance(c['imagePullSecret'], str) and NAME.fullmatch(c['imagePullSecret']), 'Invalid imagePullSecret name')
    c['kubeconfig'] = str(Path(c['kubeconfig']).expanduser().resolve())
    return c


def load(path):
    with open(path, encoding='utf-8') as stream:
        return validate(json.load(stream))


def image_map(path):
    with open(path, encoding='utf-8') as stream:
        values = json.load(stream)
    require(isinstance(values, dict) and values, 'Expected a non-empty image map')
    for name, image in values.items():
        require(NAME.fullmatch(name) and isinstance(image, str) and PIN.fullmatch(image),
                f'{name}: use a full GHCR digest or CI commit SHA image reference')
        require('/' + name + ('@' if '@' in image else ':') in image, f'{name}: image repository/name mismatch')
    return values


def release_id(images):
    return 'r' + hashlib.sha256(json.dumps(images, sort_keys=True, separators=(',', ':')).encode()).hexdigest()[:16]


def node_labels(c, node):
    return {'taskforge.io/member': 'true', CLUSTER_LABEL: c['clusterId'],
            **{label: str(node['roles'][role]).lower() for role, label in LABELS.items()}}


def api_access(c):
    return [{'ip': str(ipaddress.ip_network(c['serviceCIDR']).network_address + 1), 'port': 443},
            *[{'ip': n['vpnAddress'], 'port': 6443} for n in c['nodes'] if n['roles']['server']]]
