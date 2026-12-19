#!/usr/bin/env python3
"""Operate one TaskForge Kubernetes cluster from one persistent configuration."""
from __future__ import annotations

import argparse
import base64
import copy
import fcntl
import hashlib
import ipaddress
import json
import os
from pathlib import Path
import secrets
import shutil
import stat
import subprocess
import sys
import tempfile
import time
from urllib.parse import urlencode, urlsplit
from urllib.request import Request, urlopen

from config import CLUSTER_LABEL, OWNER, OWNER_LABEL, api_access, image_map, load, node_labels, release_id, require, validate

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
DEFAULT = Path.home() / '.config/taskforge-cluster/cluster.json'
GENERATOR = ROOT / 'tools/k3s/cluster/generate.mjs'
YUGABYTE_DATABASE = ROOT / 'infrastructure/k8s/taskforge-yugabyte/cluster/manage.py'
PGEDGE_DATABASE = ROOT / 'infrastructure/k8s/pgedge/cluster/manage.py'
sys.path.insert(0, str(YUGABYTE_DATABASE.parent.parent))
from schema_transition import CONTRACTS, CATALOG, catalog, validate_contract_source
from ysql_security import SERVICES
from deploy_progress import parallel, start_ns, step
from rollout_watch import RolloutWatch
import maintenance
import storage
STAGES = ('01-infra.json.yaml', '02-migrations.json.yaml', '03-apis.json.yaml', '04-web.json.yaml')


def database_manager(c):
    return PGEDGE_DATABASE if c['database']['engine'] == 'pgedge' else YUGABYTE_DATABASE


def database_state_name(c):
    return 'taskforge-pgedge-state' if c['database']['engine'] == 'pgedge' else 'taskforge-yugabyte-state'


def private_file(path):
    info = path.lstat()
    require(stat.S_ISREG(info.st_mode) and info.st_uid == os.getuid() and not info.st_mode & 0o077,
            f'{path.name} must be a regular private file owned by the operator (0600)')


def write_new(path, content):
    path.parent.mkdir(mode=0o700, parents=True, exist_ok=True)
    with tempfile.NamedTemporaryFile(mode='w', encoding='utf-8', dir=path.parent, delete=False) as temp:
        candidate = Path(temp.name)
        try:
            temp.write(content)
            temp.flush()
            os.fsync(temp.fileno())
            os.link(candidate, path)  # Atomic no-clobber, even on concurrent init.
        finally:
            candidate.unlink()


def json_new(path, value):
    write_new(path, json.dumps(value, ensure_ascii=False, indent=2) + '\n')


def environment(c):
    # A cached local-lab export must not alter a single-cluster deployment.
    env = {k: v for k, v in os.environ.items() if not k.startswith('TASKFORGE_')}
    env['KUBECONFIG'] = c['kubeconfig']
    env['TF_OPERATOR_START_NS'] = start_ns()
    return env


class Kube:
    def __init__(self, c):
        self.c = c
        self.monitor = RolloutWatch(c, self)

    def rollout(self, command, timeout):
        # Only the local, read-only kubectl observer is cancelled on DB failure.
        deadline = time.monotonic() + timeout
        with subprocess.Popen(command, text=True, stdout=subprocess.PIPE,
                              stderr=subprocess.PIPE, env=environment(self.c)) as proc:
            try:
                while not self.monitor.stop.is_set():
                    try:
                        stdout, stderr = proc.communicate(timeout=1)
                        if proc.returncode:
                            print(stderr.strip(), file=sys.stderr)
                            raise ValueError('kubectl rollout status failed')
                        return stdout.strip()
                    except subprocess.TimeoutExpired:
                        require(time.monotonic() < deadline, 'Rollout timed out')
                raise ValueError('Stopped waiting after TServer health failure')
            finally:
                if proc.poll() is None:
                    proc.kill()
                    proc.communicate()

    def run(self, *args, data=None, timeout=60, request_timeout='20s'):
        # Never pass credentials as argv. Secrets travel via stdin, and kubectl
        # does not echo submitted bodies, so stderr is always safe to surface.
        command = ['kubectl', '--kubeconfig', self.c['kubeconfig'], '--request-timeout=' + request_timeout, *args]
        if args[2:4] == ('rollout', 'status') and self.monitor.baseline is not None:
            return self.rollout(command, timeout)
        result = subprocess.run(command, input=json.dumps(data) if data is not None else None,
                                text=True, capture_output=True, timeout=timeout, env=environment(self.c))
        if result.returncode:
            if result.stderr.strip():
                print(result.stderr.strip(), file=sys.stderr)
            raise ValueError('Kubernetes operation failed: ' + ' '.join(str(arg) for arg in args))
        return result.stdout.strip()

    def get(self, kind, name=None, namespace=None):
        args = [*(('-n', namespace) if namespace else ()), 'get', kind, *([name] if name else []), '-o', 'json']
        if name:
            args.append('--ignore-not-found')
        output = self.run(*args)
        return json.loads(output) if output else None

    def create(self, value):
        return self.run('create', '-f', '-', data=value)

    def apply(self, value):
        return self.run('apply', '-f', '-', data=value, timeout=120, request_timeout='60s')


def owned(c, resource):
    metadata = resource.get('metadata', {})
    return metadata.get('annotations', {}).get(CLUSTER_LABEL) == c['clusterId']


def namespace(c, name):
    return {'apiVersion': 'v1', 'kind': 'Namespace', 'metadata': {'name': name,
            'labels': {OWNER_LABEL: OWNER}, 'annotations': {CLUSTER_LABEL: c['clusterId']}}}


def verify_nodes(c, nodes):
    actual = {n['metadata']['name']: n for n in nodes['items']}
    expected = {n['name']: n for n in c['nodes']}
    require(set(actual) == set(expected), 'Kubernetes node inventory differs from this one-cluster configuration')
    for name, spec in expected.items():
        node = actual[name]
        labels = node['metadata'].get('labels', {})
        require(labels.get(CLUSTER_LABEL) == c['clusterId'], 'Node belongs to a different or unregistered cluster: ' + name)
        require(spec['vpnAddress'] in {a['address'] for a in node['status'].get('addresses', []) if a['type'] == 'InternalIP'},
                'VPN InternalIP mismatch: ' + name)
        is_server = 'node-role.kubernetes.io/control-plane' in labels or 'node-role.kubernetes.io/master' in labels
        require(is_server == spec['roles']['server'], 'Control-plane membership differs: ' + name)
    return actual


