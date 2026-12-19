# One-cluster file cutover. The original controller/PVC are retained.
# Native SeaweedFS filer.sync handles events; rclone is only an explicit
# initial transfer and verification tool.
from __future__ import annotations

import copy
import hashlib
import itertools
import json
import secrets
import time
from config import CLUSTER_LABEL, require

LABEL = 'taskforge.io/file-store'
CONTROL = 'taskforge.io/file-control'
QUARANTINE = 'taskforge.io/quarantine'
MARKER = 'taskforge-file-replication'
AUDIT_IMAGE = 'docker.io/rclone/rclone:1.76.1'


def digest(text):
    return hashlib.sha256(text.encode()).hexdigest()[:16]


def nodes(c):
    return sorted(n['name'] for n in c['nodes'] if n['roles']['fullApi'] or n['name'] == c['storageNode'])


def store_name(c, node):
    return 'seaweedfs' if node == c['storageNode'] else 'seaweedfs-' + digest(node)


def peer_name(node):
    return 'seaweedfs-peer-' + digest(node)


def sync_name(a, b):
    return 'seaweedfs-sync-' + digest('\n'.join(sorted((a, b))))


def infrastructure(c):
    return {*(store_name(c, n) for n in nodes(c)), *(sync_name(a, b) for a, b in itertools.combinations(nodes(c), 2))}


def own(c, obj):
    return obj and obj.get('metadata', {}).get('annotations', {}).get(CLUSTER_LABEL) == c['clusterId']


def bucket_name(values):
    value = next(v for v in values if v['kind'] == 'ConfigMap' and v['metadata']['name'] == 'taskforge-app-config')
    return value['data']['S3__Bucket']


def pvc_ids(c, kube):
    result = {}
    for n in nodes(c):
        name = store_name(c, n) + '-data'
        claim = kube.get('pvc', name, c['namespace'])
        require(own(c, claim) and claim.get('status', {}).get('phase') == 'Bound' and claim['metadata'].get('uid'),
                'Missing, foreign, or unbound file PVC: ' + name)
        result[n] = {'claim': name, 'uid': claim['metadata']['uid']}
    return result


def marker(c, kube, bucket):
    obj = kube.get('configmap', MARKER, c['namespace'])
    if obj is None:
        return None
    require(own(c, obj), 'Foreign file replication marker')
    value = json.loads(obj['data']['layout.json'])
    require(value.get('version') == 1 and value.get('bucket') == bucket
            and value.get('stores') == pvc_ids(c, kube),
            'File store topology or PVC identity changed; explicit recovery/reconciliation required')
    return value


def preflight(c, kube, values, prior, maintenance_record, requested):
    # Refuse a silent singleton-to-multi-store switch or a lost source PVC.
    bucket = bucket_name(values)
    completed = marker(c, kube, bucket)
    if completed:
        return completed
    service = kube.get('service', 'seaweedfs', c['namespace'])
    require(not service or own(c, service), 'Foreign existing S3 Service')
    require(not service or service['spec'].get('internalTrafficPolicy', 'Cluster') != 'Local',
            'Local S3 routing without a verified replication marker; inspect before retrying')
    if prior:
        require(requested and maintenance_record,
                'Replicated files require drained maintenance and tf up --replicate-files')
        source = kube.get('deployment', 'seaweedfs', c['namespace'])
        claim = kube.get('pvc', 'seaweedfs-data', c['namespace'])
        require(own(c, source) and own(c, claim) and claim.get('status', {}).get('phase') == 'Bound',
                'Existing file store/PVC missing or foreign; do not create an empty replacement')
        pod = source['spec']['template']['spec']
        terms = pod['affinity']['nodeAffinity']['requiredDuringSchedulingIgnoredDuringExecution']['nodeSelectorTerms']
        require(len(terms) == 1 and terms[0].get('matchFields') == [
            {'key': 'metadata.name', 'operator': 'In', 'values': [c['storageNode']]}],
            'Existing file store is not pinned to the configured original storageNode')
        require(any(v.get('persistentVolumeClaim', {}).get('claimName') == 'seaweedfs-data' for v in pod['volumes']),
                'Existing file store no longer mounts the original PVC')
    return None


