"""Controlled catalog and TServer memory transition of an already pinned, fully replicated RF3 release."""
from concurrent.futures import ThreadPoolExecutor, wait, ALL_COMPLETED
import json
from pathlib import Path
import re
import shutil
import statistics
import subprocess
import tempfile
import time

from backup import target as db
from config import require
import maintenance
from deploy_progress import step, parallel
from rollout_watch import wait_recovery

IMAGE = 'yugabytedb/yugabyte:2026.1.2.0-b137'
ORIGINAL, NATIVE = db.BASE_PROFILE, db.NATIVE_PROFILE
MEMORY = db.MEMORY_PROFILE
GIB = 1024**3


def step_values(c, profile, partition):
    values = db.values(c, profile)
    if partition:
        values['partition'] = {'tserver': partition}
    return values


def helm(c, *args, data=None):
    return db.run(['helm', '--kubeconfig', c['kubeconfig'], '--namespace', c['dbNamespace'], *args],
                  data=data, timeout=660 if args[0] == 'upgrade' else 180, label='Helm '+args[0]+' (database catalog)')


def installed(c):
    name = c['database']['release']
    rows = json.loads(helm(c, 'list', '--filter', '^'+re.escape(name)+'$', '-o', 'json'))
    require(len(rows) == 1 and rows[0]['name'] == name and rows[0]['namespace'] == c['dbNamespace']
            and rows[0]['status'] == 'deployed' and rows[0]['chart'] == 'yugabyte-2026.1.2'
            and rows[0]['app_version'] == IMAGE.split(':')[1], 'Expected the deployed, pinned Yugabyte Helm release')
    actual = json.loads(helm(c, 'get', 'values', name, '-o', 'json'))
    for profile in db.PROFILES:
        for partition in range(3):
            if actual == step_values(c, profile, partition):
                return profile, partition
    raise ValueError('Unreviewed Helm values. Refusing to replace settings, resources or storage.')


def manifest(c, raw, profile, partition):
    """Compare rendered resources, allowing only catalog flag, TServer memory, rollout partition and checksum."""
    try:
        import yaml
    except ImportError:
        raise ValueError('PyYAML is required for Helm manifest comparison (Fedora: python3-pyyaml)') from None
    docs = {}
    try:
        for obj in yaml.safe_load_all(raw):
            if obj is None:
                continue
            key = (obj['kind'], obj['metadata']['name'])
            require(key not in docs, 'Duplicate object in database chart')
            docs[key] = obj
    except yaml.YAMLError:
        raise ValueError('Cannot parse Helm manifest') from None
    prefix = c['database']['prefix']
    secret = docs['Secret', prefix+'-tserver-gflags']['stringData']
    lines = secret['server.conf.template'].splitlines()
    flag = '--'+db.PRELOAD_FLAG+'='
    found = [line for line in lines if line.startswith(flag)]
    require(found == ([flag+db.PRELOAD_CATALOGS] if profile in db.PRELOAD_PROFILES else []),
            'Chart did not render the requested catalog policy')
    mem_flag = '--memory_limit_hard_bytes='
    memory_lines = [line for line in lines if line.startswith(mem_flag)]
    require(len(memory_lines) == 1 and re.fullmatch(r'[0-9]+', memory_lines[0][len(mem_flag):]),
            'Missing or invalid TServer memory_limit_hard_bytes')
    hard_bytes = int(memory_lines[0][len(mem_flag):])
    limit_bytes = (4 if profile in db.LARGE_PROFILES else 2) * GIB
    require(0 < hard_bytes <= limit_bytes, 'TServer process memory flag exceeds container limit')
    secret['server.conf.template'] = [mem_flag+'<validated>' if line.startswith(mem_flag) else line
                                     for line in lines if not line.startswith(flag)]
    spec = docs['StatefulSet', prefix+'-yb-tserver']['spec']
    containers = spec['template']['spec']['containers']
    selected = [v for v in containers if v['name'] == 'yb-tserver']
    require(len(selected) == 1, 'Expected one yb-tserver container')
    resources = selected[0]['resources']
    expected_resources = db.values(c, profile)['resource']['tserver']
    require(all(resources[field]['memory'] == expected_resources[field]['memory']
                for field in ('requests', 'limits')), 'Unexpected TServer memory values')
    for field in ('requests', 'limits'):
        resources[field].pop('memory')
    strategy = spec['updateStrategy']
    require(strategy['type'] == 'RollingUpdate' and strategy['rollingUpdate'].pop('partition') == partition,
            'Chart does not support a partitioned TServer update')
    checksum = spec['template']['metadata']['annotations'].pop('checksum/gflags')
    require(re.fullmatch('[a-f0-9]{64}', str(checksum)), 'Unexpected TServer configuration checksum')
    return docs, checksum, hard_bytes, limit_bytes


