"""One-cluster maintenance fence; never touches hosts, PVCs or legacy namespaces.

Only an explicit operator action stops application controllers. Data services
stay running. The owned ConfigMap records the original controller identities
before the first mutation, including on an interrupted pause or release.
"""
import hashlib
import json
import secrets
import time

from config import CLUSTER_LABEL, require
from storage import infrastructure as file_infrastructure

NAME = 'taskforge-maintenance'
SELECTOR = 'taskforge.io/maintenance-lock'
WORKLOAD = 'taskforge.io/workload'
CONTROLLERS = ('Deployment', 'DaemonSet', 'StatefulSet')


def owned(c, obj):
    return obj['metadata'].get('annotations', {}).get(CLUSTER_LABEL) == c['clusterId']


def list_items(c, kube, kind):
    value = kube.get(kind, namespace=c['namespace'])
    require(isinstance(value, dict) and isinstance(value.get('items'), list), 'Cannot inspect '+kind)
    return value['items']


def is_gateway(name):
    return name == 'local-gateway' or name.startswith('local-gateway--')


def infrastructure(c):
    return {'redis', 'rabbitmq', 'sql-postgres', 'sql-mysql', *file_infrastructure(c), *('cache-redis-'+hashlib.sha256(n['name'].encode()).hexdigest()[:16] for n in c['nodes'] if n['roles']['fullApi'] or n['roles']['compute'] or n['name']==c['storageNode']), *(
        'energy-redis-'+hashlib.sha256(n['name'].encode()).hexdigest()[:16]
        for n in c['nodes'] if n['roles']['fullApi'])}


def live_controllers(c, kube):
    values = list_items(c, kube, 'deployments,daemonsets,statefulsets')
    result = {}
    for value in values:
        name = value['metadata']['name']
        require(value['kind'] in CONTROLLERS and owned(c, value) and name not in result,
                'Unexpected or unowned controller: '+name)
        result[name] = value
    return result


def no_scheduled_work(c, kube):
    require(not list_items(c, kube, 'cronjobs,horizontalpodautoscalers'),
            'CronJob/HPA present; cannot safely fence all application writers')
    for job in list_items(c, kube, 'jobs'):
        status = job.get('status', {})
        require(not status.get('active') and any(v.get('status') == 'True' and v.get('type') in ('Complete', 'Failed')
                    for v in status.get('conditions', [])), 'Active or unclassified Job; drain work before maintenance')


def template_hash(value):
    import copy
    template = copy.deepcopy(value['spec']['template'])
    template['spec'].get('nodeSelector', {}).pop(SELECTOR, None)
    if not template['spec'].get('nodeSelector'):
        template['spec'].pop('nodeSelector', None)
    return hashlib.sha256(json.dumps(template, sort_keys=True, separators=(',', ':')).encode()).hexdigest()


def read(c, kube):
    obj = kube.get('configmap', NAME, c['namespace'])
    if not obj:
        return None, None
    require(owned(c, obj), 'Foreign maintenance marker')
    record = json.loads(obj['data']['record.json'])
    require(record.get('clusterId') == c['clusterId'] and record.get('version') == 1
            and record.get('phase') in ('pausing', 'paused', 'updating', 'contracting', 'contract-complete')
            and isinstance(record.get('nonce'), str) and len(record['nonce']) == 32,
            'Invalid maintenance record')
    return obj, record


def write(c, kube, record, old=None):
    value = {'apiVersion': 'v1', 'kind': 'ConfigMap', 'metadata': {'name': NAME, 'namespace': c['namespace'],
              'annotations': {CLUSTER_LABEL: c['clusterId']}}, 'data': {'record.json': json.dumps(record, sort_keys=True)}}
    if old:
        value['metadata']['resourceVersion'] = old['metadata']['resourceVersion']
        kube.run('replace', '-f', '-', data=value)
    else:
        kube.create(value)


def patch_spec(c, kube, obj, spec):
    # Compare-and-swap prevents a concurrent controller change being silently
    # overwritten. Only replicas or the reserved scheduling selector change.
    patch = {'metadata': {'resourceVersion': obj['metadata']['resourceVersion']}, 'spec': spec}
    kube.run('-n', c['namespace'], 'patch', obj['kind'].lower()+'/'+obj['metadata']['name'],
             '--type=merge', '--patch-file=/dev/stdin', data=patch)


def active_pods(c, kube):
    # A terminating Running Pod is still a potential writer until it is gone.
    return [p for p in list_items(c, kube, 'pods') if p.get('status', {}).get('phase') not in ('Succeeded', 'Failed')]


