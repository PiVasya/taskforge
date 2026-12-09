#!/usr/bin/env python3
"""Behavioral regression tests for Fedora's installer/preflight; no root or cluster required."""
import base64
import importlib.util
import json
import os
import shutil
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
LOCAL = ROOT / 'infrastructure/k8s/taskforge-yugabyte/local'
spec = importlib.util.spec_from_file_location('fedora_preflight', LOCAL / 'fedora-preflight.py')
mod = importlib.util.module_from_spec(spec)
spec.loader.exec_module(mod)
cred_spec = importlib.util.spec_from_file_location('local_credentials', LOCAL / 'check-local-credentials.py')
creds = importlib.util.module_from_spec(cred_spec)
cred_spec.loader.exec_module(creds)


def result(code=0, stdout='', stderr=''):
    return subprocess.CompletedProcess([], code, stdout, stderr)


class FakeFirewall(mod.Firewall):
    def __init__(self, *, runtime=None, saved=None, default=mod.ZONE, forward=True, active=True, save_fails=False):
        super().__init__()
        self.current, self.saved = runtime, saved
        self.default, self.forward, self.active = default, forward, active
        self.save_fails = save_fails
        self.changes = []

    def fw(self, *args, check=True):
        permanent = '--permanent' in args
        if '--state' in args:
            return result(0, 'running') if self.active else result(252, 'not running')
        if '--get-default-zone' in args:
            return result(stdout=self.default)
        if '--get-zone-of-interface=cni0' in args:
            zone = self.saved if permanent else self.current
            # Upstream firewall-cmd fail('no zone') -> stderr, exit 2.
            return result(stdout=zone) if zone else result(2, stderr='no zone\n')
        if '--query-forward' in args:
            return result(0 if self.forward else 1, 'yes' if self.forward else 'no')
        if '--add-interface=cni0' in args:
            self.changes.append(('add', permanent))
            if permanent and self.save_fails:
                raise mod.Blocked('simulated permanent save error')
            if permanent:
                self.saved = mod.ZONE
            else:
                self.current = mod.ZONE
            return result(stdout='success')
        if '--remove-interface=cni0' in args:
            self.changes.append(('remove', permanent))
            if permanent:
                self.saved = None
            else:
                self.current = None
            return result(stdout='success')
        raise AssertionError(args)