@step('Verify Helm changes')
def prepare(c, directory, source, target, ts):
    require(shutil.which('helm'), 'Helm is required')
    d = c['database']
    chart = Path(directory)/'yugabyte-2026.1.2.tgz'
    helm(c, 'pull', 'yugabyte', '--repo', 'https://charts.yugabyte.com', '--version', d['chartVersion'],
         '--destination', directory)
    require(chart.is_file(), 'Pinned database chart unavailable')
    original, old_sum, old_mem, old_limit = manifest(c, helm(c, 'get', 'manifest', d['release']), *source)
    require(ts['spec']['template']['metadata']['annotations']['checksum/gflags'] == old_sum,
            'Live TServer configuration does not match the Helm release')
    checksums = {}
    for part in (2, 1, 0):
        raw = helm(c, 'template', d['release'], str(chart), '--is-upgrade', '--no-hooks',
                   '--api-versions', 'policy/v1/PodDisruptionBudget', '--kube-version', c['k3sVersion'].split('+')[0], '--values', '-',
                   data=json.dumps(step_values(c, target, part)))
        rendered, new_sum, new_mem, new_limit = manifest(c, raw, target, part)
        # Allow rounding by at most one byte when the chart derives a ratio.
        require(abs(new_mem * old_limit - old_mem * new_limit) <= max(old_limit, new_limit),
                'Unexpected change to TServer memory limit ratio')
        same_policy = ((target in db.PRELOAD_PROFILES) == (source[0] in db.PRELOAD_PROFILES)
                       and old_mem == new_mem)
        require(rendered == original and (new_sum == old_sum) == same_policy,
                'Unexpected manifest changes outside TServer catalog policy or unchanged checksum')
        checksums[part] = new_sum
    require(len(set(checksums.values())) == 1, 'Partition change also changes the TServer template')
    return chart, checksums[0]


def check_replication(c):
    rows = [line.split() for line in db.admin(c, 'list_all_masters').splitlines()[1:] if line.strip()]
    leaders = [row[1].split('.')[0] for row in rows if len(row) >= 4 and row[2:4] == ['ALIVE', 'LEADER']]
    require(len(leaders) == 1 and leaders[0] in {db.pod(c, 'master', i) for i in range(3)},
            'No unique pinned master leader')
    for endpoint, key in [('tablet-replication', 'leaderless_tablets'),
                          ('tablet-under-replication', 'underreplicated_tablets')]:
        raw = db.kubectl(c, '-n', c['dbNamespace'], 'exec', leaders[0], '-c', 'yb-master', '--',
                         'curl', '--fail', '--silent', '--show-error', '--max-time', '15',
                         'http://127.0.0.1:7000/api/v1/'+endpoint, label='Check '+endpoint)
        report = json.loads(raw)
        require(not report.get('error') and report.get(key) == [], 'Unsafe RF3 health: '+key)


def inventory(c, kube):
    ns, prefix = c['dbNamespace'], c['database']['prefix']
    pods = {}
    for component in ('master', 'tserver'):
        name = prefix+'-yb-'+component
        sts = kube.get('statefulset', name, ns)
        require(sts and sts['metadata']['annotations'].get('meta.helm.sh/release-name') == c['database']['release']
                and sts['metadata']['annotations'].get('meta.helm.sh/release-namespace') == ns
                and sts['spec']['replicas'] == 3, 'Unexpected owner or replicas for '+name)
        if component == 'tserver':
            ts = sts
            require(sts['spec']['updateStrategy']['type'] == 'RollingUpdate', 'Expected rolling TServer updates')
        for i in range(3):
            pod = kube.get('pod', db.pod(c, component, i), ns)
            require(pod and not pod['metadata'].get('deletionTimestamp')
                    and [r['uid'] for r in pod['metadata']['ownerReferences'] if r.get('controller')] == [sts['metadata']['uid']]
                    and [v['image'] for v in pod['spec']['containers'] if v['name'] == 'yb-'+component] == [IMAGE]
                    and any(x['type'] == 'Ready' and x['status'] == 'True' for x in pod['status']['conditions']),
                    'Missing, foreign, unready or wrong-version pod: '+db.pod(c, component, i))
            pods[component, i] = (pod['metadata']['uid'], pod['spec']['nodeName'],
                                   pod['metadata']['labels']['controller-revision-hash'],
                                   tuple(sorted((x['name'], x['restartCount']) for x in pod['status']['containerStatuses'])))
    return ts, pods


