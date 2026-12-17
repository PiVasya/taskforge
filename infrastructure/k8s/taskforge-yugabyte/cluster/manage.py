#!/usr/bin/env python3
"""One Kubernetes API, one RF3 Yugabyte universe, one authenticated app Secret.

No command uninstalls K3s, deletes a PVC, adopts another universe or rotates an
existing password. `ensure` installs only an explicitly new, owned database.
It does not upgrade the database when application images are deployed.
"""
import argparse
import base64
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import stat
import subprocess
import sys
import tempfile
import uuid

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[3]
sys.path.insert(0, str(HERE.parent))
from deploy_progress import step, parallel
from ysql_security import (SERVICES, NAME, HEX, RELATIONS, require, db_name,
                           role_name, hba_rules, init_credentials,
                           read_credentials, scram_verifier, ident, lit,
                           ownership_plan)
from schema_transition import catalog, classify, effective_tables, target_tables, HISTORY, HISTORY_SQL, verify_retired_shape

CLUSTER_ANNOTATION = 'taskforge.io/cluster-id'
UNIVERSE_ANNOTATION = 'taskforge.io/yugabyte-universe'
STATE = 'taskforge-yugabyte-state'
SECRET = 'taskforge-db-connections'
SQL_SERVICE = 'taskforge-ysql'
# Keep auxiliary and background pools small; the five request-path APIs may
# use more connections under concurrency without raising their idle minima.
CORE_POOL_SERVICES = frozenset(('identity', 'education', 'tasks', 'solutions', 'execution'))
DEFAULT_MAX_POOL_SIZE = 4
CORE_MAX_POOL_SIZE = 8
DEFAULT_DATABASE = {'release': 'tf-yugabyte-v2', 'prefix': 'taskforge-v2-yb',
                    'chartVersion': '2026.1.2', 'storageClass': 'local-path',
                    'masterStorage': '10Gi', 'tserverStorage': '30Gi'}


def load_config(path):
    c = json.loads(Path(path).expanduser().read_text())
    require(isinstance(c, dict) and c.get('schemaVersion') == 1, 'Expected single-cluster configuration schemaVersion=1')
    require(str(uuid.UUID(c['clusterId'])) == c['clusterId'], 'Invalid clusterId')
    for key in ('clusterName', 'namespace', 'dbNamespace'):
        require(isinstance(c.get(key), str) and NAME.fullmatch(c[key]), 'Invalid '+key)
    require(c['namespace'].startswith('taskforge-v2') and c['dbNamespace'].startswith('taskforge-v2')
            and c['namespace'] != c['dbNamespace'], 'Use separate dedicated taskforge-v2 namespaces')
    require(isinstance(c.get('clusterDomain'), str) and re.fullmatch(r'[a-z0-9]+(?:[.-][a-z0-9]+)*', c['clusterDomain']), 'Invalid clusterDomain')
    require(isinstance(c.get('kubeconfig'), str) and c['kubeconfig'], 'One explicit kubeconfig is required')
    require(isinstance(c.get('nodes'), list) and len(c['nodes']) >= 3, 'At least three nodes in one cluster are required')
    for n in c['nodes']:
        require(isinstance(n, dict) and isinstance(n.get('name'), str) and NAME.fullmatch(n['name']), 'Invalid node name')
        require(isinstance(n.get('roles'), dict) and type(n['roles'].get('database')) is bool, 'Invalid database role')
    require(len({n['name'] for n in c['nodes']}) == len(c['nodes']), 'Duplicate node name')
    require(len(db_nodes(c)) >= 3, 'RF3 requires at least three database nodes')
    require(all(n['roles'].get('database') for n in c['nodes'] if n['roles'].get('fullApi')),
            'Every full-API node requires a local database TServer')
    require(c.get('storageNode') in db_nodes(c), 'storageNode requires a local database TServer for rating-worker')
    d = {**DEFAULT_DATABASE, **c.get('database', {})}
    require(d.get('mode') in ('new', 'existing'), 'Choose database.mode=new or existing explicitly')
    require(d['chartVersion'] == '2026.1.2', 'Database chart is pinned to 2026.1.2; upgrades are separate maintenance')
    for key in ('release', 'prefix', 'storageClass'):
        require(isinstance(d[key], str) and NAME.fullmatch(d[key]), 'Invalid database '+key)
    require(len(d['prefix']) <= 43, 'Yugabyte chart truncates longer prefixes')
    for key in ('masterStorage', 'tserverStorage'):
        require(isinstance(d[key], str) and re.fullmatch(r'[1-9][0-9]*(?:Mi|Gi|Ti)', d[key]), 'Invalid database '+key)
    c['database'] = d
    c['kubeconfig'] = str(Path(c['kubeconfig']).expanduser().resolve())
    return c


def db_nodes(c):
    return {n['name'] for n in c['nodes'] if n['roles'].get('database') is True}


def pod(c, component, ordinal=0):
    return f"{c['database']['prefix']}-yb-{component}-{ordinal}"


def master_addresses(c):
    return ','.join(f"{pod(c, 'master', i)}.{c['database']['prefix']}-yb-masters.{c['dbNamespace']}.svc.{c['clusterDomain']}:7100" for i in range(3))


def service_host(c):
    return f"{SQL_SERVICE}.{c['dbNamespace']}.svc.{c['clusterDomain']}"


def active_hba():
    # Administration and chart probes use a Unix socket behind Kubernetes exec
    # RBAC. The bootstrap yugabyte password is never a TCP login route.
    return [r for r in hba_rules() if not r.startswith('host all yugabyte ')]


