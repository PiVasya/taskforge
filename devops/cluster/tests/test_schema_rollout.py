"""Exercise the transition/fence/backup code on disposable fixtures, not a live RF3 cluster."""
import copy
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

from test_deploy import RolloutKube, example, example_yugabyte, tf, config
import maintenance
import backup
import schema_transition as schema
from ysql_security import role_name, db_name


class SchemaTransitionTests(unittest.TestCase):
    def setUp(self):
        self.tables = schema.target_tables()['solutions']
        self.history = schema.catalog()['solutions']
        self.rows = [{'name': t, 'kind': 'r', 'owner': role_name('solutions'), 'attached': None}
                     for t in self.tables + [schema.HISTORY]]
        self.retired = {'name': schema.QUOTA_TABLE, 'kind': 'r', 'owner': role_name('solutions'), 'attached': None}

    def classify(self, rows, history):
        return schema.classify('solutions', rows, history, self.history, self.tables)

    def test_exact_contract_preceding_and_final_schema(self):
        schema.validate_contract_source()
        self.assertEqual(self.history[-1], schema.QUOTA_MIGRATION)
        self.assertEqual(self.classify(self.rows + [self.retired], self.history[:-1]), 'deferred')
        self.assertEqual(self.classify(self.rows, self.history), 'current')
        self.assertEqual(self.classify([], []), 'empty')
        self.assertEqual(schema.effective_tables('solutions', self.rows + [self.retired], self.history[:-1],
                                                 self.history, self.tables), set(self.tables) | {schema.QUOTA_TABLE})

    def test_unknown_tables_wrong_owners_history_and_missing_relations_fail_closed(self):
        before = self.rows + [self.retired]
        for rows, ids in ((before + [dict(self.retired, name='ForeignTable')], self.history[:-1]),
                          (self.rows + [dict(self.retired, owner='yugabyte')], self.history[:-1]),
                          (before, self.history), (before, self.history[:-2]),
                          (self.rows, self.history[:-1]), (self.rows[1:], self.history)):
            with self.subTest(rows=len(rows), ids=len(ids)), self.assertRaises(ValueError):
                self.classify(rows, ids)

    def test_exact_retired_columns_are_required(self):
        rows = [dict(name=name, type=kind, length=length, nullable='NO') for name, kind, length in (
            ('Id', 'uuid', None), ('UserId', 'uuid', None), ('BucketType', 'character varying', 40),
            ('Tokens', 'integer', None), ('CreatedAtUtc', 'timestamp with time zone', None),
            ('UpdatedAtUtc', 'timestamp with time zone', None), ('LastRefillAtUtc', 'timestamp with time zone', None))]
        schema.verify_retired_shape(lambda _: json.dumps(rows))
        rows[3]['type'] = 'bigint'
        with self.assertRaisesRegex(ValueError, 'columns'):
            schema.verify_retired_shape(lambda _: json.dumps(rows))


class FenceKube(RolloutKube):
    """Minimal API-server behavior: resource identities, merge patches and fencing."""
    def remember(self, value):
        super().remember(value)
        key = (value['kind'].lower(), value['metadata']['name'], value['metadata'].get('namespace'))
        obj = self.objects[key]
        obj['metadata'].setdefault('uid', 'uid-'+value['metadata']['name'])
        obj['metadata'].setdefault('resourceVersion', '1')

    def get(self, kind, name=None, namespace=None):
        if name is None and kind in ('deployments,daemonsets,statefulsets', 'cronjobs,horizontalpodautoscalers', 'pods', 'replicasets'):
            kinds = {v.removesuffix('s') for v in kind.split(',')}
            # Plural of deployment, daemonset, statefulset, job, pod, replicaset.
            return {'items': [copy.deepcopy(v) for (k, n, ns), v in self.objects.items() if k in kinds and ns == namespace]}
        return super().get(kind, name, namespace)

    def run(self, *args, **kw):
        if args[:2] == ('replace', '-f'):
            self.remember(kw['data'])
        if 'patch' in args:
            kind, name = args[args.index('patch')+1].split('/')
            obj = self.objects[(kind, name, self.c['namespace'])]
            self.assert_resource_version(obj, kw['data'])
            spec = kw['data']['spec']
            if 'replicas' in spec: obj['spec']['replicas'] = spec['replicas']
            if 'template' in spec:
                selector = obj['spec']['template']['spec'].setdefault('nodeSelector', {})
                for key, value in spec['template']['spec']['nodeSelector'].items():
                    if value is None: selector.pop(key, None)
                    else: selector[key] = value
            self.events.append(('patch', kind, name))
        if 'delete' in args:
            kind, name = args[args.index('delete')+1].split('/')
            self.objects.pop((kind.lower(), name, self.c['namespace']), None)
        return super().run(*args, **kw)

    @staticmethod
    def assert_resource_version(obj, data):
        if obj['metadata']['resourceVersion'] != data['metadata']['resourceVersion']:
            raise ValueError('conflict')


