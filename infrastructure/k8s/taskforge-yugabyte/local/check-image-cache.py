#!/usr/bin/env python3
"""Read-only checks of the guarded lab's kubelet image filesystem and CRI cache."""
import argparse
import json
from pathlib import Path
import re
import shutil
import subprocess
import sys

PREFIX = 'ghcr.io/pivasya/taskforge-k3s-lab/'
REF = re.compile(re.escape(PREFIX) + r'[a-z0-9-]+:(?:lab-local-v1|[0-9a-f]{40})')
NS = 'taskforge-k3s-lab'


def read_json(*cmd):
    return json.loads(subprocess.check_output(cmd, stderr=subprocess.PIPE, timeout=20))


def kube(*args):
    return read_json('kubectl', '--request-timeout=10s', *args)


def check_storage():
    nodes = kube('get', 'nodes', '-o', 'json')['items']
    if len(nodes) != 1:
        raise ValueError('image storage preflight requires exactly one local node')
    node = nodes[0]
    name = node['metadata']['name']
    if not re.fullmatch(r'[a-z0-9][a-z0-9.-]*', name):
        raise ValueError('unexpected Kubernetes node name')
    if any(c['type'] == 'DiskPressure' and c['status'] == 'True'
           for c in node['status'].get('conditions', [])):
        raise ValueError('Kubelet reports DiskPressure; free space before preparing images')
    base = f'/api/v1/nodes/{name}/proxy/'
    try:
        threshold = kube('get', '--raw', base + 'configz')['kubeletconfig']['imageGCHighThresholdPercent']
        if type(threshold) is not int or not 1 <= threshold <= 100:
            raise ValueError('invalid image GC threshold')
    except (subprocess.SubprocessError, KeyError, TypeError, ValueError):
        threshold = 85
        print('WARNING: kubelet image GC threshold unavailable; using conservative default 85%.', file=sys.stderr)
    try:
        fs = kube('get', '--raw', base + 'stats/summary')['node']['runtime']['imageFs']
        capacity, available = fs['capacityBytes'], fs['availableBytes']
        if type(capacity) is not int or type(available) is not int or not 0 <= available <= capacity or capacity <= 0:
            raise ValueError('invalid image filesystem stats')
    except (subprocess.SubprocessError, KeyError, TypeError, ValueError):
        print('WARNING: kubelet image filesystem stats unavailable; verify disk usage manually. CRI image checks remain required.', file=sys.stderr)
        return
    usage = 100 - available * 100 // capacity
    print(f'Kubelet image filesystem: {usage}% used, {available / (1024**3):.1f} GiB available; image GC high threshold {threshold}%.')
    # Kubelet may evict every unused newly prepared image above this threshold.
    # Do not change GC flags or delete anything on the user's host.
    if usage >= threshold:
        raise ValueError('image filesystem at/above GC threshold; free space (preferably below the low threshold) before building/pulling; do not disable image GC')


def check_images(path):
    refs = json.loads(Path(path).read_text(encoding='utf-8'))['images']
    if (not isinstance(refs, list) or not refs or len(refs) != len(set(refs))
            or not all(isinstance(ref, str) and REF.fullmatch(ref) for ref in refs)):
        raise ValueError('invalid rendered application image inventory')
    k3s = shutil.which('k3s')
    if not k3s:
        raise ValueError('k3s not found')
    images = read_json('sudo', k3s, 'crictl', 'images', '-o', 'json')['images']
    cached = {tag for image in images for tag in (image.get('repoTags') or [])}
    missing = [ref for ref in refs if ref not in cached]
    if missing:
        for ref in missing:
            print('MISSING from K3s CRI: ' + ref, file=sys.stderr)
        raise ValueError(f'{len(missing)} required image(s) absent; check image GC/free disk and repeat the selected image preparation mode. No migration or rollout should use missing local images.')
    print(f'PASS: all {len(refs)} rendered application images present in K3s CRI.')


def check_migration(job):
    if not re.fullmatch(r'migrate-[a-z0-9-]+-api-lab1', job):
        raise ValueError('unexpected migration job name')
    status = kube('-n', NS, 'get', 'job', job, '-o', 'json').get('status', {})
    if any(c.get('type') in ('Failed', 'FailureTarget') and c.get('status') == 'True'
           for c in status.get('conditions', [])):
        raise ValueError(f'migration Job {job} failed')
    pods = kube('-n', NS, 'get', 'pods', '-l', 'job-name=' + job, '-o', 'json')['items']
    for pod in pods:
        for container in (pod.get('status', {}).get('initContainerStatuses', []) +
                          pod.get('status', {}).get('containerStatuses', [])):
            reason = container.get('state', {}).get('waiting', {}).get('reason')
            if reason == 'ErrImageNeverPull':
                raise ValueError(f'{job}: {reason}; required image absent from K3s CRI. Check disk/image GC, then restore the exact image; the waiting container cannot start.')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--storage', action='store_true')
    parser.add_argument('--inventory')
    parser.add_argument('--migration')
    args = parser.parse_args()
    if not (args.storage or args.inventory or args.migration):
        parser.error('choose at least one check')
    try:
        # Also guard direct invocation; never query another cluster.
        subprocess.run([str(Path(__file__).with_name('guard-local-context.sh'))], check=True, timeout=30, stdout=subprocess.DEVNULL)
        if args.storage:
            check_storage()
        if args.inventory:
            check_images(args.inventory)
        if args.migration:
            check_migration(args.migration)
    except (ValueError, KeyError, TypeError, OSError, subprocess.SubprocessError) as exc:
        # Do not echo raw command output or user/cluster data.
        message = str(exc) if isinstance(exc, ValueError) and not isinstance(exc, json.JSONDecodeError) else 'unable to verify local Kubernetes/runtime metadata'
        print('BLOCKED: ' + message, file=sys.stderr)
        return 2
    return 0


if __name__ == '__main__':
    raise SystemExit(main())