# Only database-catalog may transition an existing universe. Preserve the
# original values byte-for-byte for installations without a profile marker.
BASE_PROFILE = 'original'
LEGACY_PROFILE = 'catalog-v1'
MEMORY_PROFILE = 'memory-4gi-v1'
NATIVE_PROFILE = 'catalog-v2'
PROFILES = (BASE_PROFILE, LEGACY_PROFILE, MEMORY_PROFILE, NATIVE_PROFILE)
PRELOAD_PROFILES = (LEGACY_PROFILE, NATIVE_PROFILE)
LARGE_PROFILES = (MEMORY_PROFILE, NATIVE_PROFILE)
PRELOAD_FLAG = 'ysql_catalog_preload_additional_table_list'
PRELOAD_CATALOGS = 'pg_amop,pg_operator,pg_proc,pg_cast,pg_aggregate'


def values(c, profile=BASE_PROFILE):
    d = c['database']
    result = {'fullnameOverride': d['prefix'], 'oldNamingStyle': False,
              'domainName': c['clusterDomain'], 'enableLoadBalancer': False,
              'isMultiAz': False, 'replicas': {'master': 3, 'tserver': len(db_nodes(c))},
              'useOldPodDisruptionBudget': False,
              'yugabytedUi': {'enabled': False}, 'tls': {'enabled': False},
              'nodeSelector': {'taskforge.io/db-node': 'true'},
              'storage': {'ephemeral': False},
              'gflags': {'tserver': {'ysql_enable_auth': 'true',
                                    'ysql_hba_conf_csv': ','.join(active_hba()),
                                    'start_cql_proxy': 'false'}},
              'resource': {
                  'master': {'requests': {'cpu': '500m', 'memory': '1Gi'}, 'limits': {'cpu': '1', 'memory': '1Gi'}},
                  'tserver': {'requests': {'cpu': '1', 'memory': '2Gi'}, 'limits': {'cpu': '2', 'memory': '2Gi'}}}}
    for component in ('master', 'tserver'):
        result['storage'][component] = {'count': 1, 'size': d[component+'Storage'], 'storageClass': d['storageClass']}
        result[component] = {'readinessProbe': {'enabled': True}, 'affinity': {
            'nodeAffinity': {'requiredDuringSchedulingIgnoredDuringExecution': {'nodeSelectorTerms': [
                {'matchFields': [{'key': 'metadata.name', 'operator': 'In', 'values': [node]}]}
                for node in sorted(db_nodes(c))]}},
            'podAntiAffinity': {'requiredDuringSchedulingIgnoredDuringExecution': [{
                'labelSelector': {'matchLabels': {'app.kubernetes.io/name': 'yb-'+component, 'release': d['release']}},
                'topologyKey': 'kubernetes.io/hostname'}]}}}
    require(profile in PROFILES, 'Unknown YSQL catalog profile')
    if profile in LARGE_PROFILES:
        for field in ('requests', 'limits'):
            result['resource']['tserver'][field]['memory'] = '4Gi'
    if profile in PRELOAD_PROFILES:
        result['gflags']['tserver'][PRELOAD_FLAG] = PRELOAD_CATALOGS
    return result


def metadata(c, name, namespace=None):
    return {'name': name, 'namespace': namespace or c['dbNamespace'],
            'labels': {'app.kubernetes.io/part-of': 'taskforge', 'taskforge.io/use': 'k3s-v2'},
            'annotations': {CLUSTER_ANNOTATION: c['clusterId']}}


def resources(c):
    def ports(*numbers): return [{'protocol': 'TCP', 'port': n} for n in numbers]
    selector = {'matchLabels': {'release': c['database']['release']}, 'matchExpressions': [
        {'key': 'app.kubernetes.io/name', 'operator': 'In', 'values': ['yb-master', 'yb-tserver']}]}
    sql_selector = {'app.kubernetes.io/name': 'yb-tserver', 'release': c['database']['release']}
    dns = {'namespaceSelector': {'matchLabels': {'kubernetes.io/metadata.name': 'kube-system'}},
           'podSelector': {'matchLabels': {'k8s-app': 'kube-dns'}}}
    policy = {'apiVersion': 'networking.k8s.io/v1', 'kind': 'NetworkPolicy', 'metadata': metadata(c, 'yugabyte-private'),
              'spec': {'podSelector': selector, 'policyTypes': ['Ingress', 'Egress'],
                       'ingress': [
                           {'from': [{'podSelector': selector}], 'ports': ports(7100, 9100)},
                           {'from': [{'namespaceSelector': {'matchLabels': {'kubernetes.io/metadata.name': c['namespace']}},
                                      'podSelector': {'matchExpressions': [
                                          {'key': 'app', 'operator': 'In', 'values': [s+'-api' for s in SERVICES]+['rating-worker']},
                                          {'key': 'taskforge.io/execution-isolated', 'operator': 'DoesNotExist'},
                                          {'key': 'taskforge.io/node-control', 'operator': 'DoesNotExist'}]}}], 'ports': ports(5433)}],
                       'egress': [{'to': [{'podSelector': selector}], 'ports': ports(7100, 9100)},
                                  {'to': [dns], 'ports': [{'protocol': p, 'port': 53} for p in ('TCP', 'UDP')]}]}}
    result = [policy, {'apiVersion': 'v1', 'kind': 'Service', 'metadata': metadata(c, SQL_SERVICE),
                       'spec': {'type': 'ClusterIP', 'internalTrafficPolicy': 'Local', 'selector': sql_selector,
                                'ports': [{'name': 'ysql', 'protocol': 'TCP', 'port': 5433, 'targetPort': 5433}]}}]
    # Chart PDB defaults vary by release. Explicit budgets protect voluntary
    # eviction of both quorums, but never claim protection from physical loss.
    for component in ('master', 'tserver'):
        result.append({'apiVersion': 'policy/v1', 'kind': 'PodDisruptionBudget',
                       'metadata': metadata(c, 'taskforge-yb-'+component),
                       'spec': {'maxUnavailable': 1, 'selector': {'matchLabels': {
                           'app.kubernetes.io/name': 'yb-'+component, 'release': c['database']['release']}}}})
    return {'apiVersion': 'v1', 'kind': 'List', 'items': result}


