#!/usr/bin/env python3
"""Idempotent local workload retirement; no legacy/remote deployment access."""
import json
from pathlib import Path
import subprocess
import sys

NS = 'taskforge-k3s-lab'
RETIRED = ('content-api', 'telegram-quiz-bot')
PREFIX = 'ghcr.io/pivasya/taskforge-k3s-lab'


def kube(*args):
    return subprocess.check_output(['kubectl', '-n', NS, *args], text=True, timeout=120)


def get(ref):
    output = kube('get', ref, '--ignore-not-found', '-o', 'json').strip()
    return json.loads(output) if output else None


def require(condition, msg):
    if not condition:
        raise ValueError(msg)


def plan():
    ns = get(f'namespace/{NS}')
    if ns is None:
        return None
    require(ns['metadata'].get('labels', {}).get('taskforge.io/use') == 'k3s-isolated-lab', 'namespace is not the owned lab')
    pending = []
    # Validate every candidate before deleting anything. Never use label-based
    # bulk deletion or prune an arbitrary manifest directory.
    for name in RETIRED:
        for kind, resource_name in [('deployment', name), ('service', name), ('job', f'migrate-{name}-lab1')]:
            ref = f'{kind}/{resource_name}'
            obj = get(ref)
            if obj is None:
                continue
            meta, spec = obj['metadata'], obj['spec']
            require(meta.get('namespace') == NS and meta.get('name') == resource_name, f'unexpected resource {ref}')
            if kind == 'service':
                require(spec.get('selector') == {'app': name} and spec.get('type', 'ClusterIP') == 'ClusterIP', f'unexpected Service selector/type: {ref}')
            else:
                labels = meta.get('labels', {})
                require(labels.get('app') == name and labels.get('taskforge.io/release') == 'lab1', f'unowned {ref}')
                pod = spec['template']
                require(pod['metadata']['labels'].get('app') == name, f'unexpected pod labels: {ref}')
                containers = pod['spec']['containers']
                require(len(containers) == 1 and containers[0].get('name') == name and containers[0].get('image') == f'{PREFIX}/{name}:lab-local-v1', f'unexpected image: {ref}')
                if kind == 'deployment':
                    require(spec.get('selector', {}).get('matchLabels') == {'app': name}, f'unexpected Deployment selector: {ref}')
                else:
                    require(not obj.get('status', {}).get('active', 0), f'active migration: {ref}')
            pending.append(ref)
    return pending


def retire():
    pending = plan()
    if pending is None:
        return
    for ref in pending:
        print(kube('delete', ref, '--ignore-not-found', '--wait=true', '--timeout=90s').strip())
    # Merge-patch only the retired keys; preserve custom configuration and
    # every remaining secret. Do not fetch or print secret values.
    for ref, keys in [('configmap/taskforge-app-config', ('Services__ContentApi',)),
                      ('secret/taskforge-db-connections', RETIRED)]:
        if kube('get', ref, '--ignore-not-found', '-o', 'name').strip():
            print(kube('patch', ref, '--type=merge', '-p', json.dumps({'data': dict.fromkeys(keys)})).strip())
    print('PASS: retired language workloads and connection keys absent from the local lab; database data retained')


if __name__ == '__main__':
    try:
        # Also guard the Python entrypoint against direct invocation.
        subprocess.run([str(Path(__file__).with_name('guard-local-context.sh'))], check=True)
        retire()
    except (ValueError, KeyError, subprocess.SubprocessError) as exc:
        print(f'BLOCKED: local retirement: {exc}', file=sys.stderr)
        sys.exit(1)
