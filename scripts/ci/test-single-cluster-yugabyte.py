#!/usr/bin/env python3
"""Offline behavior/contract tests for single-cluster DB lifecycle and transfer.

These tests never contact Kubernetes and are not live RF3/failover evidence.
"""
import base64
import copy
import csv
import importlib.util
import json
import os
import subprocess
import threading
from pathlib import Path
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
DIR = ROOT/'infrastructure/k8s/taskforge-yugabyte/cluster'


def load(name, file):
    spec = importlib.util.spec_from_file_location(name, file)
    module = importlib.util.module_from_spec(spec); spec.loader.exec_module(module)
    return module


m = load('single_cluster_yb', DIR/'manage.py')
migration = load('single_cluster_transfer', DIR/'migrate.py')

def load_yugabyte_config():
    config = json.loads((ROOT/'devops/cluster/cluster.example.json').read_text())
    config['database'] = {
        'mode': 'new',
        'release': 'taskforge-yb',
        'prefix': 'taskforge-v2-yb',
        'chartVersion': '2026.1.2',
        'storageClass': 'local-path',
        'masterStorage': '10Gi',
        'tserverStorage': '30Gi',
    }
    with tempfile.NamedTemporaryFile('w', encoding='utf-8', suffix='.json') as fixture:
        json.dump(config, fixture)
        fixture.flush()
        return m.load_config(fixture.name)