class FirewallTests(unittest.TestCase):
    def setUp(self):
        self.which = patch.object(mod.shutil, 'which', return_value='/usr/bin/firewall-cmd')
        self.which.start()
        self.addCleanup(self.which.stop)

    def test_unbound_interface_output_contract(self):
        fw = mod.Firewall()
        for permanent in (False, True):
            expected = ('--permanent', '--get-zone-of-interface=cni0') if permanent else ('--get-zone-of-interface=cni0',)
            for response in (result(2, stderr='no zone\n'), result(0, stdout='no zone\n'),
                             result(1, stdout='no zone\n'), result(2, stdout='no zone\n')):
                with self.subTest(permanent=permanent, response=response):
                    with patch.object(fw, 'fw', return_value=response) as cmd:
                        self.assertIsNone(fw.binding(permanent))
                        cmd.assert_called_once_with(*expected, check=False)

    def test_zone_lookup_does_not_ignore_real_failures(self):
        fw = mod.Firewall()
        for response in (result(2, stderr='Authorization failed'), result(252, stderr='not running'),
                         result(2), result(0), result(2, stdout='no zone', stderr='DBus error'),
                         result(254, stderr='no zone'), result(0, stdout='invalid zone response'),
                         result(0, stdout='FedoraWorkstation', stderr='unexpected error')):
            with self.subTest(response=response), patch.object(fw, 'fw', return_value=response):
                with self.assertRaisesRegex(mod.Blocked, r'permanent, exit '):
                    fw.binding(True)

    def test_user_report_runtime_zone_and_missing_permanent_binding(self):
        fw = FakeFirewall(runtime=mod.ZONE)
        seen = []
        def probe():
            seen.append((fw.current, fw.saved, list(fw.changes)))
        mod.configure_network(fw, probe)
        self.assertEqual(seen, [(mod.ZONE, None, [])])
        self.assertEqual(fw.changes, [('add', True)])
        self.assertEqual(fw.saved, mod.ZONE)
        mod.configure_network(fw, lambda: None)
        self.assertEqual(fw.changes, [('add', True)])

    def test_exact_fedora_fix_and_persistence_after_probe(self):
        fw = FakeFirewall()
        def probe():
            self.assertEqual(fw.current, mod.ZONE)
            self.assertIsNone(fw.saved)
        mod.configure_network(fw, probe)
        self.assertEqual(fw.changes, [('add', False), ('add', True)])
        self.assertEqual(fw.saved, mod.ZONE)
        self.assertEqual(fw.current, mod.ZONE)

    def test_failure_rolls_back_only_new_runtime_change(self):
        fw = FakeFirewall()
        def probe():
            raise mod.Blocked('Pod -> Pod: no route to host')
        with self.assertRaisesRegex(mod.Blocked, 'no route to host'):
            mod.configure_network(fw, probe)
        self.assertEqual(fw.changes, [('add', False), ('remove', False)])
        self.assertIsNone(fw.current)
        self.assertIsNone(fw.saved)

    def test_manual_runtime_fix_is_saved_without_replacing(self):
        fw = FakeFirewall(runtime=mod.ZONE)
        mod.configure_network(fw, lambda: None)
        self.assertEqual(fw.changes, [('add', True)])

    def test_repeat_is_noop(self):
        fw = FakeFirewall(runtime=mod.ZONE, saved=mod.ZONE)
        mod.configure_network(fw, lambda: None)
        self.assertEqual(fw.changes, [])

    def test_saved_binding_restored_without_rewriting(self):
        fw = FakeFirewall(saved=mod.ZONE)
        mod.configure_network(fw, lambda: None)
        self.assertEqual(fw.changes, [('add', False)])

    def test_foreign_zone_forward_disabled_and_inactive_are_untouched(self):
        for fw in (FakeFirewall(runtime='trusted'), FakeFirewall(saved='internal'),
                   FakeFirewall(default='custom'), FakeFirewall(forward=False),
                   FakeFirewall(active=False)):
            with self.subTest(fw=fw.__dict__):
                mod.configure_network(fw, lambda: None)
                self.assertEqual(fw.changes, [])

    def test_probe_failure_preserves_existing_rule(self):
        fw = FakeFirewall(runtime=mod.ZONE)
        with self.assertRaises(mod.Blocked):
            mod.configure_network(fw, lambda: (_ for _ in ()).throw(mod.Blocked('failed')))
        self.assertEqual(fw.changes, [])
        self.assertEqual(fw.current, mod.ZONE)
        self.assertIsNone(fw.saved)

    def test_persistence_error_undoes_new_runtime_binding(self):
        fw = FakeFirewall(save_fails=True)
        with self.assertRaisesRegex(mod.Blocked, 'save error'):
            mod.configure_network(fw, lambda: None)
        self.assertEqual(fw.changes, [('add', False), ('add', True), ('remove', False)])
        self.assertIsNone(fw.current)

    def test_interruption_rolls_back(self):
        fw = FakeFirewall()
        with self.assertRaises(KeyboardInterrupt):
            mod.configure_network(fw, lambda: (_ for _ in ()).throw(KeyboardInterrupt()))
        self.assertEqual(fw.changes, [('add', False), ('remove', False)])


