"""One-cluster maintenance fence; never touches hosts, PVCs or legacy namespaces.

Only an explicit operator action stops application controllers. Data services
stay running. The owned ConfigMap records the original controller identities
before the first mutation, including on an interrupted pause or release.
"""
import hashlib
import json
import secrets
import time
from concurrent.futures import FIRST_COMPLETED, ThreadPoolExecutor, wait

from config import CLUSTER_LABEL, require
from deploy_progress import log, step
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


# Startup dependencies, not every runtime HTTP call. All owner APIs can boot
# against already-ready infrastructure; their reciprocal request paths must
# not be turned into mutually blocking startup dependencies.
API_COMPONENTS = frozenset(('identity-api', 'education-api', 'tasks-api',
    'solutions-api', 'execution-api', 'ai-api', 'support-api', 'minecraft-api',
    'files-api', 'notifications-api', 'observability-api'))
RUNNER_COMPONENTS = frozenset(('cpp-runner', 'csharp-runner', 'java-runner',
    'python-runner', 'pascal-runner', 'javascript-runner'))
STARTUP_REQUIRES = {
    **{name: frozenset() for name in API_COMPONENTS | RUNNER_COMPONENTS |
       {'code-analyzer', 'image-analyzer', 'front', 'taskforge-node-agent'}},
    'execution-worker': frozenset(('execution-api', 'code-analyzer')),
    'sql-worker': frozenset(('tasks-api', 'execution-api')),
    'rating-worker': frozenset(('solutions-api', 'tasks-api')),
    'local-gateway': frozenset(),  # Every active application controller below.
}
MAX_PARALLEL = 32


def startup_batches(names):
    """Topological startup waves over actual enabled controller instances.

    Node-scoped instances of a prerequisite must all be ready. Unknown
    components and missing required components fail before application mutation.
    Alphabetical ordering within a wave is for reproducible logs only.
    """
    names = set(names)
    components = {}
    for name in names:
        component = name.split('--', 1)[0]
        require(component in STARTUP_REQUIRES, 'Unreviewed startup component: '+name)
        components.setdefault(component, set()).add(name)
    deps = {}
    for component, instances in components.items():
        missing = STARTUP_REQUIRES[component] - components.keys()
        require(not missing, 'Missing startup dependencies for '+component+': '+', '.join(sorted(missing)))
        required = set().union(*(components[key] for key in STARTUP_REQUIRES[component]))
        # Do not require an intentionally disabled language runtime to start a
        # worker that can serve other languages. Wait for every enabled runner.
        if component == 'execution-worker':
            required.update(*(components[key] for key in RUNNER_COMPONENTS & components.keys()))
        if component == 'local-gateway':
            required = names - instances
        # Start node-control agents only once other application controllers are
        # restored: they have permission to change compute replicas.
        if component == 'taskforge-node-agent':
            required = names - instances - components.get('local-gateway', set())
        for name in instances:
            deps[name] = required
    batches, ready = [], set()
    while ready != names:
        batch = sorted(name for name in names - ready if deps[name] <= ready)
        require(batch, 'Cyclic startup dependencies: '+', '.join(sorted(names-ready)))
        batches.append(batch)
        ready.update(batch)
    return batches


def parallel_step(items, action, operation, *, monitor=None):
    """Run independent controller operations concurrently with bounded fanout.

    All work in this phase is joined before proceeding or reporting failure.
    Never launch a dependent wave or clear a maintenance marker on failure.
    """
    items = list(items)
    if not items:
        return
    errors = []
    def run(item):
        name, value = item
        with step(operation+' '+name):
            action(value)
    with ThreadPoolExecutor(max_workers=min(MAX_PARALLEL, len(items))) as pool:
        futures = {pool.submit(run, item): item[0] for item in items}
        pending = set(futures)
        started = time.monotonic()
        tick = started + 10
        while pending:
            done, pending = wait(pending, timeout=max(0, tick-time.monotonic()), return_when=FIRST_COMPLETED)
            if pending and time.monotonic() >= tick:
                log(f'Still {operation} {time.monotonic()-started:.1f}s pending '+
                    ', '.join(sorted(futures[future] for future in pending)))
                if monitor:
                    try:
                        monitor.heartbeat()
                    except BaseException:
                        monitor.stop.set()
                        raise
                tick = time.monotonic()+10
            for future in done:
                name = futures[future]
                try:
                    future.result()
                except Exception as error:
                    # ValueError from our reviewed guards/Kube carries only
                    # safe diagnostics. Other exceptions may carry raw data.
                    detail = str(error) if type(error) is ValueError else type(error).__name__
                    errors.append(name)
                    print('FAILED: '+operation+' '+name+' ('+detail+')', flush=True)
    if monitor:
        monitor.finish_wave()
    require(not errors, operation+' failed for: '+', '.join(sorted(errors)))


def wait_controller(c, kube, value):
    kind = value['kind']
    name = value['metadata']['name']
    namespace = value['metadata'].get('namespace', c['namespace'])
    target = kind.lower()+'/'+name
    if kind == 'Deployment' and value['spec'].get('replicas', 1) == 0:
        return
    kube.run('-n', namespace, 'rollout', 'status', target,
             '--timeout=600s', timeout=620, request_timeout='0')
    if kind == 'DaemonSet':
        active = kube.get('daemonset', name, namespace)
        require(active and active.get('status', {}).get('desiredNumberScheduled', 0) > 0,
                'DaemonSet has no eligible node: '+target)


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