def adopt_seed(c, state, kube, expected_uid, expected_ca, proof_dir, legacy_namespaces):
    """Explicitly register a reviewed, inactive single-server seed; never clean it."""
    import re
    import uuid
    from bootstrap import bootstrap_server
    from config import NAME

    require(len([n for n in c['nodes'] if n['roles']['server']]) == 1,
            'Seed adoption requires exactly one configured server')
    require(str(uuid.UUID(expected_uid)) == expected_uid and re.fullmatch(r'[a-f0-9]{64}', expected_ca),
            'Supply the exact reviewed kube-system UID and CA SHA-256')
    require(len(set(legacy_namespaces)) == len(legacy_namespaces)
            and all(NAME.fullmatch(n) and not n.startswith('kube-') for n in legacy_namespaces),
            'Invalid or duplicate approved legacy namespace')
    private_file(Path(c['kubeconfig']))
    context = json.loads(kube.run('config', 'view', '--minify', '--raw', '-o', 'json'))
    clusters = context.get('clusters', [])
    require(len(clusters) == 1, 'Expected exactly one selected Kubernetes cluster')
    connection = clusters[0]['cluster']
    require(connection.get('server', '').rstrip('/') == c['apiEndpoint'].rstrip('/')
            and not connection.get('insecure-skip-tls-verify'), 'Seed API endpoint or TLS settings differ')
    try:
        ca = base64.b64decode(connection.get('certificate-authority-data', ''), validate=True)
    except (ValueError, TypeError):
        raise ValueError('Seed kubeconfig must contain the reviewed CA certificate') from None
    require(ca and hashlib.sha256(ca).hexdigest() == expected_ca, 'Seed CA fingerprint differs')
    system = kube.get('namespace', 'kube-system')
    require(system and system['metadata']['uid'] == expected_uid, 'Seed kube-system UID differs')

    seed = bootstrap_server(c)
    actual = kube.get('nodes')['items']
    require(len(actual) == 1 and actual[0]['metadata']['name'] == seed['name'],
            'Seed must contain exactly the reviewed server node')
    node = actual[0]
    labels = node['metadata'].get('labels', {})
    require('node-role.kubernetes.io/control-plane' in labels or 'node-role.kubernetes.io/master' in labels,
            'Seed node is not a control-plane server')
    require(seed['vpnAddress'] in {a['address'] for a in node['status'].get('addresses', []) if a['type'] == 'InternalIP'}
            and any(q['type'] == 'Ready' and q['status'] == 'True' for q in node['status'].get('conditions', [])),
            'Seed node VPN address or readiness differs')
    require(node['status']['nodeInfo']['kubeletVersion'] == c['k3sVersion'], 'Seed K3s version differs')
    require(ipaddress.ip_network(node['spec']['podCIDR']).subnet_of(ipaddress.ip_network(c['podCIDR'])),
            'Seed node Pod CIDR differs')
    service = kube.get('service', 'kubernetes', 'default')
    dns = kube.get('service', 'kube-dns', 'kube-system')
    require(service['spec']['clusterIP'] == str(ipaddress.ip_network(c['serviceCIDR']).network_address + 1)
            and dns['spec']['clusterIP'] == c['clusterDNS'], 'Seed Service CIDR or DNS differs')

    proof_dir = Path(proof_dir).expanduser().resolve()
    proof = proof_dir / 'config-safe.txt'
    datastore = proof_dir / 'datastore-check.txt'
    proof_ca = proof_dir / 'ca-sha256.txt'
    for path in (proof, datastore, proof_ca):
        private_file(path)
        require(0 <= time.time() - path.stat().st_mtime <= 900,
                'Seed proof is stale; repeat the privileged read-only inspection')
    require(proof_ca.read_text().split()[:1] == [expected_ca], 'Seed host CA proof differs')
    fields, disabled = {}, set()
    for line in proof.read_text().splitlines():
        if line.startswith('  - '):
            disabled.add(line[4:].strip())
        elif ':' in line and not line.startswith(' '):
            key, value = line.split(':', 1)
            require(key not in fields, 'Duplicate seed proof field')
            fields[key] = value.strip().strip("'\"")
    expected = {'node-name': seed['name'], 'node-ip': seed['vpnAddress'], 'bind-address': seed['vpnAddress'],
                'advertise-address': seed['vpnAddress'], 'cluster-cidr': c['podCIDR'], 'service-cidr': c['serviceCIDR'],
                'cluster-dns': c['clusterDNS'], 'flannel-iface': seed.get('vpnInterface', c['vpnInterface']),
                'secrets-encryption': 'true'}
    require(all(fields.get(key) == value for key, value in expected.items())
            and fields.get('cluster-domain', 'cluster.local') == c['clusterDomain']
            and fields.get('flannel-backend', 'vxlan') == 'vxlan'
            and fields.get('cluster-init', 'false') == 'false'
            and {'traefik', 'servicelb'} <= disabled, 'Seed configuration proof differs')
    require(datastore.read_text().strip() == 'sqlite-only', 'Seed datastore is not verified as local SQLite only')

    allowed = {'default', 'kube-system', 'kube-public', 'kube-node-lease', *legacy_namespaces}
    namespaces = {n['metadata']['name'] for n in kube.get('namespaces')['items']}
    require(namespaces <= allowed and {'default', 'kube-system'} <= namespaces,
            'Seed contains unreviewed namespaces')
    require(c['namespace'] not in namespaces and c['dbNamespace'] not in namespaces,
            'Refusing to adopt pre-existing application or database namespaces')
    for ns in sorted(namespaces):
        expected_services = {'kubernetes'} if ns == 'default' else {'kube-dns'} if ns == 'kube-system' else set()
        services = kube.get('services', namespace=ns)['items']
        require({item['metadata']['name'] for item in services} == expected_services
                and all(item.get('spec', {}).get('type', 'ClusterIP') == 'ClusterIP'
                        and not item.get('spec', {}).get('externalIPs') for item in services),
                'Seed contains unreviewed services in ' + ns)
    # Accept only the reviewed minimal K3s system workload set. Other addons
    # require a separate inventory and must not silently enter this cluster.
    system_deployments = kube.get('deployments', namespace='kube-system')['items']
    require({item['metadata']['name'] for item in system_deployments} == {'coredns', 'local-path-provisioner'},
            'Seed has unexpected system deployments')
    require(all(item.get('status', {}).get('readyReplicas', 0) >= 1 for item in system_deployments),
            'Seed system deployments are not ready')
    for kind in ('statefulsets', 'daemonsets', 'cronjobs'):
        require(not kube.get(kind, namespace='kube-system')['items'], 'Seed has unreviewed system ' + kind)
    system_jobs = kube.get('jobs', namespace='kube-system')['items']
    require(all(item['metadata']['name'] == 'helm-install-gateway-api-crd'
                and item.get('status', {}).get('succeeded', 0) >= 1 for item in system_jobs),
            'Seed has unexpected or active system jobs')
    replicasets = kube.get('replicasets', namespace='kube-system')['items']
    allowed_replicasets = set()
    for item in replicasets:
        owners = item['metadata'].get('ownerReferences', [])
        require(len(owners) == 1 and owners[0].get('kind') == 'Deployment'
                and owners[0].get('name') in {'coredns', 'local-path-provisioner'},
                'Seed has an unreviewed system ReplicaSet')
        allowed_replicasets.add(item['metadata']['name'])
    for pod in kube.get('pods', namespace='kube-system')['items']:
        owners = pod['metadata'].get('ownerReferences', [])
        require(len(owners) == 1 and ((owners[0].get('kind') == 'ReplicaSet' and owners[0].get('name') in allowed_replicasets)
                or (owners[0].get('kind') == 'Job' and owners[0].get('name') == 'helm-install-gateway-api-crd')),
                'Seed has an unreviewed system pod')
    for ns in sorted(namespaces - {'kube-system'}):
        require(not kube.get('pods', namespace=ns)['items'], 'Seed still contains non-system pods in ' + ns)
        for kind in ('deployments', 'statefulsets'):
            require(all(item.get('spec', {}).get('replicas', 1) == 0 for item in kube.get(kind, namespace=ns)['items']),
                    'Seed still contains active ' + kind + ' in ' + ns)
        require(not kube.get('daemonsets', namespace=ns)['items']
                and not kube.get('cronjobs', namespace=ns)['items']
                and not kube.get('jobs', namespace=ns)['items'], 'Seed has remaining controllers in ' + ns)
    custom_dns = kube.get('configmap', 'coredns-custom', 'kube-system')
    require(not custom_dns or not custom_dns.get('data'), 'Seed still contains custom DNS zones')
    wanted = node_labels(c, seed)
    require(all(key not in labels or labels[key] == value for key, value in wanted.items()),
            'Seed node has conflicting TaskForge labels')

    token_file = state / 'server-token'
    private_file(token_file)
    token = token_file.read_text().strip()
    require(re.fullmatch(r'K10' + expected_ca + r'::server:[^\s]+', token),
            'Seed server token is missing or not bound to the reviewed CA')
    binding = {'clusterId': c['clusterId'], 'kubeSystemUid': expected_uid}
    binding_file = state / 'cluster-binding.json'
    if binding_file.exists():
        private_file(binding_file)
        require(json.loads(binding_file.read_text()) == binding, 'Saved cluster binding differs')
    else:
        json_new(binding_file, binding)
    # Guard against a concurrent node change between inspection and labeling.
    kube.run('label', 'node', seed['name'], *[key + '=' + value for key, value in wanted.items()],
             '--overwrite=false', '--resource-version=' + node['metadata']['resourceVersion'])
    print('Reviewed seed registered. Join only separately prepared agents; no workloads or data were removed.')


@step('Cluster binding and nodes')
def guard(c, state, kube, initialize=False, allow_unbound=False):
    private_file(Path(c['kubeconfig']))
    context = json.loads(kube.run('config', 'view', '--minify', '-o', 'json'))
    clusters = context.get('clusters', [])
    require(len(clusters) == 1, 'Expected exactly one selected Kubernetes cluster')
    connection = clusters[0]['cluster']
    require(connection.get('server', '').rstrip('/') == c['apiEndpoint'].rstrip('/'), 'kubeconfig API endpoint differs from cluster.json')
    require(not connection.get('insecure-skip-tls-verify'), 'Kubernetes TLS verification must remain enabled')
    nodes = verify_nodes(c, kube.get('nodes'))
    system = kube.get('namespace', 'kube-system')
    binding = {'clusterId': c['clusterId'], 'kubeSystemUid': system['metadata']['uid']}
    saved = state / 'cluster-binding.json'
    binding_exists = saved.exists()
    if binding_exists:
        private_file(saved)
        require(json.loads(saved.read_text()) == binding, 'Kubernetes cluster UID changed; refusing the new target')
    else:
        require(initialize or allow_unbound, 'No saved cluster binding; bootstrap the configured nodes before tf up')
        # Bootstrap stamped each node; old independent clusters cannot satisfy
        # the complete inventory, private node IP, and clusterId checks above.
    for ns in (c['namespace'], c['dbNamespace']):
        existing = kube.get('namespace', ns)
        if existing:
            require(owned(c, existing) and existing['metadata'].get('labels', {}).get(OWNER_LABEL) == OWNER,
                    'Refusing to adopt an existing namespace: ' + ns)
    if not binding_exists and initialize:
        json_new(saved, binding)
    if initialize:
        for ns in (c['namespace'], c['dbNamespace']):
            if kube.get('namespace', ns) is None:
                kube.create(namespace(c, ns))
    return nodes


@step('API endpoints')
def live_api_access(c, kube):
    service = kube.get('service', 'kubernetes', 'default')
    require(service['spec'].get('type', 'ClusterIP') == 'ClusterIP', 'Unexpected Kubernetes Service type')
    expected_service = api_access(c)[0]['ip']
    require(service['spec']['clusterIP'] == expected_service, 'Service CIDR does not match the configured cluster')
    endpoints = kube.get('endpoints', 'kubernetes', 'default')
    servers = {n['vpnAddress'] for n in c['nodes'] if n['roles']['server']}
    result = {(expected_service, 443)}
    for subset in endpoints.get('subsets', []):
        for item in subset.get('addresses', []):
            require(item['ip'] in servers, 'Kubernetes API endpoint is outside the configured control plane')
            for port in subset.get('ports', []):
                require(port.get('name') == 'https' and port['port'] == 6443 and port.get('protocol', 'TCP') == 'TCP',
                        'Unexpected Kubernetes API endpoint port')
                result.add((item['ip'], 6443))
    require(len(result) > 1, 'No ready Kubernetes API endpoint')
    # Include all configured servers: policy stays valid across an etcd/server
    # failure and recovery, rather than only allowing today's ready subset.
    result.update((ip, 6443) for ip in servers)
    return [{'ip': ip, 'port': port} for ip, port in sorted(result)]


def secret_values(c, raw):
    require(set(raw) - {'redis'} == {'jwt', 'internal', 'rabbit', 's3Access', 's3Secret', 's3Admin', 'sqlPostgres', 'sqlMysql', 'sqlMarker'},
            'Application credentials file has missing or extra fields')
    require(all(isinstance(value, str) and len(value) >= 48 and all(ch in '0123456789abcdef' for ch in value) for value in raw.values()),
            'Invalid private credential format')
    return {
        'taskforge-app-secrets': {'Jwt__Key': raw['jwt'], 'Jwt__SigningKey': raw['jwt'],
            'InternalApi__Key': raw['internal'], 'TaskForgeInternalApi__ApiKey': raw['internal'], 'TaskForge__InternalKey': raw['internal'],
            'RabbitMq__Password': raw['rabbit'], 'RABBITMQ_PASSWORD': raw['rabbit'], 'S3__AccessKey': raw['s3Access'], 'S3__SecretKey': raw['s3Secret']},
        'taskforge-s3-secrets': {'S3_ACCESS_KEY': raw['s3Access'], 'S3_SECRET_KEY': raw['s3Secret'], 'S3_ADMIN_PASSWORD': raw['s3Admin']},
        'taskforge-sql-secrets': {'SQL_POSTGRES_PASSWORD': raw['sqlPostgres'], 'SQL_MYSQL_PASSWORD': raw['sqlMysql'],
            'SQL_SANDBOX_MARKER': raw['sqlMarker'], 'SQL_POSTGRES_RUNTIME_DIGEST': c['sqlImages']['postgres'].split('@')[1],
            'SQL_MYSQL_RUNTIME_DIGEST': c['sqlImages']['mysql'].split('@')[1]}}


def ensure_secret(c, kube, name, values):
    encoded = {key: base64.b64encode(value.encode()).decode() for key, value in values.items()}
    old = kube.get('secret', name, c['namespace'])
    if old:
        require(owned(c, old) and old.get('data', {}) == encoded, 'Existing secret differs; no automatic rotation: ' + name)
    else:
        kube.create({'apiVersion': 'v1', 'kind': 'Secret', 'metadata': {'name': name, 'namespace': c['namespace'],
                     'annotations': {CLUSTER_LABEL: c['clusterId']}}, 'type': 'Opaque', 'data': encoded})


