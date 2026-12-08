#!/usr/bin/env python3
"""Signing key lifecycle and fail-closed smoke validation; Kubernetes is mocked."""
import base64
from contextlib import redirect_stdout
import importlib.util
import io
import json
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

        with patch.object(smoke, 'verify_network'), patch.object(smoke, 'verify_sql_engines'), patch.object(smoke, 'verify_interactive_pool') as pool, patch.object(smoke, 'post', side_effect=post), patch.object(smoke, 'interactive', side_effect=interactive), redirect_stdout(io.StringIO()):
            smoke.verify()
            pool.assert_called_once_with()
        with patch.object(smoke, 'verify_network'), patch.object(smoke, 'verify_sql_engines'), patch.object(smoke, 'verify_interactive_pool') as pool, patch.object(smoke, 'post', side_effect=lambda s,p,b: post(s,p,b) if p == '/analyze' else (200, {'exitCode': 0})):
            with self.assertRaisesRegex(RuntimeError, 'missing attestation'):
                smoke.verify()
            pool.assert_not_called()


class InteractivePoolSmokeTests(unittest.TestCase):
    """Test the live gate's result validation, not a simulated K3s deployment."""

    @staticmethod
    def messages():
        return [
            ('A', {'type': 'reserved'}),
            ('B', {'type': 'reserved'}),
            ('BUSY', {'type': 'busy'}),
            ('A', {'type': 'output', 'data': 'TF_POOL_READY\r\nTF_POOL_VALUE:one\r\n'}),
            ('B', {'type': 'output', 'data': 'TF_POOL_READY\r\nTF_POOL_VALUE:two\r\n'}),
            ('C', {'type': 'reserved'}),
            ('B', {'type': 'exit', 'exitCode': 0}),
            ('C', {'type': 'output', 'data': 'TF_POOL_READY\r\nTF_POOL_VALUE:fresh\r\n'}),
            ('C', {'type': 'exit', 'exitCode': 0}),
        ]

    def run_probe(self, messages, addresses=('10.42.0.10', '10.42.0.11')):
        def kube(*args, **kwargs):
            self.assertIn('deployment/execution-api', args)
            if 'getent' in args:
                self.assertEqual(args[-2:], ('ahostsv4', 'python-runner-pool'))
                stdout = ''.join(f'{ip} STREAM python-runner-pool\n' for ip in addresses).encode()
            else:
                self.assertEqual(args[-2:], tuple(sorted(addresses)[:2]))
                start = json.loads(kwargs['input'])
                self.assertEqual(start['type'], 'start')
                self.assertEqual(start['attestation'], {'fixture': True})
                stdout = ''.join(f'{label}\t{json.dumps(message)}\n' for label, message in messages).encode()
            return subprocess.CompletedProcess(args, 0, stdout=stdout)

        with patch.object(smoke, 'kube', side_effect=kube), patch.object(smoke, 'post', return_value=(200, {'ok': True, 'attestation': {'fixture': True}})), redirect_stdout(io.StringIO()):
            smoke.verify_interactive_pool()

    def test_independent_markers_busy_and_clean_completion_are_accepted(self):
        self.run_probe(self.messages())

    def test_mixed_output_fails_even_when_expected_output_is_present(self):
        messages = self.messages()
        messages.append(('A', {'type': 'output', 'data': 'TF_POOL_VALUE:two\r\n'}))
        with self.assertRaisesRegex(RuntimeError, 'mixed terminal output'):
            self.run_probe(messages)

    def test_missing_independent_output_fails(self):
        messages = [(label, message) for label, message in self.messages()
                    if not (label == 'C' and message['type'] == 'output')]
        with self.assertRaisesRegex(RuntimeError, 'independent input/output failed'):
            self.run_probe(messages)

    def test_busy_rejection_is_required(self):
        messages = [(label, message) for label, message in self.messages() if label != 'BUSY']
        with self.assertRaisesRegex(RuntimeError, 'admitted two jobs into one sandbox'):
            self.run_probe(messages)

    def test_both_surviving_sessions_must_finish_cleanly(self):
        for label in ('B', 'C'):
            for bad_exit in (None, 1):
                with self.subTest(label=label, exit=bad_exit):
                    messages = [(owner, message) for owner, message in self.messages()
                                if not (owner == label and message['type'] == 'exit')]
                    if bad_exit is not None:
                        messages.append((label, {'type': 'exit', 'exitCode': bad_exit}))
                    with self.assertRaisesRegex(RuntimeError, 'did not finish cleanly'):
                        self.run_probe(messages)

    def test_runner_error_and_missing_second_pod_fail_closed(self):
        messages = self.messages() + [('B', {'type': 'error'})]
        with self.assertRaisesRegex(RuntimeError, 'runner error'):
            self.run_probe(messages)
        with self.assertRaisesRegex(RuntimeError, 'at least two ready sandbox Pods'):
            self.run_probe(self.messages(), addresses=('10.42.0.10',))


if __name__ == '__main__':
    unittest.main(verbosity=2)