class HostTests(unittest.TestCase):
    def test_user_route_inventory_and_own_cni_routes(self):
        routes = [{'dst': 'default', 'dev': 'hy2tun', 'table': 24682},
                  {'dst': '10.42.0.0/24', 'dev': 'cni0'},
                  {'dst': '10.42.0.0', 'dev': 'flannel.1', 'table': 'local'},
                  {'dst': '10.42.0.1', 'dev': 'cni0', 'table': 'local'},
                  {'dst': '10.50.0.0/24', 'dev': 'vadim'},
                  {'dst': '10.203.0.0/30', 'dev': 'hy2-host'},
                  {'dst': '172.20.0.0/16', 'dev': 'docker0'}]
        self.assertEqual(mod.route_conflicts(routes, existing=True), [])
        self.assertEqual(len(mod.route_conflicts(routes)), 3)

    def test_foreign_route_overlap_blocks_even_on_existing_cluster(self):
        self.assertTrue(mod.route_conflicts([{'dst': '10.42.0.0/16', 'dev': 'tun0'}], existing=True))
        self.assertTrue(mod.route_conflicts([{'dst': '10.43.5.0/24', 'dev': 'br-old-taskforge'}], existing=True))
        self.assertFalse(mod.route_conflicts([{'dst': '172.19.0.0/16', 'dev': 'docker0'}]))

    def test_old_docker_network_without_route_detected(self):
        with patch.object(mod, 'run', side_effect=[result(stdout='old123\n'), result(stdout='[{"Subnet":"10.43.0.0/24"}]')]):
            with self.assertRaisesRegex(mod.Blocked, 'Docker network old123 overlaps'):
                mod.check_docker_networks()

    def test_namespace_ownership_and_foreign_cluster(self):
        def ns(name, use=None):
            return {'metadata': {'name': name, 'labels': {'taskforge.io/use': use}}}
        allowed = [ns(x) for x in mod.SYSTEM] + [ns(name, label) for name, label in mod.LABS.items()]
        mod.validate_namespaces(allowed)
        for extra in (ns('production'), ns('taskforge-k3s-lab-db'), ns('taskforge-k3s-netcheck-x', 'foreign')):
            with self.subTest(extra=extra), self.assertRaises(mod.Blocked):
                mod.validate_namespaces(allowed + [extra])

    def test_kubeconfig_remote_and_different_ca_blocked(self):
        def config(server, ca):
            return result(stdout=json.dumps({'clusters': [{'cluster': {'server': server, 'certificate-authority-data': ca}}]}))
        local = config('https://127.0.0.1:6443', 'aaa')
        with patch.object(mod, 'run', side_effect=[local, local]):
            mod.compare_configs('/nonexistent/old', '/nonexistent/new')
        with patch.object(mod, 'run', side_effect=[config('https://192.0.2.1:6443', 'aaa'), local]):
            with self.assertRaisesRegex(mod.Blocked, 'not the local API'):
                mod.compare_configs('/nonexistent/old', '/nonexistent/new')
        with patch.object(mod, 'run', side_effect=[local, config('https://127.0.0.1:6443', 'bbb')]):
            with self.assertRaisesRegex(mod.Blocked, 'different cluster'):
                mod.compare_configs('/nonexistent/old', '/nonexistent/new')


class NetworkTests(unittest.TestCase):
    def execute_probe(self, fail=False):
        created, calls = [], []
        def kube(*args, **kwargs):
            calls.append(args)
            if args[:2] == ('create', '-f'):
                created.append(json.loads(kwargs['data']))
                return result()
            if 'wget' in args:
                if fail:
                    return result(1, stderr='No route to host')
                return result(stdout='taskforge-netcheck')
            if 'get' in args and 'pod' in args:
                return result(stdout=json.dumps({'status': {'podIP': '10.42.0.5' if 'probe-a' in args else '10.42.0.6'}}))
            if 'get' in args and 'svc' in args:
                return result(stdout=json.dumps({'spec': {'clusterIP': '10.43.0.50'}}))
            if 'nslookup' in args or 'delete' in args or 'events' in args or 'pods,svc,endpoints' in args:
                return result()
            raise AssertionError(args)
        with patch.object(mod, 'kube', side_effect=kube), patch.object(mod, 'run', return_value=result()), patch('time.sleep'):
            if fail:
                with self.assertRaisesRegex(mod.Blocked, 'No route to host'):
                    mod.network_probe()
            else:
                mod.network_probe()
        return created, calls

    def test_real_probe_commands_and_cleanup(self):
        created, calls = self.execute_probe()
        ns = created[0]['metadata']['name']
        self.assertTrue(ns.startswith(mod.PROBE_PREFIX))
        self.assertEqual([x['kind'] for x in created], ['Namespace','Pod','Pod','Service'])
        for pod in created[1:3]:
            self.assertFalse(pod['spec']['automountServiceAccountToken'])
            self.assertFalse(pod['spec'].get('hostNetwork', False))
            self.assertTrue(pod['spec']['securityContext']['runAsNonRoot'])
        self.assertEqual(created[3]['spec']['type'], 'ClusterIP')
        urls = [x[-1] for x in calls if 'wget' in x]
        self.assertEqual(urls, ['http://10.42.0.5:8080/health','http://10.42.0.6:8080/health',
                                'http://10.43.0.50:8080/health',f'http://probe.{ns}.svc.cluster.local:8080/health'])
        self.assertIn(('delete','namespace',ns,'--wait=false'), calls)

    def test_failure_also_cleans_up_only_owned_probe_namespace(self):
        created, calls = self.execute_probe(fail=True)
        ns = created[0]['metadata']['name']
        self.assertIn(('delete','namespace',ns,'--wait=false'), calls)
        self.assertFalse(any('delete' in x and ns not in x for x in calls))


