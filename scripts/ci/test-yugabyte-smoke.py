#!/usr/bin/env python3
"""Local mock-based regression checks for GitHub Actions' disposable YugabyteDB job."""
import os
import pathlib
import subprocess
import tempfile
import unittest

ROOT = pathlib.Path(__file__).resolve().parents[2]
SCRIPT = ROOT / 'scripts/ci/yugabyte-smoke.sh'
MOCK = r'''#!/bin/sh
printf '%s\n' "$*" >> "$MOCK_ROOT/calls.txt"
case "$1" in
  container)
    if [ "$2" = ls ]; then
      [ "${MOCK_DOCKER_LIST_FAIL:-0}" != 1 ] || exit 1
      if [ -f "$MOCK_ROOT/running" ]; then echo taskforge-k3s-lab-ci-db; fi
      exit 0
    fi
    [ -f "$MOCK_ROOT/running" ] && exit 0 || exit 1
    ;;
  pull) exit 0 ;;
  run)
    case " $* " in *' --hostname taskforge-k3s-lab-ci-db '*) ;; *) echo 'bad container hostname' >&2; exit 7;; esac
    case " $* " in *' --publish 127.0.0.1:15433:5433 '*) ;; *) echo 'bad isolated port' >&2; exit 7;; esac
    case " $* " in *' --label taskforge.io/k3s-ci=isolated-yugabyte-rf1 '*) ;; *) echo 'missing lab ownership label' >&2; exit 7;; esac
    : > "$MOCK_ROOT/running"
    : > "$MOCK_ROOT/owned"
    echo mock-container-id
    exit 0
    ;;
  inspect)
    case " $* " in
      *'taskforge.io/k3s-ci'*)
        if [ -f "$MOCK_ROOT/owned" ]; then echo 'isolated-yugabyte-rf1'; else echo '<no value>'; fi
        exit 0
        ;;
      *'State.Status'*)
      if [ -f "$MOCK_ROOT/running" ]; then echo running; else echo exited; fi ;;
      *) echo 'status=running exit=0 oom_killed=false';;
    esac
    exit 0
    ;;
  stats) echo 'name=mock cpu=0% mem=0MB'; exit 0 ;;
  exec)
    case " $* " in
      *' bin/ysqlsh '*)
        last=''
        for arg in "$@"; do
          if [ "$last" = '--host' ] && [ "$arg" != 'taskforge-k3s-lab-ci-db' ]; then
            echo 'wrong YSQL host: must use Docker hostname' >&2
            exit 8
          fi
          last="$arg"
        done
        if [ "${MOCK_YSQL_FAIL:-0}" = '1' ]; then echo 'connection refused' >&2; exit 1; fi
        case " $* " in
          *'to_regclass('* )
            if [ "${MOCK_OWNERSHIP_TABLE_MISSING:-0}" = '1' ]; then
              echo ''
            elif echo "$*" | grep -q 'taskforge_k3s_tasks' && echo "$*" | grep -q 'TaskAttempts'; then
              echo ''
            elif echo "$*" | grep -q 'taskforge_k3s_tasks' && echo "$*" | grep -q 'AdminSolutionFeedEvents'; then
              [ "${MOCK_DUPLICATE_TASKS_ADMIN_FEED:-0}" = '1' ] && echo 'public.AdminSolutionFeedEvents' || echo ''
            elif echo "$*" | grep -q 'taskforge_k3s_education' && echo "$*" | grep -q 'TaskDefinitions'; then
              [ "${MOCK_OLD_EDUCATION_STAGING:-0}" = '1' ] && echo 'public.TaskDefinitions' || echo ''
            elif echo "$*" | grep -q 'taskforge_k3s_education' && echo "$*" | grep -q 'SqlCatalogResources'; then
              echo ''
            else
              echo 'public.mock_owned_table'
            fi ;;
          *'pg_catalog.yb_tablet_metadata'*) echo "${MOCK_REPLICA_COUNTS:-1|1}" ;;
          *'SELECT version()'*) echo 'PostgreSQL 15.2-YB-2026.1.2' ;;
          *'pg_catalog.pg_tables'*) echo 42 ;;
          *'__EFMigrationsHistory'*) echo 9 ;;
          *'SELECT n FROM __k3s_ci_write_probe'*) echo 1 ;;
          *'SELECT 1'*) echo 1 ;;
          *'--file'*) echo 'CREATE DATABASE' ;;
        esac
        exit 0
        ;;
      *' hostname '*) echo taskforge-k3s-lab-ci-db; exit 0 ;;
      *' status '*) echo 'mock status: running'; exit 0 ;;
      *) echo 'mock process'; exit 0 ;;
    esac
    ;;
  cp) exit 0 ;;
  logs)
    echo 'Starting the YugabyteDB Processes...'
    echo 'postgresql: fake diagnostic line'
    exit 0
    ;;
  rm)
    rm -f "$MOCK_ROOT/running" "$MOCK_ROOT/owned"
    exit 0
    ;;
esac
echo 'unexpected Docker invocation' >&2
exit 9
'''


