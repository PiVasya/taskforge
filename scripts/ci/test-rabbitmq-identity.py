#!/usr/bin/env python3
"""Exercise PVC identity preservation on actual temporary files; mock only K3s."""
from contextlib import redirect_stderr
import copy
import importlib.util
import io
import json
import os
from pathlib import Path
import select
import signal
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
LOCAL = ROOT / 'infrastructure/k8s/taskforge-yugabyte/local'
spec = importlib.util.spec_from_file_location('rabbit_identity', LOCAL / 'prepare-rabbitmq-identity.py')
identity = importlib.util.module_from_spec(spec)
spec.loader.exec_module(identity)
GUARD = LOCAL / 'rabbitmq-volume-guard.sh'


class Fixture(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        self.addCleanup(self.temporary.cleanup)
        self.root = Path(self.temporary.name)
        self.node = 'rabbit@rabbitmq-old-pod'
        self.marker = self.root / '.taskforge-node-name'

    def database(self, node):
        directory = self.root / 'mnesia' / node
        directory.mkdir(parents=True)
        (directory / 'schema.DAT').write_bytes(b'opaque schema bytes')
        (directory / 'quorum').mkdir()
        (directory / 'quorum/messages').write_bytes(b'confirmed message bytes')
        return directory

    def guard(self, node=None, mode='startup'):
        return subprocess.run(['sh', str(GUARD), str(self.root), node or self.node, mode],
                              capture_output=True, text=True, timeout=5)


class VolumeTests(Fixture):
    def broker(self, command):
        return subprocess.Popen(['sh', str(GUARD), str(self.root), self.node, 'run', *command],
                                stdout=subprocess.PIPE, stderr=subprocess.PIPE, bufsize=0, start_new_session=True)

    def line(self, process):
        self.assertTrue(select.select([process.stdout], [], [], 5)[0], 'broker fixture did not respond')
        return process.stdout.readline().decode().strip()

    def cleanup_broker(self, process):
        if process.poll() is None:
            os.killpg(process.pid, signal.SIGKILL)
            process.wait(timeout=5)
        process.stdout.close()
        process.stderr.close()

    def test_kernel_lock_prevents_overlap_during_runtime_and_graceful_stop(self):
        fifo = self.root / 'finish-shutdown'
        os.mkfifo(fifo)
        child = """import signal, sys, time
def stop(*args):
 print('STOPPING', flush=True)
 with open(sys.argv[1]) as gate: gate.readline()
 sys.exit(0)
signal.signal(signal.SIGTERM, stop)
print('READY', flush=True)
while True: signal.pause()
"""
        first = self.broker([sys.executable, '-u', '-c', child, str(fifo)])
        self.addCleanup(self.cleanup_broker, first)
        self.assertIn('PVC node identity preserved', self.line(first))
        self.assertEqual(self.line(first), 'READY')
        second = self.broker(['sh', '-c', 'exit 0'])
        _, error = second.communicate(timeout=5)
        self.assertNotEqual(second.returncode, 0)
        self.assertIn(b'already in use', error)
        first.terminate()
        self.assertEqual(self.line(first), 'STOPPING')
        third = self.broker(['sh', '-c', 'exit 0'])
        _, error = third.communicate(timeout=5)
        self.assertNotEqual(third.returncode, 0)
        self.assertIn(b'already in use', error)
        with fifo.open('w') as stream: stream.write('finish\n')
        first.wait(timeout=5)
        self.assertEqual(first.returncode, 0)
        fourth = self.broker(['sh', '-c', 'exit 7'])
        fourth.communicate(timeout=5)
        self.assertEqual(fourth.returncode, 7)

    def test_container_process_group_crash_releases_kernel_lock(self):
        first = self.broker([sys.executable, '-u', '-c', "import signal; print('READY',flush=True); signal.pause()"])
        self.addCleanup(self.cleanup_broker, first)
        self.assertIn('PVC node identity preserved', self.line(first))
        self.assertEqual(self.line(first), 'READY')
        os.killpg(first.pid, signal.SIGKILL)
        first.wait(timeout=5)
        second = self.broker(['sh', '-c', 'exit 0'])
        second.communicate(timeout=5)
        self.assertEqual(second.returncode, 0)

    def test_fresh_identity_is_pinned_and_repeat_is_idempotent(self):
        self.assertEqual(self.guard().returncode, 0)
        self.assertEqual(self.marker.read_text(), self.node + '\n')
        self.assertEqual(self.guard().returncode, 0)
        self.assertEqual(list(self.root.iterdir()), [self.marker])

    def test_populated_same_node_is_preserved_byte_for_byte(self):
        self.database(self.node)
        before = {p.relative_to(self.root): p.read_bytes() for p in self.root.rglob('*') if p.is_file()}
        self.assertEqual(self.guard().returncode, 0)
        self.assertEqual({name: (self.root / name).read_bytes() for name in before}, before)
        self.assertEqual(self.marker.read_text().strip(), self.node)

    def test_foreign_unpinned_data_blocks_new_identity(self):
        self.database(self.node)
        result = self.guard(identity.DEFAULT_NODE)
        self.assertNotEqual(result.returncode, 0)
        self.assertFalse(self.marker.exists())
        self.assertTrue((self.root / 'mnesia' / self.node / 'schema.DAT').is_file())

    def test_live_adoption_can_pin_exact_owner_with_orphaned_old_data(self):
        self.database(self.node)
        orphan = self.database('rabbit@older-pod')
        before = (orphan / 'quorum/messages').read_bytes()
        self.assertNotEqual(self.guard().returncode, 0)
        self.assertEqual(self.guard(mode='pin-existing').returncode, 0)
        self.assertEqual(self.guard().returncode, 0)
        self.assertEqual((orphan / 'quorum/messages').read_bytes(), before)
        self.assertNotEqual(self.guard('rabbit@older-pod', 'pin-existing').returncode, 0)
        self.assertEqual(self.marker.read_text().strip(), self.node)

    def test_missing_selected_directory_cannot_abandon_other_data(self):
        self.database('rabbit@older-pod')
        self.marker.write_text(self.node + '\n')
        self.assertNotEqual(self.guard().returncode, 0)
        self.assertNotEqual(self.guard(mode='pin-existing').returncode, 0)

    def test_adoption_requires_existing_data(self):
        self.assertNotEqual(self.guard(mode='pin-existing').returncode, 0)
        self.assertFalse(self.marker.exists())

    def test_invalid_names_and_symlinks_are_rejected_without_writing(self):
        for node in ('rabbit@../other', 'rabbit@host;command', 'rabbit@host.example', 'rabbit@-host', 'other@host'):
            with self.subTest(node=node):
                self.assertNotEqual(self.guard(node).returncode, 0)
                self.assertFalse(self.marker.exists())
        target = self.root / 'other'
        target.write_text('untouched')
        self.marker.symlink_to(target)
        self.assertNotEqual(self.guard().returncode, 0)
        self.assertEqual(target.read_text(), 'untouched')


class PreparationTests(Fixture):
    def setUp(self):
        super().setUp()
        self.namespace = {'metadata': {'labels': {'taskforge.io/use': 'k3s-isolated-lab'}}}
        self.deployment = {
            'metadata': {'uid': 'deployment-uid', 'resourceVersion': '7'},
            'spec': {'replicas': 1, 'strategy': {'type': 'Recreate'}, 'template': {'spec': {
                'containers': [{'name': 'rabbitmq', 'env': [],
                    'volumeMounts': [{'name': 'data', 'mountPath': '/var/lib/rabbitmq'}]}],
                'volumes': [{'name': 'data', 'persistentVolumeClaim': {'claimName': 'rabbitmq-data'}}]}}}}
        self.replica_sets = [{'metadata': {'uid': 'replicaset-uid', 'ownerReferences': [
            {'kind': 'Deployment', 'uid': 'deployment-uid', 'controller': True}]}}]
        self.pods = [{'metadata': {'name': 'rabbitmq-old-pod', 'ownerReferences': [
            {'kind': 'ReplicaSet', 'uid': 'replicaset-uid', 'controller': True}]}, 'status': {'phase': 'Running'}}]
        self.members = '1'
        self.pvc = True
        self.writes = 0
        self.changes = []

    def cluster_run(self, *args, **kwargs):
        self.assertEqual(args[:4], ('kubectl', 'get', 'namespace', identity.NS))
        return subprocess.CompletedProcess(args, 0, stdout=json.dumps(self.namespace) if self.namespace else '')

    def kube(self, *args, **kwargs):
        if args[:2] == ('patch', 'deployment/rabbitmq'):
            self.assertEqual(args[2:4], ('--type=strategic', '--patch'))
            self.changes.append(json.loads(args[4]))
            return ''
        if args[:2] == ('wait', '--for=delete'):
            self.assertEqual(args[2], 'pod/rabbitmq-old-pod')
            self.assertTrue(self.changes)
            return ''
        if args[:2] == ('get', 'deployment/rabbitmq'):
            return json.dumps(self.deployment) if self.deployment else ''
        if args[:2] == ('get', 'pvc/rabbitmq-data'):
            return 'persistentvolumeclaim/rabbitmq-data' if self.pvc else ''
        if args[:2] == ('get', 'replicasets'):
            return json.dumps({'items': self.replica_sets})
        if args[:2] == ('get', 'pods'):
            return json.dumps({'items': self.pods})
        if args[0] == 'exec' and args[1] == '-i':
            self.writes += 1
            self.assertEqual(args[-3:], ('/var/lib/rabbitmq', self.node, 'pin-existing'))
            result = subprocess.run(['sh', '-s', '--', str(self.root), self.node, 'pin-existing'],
                                    input=kwargs['input'], text=True, capture_output=True, timeout=5, check=True)
            return result.stdout
        self.assertEqual(args[:5], ('exec', 'pod/rabbitmq-old-pod', '-c', 'rabbitmq', '--'))
        expression = args[-1]
        if expression == 'node().': return "'" + self.node + "'"
        if expression == 'mnesia:system_info(directory).': return json.dumps('/var/lib/rabbitmq/mnesia/' + self.node)
        if expression == 'length(rabbit_mnesia:cluster_nodes(all)).': return self.members
        self.fail('unexpected cluster operation')

    def prepare(self, quiesce=None):
        with patch.object(identity, 'run', side_effect=self.cluster_run), patch.object(identity, 'kube', side_effect=self.kube), redirect_stderr(io.StringIO()):
            return identity.prepare(quiesce)

    def test_live_current_identity_is_retained_and_pinned(self):
        self.database(self.node)
        self.database('rabbit@orphaned-older-pod')
        self.assertEqual(self.prepare(), self.node)
        self.assertEqual(self.marker.read_text().strip(), self.node)
        self.assertEqual(self.writes, 1)

    def test_new_namespace_gets_fixed_identity_without_cluster_write(self):
        self.namespace = None
        self.assertEqual(self.prepare(), identity.DEFAULT_NODE)
        self.assertEqual(self.writes, 0)

    def test_orphaned_pvc_and_offline_legacy_broker_block(self):
        self.pods = []
        with self.assertRaisesRegex(ValueError, 'legacy broker is offline'):
            self.prepare()
        self.deployment = None
        with self.assertRaisesRegex(ValueError, 'PVC exists without its Deployment'):
            self.prepare()
        self.assertEqual(self.writes, 0)

    def test_offline_already_pinned_broker_keeps_identity(self):
        self.pods = []
        pod = self.deployment['spec']['template']['spec']
        pod['hostname'] = self.node.split('@')[1]
        pod['containers'][0]['env'] = [
            {'name': 'RABBITMQ_NODENAME', 'value': self.node},
            {'name': 'RABBITMQ_MNESIA_DIR', 'value': '/var/lib/rabbitmq/mnesia/' + self.node},
            {'name': 'RABBITMQ_USE_LONGNAME', 'value': 'false'}]
        self.assertEqual(self.prepare(), self.node)
        self.assertEqual(self.writes, 0)

    def test_pinned_crashloop_broker_does_not_require_cli_to_repair(self):
        pod = self.deployment['spec']['template']['spec']
        pod['hostname'] = self.node.split('@')[1]
        pod['containers'][0]['env'] = [
            {'name': 'RABBITMQ_NODENAME', 'value': self.node},
            {'name': 'RABBITMQ_MNESIA_DIR', 'value': '/var/lib/rabbitmq/mnesia/' + self.node},
            {'name': 'RABBITMQ_USE_LONGNAME', 'value': 'false'}]
        self.pods[0]['status']['containerStatuses'] = [{'name': 'rabbitmq', 'state': {'waiting': {'reason': 'CrashLoopBackOff'}}}]
        self.assertEqual(self.prepare(self.node), self.node)
        self.assertEqual(self.writes, 0)
        self.assertEqual(self.changes, [])

    def test_wrong_namespace_multiple_pods_and_remote_cluster_block(self):
        self.namespace['metadata']['labels'] = {}
        with self.assertRaisesRegex(ValueError, 'namespace'):
            self.prepare()
        self.namespace['metadata']['labels'] = {'taskforge.io/use': 'k3s-isolated-lab'}
        self.pods.append(copy.deepcopy(self.pods[0]))
        with self.assertRaisesRegex(ValueError, 'multiple running'):
            self.prepare()
        self.pods.pop()
        self.members = '3'
        with self.assertRaisesRegex(ValueError, 'not a single-node'):
            self.prepare()
        self.assertEqual(self.writes, 0)

    def test_foreign_pod_cannot_be_adopted_by_matching_label(self):
        self.pods[0]['metadata']['ownerReferences'][0]['uid'] = 'another-replicaset'
        with self.assertRaisesRegex(ValueError, 'legacy broker is offline'):
            self.prepare()
        self.assertEqual(self.writes, 0)

    def test_first_transition_pins_original_template_before_stopping_and_is_resumable(self):
        self.database(self.node)
        self.assertEqual(self.prepare(self.node), self.node)
        self.assertEqual(len(self.changes), 1)
        change = self.changes[0]
        self.assertEqual(change['metadata']['resourceVersion'], '7')
        self.assertEqual(change['spec']['replicas'], 0)
        pod = change['spec']['template']['spec']
        self.assertEqual(pod['hostname'], self.node.split('@')[1])
        env = {item['name']: item['value'] for item in pod['containers'][0]['env']}
        self.assertEqual(env['RABBITMQ_NODENAME'], self.node)
        self.assertEqual(env['RABBITMQ_MNESIA_DIR'], '/var/lib/rabbitmq/mnesia/' + self.node)
        original_pod = self.deployment['spec']['template']['spec']
        original_pod['hostname'] = pod['hostname']
        original_pod['containers'][0]['env'] = pod['containers'][0]['env']
        self.deployment['spec']['replicas'] = 0
        self.pods = []
        self.assertEqual(self.prepare(), self.node)
        self.assertEqual(self.prepare(self.node), self.node)
        self.assertEqual(len(self.changes), 1)

    def test_changed_identity_during_installation_never_patches_template(self):
        self.database(self.node)
        with self.assertRaisesRegex(ValueError, 'changed during installation'):
            self.prepare('rabbit@other-installation')
        self.assertEqual(self.changes, [])
        self.assertEqual(self.writes, 0)


if __name__ == '__main__':
    unittest.main(verbosity=2)