def render(c, output):
    out = Path(output)
    out.mkdir(parents=True, exist_ok=True)
    for name, obj in (('helm-values.json', values(c)),
                      ('helm-values-catalog-v1.json', values(c, LEGACY_PROFILE)),
                      ('helm-values-memory-4gi-v1.json', values(c, MEMORY_PROFILE)),
                      ('helm-values-catalog-v2.json', values(c, NATIVE_PROFILE)),
                      ('resources.json', resources(c))):
        (out/name).write_text(json.dumps(obj, indent=2)+'\n')
    print('Rendered one RF3 release and one private YSQL endpoint; no cluster changes.')


def kubectl_args(c):
    require(Path(c['kubeconfig']).is_file(), 'Configured kubeconfig file is missing')
    client = shutil.which('kubectl')
    if client:
        command = [client]
    else:
        client = shutil.which('k3s')
        require(client is not None, 'kubectl or k3s is required')
        command = [client, 'kubectl']
    return [*command, '--kubeconfig', c['kubeconfig'], '--request-timeout=60s']


def run(command, *, data=None, label='Operation', timeout=120, allow_failure=False):
    result = subprocess.run(command, input=data, text=True, stdout=subprocess.PIPE,
                            stderr=subprocess.PIPE, timeout=timeout)
    if allow_failure:
        return result
    # Never echo stderr or SQL arguments: they may contain credential verifiers.
    require(result.returncode == 0, label+' failed; inspect locally without sharing credentials')
    return result.stdout.strip()


def kubectl(c, *args, **kwargs):
    return run([*kubectl_args(c), *args], **kwargs)


def verify_nodes(c):
    info = Path(c['kubeconfig']).stat()
    require(stat.S_ISREG(info.st_mode) and info.st_uid == os.getuid() and stat.S_IMODE(info.st_mode) == 0o600,
            'Kubeconfig must be an owner-only regular file (0600)')
    context = json.loads(kubectl(c, 'config', 'view', '--minify', '-o', 'json'))
    clusters = context.get('clusters', [])
    require(len(clusters) == 1, 'Expected one selected Kubernetes context')
    connection = clusters[0]['cluster']
    require(connection.get('server', '').rstrip('/') == c['apiEndpoint'].rstrip('/')
            and not connection.get('insecure-skip-tls-verify'), 'Kubernetes endpoint or TLS verification differs from the configuration')
    nodes = json.loads(kubectl(c, 'get', 'nodes', '-o', 'json'))['items']
    names = {n['metadata']['name'] for n in nodes}
    require(names == {n['name'] for n in c['nodes']}, 'Kubeconfig does not expose the configured single-cluster node inventory')
    for n in nodes:
        require(n['metadata'].get('labels', {}).get(CLUSTER_ANNOTATION) == c['clusterId'],
                'Kubernetes node does not belong to the configured TaskForge cluster')
        configured = next(x for x in c['nodes'] if x['name'] == n['metadata']['name'])
        require(configured['vpnAddress'] in {a['address'] for a in n.get('status', {}).get('addresses', []) if a.get('type') == 'InternalIP'},
                'Kubernetes node InternalIP does not match the configured private VPN address')
        if n['metadata']['name'] not in db_nodes(c):
            continue
        require(n['metadata'].get('labels', {}).get('taskforge.io/db-node') == 'true'
                and not n.get('spec', {}).get('unschedulable')
                and any(x.get('type') == 'Ready' and x.get('status') == 'True' for x in n.get('status', {}).get('conditions', [])),
                'Three Ready schedulable database nodes with the database label are required')


def ensure_namespace(c, namespace, *, create=False):
    raw = kubectl(c, 'get', 'namespace', namespace, '--ignore-not-found', '-o', 'json')
    if not raw:
        require(create, 'Required owned namespace is missing: '+namespace)
        obj = {'apiVersion': 'v1', 'kind': 'Namespace', 'metadata': metadata(c, namespace)}
        obj['metadata'].pop('namespace')
        kubectl(c, 'create', '-f', '-', data=json.dumps(obj), label='Create owned namespace')
        return
    obj = json.loads(raw)
    require(obj['metadata'].get('annotations', {}).get(CLUSTER_ANNOTATION) == c['clusterId']
            and obj['metadata'].get('labels', {}).get('taskforge.io/use') == 'k3s-v2',
            'Refusing foreign namespace: '+namespace)


def get_state(c):
    raw = kubectl(c, '-n', c['dbNamespace'], 'get', 'configmap', STATE, '--ignore-not-found', '-o', 'json')
    if not raw: return None
    obj = json.loads(raw)
    require(obj['metadata'].get('annotations', {}).get(CLUSTER_ANNOTATION) == c['clusterId'], 'Database state belongs to another cluster')
    return obj


def values_hash(c, profile=BASE_PROFILE):
    return hashlib.sha256(json.dumps(values(c, profile), sort_keys=True).encode()).hexdigest()


def checked_profile(c, state, *, changing=False):
    data = state['data']
    profile = data.get('catalogProfile', BASE_PROFILE)
    require(data.get('valuesHash') == values_hash(c, profile),
            'Database configuration changed; automatic upgrade is disabled')
    require(changing or 'catalogChange' not in data,
            'YSQL catalog transition in progress. Inspect tf database-catalog status and finish or roll back first')
    return profile


def require_tserver_memory(c, item, profile):
    containers = [v for v in item['spec']['containers'] if v['name'] == 'yb-tserver']
    require(len(containers) == 1, 'Expected one yb-tserver container')
    actual = containers[0].get('resources', {})
    expected = values(c, profile)['resource']['tserver']
    require(all(actual.get(field, {}).get('memory') == expected[field]['memory']
                for field in ('requests', 'limits')), 'Unexpected TServer memory: '+item['metadata']['name'])