class MaintenanceTests(unittest.TestCase):
    def setUp(self):
        self.c = example_yugabyte()
        self.k = FenceKube(self.c)
        self.release = {'releaseId': 'fixture', 'images': {}}
        self.schema = {s: 'current' for s in tf.SERVICES}
        self.schema['solutions'] = 'deferred'
        for name, kind in [('redis','Deployment'), ('rabbitmq','Deployment'), ('seaweedfs','Deployment'),
                           ('local-gateway','DaemonSet'), ('solutions-api','DaemonSet'), ('tasks-api','DaemonSet'), ('rating-worker','Deployment')]:
            obj = {'kind': kind, 'metadata': {'name': name, 'namespace': self.c['namespace'],
                       'annotations': {config.CLUSTER_LABEL: self.c['clusterId']}},
                   'spec': {'template': {'metadata': {}, 'spec': {'containers': [{'name': name, 'image': 'fixture'}]}}}}
            if kind == 'Deployment': obj['spec']['replicas'] = 1
            self.k.remember(obj)

    def pause(self):
        return maintenance.pause(self.c, self.k, self.release, self.schema, ack='drained')

    def test_pause_resume_preserves_infrastructure_and_closes_gateway_first(self):
        infra = self.k.get('deployment', 'rabbitmq', self.c['namespace'])
        record = self.pause()
        self.assertEqual(record['phase'], 'paused')
        self.assertEqual(self.k.get('deployment', 'rabbitmq', self.c['namespace']), infra)
        self.assertEqual(self.k.get('deployment', 'rating-worker', self.c['namespace'])['spec']['replicas'], 0)
        self.assertEqual(next(e for e in self.k.events if e[0] == 'patch')[2], 'local-gateway')
        maintenance.assert_fenced(self.c, self.k, record)
        maintenance.resume(self.c, self.k, self.release, self.schema)
        self.assertEqual(self.k.get('deployment', 'rating-worker', self.c['namespace'])['spec']['replicas'], 1)
        self.assertIsNone(self.k.get('configmap', maintenance.NAME, self.c['namespace']))
        self.assertEqual(self.k.get('deployment', 'rabbitmq', self.c['namespace']), infra)

    def test_all_vpn_gateways_are_fenced_before_apis_and_restored_last(self):
        key = ('daemonset','local-gateway',self.c['namespace'])
        old = self.k.objects.pop(key)
        names = set()
        for node in self.c['nodes']:
            edge = copy.deepcopy(old)
            name = 'local-gateway--'+node['name']
            names.add(name)
            edge['metadata'].update(name=name, uid='uid-'+name)
            self.k.remember(edge)
        record = self.pause()
        self.assertEqual({e[2] for e in self.k.events if e[0] == 'patch'} & names, names)
        self.assertEqual({e[2] for e in self.k.events if e[0] == 'patch'} , set(record['paused']))
        self.assertEqual({e[2] for e in [e for e in self.k.events if e[0] == 'patch'][:3]}, names)
        self.k.events.clear()
        maintenance.resume(self.c, self.k, self.release, self.schema)
        self.assertEqual({e[2] for e in [e for e in self.k.events if e[0] == 'patch'][-3:]}, names)

    def test_active_job_blocks_before_any_mutations(self):
        self.k.remember({'kind': 'Job', 'metadata': {'name': 'active', 'namespace': self.c['namespace']}, 'status': {'active': 1}})
        with self.assertRaisesRegex(ValueError, 'Active'):
            self.pause()
        self.assertFalse(self.k.events)

    def test_unknown_writer_and_controller_change_block_fence(self):
        record = self.pause()
        self.k.remember({'kind': 'Pod', 'metadata': {'name': 'unknown', 'namespace': self.c['namespace']}, 'status': {'phase': 'Running'}})
        with self.assertRaisesRegex(ValueError, 'Pod still running'):
            maintenance.assert_fenced(self.c, self.k, record)
        self.k.objects.pop(('pod','unknown',self.c['namespace']))
        self.k.objects[('deployment','rating-worker',self.c['namespace'])]['spec']['replicas'] = 1
        with self.assertRaisesRegex(ValueError, 'not paused'):
            maintenance.assert_fenced(self.c, self.k, record)

    def test_broker_must_be_drained_across_vhosts(self):
        replies = [json.dumps([{'name':'/'}]), json.dumps([{'name':'q','messages':1,'messages_ready':1,'messages_unacknowledged':0}])]
        with patch.object(self.k, 'run', side_effect=replies), self.assertRaisesRegex(ValueError, 'undrained'):
            backup.require_empty_broker(self.c, self.k)
        replies[1] = json.dumps([{'name':'q','messages':0,'messages_ready':0,'messages_unacknowledged':0}])
        with patch.object(self.k, 'run', side_effect=replies):
            backup.require_empty_broker(self.c, self.k)