@step('RF3 health and placement')
def healthy(c, kube, universe):
    require(db.verify_cluster(c, catalog_change=True) == universe, 'Database identity changed')
    db.verify_service(c)
    check_replication(c)
    return inventory(c, kube)


# Diagnostics only, on a fresh short-lived ysqlsh connection. No SQL from the
# operator, no result rows, no SQL or query parameters printed or persisted.
BENCH = r"""
SET ROLE tf_education;
BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY;
SET LOCAL yb_follower_read_staleness_ms = 30000;
SET LOCAL yb_read_from_followers = true;
SET LOCAL statement_timeout = '20s';
\timing on
EXPLAIN (ANALYZE, DIST, COSTS OFF) SELECT * FROM public."Courses"
 ORDER BY ("ParentCourseId" IS NOT NULL), "ParentCourseId", "Sort", "Title";
\timing off
ROLLBACK;
"""


def parse_measurement(raw):
    def one(pattern):
        matches = re.findall(pattern, raw, re.MULTILINE)
        require(len(matches) == 1, 'Incomplete or ambiguous YSQL EXPLAIN DIST measurement')
        return matches[0]
    return {'catalog_reads': int(one(r'^[ \t]*Catalog Read Requests:\s*(\d+)\s*$')),
            'query_ms': float(one(r'^[ \t]*Time:\s*([\d.]+)\s*ms\b'))}


def sample(c, i, node):
    start = time.monotonic()
    report = parse_measurement(db.sql(c, db.db_name('education'), BENCH, ordinal=i))
    report['session_ms'] = round((time.monotonic()-start)*1000, 1)
    print(f"Fresh YSQL {node}: catalog_reads={report['catalog_reads']} query_ms={report['query_ms']} "
          f"session_with_kubectl_ms={report['session_ms']}", flush=True)
    return report


@step('Measure fresh YSQL sessions')
def measure(c, i, node):
    reports = [sample(c, i, node) for _ in range(3)]
    result = {key: statistics.median(row[key] for row in reports) for key in reports[0]}
    print(f"Median of 3 fresh YSQL sessions on {node}: {result}", flush=True)
    return result


def fence(c, kube, nonce):
    _, record = maintenance.read(c, kube)
    require(record and record['phase'] == 'paused' and record['nonce'] == nonce,
            'Expected the same drained maintenance window')
    maintenance.assert_fenced(c, kube, record)

def settled(ts, pods, part, checksum=None):
    spec, status = ts['spec'], ts['status']
    return (ts['metadata']['generation'] == status.get('observedGeneration')
            and spec['updateStrategy']['rollingUpdate'].get('partition', 0) == part
            and (not checksum or spec['template']['metadata']['annotations']['checksum/gflags'] == checksum)
            and all(pods['tserver', i][2] == status.get('updateRevision') for i in range(part, 3)))


def wait_step(c, kube, universe, part, checksum, previous):
    start = time.monotonic()
    while time.monotonic() - start < 600:
        try:
            sts, pods = inventory(c, kube)
            if settled(sts, pods, part, checksum):
                sts, pods = healthy(c, kube, universe)
                if settled(sts, pods, part, checksum):
                    break
        except (ValueError, KeyError, subprocess.TimeoutExpired):
            pass  # pod replacement / startup in progress
        print(f"Waiting for TServer {part}, YSQL and RF3 ({int(time.monotonic()-start)}s)", flush=True)
        time.sleep(10)
    else:
        raise ValueError('TServer or RF3 did not recover. Leave maintenance active and inspect database-catalog status')
    require(all(pods[k] == old for k, old in previous.items() if k != ('tserver', part))
            and pods['tserver', part][1] == previous['tserver', part][1],
            'Unexpected restart or relocation outside the selected TServer')
    if pods['tserver', part][0] != previous['tserver', part][0]:
        require(all(count == 0 for _, count in pods['tserver', part][3]),
                'Restart during TServer startup. Check memory and logs before continuing')
    return pods


