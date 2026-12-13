#!/usr/bin/env python3
"""Read-only latency capture for the existing unified TaskForge cluster."""
from __future__ import annotations

import argparse
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timezone
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import zipfile

APP, DB = 'taskforge-v2', 'taskforge-v2-db'
HOME = Path.home()
STATE = HOME / '.cache/taskforge-latency'


def utc():
    return datetime.now(timezone.utc).isoformat(timespec='seconds').replace('+00:00', 'Z')


def kubectl(*args, timeout=30):
    return subprocess.run(['kubectl', *args], env=os.environ, capture_output=True, timeout=timeout)


def read_json(*args):
    r = kubectl(*args)
    if r.returncode:
        raise RuntimeError(f'kubectl {args[0]} failed: {r.stderr.decode(errors="replace")}')
    return json.loads(r.stdout)


def validate_cluster():
    config = json.loads((HOME / '.config/taskforge-cluster/cluster.json').read_text())
    cluster = config['clusterId']
    if not isinstance(cluster, str) or not re.fullmatch(r'[0-9a-fA-F-]{36}', cluster):
        raise RuntimeError('Invalid persisted cluster ID')
    nodes = read_json('get', 'nodes', '-l', f'taskforge.io/cluster-id={cluster},taskforge.io/member=true', '-o', 'json')['items']
    expected = {n['name'] for n in config['nodes']}
    actual = {n['metadata']['name'] for n in nodes}
    if not actual or expected != actual:
        raise RuntimeError(f'Cluster membership mismatch: expected={sorted(expected)} actual={sorted(actual)}')
    for ns in (APP, DB):
        read_json('get', 'namespace', ns, '-o', 'json')
    return cluster


def inventory(folder, stage):
    result = []
    for ns in (APP, DB):
        for pod in read_json('-n', ns, 'get', 'pods', '-o', 'json')['items']:
            spec, status = pod['spec'], pod.get('status', {})
            statuses = {c['name']: c for c in status.get('containerStatuses', []) + status.get('initContainerStatuses', [])}
            containers = []
            for c in spec.get('initContainers', []) + spec.get('containers', []):
                st = statuses.get(c['name'], {})
                containers.append({'name': c['name'], 'image': c['image'], 'imageID': st.get('imageID'),
                                   'restartCount': st.get('restartCount', 0), 'ready': st.get('ready')})
            result.append({'namespace': ns, 'name': pod['metadata']['name'], 'uid': pod['metadata']['uid'],
                           'node': spec.get('nodeName'), 'podIP': status.get('podIP'), 'phase': status.get('phase'),
                           'containers': containers})
    # Never persist raw Pod specs (they may contain environment secrets).
    (folder / f'pods-{stage}.json').write_text(json.dumps(result, indent=2))
    for ns in (APP, DB):
        r = kubectl('-n', ns, 'get', 'services', '-o', 'custom-columns=NAME:.metadata.name,POLICY:.spec.internalTrafficPolicy,DISTRIBUTION:.spec.trafficDistribution')
        (folder / f'services-{ns}-{stage}.txt').write_bytes(r.stdout + r.stderr)
    return result


# No CREATE EXTENSION, no reset, no query text, no statement parameter values.
# pg_stat_statements can be absent or have an older time column on YSQL.
SQL = r'''\set ON_ERROR_STOP on
\pset pager off
SET statement_timeout = '8s';
BEGIN READ ONLY;
SELECT now() AS snapshot_utc;
SELECT datname, state, wait_event_type, wait_event, count(*)
FROM pg_stat_activity GROUP BY 1,2,3,4 ORDER BY 1,2,3,4;
SELECT to_regclass('pg_stat_statements') IS NOT NULL AS has_stats \gset
\if :has_stats
SELECT EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid = to_regclass('pg_stat_statements') AND attname = 'total_exec_time' AND NOT attisdropped) AS modern_stats \gset
\if :modern_stats
SELECT dbid, queryid, sum(calls) AS calls, sum(total_exec_time) AS total_ms, sum(rows) AS rows
FROM pg_stat_statements GROUP BY 1,2 ORDER BY 1,2;
\else
SELECT dbid, queryid, sum(calls) AS calls, sum(total_time) AS total_ms, sum(rows) AS rows
FROM pg_stat_statements GROUP BY 1,2 ORDER BY 1,2;
\endif
\else
\echo pg_stat_statements unavailable; not installed or changed
\endif
COMMIT;
'''


def db_snapshots(folder, stage, pods):
    def capture(pod):
        name = pod['name']
        out = folder / f'{name}-{stage}.txt'
        errors = folder / f'{name}-{stage}.errors'
        shell = '''set -eu
for f in /sys/fs/cgroup/cpu.stat /sys/fs/cgroup/memory.events /sys/fs/cgroup/io.stat; do
  if [ -r "$f" ]; then echo "=== $f ==="; cat "$f"; fi
done
set -- /tmp/.yb.*
[ "$#" -eq 1 ] && [ -d "$1" ]
exec ysqlsh -X -w -h "$1" -p 5433 -U yugabyte -d taskforge_k3s_education -A -F '|' -v ON_ERROR_STOP=1
'''
        with out.open('wb') as stdout, errors.open('wb') as stderr:
            try:
                r = subprocess.run(['kubectl', '-n', DB, 'exec', '-i', name, '-c', 'yb-tserver', '--', 'sh', '-ec', shell],
                                   input=SQL.encode(), stdout=stdout, stderr=stderr, timeout=30)
                if r.returncode: print(f'NOTE: {name} {stage} SQL/metrics unavailable (see archive)', flush=True)
            except subprocess.TimeoutExpired:
                stderr.write(b'\nCapture timed out\n')
                print(f'NOTE: {name} {stage} SQL/metrics timed out', flush=True)
    tservers = [p for p in pods if p['namespace'] == DB and any(c['name'] == 'yb-tserver' for c in p['containers']) and p['phase'] == 'Running']
    with ThreadPoolExecutor(max_workers=3) as executor:
        list(executor.map(capture, tservers))