def ensure_energy_secret(c, state, kube):
    # Separate private credential. No mutation of the original shared Redis
    # credential file, no regeneration if an existing Secret lost its source.
    name = 'taskforge-energy-redis'
    path = state / 'energy-redis-credentials.json'
    if not path.exists():
        require(not kube.get('secret', name, c['namespace']),
                'Restore the original private energy-redis-credentials.json; no automatic rotation')
        json_new(path, {'password': secrets.token_hex(32)})
    private_file(path)
    values = json.loads(path.read_text())
    require(isinstance(values, dict) and set(values) == {'password'}
            and isinstance(values['password'], str) and len(values['password']) == 64
            and all(ch in '0123456789abcdef' for ch in values['password']),
            'Invalid private energy Redis credential')
    ensure_secret(c, kube, name, values)


def ensure_node_cache_secret(c, state, kube):
    name = 'taskforge-node-cache-redis'
    path = state / 'node-cache-redis-credentials.json'
    if not path.exists():
        require(not kube.get('secret', name, c['namespace']), 'Restore original node-cache-redis-credentials.json; no automatic rotation')
        json_new(path, {'password': secrets.token_hex(32)})
    private_file(path)
    raw = json.loads(path.read_text())
    require(isinstance(raw, dict) and set(raw) == {'password'} and isinstance(raw['password'], str)
            and len(raw['password']) == 64 and all(ch in '0123456789abcdef' for ch in raw['password']), 'Invalid node-cache Redis credential')
    password = raw['password']
    connection = 'node-cache-redis:6379,password=' + password + ',abortConnect=false'
    ensure_secret(c, kube, name, {'password': password, 'REDIS_PASSWORD': password,
                  'ConnectionStrings__Redis': connection, 'Redis__ConnectionString': connection})


def retired_redis(c, kube):
    result = []
    for kind, name in (('deployment','redis'), ('service','redis'), ('persistentvolumeclaim','redis-data')):
        obj = kube.get(kind, name, c['namespace'])
        if obj:
            require(owned(c, obj), 'Foreign Redis resource; refuse removal: '+kind+'/'+name)
            result.append((kind, name))
    return result


def retire_redis(c, state, kube):
    # Called only after reviewed migrations, rollout, and DB verification.
    # The explicit operator flag acknowledges loss of old sessions and tickets.
    for kind, name in retired_redis(c, kube):
        kube.run('-n', c['namespace'], 'delete', kind+'/'+name, '--wait=true', timeout=120)
    path = state/'application-credentials.json'
    private_file(path)
    raw = json.loads(path.read_text())
    clean = secret_values(c, raw)['taskforge-app-secrets']
    old = kube.get('secret','taskforge-app-secrets',c['namespace'])
    require(old and owned(c, old), 'Missing owned application secret')
    data = {k: base64.b64encode(v.encode()).decode() for k,v in clean.items()}
    if old.get('data') != data:
        require('redis' in raw, 'Unexpected application secret difference')
        conn = 'redis:6379,password='+raw['redis']+',abortConnect=false'
        legacy = dict(clean, ConnectionStrings__Redis=conn, Redis__ConnectionString=conn, REDIS_PASSWORD=raw['redis'])
        require(old.get('data') == {k:base64.b64encode(v.encode()).decode() for k,v in legacy.items()}, 'Unexpected legacy application secret difference')
        old['data'] = data
        kube.run('replace','-f','-', data=old)
    if 'redis' in raw:
        del raw['redis']
        candidate = path.with_name('.application-credentials-'+secrets.token_hex(8))
        json_new(candidate, raw)
        os.replace(candidate, path)
    print('Retired shared Redis deployment, Service, PVC and credential removed.', flush=True)


