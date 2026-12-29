import importlib.util
import json
import os
import socket
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / 'deploy'))
spec = importlib.util.spec_from_file_location('prepare_host_node', ROOT / 'deploy/prepare-host-node.py')
module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)


class PrepareHostNodeTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.root = Path(self.tmp.name)
        state = self.root / 'var/lib/taskforge'
        state.mkdir(parents=True)
        (state / 'cluster-identity.json').write_text(json.dumps({'clusterId': 'c1', 'node': socket.gethostname(), 'mode': 'server'}))
        (state / 'k3s-token').write_text('test')
        config = self.root / 'etc/rancher/k3s/config.yaml'
        config.parent.mkdir(parents=True)
        config.write_text('server: https://10.80.0.1:6443\n')
        self.remote = module.REMOTE.replace('/var/lib/taskforge', str(state)).replace('/etc/rancher/k3s', str(config.parent)).replace('/etc/taskforge', str(self.root / 'etc/taskforge')).replace('/etc/systemd/system', str(self.root / 'etc/systemd/system'))
        self.remote = self.remote.replace('os.geteuid()==0', 'True').replace('info.st_uid==0', 'info.st_uid==os.geteuid()')
        self.payload = {'name': socket.gethostname(), 'clusterId': 'c1', 'token': 'a' * 64, 'env': 'test-env\n', 'unit': 'test-unit\n'}

    def tearDown(self):
        self.tmp.cleanup()

    def invoke(self):
        return subprocess.run([sys.executable, '-c', self.remote], input=json.dumps(self.payload), text=True, capture_output=True)

    def test_prepare_is_idempotent_and_does_not_replace_credentials(self):
        self.assertEqual(self.invoke().returncode, 0)
        self.assertEqual(self.invoke().returncode, 0)
        self.payload['token'] = 'b' * 64
        result = self.invoke()
        self.assertNotEqual(result.returncode, 0)
        self.assertNotIn('b' * 64, result.stderr)
        token = self.root / 'var/lib/taskforge/host-node-metrics.token'
        self.assertEqual(token.read_text(), 'a' * 64 + '\n')
        self.assertEqual(token.stat().st_mode & 0o777, 0o600)

    def test_wrong_cluster_does_not_write(self):
        self.payload['clusterId'] = 'wrong'
        self.assertNotEqual(self.invoke().returncode, 0)
        self.assertFalse((self.root / 'var/lib/taskforge/host-node-metrics.token').exists())


class CoordinatorCredentialTests(unittest.TestCase):
    def test_create_reuse_and_detect_mismatch(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            identity = root / 'identity.json'
            identity.write_text(json.dumps({'clusterId': 'c1', 'node': 'coordinator'}))
            credential = root / 'credential.json'
            secret = root / 'secret.json'
            kube = root / 'k3s'
            kube.write_text("#!/usr/bin/env python3\nimport sys,pathlib\np=pathlib.Path(" + repr(str(secret)) + ")\nif 'get' in sys.argv:\n print(p.read_text() if p.exists() else '')\nelif 'create' in sys.argv:\n p.write_text(sys.stdin.read())\n")
            kube.chmod(0o755)
            script = (module.COORDINATOR.replace('/var/lib/taskforge/cluster-identity.json', str(identity))
                      .replace('/var/lib/taskforge/host-node-metrics-credentials.json', str(credential))
                      .replace('/usr/local/bin/k3s', str(kube)).replace('st.st_uid==0', 'st.st_uid==os.geteuid()'))
            data = json.dumps({'clusterId': 'c1', 'coordinatorNode': 'coordinator', 'namespace': 'taskforge-v2'})
            def run():
                return subprocess.run([sys.executable, '-c', script], input=data, text=True, capture_output=True)
            first = run()
            self.assertEqual(first.returncode, 0, first.stderr)
            value = json.loads(first.stdout)['password']
            self.assertRegex(value, r'^[a-f0-9]{64}$')
            self.assertEqual(credential.stat().st_mode & 0o777, 0o600)
            second = run()
            self.assertEqual(second.returncode, 0, second.stderr)
            self.assertEqual(json.loads(second.stdout)['password'], value)
            stored = json.loads(secret.read_text())
            stored['data']['token'] = 'mismatch'
            secret.write_text(json.dumps(stored))
            third = run()
            self.assertNotEqual(third.returncode, 0)
            self.assertNotIn(value, third.stderr)
            self.assertEqual(json.loads(credential.read_text())['password'], value)


if __name__ == '__main__':
    unittest.main()
