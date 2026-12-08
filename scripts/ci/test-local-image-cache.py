#!/usr/bin/env python3
"""Exercise the local image cache/storage guard and recovery entrypoint."""
import contextlib
import importlib.util
import io
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
LOCAL = ROOT / 'infrastructure/k8s/taskforge-yugabyte/local'
spec = importlib.util.spec_from_file_location('image_cache', LOCAL / 'check-image-cache.py')
cache = importlib.util.module_from_spec(spec)
spec.loader.exec_module(cache)


def nodes(pressure=False):
    return {'items': [{'metadata': {'name': 'fedora'}, 'status': {'conditions': [
        {'type': 'DiskPressure', 'status': 'True' if pressure else 'False'}]}}]}


def summary(free):
    return {'node': {'runtime': {'imageFs': {'capacityBytes': 100 * 1024**3,
                                             'availableBytes': free * 1024**3}}}}


class StorageTests(unittest.TestCase):
    def test_user_report_high_disk_usage_blocks_before_preparation(self):
        with patch.object(cache, 'kube', side_effect=[nodes(), {'kubeletconfig': {'imageGCHighThresholdPercent': 85}}, summary(7)]):
            with self.assertRaisesRegex(ValueError, 'at/above GC threshold'):
                cache.check_storage()

    def test_runtime_threshold_not_assumed_from_host_df(self):
        with patch.object(cache, 'kube', side_effect=[nodes(), {'kubeletconfig': {'imageGCHighThresholdPercent': 95}}, summary(7)]):
            cache.check_storage()

    def test_disk_pressure_blocks_even_with_configured_gc_headroom(self):
        with patch.object(cache, 'kube', return_value=nodes(True)) as call:
            with self.assertRaisesRegex(ValueError, 'DiskPressure'):
                cache.check_storage()
            self.assertEqual(call.call_count, 1)

    def test_unavailable_config_uses_explicit_default_and_missing_stats_warn(self):
        with patch.object(cache, 'kube', side_effect=[nodes(), {}, summary(14)]), contextlib.redirect_stderr(io.StringIO()) as err:
            with self.assertRaisesRegex(ValueError, 'at/above GC threshold'):
                cache.check_storage()
            self.assertIn('default 85%', err.getvalue())
        with patch.object(cache, 'kube', side_effect=[nodes(), {}, {}]), contextlib.redirect_stderr(io.StringIO()) as err:
            cache.check_storage()
            self.assertIn('stats unavailable', err.getvalue())


class InventoryTests(unittest.TestCase):
    def test_gc_removes_required_tag_despite_another_version_cached(self):
        local = cache.PREFIX + 'identity-api:lab-local-v1'
        published = cache.PREFIX + 'front:' + 'a'*40
        old = cache.PREFIX + 'front:' + 'b'*40
        with tempfile.TemporaryDirectory() as temp:
            inv = Path(temp)/'inventory.json'
            inv.write_text(json.dumps({'images': [local, published]}))
            with patch.object(cache.shutil, 'which', return_value='/usr/bin/k3s'), patch.object(cache, 'read_json', return_value={'images': [{'repoTags': [local, old]}]}), contextlib.redirect_stderr(io.StringIO()) as err:
                with self.assertRaisesRegex(ValueError, '1 required image'):
                    cache.check_images(inv)
                self.assertIn(published, err.getvalue())
            with patch.object(cache.shutil, 'which', return_value='/usr/bin/k3s'), patch.object(cache, 'read_json', return_value={'images': [{'repoTags': [local, published]}]}) as read:
                cache.check_images(inv)
                read.assert_called_once_with('sudo', '/usr/bin/k3s', 'crictl', 'images', '-o', 'json')

    def test_untrusted_or_empty_inventory_refused_before_runtime_call(self):
        with tempfile.TemporaryDirectory() as temp:
            inv = Path(temp)/'inventory.json'
            for refs in ([], ['unknown.example/repo:latest'], [cache.PREFIX + 'front:latest']):
                inv.write_text(json.dumps({'images': refs}))
                with patch.object(cache, 'read_json') as read, self.assertRaisesRegex(ValueError, 'invalid rendered'):
                    cache.check_images(inv)
                read.assert_not_called()


