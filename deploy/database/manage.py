#!/usr/bin/env python3
"""Manage TaskForge's node-local PostgreSQL primaries and Spock links.

Each application node connects only to its matching pgEdge read-write Service.
Spock carries database changes between every configured primary; application
connections never use a shared service or a remote database fallback.
"""
from __future__ import annotations

import argparse
import base64
import copy
import hashlib
import ipaddress
import json
import os
from pathlib import Path
import re
import secrets
import shutil
import stat
import subprocess
import sys
import tempfile
import time

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
from security import (SERVICES, NAME, RELATIONS, db_name, role_name,
                           init_credentials, read_credentials, require)
from schema_transition import (CATALOG, HISTORY, HISTORY_SQL, catalog,
                               classify, target_tables, verify_retired_shape)

STATE = 'taskforge-pgedge-state'
CONNECTIONS = 'taskforge-db-connections'
CHART_REPO = 'https://pgedge.github.io/charts'
CNPG_REPO = 'https://cloudnative-pg.github.io/charts'
CERT_MANAGER_CHART = 'oci://quay.io/jetstack/charts/cert-manager'
CLUSTER_ANNOTATION = 'taskforge.io/cluster-id'
APP_OWNER = 'taskforge.io/use'
APP_NAME = 'k3s-v2'
REPLICATION_TIMEOUTS = {'wal_receiver_timeout': '30min', 'wal_sender_timeout': '30min'}
POSTGRES_REPLICATION_SETTINGS = {
    **REPLICATION_TIMEOUTS,
    # Keep conflict resolution active, but don't persist full local/remote row
    # images for every resolved conflict in spock.resolutions.
    'spock.save_resolutions': 'off',
}
REPLICATION_MAX_LAG_BYTES = 64 * 1024 * 1024
REPLICATION_CATCHUP_TIMEOUT_SECONDS = 2 * 60 * 60


def replication_capacity(c):
    # Every database node subscribes to every peer for every service database.
    # Add eight slots of room for table-sync workers and operator activity,
    # while retaining the existing 32-capacity floor for three-node clusters.
    subscriptions = (len(c['databaseNodes']) - 1) * len(SERVICES)
    capacity = max(32, subscriptions + 8)
    settings = {key: str(capacity) for key in (
        'max_wal_senders', 'max_replication_slots',
        'max_logical_replication_workers', 'max_active_replication_origins')}
    # PostgreSQL worker processes also host CNPG/Spock background workers.
    settings['max_worker_processes'] = str(max(64, capacity + 16))
    return settings


def load_config(path):
    c = json.loads(Path(path).expanduser().read_text())
    require(isinstance(c, dict) and c.get('schemaVersion') == 2, 'Expected single-cluster configuration schemaVersion=2')
    require(str(__import__('uuid').UUID(c['clusterId'])) == c['clusterId'], 'Invalid clusterId')
    require(c.get('database', {}).get('engine') == 'pgedge', 'This manager only operates database.engine=pgedge')
    d = c['database']
    require(d.get('mode') == 'new',
            'pgEdge bootstrap only creates a new empty target; when importing existing data, '
            'restore each snapshot to exactly one primary after the mesh is ready and let Spock replicate it; '
            'never restore the same snapshot independently to all configured primaries')
    require(d.get('chartVersion') == '1.2.0' and d.get('cnpgChartVersion') == '0.30.0'
            and d.get('certManagerVersion') == 'v1.21.3', 'Unreviewed pgEdge operator/chart version')
    require(isinstance(d.get('release'), str) and NAME.fullmatch(d['release']), 'Invalid pgEdge release name')
    require(isinstance(d.get('appName'), str) and NAME.fullmatch(d['appName']) and len(d['appName']) <= 26,
            'Invalid pgEdge appName')
    require(isinstance(d.get('storageClass'), str) and NAME.fullmatch(d['storageClass']), 'Invalid PostgreSQL storage class')
    require(isinstance(d.get('storage'), str) and re.fullmatch(r'[1-9][0-9]*(?:Mi|Gi|Ti)', d['storage']),
            'Invalid PostgreSQL storage size')
    require(isinstance(c.get('nodes'), list), 'Missing node inventory')
    # Full API and PostgreSQL placement are the same configured node role.
    for node in c['nodes']:
        roles = node.get('roles', {})
        require(type(roles.get('fullApi')) is bool and type(roles.get('database')) is bool
                and roles['database'] == roles['fullApi'],
                f'PostgreSQL must be enabled exactly on configured Full API nodes ({node.get("name", "unknown")})')
    nodes = [n for n in c['nodes'] if n.get('roles', {}).get('database') is True]
    require(len(nodes) >= 3 and len({n['name'] for n in nodes}) == len(nodes),
            'pgEdge requires at least three distinct PostgreSQL primary nodes')
    for node in nodes:
        require(isinstance(node.get('name'), str) and NAME.fullmatch(node['name']),
                'Invalid PostgreSQL node name')
        require(len(d['appName']) + len(node['name']) + 4 <= 63,
                'pgEdge appName and node name exceed the PostgreSQL Service DNS label limit')
    require(all(n.get('roles', {}).get('database') == n.get('roles', {}).get('fullApi')
                for n in c['nodes']),
            'PostgreSQL must be enabled exactly on configured Full API nodes')
    require(isinstance(c.get('dbNamespace'), str) and NAME.fullmatch(c['dbNamespace']), 'Invalid database namespace')
    require(isinstance(c.get('namespace'), str) and NAME.fullmatch(c['namespace']), 'Invalid application namespace')
    require(isinstance(c.get('clusterDomain'), str) and re.fullmatch(r'[a-z0-9][a-z0-9.-]*', c['clusterDomain']), 'Invalid cluster domain')
    require(ipaddress.ip_network(c['podCIDR'], strict=True).version == 4, 'Invalid IPv4 pod CIDR')
    require(isinstance(c.get('kubeconfig'), str) and c['kubeconfig'], 'One kubeconfig is required')
    c['databaseNodes'] = nodes
    c['kubeconfig'] = str(Path(c['kubeconfig']).expanduser().resolve())
    return c


def quote_ident(value):
    return '"' + value.replace('"', '""') + '"'


def sql_lit(value):
    return "'" + value.replace("'", "''") + "'"


def node_hostname(c, node):
    return f"{c['database']['appName']}-{node['name']}-rw.{c['dbNamespace']}.svc.{c['clusterDomain']}"


def cluster_name(c, node):
    return f"{c['database']['appName']}-{node['name']}"


def values(c):
    d = c['database']
    hba = [
        'local all postgres peer',
        'local all admin peer map=local',
        'hostssl all pgedge 0.0.0.0/0 cert',
        'hostssl all admin 0.0.0.0/0 cert',
        'hostssl all streaming_replica all cert map=cnpg_streaming_replica',
        *[f'hostssl {db_name(s)} {role_name(s)} {c["podCIDR"]} scram-sha-256' for s in SERVICES],
        f'hostssl {db_name("identity")} {role_name("education")} {c["podCIDR"]} scram-sha-256',
    ]
    roles = [{'name': role_name(s), 'ensure': 'present', 'login': True,
              'superuser': False, 'createdb': False, 'createrole': False,
              'replication': False, 'bypassrls': False,
              'passwordSecret': {'name': f'taskforge-pg-{s}-password'}}
             for s in SERVICES if s != 'identity']
    cluster = {
        'instances': 1,
        'imageName': 'ghcr.io/pgedge/pgedge-postgres:18-spock5-standard',
        'storage': {'size': d['storage'], 'storageClass': d['storageClass']},
        'bootstrap': {'initdb': {
            'database': db_name('identity'), 'owner': role_name('identity'), 'encoding': 'UTF8',
            'secret': {'name': 'taskforge-pg-identity-password'},
        }},
        'managed': {'roles': [
            {'name': 'admin', 'ensure': 'present', 'login': True, 'superuser': True},
            *roles,
        ]},
        'postgresql': {
            'parameters': {
                'wal_level': 'logical',
                **replication_capacity(c),
                'track_commit_timestamp': 'on',
                # Large one-time imports can keep Spock in its output callback
                # longer than 60s. The sender then disconnects before the
                # transaction commits and the subscriber retries it from the
                # last durable LSN. Give each channel a bounded 30m window.
                **POSTGRES_REPLICATION_SETTINGS,
                # PostgreSQL 18.6+ requires an explicit allowlist for logical decoding.
                'output_plugin_libraries': 'pgoutput,test_decoding,spock_output',
                'spock.enable_ddl_replication': 'on',
                'spock.include_ddl_repset': 'on',
                'spock.conflict_resolution': 'last_update_wins',
            },
            'pg_hba': hba,
            'pg_ident': ['local postgres admin', f'local postgres {role_name("identity")}'],
        },
    }
    db_nodes = []
    for ordinal, node in enumerate(c['databaseNodes'], 1):
        db_nodes.append({
            'name': node['name'],
            'hostname': f"{d['appName']}-{node['name']}-rw",
            'internalHostname': f"{d['appName']}-{node['name']}-rw",
            'ordinal': ordinal,
            'clusterSpec': {
                **cluster,
                'affinity': {'nodeAffinity': {
                    'requiredDuringSchedulingIgnoredDuringExecution': {
                        'nodeSelectorTerms': [{'matchFields': [
                            {'key': 'metadata.name', 'operator': 'In', 'values': [node['name']]}
                        ]}]
                    }
                }},
            },
        })
    return {'pgEdge': {
        'appName': d['appName'],
        'provisionCerts': True,
        'initSpock': True,
        'adminUser': 'admin',
        'nodes': db_nodes,
        'clusterSpec': cluster,
    }}


