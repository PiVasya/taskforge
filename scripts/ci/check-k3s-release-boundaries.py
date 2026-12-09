#!/usr/bin/env python3
"""Validate rendered isolated K3s manifests, not a removed develop Compose file."""
from __future__ import annotations

import json
from pathlib import Path
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[2]
LAB_NAMESPACE = 'taskforge-k3s-lab'
DB_NAMESPACE = 'taskforge-k3s-lab-db'
LAB_REGISTRY = 'ghcr.io/pivasya/taskforge-k3s-lab/'
GATEWAY_IMAGE = 'docker.io/library/nginx:1.30.8-alpine'


def require(ok: bool, issue: str) -> None:
    if not ok:
        raise AssertionError(issue)


def inspect_profile(profile: str) -> None:
    with tempfile.TemporaryDirectory(prefix='taskforge-k3s-release-') as temp:
        target = Path(temp) / profile
        subprocess.run(['node', 'tools/k3s/local/generate.mjs', profile, str(target)],
                       cwd=ROOT, check=True, capture_output=True, text=True)
        resources = []
        for file in sorted(target.glob('*.json.yaml')):
            resources.extend(json.loads(segment) for segment in
                             file.read_text(encoding='utf-8').strip().split('\n---\n'))
        require(resources, f'{profile}: missing rendered resources')
        names = {(item['kind'], item['metadata']['name']) for item in resources}
        require(len(names) == len(resources), f'{profile}: duplicate resource kind/name')
        for item in resources:
            kind = item['kind']
            name = item['metadata']['name']
            metadata = item['metadata']
            if kind == 'Namespace':
                require(name == LAB_NAMESPACE, f'{profile}: unexpected namespace {name}')
                continue
            if kind in ('ClusterRole', 'ClusterRoleBinding'):
                require(profile == 'all-api' and name in ('taskforge-k3s-lab-observability-nodes', 'taskforge-k3s-lab-node-agent-nodes')
                        and not metadata.get('namespace'), f'{profile}: unexpected cluster-scoped RBAC')
            elif kind in ('Role', 'RoleBinding') and name in (DB_NAMESPACE + '-observability-read', DB_NAMESPACE + '-node-agent-read'):
                require(profile == 'all-api' and metadata.get('namespace') == DB_NAMESPACE,
                        f'{profile}: unexpected DB RBAC')
            else:
                require(metadata.get('namespace') == LAB_NAMESPACE,
                        f'{profile}: {name} escapes isolated namespace')
            if kind in ('ClusterRole', 'Role'):
                expected_rules = ([{'apiGroups': [''], 'resources': ['nodes'], 'verbs': ['get', 'list']}]
                    if kind == 'ClusterRole' else [
                    {'apiGroups': [''], 'resources': ['pods', 'events'], 'verbs': ['get', 'list']},
                    {'apiGroups': [''], 'resources': ['pods/log'], 'verbs': ['get']},
                    {'apiGroups': ['apps'], 'resources': ['deployments', 'statefulsets', 'daemonsets'], 'verbs': ['get', 'list']}])
                if name == LAB_NAMESPACE + '-node-agent-control':
                    read = {'apiGroups': ['apps'], 'resources': ['deployments', 'statefulsets'], 'verbs': ['get', 'list']}
                    compute = sorted(['execution-worker', 'sql-worker', 'code-analyzer', 'image-analyzer',
                                      'cpp-runner', 'csharp-runner', 'java-runner', 'python-runner', 'pascal-runner', 'javascript-runner'])
                    expected_rules = [read] + [{'apiGroups': ['apps'], 'resources': [r], 'resourceNames': compute, 'verbs': ['patch']}
                                               for r in ('deployments/scale', 'deployments')]
                elif name == DB_NAMESPACE + '-node-agent-read':
                    expected_rules = [{'apiGroups': ['apps'], 'resources': ['deployments', 'statefulsets'], 'verbs': ['get', 'list']}]
                require(profile == 'all-api' and item['rules'] == expected_rules,
                        f'{profile}: unexpected RBAC permissions on {name}')
            if kind in ('ClusterRoleBinding', 'RoleBinding'):
                require(profile == 'all-api' and item['subjects'] == [{'kind': 'ServiceAccount',
                        'name': 'taskforge-lab-node-agent' if '-node-agent-' in name else 'taskforge-lab-observability', 'namespace': LAB_NAMESPACE}]
                        and item['roleRef'] == {'apiGroup': 'rbac.authorization.k8s.io',
                        'kind': kind.removesuffix('Binding'), 'name': name}, f'{profile}: unexpected RBAC binding {name}')
            if kind == 'Service':
                require(item['spec'].get('type', 'ClusterIP') == 'ClusterIP',
                        f'{profile}: public service {name}')
                require(not item['spec'].get('externalIPs'), f'{profile}: external service IP {name}')
            if kind == 'Deployment':
                # Parallel terminals use separate one-job Pods, never a larger
                # semaphore inside the shared user process namespace.
                interactive = {'cpp-runner', 'csharp-runner', 'java-runner', 'python-runner', 'pascal-runner'}
                expected_replicas = 2 if profile == 'all-api' and name in interactive else 1
                require(item['spec']['replicas'] == expected_replicas, f'{profile}: unexpected replication {name}')
            if kind == 'DaemonSet':
                require(profile == 'all-api' and name == 'taskforge-node-agent', f'{profile}: unexpected DaemonSet {name}')
                require(item['spec']['updateStrategy']['rollingUpdate'] == {'maxUnavailable': 1, 'maxSurge': 0}, 'Node Agent surge forbidden')
            if kind in ('Job', 'Deployment', 'DaemonSet'):
                pod = item['spec']['template']['spec']
                require(not pod.get('hostNetwork') and not pod.get('hostPID') and
                        not pod.get('hostIPC'), f'{profile}: host namespace exposure {name}')
                require(not pod.get('hostPath'), f'{profile}: hostPath on {name}')
                require(pod.get('automountServiceAccountToken') is False, f'{profile}: automatic API token on {name}')
                tokens = [source for v in pod.get('volumes', []) for source in v.get('projected', {}).get('sources', [])
                          if 'serviceAccountToken' in source]
                require(len(tokens) == (1 if (kind, name) in (('Deployment', 'observability-api'), ('DaemonSet', 'taskforge-node-agent')) else 0),
                        f'{profile}: unexpected projected service account token on {name}')
                for volume in pod.get('volumes', []):
                    require('hostPath' not in volume, f'{profile}: host-mounted volume {name}')
                for c in pod.get('containers', []):
                    require(not c.get('securityContext', {}).get('privileged', False),
                            f'{profile}: privileged container {name}')
                    require(not c['image'].endswith(':develop') and
                            not c['image'].endswith(':latest'), f'{profile}: shared image tag {name}')
                    if name == 'local-gateway':
                        require(c['image'] == GATEWAY_IMAGE,
                                f'{profile}: unreviewed gateway version {c["image"]}')
                    if name.endswith('-api') or name.startswith('migrate-') or name in ('front', 'rating-worker', 'taskforge-node-agent'):
                        require(c['image'].startswith(LAB_REGISTRY),
                                f'{profile}: production image in {name}')
        policy = next((r for r in resources if r['kind'] == 'NetworkPolicy'), None)
        require(policy is not None and policy['spec']['policyTypes'] == ['Egress'],
                f'{profile}: no egress isolation policy')
        rules = policy['spec']['egress']
        require(len(rules) == 3, f'{profile}: unexpected egress rules')
        require(rules[0]['to'] == [{'podSelector': {}}],
                f'{profile}: egress not restricted to own pods')
        require(rules[1]['to'] == [{'namespaceSelector':
                {'matchLabels': {'kubernetes.io/metadata.name': DB_NAMESPACE}}}],
                f'{profile}: unexpected YSQL destination')
        require(rules[1]['ports'] == [{'protocol': 'TCP', 'port': 5433}],
                f'{profile}: incorrect YSQL port')
        require(rules[2]['to'] == [{'namespaceSelector':
                {'matchLabels': {'kubernetes.io/metadata.name': 'kube-system'}}}],
                f'{profile}: unexpected DNS destination')
        require(rules[2]['ports'] == [{'protocol': 'UDP', 'port': 53},
                                     {'protocol': 'TCP', 'port': 53}],
                f'{profile}: incorrect DNS ports')
        config = next((r['data'] for r in resources
                       if r['kind'] == 'ConfigMap' and
                       r['metadata']['name'] == 'taskforge-app-config'), None)
        require(config is not None, f'{profile}: missing API configuration')
        for field, expected in {
            'TASKFORGE_DEBUG_LOGS': '1',
            'Cluster__Namespace': LAB_NAMESPACE,
            'Cluster__MultiNode': 'true',
            'Database__RequireYugabyte': 'true',
            'Database__MigrateOnStartup': 'false',
            'Database__EnsureCreated': 'false',
            'S3__Bucket': 'taskforge-k3s-lab-files',
        }.items():
            require(config.get(field) == expected,
                    f'{profile}: unsafe/missing {field}: {config.get(field)!r}')
        gateway = next((r['data']['site.conf'] for r in resources
                        if r['kind'] == 'ConfigMap' and
                        r['metadata']['name'] == 'local-gateway-config'), None)
        require(gateway is not None and 'http2 on;' in gateway,
                f'{profile}: HTTP/2 not enabled on reviewed gateway')
        require('location /api/ { return 404; }' in gateway and
                '/api/internal/' not in gateway,
                f'{profile}: gateway may expose internal owner endpoints')
        print(f'PASS: {profile} isolated K3s release boundaries ({len(resources)} resources)')


def check() -> None:
    root_markdown = {p.name for p in ROOT.iterdir()
                     if p.is_file() and p.suffix.lower() in ('.md', '.markdown')}
    require(root_markdown == {'00_AI_READ_THIS_FIRST.md'},
            f'Root documentation violates project contract: {root_markdown}')
    require((ROOT / 'docs/operations/README_K3S_BRANCH.md').is_file(),
            'Missing isolated branch installation guide')
    require((ROOT / 'apps/gateway/Dockerfile').read_text().splitlines()[0] == 'FROM ' + GATEWAY_IMAGE,
            'Gateway Dockerfile must pin the reviewed security-fixed Nginx image')
    require('http2 on;' in (ROOT / 'apps/gateway/templates/https.conf').read_text(),
            'Gateway TLS template must enable HTTP/2 on the reviewed fixed version')
    for profile in ('core', 'all-api'):
        inspect_profile(profile)


if __name__ == '__main__':
    try:
        check()
    except (AssertionError, OSError, subprocess.CalledProcessError, KeyError, ValueError) as exc:
        print('FAIL: K3s release boundaries:', exc, file=sys.stderr)
        sys.exit(1)