def audit_script(mode, count, source_index=0):
    # Only numeric aliases, fixed verbs, and a generated probe key enter shell.
    require(mode in ('seed', 'check', 'probe') and 1 <= count <= 100 and 0 <= source_index < count,
            'Invalid file audit plan')
    peers = ' '.join('n'+str(i) for i in range(count))
    start = r'''set -eu
r() {
  rclone --config /dev/null --log-file /dev/null --log-level ERROR --stats 0 \
    --contimeout 5s --timeout 30s --retries 2 --low-level-retries 2 \
    --s3-no-check-bucket "$@" 2>/dev/null
}
for p in PEERS; do
  i=0
  until r lsf "$p:$BUCKET" --max-depth 1 >/dev/null; do
    i=$((i+1)); [ "$i" -lt 12 ] || { echo "TFSTORE S3 not ready $p"; exit 1; }
    sleep 3
  done
done
'''.replace('PEERS', peers)
    if mode == 'seed':
        return start + r'''for p in PEERS; do
  [ "$p" = SOURCE ] && continue
  echo "TFSTORE seeding SOURCE -> $p"
  # Copy only. No overwrite of different data, no deletion of target objects.
  r copy "SOURCE:$BUCKET" "$p:$BUCKET" --immutable --checksum --metadata --transfers 2 --checkers 4 --disable Copy ||
    { echo "TFSTORE seed failed $p"; exit 1; }
done
echo "TFSTORE seed passed"
'''.replace('PEERS', peers).replace('SOURCE', 'n'+str(source_index))
    if mode == 'check':
        return start + r'''for p in PEERS; do
  [ "$p" = SOURCE ] && continue
  echo "TFSTORE checking complete object set and bytes SOURCE <-> $p"
  r check "SOURCE:$BUCKET" "$p:$BUCKET" --download --checkers 2 ||
    { echo "TFSTORE mismatch or unavailable $p"; exit 1; }
done
r size "SOURCE:$BUCKET" --json
echo "TFSTORE byte verification passed"
'''.replace('PEERS', peers).replace('SOURCE', 'n'+str(source_index))
    return start + r'''prefix="_taskforge_replication_probe/$PROBE"
cleanup() {
  for origin in PEERS; do
    for target in PEERS; do
      r deletefile "$target:$BUCKET/$prefix/$origin.bin" >/dev/null 2>&1 || true
    done
  done
}
trap cleanup EXIT
for origin in PEERS; do
  # Different payload per origin proves every node accepts writes.
  printf 'taskforge file replication %s %s\n' "$PROBE" "$origin" > /tmp/expected
  r copyto /tmp/expected "$origin:$BUCKET/$prefix/$origin.bin" || exit 1
  for target in PEERS; do
    i=0
    until r cat "$target:$BUCKET/$prefix/$origin.bin" > /tmp/actual && cmp -s /tmp/expected /tmp/actual; do
      i=$((i+1)); [ "$i" -lt 40 ] || { echo "TFSTORE propagation failed $origin -> $target"; exit 1; }
      sleep 2
    done
    echo "TFSTORE replicated $origin -> $target"
  done
done
# Delete only our own exact test objects; confirm deletion reaches every peer.
for origin in PEERS; do
  r deletefile "$origin:$BUCKET/$prefix/$origin.bin" || exit 1
done
for target in PEERS; do
  i=0
  until r lsf "$target:$BUCKET" -R --files-only --include "/$prefix/**" > /tmp/list && [ ! -s /tmp/list ]; do
    i=$((i+1)); [ "$i" -lt 40 ] || { echo "TFSTORE probe deletion failed $target"; exit 1; }
    sleep 2
  done
done
trap - EXIT
echo "TFSTORE bidirectional replication and deletion passed"
'''.replace('PEERS', peers)


def remote_env(endpoints, bucket, probe=None):
    env = [{'name': 'BUCKET', 'value': bucket}]
    if probe:
        env.append({'name': 'PROBE', 'value': probe})
    for i, endpoint in enumerate(endpoints):
        for suffix, value in {'TYPE': 's3', 'PROVIDER': 'Other', 'ENV_AUTH': 'true',
                              'ENDPOINT': endpoint, 'REGION': 'us-east-1', 'FORCE_PATH_STYLE': 'true',
                              'NO_CHECK_BUCKET': 'true'}.items():
            env.append({'name': f'RCLONE_CONFIG_N{i}_{suffix}', 'value': value})
    return env