def metadata(c, name):
    return {'name': name, 'namespace': c['dbNamespace'],
            'labels': {APP_OWNER: APP_NAME, 'app.kubernetes.io/part-of': 'taskforge'},
            'annotations': {CLUSTER_ANNOTATION: c['clusterId']}}


def network_policy(c):
    database_selector = {'matchExpressions': [{'key': 'cnpg.io/cluster', 'operator': 'In',
                                               'values': [cluster_name(c, n) for n in c['databaseNodes']]}]}
    app_names = [s + '-api' for s in SERVICES] + ['rating-worker']
    database_ns = {'namespaceSelector': {'matchLabels': {'kubernetes.io/metadata.name': c['dbNamespace']}}}
    app_ns = {'namespaceSelector': {'matchLabels': {'kubernetes.io/metadata.name': c['namespace']}},
              'podSelector': {'matchExpressions': [{'key': 'app', 'operator': 'In', 'values': app_names}]}}
    cnpg_ns = {'namespaceSelector': {'matchLabels': {'kubernetes.io/metadata.name': 'cnpg-system'}}}
    dns = {'namespaceSelector': {'matchLabels': {'kubernetes.io/metadata.name': 'kube-system'}},
           'podSelector': {'matchLabels': {'k8s-app': 'kube-dns'}}}
    api_access = c.get('apiAccess')
    if not api_access:
        api_ip = ipaddress.ip_network(c['serviceCIDR']).network_address + 1
        api_access = [{'ip': str(api_ip), 'port': 443},
                      *[{'ip': n['vpnAddress'], 'port': 6443} for n in c['nodes'] if n['roles']['controlPlane']]]
    api_egress = [{'to': [{'ipBlock': {'cidr': endpoint['ip'] + '/32'}}],
                   'ports': [{'protocol': 'TCP', 'port': endpoint['port']}]} for endpoint in api_access]
    return {
        'apiVersion': 'networking.k8s.io/v1', 'kind': 'NetworkPolicy', 'metadata': metadata(c, 'pgedge-node-isolation'),
        'spec': {
            'podSelector': database_selector,
            'policyTypes': ['Ingress', 'Egress'],
            'ingress': [
                {'from': [database_ns], 'ports': [{'protocol': 'TCP', 'port': 5432}]},
                {'from': [app_ns], 'ports': [{'protocol': 'TCP', 'port': 5432}]},
                {'from': [cnpg_ns], 'ports': [{'protocol': 'TCP', 'port': 8000}]},
            ],
            'egress': [
                {'to': [database_ns], 'ports': [{'protocol': 'TCP', 'port': 5432}]},
                {'to': [dns], 'ports': [{'protocol': 'UDP', 'port': 53}, {'protocol': 'TCP', 'port': 53}]},
                *api_egress,
            ],
        },
    }


def render(c, output):
    out = Path(output)
    out.mkdir(parents=True, exist_ok=True)
    (out / 'helm-values.json').write_text(json.dumps(values(c), indent=2) + '\n')
    (out / 'network-policy.json').write_text(json.dumps(network_policy(c), indent=2) + '\n')
    print(f'Rendered {len(c["databaseNodes"])} pinned PostgreSQL primary clusters, one per database node, '
          'and replication-only node networking.')


def run(command, *, data=None, timeout=120, label='Operation', env=None):
    try:
        result = subprocess.run(command, input=data, text=True, stdout=subprocess.PIPE,
                                stderr=subprocess.PIPE, timeout=timeout, env=env)
    except subprocess.TimeoutExpired as error:
        stdout = error.stdout if isinstance(error.stdout, str) else (error.stdout or b'').decode(errors='replace')
        stderr = error.stderr if isinstance(error.stderr, str) else (error.stderr or b'').decode(errors='replace')
        require(False, f'{label} timed out after {timeout}s:\n\nstdout:\n{stdout}\nstderr:\n{stderr}')
    except OSError as error:
        require(False, f'{label} failed to start: {error}')
    if result.returncode != 0:
        sections = []
        if result.stdout.strip():
            sections.append('stdout:\n' + result.stdout.strip())
        if result.stderr.strip():
            sections.append('stderr:\n' + result.stderr.strip())
        message = f'{label} failed with exit code {result.returncode}'
        if sections:
            message += ':\n\n' + '\n\n'.join(sections)
        require(False, message)
    return result.stdout.strip()


def operator_env(c):
    return {**os.environ, 'KUBECONFIG': c['kubeconfig']}


def kubectl_args(c):
    client = shutil.which('kubectl')
    require(client is not None, 'kubectl is required for pgEdge management')
    require(Path(c['kubeconfig']).is_file(), 'Configured kubeconfig file is missing')
    return [client, '--kubeconfig', c['kubeconfig'], '--request-timeout=60s']


def kubectl(c, *args, data=None, timeout=120, label='Kubernetes operation'):
    return run([*kubectl_args(c), *args], data=data, timeout=timeout, label=label, env=operator_env(c))


def state(c):
    raw = kubectl(c, '-n', c['dbNamespace'], 'get', 'configmap', STATE, '--ignore-not-found', '-o', 'json')
    if not raw:
        return None
    obj = json.loads(raw)
    require(obj.get('metadata', {}).get('annotations', {}).get(CLUSTER_ANNOTATION) == c['clusterId'],
            'pgEdge state belongs to another installation')
    return obj


def save_state(c, data, existing=None):
    obj = {'apiVersion': 'v1', 'kind': 'ConfigMap', 'metadata': metadata(c, STATE), 'data': data}
    operation = 'create'
    if existing:
        obj['metadata']['resourceVersion'] = existing['metadata']['resourceVersion']
        operation = 'replace'
    kubectl(c, operation, '-f', '-', data=json.dumps(obj), label='Pin pgEdge state')


def mark_state(c, key, value='true'):
    current = state(c)
    require(current is not None, 'Missing pgEdge state while recording an installation phase')
    data = dict(current['data'])
    data[key] = value
    save_state(c, data, current)


def ensure_secret(c, name, values):
    encoded = {key: base64.b64encode(value.encode()).decode() for key, value in values.items()}
    raw = kubectl(c, '-n', c['dbNamespace'], 'get', 'secret', name, '--ignore-not-found', '-o', 'json')
    if raw:
        obj = json.loads(raw)
        require(obj.get('metadata', {}).get('annotations', {}).get(CLUSTER_ANNOTATION) == c['clusterId']
                and obj.get('data', {}) == encoded, 'Existing pgEdge credential Secret differs; no implicit rotation: ' + name)
        return
    obj = {'apiVersion': 'v1', 'kind': 'Secret', 'metadata': metadata(c, name), 'type': 'Opaque', 'data': encoded}
    kubectl(c, 'create', '-f', '-', data=json.dumps(obj), label='Create pgEdge credentials')


def helm_release_exists(c, release, namespace):
    helm = shutil.which('helm')
    raw = run([helm, '--kubeconfig', c['kubeconfig'], 'list', '-n', namespace, '-o', 'json'],
              label='Inspect owned Helm release', env=operator_env(c))
    return any(item.get('name') == release for item in json.loads(raw))


def helm_release_status(c, release, namespace):
    helm = shutil.which('helm')
    require(helm is not None, 'Helm is required for pgEdge management')
    if not helm_release_exists(c, release, namespace):
        return None
    raw = run([helm, '--kubeconfig', c['kubeconfig'], 'status', release, '--namespace', namespace, '-o', 'json'],
              label='Inspect pgEdge Helm release status', env=operator_env(c))
    try:
        return json.loads(raw).get('info', {}).get('status')
    except (AttributeError, TypeError, json.JSONDecodeError) as error:
        raise ValueError('Existing pgEdge Helm release status is unreadable') from error


