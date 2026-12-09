#!/usr/bin/env python3
"""Regression tests exercise the actual shell entrypoints with a fake Kubernetes API."""
import json
import os
from pathlib import Path
import subprocess
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
BASE = ROOT / 'infrastructure/k8s/taskforge-yugabyte'
CONFIG = {'version': 0, 'clusterUuid': 'a460fb6f-43f5-4604-9056-ed120e6297de',
          'universeUuid': '0ebbd654-6118-437c-a5e7-39959903ed9e'}
MOCK = r'''#!/usr/bin/env python3
import json, os, sys
from pathlib import Path
args = sys.argv[1:]
with open(os.environ['MOCK_CALLS'], 'a') as f:
    f.write(json.dumps(args)+'\n')
rf = int(os.environ['MOCK_NODES'])
if args[:2] == ['config', 'view']:
    print(json.dumps({'clusters': [{'cluster': {'server': os.environ.get('MOCK_SERVER','https://127.0.0.1:6443')}}]}))
elif args[:2] == ['get','nodes']:
    print(json.dumps({'items': [{'metadata': {'name':'fedora'}, 'status': {'conditions':[{'type':'Ready','status':'True'}]}}]}))
elif args[:2] == ['get','namespace']:
    if '--ignore-not-found' in args:
        if os.environ.get('MOCK_DISCOVERY_FAIL') == '1': sys.exit(7)
        if args[2] == 'taskforge-v2-db':
            print('taskforge-v2-db|k3s-v2-rf3-lab')
        if os.environ.get('MOCK_EXISTING_DB') == '1' and args[2]=='taskforge-k3s-lab-db':
            print('namespace/taskforge-k3s-lab-db')
        if os.environ.get('MOCK_ADOPTED') == '1' and args[2]=='taskforge-k3s-lab':
            print('namespace/taskforge-k3s-lab')
        sys.exit(0)
    if args[2] == 'taskforge-v2-db': print('taskforge-v2-db|k3s-v2-rf3-lab')
    elif args[2] == 'taskforge-k3s-lab': print('k3s-isolated-lab')
    else: print('k3s-isolated-db')
elif args[:2] == ['create', 'namespace']:
    print('apiVersion: v1\nkind: Namespace')
elif args[:1] == ['apply']:
    sys.stdin.read()
elif args[:2] == ['label', 'namespace']:
    pass
elif '--request-timeout=15s' in args:
    # Even a failed diagnostic must not overwrite the installation error.
    sys.exit(9)
elif 'get' in args and 'statefulsets,persistentvolumeclaims,secrets' in args:
    print('statefulset.apps/taskforge-k3s-lab-yb-yb-master')
elif 'get' in args and 'secret' in args and 'taskforge-db-connections' in args:
    print('bound-universe' if os.environ.get('MOCK_ADOPTED') == '1' else '')
elif 'list_all_masters' in args:
    address=args[args.index('--master_addresses')+1]
    print('Master UUID RPC Host/Port State Role Broadcast Host/Port')
    print('abc '+address+' ALIVE LEADER '+address)
    if os.environ.get('MOCK_EXTRA_MASTER') == '1': print('def another:7100 ALIVE FOLLOWER another:7100')
elif 'get_universe_config' in args:
    if os.environ.get('MOCK_CONFIG_FAIL') == '1': sys.exit(7)
    print(os.environ['MOCK_CONFIG'])
elif '--raw' in args:
    if os.environ.get('MOCK_VARZ_FAIL') == '1': sys.exit(8)
    flags = os.environ.get('MOCK_FLAGS', json.dumps({'flags':[{'name':'replication_factor','value':str(rf)}]}))
    if '-yb-master-2:' in args[-1] and 'MOCK_LAST_FLAGS' in os.environ: flags=os.environ['MOCK_LAST_FLAGS']
    print(flags)
elif 'pods' in args and 'get' in args:
    print(json.dumps({'items': [{'spec':{'nodeName':f'node-{i}'}, 'status':{'conditions':[{'type':'Ready','status':'True'}]}} for i in range(rf)]}))
elif 'ysqlsh' in args:
    if os.environ.get('MOCK_SQL_REFUSED') == '1':
        print('ysqlsh: connection refused', file=sys.stderr)
        sys.exit(2)
    sql=args[-1]
    if 'yb_servers()' in sql: print(os.environ.get('MOCK_SQL_NODES',str(rf)))
    elif 'SELECT version()' in sql: print('PostgreSQL 15.2-YB-2026.1.2.0-b137')
    elif 'CREATE TABLE' in sql: pass
    elif 'INSERT INTO' in sql: print('1795950000.123456')
    elif 'SELECT extract(epoch' in sql: print(os.environ.get('MOCK_READ','1795950000.123456'))
    elif 'pg_catalog.yb_tablet_metadata' in sql: print(os.environ.get('MOCK_COUNTS','1|1'))
    else: sys.exit('unexpected SQL: '+sql)
else: sys.exit('unexpected kubectl command: '+str(args))
'''