def audit_job(c, bucket, mode, order=None, source_index=None):
    order = nodes(c) if order is None else list(order)
    require(len(order) >= 2 and all(n in nodes(c) for n in order), 'Invalid audit node order')
    endpoints = [f"http://{peer_name(n)}.{c['namespace']}.svc.{c['clusterDomain']}:8333" for n in order]
    token = secrets.token_hex(12)
    name = 'taskforge-file-' + mode + '-' + token
    if source_index is None:
        source_index = order.index(c['storageNode']) if c['storageNode'] in order else 0
    require(0 <= source_index < len(order), 'Invalid audit source index')
    env = remote_env(endpoints, bucket, token)
    for name_, key in [('AWS_ACCESS_KEY_ID', 'S3_ACCESS_KEY'), ('AWS_SECRET_ACCESS_KEY', 'S3_SECRET_KEY')]:
        env.append({'name': name_, 'valueFrom': {'secretKeyRef': {'name': 'taskforge-s3-secrets', 'key': key}}})
    env.append({'name': 'HOME', 'value': '/tmp'})
    spec = {'automountServiceAccountToken': False, 'restartPolicy': 'Never',
            'nodeSelector': {CLUSTER_LABEL: c['clusterId'], 'taskforge.io/member': 'true'},
            'affinity': {'nodeAffinity': {'requiredDuringSchedulingIgnoredDuringExecution': {'nodeSelectorTerms': [
                {'matchFields': [{'key': 'metadata.name', 'operator': 'In', 'values': [c['storageNode']]}]}]}}},
            'containers': [{'name': 'audit', 'image': AUDIT_IMAGE, 'imagePullPolicy': 'IfNotPresent',
                            'command': ['/bin/sh', '-ec'], 'args': [audit_script(mode, len(order), source_index)],
                            'env': env, 'resources': {'requests': {'cpu': '50m', 'memory': '64Mi'}, 'limits': {'memory': '512Mi'}},
                            'securityContext': {'runAsNonRoot': True, 'runAsUser': 65534, 'runAsGroup': 65534,
                                                'allowPrivilegeEscalation': False, 'readOnlyRootFilesystem': True,
                                                'capabilities': {'drop': ['ALL']}, 'seccompProfile': {'type': 'RuntimeDefault'}},
                            'volumeMounts': [{'name': 'tmp', 'mountPath': '/tmp'}]}],
            'volumes': [{'name': 'tmp', 'emptyDir': {'sizeLimit': '64Mi'}}]}
    return {'apiVersion': 'batch/v1', 'kind': 'Job',
            'metadata': {'name': name, 'namespace': c['namespace'], 'annotations': {CLUSTER_LABEL: c['clusterId']}},
            'spec': {'backoffLimit': 0, 'activeDeadlineSeconds': 14400, 'ttlSecondsAfterFinished': 3600,
                     'template': {'metadata': {'labels': {'app': name, CONTROL: 'audit'}}, 'spec': spec}}}


def audit(c, kube, bucket, mode, order=None, source_index=None):
    job = audit_job(c, bucket, mode, order=order, source_index=source_index)
    name = job['metadata']['name']
    kube.create(job)
    print('File replication ' + mode + ' Job: ' + name, flush=True)
    deadline = time.monotonic() + 14460
    while True:
        live = kube.get('job', name, c['namespace'])
        require(own(c, live), 'File audit Job disappeared or is foreign')
        conditions = live.get('status', {}).get('conditions', [])
        terminal = next((v['type'] for v in conditions if v.get('status') == 'True' and v['type'] in ('Complete', 'Failed')), None)
        if terminal:
            print(kube.run('-n', c['namespace'], 'logs', 'job/'+name, '--tail=100', silent=True))
            require(terminal == 'Complete', 'File replication '+mode+' failed; no local cutover performed')
            return
        require(time.monotonic() < deadline, 'File audit Job has not finished; inspect its status before retry')
        time.sleep(3)


def split(values):
    sync, client, first = [], [], []
    for value in values:
        name = value['metadata']['name']
        if value['kind'] == 'Service' and name == 'seaweedfs':
            client.append(value)
        elif value['kind'] == 'Deployment' and value['metadata'].get('labels', {}).get(CONTROL) == 'sync':
            sync.append(value)
        else:
            first.append(value)
    require(len(client) == 1 and client[0]['spec'].get('internalTrafficPolicy') == 'Local',
            'Expected one strictly local S3 client Service')
    return first, sync, client