def helm_pgedge_node_names(c):
    helm = shutil.which('helm')
    require(helm is not None, 'Helm is required for pgEdge management')
    if not helm_release_exists(c, c['database']['release'], c['dbNamespace']):
        return []
    raw = run([helm, '--kubeconfig', c['kubeconfig'], 'get', 'values', c['database']['release'],
               '--namespace', c['dbNamespace'], '-o', 'json'],
              label='Inspect existing pgEdge topology', env=operator_env(c))
    try:
        nodes = json.loads(raw).get('pgEdge', {}).get('nodes', [])
        names = [entry['name'] for entry in nodes]
    except (AttributeError, KeyError, TypeError) as error:
        raise ValueError('Existing pgEdge Helm values do not contain a readable node inventory') from error
    require(names and all(isinstance(name, str) and NAME.fullmatch(name) for name in names)
            and len(names) == len(set(names)) and len(names) >= 3,
            'Existing pgEdge Helm node inventory is invalid')
    return names


def helm_pgedge_values(c):
    helm = shutil.which('helm')
    require(helm is not None, 'Helm is required for pgEdge management')
    if not helm_release_exists(c, c['database']['release'], c['dbNamespace']):
        return None
    raw = run([helm, '--kubeconfig', c['kubeconfig'], 'get', 'values', c['database']['release'],
               '--namespace', c['dbNamespace'], '-o', 'json'],
              label='Inspect existing pgEdge values', env=operator_env(c))
    try:
        values_obj = json.loads(raw)
    except json.JSONDecodeError as error:
        raise ValueError('Existing pgEdge Helm values are unreadable') from error
    require(isinstance(values_obj, dict), 'Existing pgEdge Helm values are not an object')
    return values_obj


def normalized_pgedge_values(values_obj):
    """Ignore one-time per-node bootstrap hints after a Helm install has begun."""
    normalized = json.loads(json.dumps(values_obj))
    pgedge = normalized.get('pgEdge')
    nodes = pgedge.get('nodes', []) if isinstance(pgedge, dict) else []
    if isinstance(nodes, list):
        for node in nodes:
            if isinstance(node, dict):
                node.pop('bootstrap', None)
    return normalized


def validate_additive_database_change(existing, desired):
    old, new = set(existing), set(desired)
    require(old.issubset(new),
            'Removing or replacing a PostgreSQL primary is not an automatic topology change')
    added = sorted(new - old)
    require(len(added) <= 1,
            'Only one PostgreSQL primary may be added per reviewed topology change')
    return added


def retirement_subscription(provider, subscriber):
    return 'sub_' + '_'.join((provider, subscriber)).replace('-', '_')


def retire_database_node(c, previous_nodes, retired_name):
    """Remove one synchronized primary and hibernate it while retaining its PVC."""
    desired_nodes = {node['name'] for node in c['databaseNodes']}
    previous_by_name = {node['name']: node for node in previous_nodes}
    require(retired_name in previous_by_name and retired_name not in desired_nodes
            and len(desired_nodes) >= 3 and set(previous_by_name) - {retired_name} == desired_nodes,
            'Database retirement must remove exactly one primary and leave at least three')
    retired = previous_by_name[retired_name]
    cluster = cluster_name(c, retired)
    cluster_json = kubectl(c, '-n', c['dbNamespace'], 'get', 'clusters.postgresql.cnpg.io', cluster,
                           '--ignore-not-found', '-o', 'json')
    cluster_obj = json.loads(cluster_json) if cluster_json else None
    hibernated = bool(cluster_obj and any(
        condition.get('type') == 'cnpg.io/hibernation' and condition.get('status') == 'True'
        and condition.get('reason') == 'Hibernated'
        for condition in cluster_obj.get('status', {}).get('conditions', [])))

    if cluster_obj and not hibernated:
        # All subscriptions in both directions are removed before the old
        # primary is stopped. This path is idempotent after a partial retry.
        all_nodes = list(previous_nodes)
        for subscriber in all_nodes:
            for provider in all_nodes:
                if subscriber['name'] == provider['name'] or retired_name not in (subscriber['name'], provider['name']):
                    continue
                sub = retirement_subscription(provider['name'], subscriber['name'])
                for service in SERVICES:
                    database = db_name(service)
                    present = psql(c, subscriber, database,
                                   'SELECT count(*) FROM spock.subscription WHERE sub_name=' + sql_lit(sub) + ';')
                    require(present in ('0', '1'),
                            f'Invalid retiring subscription inventory for {sub} on {subscriber["name"]}/{database}')
                    if present == '1':
                        psql(c, subscriber, database, f'SELECT spock.sub_drop({sql_lit(sub)});')

    # A prior run may already have hibernated the retired primary. In that
    # case its own subscriptions are offline, but survivor-side subscriptions
    # can still be removed before its PVC is detached.
    for node in c['databaseNodes']:
        for service in SERVICES:
            database = db_name(service)
            subscriptions = psql(c, node, database,
                                 'SELECT s.sub_name FROM spock.subscription s '
                                 'JOIN spock.node o ON o.node_id=s.sub_origin '
                                 'JOIN spock.node t ON t.node_id=s.sub_target '
                                 'WHERE o.node_name=' + sql_lit(retired_name) +
                                 ' OR t.node_name=' + sql_lit(retired_name) + ';')
            for sub in subscriptions.splitlines():
                if sub:
                    psql(c, node, database, f'SELECT spock.sub_drop({sql_lit(sub)});')
            references = psql(c, node, database,
                              'SELECT count(*) FROM spock.subscription s '
                              'JOIN spock.node o ON o.node_id=s.sub_origin '
                              'JOIN spock.node t ON t.node_id=s.sub_target '
                              'WHERE o.node_name=' + sql_lit(retired_name) +
                              ' OR t.node_name=' + sql_lit(retired_name) + ';')
            require(references == '0',
                    f'Spock subscriptions still reference {retired_name} on {node["name"]}/{database}')
            present = psql(c, node, database,
                           'SELECT count(*) FROM spock.node WHERE node_name=' + sql_lit(retired_name) + ';')
            require(present in ('0', '1'),
                    f'Invalid retiring node catalog on {node["name"]}/{database}')
            if present == '1':
                psql(c, node, database, f'SELECT spock.node_drop({sql_lit(retired_name)});')
            count = psql(c, node, database, 'SELECT count(*) FROM spock.node;')
            require(count == str(len(desired_nodes)),
                    f'Spock node catalog did not settle to the desired mesh on {node["name"]}/{database}')

    if cluster_obj and not hibernated:
        kubectl(c, '-n', c['dbNamespace'], 'annotate', 'clusters.postgresql.cnpg.io', cluster,
                'cnpg.io/hibernation=on', '--overwrite', label='Stop retired PostgreSQL and preserve its PVC')
    if cluster_obj:
        deadline = time.monotonic() + 600
        while True:
            current_json = kubectl(c, '-n', c['dbNamespace'], 'get', 'clusters.postgresql.cnpg.io', cluster,
                                   '--ignore-not-found', '-o', 'json')
            pods = kubectl(c, '-n', c['dbNamespace'], 'get', 'pods', '-l', f'cnpg.io/cluster={cluster}', '-o', 'name')
            current = json.loads(current_json) if current_json else None
            ready = bool(current and any(
                condition.get('type') == 'cnpg.io/hibernation' and condition.get('status') == 'True'
                and condition.get('reason') == 'Hibernated'
                for condition in current.get('status', {}).get('conditions', [])))
            if not current or (ready and not pods):
                break
            require(time.monotonic() < deadline,
                    f'CloudNativePG did not hibernate {cluster}; the remaining pgEdge mesh is already isolated')
            time.sleep(2)

    pvc = cluster + '-1'
    pvc_json = kubectl(c, '-n', c['dbNamespace'], 'get', 'pvc', pvc, '--ignore-not-found', '-o', 'json')
    require(pvc_json, f'Retired PostgreSQL PVC {pvc} was not retained')
    pvc_obj = json.loads(pvc_json)
    require(pvc_obj.get('status', {}).get('phase') == 'Bound',
            f'Retired PostgreSQL PVC {pvc} is not Bound after hibernation')
    owners = pvc_obj.get('metadata', {}).get('ownerReferences', [])
    require(all(owner.get('kind') == 'Cluster' and owner.get('name') == cluster
                and owner.get('apiVersion', '').startswith('postgresql.cnpg.io/') for owner in owners),
            f'Retired PostgreSQL PVC {pvc} has an unexpected owner; refusing cluster removal')
    if owners or pvc_obj.get('metadata', {}).get('labels', {}).get('cnpg.io/pvcStatus') != 'detached':
        labels = dict(pvc_obj.get('metadata', {}).get('labels', {}))
        labels['cnpg.io/pvcStatus'] = 'detached'
        kubectl(c, '-n', c['dbNamespace'], 'patch', 'pvc', pvc, '--type=merge', '-p',
                json.dumps({'metadata': {'ownerReferences': [], 'labels': labels}}),
                label='Detach retained PostgreSQL PVC before removing its Cluster')
    retained = json.loads(kubectl(c, '-n', c['dbNamespace'], 'get', 'pvc', pvc, '-o', 'json'))
    require(retained.get('status', {}).get('phase') == 'Bound'
            and not retained.get('metadata', {}).get('ownerReferences', [])
            and retained.get('metadata', {}).get('labels', {}).get('cnpg.io/pvcStatus') == 'detached',
            f'Retired PostgreSQL PVC {pvc} could not be safely detached and retained')