class EntrypointTests(unittest.TestCase):
    def test_help_and_invalid_argument_are_safe(self):
        p = subprocess.run(['bash', str(LOCAL/'install-fedora.sh'), '--help'], capture_output=True, text=True, timeout=5)
        self.assertEqual(p.returncode, 0, p.stderr)
        self.assertIn('--prepare-only', p.stdout)
        self.assertIn('--images local|ghcr', p.stdout)
        p = subprocess.run(['bash', str(LOCAL/'install-fedora.sh'), '--images', 'latest'], capture_output=True, text=True, timeout=5)
        self.assertNotEqual(p.returncode, 0)
        self.assertIn('Choose --images local or ghcr', p.stderr)
        p = subprocess.run(['bash', str(LOCAL/'install-fedora.sh'), '--profile', 'prod'], capture_output=True, text=True, timeout=5)
        self.assertNotEqual(p.returncode, 0)
        self.assertIn('Choose core or all-api', p.stderr)

    def test_install_lock_is_held_without_leaking_to_child_processes(self):
        # Execute the real installer lock scope and EXIT trap, replacing only
        # host/deployment operations. Linux /proc and real flock, no sudo.
        source = (LOCAL/'install-fedora.sh').read_text()
        lock_start = source.index('exec 9>"$STATE/install.lock"')
        host_start = source.index("step 'Host audit and packages'", lock_start)
        last_command = 'kubectl -n taskforge-k3s-lab port-forward --address 127.0.0.1 svc/local-gateway 18080:8080\n'
        tail_start = source.rindex(last_command) + len(last_command)
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            lock = base/'install.lock'
            checks = base/'checks'
            work = base/'tmp'; work.mkdir()
            probe = base/'probe.py'
            probe.write_text("""import fcntl, os, sys
lock, checks, label = sys.argv[1:]
for fd in os.listdir('/proc/self/fd'):
    try:
        target = os.readlink('/proc/self/fd/' + fd)
    except FileNotFoundError:
        continue
    if target == lock:
        raise SystemExit('inherited installer lock descriptor: ' + fd)
with open(lock, 'r') as f:
    try:
        fcntl.flock(f, fcntl.LOCK_EX | fcntl.LOCK_NB)
    except BlockingIOError:
        pass
    else:
        raise SystemExit('installer lock was released too early')
with open(checks, 'a') as f:
    f.write(label + '\\n')
""")
            rm = base/'rm'
            rm.write_text(r"""#!/usr/bin/env bash
set -e
python3 -S "$PROBE" "$STATE/install.lock" "$CHECKS" cleanup
exec "$REAL_RM" "$@"
""")
            rm.chmod(0o755)
            prefix = 'set -Eeuo pipefail\numask 077\nSTAGE=lock-test\nfail(){ echo "$*" >&2; exit 2; }\n'
            body = r"""
python3 -S "$PROBE" "$STATE/install.lock" "$CHECKS" direct
bash -c 'python3 -S "$PROBE" "$STATE/install.lock" "$CHECKS" nested'
value=$(python3 -S "$PROBE" "$STATE/install.lock" "$CHECKS" substitution)
python3 -S "$PROBE" "$STATE/install.lock" "$CHECKS" pipeline | cat
flock -n -E 75 "$STATE/install.lock" true && exit 99
[[ "$?" == 75 ]]
if [[ "$MOCK_FAIL" == 1 ]]; then false; fi
"""
            script = prefix + source[lock_start:host_start] + body + source[tail_start:]
            env = dict(os.environ, STATE=tmp, ROOT=tmp, TMPDIR=str(work),
                       PROBE=str(probe), CHECKS=str(checks), REAL_RM=shutil.which('rm'),
                       PATH=tmp+os.pathsep+os.environ['PATH'])
            for failure in ('0', '1'):
                with self.subTest(failure=failure):
                    checks.unlink(missing_ok=True)
                    p = subprocess.run(['bash', '-c', script], env=dict(env, MOCK_FAIL=failure),
                                       capture_output=True, text=True, timeout=15)
                    self.assertEqual(p.returncode, int(failure), p.stdout+p.stderr)
                    self.assertTrue(checks.exists(), p.stdout+p.stderr)
                    self.assertEqual(checks.read_text().splitlines(),
                                     ['direct', 'nested', 'substitution', 'pipeline', 'cleanup'])
                    self.assertEqual(list(work.iterdir()), [])
                    subprocess.run(['flock', '-n', str(lock), 'true'], check=True, timeout=5)

    def test_scripts_executable_and_syntax(self):
        for path in (LOCAL/'install-fedora.sh', LOCAL/'build-images.sh', LOCAL/'pull-release-images.sh', LOCAL/'run-local.sh'):
            self.assertTrue(path.stat().st_mode & 0o111, str(path))
            subprocess.run(['bash','-n',str(path)],check=True,timeout=5)


class CredentialTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.path = Path(tmp.name) / 'credentials.env'
        self.local = {field: 'test-' + field for field in creds.FIELDS}
        self.secret = {'data': {key: base64.b64encode(self.local[field].encode()).decode()
                                 for field, key in creds.FIELDS.items()}}

    def write(self):
        self.path.write_text(''.join(f'{k}={v}\n' for k,v in self.local.items()))
        self.path.chmod(0o600)

    def test_clean_install_and_matching_credentials(self):
        creds.check(self.path, False, None, False)
        self.write()
        creds.check(self.path, True, self.secret, True)

    def test_existing_storage_or_secret_never_rotated(self):
        for secret,pvcs in ((self.secret,False),(None,True)):
            with self.subTest(secret=bool(secret),pvcs=pvcs), self.assertRaisesRegex(ValueError,'original credentials'):
                creds.check(self.path, True, secret, pvcs)
        self.assertFalse(self.path.exists())

    def test_mismatch_and_insecure_file_fail_closed(self):
        self.write()
        self.secret['data']['REDIS_PASSWORD'] = base64.b64encode(b'wrong').decode()
        with self.assertRaisesRegex(ValueError,'do not match'):
            creds.check(self.path, True, self.secret, True)
        self.path.chmod(0o644)
        with self.assertRaisesRegex(ValueError,'private regular file'):
            creds.check(self.path, False, None, False)


    def test_s3_credentials_are_independent_and_not_rotated(self):
        s3 = self.path.with_name('s3-credentials.env')
        self.write()
        original = self.path.read_bytes()
        creds.check(s3, True, None, False, creds.S3_FIELDS)
        with self.assertRaisesRegex(ValueError, 'original credentials'):
            creds.check(s3, True, None, True, creds.S3_FIELDS)
        keys = {key: 'separate-' + key for key in creds.S3_FIELDS}
        s3.write_text(''.join(f'{key}={value}\n' for key, value in keys.items()))
        s3.chmod(0o600)
        storage_secret = {'data': {key: base64.b64encode(value.encode()).decode() for key,value in keys.items()}}
        creds.check(s3, True, storage_secret, True, creds.S3_FIELDS)
        storage_secret['data']['S3_SECRET_KEY'] = base64.b64encode(b'wrong').decode()
        with self.assertRaisesRegex(ValueError, 'do not match'):
            creds.check(s3, True, storage_secret, True, creds.S3_FIELDS)
        self.assertEqual(self.path.read_bytes(), original)