def catalog_flags(c, ordinal):
    raw = kubectl(c, '-n', c['dbNamespace'], 'exec', pod(c, 'tserver', ordinal), '-c', 'yb-tserver', '--',
                  'curl', '--fail', '--silent', '--show-error', '--max-time', '10',
                  'http://127.0.0.1:9000/api/v1/varz', label='Inspect YSQL catalog flags')
    wanted = {PRELOAD_FLAG, 'ysql_enable_read_request_caching', 'ysql_minimal_catalog_caches_preload',
              'ysql_catalog_preload_additional_tables'}
    flags = {v['name']: str(v['value']) for v in json.loads(raw)['flags'] if v.get('name') in wanted}
    require(set(flags) == wanted, 'Missing catalog flags on '+pod(c, 'tserver', ordinal))
    return flags


def verify_catalog_flags(c, ordinal, profile):
    flags = catalog_flags(c, ordinal)
    require(flags[PRELOAD_FLAG] == (PRELOAD_CATALOGS if profile in PRELOAD_PROFILES else '')
            and flags['ysql_enable_read_request_caching'] == 'true'
            and flags['ysql_minimal_catalog_caches_preload'] == 'false'
            and flags['ysql_catalog_preload_additional_tables'] == 'false',
            'Unexpected YSQL preload/cache flags on '+pod(c, 'tserver', ordinal))


def save_state(c, data, existing=None):
    obj = {'apiVersion': 'v1', 'kind': 'ConfigMap', 'metadata': metadata(c, STATE), 'data': data}
    if existing:
        obj['metadata']['resourceVersion'] = existing['metadata']['resourceVersion']
    kubectl(c, 'replace' if existing else 'create', '-f', '-', data=json.dumps(obj), label='Pin database state')


def admin(c, command):
    return kubectl(c, '-n', c['dbNamespace'], 'exec', pod(c, 'master'), '-c', 'yb-master', '--',
                   '/home/yugabyte/bin/yb-admin', '--master_addresses', master_addresses(c), command,
                   label='yb-admin '+command)


def sql(c, database, query, *, service=None, password='', ordinal=0, allow_failure=False):
    if service is None:
        # A local socket is the only superuser path; no secret is needed or
        # copied to another node. Kubernetes exec remains an administrator right.
        # Preserve database before replacing positional parameters for socket discovery.
        shell = 'database=$1; set -- /tmp/.yb.*; [ "$#" -eq 1 ] && [ -d "$1" ]; exec ysqlsh -X -w -h "$1" -p 5433 -U yugabyte -d "$database" -v ON_ERROR_STOP=1 -Atq'
        args, data = ['sh', '-ec', shell, 'ysql', database], query+'\n'
    else:
        require('\n' not in password and '\r' not in password, 'Invalid credential input')
        shell = 'IFS= read -r PGPASSWORD; export PGPASSWORD; export PGSSLMODE=disable PGCONNECT_TIMEOUT=10; exec ysqlsh -X -w -h 127.0.0.1 -p 5433 -U "$1" -d "$2" -v ON_ERROR_STOP=1 -Atq'
        args, data = ['sh', '-ec', shell, 'ysql', role_name(service), database], password+'\n'+query+'\n'
    return kubectl(c, '-n', c['dbNamespace'], 'exec', '-i', pod(c, 'tserver', ordinal), '-c', 'yb-tserver', '--', *args,
                   data=data, label='YSQL request', allow_failure=allow_failure)


def verify_cluster(c, *, initial=False, allow_restore=False, catalog_change=False):
    verify_nodes(c)
    ensure_namespace(c, c['dbNamespace'])
    state = get_state(c)
    require(state is not None, 'Missing owned database state')
    require(allow_restore or state['data'].get('restoreState') != 'in-progress',
            'Database restore is incomplete; application startup is blocked')
    profile = checked_profile(c, state, changing=catalog_change)
    for component in ('master', 'tserver'):
        count = 3 if component == 'master' else len(db_nodes(c))
        items = json.loads(kubectl(c, '-n', c['dbNamespace'], 'get', 'pods', '-l',
                                  f"app.kubernetes.io/name=yb-{component},release={c['database']['release']}", '-o', 'json'))['items']
        require({p['metadata']['name'] for p in items} == {pod(c, component, i) for i in range(count)}
                and len({p.get('spec', {}).get('nodeName') for p in items}) == count
                and {p.get('spec', {}).get('nodeName') for p in items} <= db_nodes(c)
                and all(any(x.get('type') == 'Ready' and x.get('status') == 'True' for x in p.get('status', {}).get('conditions', [])) for p in items),
                'Expected Ready '+component+' pods on distinct configured database hosts')
        if component == 'tserver' and not catalog_change and profile in LARGE_PROFILES:
            for item in items:
                require_tserver_memory(c, item, profile)
    config = json.loads(admin(c, 'get_universe_config'))
    universe = config.get('universeUuid') or config.get('clusterUuid')
    require(isinstance(universe, str) and str(uuid.UUID(universe)) == universe, 'Invalid universe identity')
    pinned = state['data'].get('universeUuid')
    require(pinned == universe or (initial and not pinned and state['data'].get('phase') == 'installing'), 'Wrong universe UUID; never adopt another database implicitly')
    info = config.get('replicationInfo', {})
    require(not info.get('readReplicas'), 'Unexpected read replica configuration')
    rf = info.get('liveReplicas', {}).get('numReplicas', 0)
    require(rf in (0, 3), 'Expected RF3, not RF='+str(rf))
    if rf == 0:
        # A new universe may leave RF unset in placement metadata. Check all
        # runtime flags so a leadership change cannot silently turn RF into 1.
        for i in range(3):
            flags = json.loads(kubectl(c, '-n', c['dbNamespace'], 'exec', pod(c, 'master', i), '-c', 'yb-master', '--',
                                       'curl', '--fail', '--silent', '--show-error', '--max-time', '10',
                                       'http://127.0.0.1:7000/api/v1/varz')).get('flags', [])
            require([str(f.get('value')) for f in flags if f.get('name') == 'replication_factor'] == ['3'], 'Master runtime replication_factor is not 3')
    masters = [r.split() for r in admin(c, 'list_all_masters').splitlines()[1:] if r.strip()]
    require(len(masters) == 3 and all(len(r) >= 4 and r[2] == 'ALIVE' for r in masters)
            and sorted(r[3] for r in masters) == ['FOLLOWER', 'FOLLOWER', 'LEADER']
            and {r[1] for r in masters} == set(master_addresses(c).split(','))
            and len({r[0] for r in masters}) == 3, 'No healthy three-member master quorum')
    servers = [r.split() for r in admin(c, 'list_all_tablet_servers').splitlines()[1:] if r.strip()]
    expected_servers = {f"{pod(c, 'tserver', i)}.{c['database']['prefix']}-yb-tservers.{c['dbNamespace']}.svc.{c['clusterDomain']}:9100" for i in range(len(db_nodes(c)))}
    require(len(servers) == len(db_nodes(c)) and all(len(r) >= 4 and r[3] == 'ALIVE' for r in servers)
            and {r[1] for r in servers} == expected_servers
            and len({r[0] for r in servers}) == len(servers), 'Unexpected tablet-server membership')
    require(sql(c, 'yugabyte', 'SELECT count(*) FROM yb_servers();') == str(len(db_nodes(c))), 'YSQL tablet-server count differs from configured database nodes')
    if not catalog_change and (profile in PRELOAD_PROFILES or profile in LARGE_PROFILES):
        parallel(range(len(db_nodes(c))), lambda i: verify_catalog_flags(c, i, profile))
    return universe