def install_operators(c):
    helm = shutil.which('helm')
    require(helm is not None, 'Helm is required for pgEdge installation')
    env = operator_env(c)
    d = c['database']
    cert_ns = 'cert-manager'
    cnpg_ns = 'cnpg-system'
    current = state(c)
    if current['data'].get('certManagerReady') == 'true':
        require(helm_release_exists(c, 'cert-manager', cert_ns), 'Recorded cert-manager release is missing')
    else:
        require(not helm_release_exists(c, 'cert-manager', cert_ns),
                'Unrecorded cert-manager Helm release exists; refusing to adopt it')
        run([helm, '--kubeconfig', c['kubeconfig'], 'upgrade', '--install', 'cert-manager', CERT_MANAGER_CHART,
             '--version', d['certManagerVersion'], '--namespace', cert_ns, '--create-namespace',
             '--set', 'crds.enabled=true', '--set', 'global.leaderElection.namespace=cert-manager',
             '--wait', '--timeout', '10m'], timeout=660,
            label='Install pinned cert-manager', env=env)
        mark_state(c, 'certManagerReady')
    current = state(c)
    if current['data'].get('cnpgReady') == 'true':
        require(helm_release_exists(c, 'cnpg', cnpg_ns), 'Recorded CloudNativePG release is missing')
    else:
        require(not helm_release_exists(c, 'cnpg', cnpg_ns),
                'Unrecorded CloudNativePG Helm release exists; refusing to adopt it')
        run([helm, '--kubeconfig', c['kubeconfig'], 'repo', 'add', 'cnpg', CNPG_REPO, '--force-update'],
            label='Register CloudNativePG chart repository', env=env)
        run([helm, '--kubeconfig', c['kubeconfig'], 'upgrade', '--install', 'cnpg', 'cnpg/cloudnative-pg',
             '--version', d['cnpgChartVersion'], '--namespace', cnpg_ns, '--create-namespace',
             '--wait', '--timeout', '10m'], timeout=660,
            label='Install pinned CloudNativePG operator', env=env)
        mark_state(c, 'cnpgReady')
    return state(c)


def preflight_operator_ownership(c):
    helm = shutil.which('helm')
    require(helm is not None, 'Helm is required for pgEdge installation')
    releases = json.loads(run([helm, '--kubeconfig', c['kubeconfig'], 'list', '-A', '-o', 'json'],
                              label='Inspect existing Helm releases', env=operator_env(c)))
    names = {item.get('name') for item in releases}
    require(not names.intersection({'cert-manager', 'cnpg', c['database']['release']}),
            'A pgEdge/operator Helm release name already exists; refusing to adopt or upgrade it')
    for namespace in ('cert-manager', 'cnpg-system'):
        existing = kubectl(c, 'get', 'namespace', namespace, '--ignore-not-found', '-o', 'json')
        require(not existing, 'Operator namespace already exists; refusing to adopt it: ' + namespace)


def install_pgedge(c, credentials, pending_database_nodes=(), retiring_database_nodes=()):
    helm = shutil.which('helm')
    require(helm is not None, 'Helm is required for pgEdge installation')
    for service in SERVICES:
        credential = credentials[service]
        secret = f'taskforge-pg-{service}-password'
        ensure_secret(c, secret, {'username': role_name(service), 'password': credential['password']})
    current = install_operators(c)
    run([helm, '--kubeconfig', c['kubeconfig'], 'repo', 'add', 'pgedge', CHART_REPO, '--force-update'],
        label='Register pgEdge chart repository', env=operator_env(c))
    installed_nodes = helm_pgedge_node_names(c)
    desired_nodes = [node['name'] for node in c['databaseNodes']]
    if current['data'].get('pgEdgeReady') == 'true':
        require(helm_release_exists(c, c['database']['release'], c['dbNamespace']), 'Recorded pgEdge release is missing')
        removed = sorted(set(installed_nodes) - set(desired_nodes))
        additions = sorted(set(desired_nodes) - set(installed_nodes))
        if removed:
            require(not additions and set(removed) == set(retiring_database_nodes) and len(desired_nodes) >= 3,
                    'PostgreSQL primary removal requires a verified single-node retirement operation')
        else:
            additions = validate_additive_database_change(installed_nodes, desired_nodes)
        release_status = helm_release_status(c, c['database']['release'], c['dbNamespace'])
        desired_values = values(c)
        installed_values = helm_pgedge_values(c)
        if additions or release_status != 'deployed' or \
                normalized_pgedge_values(installed_values) != normalized_pgedge_values(desired_values):
            with tempfile.TemporaryDirectory(prefix='taskforge-pgedge-') as tmp:
                values_path = Path(tmp) / 'values.json'
                chart_values = desired_values
                bootstrap_nodes = set(additions) | set(pending_database_nodes)
                require(bootstrap_nodes.issubset(set(desired_nodes)),
                        'In-progress pgEdge bootstrap references a node outside the desired inventory')
                if bootstrap_nodes:
                    # pgEdge chart 1.2.0 requires an explicit bootstrap mode
                    # for a node that is new to the Helm release. Bootstrap it
                    # from one existing primary; the manager later adds the
                    # remaining application-database subscriptions.
                    source_nodes = [node['name'] for node in c['databaseNodes']
                                    if node['name'] in installed_nodes and node['name'] not in bootstrap_nodes]
                    require(source_nodes, 'An additive pgEdge primary needs an existing seed primary')
                    source_node = source_nodes[0]
                    for chart_node in chart_values['pgEdge']['nodes']:
                        if chart_node['name'] in bootstrap_nodes:
                            chart_node['bootstrap'] = {
                                'mode': 'spock',
                                'sourceNode': source_node,
                            }
                values_path.write_text(json.dumps(chart_values))
                run([helm, '--kubeconfig', c['kubeconfig'], 'upgrade', '--install', c['database']['release'],
                     'pgedge/pgedge', '--version', c['database']['chartVersion'], '--namespace', c['dbNamespace'],
                     '--values', str(values_path), '--wait', '--timeout', '30m'], timeout=1860,
                    label=('Remove verified retired pgEdge primary' if removed else
                           'Add one pinned pgEdge primary without removing existing primaries'), env=operator_env(c))
            require(set(helm_pgedge_node_names(c)) == set(desired_nodes),
                    'pgEdge Helm release did not converge to the requested additive topology')
    else:
        # A Helm wait timeout leaves a failed release after this manager has
        # already recorded the installation state. Preflight established that
        # no such release existed before that state was created, so retrying
        # the same pinned upgrade resumes our installation without adopting
        # an unrelated release or recreating PostgreSQL volumes.
        with tempfile.TemporaryDirectory(prefix='taskforge-pgedge-') as tmp:
            values_path = Path(tmp) / 'values.json'
            values_path.write_text(json.dumps(values(c)))
            run([helm, '--kubeconfig', c['kubeconfig'], 'upgrade', '--install', c['database']['release'],
                 'pgedge/pgedge', '--version', c['database']['chartVersion'], '--namespace', c['dbNamespace'],
                 '--values', str(values_path), '--wait', '--timeout', '30m'], timeout=1860,
                label='Install pinned pgEdge primary nodes', env=operator_env(c))
        mark_state(c, 'pgEdgeReady')
    policy = network_policy(c)
    kubectl(c, 'apply', '-f', '-', data=json.dumps(policy), label='Restrict PostgreSQL node networking')
    return state(c)


