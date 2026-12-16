"""Exercise the real profile state machine with an in-memory RF3 release."""
import copy
import json
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch
from types import SimpleNamespace

from test_deploy import HERE, tf
import database_catalog as dc

db = dc.db
OLD, NEW = dc.ORIGINAL, dc.NATIVE
CFG = HERE/'cluster.example.json'


def chart(c, mode, part, storage='50Gi'):
    prefix = c['database']['prefix']
    lines = '--ysql_enable_auth=true\n'
    if mode == NEW:
        lines += '--'+db.PRELOAD_FLAG+'='+db.PRELOAD_CATALOGS+'\n'
    docs = [
        {'kind': 'Secret', 'metadata': {'name': prefix+'-tserver-gflags'},
         'stringData': {'server.conf.template': lines}},
        {'kind': 'StatefulSet', 'metadata': {'name': prefix+'-yb-tserver'},
         'spec': {'updateStrategy': {'type': 'RollingUpdate', 'rollingUpdate': {'partition': part}},
                  'template': {'metadata': {'annotations': {'checksum/gflags': ('b' if mode == NEW else 'a')*64}}},
                  'storage': storage}}]
    return '\n---\n'.join(map(json.dumps, docs))


class CatalogTests(unittest.TestCase):
    def setUp(self):
        self.c = db.load_config(CFG)
        self.state = {'metadata': {'resourceVersion': '1'}, 'data': {
            'phase': 'ready', 'chartVersion': '2026.1.2', 'universeUuid': 'same-db',
            'valuesHash': db.values_hash(self.c), 'other': 'preserve'}}
        self.current = (OLD, 0)
        self.profiles = [OLD]*3
        self.events = []
        self.record = {'phase': 'paused', 'nonce': 'c'*32}
        self.slow = False
        self.crash = None
        self.pods = {('tserver', i): ('uid'+str(i), 'node'+str(i), OLD, ()) for i in range(3)}
        self.pods.update({('master', i): ('master'+str(i), 'node'+str(i), 'unchanged', ()) for i in range(3)})

    def fake_health(self, *args):
        mode, part = self.current
        return ({'metadata': {'generation': 1},
                 'status': {'observedGeneration': 1, 'updateRevision': mode},
                 'spec': {'updateStrategy': {'rollingUpdate': {'partition': part}},
                          'template': {'metadata': {'annotations': {'checksum/gflags': mode}}}}},
                copy.deepcopy(self.pods))

    def upgrade(self, c, command, *args, data):
        self.assertEqual('upgrade', command)
        self.assertNotIn('--install', args)
        self.assertNotIn('--force', args)
        body = json.loads(data)
        mode = NEW if db.PRELOAD_FLAG in body['gflags']['tserver'] else OLD
        part = body.get('partition', {}).get('tserver', 0)
        self.assertEqual(body, dc.step_values(self.c, mode, part))
        self.assertIn('catalogChange', self.state['data'])
        self.events.append((mode, part))
        self.current = mode, part
        self.profiles[part] = mode
        self.pods['tserver', part] = (mode+str(part), 'node'+str(part), mode, ())
        if self.crash == part:
            self.crash = None
            raise KeyboardInterrupt

    def save(self, c, data, existing):
        self.assertEqual(existing, self.state)
        self.state['data'] = copy.deepcopy(data)

    def probe(self, c, i, node):
        self.assertEqual(node, 'node'+str(i))
        if self.profiles[i] == OLD or self.slow:
            return dict(catalog_reads=203, query_ms=7000, session_ms=7500)
        return dict(catalog_reads=8, query_ms=140, session_ms=710)

    def run_action(self, action):
        with patch.object(dc.shutil, 'which', return_value='helm'), patch.multiple(db, get_state=lambda c: copy.deepcopy(self.state), save_state=self.save,
                            verify_catalog_flags=lambda c, i, p: self.assertEqual(p, self.profiles[i]),
                            read_credentials=lambda path: {}, verify_auth=lambda *args: None,
                            follower_wait_policy=lambda c: None), \
             patch.multiple(dc, healthy=self.fake_health, inventory=self.fake_health, helm=self.upgrade,
                            installed=lambda c: self.current, sample=self.probe,
                            prepare=lambda c, d, src, dest, ts: ('chart.tgz', dest)), \
             patch.multiple(dc.maintenance, read=lambda *args: (None, self.record), assert_fenced=lambda *args: None):
            dc.operate(CFG, object(), action)

    def test_isolation_forbids_apply_and_requires_rollback_for_same_universe(self):
        self.run_action('apply')
        self.record['isolationUniverse'] = 'another-db'
        with self.assertRaisesRegex(ValueError, 'Only rollback'):
            self.run_action('rollback')
        self.record['isolationUniverse'] = 'same-db'
        with self.assertRaisesRegex(ValueError, 'Only rollback'):
            self.run_action('apply')
        with patch.object(dc, 'wait_recovery') as wait:
            self.run_action('rollback')
            wait.assert_called_once()
        self.assertEqual(self.profiles, [OLD]*3)

    def test_hash_and_flags(self):
        new = db.values(self.c, NEW)
        self.assertEqual(new['gflags']['tserver'].pop(db.PRELOAD_FLAG), db.PRELOAD_CATALOGS)
        self.assertEqual(new, db.values(self.c))
        self.assertEqual(db.checked_profile(self.c, self.state), OLD)
        self.state['data']['catalogProfile'] = NEW
        with self.assertRaises(ValueError):
            db.checked_profile(self.c, self.state)

    def test_read_only_and_missing_fence(self):
        self.record = None
        self.run_action('plan')
        self.run_action('measure')
        with self.assertRaisesRegex(ValueError, 'Drain'):
            self.run_action('apply')
        self.assertNotIn('catalogChange', self.state['data'])
        self.assertEqual(self.events, [])

    def test_apply_repeat_and_rollback(self):
        self.run_action('apply')
        self.run_action('apply')
        self.assertEqual(db.checked_profile(self.c, self.state), NEW)
        self.run_action('rollback')
        self.assertEqual(db.checked_profile(self.c, self.state), OLD)
        self.assertEqual(self.events, [(mode, i) for mode in (NEW, OLD) for i in (2, 1, 0)])
        self.assertEqual(self.state['data']['other'], 'preserve')

    def test_failed_canary_blocks_startup_then_reverts(self):
        self.slow = True
        with self.assertRaisesRegex(ValueError, 'Insufficient'):
            self.run_action('apply')
        self.assertEqual(self.events, [(NEW, 2)])
        with self.assertRaisesRegex(ValueError, 'transition'):
            db.checked_profile(self.c, self.state)
        self.run_action('rollback')
        self.assertEqual(db.checked_profile(self.c, self.state), OLD)
        self.assertEqual(self.profiles, [OLD]*3)

    def test_resume_rechecks_last_replacement_and_same_fence(self):
        self.crash = 1
        with self.assertRaises(KeyboardInterrupt):
            self.run_action('apply')
        self.record['nonce'] = 'x'*32
        with self.assertRaisesRegex(ValueError, 'Different'):
            self.run_action('apply')
        self.record['nonce'] = 'c'*32
        self.slow = True
        with self.assertRaisesRegex(ValueError, 'Insufficient'):
            self.run_action('apply')
        self.slow = False
        self.run_action('apply')
        self.assertEqual(self.events, [(NEW, i) for i in (2, 1, 0)])
        self.assertEqual(db.checked_profile(self.c, self.state), NEW)

    def test_interruption_after_final_partition(self):
        self.crash = 0
        with self.assertRaises(KeyboardInterrupt):
            self.run_action('apply')
        self.run_action('apply')
        self.assertEqual(len(self.events), 3)
        self.assertEqual(db.checked_profile(self.c, self.state), NEW)

    def test_manifest_guard_and_storage_drift(self):
        mode = '50Gi'
        def fake(c, cmd, *args, data=None):
            if cmd == 'pull':
                (Path(args[-1])/'yugabyte-2026.1.2.tgz').touch()
            elif cmd == 'get':
                return chart(c, OLD, 0)
            else:
                self.assertEqual(cmd, 'template')
                return chart(c, NEW, json.loads(data).get('partition', {}).get('tserver', 0), mode)
        # Keep the repository test suite stdlib-only. The operator uses PyYAML
        # on real manifests. These fixtures are JSON documents (a YAML subset).
        decoder = SimpleNamespace(safe_load_all=lambda s: map(json.loads, s.split('\n---\n')), YAMLError=ValueError)
        ts = json.loads(chart(self.c, OLD, 0).split('\n---\n')[1])
        with tempfile.TemporaryDirectory() as tmp, patch.object(dc.shutil, 'which', return_value='helm'), \
             patch.object(dc, 'helm', fake), patch.dict(sys.modules, {'yaml': decoder}):
            self.assertEqual(dc.prepare(self.c, tmp, (OLD, 0), NEW, ts)[1], 'b'*64)
            mode = '100Gi'
            with self.assertRaisesRegex(ValueError, 'Unexpected manifest'):
                dc.prepare(self.c, tmp, (OLD, 0), NEW, ts)

    def test_incomplete_replication_blocks_progress(self):
        rows = 'uuid address state role\nid '+db.pod(self.c, 'master', 1)+'.svc:7100 ALIVE LEADER'
        with patch.object(db, 'admin', return_value=rows), \
             patch.object(db, 'kubectl', side_effect=['{"leaderless_tablets":[]}', '{"underreplicated_tablets":[{}]}']):
            with self.assertRaisesRegex(ValueError, 'underreplicated'):
                dc.check_replication(self.c)

    def test_measurement_distinguishes_storage_from_catalog_and_rejects_bad_samples(self):
        src = ' Storage Read Requests: 1\n Catalog Read Requests: 147\nTime: 5428.736 ms (00:05.429)\n'
        self.assertEqual(dc.parse_measurement(src), dict(catalog_reads=147, query_ms=5428.736))
        for bad in ('', src+src, 'Time: 2 ms\n'):
            with self.assertRaises(ValueError):
                dc.parse_measurement(bad)