MOCK_HELM = r'''#!/usr/bin/env python3
import json, os, sys
args = sys.argv[1:]
with open(os.environ['MOCK_CALLS'], 'a') as f:
    f.write(json.dumps(['helm']+args)+'\n')
if args[:2] == ['upgrade', '--install']:
    sys.exit(int(os.environ.get('MOCK_HELM_EXIT', '0')))
elif args[:1] != ['repo']:
    sys.exit('unexpected helm command')
'''


class ReplicationTest(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory(prefix='tf-yb-rf-')
        self.addCleanup(tmp.cleanup)
        path = Path(tmp.name)
        mock = path / 'kubectl'
        mock.write_text(MOCK)
        mock.chmod(0o755)
        helm = path / 'helm'
        helm.write_text(MOCK_HELM)
        helm.chmod(0o755)
        kubeconfig = path / 'kubeconfig'
        kubeconfig.touch()
        self.calls = path / 'calls.jsonl'
        self.env = dict(os.environ, PATH=str(path)+os.pathsep+os.environ['PATH'],
                        KUBECONFIG=str(kubeconfig), TASKFORGE_LOCAL_K3S_ACK='local-development-only',
                        TASKFORGE_YUGABYTE_LAB_ACK='yes-lab-only',
                        MOCK_CALLS=str(self.calls), MOCK_CONFIG=json.dumps(CONFIG), MOCK_NODES='1')

    def run_script(self, script='local/verify-db.sh', *, success=True, **env):
        self.calls.unlink(missing_ok=True)
        result = subprocess.run([str(BASE/script)], env=dict(self.env, **env), text=True,
                                capture_output=True, timeout=90)
        self.assertEqual(result.returncode == 0, success, result.stdout+'\n'+result.stderr)
        calls = [json.loads(line) for line in self.calls.read_text().splitlines()] if self.calls.exists() else []
        return result, calls

    def test_exact_reported_empty_placement_uses_live_rf(self):
        result, calls = self.run_script()
        self.assertIn('default RF=1 (runtime replication_factor', result.stdout)
        self.assertTrue(any('/proxy/api/v1/varz' in a[-1] for a in calls))

    def test_explicit_placement_takes_precedence(self):
        for rf in (1, '1', 3, 10):
            with self.subTest(rf=rf):
                config = dict(CONFIG, replicationInfo={'liveReplicas': {'numReplicas': rf}})
                result, calls = self.run_script(success=str(rf)=='1', MOCK_CONFIG=json.dumps(config))
                self.assertFalse(any('--raw' in a for a in calls))
                if str(rf)=='1': self.assertIn('explicit universe placement', result.stdout)

    def test_unset_zero_uses_runtime(self):
        config = dict(CONFIG, replicationInfo={'liveReplicas': {'numReplicas': 0}})
        self.run_script(MOCK_CONFIG=json.dumps(config))

    def test_malformed_config_is_not_a_fallback(self):
        for config in ('{broken', '{}', '[]', json.dumps(dict(CONFIG, replicationInfo=[])),
                       json.dumps(dict(CONFIG, replicationInfo={'liveReplicas':{'numReplicas':True}})),
                       json.dumps(dict(CONFIG, replicationInfo={'readReplicas':[{}]}))):
            with self.subTest(config=config):
                _, calls = self.run_script(success=False, MOCK_CONFIG=config)
                self.assertFalse(any('--raw' in a for a in calls))

    def test_wrong_missing_ambiguous_or_unreadable_runtime_flag_blocks(self):
        for flags in ('{}', 'bad json', '{"flags":[]}', '{"flags":[{"name":"replication_factor","value":"3"}]}',
                      '{"flags":[{"name":"replication_factor","value":"10"}]}',
                      '{"flags":[{"name":"replication_factor","value":"1"},{"name":"replication_factor","value":"1"}]}'):
            with self.subTest(flags=flags): self.run_script(success=False, MOCK_FLAGS=flags)
        self.run_script(success=False, MOCK_VARZ_FAIL='1')
        self.run_script(success=False, MOCK_CONFIG_FAIL='1')

    def test_rf3_verifies_every_master(self):
        _, calls = self.run_script('db/verify-lab.sh', MOCK_NODES='3')
        self.assertEqual(sum('--raw' in a for a in calls), 3)
        self.run_script('db/verify-lab.sh', success=False, MOCK_NODES='3',
                        MOCK_LAST_FLAGS='{"flags":[{"name":"replication_factor","value":"1"}]}')

    def test_wrong_data_node_count_blocks(self):
        self.run_script(success=False, MOCK_SQL_NODES='2')

    def test_guard_still_blocks_remote_or_missing_ack(self):
        for env in ({'MOCK_SERVER':'https://192.0.2.10:6443'}, {'TASKFORGE_LOCAL_K3S_ACK':''}):
            _, calls = self.run_script(success=False, **env)
            self.assertFalse(any('exec' in a or '--raw' in a for a in calls))

    def test_probe_requires_fresh_write_and_healthy_nonempty_tablets(self):
        result, _ = self.run_script('local/smoke-write.sh', MOCK_COUNTS='2|2')
        self.assertIn('all 2 probe tablet(s)', result.stdout)
        self.run_script('local/smoke-write.sh', success=False, MOCK_READ='1795950000.000000')
        for counts in ('0|0', '1|0', '2|1', 'bad', '1|2', '1|1\n2|2'):
            with self.subTest(counts=counts):
                self.run_script('local/smoke-write.sh', success=False, MOCK_COUNTS=counts)

    def test_install_waits_and_verifies_database(self):
        result, calls = self.run_script('local/install-db.sh')
        upgrade = next(i for i, a in enumerate(calls) if a[:3] == ['helm','upgrade','--install'])
        self.assertIn('--wait', calls[upgrade])
        self.assertIn('20m', calls[upgrade])
        self.assertTrue(any('ysqlsh' in a for a in calls[upgrade+1:]))
        self.assertNotIn('startup diagnostics', result.stderr)

    def test_existing_rf1_can_upgrade_but_rf3_and_ambiguous_state_cannot(self):
        _, calls = self.run_script('local/install-db.sh', MOCK_EXISTING_DB='1')
        upgrade = next(i for i, a in enumerate(calls) if a[:3] == ['helm','upgrade','--install'])
        self.assertTrue(any('list_all_masters' in a for a in calls[:upgrade]))
        rf3 = dict(CONFIG, replicationInfo={'liveReplicas': {'numReplicas': 3}})
        for env in ({'MOCK_EXISTING_DB':'1','MOCK_CONFIG':json.dumps(rf3)},
                    {'MOCK_EXISTING_DB':'1','MOCK_CONFIG_FAIL':'1'},
                    {'MOCK_EXISTING_DB':'1','MOCK_EXTRA_MASTER':'1'},
                    {'MOCK_DISCOVERY_FAIL':'1'}, {'MOCK_ADOPTED':'1'}):
            with self.subTest(env=env):
                _, calls = self.run_script('local/install-db.sh', success=False, **env)
                self.assertFalse(any(a[:1]==['helm'] or 'apply' in a or 'label' in a for a in calls))

    def test_install_failure_preserves_status_and_reports_diagnostics(self):
        for env, code in (({'MOCK_HELM_EXIT':'17'},17), ({'MOCK_SQL_REFUSED':'1'},2)):
            with self.subTest(env=env):
                result, calls = self.run_script('local/install-db.sh', success=False, **env)
                self.assertEqual(result.returncode, code)
                self.assertIn('startup diagnostics', result.stderr)
                self.assertTrue(any('logs' in a and '--previous' in a for a in calls))
                self.assertNotIn('RF1 running', result.stdout)
                if code == 17:
                    self.assertFalse(any('ysqlsh' in a for a in calls))

    def test_script_modes(self):
        for folder in ('local', 'db'):
            for script in (BASE/folder).glob('*.sh'):
                self.assertTrue(script.stat().st_mode & 0o111, f'{script} must be executable (Git mode 100755)')


if __name__ == '__main__':
    unittest.main(verbosity=2)