def ensure_replication_settings_config(c):
    """Reconcile reloadable WAL timeouts and Spock conflict-history logging."""
    for node in c['databaseNodes']:
        name = cluster_name(c, node)
        raw = kubectl(c, '-n', c['dbNamespace'], 'get', 'clusters.postgresql.cnpg.io', name, '-o', 'json')
        current = json.loads(raw).get('spec', {}).get('postgresql', {}).get('parameters', {})
        changes = {key: value for key, value in POSTGRES_REPLICATION_SETTINGS.items()
                   if current.get(key) != value}
        if changes:
            patch = {'spec': {'postgresql': {'parameters': changes}}}
            kubectl(c, '-n', c['dbNamespace'], 'patch', 'clusters.postgresql.cnpg.io', name,
                    '--type=merge', '--patch', json.dumps(patch),
                    label='Reconcile PostgreSQL replication settings')
    deadline = time.monotonic() + 180
    while True:
        mismatch = None
        for node in c['databaseNodes']:
            settings = psql(c, node, 'postgres',
                            "SELECT (SELECT setting FROM pg_settings WHERE name='wal_receiver_timeout') || '|' || "
                            "(SELECT setting FROM pg_settings WHERE name='wal_sender_timeout') || '|' || "
                            "(SELECT setting FROM pg_settings WHERE name='spock.save_resolutions');")
            if settings != '1800000|1800000|off':
                mismatch = f'{node["name"]} ({settings})'
                break
        if not mismatch:
            return
        if time.monotonic() >= deadline:
            raise ValueError('PostgreSQL replication settings did not reload to 30min/off: ' + mismatch)
        time.sleep(2)


def psql(c, node, database, query, *, timeout=120, script=False):
    pod = cluster_name(c, node) + '-1'
    arguments = ['psql', '-X', '-w', '-U', 'admin', '-d', database, '-Atq', '-v', 'ON_ERROR_STOP=1']
    if script:
        arguments.extend(['-f', '-'])
    else:
        arguments.extend(['-c', query])
    return kubectl(c, '-n', c['dbNamespace'], 'exec', '-i', pod, '-c', 'postgres', '--',
                   *arguments, data=query if script else None, timeout=timeout,
                   label='Local PostgreSQL command')


def database_exists(c, node, database):
    result = psql(c, node, 'postgres',
                  'SELECT 1 FROM pg_database WHERE datname=' + sql_lit(database) + ';')
    return result == '1'


def peer_dsn(c, node, database):
    # The projected ca.crt is the pgEdge CLIENT CA. CloudNativePG signs each
    # server's certificate with its own per-cluster CA, so verify-ca against
    # the projected root can never succeed. The chart's own Spock subscriptions
    # connect with sslmode=require and this client certificate; the server
    # still authenticates the client through pg_hba cert mapping, and the
    # channel stays TLS-encrypted.
    return (f"host={node_hostname(c, node)} port=5432 dbname={database} user=pgedge "
            'sslcert=/projected/pgedge/certificates/tls.crt '
            'sslkey=/projected/pgedge/certificates/tls.key '
            'sslmode=require')


def repair_node_catalog(c):
    """Ensure every application DB can build a full Spock mesh.

    The pgEdge chart creates and owns the identity database; do not touch it.
    In Spock 5, spock.node_create only creates the local node; remote provider
    nodes are added to spock.node by spock.sub_create using the provider_dsn it
    receives. Earlier failed runs left the local node's interface DSN set to
    sslmode=verify-ca (the projected client CA cannot verify CNPG server certs),
    and may have left remote node entries with stale DSNs. We repair the local
    node's interface in place and drop any stale remote nodes (and their
    subscriptions) so that sub_create recreates them with the current
    sslmode=require DSN.
    """
    nodes = c['databaseNodes']
    for node in nodes:
        local = node['name']
        for service in SERVICES:
            if service == 'identity':
                continue
            database = db_name(service)
            for target in nodes:
                target_name = target['name']
                expected = peer_dsn(c, target, database)
                node_exists = psql(c, node, database,
                                   'SELECT count(*) FROM spock.node WHERE node_name=' + sql_lit(target_name) + ';') == '1'
                if target_name == local:
                    if not node_exists:
                        psql(c, node, database,
                             f'SELECT spock.node_create({sql_lit(target_name)}, {sql_lit(expected)});')
                        continue
                    existing = psql(c, node, database,
                                    'SELECT i.if_dsn FROM spock.node_interface i '
                                    'JOIN spock.node n ON n.node_id = i.if_nodeid '
                                    'WHERE n.node_name = ' + sql_lit(target_name) + ';')
                    if existing == expected:
                        continue
                    subs = psql(c, node, database,
                                'SELECT s.sub_name FROM spock.subscription s '
                                'JOIN spock.node n ON n.node_id IN (s.sub_origin, s.sub_target) '
                                'WHERE n.node_name = ' + sql_lit(target_name) + ';')
                    for sub_name in (subs.split('\n') if subs else []):
                        if sub_name:
                            psql(c, node, database,
                                 f'SELECT spock.sub_drop({sql_lit(sub_name)});')
                    psql(c, node, database,
                         'UPDATE spock.node_interface SET if_dsn = '
                         + sql_lit(expected) +
                         ' WHERE if_nodeid = (SELECT node_id FROM spock.node WHERE node_name = '
                         + sql_lit(target_name) + ');')
                else:
                    if not node_exists:
                        continue
                    existing = psql(c, node, database,
                                    'SELECT i.if_dsn FROM spock.node_interface i '
                                    'JOIN spock.node n ON n.node_id = i.if_nodeid '
                                    'WHERE n.node_name = ' + sql_lit(target_name) + ';')
                    if existing == expected:
                        continue
                    subs = psql(c, node, database,
                                'SELECT s.sub_name FROM spock.subscription s '
                                'JOIN spock.node n ON n.node_id IN (s.sub_origin, s.sub_target) '
                                'WHERE n.node_name = ' + sql_lit(target_name) + ';')
                    for sub_name in (subs.split('\n') if subs else []):
                        if sub_name:
                            psql(c, node, database,
                                 f'SELECT spock.sub_drop({sql_lit(sub_name)});')
                    psql(c, node, database,
                         f'SELECT spock.node_drop({sql_lit(target_name)});')
    print('Repaired Spock node catalog for application databases.', flush=True)