def collect_logs(folder, since, pods):
    tasks = []
    for pod in pods:
        for c in pod['containers']:
            for previous in ([False, True] if c['restartCount'] else [False]):
                tasks.append((pod, c, previous))

    def capture(task):
        pod, c, previous = task
        target = folder / 'logs' / pod['namespace'] / pod['name']
        target.mkdir(parents=True, exist_ok=True)
        name = c['name'] + ('.previous' if previous else '')
        log = target / (name + '.log')
        err = target / (name + '.errors')
        args = ['kubectl', '-n', pod['namespace'], 'logs', pod['name'], '-c', c['name'],
                '--timestamps=true', '--tail=-1', f'--since-time={since}']
        if previous: args.append('--previous=true')
        with log.open('wb') as stdout, err.open('wb') as stderr:
            try:
                r = subprocess.run(args, stdout=stdout, stderr=stderr, timeout=90)
                status = 'ok' if r.returncode == 0 else f'exit-{r.returncode}'
            except subprocess.TimeoutExpired:
                status = 'timeout'
        if err.stat().st_size == 0: err.unlink()
        print(f'{status}: {pod["namespace"]}/{pod["name"]}/{name}', flush=True)
        return {'path': str(log.relative_to(folder)), 'node': pod['node'], 'status': status, 'bytes': log.stat().st_size}

    with ThreadPoolExecutor(max_workers=4) as executor:
        return list(executor.map(capture, tasks))


def summary(folder):
    results = {'SUMMARY': [], 'OP': [], 'GATEWAY': []}
    for p in (folder / 'logs').rglob('*.log'):
        with p.open(errors='replace') as f:
            for line in f:
                for category, token, field, scale in [('SUMMARY', 'TFPERF SUMMARY ', 'durationMs', 1), ('OP', 'TFPERF OP ', 'durationMs', 1), ('GATEWAY', 'TFDBG GATEWAY ', 'request_time', 1000)]:
                    if token not in line: continue
                    m = re.search(r'\b'+field+r'=([0-9]+(?:\.[0-9]+)?)', line)
                    if m: results[category].append((float(m.group(1))*scale, str(p.relative_to(folder)), line.strip()))
    with (folder / 'slowest.txt').open('w') as f:
        for category, rows in results.items():
            f.write(f'=== {category}: {len(rows)} recorded; top 50 by elapsed ms ===\n')
            for ms, path, line in sorted(rows, reverse=True)[:50]:
                f.write(f'{ms:12.3f} {path}\n{line}\n')
    return {k: len(v) for k,v in results.items()}


def main():
    os.umask(0o077)
    os.environ.setdefault('KUBECONFIG', str(HOME / '.kube/taskforge.yaml'))
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('action', choices=['mark', 'collect'])
    parser.add_argument('tag', help='Test label, e.g. 176, 91 or fedora')
    args = parser.parse_args()
    if not re.fullmatch(r'[a-zA-Z0-9_-]{1,32}', args.tag): parser.error('Invalid test label')
    cluster = validate_cluster()
    STATE.mkdir(parents=True, exist_ok=True)
    marker = STATE / f'{args.tag}.json'
    if args.action == 'mark':
        folder = STATE / f'{args.tag}-{datetime.now(timezone.utc):%Y%m%d-%H%M%S-%f}'
        folder.mkdir()
        pods = inventory(folder, 'before')
        db_snapshots(folder, 'before', pods)
        state = {'clusterId': cluster, 'startUtc': utc(), 'folder': str(folder), 'tag': args.tag}
        marker.write_text(json.dumps(state, indent=2))
        print(f'MARK {args.tag}: {state["startUtc"]}\nUse the website now.')
        return
    state = json.loads(marker.read_text())
    if state['clusterId'] != cluster: raise RuntimeError('Cluster ID changed since mark')
    folder = Path(state['folder'])
    if folder.parent != STATE or not folder.is_dir(): raise RuntimeError('Invalid capture directory')
    state['endUtc'] = utc()
    pods = inventory(folder, 'after')
    db_snapshots(folder, 'after', pods)
    logs = collect_logs(folder, state['startUtc'], pods)
    counts = summary(folder)
    (folder / 'manifest.json').write_text(json.dumps({**state, 'logs': logs, 'counts': counts,
        'note': 'Current and available previous logs since mark. Kubelet may already have rotated logs. Collection completes after endUtc; compare timestamps. SQL snapshots are optional read-only measurements and may be unavailable.'}, indent=2))
    archive = HOME / f'taskforge-latency-{folder.name}.zip'
    with zipfile.ZipFile(archive, 'w', compression=zipfile.ZIP_DEFLATED, compresslevel=3) as z:
        for p in sorted(folder.rglob('*')):
            if p.is_file(): z.write(p, p.relative_to(folder))
    print(f'\nCounts: {counts}\nArchive: {archive}')
    if not counts['SUMMARY']:
        print('WARNING: no TFPERF request summaries; verify deployed images and debug flag.', file=sys.stderr)


if __name__ == '__main__':
    try: main()
    except (OSError, RuntimeError, KeyError, ValueError, subprocess.TimeoutExpired) as exc:
        print(f'ERROR: {exc}', file=sys.stderr)
        sys.exit(1)