def validate_local_sql_endpoints(c, service, slices, pods):
    """Validate API objects at deployment time, not on the request path.

    This checks the YSQL TCP entrypoint, not tablet replica routing.
    EndpointSlices legitimately list all Ready TServers; kube-proxy filters
    them by node because internalTrafficPolicy is Local.
    """
    expected = next(o for o in resources(c)['items'] if o['kind'] == 'Service')['spec']
    spec = service['spec']
    require(spec.get('type', 'ClusterIP') == 'ClusterIP' and not spec.get('externalIPs')
            and spec.get('clusterIP') not in (None, '', 'None')
            and not spec.get('publishNotReadyAddresses')
            and spec.get('internalTrafficPolicy') == 'Local'
            and spec.get('selector') == expected['selector'],
            'YSQL endpoint must be private, node-local and select only Ready TServers')
    expected_names = {pod(c, 'tserver', i) for i in range(len(db_nodes(c)))}
    ready = {p['metadata']['name']: p for p in pods if not p['metadata'].get('deletionTimestamp')
             and any(x.get('type') == 'Ready' and x.get('status') == 'True'
                     for x in p.get('status', {}).get('conditions', []))}
    require(set(ready) == expected_names, 'Unexpected Ready TServer pods')
    nodes = [p['spec']['nodeName'] for p in ready.values()]
    require(len(nodes) == len(set(nodes)) and set(nodes) == db_nodes(c),
            'Expected one Ready TServer on every database node')
    seen = set()
    for item in slices:
        require(item.get('metadata', {}).get('labels', {}).get('kubernetes.io/service-name') == SQL_SERVICE,
                'Unexpected YSQL EndpointSlice')
        require(any(p.get('port') == 5433 and p.get('protocol', 'TCP') == 'TCP'
                    for p in item.get('ports', [])), 'Unexpected YSQL endpoint port')
        for ep in item.get('endpoints', []):
            if ep.get('conditions', {}).get('ready') is not True:
                continue
            ref = ep.get('targetRef', {})
            name = ref.get('name')
            require(name in ready and ref.get('kind') == 'Pod' and ref.get('namespace') == c['dbNamespace'],
                    'YSQL endpoint is not a Ready TServer Pod')
            target = ready[name]
            ips = {ip['ip'] for ip in target['status'].get('podIPs', [])}
            if target['status'].get('podIP'):
                ips.add(target['status']['podIP'])
            require(ref.get('uid') == target['metadata']['uid'] and ep.get('nodeName') == target['spec']['nodeName']
                    and bool(ep.get('addresses')) and set(ep['addresses']) <= ips
                    and not ep.get('conditions', {}).get('terminating'),
                    'YSQL endpoint UID, addresses or node do not match its Ready TServer')
            seen.add(name)
    require(seen == expected_names, 'YSQL Service does not expose every Ready TServer')


def verify_service(c):
    svc = json.loads(kubectl(c, '-n', c['dbNamespace'], 'get', 'service', SQL_SERVICE, '-o', 'json'))
    slices = json.loads(kubectl(c, '-n', c['dbNamespace'], 'get', 'endpointslices', '-l', 'kubernetes.io/service-name='+SQL_SERVICE, '-o', 'json'))['items']
    pods = json.loads(kubectl(c, '-n', c['dbNamespace'], 'get', 'pods', '-l',
                             f"app.kubernetes.io/name=yb-tserver,release={c['database']['release']}", '-o', 'json'))['items']
    validate_local_sql_endpoints(c, svc, slices, pods)


FOLLOWER_WAIT_FLAG = 'ysql_follower_reads_avoid_waiting_for_safe_time'