class SingleCluster(unittest.TestCase):
    def setUp(self):
        self.c = load_yugabyte_config()
        self.creds = {s: {'password': f'{i+1:064x}', 'salt': f'{i+1:032x}'} for i, s in enumerate(m.SERVICES)}

    def test_one_release_three_distinct_hosts_and_ready_private_sql_service(self):
        v = m.values(self.c)
        self.assertFalse(v['isMultiAz'])
        self.assertEqual(v['replicas'], {'master': 3, 'tserver': 3})
        for component in ('master', 'tserver'):
            anti = v[component]['affinity']['podAntiAffinity']['requiredDuringSchedulingIgnoredDuringExecution'][0]
            self.assertEqual(anti['topologyKey'], 'kubernetes.io/hostname')
            self.assertEqual(anti['labelSelector']['matchLabels'], {'app.kubernetes.io/name': 'yb-'+component, 'release': self.c['database']['release']})
            terms = v[component]['affinity']['nodeAffinity']['requiredDuringSchedulingIgnoredDuringExecution']['nodeSelectorTerms']
            # Kubernetes field selectors accept exactly one value for In; terms are ORed.
            eligible = set()
            for term in terms:
                self.assertEqual(len(term['matchFields']), 1)
                field = term['matchFields'][0]
                self.assertEqual((field['key'], field['operator']), ('metadata.name', 'In'))
                self.assertEqual(len(field['values']), 1)
                eligible.add(field['values'][0])
            self.assertEqual(eligible, m.db_nodes(self.c))
        self.assertFalse(v['useOldPodDisruptionBudget'])  # avoid two matching eviction budgets
        objs = m.resources(self.c)['items']
        service = next(o for o in objs if o['kind'] == 'Service')
        self.assertEqual(service['spec']['type'], 'ClusterIP')
        self.assertEqual(service['spec']['internalTrafficPolicy'], 'Local')
        self.assertFalse(service['spec'].get('publishNotReadyAddresses', False))
        self.assertEqual(service['spec']['ports'][0]['port'], 5433)
        policy = next(o for o in objs if o['kind'] == 'NetworkPolicy')['spec']
        self.assertNotIn('ipBlock', json.dumps(policy))
        source = policy['ingress'][1]['from'][0]
        self.assertEqual(source['namespaceSelector']['matchLabels']['kubernetes.io/metadata.name'], self.c['namespace'])
        self.assertIn({'key': 'taskforge.io/execution-isolated', 'operator': 'DoesNotExist'}, source['podSelector']['matchExpressions'])

    def test_verify_local_endpoint_rejects_wrong_pod_uid_ip_node_or_remote_policy(self):
        c = self.c
        service = copy.deepcopy(next(o for o in m.resources(c)['items'] if o['kind'] == 'Service'))
        service['spec']['clusterIP'] = '10.53.0.50'
        pods = [{'metadata': {'name': m.pod(c, 'tserver', i), 'uid': f'uid-{i}'},
                 'spec': {'nodeName': node}, 'status': {'podIP': f'10.52.0.{i+10}',
                 'conditions': [{'type': 'Ready', 'status': 'True'}]}}
                for i, node in enumerate(sorted(m.db_nodes(c)))]
        endpoints = [{'targetRef': {'kind': 'Pod', 'name': p['metadata']['name'],
                     'uid': p['metadata']['uid'], 'namespace': c['dbNamespace']},
                     'nodeName': p['spec']['nodeName'], 'addresses': [p['status']['podIP']],
                     'conditions': {'ready': True}} for p in pods]
        slices = [{'metadata': {'labels': {'kubernetes.io/service-name': m.SQL_SERVICE}},
                   'ports': [{'port': 5433, 'protocol': 'TCP'}], 'endpoints': endpoints}]
        m.validate_local_sql_endpoints(c, service, slices, pods)
        for field, value in [('nodeName', 'other-node'), ('addresses', ['10.52.0.99'])]:
            bad = copy.deepcopy(slices)
            bad[0]['endpoints'][0][field] = value
            with self.assertRaises(ValueError):
                m.validate_local_sql_endpoints(c, service, bad, pods)
        bad = copy.deepcopy(slices)
        bad[0]['endpoints'][0]['targetRef']['uid'] = 'stale-uid'
        with self.assertRaises(ValueError):
            m.validate_local_sql_endpoints(c, service, bad, pods)
        bad = copy.deepcopy(slices)
        bad[0]['endpoints'].pop()
        with self.assertRaises(ValueError):
            m.validate_local_sql_endpoints(c, service, bad, pods)
        service['spec']['internalTrafficPolicy'] = 'Cluster'
        with self.assertRaises(ValueError):
            m.validate_local_sql_endpoints(c, service, slices, pods)

    def test_extra_compute_nodes_do_not_change_database_layout(self):
        c = copy.deepcopy(self.c)
        c['nodes'].append({'name': 'compute-four', 'roles': {'database': False}})
        self.assertEqual(m.values(c), m.values(self.c))
        c['nodes'][-1]['roles']['database'] = True
        self.assertEqual(m.values(c)['replicas'], {'master': 3, 'tserver': 4})
        self.assertNotEqual(m.values_hash(c), m.values_hash(self.c))

    def test_scram_hba_has_no_tcp_administrator_and_no_csv_quote_regression(self):
        flags = m.values(self.c)['gflags']['tserver']
        self.assertEqual(flags['ysql_enable_auth'], 'true')
        self.assertEqual(list(csv.reader([flags['ysql_hba_conf_csv']], strict=True)), [m.active_hba()])
        self.assertEqual([r for r in m.active_hba() if 'trust' in r], ['local all yugabyte trust'])
        self.assertFalse(any(r.startswith('host all yugabyte') for r in m.active_hba()))
        self.assertEqual(m.active_hba()[-1], 'host all all all reject')
        connections = m.connections(self.c, self.creds)
        self.assertEqual(len(connections), 12)
        self.assertEqual(connections['rating-worker'], m.connections(self.c, self.creds, legacy_pool_limits=True)['solutions-api'])
        self.assertTrue(all('Host=taskforge-ysql.taskforge-v2-db.svc.cluster.local;' in x for x in connections.values()))
        self.assertTrue(all('Username=yugabyte;' not in x for x in connections.values()))

    def test_foreign_namespace_refused_without_writes(self):
        foreign = json.dumps({'metadata': {'labels': {'taskforge.io/use': 'k3s-v2'}, 'annotations': {m.CLUSTER_ANNOTATION: 'another-cluster'}}})
        with patch.object(m, 'kubectl', return_value=foreign) as k:
            with self.assertRaisesRegex(ValueError, 'foreign namespace'):
                m.ensure_namespace(self.c, self.c['dbNamespace'], create=True)
            self.assertEqual(k.call_count, 1)

    def test_direct_db_cli_checks_endpoint_tls_cluster_identity_and_vpn_addresses(self):
        c = copy.deepcopy(self.c)
        context = {'clusters': [{'cluster': {'server': c['apiEndpoint']}}]}
        nodes = {'items': [{'metadata': {'name': n['name'], 'labels': {m.CLUSTER_ANNOTATION: c['clusterId'], 'taskforge.io/db-node': 'true'}},
                            'status': {'addresses': [{'type': 'InternalIP', 'address': n['vpnAddress']}],
                                       'conditions': [{'type': 'Ready', 'status': 'True'}]}} for n in c['nodes']]}
        with tempfile.TemporaryDirectory() as d:
            file = Path(d)/'kubeconfig'; file.touch(mode=0o600); c['kubeconfig'] = str(file)
            with patch.object(m, 'kubectl', side_effect=lambda c, *args: json.dumps(context if args[0] == 'config' else nodes)):
                m.verify_nodes(c)
                nodes['items'][0]['metadata']['labels'][m.CLUSTER_ANNOTATION] = 'foreign'
                with self.assertRaisesRegex(ValueError, 'does not belong'): m.verify_nodes(c)
                nodes['items'][0]['metadata']['labels'][m.CLUSTER_ANNOTATION] = c['clusterId']
                nodes['items'][0]['status']['addresses'][0]['address'] = '127.0.0.1'
                with self.assertRaisesRegex(ValueError, 'InternalIP'): m.verify_nodes(c)
                context['clusters'][0]['cluster']['insecure-skip-tls-verify'] = True
                with self.assertRaisesRegex(ValueError, 'TLS verification'): m.verify_nodes(c)

    def test_bootstrap_refuses_any_existing_database_objects_before_generating_credentials(self):
        existing = json.dumps({'items': [{'kind': 'PersistentVolumeClaim', 'metadata': {'name': 'existing-data'}}]})
        with patch.object(m, 'verify_nodes'), patch.object(m, 'ensure_namespace'), patch.object(m, 'get_state', return_value=None), \
             patch.object(m, 'kubectl', return_value=existing), patch.object(m, 'init_credentials') as init, patch.object(m, 'run') as command:
            with self.assertRaisesRegex(ValueError, 'non-empty namespace'): m.ensure(self.c, '/unused/credentials')
            init.assert_not_called(); command.assert_not_called()

    def test_fresh_bootstrap_pins_four_gib_without_preload(self):
        c = copy.deepcopy(self.c)
        c['database']['mode'] = 'new'
        state = {'data': {}}
        def save(config, data, existing=None):
            state['data'] = dict(data)
        def run(command, **kwargs):
            v = json.loads(Path(command[command.index('--values')+1]).read_text())
            self.assertEqual(v['resource']['tserver']['requests']['memory'], '4Gi')
            self.assertEqual(v['resource']['tserver']['limits']['memory'], '4Gi')
            self.assertNotIn(m.PRELOAD_FLAG, v['gflags']['tserver'])
        with tempfile.TemporaryDirectory() as d:
            creds = Path(d)/'credentials'; creds.touch()
            with patch.object(m, 'verify_nodes'), patch.object(m, 'ensure_namespace'), patch.object(m, 'get_state', side_effect=[None, state]), \
                 patch.object(m, 'kubectl', return_value='{"items":[]}'), patch.object(m, 'save_state', side_effect=save), \
                 patch.object(m, 'read_credentials', return_value=self.creds), patch.object(m.shutil, 'which', return_value='helm'), \
                 patch.object(m, 'run', side_effect=run) as command, patch.object(m, 'verify_cluster', return_value='universe'), \
                 patch.object(m, 'provision'), patch.object(m, 'verify_service'), patch.object(m, 'verify_auth'), \
                 patch.object(m, 'follower_wait_policy'), patch.object(m, 'publish'):
                m.ensure(c, str(creds))
                command.assert_called_once()
        self.assertEqual(state['data']['catalogProfile'], m.MEMORY_PROFILE)
        self.assertEqual(state['data']['phase'], 'ready')
        self.assertEqual(state['data']['valuesHash'], m.values_hash(c, m.MEMORY_PROFILE))

    def test_ordinary_up_does_not_run_helm_or_rotate_credentials(self):
        state = {'data': {'phase': 'ready', 'valuesHash': m.values_hash(self.c)}}
        with patch.object(m, 'verify_nodes'), patch.object(m, 'ensure_namespace'), patch.object(m, 'get_state', return_value=state), \
             patch.object(m, 'read_credentials', return_value=self.creds), patch.object(m, 'verify_cluster'), \
             patch.object(m, 'kubectl'), patch.object(m, 'provision'), patch.object(m, 'verify_service'), \
             patch.object(m, 'verify_auth'), patch.object(m, 'follower_wait_policy') as follower, patch.object(m, 'publish'), patch.object(m, 'run') as command, patch.object(m, 'init_credentials') as init:
            m.ensure(self.c, '/already-provisioned/credentials')
            command.assert_not_called(); init.assert_not_called(); follower.assert_called_once_with(self.c)
            state['data']['valuesHash'] = 'changed'
            with self.assertRaisesRegex(ValueError, 'automatic upgrade is disabled'): m.ensure(self.c, '/already-provisioned/credentials')

    def test_follower_policy_reconciles_every_tserver_without_force_or_restart(self):
        states = {m.pod(self.c, 'tserver', i): ('true' if i < 2 else 'false') for i in range(3)}
        changed = []
        def command(c, *args, **kwargs):
            name = args[3]
            if 'set_flag' in args:
                self.assertEqual(args[-2:], (m.FOLLOWER_WAIT_FLAG, 'false'))
                self.assertNotIn('--force', args)
                self.assertIn('--server_address='+name+'.'+c['database']['prefix']+'-yb-tservers.'+c['dbNamespace']+'.svc.'+c['clusterDomain']+':9100', args)
                states[name] = 'false'; changed.append(name)
                return ''
            self.assertIn('http://127.0.0.1:9000/api/v1/varz', args)
            return json.dumps({'flags':[{'name':m.FOLLOWER_WAIT_FLAG,'value':states[name]}]})
        with patch.object(m, 'kubectl', side_effect=command):
            m.follower_wait_policy(self.c)
            m.follower_wait_policy(self.c)
        self.assertEqual(len(changed), 2)
        self.assertEqual(set(states.values()), {'false'})

    def test_follower_policy_rejects_missing_or_unchanged_flag(self):
        with patch.object(m, 'kubectl', return_value=json.dumps({'flags':[]})):
            with self.assertRaisesRegex(ValueError, 'did not apply'):
                m.follower_wait_policy(self.c)
        with patch.object(m, 'kubectl', return_value=json.dumps({'flags':[{'name':m.FOLLOWER_WAIT_FLAG,'value':'true'}]})):
            with self.assertRaisesRegex(ValueError, 'did not apply'):
                m.follower_wait_policy(self.c)

    def run_auth(self, mode):
        # Exercise the actual in-pod shell and stdin protocol without a cluster.
        flags = '--ysql_enable_auth=true\n--ysql_hba_conf_csv='+','.join(m.active_hba())
        barrier = threading.Barrier(3, timeout=5)
        with tempfile.TemporaryDirectory() as folder:
            stub = Path(folder)/'ysqlsh'
            stub.write_text(r"""#!/bin/sh
set -eu
while [ "$#" -gt 0 ]; do
    case "$1" in
      -U) role=$2 ;;
      -d) db=$2 ;;
    esac
    shift
done
if read -r stolen; then exit 90; fi
echo "$role" >> "$AUDIT"
case "$PGPASSWORD" in
    ''|invalid-*)
        if [ "$MODE" = network ]; then echo "connection refused" >&2; exit 1; fi
        if [ "$MODE" = insecure ]; then exit 0; fi
        echo 'password authentication failed' >&2
        exit 1 ;;
esac
[ "$PGPASSWORD" = "$(cat "$ROOT/$role")" ] || exit 91
if [ "$db" != "taskforge_k3s_${role#tf_}" ]; then
    if [ "$MODE" = cross ]; then exit 0; fi
    echo 'permission denied for database' >&2
    exit 1
fi
echo "$role|$db"
""")
            stub.chmod(0o700)
            for service in m.SERVICES:
                (Path(folder)/m.role_name(service)).write_text(self.creds[service]['password'])
            def execute(c, *args, **kw):
                if 'grep' in args:
                    return flags
                self.assertTrue(all(v['password'] not in str(args) for v in self.creds.values()))
                name = args[args.index('-i')+1]
                barrier.wait()
                result = subprocess.run(args[args.index('--')+1:], input=kw['data'], capture_output=True,
                                        text=True, timeout=10, env=dict(os.environ, MODE=mode, ROOT=folder,
                                        AUDIT=folder+'/'+name, PATH=folder+':'+os.environ['PATH']))
                return result
            with patch.object(m, 'kubectl', side_effect=execute) as calls:
                m.verify_auth(self.c, self.creds)
                self.assertEqual(calls.call_count, 6)
                for i in range(3):
                    self.assertEqual((Path(folder)/m.pod(self.c,'tserver',i)).read_text().splitlines(),
                                     [m.role_name(v) for v in m.SERVICES for _ in range(4)])

    def test_network_failure_is_not_accepted_as_bad_password_proof(self):
        for mode, reason in [('network','Password rejection'), ('insecure','Password rejection'),
                             ('cross', 'Cross-database denial')]:
            with self.subTest(mode=mode), self.assertRaisesRegex(ValueError, reason):
                self.run_auth(mode)

    def test_all_auth_checks_over_three_parallel_stdin_streams(self):
        self.run_auth('ok')

    def test_schema_reads_once_per_db_with_one_worker_per_tserver(self):
        calls = []
        def sql(c, database, query, **kw):
            if database == 'yugabyte':
                return json.dumps([m.db_name(s) for s in m.SERVICES])
            calls.append((database, kw['ordinal']))
            self.assertIn(m.HISTORY_SQL, query)
            return '[{"name":"a"},\n{"name":"b"}]\n["migration"]'
        def classify(service, rows, history, expected, tables):
            self.assertEqual((len(rows), history), (2, ['migration']))
            return 'current'
        with patch.object(m, 'verify_cluster'), patch.object(m, 'sql', side_effect=sql), \
             patch.object(m, 'classify', side_effect=classify):
            self.assertEqual(list(m.schema_status(self.c)), list(m.SERVICES))
        self.assertCountEqual(calls, [(m.db_name(s), i%3) for i,s in enumerate(m.SERVICES)])

    def test_publish_checks_auth_before_creating_secret(self):
        with patch.object(m, 'verify_cluster', return_value='universe'), patch.object(m, 'verify_service'), \
             patch.object(m, 'ensure_namespace'), patch.object(m, 'verify_auth', side_effect=ValueError('bad auth')), patch.object(m, 'kubectl') as k:
            with self.assertRaisesRegex(ValueError, 'bad auth'): m.publish(self.c, self.creds)
            k.assert_not_called()

    def _existing_secret(self, *, legacy=True):
        return {'apiVersion': 'v1', 'kind': 'Secret', 'type': 'Opaque',
                'metadata': {'name': m.SECRET, 'namespace': self.c['namespace'],
                             'resourceVersion': '42', 'uid': 'existing-secret-uid',
                             'annotations': {m.CLUSTER_ANNOTATION: self.c['clusterId'],
                                             m.UNIVERSE_ANNOTATION: 'universe', 'other': 'keep'}},
                'data': m.connection_payload(self.c, self.creds, legacy_pool_limits=legacy)}

    def test_pool_increase_is_limited_to_request_path_apis(self):
        before = m.connections(self.c, self.creds, legacy_pool_limits=True)
        after = m.connections(self.c, self.creds)
        core = {s+'-api' for s in ('identity', 'education', 'tasks', 'solutions', 'execution')}
        self.assertEqual(set(before), set(after))
        self.assertEqual({k for k in before if before[k] != after[k]}, core)
        for k in core:
            self.assertTrue(before[k].endswith(';Maximum Pool Size=4'))
            self.assertEqual(after[k], before[k].removesuffix('4')+'8')
        self.assertTrue(all(after[k].endswith(';Maximum Pool Size=4') for k in after.keys()-core))

    def test_publish_updates_exact_legacy_pool_secret_without_credential_rotation(self):
        old = self._existing_secret()
        with patch.object(m, 'verify_cluster', return_value='universe'), patch.object(m, 'verify_service'), \
             patch.object(m, 'ensure_namespace'), patch.object(m, 'verify_auth') as auth, \
             patch.object(m, 'kubectl', side_effect=[json.dumps(old), 'replaced']) as k:
            m.publish(self.c, self.creds)
            auth.assert_called_once_with(self.c, self.creds)
            self.assertEqual(k.call_count, 2)
            self.assertEqual(k.call_args.args[1:], ('replace', '-f', '-'))
            updated = json.loads(k.call_args.kwargs['data'])
            self.assertEqual(updated['metadata'], old['metadata'])
            self.assertEqual(updated['data'], m.connection_payload(self.c, self.creds))
            self.assertEqual({key for key in old['data'] if updated['data'][key] != old['data'][key]},
                             {s+'-api' for s in ('identity', 'education', 'tasks', 'solutions', 'execution')})

    def test_publish_pool_update_is_idempotent_and_initial_creation_uses_new_limits(self):
        with patch.object(m, 'verify_cluster', return_value='universe'), patch.object(m, 'verify_service'), \
             patch.object(m, 'ensure_namespace'), patch.object(m, 'verify_auth'), \
             patch.object(m, 'kubectl', return_value=json.dumps(self._existing_secret(legacy=False))) as k:
            m.publish(self.c, self.creds)
            self.assertEqual(k.call_count, 1)
        with patch.object(m, 'verify_cluster', return_value='universe'), patch.object(m, 'verify_service'), \
             patch.object(m, 'ensure_namespace'), patch.object(m, 'verify_auth'), \
             patch.object(m, 'kubectl', side_effect=['', 'created']) as k:
            m.publish(self.c, self.creds)
            self.assertEqual(k.call_args.args[1:], ('create', '-f', '-'))
            self.assertEqual(json.loads(k.call_args.kwargs['data'])['data'], m.connection_payload(self.c, self.creds))

    def test_publish_refuses_any_non_pool_secret_change(self):
        old = self._existing_secret()
        variants = []
        for field in ('Host=', 'Password=', 'Username=', 'Database=', 'Timeout=60'):
            changed = copy.deepcopy(old)
            value = base64.b64decode(changed['data']['identity-api']).decode()
            changed['data']['identity-api'] = base64.b64encode(value.replace(field, field+'unexpected', 1).encode()).decode()
            variants.append(changed)
        changed = copy.deepcopy(old); changed['data']['unknown'] = 'eA=='; variants.append(changed)
        changed = copy.deepcopy(old); changed['metadata']['annotations'][m.UNIVERSE_ANNOTATION] = 'foreign'; variants.append(changed)
        changed = copy.deepcopy(old); changed['immutable'] = True; variants.append(changed)
        changed = copy.deepcopy(old); del changed['metadata']['resourceVersion']; variants.append(changed)
        for changed in variants:
            with self.subTest(case=variants.index(changed)), \
                 patch.object(m, 'verify_cluster', return_value='universe'), patch.object(m, 'verify_service'), \
                 patch.object(m, 'ensure_namespace'), patch.object(m, 'verify_auth'), \
                 patch.object(m, 'kubectl', return_value=json.dumps(changed)) as k:
                with self.assertRaisesRegex(ValueError, 'Existing database secret'):
                    m.publish(self.c, self.creds)
                self.assertEqual(k.call_count, 1)

    def test_publish_does_not_retry_or_replace_on_resource_version_conflict(self):
        with patch.object(m, 'verify_cluster', return_value='universe'), patch.object(m, 'verify_service'), \
             patch.object(m, 'ensure_namespace'), patch.object(m, 'verify_auth'), \
             patch.object(m, 'kubectl', side_effect=[json.dumps(self._existing_secret()), ValueError('conflict')]) as k:
            with self.assertRaisesRegex(ValueError, 'conflict'):
                m.publish(self.c, self.creds)
            self.assertEqual(k.call_count, 2)

    def test_ysql_password_is_stdin_only_and_queries_do_not_use_shell_substitution(self):
        with patch.object(m, 'kubectl', return_value='ok') as k:
            m.sql(self.c, 'taskforge_k3s_identity', 'SELECT 1;', service='identity', password=self.creds['identity']['password'])
            self.assertNotIn(self.creds['identity']['password'], str(k.call_args.args))
            self.assertEqual(k.call_args.kwargs['data'], self.creds['identity']['password']+'\nSELECT 1;\n')
            m.sql(self.c, 'yugabyte', 'SELECT version();')
            self.assertNotIn('SELECT version()', str(k.call_args.args))

    def test_wrong_universe_and_incomplete_restore_block_startup(self):
        state = {'data': {'valuesHash': m.values_hash(self.c), 'restoreState': 'in-progress'}}
        with patch.object(m, 'verify_nodes'), patch.object(m, 'ensure_namespace'), patch.object(m, 'get_state', return_value=state), patch.object(m, 'kubectl') as k:
            with self.assertRaisesRegex(ValueError, 'restore is incomplete'): m.verify_cluster(self.c)
            k.assert_not_called()


