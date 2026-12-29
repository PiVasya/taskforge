#!/usr/bin/env python3
"""Regression tests for the incremental K3s image policy inherited from develop."""
from __future__ import annotations

import json
import importlib.util
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
SCRIPT = ROOT / 'scripts/ci/k3s-image-impact.py'
spec = importlib.util.spec_from_file_location('taskforge_test_image_impact', SCRIPT)
assert spec and spec.loader
impact = importlib.util.module_from_spec(spec)
sys.modules[spec.name] = impact
spec.loader.exec_module(impact)


def affected(*paths: str, extra: tuple[str, ...] = ()) -> set[str]:
    proc = subprocess.run(
        [sys.executable, str(SCRIPT), *extra],
        input='\n'.join(paths), text=True, capture_output=True, cwd=ROOT, check=True,
    )
    data = json.loads(proc.stdout)
    return {x['name'] for x in data['include']}


def dotnet_rows(*paths: str, extra: tuple[str, ...] = ()) -> list[dict]:
    proc = subprocess.run(
        [sys.executable, str(SCRIPT), '--dotnet', *extra],
        input='\n'.join(paths), text=True, capture_output=True, cwd=ROOT, check=True,
    )
    return json.loads(proc.stdout)['include']


class K3sImageImpactTests(unittest.TestCase):
    def test_full_inventory(self):
        proc = subprocess.run([sys.executable, str(SCRIPT), '--validate'],
                              capture_output=True, text=True, cwd=ROOT, check=True)
        self.assertIn('27', proc.stdout)
        all_images = affected(extra=('--all',))
        self.assertEqual(len(all_images), 27)
        self.assertNotIn('postgres-ha', all_images)
        self.assertIn('browser-api', all_images)
        self.assertIn('node-agent', all_images)
        self.assertEqual(affected('services/node-agent/agent.go'), {'node-agent'})
        self.assertNotIn('telegram-quiz-bot', all_images)
        self.assertNotIn('content-api', all_images)
        self.assertIn('gateway', all_images)
        self.assertIn('front', all_images)

    def test_no_code_changes_means_zero_builds(self):
        self.assertEqual(affected(), set())
        self.assertEqual(affected('deploy/README.md'), set())
        self.assertEqual(affected('.github/workflows/k3s-sandbox-ci.yml'), set())
        self.assertEqual(affected('scripts/ci/k3s-image-impact.py'), set())

    def test_one_api_does_not_rebuild_other_services(self):
        self.assertEqual(affected('services/identity/api/Program.cs'), {'identity-api'})
        self.assertEqual(affected('services/solutions/rating-worker/Worker.cs'), {'rating-worker'})
        self.assertEqual(affected('services/browser/api/Dockerfile'), {'browser-api'})
        self.assertEqual(affected('services/ai/api/Program.cs'), {'ai-api'})
        self.assertEqual(affected('deploy/runtime/node-agent-pod.json'), {'observability-api'})

    def test_shared_sources_rebuild_only_real_copy_consumers(self):
        self.assertEqual(affected('services/shared/Realtime/AdminSolutionFeedSse.cs'),
                         {'tasks-api', 'solutions-api'})
        self.assertEqual(affected('services/shared/Sql/Foo.cs'),
                         {'tasks-api', 'solutions-api', 'execution-api'})
        self.assertEqual(affected('services/shared/Messaging/OperationDispatch.cs'), {'tasks-api', 'ai-api'})
        self.assertEqual(affected('services/shared/Import/Foo.cs'),
                         {'tasks-api', 'education-api', 'ai-api'})
        self.assertEqual(affected('services/shared/Cluster/Foo.cs'),
                         {'tasks-api', 'education-api', 'support-api', 'minecraft-api', 'solutions-api'})

    def test_latency_shared_source_rebuilds_every_active_api(self):
        self.assertEqual(affected('services/shared/Diagnostics/TaskForgeLatency.cs'), {
            'ai-api', 'education-api', 'execution-api', 'files-api', 'identity-api',
            'notifications-api', 'observability-api', 'solutions-api', 'support-api', 'tasks-api', 'minecraft-api',
        })

    def test_site_security_rebuilds_every_api_consumer(self):
        self.assertEqual(affected('services/shared/Security/NodeSessionValidation.cs'), {
            'ai-api', 'education-api', 'execution-api', 'files-api', 'identity-api',
            'minecraft-api', 'notifications-api', 'observability-api', 'solutions-api', 'support-api', 'tasks-api',
        })

    def test_database_pool_rebuilds_every_consumer(self):
        self.assertEqual(affected('services/shared/Database/PersistentDatabasePool.cs'), {
            'ai-api', 'education-api', 'execution-api', 'files-api', 'identity-api',
            'minecraft-api', 'notifications-api', 'observability-api', 'solutions-api',
            'support-api', 'tasks-api', 'rating-worker',
        })

    def test_front_gateway_and_language_runners_are_isolated(self):
        self.assertEqual(affected('apps/web/src/App.jsx'), {'front'})
        self.assertEqual(affected('apps/gateway/templates/http.conf'), {'gateway'})
        self.assertEqual(affected('services/execution/runners/cpp-runner/security/sandbox_guard.c'),
                         {'cpp-runner'})
        self.assertEqual(affected('services/execution/sql-worker/go.mod'), {'sql-worker'})
        self.assertEqual(affected('services/analyzers/code-analyzer/src/main.rs'),
                         {'code-analyzer'})

    def test_many_files_union_without_duplicates(self):
        self.assertEqual(affected('apps/web/src/App.jsx', 'services/identity/api/Program.cs',
                                  'services/identity/api/Dockerfile'), {'front', 'identity-api'})

    def test_root_dotnet_inputs_rebuild_only_root_dotnet_contexts(self):
        root_images = affected('Directory.Build.props')
        self.assertIn('identity-api', root_images)
        self.assertIn('tasks-api', root_images)
        self.assertIn('browser-api', root_images)
        self.assertNotIn('front', root_images)
        self.assertNotIn('gateway', root_images)
        self.assertNotIn('sql-worker', root_images)
        self.assertNotIn('content-api', root_images)

    def test_dotnet_matrix_reuses_image_selection_and_tests(self):
        rows = dotnet_rows('services/ai/api/Program.cs', 'services/solutions/api/Program.cs',
                           'apps/web/src/App.jsx')
        self.assertEqual({row['service'] for row in rows}, {'ai-api', 'solutions-api'})
        self.assertTrue(all(row['test_project'].endswith('.csproj') for row in rows))
        self.assertEqual(len(affected(extra=('--all',))), 27)

    def test_shared_test_changes_run_all_dotnet_without_publishing_images(self):
        for path in (
            'services/shared/testing/RedisFactAttribute.cs',
            'scripts/tests/dotnet.sh',
            'scripts/tests/coverage.runsettings',
            'scripts/ci/k3s-image-impact.py',
            '.github/workflows/k3s-sandbox-ci.yml',
        ):
            with self.subTest(path=path):
                rows = dotnet_rows(path)
                self.assertEqual(len(rows), 16)
                self.assertEqual(len([row for row in rows if row['test_project']]), 10)
                self.assertIn('observability-api', {row['service'] for row in rows})
                self.assertIn('execution-worker', {row['service'] for row in rows})
                self.assertEqual(affected(path), set())

    def test_unrelated_changes_do_not_trigger_dotnet(self):
        self.assertEqual(dotnet_rows('apps/web/src/App.jsx'), [])
        self.assertEqual(dotnet_rows('docs/testing/README.md'), [])

    def test_dependency_dockerfiles_are_ignored_but_new_services_are_rejected(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            for image in impact.IMAGES:
                dockerfile = root / image.file
                dockerfile.parent.mkdir(parents=True, exist_ok=True)
                dockerfile.write_text((ROOT / image.file).read_text(encoding='utf-8'), encoding='utf-8')
            for relative in (
                'apps/web/node_modules/some-package/Dockerfile',
                'apps/web/build/Dockerfile',
                'services/identity/api/obj/fixture/Dockerfile',
                'services/analyzers/code-analyzer/target/fixture/Dockerfile',
            ):
                generated = root / relative
                generated.parent.mkdir(parents=True, exist_ok=True)
                generated.write_text('FROM scratch\n', encoding='utf-8')
            impact.validate(root)

            untracked = root / 'services/new-service/Dockerfile'
            untracked.parent.mkdir(parents=True)
            untracked.write_text('FROM scratch\n', encoding='utf-8')
            with self.assertRaisesRegex(ValueError, 'services/new-service/Dockerfile'):
                impact.validate(root)

    def test_manual_subset(self):
        self.assertEqual(affected(extra=('--images', 'front,sql-worker')),
                         {'front', 'sql-worker'})
        self.assertEqual(affected('services/identity/api/Program.cs',
                                  extra=('--images', 'front')),
                         {'front', 'identity-api'})

    def test_bad_manual_image_is_an_error(self):
        proc = subprocess.run([sys.executable, str(SCRIPT), '--images', 'retired-quiz-api'],
                              input='', capture_output=True, text=True, cwd=ROOT)
        self.assertNotEqual(proc.returncode, 0)
        self.assertIn('Unknown manual image', proc.stderr)


if __name__ == '__main__':
    unittest.main(verbosity=2)