def follower_wait_policy(c):
    """Reconcile runtime flags on every owned tablet server, without a DB restart.

    This prevents the safe-time-too-old fast rejection. It does NOT prove that
    all replica selection/failure paths are local. Runtime flags can reset on
    process restart; re-run this check after a tablet-server replacement.
    """
    def reconcile(i):
        name = pod(c, 'tserver', i)
        args = ('-n', c['dbNamespace'], 'exec', name, '-c', 'yb-tserver', '--')
        def current():
            flags = json.loads(kubectl(c, *args, 'curl', '--fail', '--silent', '--show-error',
                                       '--max-time', '10', 'http://127.0.0.1:9000/api/v1/varz')).get('flags', [])
            values = [str(f.get('value')).lower() for f in flags if f.get('name') == FOLLOWER_WAIT_FLAG]
            require(len(values) <= 1 and all(v in ('true', 'false') for v in values), 'Invalid follower safe-time flag on '+name)
            return values[0] if values else None
        if current() != 'false':
            address = f"{name}.{c['database']['prefix']}-yb-tservers.{c['dbNamespace']}.svc.{c['clusterDomain']}:9100"
            kubectl(c, *args, '/home/yugabyte/bin/yb-ts-cli', '--server_address='+address,
                    'set_flag', FOLLOWER_WAIT_FLAG, 'false', label='Follower safe-time runtime setting on '+name)
        require(current() == 'false', 'Follower safe-time flag did not apply on '+name)
        print('PASS: follower safe-time waiting enabled on '+name, flush=True)
    parallel(range(len(db_nodes(c))), reconcile)


def role_status(c, service, verifier, ordinal=0):
    role = role_name(service)
    query = f"""SELECT CASE WHEN NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname={lit(role)}) THEN 'absent'
    WHEN EXISTS (SELECT 1 FROM pg_authid a WHERE rolname={lit(role)} AND rolcanlogin AND rolinherit
      AND NOT (rolsuper OR rolcreaterole OR rolcreatedb OR rolreplication OR rolbypassrls)
      AND rolpassword={lit(verifier)} AND rolconnlimit=-1 AND rolvaliduntil IS NULL
      AND NOT EXISTS (SELECT 1 FROM pg_auth_members WHERE member=a.oid OR roleid=a.oid))
    THEN 'matches' ELSE 'conflict' END;"""
    return sql(c, 'yugabyte', query, ordinal=ordinal)


def relation_history(c, service, rows, *, query=None):
    query = query or (lambda q: sql(c, db_name(service), q))
    if any(r['name'] == HISTORY and r['kind'] in ('r', 'p') for r in rows):
        return json.loads(query(HISTORY_SQL))
    return []


def service_reads(c, title, action):
    # One connection at a time per TServer, including on a slow remote node.
    width = min(len(db_nodes(c)), 3)
    def shard(i):
        result = {}
        with step(f'{title} / {pod(c, "tserver", i)}'):
            for service in SERVICES[i::width]:
                with step(f'{title} / ts-{i} / {service}'):
                    result[service] = action(service, i)
        return result
    groups = parallel(range(width), shard)
    return {service: groups[i % width][service] for i, service in enumerate(SERVICES)}


def database_names(c):
    names = ','.join(lit(db_name(s)) for s in SERVICES)
    raw = sql(c, 'yugabyte', f"SELECT coalesce(json_agg(datname),'[]'::json) FROM pg_database WHERE datname IN ({names});")
    result = json.loads(raw)
    require(isinstance(result, list) and set(result) <= {db_name(s) for s in SERVICES},
            'Invalid database inventory')
    return set(result)


def schema_status(c):
    """Use one ysqlsh session per database for both inventory and EF history."""
    with step('Schema / verify cluster'):
        verify_cluster(c)
    expected, tables = catalog(ROOT), target_tables(ROOT)
    names = database_names(c)
    def inspect(service, ordinal):
        if db_name(service) not in names:
            return 'empty'
        def query(q):
            return sql(c, db_name(service), q, ordinal=ordinal)
        # Use the client-side condition so an empty database never tries to
        # parse a reference to a nonexistent history relation.
        raw = query(RELATIONS + r"""
SELECT to_regclass('public."__EFMigrationsHistory"') IS NOT NULL AS tf_history \gset
\if :tf_history
""" + HISTORY_SQL + r"""
\else
SELECT '[]';
\endif
""")
        # json_agg of records may include newlines between rows.
        inventory, history = raw.rsplit('\n', 1)
        rows, ids = json.loads(inventory), json.loads(history)
        require(isinstance(ids, list) and isinstance(rows, list), 'Malformed schema inventory')
        status = classify(service, rows, ids, expected[service], tables[service])
        if status == 'deferred':
            verify_retired_shape(query)
        return status
    return service_reads(c, 'Schema', inspect)


def provision(c, credentials):
    verify_cluster(c)
    tables, expected = target_tables(ROOT), catalog(ROOT)
    names = database_names(c)
    # Complete the full privilege and ownership preflight before doing any DDL.
    def inspect(service, ordinal):
        state = role_status(c, service, scram_verifier(credentials[service]), ordinal)
        require(state in ('absent', 'matches'), 'Credential or privilege conflict for '+role_name(service))
        def query(q):
            return sql(c, db_name(service), q, ordinal=ordinal)
        allowed, rows = tables[service], []
        if db_name(service) in names:
            extra, inventory = query("""SELECT count(*) FROM pg_namespace n WHERE n.nspname NOT IN ('public','information_schema') AND n.nspname NOT LIKE 'pg_%' AND NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.classid='pg_namespace'::regclass AND d.objid=n.oid AND d.deptype='e');
""" + RELATIONS).split('\n', 1)
            require(extra == '0', 'Unexpected schema in '+service)
            rows = json.loads(inventory)
            from schema_transition import CONTRACTS
            retired = CONTRACTS.get(service, {}).get('retiredTables', [])
            if any(r['name'] in retired for r in rows):
                history = relation_history(c, service, rows, query=query)
                allowed = effective_tables(service, rows, history, expected[service], allowed)
                verify_retired_shape(query)
        return state, ownership_plan(service, rows, allowed)
    plans = service_reads(c, 'Role preflight', inspect)
    # Keep catalog mutations ordered. Send complete per-DB plans over one
    # stdin stream with ON_ERROR_STOP rather than opening a session per grant.
    for service, (state, statements) in plans.items():
        with step('Privileges / '+service):
            if state == 'absent':
                sql(c, 'yugabyte', f"CREATE ROLE {role_name(service)} LOGIN INHERIT NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS PASSWORD {lit(scram_verifier(credentials[service]))};")
            if db_name(service) not in names:
                sql(c, 'yugabyte', f'CREATE DATABASE {db_name(service)};')
            if statements:
                sql(c, db_name(service), '\n'.join(statements))
    print('Prepared 11 isolated database roles without changing existing passwords.')


