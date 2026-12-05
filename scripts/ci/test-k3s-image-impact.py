#!/usr/bin/env python3
"""Regression tests for the incremental K3s image policy inherited from develop."""
from __future__ import annotations

import json
from pathlib import Path
import subprocess
import sys
import unittest

ROOT = Path(__file__).resolve().parents[2]
SCRIPT = ROOT / 'scripts/ci/k3s-image-impact.py'


def affected(*paths: str, extra: tuple[str, ...] = ()) -> set[str]:
    proc = subprocess.run(
        [sys.executable, str(SCRIPT), *extra],
        input='\n'.join(paths), text=True, capture_output=True, cwd=ROOT, check=True,
    )
    data = json.loads(proc.stdout)
    return {x['name'] for x in data['include']}


class K3sImageImpactTests(unittest.TestCase):
    def test_full_inventory(self):
        proc = subprocess.run([sys.executable, str(SCRIPT), '--validate'],
                              capture_output=True, text=True, cwd=ROOT, check=True)
        self.assertIn('27', proc.stdout)
        all_images = affected(extra=('--all',))
        self.assertEqual(len(all_images), 27)
        self.assertNotIn('postgres-ha', all_images)
        self.assertIn('browser-api', all_images)
        self.assertNotIn('telegram-quiz-bot', all_images)
        self.assertNotIn('content-api', all_images)
        self.assertIn('gateway', all_images)
        self.assertIn('front', all_images)

    def test_no_code_changes_means_zero_builds(self):
        self.assertEqual(affected(), set())
        self.assertEqual(affected('docs/operations/README_K3S_BRANCH.md'), set())
        self.assertEqual(affected('.github/workflows/k3s-sandbox-ci.yml'), set())
        self.assertEqual(affected('scripts/ci/k3s-image-impact.py'), set())

    def test_one_api_does_not_rebuild_other_services(self):
        self.assertEqual(affected('services/identity/api/Program.cs'), {'identity-api'})
        self.assertEqual(affected('services/solutions/rating-worker/Worker.cs'), {'rating-worker'})
        self.assertEqual(affected('services/browser/api/Dockerfile'), {'browser-api'})
        self.assertEqual(affected('services/ai/api/Program.cs'), {'ai-api'})

    def test_shared_sources_rebuild_only_real_copy_consumers(self):
        self.assertEqual(affected('services/shared/Realtime/AdminSolutionFeedSse.cs'),
                         {'tasks-api', 'solutions-api'})
        self.assertEqual(affected('services/shared/Sql/Foo.cs'),
                         {'tasks-api', 'solutions-api', 'execution-api'})
        self.assertEqual(affected('services/shared/Import/Foo.cs'),
                         {'tasks-api', 'education-api', 'ai-api'})
        self.assertEqual(affected('services/shared/Cluster/Foo.cs'),
                         {'tasks-api', 'education-api', 'support-api', 'minecraft-api'})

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
        proc = subprocess.run(
            [sys.executable, str(SCRIPT), '--dotnet'],
            input='services/ai/api/Program.cs\nservices/solutions/api/Program.cs\napps/web/src/App.jsx',
            text=True, capture_output=True, check=True, cwd=ROOT,
        )
        rows = json.loads(proc.stdout)['include']
        self.assertEqual({row['service'] for row in rows}, {'ai-api', 'solutions-api'})
        self.assertTrue(all(row['test_project'].endswith('.csproj') for row in rows))
        self.assertEqual(len(affected(extra=('--all',))), 27)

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