class MigrationTests(unittest.TestCase):
    def test_never_pull_fails_promptly_but_normal_pending_does_not(self):
        job = 'migrate-identity-api-lab1'
        for reason in ('ContainerCreating', 'ErrImageNeverPull'):
            pods = {'items': [{'status': {'containerStatuses': [{'state': {'waiting': {'reason': reason}}}]}}]}
            with patch.object(cache, 'kube', side_effect=[{'status': {}}, pods]):
                if reason == 'ErrImageNeverPull':
                    with self.assertRaisesRegex(ValueError, reason):
                        cache.check_migration(job)
                else:
                    cache.check_migration(job)
        with patch.object(cache, 'kube', return_value={'status': {'conditions': [{'type': 'Failed', 'status': 'True'}]}}):
            with self.assertRaisesRegex(ValueError, 'Job .* failed'):
                cache.check_migration(job)


class RecoveryTests(unittest.TestCase):
    def test_import_only_reuses_builds_and_detects_gc(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            scripts = root/'scripts'; scripts.mkdir()
            bins = root/'bin'; bins.mkdir()
            state = root/'state'; state.mkdir()
            calls = root/'calls'
            shutil.copy2(LOCAL/'build-images.sh', scripts/'build-images.sh')
            def executable(path, body):
                path.write_text('#!/bin/bash\nset -euo pipefail\n'+body+'\n')
                path.chmod(0o755)
            executable(scripts/'guard-local-context.sh', 'true')
            (scripts/'check-image-cache.py').write_text('pass\n')
            executable(bins/'sudo', 'exec "$@"')
            executable(bins/'docker', r'''
                echo "$*" >> "$MOCK_CALLS"
                [[ "$1 $2" == '--host unix:///var/run/docker.sock' ]] || exit 98
                shift 2
                case "$1" in
                  info) exit 0 ;;
                  image)
                    [[ "$2" == inspect ]] || exit 98
                    if [[ "${*: -1}" == *"$MOCK_MISSING:lab-local-v1" && -n "$MOCK_MISSING" ]]; then exit 1; fi
                    printf 'sha256:%064d\n' 0 ;;
                  save) printf '%s\n' "$2" ;;
                  *) exit 99 ;;
                esac
            ''')
            executable(bins/'k3s', r'''
                echo "$*" >> "$MOCK_CALLS"
                case "$1 $2" in
                  'crictl inspecti')
                    key="${3##*/}"
                    [[ -f "$MOCK_STATE/$key" ]] || exit 1
                    printf '{"status":{"id":"sha256:%064d"}}\n' 0 ;;
                  'ctr -n')
                    read -r image
                    key="${image##*/}"
                    touch "$MOCK_STATE/$key"
                    if [[ "$MOCK_GC" == 1 && "$key" == education-api:* ]]; then
                      rm -f "$MOCK_STATE/identity-api:lab-local-v1"
                    fi ;;
                  *) exit 99 ;;
                esac
            ''')
            env = dict(os.environ, PATH=str(bins)+os.pathsep+os.environ['PATH'], MOCK_CALLS=str(calls), MOCK_STATE=str(state), MOCK_GC='0', MOCK_MISSING='', TASKFORGE_LOCAL_DOCKER_HOST='unix:///var/run/docker.sock', TASKFORGE_LOCAL_DOCKER_SUDO='0')
            cmd = ['bash', str(scripts/'build-images.sh'), str(ROOT), 'core', '--import-only']
            (state/'front:lab-local-v1').touch()
            p = subprocess.run(cmd, env=env, capture_output=True, text=True, timeout=30)
            self.assertEqual(p.returncode, 0, p.stdout+p.stderr)
            logged = calls.read_text()
            self.assertNotIn(' build ', logged)
            self.assertNotIn('save '+cache.PREFIX+'front:', logged)
            self.assertEqual(len([s for s in logged.splitlines() if s.startswith('ctr -n')]), 6)
            calls.unlink()
            p = subprocess.run(cmd, env=dict(env, MOCK_MISSING='front'), capture_output=True, text=True, timeout=30)
            self.assertNotEqual(p.returncode, 0)
            self.assertIn('recovery image missing in Docker', p.stderr)
            self.assertNotIn('ctr -n', calls.read_text())
            for f in state.iterdir():
                f.unlink()
            p = subprocess.run(cmd, env=dict(env, MOCK_GC='1'), capture_output=True, text=True, timeout=30)
            self.assertNotEqual(p.returncode, 0)
            self.assertIn('image disappeared from K3s CRI: '+cache.PREFIX+'identity-api:', p.stderr)


if __name__ == '__main__':
    unittest.main(verbosity=2)