def expected(current, pin, job):
    if not job:
        require(current == (pin, 0), 'Helm and pinned state disagree')
        return [pin]*3
    source = tuple(job['source'])
    start = job['profiles']
    require(job['target'] in db.PROFILES and len(start) == 3
            and all(item in db.PROFILES for item in start)
            and (current == source or current[0] == job['target']), 'Unexpected catalog transition state')
    if current == source:
        return start
    return [current[0] if i >= current[1] else start[i] for i in range(3)]


def check_memory_profiles(c, kube, profiles):
    for i, profile in enumerate(profiles):
        item = kube.get('pod', db.pod(c, 'tserver', i), c['dbNamespace'])
        require(item, 'Missing TServer '+str(i))
        db.require_tserver_memory(c, item, profile)


def memory_sample(c, kube, ordinal, node, *, active=False, minimum=3*GIB):
    stats = json.loads(kube.run('get', '--raw', f'/api/v1/nodes/{node}/proxy/stats/summary',
                                request_timeout='15s', timeout=20))
    available = stats['node']['memory']['availableBytes']
    matches = [container['memory'] for pod in stats['pods']
               if pod['podRef']['namespace'] == c['dbNamespace']
               and pod['podRef']['name'] == db.pod(c, 'tserver', ordinal)
               for container in pod.get('containers', []) if container['name'] == 'yb-tserver']
    require(len(matches) == 1 and type(available) is int, 'Missing TServer kubelet memory metrics: '+node)
    usage = matches[0]['usageBytes']
    working = matches[0]['workingSetBytes']
    require(type(usage) is int and type(working) is int and min(available, usage, working) >= 0,
            'Invalid memory metrics: '+node)
    print(f'Memory {node}: available={available/GIB:.2f}GiB TServer usage={usage/GIB:.2f}GiB working={working/GIB:.2f}GiB', flush=True)
    require(available >= minimum, 'Insufficient node memory reserve: '+node)
    if active:
        require(usage < 4*GIB*0.85, 'TServer exceeds 85% of 4GiB: '+node)
    return usage


def capacity_check(c, kube, pods, profiles, *, expand_only=False):
    for i, profile in enumerate(profiles):
        if expand_only and profile in db.LARGE_PROFILES:
            continue
        extra = 0 if profile in db.LARGE_PROFILES else 2*GIB
        memory_sample(c, kube, i, pods['tserver', i][1], minimum=3*GIB+extra)


@step('Concurrent YSQL connection memory canary')
def session_canary(c, kube, i, pods, credentials):
    node = pods['tserver', i][1]
    services = [s for s in db.SERVICES if s != 'minecraft' or c.get('minecraftEnabled')]
    if node == c['storageNode']:
        services.append('solutions')  # rating-worker has its own pool
    def connect(service):
        # Same login and version check as an API physical connection. Hold the
        # session briefly; no application rows, mutations or query warmup.
        result = db.sql(c, db.db_name(service),
                        "SELECT version(); SELECT pg_sleep(20);", service=service,
                        password=credentials[service]['password'], ordinal=i)
        require('-YB-' in result, 'Canary YSQL connection failed: '+service)
    with ThreadPoolExecutor(max_workers=len(services)) as executor:
        futures = [executor.submit(connect, service) for service in services]
        pending = set(futures)
        peak = 0
        while pending:
            peak = max(peak, memory_sample(c, kube, i, node, active=True))
            _, pending = wait(pending, timeout=2, return_when=ALL_COMPLETED)
        for future in futures:
            future.result()
    peak = max(peak, memory_sample(c, kube, i, node, active=True))
    require(inventory(c, kube)[1] == pods, 'Database restart during memory canary')
    print(f'PASS: {node} {len(services)} concurrent session attempts, sampled peak={peak/GIB:.2f}GiB', flush=True)