class Transfer(unittest.TestCase):
    def backup(self, directory):
        manifest = {'format': 'taskforge-ysql-transfer-v1', 'writersStoppedByOperator': True,
                    'sourceUniverseUuid': '469e8189-35c0-42e5-b819-c0bc62777061', 'sourceVersion': 'same-version', 'services': {}}
        for s in m.SERVICES:
            file = Path(directory)/(s+'.sql')
            file.write_text('SELECT 1;\n'); file.chmod(0o600)
            manifest['services'][s] = {'database': m.db_name(s), 'role': m.role_name(s), 'file': file.name,
                                      'sha256': migration.hash_file(file), 'bytes': file.stat().st_size, 'relations': [], 'rowCounts': {}}
        migration.save_private(Path(directory)/'manifest.json', manifest)
        return manifest

    def test_manifest_rejects_modified_file_incomplete_export_and_public_permissions(self):
        with tempfile.TemporaryDirectory() as d:
            self.backup(d)
            migration.load_backup(d)
            file = Path(d)/'tasks.sql'; file.write_text('modified')
            with self.assertRaisesRegex(ValueError, 'checksum mismatch'): migration.load_backup(d)
            file.write_text('SELECT 1;\n'); file.chmod(0o644)
            with self.assertRaisesRegex(ValueError, 'mode 0600'): migration.load_backup(d)
            file.chmod(0o600)
            (Path(d)/'INCOMPLETE.json').write_text('{}')
            with self.assertRaisesRegex(ValueError, 'incomplete'): migration.load_backup(d)

    def test_export_requires_stopped_writers_before_any_cluster_access(self):
        with patch.object(migration, 'load_legacy') as load_source:
            with self.assertRaisesRegex(ValueError, 'writers-stopped'):
                migration.export('topology', 'site-b', 'kubeconfig', 'credentials', 'out', 'yes')
            load_source.assert_not_called()

    def test_restore_refuses_same_universe_and_target_clients_before_writes(self):
        c = load_yugabyte_config()
        with tempfile.TemporaryDirectory() as d:
            manifest = self.backup(d)
            with patch.object(migration, 'read_credentials', return_value={}), \
                 patch.object(migration.target, 'verify_cluster', return_value=manifest['sourceUniverseUuid']), \
                 patch.object(migration.target, 'ensure_namespace'), \
                 patch.object(migration.target, 'save_state') as write:
                with self.assertRaisesRegex(ValueError, 'must be different'):
                    migration.restore(c, 'credentials', d, 'empty-target-writers-stopped')
                write.assert_not_called()
            with patch.object(migration, 'read_credentials', return_value={}), \
                 patch.object(migration.target, 'verify_cluster', return_value='target-universe'), \
                 patch.object(migration.target, 'ensure_namespace'), \
                 patch.object(migration.target, 'verify_auth'), \
                 patch.object(migration.target, 'kubectl', return_value=json.dumps({'items': [{'metadata': {'name': 'api-running'}}]})), \
                 patch.object(migration.target, 'save_state') as write:
                with self.assertRaisesRegex(ValueError, 'must contain no pods'):
                    migration.restore(c, 'credentials', d, 'empty-target-writers-stopped')
                write.assert_not_called()

    def test_restore_refuses_partial_import_instead_of_resetting_database(self):
        c = load_yugabyte_config()
        with tempfile.TemporaryDirectory() as d:
            self.backup(d)
            with patch.object(migration, 'read_credentials', return_value={}), \
                 patch.object(migration.target, 'verify_cluster', return_value='target-universe'), \
                 patch.object(migration.target, 'ensure_namespace'), \
                 patch.object(migration.target, 'verify_auth'), \
                 patch.object(migration.target, 'kubectl', return_value='{"items":[]}'), \
                 patch.object(migration.target, 'get_state', return_value={'data': {'restoreState': 'in-progress'}}), \
                 patch.object(migration.target, 'save_state') as write, patch.object(migration.subprocess, 'Popen') as process:
                with self.assertRaisesRegex(ValueError, 'already started'):
                    migration.restore(c, 'credentials', d, 'empty-target-writers-stopped')
                write.assert_not_called(); process.assert_not_called()


if __name__ == '__main__':
    unittest.main(verbosity=2)