class RolloutContractTests(unittest.TestCase):
    setUp = MaintenanceTests.setUp
    pause = MaintenanceTests.pause
    # The real orchestration, with a memory API and mocked external database/
    # backup I/O. Tests exercise actual decisions and job creation order.
    def test_up_defers_drop_and_finalize_requires_compatible_release(self):
        self.exercise_rollout(accept_test_data_loss=False)

    def test_test_cluster_rollout_without_backup_keeps_schema_and_writer_fences(self):
        self.exercise_rollout(accept_test_data_loss=True)

    def test_retry_cannot_switch_backup_policy(self):
        test_identity = {'backupMode': 'test-no-backup', 'backupSha256': None}
        verified_identity = {'backupMode': 'verified', 'backupSha256': 'fixture-hash'}
        tf.require_same_backup(test_identity, test_identity)
        tf.require_same_backup({'backupSha256': 'fixture-hash'}, verified_identity)
        for old, new in ((test_identity, verified_identity), (verified_identity, test_identity), ({}, test_identity)):
            with self.assertRaisesRegex(ValueError, 'same backup policy'):
                tf.require_same_backup(old, new)

    def exercise_rollout(self, *, accept_test_data_loss):
        c, kube = self.c, self.k
        c['sqlImages'] = {name: name+'@sha256:'+'b'*64 for name in ('postgres','mysql')}
        self.schema['minecraft'] = 'empty'
        self.release = {'images': {'solutions-api': 'ghcr.io/test/solutions-api:'+'a'*40}}
        self.release['releaseId'] = tf.release_id(self.release['images'])
        new = {'solutions-api': 'ghcr.io/test/solutions-api:'+'b'*40}
        ns = c['namespace']
        for name in (ns,c['dbNamespace']):
            kube.remember(tf.namespace(c,name))
        def configmap(name, namespace, data):
            kube.remember({'kind':'ConfigMap','metadata':{'name':name,'namespace':namespace,
                           'annotations':{config.CLUSTER_LABEL:c['clusterId']}},'data':data})
        configmap(tf.database_state_name(c),c['dbNamespace'],{'phase':'ready','universeUuid':'fixture'})
        configmap('taskforge-release',ns,{'release.json':json.dumps(self.release)})
        # This fixture starts after file storage cutover; schema rollout is independent.
        file_config = {'kind':'ConfigMap','metadata':{'name':'taskforge-app-config','namespace':ns},
                       'data':{'S3__Bucket':'taskforge-v2-files'}}
        for n in tf.storage.nodes(c):
            kube.remember({'kind':'PersistentVolumeClaim','metadata':{'name':tf.storage.store_name(c,n)+'-data',
                          'namespace':ns,'annotations':{config.CLUSTER_LABEL:c['clusterId']}}})
        configmap(tf.storage.MARKER,ns,{'layout.json':json.dumps({'version':1,'bucket':'taskforge-v2-files',
                     'stores':tf.storage.pvc_ids(c,kube)})})
        desired = copy.deepcopy(maintenance.live_controllers(c,kube))
        for name, value in desired.items():
            if name not in maintenance.infrastructure(c):
                value['spec']['template']['spec']['containers'][0]['image'] = new['solutions-api']
                value['spec']['template']['metadata']['labels'] = {'taskforge.io/release':tf.release_id(new)}
        jobs = [{'kind':'Job','metadata':{'name':service+'-migration','namespace':ns,
                         'labels':{'app':service+'-api'},'annotations':{config.CLUSTER_LABEL:c['clusterId']}}}
                for service in tf.SERVICES if service != 'minecraft']
        def render(_, __, folder):
            stages = ([file_config]+[v for name,v in desired.items() if name in maintenance.infrastructure(c)], jobs,
                      [v for name,v in desired.items() if name not in maintenance.infrastructure(c) and name != 'local-gateway'],
                      [desired['local-gateway']])
            for name, rows in zip(tf.STAGES,stages):
                (folder/name).write_text('\n---\n'.join(json.dumps(v) for v in rows))
        with tempfile.TemporaryDirectory() as directory:
            state = Path(directory); cfg=state/'cluster.json'; images=state/'images.json'
            images.write_text(json.dumps(new)); cfg.write_text(json.dumps(c))
            if not accept_test_data_loss:
                backup.transfer.save_private(state/'manifest.json',{'fixture':True})
            options = {'accept_test_data_loss': True} if accept_test_data_loss else {'backup_path': state}
            with patch.object(tf,'Kube',return_value=kube), patch.object(tf,'render',side_effect=render), \
                 patch.object(tf,'guard'), patch.object(tf,'live_api_access'), patch.object(tf,'check_pull_secret'), \
                 patch.object(tf,'reconcile_labels'), patch.object(tf,'ensure_secrets'), patch.object(tf.subprocess,'run'), \
                 patch.object(tf.shutil,'which',return_value='/fixture'), patch.object(tf,'read_schema',return_value=self.schema), \
                 patch.object(backup,'verified') as verify_backup, patch.object(backup,'check_fence') as check_fence, \
                 patch.object(backup,'no_database_sessions'), patch.object(backup,'require_empty_broker'), \
                 patch.object(backup.target,'verify_cluster',return_value='fixture'):
                with self.assertRaisesRegex(ValueError, 'Destructive schema contract pending'):
                    tf.up(c,cfg,state,images)
                self.assertFalse(kube.events)
                self.pause()
                with self.assertRaisesRegex(ValueError, 'Active maintenance requires'):
                    tf.up(c,cfg,state,images)
                with self.assertRaisesRegex(ValueError, 'Deploy the compatible application release first'):
                    tf.schema_finalize(c,cfg,state,images,**options)
                tf.up(c,cfg,state,images,**options)
                check_fence.assert_called_once()
                self.assertFalse(any(e[:2]==('create','Job') for e in kube.events))
                self.assertIsNone(kube.get('configmap',maintenance.NAME,ns))
                compatible = tf.release_record(c,kube)
                self.assertEqual(compatible['schemaContractsPending'],{'solutions':schema.QUOTA_MIGRATION})
                self.assertEqual(compatible['images'],new)
                maintenance.pause(c,kube,compatible,self.schema,ack='drained')
                final = dict(self.schema,solutions='current')
                with patch.object(tf,'read_schema',side_effect=[self.schema,final]):
                    tf.schema_finalize(c,cfg,state,images,**options)
                self.assertEqual(verify_backup.call_count, 0 if accept_test_data_loss else 2)
                self.assertEqual([e for e in kube.events if e[:2]==('create','Job')],[('create','Job','solutions-migration')])
                self.assertEqual(tf.release_record(c,kube)['schemaContractsPending'],{})
                _, record = maintenance.read(c,kube)
                self.assertEqual(record['phase'],'contract-complete')
                maintenance.resume(c,kube,tf.release_record(c,kube),final)
                self.assertIsNone(kube.get('configmap',maintenance.NAME,ns))