def create_service_databases(c, pending_database_nodes=()):
    nodes = c['databaseNodes']
    pending = set(pending_database_nodes)
    seed_node = next((node for node in nodes if node['name'] not in pending), None)
    require(not pending or seed_node is not None, 'A new PostgreSQL primary needs an existing data source')
    # Create all database shells before defining any subscriptions. Spock will
    # then replicate schema and rows after the application migration Jobs run.
    for node in nodes:
        for service in SERVICES:
            database, owner = db_name(service), role_name(service)
            if not database_exists(c, node, database):
                psql(c, node, 'postgres', f'CREATE DATABASE {quote_ident(database)} OWNER {quote_ident(owner)} ENCODING \'UTF8\';')
            else:
                actual_owner = psql(c, node, 'postgres',
                                    'SELECT pg_get_userbyid(datdba) FROM pg_database WHERE datname=' + sql_lit(database) + ';')
                require(actual_owner == owner, f'Unexpected owner on {database} at {node["name"]}')
            psql(c, node, 'postgres',
                 f'REVOKE CONNECT, TEMPORARY ON DATABASE {quote_ident(database)} FROM PUBLIC; '
                 f'GRANT CONNECT, TEMPORARY ON DATABASE {quote_ident(database)} TO {quote_ident(owner)};')
            psql(c, node, database,
                 f'REVOKE CREATE ON SCHEMA public FROM PUBLIC; '
                 f'GRANT USAGE, CREATE ON SCHEMA public TO {quote_ident(owner)};')
        psql(c, node, 'postgres',
             f'GRANT CONNECT ON DATABASE {quote_ident(db_name("identity"))} TO {quote_ident(role_name("education"))};')
    for node in nodes:
        for service in SERVICES:
            database = db_name(service)
            psql(c, node, database, 'CREATE EXTENSION IF NOT EXISTS spock;')
    # The observability worker reports this node's local Spock state from the
    # observability database. Keep its access read-only and limited to the
    # catalog objects used by ClusterDatabaseTelemetryWorker.
    telemetry_role = quote_ident(role_name('observability'))
    telemetry_db = db_name('observability')
    for node in nodes:
        psql(c, node, telemetry_db,
             f'GRANT USAGE ON SCHEMA spock TO {telemetry_role}; '
             f'GRANT SELECT ON TABLE spock.node, spock.local_node, spock.lag_tracker TO {telemetry_role};')
    repair_node_catalog(c)
    # Populate each newly added primary from exactly one existing source before
    # opening the remaining mesh directions. This prevents competing initial
    # table copies and keeps all previously populated primaries untouched.
    for subscriber in nodes:
        if subscriber['name'] not in pending:
            continue
        provider = seed_node
        for service in SERVICES:
            database = db_name(service)
            sub = 'sub_' + '_'.join((provider['name'], subscriber['name'])).replace('-', '_')
            present = psql(c, subscriber, database,
                           'SELECT count(*) FROM spock.subscription WHERE sub_name=' + sql_lit(sub) + ';')
            if present == '0':
                dsn = sql_lit(peer_dsn(c, provider, database))
                psql(c, subscriber, database,
                     'SELECT spock.sub_create('
                     f'subscription_name := {sql_lit(sub)}, provider_dsn := {dsn}, '
                     "replication_sets := ARRAY['default','default_insert_only','ddl_sql'], "
                     'synchronize_structure := true, synchronize_data := true, '
                     "forward_origins := ARRAY[]::text[], apply_delay := '0', enabled := 'true');",
                     timeout=300)
            else:
                require(present == '1',
                        f'Invalid initial Spock subscription inventory for {database} at {subscriber["name"]}')
            psql(c, subscriber, database,
                 f'SELECT spock.sub_wait_for_sync({sql_lit(sub)});',
                 timeout=REPLICATION_CATCHUP_TIMEOUT_SECONDS)

    # Full mesh: each primary subscribes to both peers. The new primary has
    # already copied its initial contents from one source; all other channels
    # now carry changes without replaying the same initial rows.
    for subscriber in nodes:
        for service in SERVICES:
            database = db_name(service)
            for provider in nodes:
                if subscriber['name'] == provider['name']:
                    continue
                # Match the chart's canonical provider-to-subscriber name.
                # Spock 5 stores subscriptions in its own catalog, not in
                # PostgreSQL's pg_subscription.
                sub = 'sub_' + '_'.join((provider['name'], subscriber['name'])).replace('-', '_')
                present = psql(c, subscriber, database,
                               'SELECT count(*) FROM spock.subscription WHERE sub_name=' + sql_lit(sub) + ';')
                if present == '0':
                    dsn = sql_lit(peer_dsn(c, provider, database))
                    psql(c, subscriber, database,
                         'SELECT spock.sub_create('
                         f'subscription_name := {sql_lit(sub)}, provider_dsn := {dsn}, '
                         "replication_sets := ARRAY['default','default_insert_only','ddl_sql'], "
                         'synchronize_structure := false, synchronize_data := false, '
                         "forward_origins := ARRAY[]::text[], apply_delay := '0', enabled := 'true');", timeout=300)
                else:
                    require(present == '1', f'Invalid Spock subscription inventory for {database} at {subscriber["name"]}')
    print(f'Provisioned {len(SERVICES)} service databases across {len(nodes)} local primary endpoints and '
          f'{len(nodes) * (len(nodes) - 1)} Spock directions per database.', flush=True)


def encoded_connection(c, service, credential):
    # A missing per-pod local-host override must fail inside that pod, never
    # send application SQL to another physical node.
    return (f'Host=127.0.0.1;Port=5432;Database={db_name(service)};Username={role_name(service)};'
            f'Password={credential["password"]};SSL Mode=Require;Pooling=true;Maximum Pool Size=8')


def publish_connections(c, credentials):
    payload = {service + '-api': encoded_connection(c, service, credentials[service]) for service in SERVICES}
    payload['rating-worker'] = encoded_connection(c, 'solutions', credentials['solutions'])
    encoded = {key: base64.b64encode(value.encode()).decode() for key, value in payload.items()}
    raw = kubectl(c, '-n', c['namespace'], 'get', 'secret', CONNECTIONS, '--ignore-not-found', '-o', 'json')
    if raw:
        existing = json.loads(raw)
        require(existing.get('metadata', {}).get('annotations', {}).get(CLUSTER_ANNOTATION) == c['clusterId']
                and existing.get('data', {}) == encoded,
                'Existing PostgreSQL connection Secret differs; no implicit rotation or cross-engine rewrite')
        return
    obj = {'apiVersion': 'v1', 'kind': 'Secret', 'metadata': {
        'name': CONNECTIONS, 'namespace': c['namespace'], 'labels': {APP_OWNER: APP_NAME},
        'annotations': {CLUSTER_ANNOTATION: c['clusterId']},
    }, 'type': 'Opaque', 'data': encoded}
    kubectl(c, 'create', '-f', '-', data=json.dumps(obj), label='Publish local PostgreSQL connection strings')


def ensure(c, credential_file):
    require(Path(c['kubeconfig']).is_file(), 'Configured kubeconfig is missing')
    Path(credential_file).expanduser().parent.mkdir(mode=0o700, parents=True, exist_ok=True)
    if not Path(credential_file).expanduser().exists():
        init_credentials(credential_file)
    credentials = read_credentials(credential_file)
    current = state(c)
    config_hash = hashlib.sha256(json.dumps({
        'clusterId': c['clusterId'], 'database': c['database'],
        'nodes': [n['name'] for n in c['databaseNodes']],
    }, sort_keys=True).encode()).hexdigest()
    pending_database_nodes = []
    retiring_database_nodes = []
    if current:
        current_data = current.get('data', {})
        phase = current_data.get('phase')
        require(phase in ('installing', 'adding', 'ready', 'retiring-preflight', 'retiring'),
                'Unknown pgEdge state')
        if current_data.get('pgEdgeReady') == 'true':
            installed_nodes = helm_pgedge_node_names(c)
            desired_nodes = [n['name'] for n in c['databaseNodes']]
            if phase in ('retiring-preflight', 'retiring'):
                previous_nodes = json.loads(current_data.get('previousDatabaseNodes', '[]'))
                retiring_database_nodes = json.loads(current_data.get('retiringDatabaseNodes', '[]'))
                require(current_data.get('configHash') == config_hash and len(retiring_database_nodes) == 1
                        and set(previous_nodes) - set(retiring_database_nodes) == set(desired_nodes),
                        'In-progress pgEdge retirement does not match the desired database inventory')
                require(set(installed_nodes) in (set(previous_nodes), set(desired_nodes)),
                        'In-progress pgEdge retirement found an unexpected Helm node inventory')
                if phase == 'retiring-preflight':
                    by_name = {node['name']: node for node in c['nodes']}
                    old_config = copy.deepcopy(c)
                    old_config['databaseNodes'] = [by_name[name] for name in previous_nodes]
                    verify(old_config, credentials)
                    current_data = dict(current_data, phase='retiring')
                    save_state(c, current_data, current)
                    current = state(c)
                if set(installed_nodes) == set(previous_nodes):
                    previous_by_name = {node['name']: node for node in c['nodes']}
                    retire_database_node(c, [previous_by_name[name] for name in previous_nodes],
                                         retiring_database_nodes[0])
            else:
                additions = sorted(set(desired_nodes) - set(installed_nodes))
                removals = sorted(set(installed_nodes) - set(desired_nodes))
                if current_data.get('configHash') != config_hash and removals:
                    require(phase == 'ready' and len(removals) == 1 and not additions and len(desired_nodes) >= 3,
                            'pgEdge can retire exactly one primary per reviewed change and must retain at least three')
                    retiring_database_nodes = removals
                    current_data = dict(current_data, phase='retiring-preflight', configHash=config_hash,
                                        previousDatabaseNodes=json.dumps(installed_nodes),
                                        retiringDatabaseNodes=json.dumps(removals),
                                        primaryCount=str(len(desired_nodes)))
                    save_state(c, current_data, current)
                    current = state(c)
                    previous_by_name = {node['name']: node for node in c['nodes']}
                    old_config = copy.deepcopy(c)
                    old_config['databaseNodes'] = [previous_by_name[name] for name in installed_nodes]
                    verify(old_config, credentials)
                    current_data = dict(current['data'], phase='retiring')
                    save_state(c, current_data, current)
                    current = state(c)
                    retire_database_node(c, [previous_by_name[name] for name in installed_nodes], removals[0])
                elif current_data.get('configHash') != config_hash:
                    require(phase == 'ready' and len(additions) == 1 and not removals,
                            'pgEdge configuration changed; one additive or one verified retirement change is supported')
                    pending_database_nodes = additions
                    current_data = dict(current_data, phase='adding', configHash=config_hash,
                                        pendingDatabaseNodes=json.dumps(additions),
                                        previousDatabaseNodes=json.dumps(installed_nodes),
                                        primaryCount=str(len(desired_nodes)))
                    save_state(c, current_data, current)
                    current = state(c)
                else:
                    pending_database_nodes = json.loads(current_data.get('pendingDatabaseNodes', '[]'))
                    require(isinstance(pending_database_nodes, list) and
                            all(isinstance(name, str) and name in desired_nodes for name in pending_database_nodes),
                            'Invalid in-progress PostgreSQL primary inventory')
                    require(set(installed_nodes).issubset(set(desired_nodes)),
                            'The pinned pgEdge topology differs from the desired database inventory')
                    if phase == 'ready':
                        require(not additions and not removals and set(installed_nodes) == set(desired_nodes),
                                'The pinned pgEdge topology differs from ready state')
                    if phase == 'adding':
                        require(pending_database_nodes,
                                'In-progress pgEdge addition lost its primary inventory')
        else:
            require(current_data.get('configHash') == config_hash,
                    'pgEdge configuration changed before primary installation; refusing implicit replacement')
    else:
        inventory = json.loads(kubectl(c, '-n', c['dbNamespace'], 'get',
                                      'pods,pvc,services,secrets,configmaps', '-o', 'json'))
        foreign = [o for o in inventory.get('items', [])
                   if not (o['kind'] == 'ConfigMap' and o['metadata']['name'] == 'kube-root-ca.crt')]
        # A fresh cluster has no CloudNativePG API yet. Query custom resources
        # only when the CRD exists instead of failing before operator installation.
        crd = kubectl(c, 'get', 'crd', 'clusters.postgresql.cnpg.io',
                      '--ignore-not-found', '-o', 'name')
        if crd:
            clusters = json.loads(kubectl(c, '-n', c['dbNamespace'], 'get',
                                          'clusters.postgresql.cnpg.io', '-o', 'json'))
            foreign.extend(clusters.get('items', []))
        require(not foreign, 'Refusing pgEdge bootstrap in a non-empty database namespace')
        preflight_operator_ownership(c)
        save_state(c, {'phase': 'installing', 'configHash': config_hash,
                       'chartVersion': c['database']['chartVersion'],
                       'primaryCount': str(len(c['databaseNodes'])), 'pendingDatabaseNodes': '[]',
                       'databaseNodes': json.dumps([n['name'] for n in c['databaseNodes']])})
        current = state(c)
    if current and current.get('data', {}).get('phase') == 'adding':
        pending_database_nodes = json.loads(current['data'].get('pendingDatabaseNodes', '[]'))
    if current and current.get('data', {}).get('phase') == 'retiring':
        retiring_database_nodes = json.loads(current['data'].get('retiringDatabaseNodes', '[]'))
    current = install_pgedge(c, credentials, pending_database_nodes, retiring_database_nodes)
    ensure_replication_settings_config(c)
    create_service_databases(c, pending_database_nodes)
    verify(c, credentials)
    repair_database_telemetry_mesh(c, retiring_database_nodes)
    publish_connections(c, credentials)
    ready_state = dict(current['data'], phase='ready', configHash=config_hash,
                       chartVersion=c['database']['chartVersion'], primaryCount=str(len(c['databaseNodes'])),
                       pendingDatabaseNodes='[]',
                       databaseNodes=json.dumps([n['name'] for n in c['databaseNodes']]))
    ready_state.pop('previousDatabaseNodes', None)
    ready_state.pop('retiringDatabaseNodes', None)
    save_state(c, ready_state, current)


