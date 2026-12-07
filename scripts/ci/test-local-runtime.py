#!/usr/bin/env python3
"""Local signing key lifecycle (real OpenSSL; mocked Kubernetes only)."""
import base64
import importlib.util
import subprocess
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
LOCAL = ROOT / 'infrastructure/k8s/taskforge-yugabyte/local'


def load(name):
    spec = importlib.util.spec_from_file_location(name, LOCAL / (name + '.py'))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


keys = load('init-execution-keys')
smoke = load('verify-code-runtime')


class KeyTests(unittest.TestCase):
    def test_persistent_split_keys_and_fail_closed(self):
        cluster = {}
        actual_run = keys.run

        def run(*args, **kw):
            if args[0] != 'kubectl':
                return actual_run(*args, **kw)
            self.assertEqual(args[1:6], ('-n', keys.NS, 'create', 'secret', 'generic'))
            name = args[6]
            self.assertNotIn(name, cluster)
            field, path = args[7].removeprefix('--from-file=').split('=', 1)
            cluster[name] = {'data': {field: base64.b64encode(Path(path).read_bytes()).decode()}}
            return subprocess.CompletedProcess(args, 0)

        with tempfile.TemporaryDirectory() as temp, patch.object(keys, 'secret', side_effect=cluster.get), patch.object(keys, 'run', side_effect=run):
            base = Path(temp) / 'config'
            keys.reconcile(base)
            private = base / 'code-analyzer-private.pem'
            before = private.read_bytes()
            self.assertEqual(private.stat().st_mode & 0o777, 0o600)
            self.assertEqual(set(cluster[keys.PRIVATE]['data']), {'private.pem'})
            self.assertEqual(set(cluster[keys.PUBLIC]['data']), {'public.pem'})
            self.assertNotIn(b'PRIVATE KEY', base64.b64decode(cluster[keys.PUBLIC]['data']['public.pem']))
            keys.reconcile(base)
            self.assertEqual(private.read_bytes(), before)
            private.chmod(0o644)
            with self.assertRaises(ValueError):
                keys.reconcile(base)
            private.chmod(0o600)
            cluster[keys.PUBLIC]['data']['public.pem'] = base64.b64encode(b'wrong').decode()
            with self.assertRaises(ValueError):
                keys.reconcile(base)
            self.assertEqual(private.read_bytes(), before)
            private.unlink()
            with self.assertRaises(ValueError):
                keys.reconcile(base)
            self.assertFalse(private.exists())


class SmokeTests(unittest.TestCase):
    def test_gate_requires_rejection_not_just_success(self):
        def post(service, path, body):
            if path == '/analyze':
                return 200, {'ok': True, 'attestation': {'source': body['source']}}
            if not body.get('attestation') or body['attestation']['source'] != body['code']:
                return 403, {'status': 'policy_error'}
            if path == '/run-tests':
                return 200, {'results': [{'passed': True}]}
            return 200, {'exitCode': 0, 'stdout': 'TF_RUNTIME_OK'}

        def interactive(service, message):
            if not message.get('attestation') or message['attestation']['source'] != message['code']:
                return [{'type': 'error'}]
            return [{'type': 'output', 'data': 'TF_RUNTIME_OK'}, {'type': 'exit', 'exitCode': 0}]

        with patch.object(smoke, 'verify_network'), patch.object(smoke, 'verify_sql_engines'), patch.object(smoke, 'post', side_effect=post), patch.object(smoke, 'interactive', side_effect=interactive):
            smoke.verify()
        with patch.object(smoke, 'verify_network'), patch.object(smoke, 'verify_sql_engines'), patch.object(smoke, 'post', side_effect=lambda s,p,b: post(s,p,b) if p == '/analyze' else (200, {'exitCode': 0})), self.assertRaisesRegex(RuntimeError, 'missing attestation'):
            smoke.verify()


if __name__ == '__main__':
    unittest.main(verbosity=2)