# Run all existing positive and negative checks locally in each TServer.
# The static script and service names are public. Only stdin carries passwords.
# Never give the child ysqlsh access to the next service's stdin or echo stderr.
AUTH_CHECK = r"""
set -eu
export PGSSLMODE=disable PGCONNECT_TIMEOUT=10
export PGPASSFILE=/dev/null
check() {
    PGPASSWORD="$1" ysqlsh -X -w -h 127.0.0.1 -p 5433 -U "$role" -d "$2" \
        -v ON_ERROR_STOP=1 -Atq -c "$3" </dev/null
}
while [ "$#" -gt 0 ]; do
    role=$1
    database=$2
    other=$3
    shift 3
    IFS= read -r password
    result=$(check "$password" "$database" 'SELECT current_user, current_database();' 2>/dev/null) || exit 21
    [ "$result" = "$role|$database" ] || exit 21
    for bad in '' 'invalid-password-for-authentication-check'; do
        if error=$(check "$bad" "$database" 'SELECT 1;' 2>&1); then exit 22; fi
        case "$error" in
            *"password authentication failed"*|*"no password supplied"*) ;;
            *) exit 22 ;;
        esac
    done
    if error=$(check "$password" "$other" 'SELECT 1;' 2>&1); then exit 23; fi
    case "$error" in
        *"pg_hba.conf"*|*"permission denied for database"*) ;;
        *) exit 23 ;;
    esac
    printf '%s\n' "$role"
done
"""


def verify_auth(c, credentials):
    roles, args, lines = [], [], []
    for index, service in enumerate(SERVICES):
        role = role_name(service)
        password = credentials[service]['password']
        require(HEX.fullmatch(password), 'Invalid application credential')
        roles.append(role)
        args.extend([role, db_name(service), db_name(SERVICES[(index+1) % len(SERVICES)])])
        lines.append(password)
    def verify(i):
        name = pod(c, 'tserver', i)
        with step('Auth / '+name):
            target = ('-n', c['dbNamespace'], 'exec', name, '-c', 'yb-tserver', '--')
            flags = kubectl(c, *target, 'grep', '-E', '^--(ysql_enable_auth|ysql_hba_conf_csv)=',
                            '/tmp/yugabyte/tserver/conf/server.conf').splitlines()
            require('--ysql_enable_auth=true' in flags and '--ysql_hba_conf_csv='+','.join(active_hba()) in flags,
                    'Unexpected active HBA configuration on '+name)
            result = kubectl(c, '-n', c['dbNamespace'], 'exec', '-i', name, '-c', 'yb-tserver', '--',
                             'sh', '-ec', AUTH_CHECK, 'tf-auth', *args, data='\n'.join(lines)+'\n',
                             timeout=300, allow_failure=True)
            passed = result.stdout.splitlines()
            if result.returncode or passed != roles:
                failed = SERVICES[len(passed)] if len(passed) < len(roles) else 'unknown'
                reason = {21: 'Service login failed', 22: 'Password rejection not verified',
                          23: 'Cross-database denial not verified'}.get(result.returncode, 'Incomplete authentication check')
                raise ValueError(f'{reason}: {name} / {failed}')
            print(f'PASS: tablet server {i}: 11 roles, passwords and database isolation', flush=True)
    parallel(range(len(db_nodes(c))), verify)


def connections(c, credentials, *, legacy_pool_limits=False):
    def connection(service, maximum):
        return (f'Host={service_host(c)};Port=5433;Database={db_name(service)};'
                f'Username={role_name(service)};Password={credentials[service]["password"]};'
                f'SSL Mode=Disable;Timeout=60;Command Timeout=90;Maximum Pool Size={maximum}')

    result = {service+'-api': connection(service, CORE_MAX_POOL_SIZE
              if not legacy_pool_limits and service in CORE_POOL_SERVICES else DEFAULT_MAX_POOL_SIZE)
              for service in SERVICES}
    # The worker shares the Solutions role and database, not its request pool.
    result['rating-worker'] = connection('solutions', DEFAULT_MAX_POOL_SIZE)
    return result


def connection_payload(c, credentials, *, legacy_pool_limits=False):
    return {k: base64.b64encode(v.encode()).decode()
            for k, v in connections(c, credentials, legacy_pool_limits=legacy_pool_limits).items()}


def publish(c, credentials, *, verified=False):
    universe = verify_cluster(c)
    verify_service(c)
    ensure_namespace(c, c['namespace'])
    if not verified: verify_auth(c, credentials)
    annotations = {CLUSTER_ANNOTATION: c['clusterId'], UNIVERSE_ANNOTATION: universe}
    payload = connection_payload(c, credentials)
    raw = kubectl(c, '-n', c['namespace'], 'get', 'secret', SECRET, '--ignore-not-found', '-o', 'json')
    if raw:
        obj = json.loads(raw)
        meta = obj['metadata']
        require(all(meta.get('annotations', {}).get(k) == v for k, v in annotations.items()),
                'Existing database secret differs; explicit credential migration is required')
        if obj.get('data') == payload:
            print('Authenticated database secret already matches.')
            return

        # One reviewed configuration-only upgrade. Compare the ENTIRE previous
        # payload, including every credential, endpoint, role and option. Never
        # adopt, rotate or normalize a different Secret to make this pass.
        require(obj.get('data') == connection_payload(c, credentials, legacy_pool_limits=True),
                'Existing database secret differs; explicit credential migration is required')
        require(obj.get('type') == 'Opaque' and obj.get('immutable', False) is False
                and meta.get('name') == SECRET and meta.get('namespace') == c['namespace']
                and isinstance(meta.get('resourceVersion'), str) and bool(meta['resourceVersion']),
                'Existing database secret cannot be safely updated in place')
        obj['data'] = payload
        # Optimistic concurrency via resourceVersion; no --force, deletion or
        # creation on conflict. Secret material is passed only through stdin.
        kubectl(c, 'replace', '-f', '-', data=json.dumps(obj), label='Update application pool limits')
        print('Updated only application connection pool limits (core 4 -> 8; auxiliary unchanged).')
        return
    obj = {'apiVersion': 'v1', 'kind': 'Secret', 'metadata': metadata(c, SECRET, c['namespace']), 'type': 'Opaque', 'data': payload}
    obj['metadata']['annotations'] = annotations
    kubectl(c, 'create', '-f', '-', data=json.dumps(obj), label='Publish database secret')
    print('Published one authenticated database secret for all application nodes.')