class DeploymentTests(unittest.TestCase):
    def test_every_rendered_deployment_is_checked_and_optional_failure_is_fatal(self):
        # Exercise the actual entrypoint, manifest generator and retirement
        # helper. Only external cluster/DB/S3 operations are substituted.
        with tempfile.TemporaryDirectory() as tmp:
            d = Path(tmp)
            scripts = d/'local'; scripts.mkdir()
            for name in ('run-local.sh', 'retire-language-workloads.sh', 'retire-language-workloads.py'):
                shutil.copy2(LOCAL/name, scripts/name)
            for name in ('guard-local-context','guard-rf1-db','install-db','create-databases','smoke-write','init-secrets'):
                f=scripts/(name+'.sh'); f.write_text('#!/bin/sh\nexit 0\n'); f.chmod(0o755)
            # The CRI/storage boundary has its own focused behavior tests.
            (scripts/'check-image-cache.py').write_text("import os, sys\nwith open(os.environ['MOCK_CALLS'], 'a') as f: f.write('check-image-cache\\n')\nsys.exit(os.environ['MOCK_FAIL'] == 'image-cache')\n")
            # Key provisioning and the live runtime smoke test have dedicated tests.
            (scripts/'init-execution-keys.py').write_text('pass\n')
            # RabbitMQ adoption has real filesystem + controlled Kubernetes tests.
            (scripts/'prepare-rabbitmq-identity.py').write_text("print('rabbit@taskforge-rabbitmq')\n")
            (scripts/'prepare-sql-runtime.py').write_text("import json\nprint(json.dumps({'postgres':'docker.io/library/postgres@sha256:'+'1'*64,'mysql':'docker.io/library/mysql@sha256:'+'2'*64}))\n")
            (scripts/'verify-code-runtime.py').write_text("import os, sys\nwith open(os.environ['MOCK_CALLS'], 'a') as f: f.write('verify-code-runtime\\n')\nsys.exit(os.environ['MOCK_FAIL'] == 'runtime')\n")
            verify=scripts/'verify-storage.sh'
            verify.write_text(r"""#!/usr/bin/env bash
printf 'verify-storage\t%s\t\n' "$1" >> "$MOCK_CALLS"
[[ "$1" != gateway || "$MOCK_FAIL" != storage ]]
""")
            verify.chmod(0o755)
            calls=d/'calls.jsonl'
            mock=d/'kubectl'
            mock.write_text(r"""#!/usr/bin/env bash
printf '%s\t' "$@" >> "$MOCK_CALLS"
printf '\n' >> "$MOCK_CALLS"
case " $* " in
  *' get service/kubernetes endpoints/kubernetes '*)
    printf '%s\n' '{"items":[{"kind":"Service","metadata":{"name":"kubernetes"},"spec":{"type":"ClusterIP","clusterIP":"10.43.0.1","ports":[{"name":"https","port":443}]}},{"kind":"Endpoints","metadata":{"name":"kubernetes"},"subsets":[{"addresses":[{"ip":"192.168.10.2"}],"ports":[{"name":"https","port":6443}]}]}]}' ;;
  *' get nodes -o json '*)
    printf '%s\n' '{"items":[{"status":{"addresses":[{"type":"InternalIP","address":"192.168.10.2"}]}}]}' ;;
  *' get job '*) exit 1 ;;
  *' rollout status deployment/support-api '*) [[ "$MOCK_FAIL" != rollout ]] || exit 7 ;;
  *' rollout status daemonset/taskforge-node-agent '*) [[ "$MOCK_FAIL" != agent ]] || exit 7 ;;
  *' get namespace/taskforge-k3s-lab '*)
    [[ "$MOCK_FAIL" != retirement ]] || exit 8
    printf '%s\n' '{"metadata":{"labels":{"taskforge.io/use":"k3s-isolated-lab"}}}' ;;
  *' get configmap/taskforge-app-config '*|*' get secret/taskforge-db-connections '*)
    printf '%s\n' "$4" ;;
esac
if [[ "${@: -1}" == '-' ]]; then cat >/dev/null; fi
exit 0
""")
            mock.chmod(0o755)
            helm=d/'helm'; helm.write_text('#!/bin/sh\nexit 0\n'); helm.chmod(0o755)
            env=dict(os.environ,PATH=str(d)+os.pathsep+os.environ['PATH'],TASKFORGE_LOCAL_K3S_ACK='local-development-only',MOCK_CALLS=str(calls))
            for profile in ('core','all-api'):
                # Compare against the actual selected manifest inventory rather
                # than a stale count when services are added or retired.
                rendered=d/profile
                rendered.mkdir()
                subprocess.run(['node',str(ROOT/'tools/k3s/local/generate.mjs'),profile,str(rendered)],
                               check=True,capture_output=True,text=True,timeout=15)
                expected=[]
                for name in ('03-apis.json.yaml','04-web.json.yaml'):
                    for segment in (rendered/name).read_text().strip().split('\n---\n'):
                        item=json.loads(segment)
                        if item['kind']=='Deployment':
                            expected.append('deployment/'+item['metadata']['name'])
                self.assertTrue(expected)
                self.assertEqual(len(expected),len(set(expected)))
                self.assertTrue({'deployment/identity-api','deployment/front','deployment/local-gateway'} <= set(expected))
                self.assertFalse({'deployment/content-api','deployment/telegram-quiz-bot'} & set(expected))
                if profile=='all-api':
                    for name in ('ai-api','support-api','minecraft-api','files-api','notifications-api','observability-api'):
                        self.assertIn('deployment/'+name,expected)
                failures=('', 'rollout', 'agent', 'storage', 'runtime', 'retirement', 'image-cache') if profile=='all-api' else ('',)
                for failure in failures:
                    with self.subTest(profile=profile,failure=failure or 'none'):
                        calls.unlink(missing_ok=True)
                        p=subprocess.run(['bash',str(scripts/'run-local.sh'),str(ROOT),profile],env=dict(env,MOCK_FAIL=failure),text=True,capture_output=True,timeout=60)
                        self.assertEqual(p.returncode==0,not failure,p.stdout+p.stderr)
                        commands=[line.rstrip('\t').split('\t') for line in calls.read_text().splitlines()]
                        if failure == 'image-cache':
                            self.assertIn(['check-image-cache'], commands)
                            self.assertFalse(any('apply' in x or 'delete' in x or 'restart' in x for x in commands))
                            continue
                        restarted=[x[-1] for x in commands if 'rollout' in x and 'restart' in x]
                        agent_expected=profile=='all-api' and failure!='rollout'
                        self.assertCountEqual(restarted,expected+(['daemonset/taskforge-node-agent'] if agent_expected else []))
                        statuses=[(i,next(y for y in x if y.startswith(('deployment/','daemonset/')))) for i,x in enumerate(commands) if 'rollout' in x and 'status' in x]
                        checked=[name for _,name in statuses if name in expected]
                        gateway=[i for i,x in enumerate(commands) if x==['verify-storage','gateway']]
                        retirement=[i for i,x in enumerate(commands) if 'get' in x and 'namespace/taskforge-k3s-lab' in x]
                        self.assertEqual('daemonset/taskforge-node-agent' in [name for _,name in statuses],agent_expected)
                        if failure=='agent':
                            self.assertCountEqual(checked,expected)
                            self.assertFalse(gateway or retirement)
                        elif failure=='rollout':
                            self.assertIn('deployment/support-api',checked)
                            self.assertFalse(gateway or retirement)
                        else:
                            self.assertCountEqual(checked,expected)
                            self.assertEqual(len(gateway),1)
                            self.assertGreater(gateway[0],max(i for i,_ in statuses))
                            if failure in ('storage','runtime'):
                                self.assertFalse(retirement)
                            else:
                                self.assertEqual(len(retirement),1)
                                self.assertGreater(retirement[0],gateway[0])
                        runtime=[x for x in commands if x==['verify-code-runtime']]
                        self.assertEqual(bool(runtime),profile=='all-api' and failure not in ('rollout','agent','storage'))
                        scales=[x for x in commands if 'scale' in x]
                        self.assertEqual(bool(scales),profile=='all-api' and failure in ('rollout','agent','storage','runtime'))
                        if scales:
                            self.assertIn('taskforge.io/local-runtime=true',scales[0])
                            self.assertIn('--replicas=0',scales[0])
                        patches=[x for x in commands if 'patch' in x]
                        if failure:
                            self.assertFalse(patches)
                            self.assertNotIn('K3s starter deployed',p.stdout)
                        else:
                            self.assertEqual(len(patches),2)
                            self.assertIn('PASS: retired language workloads',p.stdout)
                            self.assertIn('K3s starter deployed',p.stdout)


if __name__ == '__main__':
    unittest.main(verbosity=2)