def verify_step(c, kube, current, pin, job, pods, credentials):
    profiles = expected(current, pin, job)
    check_memory_profiles(c, kube, profiles)
    for i, profile in enumerate(profiles):
        db.verify_catalog_flags(c, i, profile)
    if job and current[0] == job['target']:
        i = current[1]
        db.follower_wait_policy(c)
        if current[0] == NATIVE:
            before = job['before'][i]
            now = measure(c, i, pods['tserver', i][1])
            require(before['catalog_reads'] < 100 or 2*now['catalog_reads'] <= before['catalog_reads'],
                    'Insufficient catalog read reduction. Do not resume. Run tf database-catalog rollback')
            require(now['session_ms'] <= max(before['session_ms']*1.25, before['session_ms']+500),
                    'Total fresh session time regressed. Do not resume. Run tf database-catalog rollback')
            require(now['query_ms'] < 1000 or now['query_ms'] < before['query_ms'] * 0.75,
                    'Cold query still slow. Do not resume. Run tf database-catalog rollback')
            session_canary(c, kube, i, pods, credentials)


def transition(c, kube, state, current, pods, pin, job, target, chart, checksum, credentials):
    _, record = maintenance.read(c, kube)
    require(record and record['phase'] == 'paused', 'Drain first, then tf maintenance enter --ack drained')
    nonce = record['nonce']
    fence(c, kube, nonce)
    data = state['data']
    universe = data['universeUuid']
    require(not job or job['nonce'] == nonce, 'Different maintenance window')
    if not job or job['target'] != target:
        require(not job or target in (ORIGINAL, MEMORY), 'Finish the existing rollback first')
        before = []
        if target == NATIVE:
            before = [measure(c, i, pods['tserver', i][1]) for i in range(3)]
        job = dict(nonce=nonce, target=target, source=list(current),
                   profiles=expected(current, pin, job), before=before)
        data = dict(data, catalogChange=json.dumps(job))
        db.save_state(c, data, state)
    else:
        # A previous process may have exited after Helm changed the partition
        # but before it checked the new server. Never skip that measurement.
        verify_step(c, kube, current, pin, job, pods, credentials)
    start = current[1]-1 if current[0] == target else 2
    for part in range(start, -1, -1):
        with step(f"Catalog {target} / TServer {part} / {pods['tserver', part][1]}"):
            fence(c, kube, nonce)
            require(db.get_state(c)['data'] == data and installed(c) == current,
                    'Concurrent change to pinned state or Helm release')
            ts, live = healthy(c, kube, universe)
            require(live == pods and settled(ts, live, current[1]), 'Cluster changed before the next step')
            for i, profile in enumerate(expected(current, pin, job)):
                db.verify_catalog_flags(c, i, profile)
            print(f"Updating TServer {part} on {pods['tserver', part][1]} -> {target}", flush=True)
            helm(c, 'upgrade', c['database']['release'], str(chart), '--reset-values', '--no-hooks',
                 '--timeout', '10m', '--values', '-', data=json.dumps(step_values(c, target, part)))
            current = installed(c)
            require(current == (target, part), 'Unexpected Helm result. Inspect database-catalog status')
            pods = wait_step(c, kube, universe, part, checksum, pods)
            verify_step(c, kube, current, pin, job, pods, credentials)
    fence(c, kube, nonce)
    require(installed(c) == (target, 0), 'Helm has not finished the requested transition')
    ts, live = healthy(c, kube, universe)
    require(live == pods and settled(ts, live, 0, checksum), 'Final TServer state changed')
    for i in range(3):
        db.verify_catalog_flags(c, i, target)
    print('Verifying database logins and isolation on all three TServers...', flush=True)
    db.verify_auth(c, credentials)
    fence(c, kube, nonce)
    _, final_pods = healthy(c, kube, universe)
    require(final_pods == pods, 'Unexpected restart during final database checks')
    latest = db.get_state(c)
    require(latest['data'] == data, 'Database state changed before commit')
    final = dict(data, valuesHash=db.values_hash(c, target))
    final.pop('catalogChange')
    if target != ORIGINAL:
        final['catalogProfile'] = target
    else:
        final.pop('catalogProfile', None)
    db.save_state(c, final, latest)
    print('PASS: database catalog profile '+target+'. Run tf maintenance resume.', flush=True)


