#!/usr/bin/env python3
"""Record verified source fingerprints on existing successful migration Jobs.

Read-only unless --apply is supplied. No database or Pod is modified.
"""
from __future__ import annotations

import argparse
import importlib.util
import json
from pathlib import Path
import re
import shlex
import subprocess
import sys

ROOT = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location('migration_fingerprints', ROOT / 'scripts/ci/k3s-migration-fingerprints.py')
assert spec and spec.loader
fingerprints = importlib.util.module_from_spec(spec)
spec.loader.exec_module(fingerprints)
ANNOTATION = 'taskforge.io/migration-fingerprint'


def kubectl(host, args, data=None):
    remote = ' '.join(shlex.quote(x) for x in ['sudo', '-n', 'k3s', 'kubectl', *args])
    result = subprocess.run(['ssh', '-o', 'BatchMode=yes', '-o', 'ConnectTimeout=10', '--', host, remote],
                            input=data, capture_output=True, text=True, timeout=40)
    if result.returncode:
        raise ValueError(f'Kubernetes request failed: {result.stderr.strip()[:300]}')
    return result.stdout


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--control', required=True)
    parser.add_argument('--config', default=str(ROOT / 'deploy/cluster.json'))
    parser.add_argument('--apply', action='store_true')
    args = parser.parse_args()
    if not re.fullmatch(r'[A-Za-z0-9_][A-Za-z0-9_.@:-]*', args.control):
        raise ValueError('invalid SSH target')
    config = json.loads(Path(args.config).read_text())
    namespace, cluster, cluster_id = config['namespace'], config['clusterName'], config['clusterId']
    nodes = json.loads(kubectl(args.control, ['get', 'nodes', '-o', 'json']))['items']
    if not any(n.get('metadata', {}).get('labels', {}).get('taskforge.io/cluster-id') == cluster_id for n in nodes):
        raise ValueError('connected Kubernetes cluster does not match local configuration')
    jobs = json.loads(kubectl(args.control, ['-n', namespace, 'get', 'jobs', '-o', 'json']))['items']
    records = []
    for service, directory in fingerprints.SERVICES.items():
        candidates = [job for job in jobs if job.get('metadata', {}).get('labels', {}).get('taskforge.io/cluster') == cluster
                      and job['metadata'].get('labels', {}).get('app') == service
                      and job.get('spec', {}).get('template', {}).get('metadata', {}).get('labels', {}).get('taskforge.io/role') == 'migration']
        if not candidates:
            raise ValueError(f'missing migration Job for {service}')
        job = max(candidates, key=lambda x: x['metadata'].get('creationTimestamp', ''))
        conditions = {(x.get('type'), x.get('status')) for x in job.get('status', {}).get('conditions', [])}
        if ('Complete', 'True') not in conditions or ('Failed', 'True') in conditions or ('FailureTarget', 'True') in conditions:
            raise ValueError(f'latest migration Job is not confirmed complete: {service}')
        pod = job['spec']['template']['spec']
        containers = pod.get('containers', [])
        if len(containers) != 1 or containers[0].get('name') != service or pod.get('initContainers'):
            raise ValueError(f'unexpected migration Pod template: {service}')
        image = containers[0].get('image', '')
        prefix = f'ghcr.io/pivasya/taskforge-k3s-lab/{service}:'
        if not image.startswith(prefix) or not re.fullmatch(r'[0-9a-f]{40}', image[len(prefix):]):
            raise ValueError(f'migration Job does not use a source-SHA image: {service}')
        digest = fingerprints.fingerprint(ROOT, image[len(prefix):], directory)
        meta = job['metadata']
        prior = meta.get('annotations', {}).get(ANNOTATION)
        if prior is not None and prior != digest:
            raise ValueError(f'existing migration evidence differs: {service}')
        if not meta.get('uid') or not meta.get('resourceVersion'):
            raise ValueError(f'migration Job identity is missing: {service}')
        records.append((service, meta['name'], meta['resourceVersion'], digest, prior is None))
    for service, name, version, digest, needed in records:
        if args.apply and needed:
            patch = json.dumps({'metadata': {'resourceVersion': version, 'annotations': {ANNOTATION: digest}}})
            kubectl(args.control, ['-n', namespace, 'patch', 'job', name, '--type=merge', '--patch-file=/dev/stdin'], patch)
        print(f'{service}: {"recorded" if args.apply and needed else "would record" if needed else "already recorded"}')
    print('No database or workload changes.')


if __name__ == '__main__':
    try:
        main()
    except (ValueError, KeyError, OSError, subprocess.SubprocessError) as error:
        print(f'Cannot record migration evidence: {error}', file=sys.stderr)
        raise SystemExit(1)