class BackupTests(unittest.TestCase):
    def test_checksum_window_and_restore_proof_are_mandatory(self):
        with tempfile.TemporaryDirectory() as directory:
            folder = Path(directory)
            c = example(); services = {}
            state = {s:'current' for s in tf.SERVICES}; state['solutions'] = 'deferred'
            record = {'nonce':'n'*32, 'release': {'releaseId':'fixture'}, 'schema':state}
            backup.transfer.save_private(folder/'cluster-config.json', c)
            for s in tf.SERVICES:
                file = folder/(s+'.sql'); file.touch(mode=0o600); file.write_text('fixture')
                services[s] = {'database':db_name(s),'role':role_name(s),'file':file.name,'sha256':backup.transfer.hash_file(file),
                               'bytes':file.stat().st_size,'relations':[],'rowCounts':{},'migrationHistory':[]}
            manifest = {'format':'taskforge-ysql-transfer-v1','sourceKind':'single-cluster','sourceClusterId':c['clusterId'],
                        'sourceUniverseUuid':'fixture-universe','sourceVersion':'fixture-version','maintenanceId':record['nonce'],
                        'release':record['release'],'schemaStatus':state,'writersStoppedByOperator':True,'services':services,
                        'configSha256':backup.transfer.hash_file(folder/'cluster-config.json')}
            backup.transfer.save_private(folder/'manifest.json',manifest)
            with self.assertRaises(FileNotFoundError):
                backup.verified(c, folder, record, 'fixture-universe')
            proof = {'format':'taskforge-ysql-rehearsal-v1','manifestSha256':backup.transfer.hash_file(folder/'manifest.json'),
                     'sourceVersion':manifest['sourceVersion'],'services':sorted(tf.SERVICES),'rehearsalContainerId':'a'*64}
            backup.transfer.save_private(folder/backup.PROOF,proof)
            self.assertEqual(backup.verified(c,folder,record,'fixture-universe'), manifest)
            with self.assertRaisesRegex(ValueError, 'different maintenance'):
                backup.verified(c,folder,dict(record,nonce='other'),'fixture-universe')
            (folder/'solutions.sql').write_text('tampered')
            with self.assertRaisesRegex(ValueError, 'checksum mismatch'):
                backup.verified(c,folder,record,'fixture-universe')


if __name__ == '__main__':
    unittest.main()
