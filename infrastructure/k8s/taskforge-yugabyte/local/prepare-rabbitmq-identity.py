#!/usr/bin/env python3
"""Pin the existing lab RabbitMQ node before replacing its Deployment Pod.

No queue/data directory is renamed or deleted. A live legacy node may be
adopted; an offline unpinned PVC requires investigation instead of a fresh node.
"""
import argparse
import json
from pathlib import Path
import re
import subprocess
import sys

NS = 'taskforge-k3s-lab'
DEFAULT_NODE = 'rabbit@taskforge-rabbitmq'
NODE = re.compile(r'rabbit@[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\Z')
LOCAL = Path(__file__).resolve().parent


def run(*args, **kwargs):
    kwargs.setdefault('timeout', 60)
    return subprocess.run(args, check=True, **kwargs)


def kube(*args, **kwargs):
    return run('kubectl', '-n', NS, *args, capture_output=True, text=True, **kwargs).stdout.strip()


def node_name(value):
    if not isinstance(value, str) or not NODE.fullmatch(value):
        raise ValueError('unsupported node name; only the isolated short-name broker can be adopted')
    return value


def owned(resource, kind, uid):
    return any(owner.get('kind') == kind and owner.get('uid') == uid and owner.get('controller')
               for owner in resource.get('metadata', {}).get('ownerReferences', []))