def schema_query(c, node, service):
    database = db_name(service)
    script = RELATIONS + r"""
SELECT to_regclass('public."__EFMigrationsHistory"') IS NOT NULL AS tf_history \gset
\if :tf_history
""" + HISTORY_SQL + r"""
\else
SELECT '[]';
\endif
"""
    raw = psql(c, node, database, script, script=True)
    inventory, history = raw.rsplit('\n', 1)
    rows, ids = json.loads(inventory), json.loads(history)
    return rows, ids


def verify_schema_mesh(c):
    deadline = time.monotonic() + 180
    while True:
        baseline_node = c['databaseNodes'][0]
        baseline = {service: schema_query(c, baseline_node, service) for service in SERVICES}
        mismatch = None
        for node in c['databaseNodes'][1:]:
            for service in SERVICES:
                if schema_query(c, node, service) != baseline[service]:
                    mismatch = f'{node["name"]}:{service}'
                    break
            if mismatch:
                break
        if not mismatch:
            return
        if time.monotonic() >= deadline:
            raise ValueError('PostgreSQL schema/history did not converge across all primaries: ' + mismatch)
        time.sleep(3)


def schema_status(c):
    expected, tables = catalog(ROOT), target_tables(ROOT)
    result = {}
    node = c['databaseNodes'][0]
    for service in SERVICES:
        rows, history = schema_query(c, node, service)
        status = classify(service, rows, history, expected[service], tables[service])
        if status == 'deferred':
            def query(sql): return psql(c, node, db_name(service), sql)
            verify_retired_shape(query)
        result[service] = status
    return result


def verify_nodes(c):
    for node in c['databaseNodes']:
        cluster = cluster_name(c, node)
        raw = kubectl(c, '-n', c['dbNamespace'], 'get', 'pods', '-l', 'cnpg.io/cluster=' + cluster, '-o', 'json')
        pods = json.loads(raw).get('items', [])
        require(len(pods) == 1, f'Expected exactly one PostgreSQL primary pod for {node["name"]}')
        pod = pods[0]
        require(pod.get('spec', {}).get('nodeName') == node['name'],
                f'PostgreSQL primary escaped its physical node: {node["name"]}')
        require(any(cnd.get('type') == 'Ready' and cnd.get('status') == 'True'
                    for cnd in pod.get('status', {}).get('conditions', [])),
                f'PostgreSQL primary is not Ready: {node["name"]}')
        service = f"{c['database']['appName']}-{node['name']}-rw"
        slices = json.loads(kubectl(c, '-n', c['dbNamespace'], 'get', 'endpointslices',
                                    '-l', 'kubernetes.io/service-name=' + service, '-o', 'json'))
        ready = [ep for item in slices.get('items', []) for ep in item.get('endpoints', [])
                 if ep.get('conditions', {}).get('ready') is True]
        require(len(ready) == 1 and ready[0].get('targetRef', {}).get('uid') == pod['metadata']['uid']
                and ready[0].get('nodeName') == node['name'],
                f'Local PostgreSQL Service is not pinned to its one primary: {service}')


def wait_for_replication(c):
    node_count = len(c['databaseNodes'])
    peer_count = node_count - 1
    deadline = time.monotonic() + REPLICATION_CATCHUP_TIMEOUT_SECONDS
    while True:
        mismatch = None
        for node in c['databaseNodes']:
            for service in SERVICES:
                db = db_name(service)
                inventory = psql(c, node, db,
                                 'SELECT (SELECT count(*) FROM spock.node)::text || \'|\' || '
                                 '(SELECT count(*) FROM spock.subscription WHERE sub_enabled)::text || \'|\' || '
                                 "(SELECT count(*) FROM spock.sub_show_status() "
                                 "WHERE status = 'replicating')::text || '|' || "
                                 "(SELECT count(*) FILTER (WHERE r.state = 'streaming') "
                                 'FROM pg_stat_replication r JOIN pg_replication_slots s ON s.active_pid = r.pid '
                                 "WHERE s.database = current_database() AND s.slot_type = 'logical')::text || '|' || "
                                 "coalesce((SELECT max(pg_wal_lsn_diff(pg_current_wal_lsn(), r.flush_lsn))::bigint "
                                 'FROM pg_stat_replication r JOIN pg_replication_slots s ON s.active_pid = r.pid '
                                 "WHERE s.database = current_database() AND s.slot_type = 'logical'),0)::text;")
                try:
                    nodes, enabled, active, streaming, lag = (int(value) for value in inventory.split('|'))
                except (TypeError, ValueError):
                    nodes, enabled, active, streaming, lag = 0, 0, 0, 0, REPLICATION_MAX_LAG_BYTES + 1
                if (nodes != node_count or enabled != peer_count or active != peer_count or streaming != peer_count
                        or lag > REPLICATION_MAX_LAG_BYTES):
                    mismatch = (f'{node["name"]}:{db} '
                                f'(nodes={nodes},enabled={enabled},active={active},streaming={streaming},'
                                f'lagBytes={lag})')
                    break
            if mismatch:
                break
        if not mismatch:
            return
        if time.monotonic() >= deadline:
            raise ValueError('Spock full mesh did not become active and catch up within 64 MiB: ' + mismatch)
        time.sleep(3)


