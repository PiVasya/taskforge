#!/usr/bin/env python3
"""Run the production bootstrap and Node restrictions, without executing network requests.

This verifies the JavaScript bootstrap/permission layer. Analyzer attestation,
the syscall guard and container isolation have separate gates.
"""
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest


ROOT = Path(__file__).resolve().parents[2]
BOOTSTRAP = ROOT / 'services/execution/runners/javascript-runner/security/js_bootstrap.mjs'


class JavaScriptBootstrapTests(unittest.TestCase):
    def setUp(self):
        self.node = shutil.which('node')
        self.assertIsNotNone(self.node, 'Node is required for JavaScript bootstrap behavior tests')
        temporary = tempfile.TemporaryDirectory(prefix='taskforge-js-bootstrap-')
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.work = self.root / 'submission'
        self.work.mkdir()

    def run_submission(self, source, expected):
        (self.work / 'main.mjs').write_text(source, encoding='utf-8')
        # Match the runner's inherited environment allowlist. Developer-machine
        # NODE_OPTIONS/NODE_USE_ENV_PROXY must not initialize extra runtime code
        # that is absent from the actual student process. No outbound call is made.
        environment = {key: os.environ[key] for key in (
            'PATH', 'LANG', 'LC_ALL', 'LC_CTYPE', 'TZ', 'JAVA_HOME', 'NODE_PATH'
        ) if key in os.environ}
        environment['TASKFORGE_SUBMISSION'] = '1'
        completed = subprocess.run([
            self.node,
            '--experimental-permission', '--no-warnings', '--no-addons',
            '--no-expose-wasm', '--disallow-code-generation-from-strings',
            '--disable-proto=throw',
            f'--allow-fs-read={BOOTSTRAP}', f'--allow-fs-read={self.work}',
            str(BOOTSTRAP),
        ], cwd=self.work, env=environment, capture_output=True, text=True, timeout=10)
        self.assertEqual(completed.returncode, 0, completed.stderr)
        self.assertEqual(completed.stderr, '')
        self.assertEqual(completed.stdout.strip(), expected)

    def test_allowed_async_program_executes(self):
        self.run_submission("""
            const values = await Promise.resolve([1, 2, 3]);
            console.log(values.map(value => value * 2).join(','));
        """, '2,4,6')

    def test_disabled_capabilities_cannot_be_used_or_restored(self):
        self.run_submission("""
            for (const name of ['process', 'global', 'Buffer', 'fetch', 'WebSocket',
                'EventSource', 'Worker', 'SharedArrayBuffer', 'WebAssembly']) {
                if (typeof globalThis[name] !== 'undefined') throw new Error(`${name} is exposed`);
                let denied = false;
                try { globalThis[name] = () => 'restored'; }
                catch (error) { if (error instanceof TypeError) denied = true; else throw error; }
                if (!denied || typeof globalThis[name] !== 'undefined') throw new Error(`${name} is writable`);
            }
            console.log('capabilities denied');
        """, 'capabilities denied')

    def test_reading_outside_the_submission_is_denied(self):
        private_file = self.root / 'outside-submission.txt'
        private_file.write_text('fixture outside the permitted read directory', encoding='utf-8')
        self.run_submission("""
            import { readFileSync } from 'node:fs';
            let denied = false;
            try { readFileSync(PRIVATE_PATH, 'utf8'); }
            catch (error) {
                if (error.code !== 'ERR_ACCESS_DENIED') throw error;
                denied = true;
            }
            if (!denied) throw new Error('Read escaped the permitted submission directory');
            console.log('read denied');
        """.replace('PRIVATE_PATH', json.dumps(str(private_file))), 'read denied')

    def test_filesystem_writes_are_denied(self):
        self.run_submission("""
            import { writeFileSync } from 'node:fs';
            let denied = false;
            try { writeFileSync('unauthorized.txt', 'should not be created'); }
            catch (error) {
                if (error.code !== 'ERR_ACCESS_DENIED') throw error;
                denied = true;
            }
            if (!denied) throw new Error('Filesystem write was permitted');
            console.log('write denied');
        """, 'write denied')
        self.assertFalse((self.work / 'unauthorized.txt').exists())

    def test_string_code_generation_is_denied(self):
        self.run_submission("""
            for (const evaluate of [() => eval('1 + 1'), () => Function('return 42')()]) {
                let denied = false;
                try { evaluate(); }
                catch (error) { if (error instanceof EvalError) denied = true; else throw error; }
                if (!denied) throw new Error('String code generation was permitted');
            }
            console.log('code generation denied');
        """, 'code generation denied')


if __name__ == '__main__':
    unittest.main(verbosity=2)