class YugabyteSmokeTest(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix='tf-ysql-ci-')
        self.addCleanup(self.temp.cleanup)
        self.path = pathlib.Path(self.temp.name)
        bin_dir = self.path / 'bin'
        bin_dir.mkdir()
        docker = bin_dir / 'docker'
        docker.write_text(MOCK)
        docker.chmod(0o755)
        dotnet = bin_dir / 'dotnet'
        dotnet.write_text('''#!/bin/sh
case "$*" in
  *services/education/api/*)
    if [ "${MOCK_DOTNET_FAIL_EDU:-0}" = 1 ]; then
      echo 'Unhandled exception. System.InvalidOperationException: Multi-node SignalR requires Cluster__Namespace' >&2
      exit 9
    fi
    ;;
esac
echo mock dotnet build
''')
        dotnet.chmod(0o755)
        self.env = dict(os.environ, PATH=str(bin_dir)+os.pathsep+os.environ['PATH'],
                        MOCK_ROOT=str(self.path), RUNNER_TEMP=str(self.path),
                        GITHUB_STEP_SUMMARY=str(self.path/'summary.md'),
                        YB_CI_READY_SECONDS='2', YB_CI_RETRY_SECONDS='1')

    def run_phase(self, phase, success=True):
        r = subprocess.run(['bash', str(SCRIPT), phase], cwd=ROOT,
                           env=self.env, text=True, capture_output=True, timeout=90)
        if success:
            self.assertEqual(r.returncode, 0, r.stdout+'\n'+r.stderr)
        else:
            self.assertNotEqual(r.returncode, 0, r.stdout+'\n'+r.stderr)
        return r

    def test_successful_start_uses_docker_hostname_not_loopback(self):
        r = self.run_phase('start')
        self.assertIn('YSQL ready', r.stdout)
        cmds=(self.path/'calls.txt').read_text()
        self.assertIn('--host taskforge-k3s-lab-ci-db', cmds)
        self.assertNotIn('--host 127.0.0.1', cmds)
        self.assertIn('127.0.0.1:15433:5433', cmds)
        self.run_phase('cleanup')
        self.assertFalse((self.path/'running').exists())

    def test_full_pipeline_and_summary(self):
        for phase in ('start','create','migrate','verify','cleanup'):
            self.run_phase(phase)
        summary=(self.path/'summary.md').read_text()
        self.assertIn('YugabyteDB startup', summary)
        for db in ('identity','education','tasks','solutions','execution', 'ai', 'support', 'minecraft', 'files', 'notifications', 'observability'):
            self.assertIn('taskforge_k3s_'+db, summary)
            self.assertIn('EF Core ('+db+')', summary)
        self.assertFalse((self.path/'running').exists())

    def test_wrong_replica_placement_blocks_release(self):
        self.run_phase('start')
        self.env['MOCK_REPLICA_COUNTS'] = '2|1'
        r = self.run_phase('verify', success=False)
        self.assertIn('RF=1 probe tablet placement invalid', r.stderr)

    def test_missing_new_owner_tables_blocks_release(self):
        self.run_phase('start')
        self.env['MOCK_OWNERSHIP_TABLE_MISSING'] = '1'
        r = self.run_phase('verify', success=False)
        self.assertIn('New single-owner tables missing', r.stderr)

    def test_duplicate_tasks_admin_feed_blocks_release(self):
        self.run_phase('start')
        self.env['MOCK_DUPLICATE_TASKS_ADMIN_FEED'] = '1'
        r = self.run_phase('verify', success=False)
        self.assertIn('AdminSolutionFeedEvents must be owned only by Solutions', r.stderr)

    def test_old_education_staging_blocks_release(self):
        self.run_phase('start')
        self.env['MOCK_OLD_EDUCATION_STAGING'] = '1'
        r = self.run_phase('verify', success=False)
        self.assertIn('Abandoned Education TaskDefinitions staging table still exists', r.stderr)

    def test_failed_migration_preserves_root_error_outside_group_and_in_artifact(self):
        self.run_phase('start')
        self.env['MOCK_DOTNET_FAIL_EDU']='1'
        r = self.run_phase('migrate', success=False)
        self.assertIn('EF Core | education', r.stdout)
        self.assertIn('EF migration FAILED for education', r.stdout)
        self.assertIn('InvalidOperationException: Multi-node SignalR requires Cluster__Namespace', r.stdout)
        self.assertIn('EF migrations failed for education (exit=9)', r.stderr)
        self.assertTrue((self.path/'taskforge-ysql-diagnostics/ef-education.log').is_file())
        self.assertIn('FAILED', (self.path/'summary.md').read_text())

    def test_readiness_failure_is_explicit_not_a_spinner_dump(self):
        self.env['MOCK_YSQL_FAIL']='1'
        r=self.run_phase('start', success=False)
        self.assertIn('YSQL readiness deadline',r.stderr)
        self.assertIn('connection refused', r.stdout)
        self.run_phase('diagnose')
        content=(self.path/'taskforge-ysql-diagnostics/summary.txt').read_text()
        self.assertIn('postgresql: fake diagnostic line',content)
        self.assertNotIn('Starting the YugabyteDB Processes',content)
        self.run_phase('cleanup')

    def test_diagnostics_before_database_start_preserves_original_failure(self):
        r = self.run_phase('diagnose')
        self.assertIn('No disposable YugabyteDB container', r.stdout)
        content = (self.path/'taskforge-ysql-diagnostics/summary.txt').read_text()
        self.assertIn('inspect the preceding CI failure', content)
        commands = (self.path/'calls.txt').read_text()
        self.assertNotIn('inspect --format', commands)
        self.assertNotIn('exec ', commands)
        self.assertNotIn('rm ', commands)

    def test_diagnostics_does_not_hide_docker_list_failure(self):
        self.env['MOCK_DOCKER_LIST_FAIL'] = '1'
        r = self.run_phase('diagnose', success=False)
        self.assertIn('Cannot list Docker containers', r.stderr)
        self.assertFalse((self.path/'taskforge-ysql-diagnostics/summary.txt').exists())

    def test_refuses_to_reuse_existing_container(self):
        (self.path/'running').touch()
        r=self.run_phase('start',success=False)
        self.assertIn('refusing to reuse',r.stderr)

    def test_refuses_cleanup_of_unowned_docker_container(self):
        (self.path/'running').touch()
        r = self.run_phase('cleanup', success=False)
        self.assertIn('Refusing to use or remove non-lab Docker container', r.stderr)
        self.assertTrue((self.path/'running').exists())
        commands = (self.path/'calls.txt').read_text()
        self.assertNotIn('rm --force', commands)

    def test_refuses_migration_and_diagnostics_for_unowned_container(self):
        (self.path/'running').touch()
        for phase in ('migrate', 'verify', 'create', 'diagnose'):
            r = self.run_phase(phase, success=False)
            self.assertIn('non-lab Docker container', r.stderr)

    def test_non_lab_container_name_rejected_before_docker_operations(self):
        self.env['YB_CI_CONTAINER'] = 'taskforge-prod-postgres'
        r = self.run_phase('cleanup', success=False)
        self.assertIn('CI container name', r.stderr)
        self.assertFalse((self.path/'calls.txt').exists())

    def test_invalid_subcommand_and_config_rejected(self):
        r=self.run_phase('unknown',success=False)
        self.assertIn('Usage:',r.stderr)
        self.env['YB_CI_PORT']='543'
        r=self.run_phase('start',success=False)
        self.assertIn('Invalid local CI port',r.stderr)


if __name__=='__main__':
    unittest.main(verbosity=2)