def ensure(c, credential_file):
    verify_nodes(c)
    ensure_namespace(c, c['dbNamespace'], create=c['database']['mode'] == 'new')
    ensure_namespace(c, c['namespace'], create=c['database']['mode'] == 'new')
    state = get_state(c)
    if state is None:
        require(c['database']['mode'] == 'new', 'Existing mode requires a previously pinned universe')
        objects = json.loads(kubectl(c, '-n', c['dbNamespace'], 'get', 'statefulsets,pods,pvc,services,secrets,configmaps', '-o', 'json'))['items']
        foreign = [o for o in objects if not (o['kind'] == 'ConfigMap' and o['metadata']['name'] == 'kube-root-ca.crt')]
        require(not foreign, 'Refusing database bootstrap in a non-empty namespace; use a reviewed data migration')
        if not Path(credential_file).expanduser().exists(): init_credentials(credential_file)
        credentials = read_credentials(credential_file)
        save_state(c, {'phase': 'installing', 'valuesHash': values_hash(c, MEMORY_PROFILE),
                       'catalogProfile': MEMORY_PROFILE, 'chartVersion': c['database']['chartVersion']})
        state = get_state(c)
    else:
        credentials = read_credentials(credential_file)
        checked_profile(c, state)
    require(state['data'].get('phase') in ('installing', 'ready'), 'Unknown database installation state')
    if state['data']['phase'] == 'installing':
        profile = checked_profile(c, state)
        require(profile in (BASE_PROFILE, MEMORY_PROFILE), 'Bootstrap requires non-preload database values')
        require(c['database']['mode'] == 'new', 'Resume initial bootstrap with the same explicitly new configuration')
        helm = shutil.which('helm')
        require(helm is not None, 'Helm is required for initial database installation')
        with tempfile.TemporaryDirectory(prefix='taskforge-yb-values-') as tmp:
            file = Path(tmp)/'values.json'; file.write_text(json.dumps(values(c, profile)))
            # No --atomic: failed bootstrap must never delete the PVCs. An
            # interrupted initial installation may be resumed with the same values.
            print('Installing the owned single-cluster RF3 database; waiting for Ready pods.', flush=True)
            run([helm, '--kubeconfig', c['kubeconfig'], 'upgrade', '--install', c['database']['release'],
                 '--repo', 'https://charts.yugabyte.com', 'yugabyte', '--namespace', c['dbNamespace'],
                 '--version', c['database']['chartVersion'], '--values', str(file), '--no-hooks', '--wait', '--timeout', '20m'],
                label='Initial Yugabyte installation', timeout=1260)
        universe = verify_cluster(c, initial=True)
        data = dict(state['data'], phase='ready', universeUuid=universe)
        save_state(c, data, state)
    with step('RF3 and private YSQL service'):
        verify_cluster(c)
        kubectl(c, 'apply', '-f', '-', data=json.dumps(resources(c)), label='Private database Service and policy')
    with step('Database roles and ownership'):
        provision(c, credentials)
    with step('Local YSQL endpoints and logins'):
        verify_service(c)
        verify_auth(c, credentials)
    with step('Follower policy'):
        follower_wait_policy(c)
    with step('Verify and publish DB connections'):
        publish(c, credentials, verified=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest='command', required=True)
    p = sub.add_parser('render'); p.add_argument('config'); p.add_argument('output')
    p = sub.add_parser('check'); p.add_argument('config')
    p = sub.add_parser('schema-status'); p.add_argument('config')
    p = sub.add_parser('follower-policy'); p.add_argument('config')
    for name in ('ensure', 'provision', 'publish', 'verify'):
        p = sub.add_parser(name); p.add_argument('config'); p.add_argument('credentials')
    args = parser.parse_args()
    try:
        c = load_config(args.config)
        if args.command == 'render': render(c, args.output)
        elif args.command == 'ensure': ensure(c, args.credentials)
        elif args.command == 'schema-status': print(json.dumps(schema_status(c), sort_keys=True))
        elif args.command == 'follower-policy':
            verify_nodes(c); verify_cluster(c); verify_service(c); follower_wait_policy(c)
        elif args.command == 'check':
            verify_cluster(c); verify_service(c); print('PASS: one RF3 universe on three physical nodes in one Kubernetes cluster')
        else:
            credentials = read_credentials(args.credentials)
            if args.command == 'provision': provision(c, credentials)
            elif args.command == 'publish': publish(c, credentials)
            else:
                verify_cluster(c); verify_service(c); verify_auth(c, credentials)
        return 0
    except (ValueError, KeyError, TypeError, OSError, subprocess.SubprocessError) as exc:
        print('BLOCKED: '+(str(exc) if type(exc) is ValueError else type(exc).__name__), file=sys.stderr)
        return 2


if __name__ == '__main__':
    sys.exit(main())
