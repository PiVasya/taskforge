"""Operator recovery, parallel apply and timing tests with no real cluster."""
from contextlib import redirect_stderr, redirect_stdout
import io
import sys
import threading
import unittest
from unittest.mock import patch

from test_deploy import config, example, example_yugabyte, tf
from test_schema_rollout import FenceKube
import maintenance
import database_catalog as dc
from deploy_progress import step
from rollout_watch import RolloutWatch, wait_recovery


class RolloutTests(unittest.TestCase):
    def setUp(self):
        self.c = example_yugabyte()
        self.k = FenceKube(self.c)
        self.w = RolloutWatch(self.c, self.k)
        self.ns = self.c['namespace']
        self.db = self.c['dbNamespace']
        self.prefix = self.c['database']['prefix']+'-yb-tserver-'
        for i, node in enumerate(self.c['nodes']):
            self.k.remember({'kind': 'Pod', 'metadata': {'namespace': self.db, 'name': self.prefix+str(i)},
                'spec': {'nodeName': node['name']}, 'status': {'conditions': [{'type': 'Ready', 'status': 'True'}],
                'containerStatuses': [{'name': 'yb-tserver', 'ready': True, 'restartCount': 11,
                'lastState': {'terminated': {'reason': 'OOMKilled', 'exitCode': 137}}}]}})
        self.pod = self.k.objects['pod', self.prefix+'2', self.db]

    def test_old_oom_allowed_new_oom_cancels_waiters(self):
        self.w.start_wave(['tasks-api'])
        self.w.check()
        self.pod['status']['containerStatuses'][0]['restartCount'] += 1
        with self.assertRaisesRegex(ValueError, 'tserver-2@.*OOMKilled/137'):
            self.w.heartbeat()
        self.assertTrue(self.w.stop.is_set())
        k = tf.Kube(self.c)
        k.monitor = self.w
        with self.assertRaisesRegex(ValueError, 'Stopped waiting'):
            k.rollout([sys.executable, '-c', 'import time; time.sleep(120)'], 125)

    def test_missing_and_unready_tservers_block_start(self):
        self.pod['status']['conditions'][0]['status'] = 'False'
        with self.assertRaisesRegex(ValueError, 'ready=False'):
            self.w.check()
        del self.k.objects['pod', self.prefix+'2', self.db]
        with self.assertRaisesRegex(ValueError, 'missing'):
            self.w.check()

    def test_recovery_requires_two_identical_snapshots(self):
        def bounce(delay):
            if sleep.call_count == 1:
                self.pod['status']['containerStatuses'][0]['restartCount'] += 1
        with patch('rollout_watch.time.sleep', side_effect=bounce) as sleep:
            wait_recovery(self.c, self.k)
            self.assertEqual(sleep.call_count, 2)
        self.pod['status']['conditions'][0]['status'] = 'False'
        with self.assertRaisesRegex(ValueError, 'remain isolated'):
            wait_recovery(self.c, self.k, timeout=0)

    def test_timings_do_not_corrupt_stdout_or_log_exception_arguments(self):
        err, out = io.StringIO(), io.StringIO()
        with redirect_stderr(err), redirect_stdout(out):
            with step('prepare'):
                print('{}')
            with self.assertRaises(ValueError), step('failed stage'):
                raise ValueError('sensitive details')
        self.assertEqual(out.getvalue(), '{}\n')
        self.assertRegex(err.getvalue(), r'OK prepare \(\d+\.\d+s\)')
        self.assertIn('FAILED failed stage', err.getvalue())
        self.assertNotIn('sensitive details', err.getvalue())

    def test_three_parallel_apply_groups_and_pod_durations(self):
        self.k.monitor = self.w
        self.k.remember({'kind':'Pod','metadata':{'name':'tasks-api-a','namespace':self.ns,
            'labels':{'taskforge.io/workload':'tasks-api'},'creationTimestamp':'2026-01-01T00:00:00Z'},
            'spec':{'nodeName':'test-node'}, 'status':{'conditions':[
                {'type':'Ready','status':'True','lastTransitionTime':'2026-01-01T00:00:07Z'}]}})
        barrier = threading.Barrier(3, timeout=3)
        original = self.k.apply
        def apply(value):
            barrier.wait()
            original(value)
        values = [{'kind':'DaemonSet', 'metadata':{'namespace':self.ns,'name':name},
                   'spec':{}} for name in ('tasks-api','solutions-api','front')]
        err = io.StringIO()
        with patch.object(self.k, 'apply', side_effect=apply), patch('rollout_watch.time.time', return_value=1767225600), redirect_stderr(err):
            tf.apply_application(self.c, self.k, values)
        self.assertIn('test-node / tasks-api=7.0s', err.getvalue())

    def test_no_next_wave_after_db_restart(self):
        self.k.monitor = self.w
        original = self.k.apply
        def apply(value):
            original(value)
            self.pod['status']['containerStatuses'][0]['restartCount'] += 1
        values = [{'kind':'DaemonSet','metadata':{'namespace':self.ns,'name':name},'spec':{}}
                  for name in ('solutions-api','tasks-api','local-gateway')]
        with patch.object(self.k, 'apply', side_effect=apply), self.assertRaisesRegex(ValueError, 'OOMKilled'):
            tf.apply_application(self.c, self.k, values)
        self.assertFalse(any(event[-1]=='local-gateway' for event in self.k.events))

    def test_isolate_without_sql_and_require_verified_schema_before_resume(self):
        release = {'images': {}, 'releaseId':'test'}
        annotations = {config.CLUSTER_LABEL: self.c['clusterId']}
        self.k.remember({'kind':'ConfigMap','metadata':{'name':tf.database_state_name(self.c),
            'namespace':self.db,'annotations':annotations},'data':{'phase':'ready','universeUuid':'pinned'}})
        for name in ['rabbitmq','redis','seaweedfs','tasks-api','solutions-api','local-gateway']:
            kind = 'DaemonSet' if name.endswith(('-api','gateway')) else 'Deployment'
            self.k.remember({'kind':kind,'metadata':{'namespace':self.ns,'name':name,'annotations':annotations},
                             'spec':{'template':{'spec':{}}}})
        def action(name, ack=None):
            tf.handle_maintenance(self.c, None, self.k, name, ack)
        with patch.object(tf,'release_record',return_value=release), patch.object(tf,'read_schema') as schema:
            with self.assertRaisesRegex(ValueError,'ack'):
                action('isolate')
            action('isolate','drained')
            schema.assert_not_called()
            record = maintenance.read(self.c, self.k)[1]
            self.assertEqual(record['isolationUniverse'], 'pinned')
            maintenance.assert_fenced(self.c, self.k, record)
            with patch.object(dc,'verify_recovery',side_effect=ValueError('wrong profile')):
                with self.assertRaisesRegex(ValueError,'wrong profile'):
                    action('resume')
                schema.assert_not_called()
            with patch.object(dc,'verify_recovery'):
                schema.return_value = {'tasks':'deferred'}
                with self.assertRaisesRegex(ValueError,'fully current'):
                    action('resume')
                maintenance.assert_fenced(self.c, self.k, record)
                schema.return_value = {s:'current' for s in tf.SERVICES}
                action('resume')
                self.assertIsNone(maintenance.read(self.c,self.k)[1])