def bootstrap(c, kube, values, apply_values):
    # All application writers must be fenced (or a fresh install).
    # Keep the old Service until all original objects and every sync path pass.
    first, sync, client = split(values)
    bucket = bucket_name(values)
    for d in sync:
        name = d['metadata']['name']
        old = kube.get('deployment', name, c['namespace'])
        if old:
            require(own(c, old), 'Foreign replication worker: '+name)
            kube.run('-n', c['namespace'], 'scale', 'deployment/'+name, '--replicas=0')
            kube.run('-n', c['namespace'], 'rollout', 'status', 'deployment/'+name, '--timeout=180s', timeout=200, request_timeout='0')
    apply_values(first)
    claims = pvc_ids(c, kube)
    audit(c, kube, bucket, 'seed')
    # Stable source snapshot. Set checkpoints once AFTER copying history; never
    # pass fromTsMs on normal restarts. Look back for whole-second resolution.
    clocks = []
    for n in nodes(c):
        value = kube.run('-n', c['namespace'], 'exec', 'deployment/'+store_name(c,n),
                         '-c', 'seaweedfs', '--', 'date', '+%s', silent=True)
        require(value.isdigit(), 'Cannot read file store clock: '+n)
        clocks.append(int(value))
    require(max(clocks)-min(clocks) <= 10, 'File store clocks differ; synchronize host clocks before cutover')
    offset = str((min(clocks)-2)*1000)
    initial = copy.deepcopy(sync)
    for d in initial:
        d['spec']['template']['spec']['containers'][0]['args'] += ['-a.fromTsMs='+offset, '-b.fromTsMs='+offset]
    if initial:
        apply_values(initial)
        audit(c, kube, bucket, 'probe')
        # Recreate workers without reset arguments and prove resumed streams.
        apply_values(sync)
        audit(c, kube, bucket, 'probe')
    audit(c, kube, bucket, 'check')
    require(claims == pvc_ids(c, kube), 'File PVC identity changed during transfer')
    completed = {'version': 1, 'bucket': bucket, 'stores': claims}
    kube.create({'apiVersion':'v1','kind':'ConfigMap',
                 'metadata':{'name':MARKER,'namespace':c['namespace'],'annotations':{CLUSTER_LABEL:c['clusterId']}},
                 'data':{'layout.json':json.dumps(completed, sort_keys=True)}})
    apply_values(client)
    print('PASS: file replicas seeded, verified and local S3 routing activated', flush=True)


def status(c, kube, bucket):
    completed = marker(c, kube, bucket)
    require(completed, 'File replication is not yet activated')
    svc = kube.get('service', 'seaweedfs', c['namespace'])
    require(own(c, svc) and svc['spec'].get('internalTrafficPolicy') == 'Local'
            and svc['spec'].get('selector') == {LABEL:'true'}, 'Local S3 routing is not activated')
    items = kube.get('endpointslices', namespace=c['namespace'])['items']
    ready = {e.get('nodeName') for s in items
             if s['metadata'].get('labels', {}).get('kubernetes.io/service-name') == 'seaweedfs'
             for e in s.get('endpoints', []) if e.get('conditions', {}).get('ready') is True
             and e.get('conditions', {}).get('terminating') is not True}
    for n in nodes(c):
        print(f'{n}: {store_name(c,n)} PVC={completed["stores"][n]["claim"]} endpoint={"READY" if n in ready else "UNAVAILABLE"}')
    for a,b in itertools.combinations(nodes(c),2):
        obj = kube.get('deployment', sync_name(a,b), c['namespace'])
        print(f'{a} <-> {b}: worker={"RUNNING" if own(c,obj) and obj.get("status",{}).get("readyReplicas")==1 else "UNAVAILABLE"}')
    print('Controller readiness does not prove that all object bytes are synchronized; use tf files-check.')


def _expected_store_pvc_name(c, node):
    return store_name(c, node) + '-data'


def _live_pvc(c, kube, node):
    return kube.get('pvc', _expected_store_pvc_name(c, node), c['namespace'])


def _is_healthy_store(c, kube, node, expected):
    claim = _live_pvc(c, kube, node)
    return (claim is not None and own(c, claim)
            and claim.get('status', {}).get('phase') == 'Bound'
            and claim['metadata'].get('uid') == expected)