@step('Pause application writers')
def pause(c, kube, release, schema, *, ack, isolation=None):
    require((schema is None) == bool(isolation), 'Missing verified schema or isolation identity')
    require(ack == 'drained', 'Stop user traffic, drain active operations and explicitly acknowledge --ack drained')
    require(release is not None, 'Maintenance requires a recorded installed release')
    no_scheduled_work(c, kube)
    old, record = read(c, kube)
    if record:
        require(record['phase'] in ('pausing', 'paused') and record['release'] == release and record['schema'] == schema
                and record.get('isolationUniverse') == isolation,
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
        if isolation:
            record['isolationUniverse'] = isolation
        write(c, kube, record)
    require(all(n['metadata'].get('labels', {}).get(SELECTOR) != record['nonce'] for n in kube.get('nodes')['items']),
            'Maintenance scheduling selector unexpectedly matches a node')
    # A failed resume may leave some controllers active under the saved marker.
    # Reuse the original inventory and replica counts, never adopt replacements.
    live = live_controllers(c, kube)
    require(set(live) == set(record['paused']) | set(record['infra']), 'Controller inventory changed while pausing')
    for name, item in {**record['paused'], **record['infra']}.items():
        actual = live[name]
        require(actual['metadata']['uid'] == item['uid'] and actual['kind'] == item['kind']
                and template_hash(actual) == item['templateHash'], 'Controller changed while pausing: '+name)
    if record['phase'] == 'paused':
        record['phase'] = 'pausing'
        write(c, kube, record, old)

    def stop(name):
        item = record['paused'][name]
        actual = kube.get(item['kind'].lower(), name, c['namespace'])
        require(actual and owned(c, actual) and actual['metadata']['uid'] == item['uid']
                and template_hash(actual) == item['templateHash'], 'Controller changed while pausing: '+name)
        if item['kind'] == 'Deployment':
            if actual['spec'].get('replicas') != 0:
                require(actual['spec'].get('replicas', 1) == item['replicas'], 'Replica count changed: '+name)
                patch_spec(c, kube, actual, {'replicas': 0})
        else:
            selector = actual['spec']['template']['spec'].get('nodeSelector', {})
            require(selector.get(SELECTOR) in (None, record['nonce']), 'Foreign maintenance selector')
            if selector.get(SELECTOR) is None:
                patch_spec(c, kube, actual, {'template': {'spec': {'nodeSelector': {SELECTOR: record['nonce']}}}})

    for edge in (True, False):
        batch = [(name, name) for name in record['paused'] if is_gateway(name) == edge]
        parallel_step(batch, stop, 'Pausing:')
    with step('Drain application pods'):
        deadline = time.monotonic() + 600
        while remaining := writers(c, kube, record):
            require(time.monotonic() < deadline, 'Timed out waiting for old application Pods; maintenance remains active')
            log(f'Draining {len(remaining)} pods')
            time.sleep(2)
    assert_fenced(c, kube, record)
    obj, saved = read(c, kube)
    require(saved == record, 'Maintenance marker changed during pause')
    record['phase'] = 'paused'
    write(c, kube, record, obj)
    print('Application writers paused. YugabyteDB, Redis, RabbitMQ and storage remain running.')
    return record


@step('Resume application writers')
def resume(c, kube, release, schema):
    obj, record = read(c, kube)
    require(record and not record.get('isolationUniverse') and record['phase'] in ('pausing', 'paused', 'contract-complete'),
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
    # Keep intentionally disabled deployments at zero. Required dependencies
    # cannot be satisfied by a disabled controller. Validate the entire plan
    # before the first change, including when resuming an interrupted resume.
    active = {name for name, item in record['paused'].items()
              if item['kind'] != 'Deployment' or item['replicas'] > 0}
    batches = startup_batches(active)

    def restore(name):
        item = record['paused'][name]
        actual = kube.get(item['kind'].lower(), name, c['namespace'])
        require(actual and owned(c, actual) and actual['metadata']['uid'] == item['uid']
                and template_hash(actual) == item['templateHash'],
                'Controller changed; cannot resume: '+name)
        if item['kind'] == 'Deployment':
            require(actual['spec'].get('replicas', 1) in (0, item['replicas']), 'Unexpected replica count: '+name)
            if actual['spec'].get('replicas') != item['replicas']:
                patch_spec(c, kube, actual, {'replicas': item['replicas']})
        else:
            selector = actual['spec']['template']['spec'].get('nodeSelector', {})
            require(selector.get(SELECTOR) in (None, record['nonce']), 'Foreign maintenance selector: '+name)
            if selector.get(SELECTOR) == record['nonce']:
                patch_spec(c, kube, actual, {'template': {'spec': {'nodeSelector': {SELECTOR: None}}}})

    def wait(name):
        value = kube.get(record['paused'][name]['kind'].lower(), name, c['namespace'])
        require(value and owned(c, value) and value['metadata']['uid'] == record['paused'][name]['uid']
                and template_hash(value) == record['paused'][name]['templateHash'], 'Controller changed: '+name)
        item = record['paused'][name]
        if item['kind'] == 'Deployment':
            require(value['spec'].get('replicas', 1) == item['replicas'], 'Replica count not restored: '+name)
        else:
            require(SELECTOR not in value['spec']['template']['spec'].get('nodeSelector', {}), 'Controller still paused: '+name)
        wait_controller(c, kube, value)

    for index, batch in enumerate(batches, 1):
        monitor = getattr(kube, 'monitor', None)
        with step(f'Resume wave {index}/{len(batches)} ({len(batch)} controllers)'):
            if monitor:
                monitor.start_wave(batch)
            parallel_step(((name, name) for name in batch), restore, 'Resuming:')
            parallel_step(((name, name) for name in batch), wait, 'Waiting for:', monitor=monitor)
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