def controller_of(pod, replica_sets):
    refs = [r for r in pod['metadata'].get('ownerReferences', []) if r.get('controller')]
    if len(refs) != 1:
        return None
    ref = refs[0]
    if ref['kind'] == 'ReplicaSet':
        rs = replica_sets.get(ref['uid'])
        if not rs:
            return None
        owners = [r for r in rs['metadata'].get('ownerReferences', []) if r.get('controller')]
        if len(owners) != 1 or owners[0]['kind'] != 'Deployment':
            return None
        ref = owners[0]
    return (ref['name'], ref['uid'])


def writers(c, kube, record):
    infra = {(n, value['uid']) for n, value in record['infra'].items()}
    rs = {v['metadata']['uid']: v for v in list_items(c, kube, 'replicasets')}
    return [p for p in active_pods(c, kube) if controller_of(p, rs) not in infra]


def assert_fenced(c, kube, record):
    no_scheduled_work(c, kube)
    require(all(n['metadata'].get('labels', {}).get(SELECTOR) != record['nonce'] for n in kube.get('nodes')['items']),
            'Maintenance scheduling selector unexpectedly matches a node')
    live = live_controllers(c, kube)
    require(set(live) == set(record['paused']) | set(record['infra']), 'Controller inventory changed during maintenance')
    for name, old in {**record['paused'], **record['infra']}.items():
        actual = live[name]
        require(actual['metadata']['uid'] == old['uid'] and actual['kind'] == old['kind']
                and template_hash(actual) == old['templateHash'], 'Controller changed during maintenance: '+name)
        if name in record['paused']:
            require(actual['spec'].get('replicas') == 0 if old['kind'] == 'Deployment'
                    else actual['spec']['template']['spec'].get('nodeSelector', {}).get(SELECTOR) == record['nonce'],
                    'Application controller is not paused: '+name)
    require(not writers(c, kube, record), 'Application or unknown Pod still running; do not dump or migrate')


def pause(c, kube, release, schema, *, ack):
    require(ack == 'drained', 'Stop user traffic, drain active operations and explicitly acknowledge --ack drained')
    require(release is not None, 'Maintenance requires a recorded installed release')
    no_scheduled_work(c, kube)
    old, record = read(c, kube)
    if record:
        require(record['phase'] in ('pausing', 'paused') and record['release'] == release and record['schema'] == schema,
                'An incompatible maintenance operation is already in progress')
    else:
        live = live_controllers(c, kube)
        paused, infra = {}, {}
        for name, actual in live.items():
            kind = actual['kind']
            item = {'uid': actual['metadata']['uid'], 'kind': kind, 'templateHash': template_hash(actual)}
            if name in infrastructure(c):
                require(kind == 'Deployment', 'Unexpected infrastructure controller kind: '+name)
                infra[name] = item
            else:
                require(kind in ('Deployment', 'DaemonSet'), 'Unknown persistent controller: '+name)
                require(not any('persistentVolumeClaim' in v for v in actual['spec']['template']['spec'].get('volumes', [])),
                        'Unknown persistent application volume: '+name)
                require(SELECTOR not in actual['spec']['template']['spec'].get('nodeSelector', {}), 'Reserved selector already present: '+name)
                if kind == 'Deployment':
                    item['replicas'] = actual['spec'].get('replicas', 1)
                paused[name] = item
        require(any(is_gateway(n) for n in paused) and 'solutions-api' in paused and {'rabbitmq','seaweedfs'} <= set(infra) and ('redis' in infra or any(n.startswith('cache-redis-') for n in infra)),
                'Unexpected application/infra inventory; refuse maintenance')
        record = {'version': 1, 'clusterId': c['clusterId'], 'nonce': secrets.token_hex(16), 'phase': 'pausing',
                  'release': release, 'schema': schema, 'paused': paused, 'infra': infra}
        write(c, kube, record)
    if record['phase'] == 'paused':
        assert_fenced(c, kube, record)
        return record
    require(all(n['metadata'].get('labels', {}).get(SELECTOR) != record['nonce'] for n in kube.get('nodes')['items']),
            'Maintenance scheduling selector unexpectedly matches a node')
    # Close the edge first. The operator has explicitly drained in-flight work.
    for name in sorted(record['paused'], key=lambda n: (not is_gateway(n), n)):
        live = live_controllers(c, kube)
        require(set(live) == set(record['paused']) | set(record['infra']), 'Controller inventory changed while pausing')
        actual, item = live[name], record['paused'][name]
        require(actual['metadata']['uid'] == item['uid'] and template_hash(actual) == item['templateHash'],
                'Controller changed while pausing: '+name)
        if item['kind'] == 'Deployment':
            if actual['spec'].get('replicas') != 0:
                require(actual['spec'].get('replicas', 1) == item['replicas'], 'Replica count changed: '+name)
                patch_spec(c, kube, actual, {'replicas': 0})
        else:
            selector = actual['spec']['template']['spec'].get('nodeSelector', {})
            require(selector.get(SELECTOR) in (None, record['nonce']), 'Foreign maintenance selector')
            if selector.get(SELECTOR) is None:
                patch_spec(c, kube, actual, {'template': {'spec': {'nodeSelector': {SELECTOR: record['nonce']}}}})
    deadline = time.monotonic() + 600
    while writers(c, kube, record):
        require(time.monotonic() < deadline, 'Timed out waiting for old application Pods; maintenance remains active')
        time.sleep(2)
    assert_fenced(c, kube, record)
    obj, record = read(c, kube)
    record['phase'] = 'paused'
    write(c, kube, record, obj)
    print('Application writers paused. YugabyteDB, Redis, RabbitMQ and storage remain running.')
    return record