@step('Service secrets')
def ensure_secrets(c, state, kube):
    path = state / 'application-credentials.json'
    if not path.exists():
        existing = [kube.get('secret', name, c['namespace']) for name in ('taskforge-app-secrets', 'taskforge-s3-secrets', 'taskforge-sql-secrets')]
        require(not any(existing), 'Existing credentials require the original private application-credentials.json; no regeneration')
        json_new(path, {key: secrets.token_hex(48 if key == 'jwt' else 32) for key in
                       ('jwt', 'internal', 'rabbit', 's3Access', 's3Secret', 's3Admin', 'sqlPostgres', 'sqlMysql', 'sqlMarker')})
    private_file(path)
    raw = json.loads(path.read_text())
    for name, values in secret_values(c, raw).items():
        if name == 'taskforge-app-secrets' and 'redis' in raw:
            old = kube.get('secret', name, c['namespace'])
            connection = 'redis:6379,password=' + raw['redis'] + ',abortConnect=false'
            legacy = dict(values, ConnectionStrings__Redis=connection, Redis__ConnectionString=connection, REDIS_PASSWORD=raw['redis'])
            encoded = {k: base64.b64encode(v.encode()).decode() for k,v in legacy.items()}
            if old and owned(c, old) and old.get('data') == encoded:
                continue # keep legacy credential until all new APIs are ready
        ensure_secret(c, kube, name, values)
    ensure_energy_secret(c, state, kube)
    ensure_node_cache_secret(c, state, kube)
    key = state / 'code-analyzer-private.pem'
    if not key.exists():
        require(not kube.get('secret', 'taskforge-code-analyzer-private', c['namespace'])
                and not kube.get('secret', 'taskforge-code-analyzer-public', c['namespace']),
                'Restore the original execution signing key; no automatic key rotation')
        with tempfile.TemporaryDirectory(dir=state) as temporary:
            candidate = Path(temporary) / 'key.pem'
            subprocess.run(['openssl', 'genpkey', '-algorithm', 'RSA', '-pkeyopt', 'rsa_keygen_bits:3072', '-out', str(candidate)],
                           check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            candidate.chmod(0o600)
            os.link(candidate, key)
    private_file(key)
    subprocess.run(['openssl', 'pkey', '-in', str(key), '-check', '-noout'], check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    public = subprocess.check_output(['openssl', 'pkey', '-in', str(key), '-pubout'], stderr=subprocess.DEVNULL).decode()
    import re
    description = subprocess.check_output(['openssl', 'pkey', '-pubin', '-text', '-noout'], input=public.encode(), stderr=subprocess.DEVNULL)
    bits = re.search(rb'Public-Key: \((\d+) bit\)', description)
    require(bits and int(bits[1]) >= 3072 and b'Modulus:' in description, 'Execution signing key must be RSA >=3072 bits')
    ensure_secret(c, kube, 'taskforge-code-analyzer-private', {'private.pem': key.read_text()})
    ensure_secret(c, kube, 'taskforge-code-analyzer-public', {'public.pem': public})


def resources(path):
    return [json.loads(part) for part in path.read_text().strip().split('\n---\n') if part.strip()]


def render_application(c, images_path, out, kube=None):
    images = image_map(images_path)
    config = copy.deepcopy(c)
    config['releaseId'] = release_id(images)
    config['apiAccess'] = live_api_access(c, kube) if kube else api_access(c)
    require(not out.exists() or not any(out.iterdir()), 'Render destination must be empty')
    out.mkdir(mode=0o700, parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory() as temporary:
        runtime = Path(temporary) / 'cluster.json'
        runtime.write_text(json.dumps(config))
        subprocess.run(['node', str(GENERATOR), str(runtime), str(images_path), str(out)], check=True, env=environment(c))
    # Scope every object (including cluster RBAC) to the same installation.
    for filename in STAGES:
        values = resources(out / filename)
        for value in values:
            value['metadata'].setdefault('annotations', {})[CLUSTER_LABEL] = c['clusterId']
            if value['kind'] == 'Namespace':
                value['metadata'].setdefault('labels', {})[OWNER_LABEL] = OWNER
        (out / filename).write_text('\n---\n'.join(json.dumps(v, indent=2) for v in values) + '\n')
    return config


@step('Render and validate')
def render(c, images_path, out, kube=None):
    config = render_application(c, images_path, out, kube)
    subprocess.run([sys.executable, str(database_manager(c)), 'render', str(write_render_config(c, out)), str(out / 'database')], check=True, env=environment(c))
    return config


def write_render_config(c, out):
    path = out / 'cluster.json'
    path.write_text(json.dumps(c, ensure_ascii=False, indent=2) + '\n')
    return path


@step('Node labels')
def reconcile_labels(c, kube):
    def update(node):
        with step('Labels / '+node['name']):
            kube.run('label', 'node', node['name'], *[f'{k}={v}' for k, v in node_labels(c, node).items()], '--overwrite')
    parallel(c['nodes'], update)


@step('Registry access')
def check_pull_secret(c, kube):
    name = c.get('imagePullSecret')
    if not name:
        return
    require(kube.get('namespace', c['namespace']), 'Prepare the owned namespace with database-init and provision the configured registry Secret before up')
    value = kube.get('secret', name, c['namespace'])
    require(value and value.get('type') == 'kubernetes.io/dockerconfigjson'
            and '.dockerconfigjson' in value.get('data', {}), 'Configured imagePullSecret is missing or not a Docker registry Secret')


def check_object_owner(c, kube, value):
    old = kube.get(value['kind'], value['metadata']['name'], value['metadata'].get('namespace'))
    if old:
        require(owned(c, old), 'Resource is not owned by this cluster: ' + value['kind'] + '/' + value['metadata']['name'])
    return old


def apply_stage(c, kube, path, *, maintenance_record=None):
    apply_values(c, kube, resources(path), maintenance_record=maintenance_record)


def apply_values(c, kube, values, *, maintenance_record=None, checked=False, wave=False):
    if not values:
        return
    if not checked:
        with step(f'Ownership / {len(values)} resources'):
            parallel(values, lambda value: check_object_owner(c, kube, value), limit=6)
    # Only disjoint application controllers may be applied concurrently.
    # Shared configuration, RBAC, network and persistent resources keep order.
    def apply(group):
        with step(f'Apply {len(group)} resources / '+group[0]['metadata']['name']):
            kube.apply({'apiVersion': 'v1', 'kind': 'List', 'items': group})
    if wave:
        parallel([values[i::3] for i in range(min(3, len(values)))], apply)
    else:
        apply(values)
    controllers = [value for value in values if value['kind'] in maintenance.CONTROLLERS]
    items = [(value['kind'].lower()+'/'+value['metadata']['name'], value) for value in controllers]
    if maintenance_record:
        maintenance.parallel_step(items, lambda value: maintenance.unpause_updated(c, kube, value, maintenance_record), 'Activating:')
    maintenance.parallel_step(items, lambda value: maintenance.wait_controller(c, kube, value), 'Waiting for:',
                              monitor=getattr(kube, 'monitor', None) if wave else None)


def application_startup_plan(values):
    """Validate the actual rendered application inventory, not a second topology."""
    controllers = [value for value in values if value['kind'] in maintenance.CONTROLLERS]
    by_name = {value['metadata']['name']: value for value in controllers}
    require(len(by_name) == len(controllers), 'Duplicate application controller name')
    require(all(value['kind'] in ('Deployment', 'DaemonSet') for value in controllers),
            'Unexpected persistent application controller')
    # Generator emits only active workloads. Reject a zero replica controller
    # here rather than accidentally satisfying another service's dependency.
    require(all(value['kind'] != 'Deployment' or value['spec'].get('replicas', 1) > 0
                for value in controllers), 'Inactive application controller in release plan')
    return [[by_name[name] for name in batch] for batch in maintenance.startup_batches(by_name)]


@step('Application rollout')
def apply_application(c, kube, values, *, maintenance_record=None):
    batches = application_startup_plan(values)
    with step(f'Application ownership / {len(values)} resources'):
        parallel(values, lambda value: check_object_owner(c, kube, value), limit=6)
    monitor = getattr(kube, 'monitor', None)
    if monitor:
        monitor.check()
    apply_values(c, kube, [v for v in values if v['kind'] not in maintenance.CONTROLLERS], checked=True)
    for index, batch in enumerate(batches, 1):
        with step(f'Application wave {index}/{len(batches)} ({len(batch)} controllers)'):
            if monitor:
                monitor.start_wave(v['metadata']['name'] for v in batch)
            # Refresh ownership when a preceding rollout may have taken minutes.
            apply_values(c, kube, batch, maintenance_record=maintenance_record, checked=index == 1, wave=True)


@step('Migrations')
def migrate(c, kube, path, *, selected=None):
    # Release-specific Jobs run once in ONE cluster. A completed Job is retained,
    # never deleted on every API-node deployment. Failed Jobs require inspection.
    for value in resources(path):
        require(value['kind'] == 'Job', 'Unexpected migration stage resource')
        app = value['metadata'].get('labels', {}).get('app')
        if selected is not None and app not in selected:
            continue
        name = value['metadata']['name']
        with step('Migration / '+name):
            old = check_object_owner(c, kube, value)
            if old:
                if old.get('status', {}).get('failed'):
                    print('Previous migration Job failed; logs follow.', flush=True)
                    try:
                        print(kube.run('-n', c['namespace'], 'logs', 'job/' + name, '--tail=200',
                                       '--all-containers=true', timeout=60), flush=True)
                    except ValueError:
                        pass
                    require(False, 'Migration Job failed; inspect before retrying: ' + name)
                if old.get('status', {}).get('succeeded'):
                    print('Already migrated: ' + name, flush=True)
                    continue
            else:
                kube.create(value)
            print('Migrating: ' + name, flush=True)
            try:
                kube.run('-n', c['namespace'], 'wait', '--for=condition=complete', 'job/' + name,
                         '--timeout=900s', timeout=920, request_timeout='0')
            except ValueError:
                print('Migration Job did not complete; logs follow.', flush=True)
                try:
                    print(kube.run('-n', c['namespace'], 'logs', 'job/' + name, '--tail=200',
                                   '--all-containers=true', timeout=60), flush=True)
                except ValueError:
                    pass
                raise


@step('Prune retired workloads')
def prune_workloads(c, kube, directory):
    desired = {(v['kind'], v['metadata']['name']) for path in STAGES for v in resources(directory / path)
               if v['kind'] in ('Deployment', 'DaemonSet')}
    current = kube.get('deployments,daemonsets', namespace=c['namespace'])
    for value in current['items']:
        identity = value['kind'], value['metadata']['name']
        if identity not in desired and owned(c, value) and identity != ('Deployment','redis'):
            print('Removing retired owned workload: ' + '/'.join(identity), flush=True)
            kube.run('-n', c['namespace'], 'delete', '/'.join(identity), '--wait=true', timeout=120)


@step('Read EF schema')
def read_schema(c, config_path):
    raw = subprocess.check_output([sys.executable, str(database_manager(c)), 'schema-status', str(config_path)], env=environment(c))
    status = json.loads(raw)
    require(isinstance(status, dict) and set(status) == set(SERVICES)
            and all(value in ('empty', 'current', 'deferred', 'additive') for value in status.values()),
            'Unexpected database schema status')
    return status


def terminal_job(job):
    status = job.get('status', {})
    return not status.get('active') and any(c.get('status') == 'True' and c.get('type') in ('Complete', 'Failed')
                                             for c in status.get('conditions', []))


def no_active_jobs(c, kube):
    jobs = kube.get('jobs', namespace=c['namespace'])
    require(jobs is not None, 'Cannot inspect migration and application Jobs')
    require(all(terminal_job(job) for job in jobs['items']), 'Active or unclassified Job; finish it before a release transition')


def release_record(c, kube):
    old = kube.get('configmap', 'taskforge-release', c['namespace'])
    if old:
        require(owned(c, old), 'Release record belongs to another installation')
        value = json.loads(old['data']['release.json'])
        require(value['releaseId'] == release_id(value['images']), 'Invalid release record')
        return value
    return None


@step('Save verified release')
def save_release(c, kube, images, pending):
    record = {'releaseId': release_id(images), 'images': images,
              'schemaContractsPending': {s: CONTRACTS[s]['migration'] for s in pending}}
    release_record(c, kube)
    kube.apply({'apiVersion': 'v1', 'kind': 'ConfigMap', 'metadata': {'name': 'taskforge-release', 'namespace': c['namespace'],
                'annotations': {CLUSTER_LABEL: c['clusterId']}}, 'data': {'release.json': json.dumps(record, sort_keys=True)}})


@step('Migration plan')
def schema_plan(c, kube, directory, status, *, existing_release):
    jobs = resources(directory / STAGES[1])
    apps = {job['metadata']['labels']['app'] for job in jobs}
    active = {s for s in SERVICES if s+'-api' in apps}
    require(active == set(SERVICES) - (set() if c.get('minecraftEnabled') else {'minecraft'}),
            'Unexpected migration Job inventory')
    require(all(status[s] != 'deferred' or s in active for s in SERVICES), 'Deferred migration for inactive service')
    pending = {s for s in active if status[s] == 'deferred'}
    empty = {s for s in active if status[s] == 'empty'}
    if empty:
        require(not existing_release, 'Existing release has an empty active service database; refuse automatic schema initialization')
        require(not pending, 'Mixed empty and transitional schemas; review initialization separately')
        # Never mistake an empty or partially initialized schema for permission to
        # migrate under a running application. On first install/retry only infra
        # and terminal migration Jobs may be present.
        infra = {v['metadata']['name'] for v in resources(directory / STAGES[0])
                 if v['kind'] in ('Deployment', 'StatefulSet', 'DaemonSet')}
        live = kube.get('deployments,daemonsets', namespace=c['namespace'])
        require(live is not None and all(v['metadata']['name'] in infra for v in live['items']),
                'Existing application controllers with empty databases; stop and inspect before initialization')
    return {s+'-api' for s in empty | {s for s in active if status[s]=='additive'}}, pending


def rollout_backup_identity(c, record, universe, backup_path, accept_test_data_loss):
    require((backup_path is not None) != accept_test_data_loss,
            'Choose --backup PATH or explicitly --accept-test-data-loss for a disposable test cluster')
    if accept_test_data_loss:
        print('TEST CLUSTER: operator accepted data loss; skipping backup and restore rehearsal.', flush=True)
        return {'backupMode': 'test-no-backup', 'backupSha256': None}
    import backup
    backup.verified(c, backup_path, record, universe)
    return {'backupMode': 'verified',
            'backupSha256': backup.transfer.hash_file(Path(backup_path).expanduser()/'manifest.json')}


def require_same_backup(record, identity):
    require(record.get('backupMode', 'verified') == identity['backupMode']
            and 'backupSha256' in record and record['backupSha256'] == identity['backupSha256'],
            'Retry must use the same backup policy and verified backup (if required)')


@step('tf up')
def up(c, config_path, state, images_path, *, backup_path=None, accept_test_data_loss=False, retire_shared_redis=False, replicate_files=False):
    for name in ('kubectl', 'helm', 'node', 'openssl'):
        require(shutil.which(name), 'Missing operator tool: ' + name)
    images = image_map(images_path)
    require(all('sha256:' + '0' * 64 not in value for value in c['sqlImages'].values()), 'Resolve student SQL image digests with tf release before deployment')
    kube = Kube(c)
    with tempfile.TemporaryDirectory(prefix='render-', dir=state) as temporary:
        directory = Path(temporary)
        render(c, images_path, directory)
        if (ROOT / 'services').exists():
            validate_contract_source(ROOT)
        application_values = resources(directory / STAGES[2]) + resources(directory / STAGES[3])
        application_startup_plan(application_values)
        guard(c, state, kube, allow_unbound=True)
        live_api_access(c, kube)
        check_pull_secret(c, kube)
        with step('Release inventory and storage preflight'):
            prior = release_record(c, kube) if kube.get('namespace', c['namespace']) else None
            marker, maintenance_record = (maintenance.read(c, kube) if kube.get('namespace', c['namespace']) else (None, None))
            require(not (maintenance_record or {}).get('isolationUniverse'), 'Finish emergency isolation before up')
            if kube.get('namespace', c['namespace']):
                no_active_jobs(c, kube)
            infra_values = resources(directory / STAGES[0])
            replication = storage.preflight(c, kube, infra_values, prior, maintenance_record, replicate_files)
            local_cache = any(v['kind']=='Service' and v['metadata']['name']=='node-cache-redis' for v in resources(directory/STAGES[0]))
            legacy_redis = retired_redis(c, kube) if local_cache and prior else []
            if local_cache:
                require(not retire_shared_redis or maintenance_record, '--retire-shared-redis requires active drained maintenance')
                from schema_transition import validate_redis_migrations
                validate_redis_migrations(ROOT)
            if legacy_redis:
                require(retire_shared_redis and maintenance_record, 'Shared Redis replacement requires drained maintenance and --retire-shared-redis (old sessions/tickets are discarded)')
                if maintenance_record['phase'] == 'paused':
                    require(all(images.get(s+'-api') != prior['images'].get(s+'-api') for s in SERVICES if s != 'minecraft' or c.get('minecraftEnabled')),
                            'Every active API must use a new compatible image before retiring shared Redis')
        db = kube.get('configmap', database_state_name(c), c['dbNamespace']) if kube.get('namespace', c['dbNamespace']) else None
        before = None
        if db:
            require(owned(c, db), 'Database state belongs to another installation')
            if db['data']['phase'] == 'ready':
                before = read_schema(c, config_path)
                schema_plan(c, kube, directory, before, existing_release=prior)
        require(not prior or before is not None, 'Existing release has no verified ready database state')
        if before and 'additive' in before.values():
            require(prior and maintenance_record and retire_shared_redis, 'Reviewed Redis replacement migrations require drained maintenance and --retire-shared-redis')
        if before and 'deferred' in before.values():
            already_compatible = prior and prior['images'] == images and prior.get('schemaContractsPending') == {
                service: CONTRACTS[service]['migration'] for service in SERVICES if before[service] == 'deferred'}
            require(not prior or already_compatible or maintenance_record,
                    'Destructive schema contract pending: enter drained maintenance, then tf up --backup PATH (or --accept-test-data-loss on a disposable test cluster)')
            if not prior:
                live = kube.get('deployments,daemonsets', namespace=c['namespace'])
                require(live is not None and all(v['metadata']['name'] in maintenance.infrastructure(c) for v in live['items']),
                        'Unrecorded existing application with pending contract; refuse upgrade')
        require(not (backup_path is not None and accept_test_data_loss), 'Backup and test data loss options are mutually exclusive')
        require(bool(backup_path is not None or accept_test_data_loss) == bool(maintenance_record),
                'Active maintenance requires --backup PATH or --accept-test-data-loss; neither option is valid without the maintenance fence')
        if maintenance_record:
            require(c['database']['engine'] == 'yugabyte',
                    'Database maintenance and backup orchestration is not migrated to PostgreSQL yet; do not run it against pgEdge')
            import backup
            require(before is not None and all(before[s] == old or maintenance_record['phase']=='updating' and old=='additive' and before[s]=='current' for s,old in maintenance_record['schema'].items()) and not any(
                before[s] == 'empty' for s in SERVICES if s != 'minecraft' or c.get('minecraftEnabled')),
                'Maintenance release must retain the existing compatible schema')
            phase = maintenance_record['phase']
            require(phase in ('paused', 'updating'), 'Finish or inspect the current maintenance operation before up')
            if phase == 'paused':
                require(prior == maintenance_record['release'], 'Installed release changed during maintenance')
                backup.check_fence(c, kube, maintenance_record)
            else:
                require(maintenance_record.get('targetRelease') == release_id(images)
                        and (prior == maintenance_record['release'] or prior and prior['images'] == images),
                        'Interrupted rollout may only retry its exact target release')
            if accept_test_data_loss:
                require(backup.target.verify_cluster(c) == db['data']['universeUuid'], 'Database universe changed during maintenance')
            identity = rollout_backup_identity(c, maintenance_record, db['data']['universeUuid'], backup_path, accept_test_data_loss)
            if phase == 'updating':
                require_same_backup(maintenance_record, identity)
                require(bool(maintenance_record.get('retireSharedRedis')) == retire_shared_redis, 'Retry must preserve the Redis cutover decision')
                require(bool(maintenance_record.get('replicateFiles')) == replicate_files, 'Retry must preserve the file replication cutover decision')
            else:
                maintenance_record.update(phase='updating', targetRelease=release_id(images), **identity)
                if retire_shared_redis: maintenance_record['retireSharedRedis'] = True
                if replicate_files: maintenance_record['replicateFiles'] = True
                maintenance.write(c, kube, maintenance_record, marker)
        guard(c, state, kube, initialize=True)
        reconcile_labels(c, kube)
        ensure_secrets(c, state, kube)
        with step('Three-primary PostgreSQL preparation' if c['database']['engine'] == 'pgedge' else 'RF3 database preparation'):
            subprocess.run([sys.executable, str(database_manager(c)), 'ensure', str(config_path), str(state / 'db-credentials.json')],
                           check=True, env=environment(c))
        actual = read_schema(c, config_path)
        require(before is None or actual == before, 'Database schema changed during release preparation')
        selected, pending = schema_plan(c, kube, directory, actual, existing_release=prior)
        with step('Infrastructure rollout'):
            if replication:
                apply_stage(c, kube, directory / STAGES[0])
            else:
                storage.bootstrap(c, kube, infra_values, lambda values: apply_values(c, kube, values))
        if selected:
            migrate(c, kube, directory / STAGES[1], selected=selected)
        if pending:
            print('DEFERRED destructive schema contracts: '+', '.join(CONTRACTS[s]['migration'] for s in sorted(pending)), flush=True)
            print('Retaining old tables. Updating application code without applying these migrations.', flush=True)
        apply_application(c, kube, application_values, maintenance_record=maintenance_record)
        prune_workloads(c, kube, directory)
        with step('Verify PostgreSQL primaries and local logins' if c['database']['engine'] == 'pgedge' else 'Verify RF3 and logins'):
            subprocess.run([sys.executable, str(database_manager(c)), 'verify', str(config_path), str(state / 'db-credentials.json')],
                           check=True, env=environment(c))
        final = read_schema(c, config_path)
        expected = dict(actual)
        for s in SERVICES:
            if s+'-api' in selected:
                expected[s] = 'current'
        require(final == expected, 'Unexpected schema state after release; do not mark release complete')
        if getattr(kube, 'monitor', None):
            kube.monitor.check()
        if local_cache and retire_shared_redis:
            retire_redis(c, state, kube)
        save_release(c, kube, images, pending)
        if maintenance_record:
            kube.run('-n', c['namespace'], 'delete', 'configmap/'+maintenance.NAME, '--wait=true')
    print('Application release applied to ONE Kubernetes cluster. Application rollouts and database logins passed.')
    if pending:
        print('Schema contract remains pending. Do not remove the old table manually. Complete the reviewed schema-finalize procedure first.')
    print('Functional user journeys and node-loss recovery remain separate live checks.')


@step('tf schema-finalize')
def schema_finalize(c, config_path, state, images_path, backup_path=None, *, accept_test_data_loss=False):
    require(c['database']['engine'] == 'yugabyte',
            'Yugabyte schema-finalize is unavailable for pgEdge; PostgreSQL maintenance tooling is a separate migration stage')
    import backup
    images = image_map(images_path)
    kube = Kube(c)
    guard(c, state, kube, initialize=False)
    marker, record = maintenance.read(c, kube)
    require(record and not record.get('isolationUniverse') and record['phase'] in ('paused', 'contracting'), 'Enter drained maintenance before finalizing a schema contract')
    prior = release_record(c, kube)
    require('additive' not in record['schema'].values(), 'Deploy the additive Redis replacement before finalizing a destructive contract')
    pending = {service: CONTRACTS[service]['migration'] for service in SERVICES if record['schema'][service] == 'deferred'}
    require(pending and record['release']['images'] == images and record['release'].get('schemaContractsPending') == pending,
            'Deploy the compatible application release first; cannot finalize against old images')
    completed_record = dict(record['release'], schemaContractsPending={})
    require(prior == record['release'] or record['phase'] == 'contracting' and prior == completed_record,
            'Installed release differs from maintenance release')
    maintenance.assert_fenced(c, kube, record)
    backup.no_database_sessions(c)
    backup.require_empty_broker(c, kube)
    universe = backup.target.verify_cluster(c)
    identity = rollout_backup_identity(c, record, universe, backup_path, accept_test_data_loss)
    before = read_schema(c, config_path)
    expected = dict(record['schema'], **{s: 'current' for s in pending})
    require(before == record['schema'] or record['phase'] == 'contracting' and before == expected,
            'Unexpected live schema state; inspect before retrying')
    with tempfile.TemporaryDirectory(prefix='contract-', dir=state) as temporary:
        directory = Path(temporary)
        render(c, images_path, directory)
        if (ROOT / 'services').exists():
            validate_contract_source(ROOT)
        desired = {v['metadata']['name']: v for stage in STAGES[2:] for v in resources(directory/stage)
                   if v['kind'] in ('Deployment', 'DaemonSet')}
        require(set(desired) == set(record['paused']), 'Compatible application controller inventory differs')
        actual = maintenance.live_controllers(c, kube)
        for name, value in desired.items():
            live = actual[name]
            for key in ('containers', 'initContainers'):
                pairs = lambda v: [(x['name'], x['image']) for x in v['spec']['template']['spec'].get(key, [])]
                require(pairs(live) == pairs(value), 'Old or unexpected controller image: '+name)
            require(live['spec']['template']['metadata'].get('labels', {}).get('taskforge.io/release') ==
                    value['spec']['template']['metadata'].get('labels', {}).get('taskforge.io/release'),
                    'Old or unexpected controller release: '+name)
        if record['phase'] == 'paused':
            record.update(phase='contracting', **identity)
            maintenance.write(c, kube, record, marker)
        else:
            require_same_backup(record, identity)
        selected = {s+'-api' for s in pending}
        # Only the already-deployed release's previously deferred migration Job.
        # The fence stays in place even if migration fails or the operator exits.
        migrate(c, kube, directory / STAGES[1], selected=selected)
        require(read_schema(c, config_path) == expected, 'Contract Job did not reach the exact target schema')
        maintenance.assert_fenced(c, kube, record)
        backup.no_database_sessions(c)
        backup.require_empty_broker(c, kube)
        save_release(c, kube, images, set())
        marker, record = maintenance.read(c, kube)
        record.update(phase='contract-complete', schema=expected, release=completed_record)
        maintenance.write(c, kube, record, marker)
    print('Schema contract complete. Review the migration and run tf maintenance resume. No automatic rollback or restore was attempted.')


def registry_digest(repository, reference):
    token_url = 'https://auth.docker.io/token?' + urlencode({'service': 'registry.docker.io', 'scope': f'repository:library/{repository}:pull'})
    with urlopen(token_url, timeout=30) as response:
        token = json.load(response)['token']
    request = Request(f'https://registry-1.docker.io/v2/library/{repository}/manifests/{reference}', method='HEAD',
                      headers={'Authorization': 'Bearer ' + token, 'Accept': 'application/vnd.oci.image.index.v1+json, application/vnd.docker.distribution.manifest.list.v2+json'})
    with urlopen(request, timeout=30) as response:
        digest = response.headers.get('Docker-Content-Digest', '')
    import re
    require(re.fullmatch(r'sha256:[a-f0-9]{64}', digest), 'Registry did not return an immutable image digest')
    return repository + '@' + digest


@step('tf release')
def resolve_release(c, config_path, images_path):
    resolver = ROOT / 'infrastructure/k8s/taskforge-yugabyte/local/resolve-release-images.py'
    require((ROOT / '.git').exists() and resolver.exists(), 'Resolve releases from the current source Git checkout, then export to taskforge-deploy')
    with step('Resolve compatible CI images'):
        raw = subprocess.check_output([sys.executable, str(resolver), 'all-api'], cwd=ROOT, env=environment(c))
    images = {name: 'ghcr.io/pivasya/taskforge-k3s-lab/' + name + ':' + sha for name, sha in json.loads(raw).items()}
    image_tmp = images_path.with_name('.images-' + secrets.token_hex(8))
    json_new(image_tmp, images)
    try:
        image_map(image_tmp)
        # SQL runtime identities are preserved on reruns, never moved by a
        # new application release. Placeholder values exist only before init.
        original = json.loads(config_path.read_text())
        changed = False
        for engine, tag in (('postgres', '18-bookworm'), ('mysql', 'sha256:f7a8e140a7d6d1e6e0c99eeb0489c50a186ee4ac44ff55323a176529b9a43d33')):
            if 'sha256:' + '0' * 64 in original['sqlImages'][engine]:
                with step('Resolve SQL runtime / '+engine):
                    original['sqlImages'][engine] = registry_digest(engine, tag)
                changed = True
        if changed:
            temp = config_path.with_name('.cluster-' + secrets.token_hex(8))
            json_new(temp, original)
            os.replace(temp, config_path)
        os.replace(image_tmp, images_path)
    finally:
        image_tmp.unlink(missing_ok=True)
    print(f'Resolved {len(images)} images from successful compatible CI jobs. Release {release_id(images)}')


def export_bundle(c, config_path, images_path, destination, code_only=False):
    require(not destination.exists(), 'Export destination already exists')
    if not code_only:
        image_map(images_path)
    destination.mkdir(parents=True)
    # Export an explicit runtime allowlist, never an entire operator directory.
    # A misplaced config, kubeconfig, lock, credential file or rendered Secret
    # must not enter a published deploy bundle, even from a dirty source tree.
    paths = ['devops/cluster/' + name for name in
             ('tf', 'tf.py', 'config.py', 'bootstrap.py', 'install-node.py', 'cluster.example.json', 'README.md', 'maintenance.py', 'backup.py', 'storage.py', 'database_catalog.py', 'rollout_watch.py')]
    paths += ['tools/k3s/manifest.mjs', 'tools/k3s/local/generate.mjs', 'tools/k3s/cluster/generate.mjs',
             'infrastructure/sql/postgres-init/10-sandbox-guard.sh', 'infrastructure/sql/mysql-init/10-sandbox-guard.sh',
             'infrastructure/k8s/pgedge/cluster/manage.py',
             'infrastructure/k8s/taskforge-yugabyte/local/rabbitmq-volume-guard.sh',
             'infrastructure/k8s/taskforge-yugabyte/cluster/manage.py',
             'infrastructure/k8s/taskforge-yugabyte/cluster/migrate.py',
             'infrastructure/k8s/taskforge-yugabyte/cluster/README.md',
             'infrastructure/k8s/taskforge-yugabyte/deploy_progress.py',
             'infrastructure/k8s/taskforge-yugabyte/ysql_security.py',
             'infrastructure/k8s/taskforge-yugabyte/schema_transition.py',
             'infrastructure/k8s/taskforge-yugabyte/distributed/manage.py',
             'tools/database-splitter/table-ownership-map.json']
    for relative in paths:
        source, target = ROOT / relative, destination / relative
        require(source.is_file() and not source.is_symlink(), 'Missing regular export dependency: ' + relative)
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(source, target)
    if (ROOT / 'services').exists():
        validate_contract_source(ROOT)
        from schema_transition import validate_redis_migrations
        validate_redis_migrations(ROOT)
    catalog_path = destination / CATALOG
    catalog_path.parent.mkdir(parents=True, exist_ok=True)
    catalog_path.write_text(json.dumps(catalog(ROOT), indent=2) + '\n')
    if not code_only:
        shutil.copyfile(images_path, destination / 'images.json')
    else:
        (destination / 'RELEASE_REQUIRED.txt').write_text('This is deployment tooling only. Resolve and export a successful compatible image release from the source Git checkout before deployment. No images.json is fabricated.\n')
    # Topology has no secrets; private credentials, kubeconfig and state remain
    # outside the deploy repository. Operators install this reviewed config once.
    portable = json.loads(config_path.read_text())
    portable['kubeconfig'] = '~/.kube/taskforge.yaml'
    (destination / 'cluster.json').write_text(json.dumps(portable, ensure_ascii=False, indent=2) + '\n')
    (destination / 'tf').write_text('#!/usr/bin/env bash\nset -Eeuo pipefail\nexec "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/devops/cluster/tf" "$@"\n')
    (destination / 'tf').chmod(0o755)
    manifest = {str(p.relative_to(destination)): hashlib.sha256(p.read_bytes()).hexdigest()
                for p in sorted(destination.rglob('*')) if p.is_file()}
    (destination / 'bundle-manifest.json').write_text(json.dumps({'schemaVersion': 1, 'files': manifest}, indent=2) + '\n')
    print('Standalone deploy bundle: ' + str(destination))


def vpn_urls(c):
    return [(node['name'], f"http://{node['vpnAddress']}:{c['gatewayVpnPort']}")
            for node in c['nodes'] if node['roles']['fullApi']]


def check_vpn_gateway(name, url):
    # No system proxy, Kubernetes tunnel, redirect or authentication cookie.
    import http.client
    endpoint = urlsplit(url)
    conn = http.client.HTTPConnection(endpoint.hostname, endpoint.port, timeout=10)
    try:
        conn.request('GET', '/health/gateway')
        response = conn.getresponse()
        require(response.status == 200 and response.getheader('X-TaskForge-Gateway-Node') == name
                and response.read(64) == b'ok', 'VPN gateway did not identify expected node: '+name)
        conn.request('GET', '/')
        response = conn.getresponse()
        require(response.status == 200 and response.getheader('X-TaskForge-Gateway-Node') == name,
                'VPN gateway frontend did not return HTTP 200 on expected node: '+name)
    except (OSError, http.client.HTTPException):
        raise ValueError('Direct VPN gateway is unreachable: '+url+'; inspect VPN/CNI/firewall, then retry vpn-access') from None
    finally:
        conn.close()
    print('PASS: direct VPN gateway '+name+' '+url, flush=True)


def vpn_access(c, config_path, state, port):
    """Change only the edge of the recorded release; no DB or API rollout."""
    private_file(config_path)
    raw = json.loads(config_path.read_text())
    require(raw.get('gatewayVpnPort', port) == port, 'VPN port already configured; do not silently change its origin')
    raw['gatewayVpnPort'] = port
    desired = validate(raw)
    kube = Kube(c)
    guard(c, state, kube, initialize=False)
    require(not kube.get('configmap', maintenance.NAME, c['namespace']), 'Maintenance is active; finish it before changing ingress')
    prior = release_record(c, kube)
    require(prior is not None, 'Deploy an application release before enabling VPN access')
    with tempfile.TemporaryDirectory() as temp:
        folder = Path(temp)
        images = folder / 'images.json'
        json_new(images, prior['images'])
        render_application(desired, images, folder / 'rendered', kube)
        manifest = folder / 'rendered'
        selected = [v for v in resources(manifest / STAGES[0]) if v['kind'] == 'NetworkPolicy' and v['metadata']['name'] == 'gateway-vpn-ingress']
        selected += [v for v in resources(manifest / STAGES[3]) if
                     (v['kind'] == 'DaemonSet' and v['metadata']['name'].startswith('local-gateway--'))
                     or (v['kind'] == 'ConfigMap' and v['metadata']['name'].startswith('local-gateway-config--'))]
        # Apply the existing native local-first preference to ordinary services;
        # leave strict Local YSQL/energy endpoints, runners and other infra alone.
        selected += [v for stage in STAGES[2:] for v in resources(manifest / stage)
                     if v['kind'] == 'Service' and v['spec'].get('trafficDistribution') == 'PreferSameNode'
                     and (v['metadata']['name'] in {s+'-api' for s in SERVICES} | {'front', 'local-gateway'})]
        edges = [v for v in selected if v['kind'] == 'DaemonSet']
        require(len(edges) == len(vpn_urls(desired)), 'VPN gateway inventory differs from full API nodes')
        old = kube.get('daemonset', 'local-gateway', c['namespace'])
        require(not old or owned(c, old), 'Foreign legacy gateway; refuse replacement')
        for v in selected:
            existing = check_object_owner(c, kube, v)
            if v['kind'] == 'Service':
                require(existing and existing['spec'].get('type', 'ClusterIP') == 'ClusterIP',
                        'VPN access requires the existing private application Services')
        bundle = {'apiVersion': 'v1', 'kind': 'List', 'items': selected}
        kube.run('apply', '--dry-run=server', '-f', '-', data=bundle, timeout=120, request_timeout='60s')
        # Persist desired topology before changing workloads. Interrupted runs
        # can repeat this exact command; existing gateways are left intact until
        # all new edges have passed their direct node-specific HTTP check.
        if 'gatewayVpnPort' not in c:
            candidate = config_path.with_name('.cluster-'+secrets.token_hex(8))
            json_new(candidate, raw)
            try:
                os.replace(candidate, config_path)
            finally:
                candidate.unlink(missing_ok=True)
        kube.apply(bundle)
        for edge in edges:
            name = edge['metadata']['name']
            kube.run('-n', c['namespace'], 'rollout', 'status', 'daemonset/'+name,
                     '--timeout=180s', timeout=200, request_timeout='0')
            active = kube.get('daemonset', name, c['namespace'])
            require(active.get('status', {}).get('desiredNumberScheduled') == 1,
                    'VPN gateway must have exactly one eligible node: '+name)
        for name, url in vpn_urls(desired):
            check_vpn_gateway(name, url)
        if old:
            kube.run('-n', c['namespace'], 'delete', 'daemonset/local-gateway', '--wait=true', timeout=120)
    print('VPN access enabled. Only gateway resources and ordinary Service routing were applied; no application image or DB changes.')
    return desired


def route_status(c, kube):
    """Inspect real EndpointSlice hints rather than assuming manifest intent."""
    services = kube.get('services', namespace=c['namespace'])['items']
    slices = kube.get('endpointslices', namespace=c['namespace'])['items']
    names = {s+'-api' for s in SERVICES if s != 'minecraft' or c.get('minecraftEnabled')} | {'front', 'local-gateway'}
    by_name = {s['metadata']['name']: s for s in services}
    full = {n['name'] for n in c['nodes'] if n['roles']['fullApi']}
    ok = True
    for name in sorted(names):
        s = by_name.get(name)
        endpoints = [e for item in slices if item['metadata'].get('labels', {}).get('kubernetes.io/service-name') == name
                     for e in item.get('endpoints', []) if e.get('conditions', {}).get('ready', True) is not False
                     and e.get('conditions', {}).get('terminating') is not True]
        spec = s['spec'] if s else {}
        policy = spec.get('trafficDistribution') == 'PreferSameNode' and spec.get('internalTrafficPolicy', 'Cluster') == 'Cluster' and spec.get('sessionAffinity', 'None') == 'None'
        ready = {e.get('nodeName') for e in endpoints}
        hints = bool(endpoints) and all(e.get('nodeName') in full and
                    {h['name'] for h in e.get('hints', {}).get('forNodes', [])} == {e['nodeName']} for e in endpoints)
        ok = ok and policy and hints
        missing = full-ready
        print(f"{name}: ready={','.join(sorted(n for n in ready if n)) or '-'} "
              f"fallback={','.join(sorted(missing)) or '-'} policy={'OK' if policy else 'BAD'} hints={'OK' if hints else 'MISSING/INVALID'}")
    require(ok, 'Service locality is not verified: inspect flagged policies/hints before relying on same-node routing')
    print('Ready endpoint hints verified. This is a snapshot, not proof of every request or existing TCP connection.')


def trace_route(c, kube, trace, since='10m'):
    """Reconstruct actual node hops from metadata-only gateway/API logs."""
    import re
    require(re.fullmatch(r'[0-9a-f]{32}', trace), 'Trace must be the 32 hex characters returned by an API')
    require(re.fullmatch(r'[1-9][0-9]{0,2}[mh]', since), 'Use a bounded log window, e.g. 10m')
    pods = kube.get('pods', namespace=c['namespace'])['items']
    nodes = {p['metadata']['name']: p.get('spec', {}).get('nodeName', '?') for p in pods}
    apps = sorted({s+'-api' for s in SERVICES} | {'local-gateway'})
    logs = kube.run('-n', c['namespace'], 'logs', '-l', 'app in ('+','.join(apps)+')',
                    '--prefix=true', '--since='+since, '--tail=-1', timeout=120, request_timeout='90s')
    summaries, children, gateways = {}, {}, {}
    for line in logs.splitlines():
        match = re.match(r'^\[pod/([^/]+)/[^\]]+\]', line)
        if not match:
            continue
        pod = match.group(1)
        marker = next((v for v in ('TFPERF SUMMARY ', 'TFPERF OP ', 'TFDBG GATEWAY ') if v in line), None)
        if not marker:
            continue
        fields = dict(re.findall(r'(\w+)=([^\s]+)', line.split(marker, 1)[1]))
        key = fields.get('trace', '')
        if not re.fullmatch(r'[0-9a-f]{32}', key):
            continue
        if marker == 'TFPERF SUMMARY ':
            summaries[key] = (pod, fields)
        elif marker == 'TFPERF OP ' and fields.get('kind') == 'http.headers':
            child = fields.get('child', '')
            if re.fullmatch(r'[0-9a-f]{32}', child):
                children.setdefault(key, []).append((child, fields.get('peer', '?')))
        elif marker == 'TFDBG GATEWAY ':
            gateways[key] = (pod, fields)
    require(trace in summaries or trace in gateways, 'Trace not found in current Pod logs; increase --since or reproduce the request')
    seen = set()
    def visit(key, parent=None, depth=0, peer='?'):
        prefix = '  '*depth
        if key in seen:
            return
        seen.add(key)
        if key not in summaries:
            print(prefix+f'{peer}: {key} (child summary unavailable)')
            return
        pod, fields = summaries[key]
        node = nodes.get(pod, '?')
        cross = ' [CROSS-NODE]' if parent and '?' not in (parent, node) and parent != node else ''
        print(prefix+f"{fields.get('service','?')} {fields.get('method','?')} {fields.get('route','?')} "
              f"node={node} pod={pod} status={fields.get('status','?')} durationMs={fields.get('durationMs','?')}{cross}")
        for child, target in children.get(key, []):
            visit(child, node, depth+1, target)
    parent = None
    if trace in gateways:
        pod, fields = gateways[trace]
        parent = nodes.get(pod, '?')
        print(f"gateway node={parent} pod={pod} requestSeconds={fields.get('request_time','?')}")
    else:
        print('Gateway log unavailable for this trace')
    visit(trace, parent, 1)
    print('CROSS-NODE marks actual remote API hops, not a proof of historical readiness or the cause of fallback.')


def open_site(c):
    if c.get('gatewayVpnPort'):
        for name, url in vpn_urls(c):
            print(name+' '+url)
        return
    public = urlsplit(c['publicUrl'])
    require(public.scheme == 'http' and public.hostname in ('127.0.0.1', 'localhost'),
            'Local serving requires publicUrl=http://127.0.0.1:PORT; external ingress is configured separately')
    port = public.port or 80
    require(1024 <= port <= 65535, 'Use an unprivileged local HTTP port')
    print(f'Opening {c["publicUrl"]}; keep this terminal open. Ctrl+C stops only the port-forward.', flush=True)
    subprocess.run(['kubectl', '--kubeconfig', c['kubeconfig'], '-n', c['namespace'], 'port-forward',
                    '--address=127.0.0.1', 'service/local-gateway', f'{port}:8080'], check=True, env=environment(c))


def handle_maintenance(c, config_path, kube, action, ack):
    require(c['database']['engine'] == 'yugabyte' or action == 'status',
            'Drained backup and schema maintenance has not yet been migrated to pgEdge')
    marker, record = maintenance.read(c, kube)
    if action == 'status':
        print('Maintenance: '+(record['phase'] if record else 'inactive')+
              (' (emergency isolation)' if (record or {}).get('isolationUniverse') else ''))
        return
    prior = release_record(c, kube)
    if action == 'isolate':
        # No SQL here. The CLI has already verified kubeconfig, cluster UID,
        # node membership, namespace ownership and the operator lock.
        state = kube.get('configmap', database_state_name(c), c['dbNamespace'])
        require(state and owned(c, state), 'Missing or foreign database state')
        data = state['data']
        require(data.get('phase') == 'ready' and data.get('universeUuid')
                and data.get('restoreState') != 'in-progress' and not data.get('catalogChange'),
                'Expected a pinned database without active restore or catalog transition')
        if record:
            # Failed resume can leave a normal drained marker with active
            # controllers. Reuse its saved inventory and known schema without SQL.
            require(record['phase'] in ('pausing', 'paused') and
                    record.get('isolationUniverse', data['universeUuid']) == data['universeUuid'],
                    'Existing maintenance cannot be re-fenced by isolate')
            maintenance.pause(c, kube, prior, record['schema'], ack=ack,
                              isolation=record.get('isolationUniverse'))
        else:
            maintenance.pause(c, kube, prior, None, ack=ack, isolation=data['universeUuid'])
        return
    require(action in ('enter', 'resume'), 'Invalid maintenance action')
    if action == 'enter':
        maintenance.pause(c, kube, prior, read_schema(c, config_path), ack=ack)
        return
    require(not ack, '--ack drained is only for maintenance enter or isolate')
    if (record or {}).get('isolationUniverse'):
        import database_catalog
        require(record['phase'] == 'paused' and record['release'] == prior,
                'Finish isolation first and preserve the installed release')
        maintenance.assert_fenced(c, kube, record)
        database_catalog.verify_recovery(config_path, kube, record['isolationUniverse'])
        schema = read_schema(c, config_path)
        require(all(v == 'current' for v in schema.values()) and not prior.get('schemaContractsPending'),
                'Emergency recovery requires a fully current schema and no pending contract')
        maintenance.assert_fenced(c, kube, record)
        record.pop('isolationUniverse')
        record['schema'] = schema
        maintenance.write(c, kube, record, marker)
    else:
        schema = read_schema(c, config_path)
    maintenance.resume(c, kube, prior, schema)


def main(argv=None):
    os.umask(0o077)
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--config', type=Path, default=DEFAULT)
    parser.add_argument('--images', type=Path)
    commands = parser.add_subparsers(dest='command', required=True)
    init = commands.add_parser('init', help='create persistent config once; no server changes')
    init.add_argument('--from', dest='source', type=Path, default=HERE / 'cluster.example.json')
    commands.add_parser('plan', help='show one-cluster topology without contacting hosts')
    show = commands.add_parser('render', help='render reviewable resources, no deployment')
    show.add_argument('out', type=Path)
    commands.add_parser('release', help='resolve compatible CI images in a source checkout')
    start = commands.add_parser('up', help='deploy to the already enrolled one-cluster target')
    start.add_argument('--retire-shared-redis', action='store_true', help='explicitly discard old Redis sessions/tickets and retire the shared cache after verified rollout')
    start.add_argument('--replicate-files', action='store_true', help='explicitly seed and verify per-node file replicas before switching the existing shared S3 Service; requires drained maintenance')
    start.add_argument('--serve', action='store_true', help='after rollout, list configured VPN sites or open the legacy loopback lab site')
    start_backup = start.add_mutually_exclusive_group()
    start_backup.add_argument('--backup', type=Path, help='verified backup for the active drained maintenance window')
    start_backup.add_argument('--accept-test-data-loss', action='store_true', help='skip backup only for a disposable test cluster; requires active drained maintenance')
    commands.add_parser('open', help='list direct VPN sites, or open the legacy loopback lab site')
    vpn = commands.add_parser('vpn-access', help='enable direct private VPN ingress for the installed release only')
    vpn.add_argument('--port', type=int, default=38180)
    commands.add_parser('routes', help='inspect current API endpoint readiness and same-node routing hints')
    trace = commands.add_parser('trace', help='show actual gateway and API node hops from a request trace')
    trace.add_argument('trace_id')
    trace.add_argument('--since', default='10m')
    commands.add_parser('files-status', help='inspect persistent file stores, local endpoints and sync workers')
    commands.add_parser('files-check', help='explicit full S3 object/byte comparison; no object writes or deletes')
    recover = commands.add_parser('files-recover', help='rebuild one per-node file store from healthy replicas; quarantines legacy resources')
    recover.add_argument('node', help='physical node whose file store should be recovered')
    recover.add_argument('--ack', required=True, choices=('quarantine-legacy',), help='acknowledge that legacy resources will be quarantined, not deleted')
    commands.add_parser('status', help='show all nodes and workloads through one Kubernetes API')
    catalogs = commands.add_parser('database-catalog', help='Yugabyte-only native YSQL catalog management')
    catalogs.add_argument('action', choices=('status', 'plan', 'measure', 'observe', 'apply', 'rollback'))
    commands.add_parser('database-read-policy', help='reapply and verify follower safe-time runtime settings without a database restart')
    commands.add_parser('schema-status', help='read actual EF history and schema compatibility without changing the cluster')
    maintain = commands.add_parser('maintenance', help='explicitly pause or resume owned application writers')
    maintain.add_argument('action', choices=('enter', 'isolate', 'resume', 'status'))
    maintain.add_argument('--ack', choices=('drained',))
    dump = commands.add_parser('database-backup', help='export all 11 service databases under the active maintenance fence')
    dump.add_argument('output', type=Path)
    rehearse = commands.add_parser('database-rehearse', help='restore and verify a backup in a new local disposable YugabyteDB')
    rehearse.add_argument('backup', type=Path)
    finalize = commands.add_parser('schema-finalize', help='apply only reviewed deferred contracts after compatible rollout')
    finalize_backup = finalize.add_mutually_exclusive_group(required=True)
    finalize_backup.add_argument('--backup', type=Path)
    finalize_backup.add_argument('--accept-test-data-loss', action='store_true', help='skip backup only for a disposable test cluster; old quota data will be lost')
    commands.add_parser('database-init', help='prepare the selected database engine without starting application workloads')
    restore = commands.add_parser('database-restore', help='restore a Yugabyte backup into the empty owned target')
    restore.add_argument('backup', type=Path)
    restore.add_argument('--ack', required=True, choices=('empty-target-writers-stopped',))
    bootstrap = commands.add_parser('bootstrap', help='install/join only clean hosts; never merge current clusters')
    bootstrap.add_argument('--node', help='join one new node from the same inventory')
    bootstrap.add_argument('--adopt-seed', action='store_true', help='register one explicitly reviewed, inactive existing server')
    bootstrap.add_argument('--expected-uid', help='exact reviewed kube-system UID for seed adoption')
    bootstrap.add_argument('--expected-ca-sha256', help='exact reviewed CA PEM SHA-256 for seed adoption')
    bootstrap.add_argument('--seed-proof-dir', type=Path, help='fresh private server configuration/datastore inspection')
    bootstrap.add_argument('--legacy-namespace', action='append', default=[], help='explicitly reviewed inactive legacy namespace; repeat as needed')
    bundle = commands.add_parser('export', help='export a deploy-only directory for taskforge-deploy/k3s')
    bundle.add_argument('out', type=Path)
    bundle.add_argument('--code-only', action='store_true', help='CI tooling artifact only; no fabricated image release')
    args = parser.parse_args(argv)
    args.config = args.config.expanduser().resolve()
    state = args.config.parent
    if args.command in ('bootstrap', 'up', 'database-init', 'database-restore', 'maintenance', 'database-backup', 'database-rehearse', 'schema-finalize', 'database-read-policy', 'database-catalog', 'vpn-access', 'files-check', 'files-recover'):
        require(not state.is_relative_to(ROOT), 'Keep the active configuration and credentials outside the source/deploy repository')
    require(not state.is_symlink(), 'Refusing a symlinked state directory')
    state.mkdir(mode=0o700, parents=True, exist_ok=True)
    require(state.stat().st_uid == os.getuid() and not state.stat().st_mode & 0o022, 'Configuration directory must be owned and not group/world writable')
    with (state / '.operator.lock').open('a') as lock:
        try:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            raise ValueError('Another TaskForge operation is active for this configuration')
        if args.command == 'init':
            import uuid
            data = json.loads(args.source.read_text())
            if args.source.resolve() == (HERE / 'cluster.example.json').resolve():
                data['clusterId'] = str(uuid.uuid4())
            # Validate BEFORE publishing persistent state. Exported config keeps
            # its identity so another management device reaches the same cluster.
            from config import validate
            validate(data)
            json_new(args.config, data)
            sibling_images = args.source.parent / 'images.json'
            if sibling_images.exists():
                json_new(state / 'images.json', image_map(sibling_images))
            print('Created ' + str(args.config) + '. Review node roles and addresses before bootstrap.')
            return 0
        c = load(args.config)
        images = (args.images or state / 'images.json').expanduser().resolve()
        if args.command == 'plan':
            print(f"ONE Kubernetes cluster: {c['clusterName']} -> {c['apiEndpoint']}")
            print(f"Namespaces: {c['namespace']} / {c['dbNamespace']}")
            for node in c['nodes']:
                print(node['name'] + ' ' + node['vpnAddress'] + ' ' + ','.join(k for k, v in node['roles'].items() if v))
            print('Persistent RabbitMQ and original file volume node: ' + c['storageNode'])
            print('Independent replicated file stores: ' + ', '.join(storage.nodes(c)))
            print('Existing independent clusters are not merged or uninstalled by these commands.')
            print('Geographically separated embedded-etcd servers need a separate latency/failure assessment; K3s recommends servers in one location.')
        elif args.command == 'render':
            render(c, images, args.out.resolve())
        elif args.command == 'release':
            resolve_release(c, args.config, images)
        elif args.command == 'bootstrap':
            from bootstrap import bootstrap_server, install
            if args.adopt_seed:
                require(not args.node and args.expected_uid and args.expected_ca_sha256 and args.seed_proof_dir,
                        'Seed adoption needs UID, CA fingerprint and fresh proof; it cannot join a node')
                adopt_seed(c, state, Kube(c), args.expected_uid, args.expected_ca_sha256,
                           args.seed_proof_dir, args.legacy_namespace)
                return 0
            require(not (args.expected_uid or args.expected_ca_sha256 or args.seed_proof_dir or args.legacy_namespace),
                    'Seed verification arguments require --adopt-seed')
            require(not Path(c['kubeconfig']).exists() or args.node, 'Existing kubeconfig is preserved; bootstrap a named new node only')
            require(Path(c['kubeconfig']).exists() or not (state / 'cluster-binding.json').exists(),
                    'Restore the bound kubeconfig before enrolling nodes; an existing cluster must not be reinitialized')
            if args.node and Path(c['kubeconfig']).exists():
                # A new node must join the already pinned parent cluster, never
                # an unrelated API that happens to know a similarly named token.
                prior = copy.deepcopy(c)
                actual_names = {n['metadata']['name'] for n in Kube(c).get('nodes')['items']}
                require(actual_names and args.node not in actual_names and actual_names <= {n['name'] for n in c['nodes']},
                        'New node is already registered, or Kubernetes contains unknown nodes')
                prior['nodes'] = [n for n in prior['nodes'] if n['name'] in actual_names]
                guard(prior, state, Kube(prior), allow_unbound=True)
            install(c, state, args.node)
        elif args.command == 'up':
            up(c, args.config, state, images, backup_path=args.backup, accept_test_data_loss=args.accept_test_data_loss, retire_shared_redis=args.retire_shared_redis, replicate_files=args.replicate_files)
        elif args.command == 'maintenance':
            kube = Kube(c)
            guard(c, state, kube, initialize=False)
            with step('tf maintenance '+args.action):
                handle_maintenance(c, args.config, kube, args.action, args.ack)
        elif args.command == 'database-backup':
            require(c['database']['engine'] == 'yugabyte', 'Database backup is not migrated to PostgreSQL yet')
            import backup
            kube = Kube(c)
            guard(c, state, kube, initialize=False)
            _, record = maintenance.read(c, kube)
            backup.export(c, kube, state/'db-credentials.json', args.output, record)
        elif args.command == 'database-rehearse':
            require(c['database']['engine'] == 'yugabyte', 'Yugabyte backup rehearsal is unavailable for pgEdge')
            import backup
            backup.rehearse(args.backup)
        elif args.command == 'schema-finalize':
            schema_finalize(c, args.config, state, images, args.backup, accept_test_data_loss=args.accept_test_data_loss)
        elif args.command == 'database-catalog':
            require(c['database']['engine'] == 'yugabyte', 'YSQL catalog management is unavailable for PostgreSQL')
            import database_catalog
            kube = Kube(c)
            guard(c, state, kube, initialize=False)
            with step('tf database-catalog '+args.action):
                database_catalog.operate(args.config, kube, args.action)
        elif args.command == 'database-read-policy':
            require(c['database']['engine'] == 'yugabyte', 'YSQL follower-read policy does not apply to PostgreSQL')
            guard(c, state, Kube(c), initialize=False)
            subprocess.check_call([sys.executable, str(YUGABYTE_DATABASE), 'follower-policy', str(args.config)], env=environment(c))
        elif args.command == 'schema-status':
            guard(c, state, Kube(c), initialize=False)
            print(json.dumps(read_schema(c, args.config), indent=2))
        elif args.command in ('files-status', 'files-check', 'files-recover'):
            kube = Kube(c)
            guard(c, state, kube, initialize=False)
            cfg = kube.get('configmap', 'taskforge-app-config', c['namespace'])
            require(cfg and owned(c, cfg), 'Application configuration missing or foreign')
            bucket = cfg['data']['S3__Bucket']
            if args.command == 'files-recover':
                require(not kube.get('configmap', maintenance.NAME, c['namespace']), 'Finish the existing maintenance operation before file recovery')
                no_active_jobs(c, kube)
                with tempfile.TemporaryDirectory(prefix='recover-render-', dir=state) as temporary:
                    directory = Path(temporary)
                    render(c, images, directory)
                    infra_values = resources(directory / STAGES[0])
                    storage.recover(c, kube, args.node, infra_values,
                                    lambda values: apply_values(c, kube, values),
                                    ack=args.ack == 'quarantine-legacy')
            else:
                storage.status(c, kube, bucket)
                if args.command == 'files-check':
                    require(not kube.get('configmap', maintenance.NAME, c['namespace']), 'Finish the existing maintenance operation before an independent file check')
                    no_active_jobs(c, kube)
                    storage.audit(c, kube, bucket, 'check')
        elif args.command == 'status':
            kube = Kube(c)
            guard(c, state, kube, initialize=False, allow_unbound=True)
            print(kube.run('get', 'nodes', '-o', 'wide'))
            for ns in (c['namespace'], c['dbNamespace']):
                print('\n' + ns)
                print(kube.run('-n', ns, 'get', 'pods', '-o', 'wide') if kube.get('namespace', ns) else 'Not deployed yet')
        elif args.command == 'vpn-access':
            c = vpn_access(c, args.config, state, args.port)
            open_site(c)
        elif args.command == 'routes':
            kube = Kube(c)
            guard(c, state, kube, initialize=False)
            route_status(c, kube)
        elif args.command == 'trace':
            kube = Kube(c)
            guard(c, state, kube, initialize=False)
            trace_route(c, kube, args.trace_id, args.since)
        elif args.command == 'open':
            guard(c, state, Kube(c), initialize=False)
        elif args.command in ('database-init', 'database-restore'):
            require(args.command != 'database-restore' or c['database']['engine'] == 'yugabyte',
                    'Yugabyte database restore is unavailable for pgEdge; no automatic cross-engine data import is performed')
            kube = Kube(c)
            guard(c, state, kube, initialize=args.command == 'database-init')
            if args.command == 'database-init':
                require(not kube.get('configmap', maintenance.NAME, c['namespace']), 'Maintenance is active; do not reprovision the database')
                reconcile_labels(c, kube)
                subprocess.run([sys.executable, str(database_manager(c)), 'ensure', str(args.config), str(state / 'db-credentials.json')],
                               check=True, env=environment(c))
            else:
                subprocess.run([sys.executable, str(YUGABYTE_DATABASE.with_name('migrate.py')), 'restore', str(args.config),
                                str(state / 'db-credentials.json'), str(args.backup.expanduser().resolve()), '--ack', args.ack],
                               check=True, env=environment(c))
        elif args.command == 'export':
            export_bundle(c, args.config, images, args.out.resolve(), args.code_only)
    # Release the operator lock before a foreground long-lived port-forward.
    if args.command == 'open' or args.command == 'up' and args.serve:
        open_site(c)
    return 0


if __name__ == '__main__':
    try:
        raise SystemExit(main())
    except (ValueError, KeyError, TypeError, OSError, subprocess.SubprocessError) as error:
        message = str(error) or type(error).__name__
        print('BLOCKED: ' + message, file=sys.stderr)
        raise SystemExit(2)
