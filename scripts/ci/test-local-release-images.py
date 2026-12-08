#!/usr/bin/env python3
"""Exercise the release resolver with actual git history and controlled Actions metadata."""
import importlib.util
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
LOCAL = ROOT / 'infrastructure/k8s/taskforge-yugabyte/local'
spec = importlib.util.spec_from_file_location('release', LOCAL / 'resolve-release-images.py')
release = importlib.util.module_from_spec(spec)
spec.loader.exec_module(release)


def run_record(sha, ident, conclusion='success'):
    return dict(id=ident, head_sha=sha, head_branch='cluster-v2', head_repository={'full_name': release.REPO},
                status='completed', conclusion=conclusion, event='push')


def job(name, sha, conclusion='success', push='success'):
    return dict(name=release.JOB_PREFIX+name, head_sha=sha, status='completed', conclusion=conclusion,
                steps=[{'name': 'Run docker/build-push-action@v6', 'conclusion': push},
                       {'name': 'Record published artifact', 'conclusion': conclusion}])


class ResolverTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.git('init', '-q', '-b', 'cluster-v2')
        self.git('config', 'user.name', 'Test')
        self.git('config', 'user.email', 'test@example.invalid')
        self.base = self.commit('apps/web/src/app.js', 'initial')
        self.changed = self.commit('services/tasks/assignment-api/Program.cs', 'changed')
        self.tip = self.commit('docs/readme.md', 'docs only')

    def git(self, *args):
        return release.git(self.root, *args).decode().strip()

    def commit(self, path, body):
        file = self.root / path
        file.parent.mkdir(parents=True, exist_ok=True)
        file.write_text(body)
        self.git('add', path)
        self.git('commit', '-qm', body)
        return self.git('rev-parse', 'HEAD')

    def api(self, runs, jobs):
        def fetch(path, **params):
            if path == 'workflows/k3s-sandbox-ci.yml/runs':
                self.assertEqual(params['branch'], 'cluster-v2')
                self.assertEqual(params['status'], 'success')
                return {'workflow_runs': runs}
            self.assertEqual(params['filter'], 'all')
            return {'jobs': jobs[int(path.split('/')[1])]}
        return fetch

    def test_partial_release_reuses_only_unchanged_ancestor_images(self):
        fetch = self.api([run_record(self.tip, 3), run_record(self.changed, 2), run_record(self.base, 1)],
                         {3: [], 2: [job('tasks-api', self.changed)],
                          1: [job('front', self.base), job('tasks-api', self.base)]})
        self.assertEqual(release.resolve(self.root, {'tasks-api', 'front'}, fetch),
                         {'tasks-api': self.changed, 'front': self.base})

    def test_failed_workflow_and_skipped_publish_never_authorize_stale_image(self):
        fetch = self.api([run_record(self.tip, 3, 'failure'), run_record(self.changed, 2), run_record(self.base, 1)],
                         {2: [job('tasks-api', self.changed, push='skipped')],
                          1: [job('tasks-api', self.base), job('front', self.base)]})
        with self.assertRaisesRegex(ValueError, 'tasks-api'):
            release.resolve(self.root, {'tasks-api', 'front'}, fetch)

    def test_dirty_tracked_staged_and_untracked_sources_require_local_mode(self):
        path = self.root / 'apps/web/src/app.js'
        path.write_text('dirty')
        for staged in (False, True):
            if staged:
                self.git('add', str(path))
            with self.assertRaisesRegex(ValueError, 'Local image sources changed: front'):
                release.resolve(self.root, {'front'}, lambda *a, **k: self.fail('unexpected API call'))
        self.git('reset', '--hard', 'HEAD')
        (path.parent / 'untracked.js').write_text('new')
        with self.assertRaisesRegex(ValueError, 'Local image sources changed: front'):
            release.resolve(self.root, {'front'}, lambda *a, **k: self.fail('unexpected API call'))

    def test_shared_source_change_cannot_use_incompatible_image(self):
        self.commit('services/shared/Sql/contract.cs', 'new contract')
        fetch = self.api([run_record(self.changed, 2)], {2: [job('tasks-api', self.changed)]})
        with self.assertRaisesRegex(ValueError, 'tasks-api'):
            release.resolve(self.root, {'tasks-api'}, fetch)

    def test_newer_nonancestor_is_not_used_and_docs_patch_is_allowed(self):
        newer = self.commit('docs/later.md', 'later')
        self.git('reset', '--hard', self.tip)
        (self.root/'docs/readme.md').write_text('local docs')
        fetch = self.api([run_record(newer, 3), run_record(self.base, 1)], {1: [job('front', self.base)]})
        self.assertEqual(release.resolve(self.root, {'front'}, fetch), {'front': self.base})


class PullTests(unittest.TestCase):
    def test_cached_and_missing_images_use_local_cri_not_builds(self):
        with tempfile.TemporaryDirectory() as temp:
            base = Path(temp)
            scripts = base / 'scripts'; scripts.mkdir()
            bin_dir = base / 'bin'; bin_dir.mkdir()
            log = base / 'calls'; state = base / 'state'; state.mkdir()
            shutil.copyfile(LOCAL/'pull-release-images.sh', scripts/'pull-release-images.sh')
            def executable(path, body):
                path.write_text('#!/bin/bash\nset -euo pipefail\n'+body+'\n'); path.chmod(0o755)
            executable(scripts/'guard-local-context.sh', 'true')
            executable(bin_dir/'sudo', 'exec "$@"')
            executable(bin_dir/'k3s', '''echo "$*" >> "$MOCK_LOG"
key="${3##*/}"
case "$1 $2" in
 'crictl inspecti') test -f "$MOCK_STATE/$key" ;;
 'crictl pull') touch "$MOCK_STATE/$key" ;;
 *) exit 99 ;;
esac''')
            executable(bin_dir/'docker', 'echo "UNEXPECTED DOCKER" >> "$MOCK_LOG"; exit 99')
            names = release.profile_names('core')
            images = {name: 'a'*40 for name in sorted(names)}
            (state/('front:'+images['front'])).touch()
            env = dict(os.environ, PATH=str(bin_dir)+':'+os.environ['PATH'], MOCK_LOG=str(log), MOCK_STATE=str(state),
                       TASKFORGE_LOCAL_RELEASE_IMAGES=json.dumps(images))
            for i in range(2):
                p = subprocess.run(['bash', str(scripts/'pull-release-images.sh'), str(ROOT), 'core'],
                                   env=env, capture_output=True, text=True, timeout=30)
                self.assertEqual(p.returncode, 0, p.stdout+p.stderr)
                self.assertIn('no source builds', p.stdout)
            calls = log.read_text().splitlines()
            self.assertEqual(sum(c.startswith('crictl pull ') for c in calls), len(names)-1)
            self.assertFalse(any('UNEXPECTED DOCKER' in c for c in calls))
            log.unlink()
            env['TASKFORGE_LOCAL_RELEASE_IMAGES'] = json.dumps({'front':'cluster-v2'})
            p = subprocess.run(['bash', str(scripts/'pull-release-images.sh'), str(ROOT), 'core'],
                               env=env, capture_output=True, text=True, timeout=30)
            self.assertNotEqual(p.returncode, 0)
            self.assertFalse(log.exists(), 'invalid map reached container runtime')


if __name__ == '__main__':
    unittest.main(verbosity=2)