def resume(c, kube, release, schema):
    obj, record = read(c, kube)
    require(record and record['phase'] in ('pausing', 'paused', 'contract-complete'),
            'No resumable maintenance operation; interrupted release/contract must be inspected or retried')
    require(record['release'] == release and record['schema'] == schema,
            'Release/schema changed; refusing to resume saved controllers')
    no_scheduled_work(c, kube)
    live = live_controllers(c, kube)
    require(set(live) == set(record['paused']) | set(record['infra']), 'Controller inventory changed; inspect maintenance')
    for name, item in record['paused'].items():
        actual = live[name]
        require(actual['metadata']['uid'] == item['uid'] and template_hash(actual) == item['templateHash'],
                'Controller changed; cannot resume: '+name)
        if item['kind'] == 'DaemonSet':
            require(actual['spec']['template']['spec'].get('nodeSelector', {}).get(SELECTOR) in (None, record['nonce']), 'Foreign maintenance selector')
        else:
            require(actual['spec'].get('replicas', 1) in (0, item['replicas']), 'Unexpected replica count')
    # Restore APIs/workers before the edge; no old template is ever recreated.
    for name in sorted(record['paused'], key=lambda n: (is_gateway(n), n)):
        actual = live_controllers(c, kube)[name]
        item = record['paused'][name]
        if item['kind'] == 'Deployment':
            if actual['spec'].get('replicas') != item['replicas']:
                patch_spec(c, kube, actual, {'replicas': item['replicas']})
            if item['replicas'] == 0:
                continue
        elif actual['spec']['template']['spec'].get('nodeSelector', {}).get(SELECTOR) == record['nonce']:
            patch_spec(c, kube, actual, {'template': {'spec': {'nodeSelector': {SELECTOR: None}}}})
        kube.run('-n', c['namespace'], 'rollout', 'status', item['kind'].lower()+'/'+name,
                 '--timeout=600s', timeout=620, request_timeout='0')
    kube.run('-n', c['namespace'], 'delete', 'configmap/'+NAME, '--wait=true')
    print('Saved application controllers resumed; no database or volume was reset.')


def unpause_updated(c, kube, desired, record):
    """Apply new template first; remove the pause selector only from that template."""
    if desired['kind'] not in ('DaemonSet', 'Deployment'):
        return
    actual = kube.get(desired['kind'].lower(), desired['metadata']['name'], c['namespace'])
    require(actual and owned(c, actual), 'Updated controller is missing or foreign')
    template = actual['spec']['template']
    intended = desired['spec']['template']
    # Kubernetes defaults may add fields; compare the exact requested images,
    # including init containers, and release label before unblocking scheduling.
    for key in ('containers', 'initContainers'):
        images = lambda t: [(v['name'], v['image']) for v in t['spec'].get(key, [])]
        require(images(template) == images(intended), 'Controller still references old images')
    require(template['metadata'].get('labels', {}).get('taskforge.io/release') == intended['metadata'].get('labels', {}).get('taskforge.io/release'),
            'Controller release label differs from target')
    selector = template['spec'].get('nodeSelector', {})
    if SELECTOR in selector:
        require(selector[SELECTOR] == record['nonce'] and desired['kind'] == 'DaemonSet', 'Unexpected maintenance selector')
        patch_spec(c, kube, actual, {'template': {'spec': {'nodeSelector': {SELECTOR: None}}}})
    if desired['kind'] == 'Deployment' and actual['spec'].get('replicas') != desired['spec'].get('replicas', 1):
        patch_spec(c, kube, actual, {'replicas': desired['spec'].get('replicas', 1)})