def prepare(quiesce=None):
    def selected(value):
        if quiesce is not None and value != node_name(quiesce):
            raise ValueError('broker identity changed during installation; no template was replaced')
        return value

    namespace = run('kubectl', 'get', 'namespace', NS, '--ignore-not-found', '-o', 'json',
                    capture_output=True, text=True).stdout.strip()
    if not namespace:
        return selected(DEFAULT_NODE)
    if json.loads(namespace).get('metadata', {}).get('labels', {}).get('taskforge.io/use') != 'k3s-isolated-lab':
        raise ValueError('namespace is not the owned local lab')
    raw = kube('get', 'deployment/rabbitmq', '--ignore-not-found', '-o', 'json')
    if not raw:
        if kube('get', 'pvc/rabbitmq-data', '--ignore-not-found', '-o', 'name'):
            raise ValueError('PVC exists without its Deployment; restore the known node identity before installation')
        return selected(DEFAULT_NODE)
    deployment = json.loads(raw)
    spec = deployment['spec']
    pod = spec['template']['spec']
    containers = pod.get('containers', [])
    if (spec.get('replicas', 1) not in (0, 1) or spec.get('strategy', {}).get('type') != 'Recreate'
            or len(containers) != 1 or containers[0].get('name') != 'rabbitmq'
            or not any(v.get('name') == 'data' and v.get('persistentVolumeClaim', {}).get('claimName') == 'rabbitmq-data'
                       for v in pod.get('volumes', []))
            or not any(v.get('name') == 'data' and v.get('mountPath') == '/var/lib/rabbitmq'
                       and not v.get('subPath') for v in containers[0].get('volumeMounts', []))):
        raise ValueError('Deployment does not match the single-node lab PVC contract')
    env = {item['name']: item.get('value') for item in containers[0].get('env', [])}
    pinned = env.get('RABBITMQ_NODENAME')
    if pinned:
        node_name(pinned)
        if (pod.get('hostname') != pinned.split('@')[1]
                or env.get('RABBITMQ_MNESIA_DIR') != '/var/lib/rabbitmq/mnesia/' + pinned
                or env.get('RABBITMQ_USE_LONGNAME') != 'false'):
            raise ValueError('configured hostname/data path and pinned node name disagree')
        # Persisted configuration + startup PVC guard is sufficient on rerun.
        # Do not require a successful CLI RPC to repair a booting/CrashLoop Pod.
        return selected(pinned)
    replica_sets = json.loads(kube('get', 'replicasets', '-l', 'app=rabbitmq', '-o', 'json'))['items']
    owners = {r['metadata']['uid'] for r in replica_sets if owned(r, 'Deployment', deployment['metadata']['uid'])}
    pods = json.loads(kube('get', 'pods', '-l', 'app=rabbitmq', '-o', 'json'))['items']
    active = [p for p in pods if not p['metadata'].get('deletionTimestamp')
              and p.get('status', {}).get('phase') == 'Running'
              and any(owned(p, 'ReplicaSet', uid) for uid in owners)]
    if len(active) > 1:
        raise ValueError('multiple running broker Pods; refusing to choose a data owner')
    if not active:
        raise ValueError('legacy broker is offline; start it and rerun before replacing its unpinned identity')
    target = 'pod/' + active[0]['metadata']['name']
    actual = kube('exec', target, '-c', 'rabbitmq', '--', 'rabbitmqctl', '-q', 'eval', 'node().')
    # eval returns a quoted Erlang atom; permit no expression/escaping in input.
    if not (actual.startswith("'") and actual.endswith("'")):
        raise ValueError('unexpected RabbitMQ node identity response')
    actual = node_name(actual[1:-1])
    selected(actual)
    if pinned and actual != pinned:
        raise ValueError('live broker differs from the configured pinned identity')
    directory = json.loads(kube('exec', target, '-c', 'rabbitmq', '--', 'rabbitmqctl', '-q', 'eval',
                                'mnesia:system_info(directory).'))
    if directory != '/var/lib/rabbitmq/mnesia/' + actual:
        raise ValueError('live broker uses an unexpected data directory; no migration is attempted')
    members = kube('exec', target, '-c', 'rabbitmq', '--', 'rabbitmqctl', '-q', 'eval',
                   'length(rabbit_mnesia:cluster_nodes(all)).')
    if members != '1':
        raise ValueError('broker is not a single-node cluster; no migration is attempted')
    kube('exec', '-i', target, '-c', 'rabbitmq', '--', 'sh', '-s', '--',
         '/var/lib/rabbitmq', actual, 'pin-existing', input=(LOCAL / 'rabbitmq-volume-guard.sh').read_text())
    if quiesce is not None and not pinned:
        # A PVC marker alone cannot stop the OLD image from starting with a
        # different hostname. Pin its template and stop the sole replica in one
        # optimistic-concurrency update, immediately before the normal apply.
        # An interrupted install is resumable: the Deployment now retains its
        # identity even with zero Pods. Never rename existing quorum members.
        change = {
            'metadata': {'resourceVersion': deployment['metadata']['resourceVersion']},
            'spec': {'replicas': 0, 'template': {'spec': {
                'hostname': actual.split('@')[1],
                'containers': [{'name': 'rabbitmq', 'env': [
                    {'name': 'RABBITMQ_NODENAME', 'value': actual},
                    {'name': 'RABBITMQ_MNESIA_BASE', 'value': '/var/lib/rabbitmq/mnesia'},
                    {'name': 'RABBITMQ_MNESIA_DIR', 'value': '/var/lib/rabbitmq/mnesia/' + actual},
                    {'name': 'RABBITMQ_USE_LONGNAME', 'value': 'false'}]}]}}}}
        kube('patch', 'deployment/rabbitmq', '--type=strategic', '--patch', json.dumps(change))
        for item in pods:
            if any(owned(item, 'ReplicaSet', uid) for uid in owners):
                kube('wait', '--for=delete', 'pod/' + item['metadata']['name'], '--timeout=150s', timeout=160)
    print('PASS: existing RabbitMQ node identity adopted without moving data.', file=sys.stderr)
    return actual


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--quiesce', metavar='EXPECTED_NODE', help='pin and stop an old unpinned template immediately before apply')
    args = parser.parse_args()
    run(str(LOCAL / 'guard-local-context.sh'), stdout=sys.stderr)
    print(prepare(args.quiesce))


if __name__ == '__main__':
    try:
        main()
    except ValueError as error:
        print('BLOCKED: RabbitMQ identity: ' + str(error), file=sys.stderr)
        sys.exit(2)
    except (KeyError, TypeError, OSError, subprocess.SubprocessError):
        # Do not echo raw cluster JSON, command output, cookies or credentials.
        print('BLOCKED: unable to inspect the local RabbitMQ identity; preserve the PVC and verify broker health.', file=sys.stderr)
        sys.exit(2)