def quarantine_legacy(c, kube, target_node):
    """Mark and scale down any file-store resources for the node that do not
    match the expected hash-named inventory. Data is preserved; only scheduling
    and selection are disabled.
    """
    expected = {_expected_store_pvc_name(c, target_node)}
    expected.add(store_name(c, target_node))
    items = kube.get('persistentvolumeclaims', namespace=c['namespace'])['items']
    for claim in items:
        name = claim['metadata']['name']
        if not name.startswith('seaweedfs') or name in expected:
            continue
        if target_node not in name:
            continue
        patch = {'metadata': {'annotations': {QUARANTINE: 'true'}}}
        kube.run('-n', c['namespace'], 'patch', 'persistentvolumeclaim/'+name,
                 '--type=merge', '--patch-file=/dev/stdin', data=patch)
    items = kube.get('deployments', namespace=c['namespace'])['items']
    for deploy in items:
        name = deploy['metadata']['name']
        if not name.startswith('seaweedfs') or name in expected:
            continue
        if target_node not in name:
            continue
        patch = {'metadata': {'annotations': {QUARANTINE: 'true'}},
                 'spec': {'replicas': 0}}
        kube.run('-n', c['namespace'], 'patch', 'deployment/'+name,
                 '--type=merge', '--patch-file=/dev/stdin', data=patch)


def target_resources(c, values, target_node):
    """Return the rendered PVC, Deployment, peer Service and sync Deployments
    that belong to one node, preserving the manifest order.
    """
    want = {_expected_store_pvc_name(c, target_node), store_name(c, target_node),
            peer_name(target_node)}
    for other in nodes(c):
        if other != target_node:
            want.add(sync_name(target_node, other))
    return [v for v in values if v['metadata']['name'] in want
            and v['kind'] in ('PersistentVolumeClaim', 'Deployment', 'Service')]


def recover(c, kube, target_node, values, apply_values, ack=False):
    """Explicitly rebuild one per-node file store from healthy replicas.

    The marker must already exist (initial cutover is performed by bootstrap).
    Legacy PVC/Deployments are quarantined, not deleted. The source is chosen
    from healthy replicas; if there are several, they are first checked against
    each other and the command fails closed on mismatch.
    """
    require(target_node in nodes(c), 'Node is not a file store node: ' + target_node)
    require(target_node != c['storageNode'],
            'Recovery of the original storageNode is not supported by this command')
    require(ack, 'Recovery quarantines legacy resources; pass --ack quarantine-legacy')
    bucket = bucket_name(values)
    completed = marker(c, kube, bucket)
    require(completed, 'File replication marker is missing; use tf up --replicate-files for initial cutover')
    expected_uid = completed['stores'][target_node]['uid']
    claim = _live_pvc(c, kube, target_node)
    if claim and own(c, claim) and claim.get('status', {}).get('phase') == 'Bound' and claim['metadata'].get('uid') == expected_uid:
        print(f'File store for {target_node} is already healthy ({expected_uid}); nothing to recover')
        return

    sources = [n for n in nodes(c) if n != target_node
               and _is_healthy_store(c, kube, n, completed['stores'][n]['uid'])]
    require(sources, 'No healthy source replica found for ' + target_node)

    if len(sources) > 1:
        audit(c, kube, bucket, 'check', order=sources)
        print('Source replicas agree; proceeding with recovery', flush=True)

    source = sources[0]
    quarantine_legacy(c, kube, target_node)

    resources = target_resources(c, values, target_node)
    apply_values(resources)

    store = store_name(c, target_node)
    kube.run('-n', c['namespace'], 'rollout', 'status', 'deployment/' + store,
             '--timeout=300s', timeout=320, request_timeout='0')

    audit(c, kube, bucket, 'seed', order=[source, target_node], source_index=0)

    sync_deployments = [v for v in values
                        if v['kind'] == 'Deployment'
                        and v['metadata']['name'] in {sync_name(target_node, o) for o in nodes(c) if o != target_node}]
    if sync_deployments:
        apply_values(sync_deployments)
        audit(c, kube, bucket, 'probe', order=[source, target_node], source_index=0)

    audit(c, kube, bucket, 'check')

    new_claims = pvc_ids(c, kube)
    require(all(new_claims[n]['uid'] == completed['stores'][n]['uid'] for n in nodes(c) if n != target_node),
            'A healthy source replica changed identity during recovery')
    updated = copy.deepcopy(completed)
    updated['stores'][target_node] = new_claims[target_node]
    kube.apply({'apiVersion': 'v1', 'kind': 'ConfigMap',
                'metadata': {'name': MARKER, 'namespace': c['namespace'],
                             'annotations': {CLUSTER_LABEL: c['clusterId']}},
                'data': {'layout.json': json.dumps(updated, sort_keys=True)}})
    print(f'PASS: file store recovered on {target_node}; marker updated to {new_claims[target_node]["uid"]}', flush=True)