class PgEdgeRolloutWatchTests(unittest.TestCase):
    def setUp(self):
        self.c = example()
        self.k = FenceKube(self.c)
        self.w = RolloutWatch(self.c, self.k)

    def test_all_three_postgres_primaries_are_checked_on_their_configured_nodes(self):
        self.w.check()
        self.assertEqual(len(self.w.baseline), 3)
        name = sorted(self.w.baseline)[0]
        pod = self.k.objects['pod', name, self.c['dbNamespace']]
        other_node = next(n['name'] for n in self.c['nodes'] if n['name'] != pod['spec']['nodeName'])
        pod['spec']['nodeName'] = other_node
        with self.assertRaisesRegex(ValueError, 'not on its configured database node'):
            self.w.check()

    def test_missing_postgres_primary_blocks_rollout(self):
        self.w.check()
        name = sorted(self.w.baseline)[0]
        del self.k.objects['pod', name, self.c['dbNamespace']]
        with self.assertRaisesRegex(ValueError, 'PostgreSQL primary unavailable or restarted.*missing'):
            self.w.check()

    def test_postgres_primary_restart_stops_the_current_wave(self):
        self.w.start_wave(['tasks-api'])
        name = sorted(self.w.baseline)[0]
        pod = self.k.objects['pod', name, self.c['dbNamespace']]
        pod['status']['containerStatuses'][0]['restartCount'] += 1
        with self.assertRaisesRegex(ValueError, 'PostgreSQL primary unavailable or restarted'):
            self.w.heartbeat()
        self.assertTrue(self.w.stop.is_set())
