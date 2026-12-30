#!/usr/bin/env python3
"""Check migration fingerprints against real Git trees."""
import importlib.util
from pathlib import Path
import subprocess
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location('migration_fingerprints', ROOT / 'scripts/ci/k3s-migration-fingerprints.py')
assert spec and spec.loader
module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)


class MigrationFingerprintTests(unittest.TestCase):
    def test_schema_or_migration_runner_changes_are_detected_but_unrelated_code_is_not(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            def git(*args):
                return subprocess.check_output(['git', *args], cwd=root, text=True, stderr=subprocess.DEVNULL).strip()
            git('init', '-q')
            git('config', 'user.name', 'test')
            git('config', 'user.email', 'test@example.invalid')
            base = root / 'services/identity/api'
            (base / 'Migrations').mkdir(parents=True)
            (base / 'Data').mkdir()
            (base / 'Migrations/Initial.cs').write_text('migration one')
            (base / 'Data/DbContext.cs').write_text('context one')
            (base / 'Program.cs').write_text('runner one')
            (base / 'identity.csproj').write_text('project one')
            (base / 'unrelated.cs').write_text('unrelated one')
            def commit(message):
                git('add', '.')
                git('commit', '-qm', message)
                return git('rev-parse', 'HEAD')
            first = commit('initial')
            original = module.fingerprint(root, first, 'services/identity/api')
            (base / 'unrelated.cs').write_text('unrelated two')
            unrelated = commit('unrelated')
            self.assertEqual(original, module.fingerprint(root, unrelated, 'services/identity/api'))
            (base / 'Migrations/New.cs').write_text('migration two')
            changed = commit('migration')
            self.assertNotEqual(original, module.fingerprint(root, changed, 'services/identity/api'))
            (base / 'Program.cs').write_text('runner changed')
            runner = commit('runner')
            self.assertNotEqual(module.fingerprint(root, changed, 'services/identity/api'),
                                module.fingerprint(root, runner, 'services/identity/api'))
            with self.assertRaises(ValueError):
                module.fingerprint(root, first, 'services/other/api')


if __name__ == '__main__':
    unittest.main()