@step('Verify recovery before resuming applications')
def verify_recovery(config, kube, universe):
    c = db.load_config(config)
    state = db.get_state(c)
    require(state and state['data'].get('phase') == 'ready' and state['data'].get('universeUuid') == universe
            and db.checked_profile(c, state) in (ORIGINAL, MEMORY)
            and installed(c) == (db.checked_profile(c, state), 0),
            'Finish database-catalog rollback on the isolated database before resume')
    ts, pods = healthy(c, kube, universe)
    require(settled(ts, pods, 0), 'TServer rollout is not settled')
    parallel(range(3), lambda i: db.verify_catalog_flags(c, i, db.checked_profile(c, state)))


def operate(config, kube, action):
    c = db.load_config(config)
    require(shutil.which('helm'), 'Helm is required')
    require(len(db.db_nodes(c)) == 3, 'Catalog operation is restricted to three database nodes')
    state = db.get_state(c)
    require(state and state['data'].get('phase') == 'ready'
            and state['data'].get('chartVersion') == c['database']['chartVersion']
            and state['data'].get('restoreState') != 'in-progress', 'Expected a ready pinned RF3 database')
    pin = db.checked_profile(c, state, changing=True)
    job = json.loads(state['data']['catalogChange']) if 'catalogChange' in state['data'] else None
    print(f"Catalog pin={pin}, pending={job['target'] if job else 'none'}", flush=True)
    current = installed(c)
    print(f"Helm profile={current[0]}, partition={current[1]}", flush=True)
    if action == 'status':
        for i in range(3):
            item = kube.get('pod', db.pod(c, 'tserver', i), c['dbNamespace'])
            require(item, 'Missing TServer '+str(i))
            resources = next(v.get('resources', {}) for v in item['spec']['containers'] if v['name']=='yb-tserver')
            print(f"TServer {i} on {item['spec']['nodeName']}: {resources} {db.catalog_flags(c, i)}", flush=True)
        return
    _, marker = maintenance.read(c, kube)
    if (marker or {}).get('isolationUniverse'):
        require(action == 'rollback' and marker['isolationUniverse'] == state['data']['universeUuid'],
                'Only rollback of the isolated database is permitted')
    if action == 'rollback' and marker and marker['phase'] == 'paused':
        fence(c, kube, marker['nonce'])
        with step('Waiting for stable TServers after isolation'):
            wait_recovery(c, kube)
    require(not job or action in ('apply', 'rollback'), 'Resume the pending transition or roll back first')
    ts, pods = healthy(c, kube, state['data']['universeUuid'])
    require(settled(ts, pods, current[1]), 'TServer rollout is not settled. Wait and retry')
    profiles = expected(current, pin, job)
    check_memory_profiles(c, kube, profiles)
    for i, profile in enumerate(profiles):
        db.verify_catalog_flags(c, i, profile)
    if action == 'observe':
        require(not job and pin in db.LARGE_PROFILES, 'Observe requires a completed 4Gi profile')
        for _ in range(13):
            for i in range(3):
                memory_sample(c, kube, i, pods['tserver', i][1], active=True)
            require(inventory(c, kube)[1] == pods, 'Database restart during observation')
            if _ != 12:
                time.sleep(5)
        print('PASS: observed stable TServers for at least 60 seconds.')
        return
    if action == 'measure':
        for i in range(3):
            measure(c, i, pods['tserver', i][1])
        return
    # Once expanded, rollback of catalog caches keeps the larger memory budget.
    expanded = any(p in db.LARGE_PROFILES for p in (pin, current[0], *profiles))
    target = (MEMORY if expanded else ORIGINAL) if action == 'rollback' else NATIVE
    if action in ('plan', 'apply'):
        capacity_check(c, kube, pods, profiles)
    elif action == 'rollback' and expanded and any(p not in db.LARGE_PROFILES for p in profiles):
        capacity_check(c, kube, pods, profiles, expand_only=True)
    if not job and target == pin:
        print('Already verified: '+pin)
        return
    with tempfile.TemporaryDirectory(prefix='tf-catalog-') as tmp:
        chart, checksum = prepare(c, tmp, current, target, ts)
        if action == 'plan':
            print('PLAN ONLY: one TServer at a time (2,1,0), TServer RAM 4GiB, no master or PVC changes. '+db.PRELOAD_CATALOGS)
            return
        require(action in ('apply', 'rollback'), 'Invalid operation')
        credentials = db.read_credentials(Path(config).parent/'db-credentials.json')
        transition(c, kube, state, current, pods, pin, job, target, chart, checksum, credentials)