def verify(c, credentials=None):
    verify_nodes(c)
    for node in c['databaseNodes']:
        settings = psql(c, node, 'postgres',
                        "SELECT (SELECT setting FROM pg_settings WHERE name='wal_receiver_timeout') || '|' || "
                        "(SELECT setting FROM pg_settings WHERE name='wal_sender_timeout') || '|' || "
                        "(SELECT setting FROM pg_settings WHERE name='spock.save_resolutions');")
        require(settings == '1800000|1800000|off',
                f'PostgreSQL replication settings must be 30min/30min/off on {node["name"]}, got {settings}')
        capacity = psql(c, node, 'postgres',
                        "SELECT (SELECT setting FROM pg_settings WHERE name='max_worker_processes') || '|' || "
                        "(SELECT setting FROM pg_settings WHERE name='max_wal_senders') || '|' || "
                        "(SELECT setting FROM pg_settings WHERE name='max_replication_slots') || '|' || "
                        "(SELECT setting FROM pg_settings WHERE name='max_logical_replication_workers') || '|' || "
                        "(SELECT setting FROM pg_settings WHERE name='max_active_replication_origins');")
        expected_capacity = '|'.join(replication_capacity(c)[key] for key in (
            'max_worker_processes',
            'max_wal_senders', 'max_replication_slots',
            'max_logical_replication_workers', 'max_active_replication_origins'))
        require(capacity == expected_capacity,
                f'PostgreSQL replication capacity must be {expected_capacity} on {node["name"]}, got {capacity}')
    for node in c['databaseNodes']:
        for service in SERVICES:
            db, role = db_name(service), role_name(service)
            roles = psql(c, node, 'postgres',
                         'SELECT count(*) FROM pg_roles WHERE rolname=' + sql_lit(role) +
                         ' AND rolcanlogin AND NOT rolsuper AND NOT rolcreatedb AND NOT rolcreaterole '
                         'AND NOT rolreplication AND NOT rolbypassrls;')
            require(roles == '1', f'Missing least-privilege application role {role} on {node["name"]}')
    telemetry_role = role_name('observability')
    telemetry_db = db_name('observability')
    telemetry_access = (
        'SELECT has_schema_privilege(' + sql_lit(telemetry_role) + ", 'spock', 'USAGE')::int || '|' || "
        'has_table_privilege(' + sql_lit(telemetry_role) + ", 'spock.node', 'SELECT')::int || '|' || "
        'has_table_privilege(' + sql_lit(telemetry_role) + ", 'spock.local_node', 'SELECT')::int || '|' || "
        'has_table_privilege(' + sql_lit(telemetry_role) + ", 'spock.lag_tracker', 'SELECT')::int;"
    )
    for node in c['databaseNodes']:
        grants = psql(c, node, telemetry_db, telemetry_access)
        require(grants == '1|1|1|1',
                f'Observability role lacks least-privilege Spock telemetry access on {node["name"]}')
    wait_for_replication(c)
    verify_schema_mesh(c)
    for node in c['databaseNodes']:
        if database_exists(c, node, db_name('identity')):
            psql(c, node, db_name('identity'),
                 f'GRANT CONNECT ON DATABASE {quote_ident(db_name("identity"))} TO {quote_ident(role_name("education"))};')
            projection_tables = {
                'Users': 'SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace WHERE n.nspname=\'public\' AND c.relname=\'Users\';',
                'UserFeatureRoles': 'SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace WHERE n.nspname=\'public\' AND c.relname=\'UserFeatureRoles\';',
                'FeatureRoles': 'SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace WHERE n.nspname=\'public\' AND c.relname=\'FeatureRoles\';',
            }
            if all(psql(c, node, db_name('identity'), query) == '1' for query in projection_tables.values()):
                psql(c, node, db_name('identity'),
                     f'GRANT SELECT ("Id", "Role") ON public."Users" TO {quote_ident(role_name("education"))}; '
                     f'GRANT SELECT ("UserId", "Code") ON public."UserFeatureRoles" TO {quote_ident(role_name("education"))}; '
                     f'GRANT SELECT ("Code", "Rank", "IsActive") ON public."FeatureRoles" TO {quote_ident(role_name("education"))};')
    print(f'PASS: {len(c["databaseNodes"])} pinned primaries; all {len(SERVICES)} service databases have '
          f'{len(c["databaseNodes"]) - 1} active peer subscriptions and matching schema/history.')


def repair_database_telemetry_mesh(c, retired_nodes=()):
    database = db_name('observability')
    relation = 'public."ClusterDatabaseObservations"'
    expected = {node['name'] for node in c['databaseNodes']}
    existence = {
        node['name']: psql(c, node, database,
                           'SELECT to_regclass(' + sql_lit(relation) + ') IS NOT NULL;') == 't'
        for node in c['databaseNodes']
    }
    if not any(existence.values()):
        # A fresh application database has not run its first observability
        # migration yet. There is no telemetry relation to reconcile.
        return
    require(all(existence.values()),
            'Cluster database telemetry relation exists on only part of the pgEdge mesh')

    retired = sorted(set(retired_nodes))
    if retired:
        retired_sql = ', '.join(sql_lit(name) for name in retired)
        for node in c['databaseNodes']:
            psql(c, node, database,
                 f'DELETE FROM {relation} WHERE "NodeId" IN ({retired_sql});')

    rows_by_node = {}
    for node in c['databaseNodes']:
        raw = psql(c, node, database,
                   'SELECT COALESCE(json_agg("NodeId" ORDER BY "NodeId"), \'[]\'::json)::text '
                   'FROM ' + relation + ';')
        rows_by_node[node['name']] = set(json.loads(raw))
    # A newly added primary is reconciled before its API starts reporting its
    # own row. Compare only rows already present in the mesh; the new reporter
    # will publish its NodeId after the workload rollout.
    observed = set().union(*rows_by_node.values())
    require(observed.issubset(expected),
            'Cluster database telemetry contains a NodeId outside the configured database inventory')
    if all(rows == observed for rows in rows_by_node.values()):
        return

    providers = [node['name'] for node in c['databaseNodes'] if rows_by_node[node['name']] == observed]
    require(providers,
            'No pgEdge primary has a complete ClusterDatabaseObservations row inventory; refusing to guess telemetry data')
    provider = providers[0]
    for subscriber in c['databaseNodes']:
        if rows_by_node[subscriber['name']] == observed:
            continue
        subscription = 'sub_' + '_'.join((provider, subscriber['name'])).replace('-', '_')
        exists = psql(c, subscriber, database,
                      'SELECT count(*) FROM spock.subscription WHERE sub_name=' + sql_lit(subscription) + ';')
        require(exists == '1',
                f'Missing telemetry repair subscription {subscription} on {subscriber["name"]}')
        psql(c, subscriber, database,
             f'SELECT spock.sub_resync_table({sql_lit(subscription)}, {sql_lit(relation)}::regclass, true);',
             timeout=300)
        # Keep resync and wait in separate psql calls so the truncate commits
        # before the asynchronous table-sync worker needs its relation lock.
        psql(c, subscriber, database,
             f'SELECT spock.table_wait_for_sync({sql_lit(subscription)}, {sql_lit(relation)}::regclass);',
             timeout=300)
        raw = psql(c, subscriber, database,
                   'SELECT COALESCE(json_agg("NodeId" ORDER BY "NodeId"), \'[]\'::json)::text '
                   'FROM ' + relation + ';')
        require(set(json.loads(raw)) == observed,
                f'ClusterDatabaseObservations did not converge on {subscriber["name"]}')
        print(f'Resynced ClusterDatabaseObservations from {provider} to {subscriber["name"]}.', flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest='command', required=True)
    p = sub.add_parser('render'); p.add_argument('config'); p.add_argument('output')
    p = sub.add_parser('schema-status'); p.add_argument('config')
    p = sub.add_parser('ensure'); p.add_argument('config'); p.add_argument('credentials')
    p = sub.add_parser('verify'); p.add_argument('config'); p.add_argument('credentials')
    p = sub.add_parser('check'); p.add_argument('config')
    args = parser.parse_args()
    try:
        c = load_config(args.config)
        if args.command == 'render':
            render(c, args.output)
        elif args.command == 'schema-status':
            print(json.dumps(schema_status(c), sort_keys=True))
        elif args.command == 'ensure':
            ensure(c, args.credentials)
        elif args.command == 'verify':
            verify(c, read_credentials(args.credentials))
        else:
            verify(c)
        return 0
    except (ValueError, KeyError, TypeError, OSError, subprocess.SubprocessError) as error:
        print('BLOCKED: ' + (str(error) if isinstance(error, ValueError) else type(error).__name__), file=sys.stderr)
        return 2


if __name__ == '__main__':
    sys.exit(main())
