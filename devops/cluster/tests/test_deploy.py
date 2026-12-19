#!/usr/bin/env python3
"""Behavioral deployment boundaries; never contact a live cluster or SSH host."""
import copy
import base64
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

HERE = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(HERE))
import bootstrap
import config
import tf


def example():
    return config.load(HERE / 'cluster.example.json')


def example_yugabyte():
    raw = json.loads((HERE / 'cluster.example.json').read_text())
    raw['database'] = {
        'engine': 'yugabyte',
        'mode': 'new',
        'release': 'taskforge-yb',
        'prefix': 'taskforge-v2-yb',
        'chartVersion': '2026.1.2',
        'storageClass': 'local-path',
        'masterStorage': '10Gi',
        'tserverStorage': '30Gi',
    }
    return config.validate(raw)


def nodes(c):
    return {'items': [{'metadata': {'name': n['name'], 'labels': {
        **config.node_labels(c, n), **({'node-role.kubernetes.io/control-plane': 'true'} if n['roles']['server'] else {})}},
        'status': {'addresses': [{'type': 'InternalIP', 'address': n['vpnAddress']}],
                   'conditions': [{'type': 'Ready', 'status': 'True'}]}}
        for n in c['nodes']]}


class MemoryKube:
    def __init__(self, c):
        self.c, self.objects, self.writes, self.commands = c, {}, [], []
        self.objects[('nodes', None, None)] = nodes(c)
        self.objects[('namespace', 'kube-system', None)] = {'metadata': {'uid': 'test-cluster-uid'}}

    def get(self, kind, name=None, namespace=None):
        return copy.deepcopy(self.objects.get((kind, name, namespace)))

    def create(self, value):
        self.writes.append(copy.deepcopy(value))

    def run(self, *args, **kwargs):
        self.commands.append(args)
        if args[:2] == ('config', 'view'):
            return json.dumps({'clusters': [{'cluster': {'server': self.c['apiEndpoint']}}]})
        return ''


class RolloutKube(MemoryKube):
    """In-memory API for the real up orchestration, not a workload test."""
    def __init__(self, c):
        super().__init__(c)
        self.events = []
        self.objects[('service', 'kubernetes', 'default')] = {'spec': {'type': 'ClusterIP', 'clusterIP': '10.53.0.1'}}
        self.objects[('endpoints', 'kubernetes', 'default')] = {'subsets': [{'addresses': [{'ip': n['vpnAddress']} for n in c['nodes']],
            'ports': [{'name': 'https', 'port': 6443}]}]}
        if c['database']['engine'] == 'pgedge':
            for node in c['nodes']:
                if not node['roles']['database']:
                    continue
                cluster = f"{c['database']['appName']}-{node['name']}"
                self.remember({'kind': 'Pod', 'metadata': {'name': cluster+'-1', 'namespace': c['dbNamespace'],
                    'labels': {'cnpg.io/cluster': cluster}}, 'spec': {'nodeName': node['name']},
                    'status': {'conditions': [{'type': 'Ready', 'status': 'True'}],
                        'containerStatuses': [{'name': 'postgres', 'ready': True, 'restartCount': 0,
                            'state': {'running': {}}}]}})
        else:
            prefix = c['database']['prefix'] + '-yb-tserver-'
            for i in range(sum(n['roles']['database'] for n in c['nodes'])):
                self.remember({'kind': 'Pod', 'metadata': {'name': prefix+str(i), 'namespace': c['dbNamespace']},
                    'spec': {'nodeName': c['nodes'][i]['name']},
                    'status': {'conditions': [{'type': 'Ready', 'status': 'True'}],
                        'containerStatuses': [{'name': 'yb-tserver', 'ready': True, 'restartCount': 0,
                            'state': {'running': {}}}]}})

    def get(self, kind, name=None, namespace=None):
        if kind == 'deployments,daemonsets':
            return {'items': [copy.deepcopy(v) for (k, n, ns), v in self.objects.items()
                              if k in ('deployment', 'daemonset') and ns == namespace]}
        if kind == 'jobs':
            return {'items': [copy.deepcopy(v) for (k, n, ns), v in self.objects.items() if k == 'job' and ns == namespace]}
        if kind == 'pods' and name is None:
            return {'items': [copy.deepcopy(v) for (k, n, ns), v in self.objects.items()
                              if k == 'pod' and ns == namespace]}
        if name is None and ',' not in kind:
            singular = kind.lower().rstrip('s')
            if singular in ('deployment', 'daemonset', 'statefulset', 'persistentvolumeclaim', 'service', 'configmap', 'secret'):
                return {'items': [copy.deepcopy(v) for (k, n, ns), v in self.objects.items()
                                  if k == singular and ns == namespace]}
        return super().get('persistentvolumeclaim' if kind.lower()=='pvc' else kind.lower(), name, namespace)

    def remember(self, value):
        stored = copy.deepcopy(value)
        if stored['kind'] == 'PersistentVolumeClaim':
            stored['status'] = {'phase': 'Bound'}
            stored['metadata']['uid'] = 'uid-' + stored['metadata']['name']
        if stored['kind'] == 'DaemonSet':
            stored['status'] = {'desiredNumberScheduled': 1}
        if stored['kind'] == 'Pod':
            stored['metadata'].setdefault('uid', 'uid-' + stored['metadata']['name'])
        self.objects[(stored['kind'].lower(), stored['metadata']['name'], stored['metadata'].get('namespace'))] = stored

    def create(self, value):
        super().create(value)
        self.remember(value)
        self.events.append(('create', value['kind'], value['metadata']['name']))

    def apply(self, value):
        for item in value.get('items', [value]):
            self.remember(item)
            self.events.append(('apply', item['kind'], item['metadata']['name']))

    def run(self, *args, **kwargs):
        if 'exec' in args and args[-2:] == ('date', '+%s'):
            return '1797336000'
        if 'wait' in args:
            name = next(arg.split('/', 1)[1] for arg in args if arg.startswith('job/'))
            self.objects[('job', name, self.c['namespace'])]['status'] = {'succeeded': 1, 'conditions': [{'type': 'Complete', 'status': 'True'}]}
        return super().run(*args, **kwargs)


class DeployTests(unittest.TestCase):
    def seed_fixture(self, directory):
        c = example()
        for node in c['nodes'][1:]:
            node['roles']['server'] = False
        c = config.validate(c)
        state = Path(directory)
        kube_file = state / 'kubeconfig'
        kube_file.touch(mode=0o600)
        c['kubeconfig'] = str(kube_file)
        ca = b'reviewed-seed-ca-fixture'
        fingerprint = hashlib.sha256(ca).hexdigest()
        uid = '5c6f7af3-9049-4a1b-9793-65c6c2b9fde0'
        (state / 'server-token').write_text('K10'+fingerprint+'::server:fixture-token\n')
        (state / 'server-token').chmod(0o600)
        proof = state / 'proof'
        proof.mkdir(mode=0o700)
        seed = c['nodes'][0]
        (proof / 'config-safe.txt').write_text('\n'.join([
            'node-name: '+seed['name'], 'node-ip: '+seed['vpnAddress'], 'bind-address: '+seed['vpnAddress'],
            'advertise-address: '+seed['vpnAddress'], 'cluster-cidr: '+c['podCIDR'], 'service-cidr: '+c['serviceCIDR'],
            'cluster-dns: '+c['clusterDNS'], 'flannel-iface: '+c['vpnInterface'], 'secrets-encryption: true',
            'disable:', '  - traefik', '  - servicelb', '']))
        (proof / 'datastore-check.txt').write_text('sqlite-only\n')
        (proof / 'ca-sha256.txt').write_text(fingerprint+'  server-ca.crt\n')
        for file in proof.iterdir(): file.chmod(0o600)
        actual = nodes(c)['items'][0]
        actual['metadata']['labels'] = {'node-role.kubernetes.io/control-plane': 'true'}
        actual['metadata']['resourceVersion'] = '12'
        actual['status']['nodeInfo'] = {'kubeletVersion': c['k3sVersion']}
        actual['spec'] = {'podCIDR': '10.52.0.0/24'}

        class SeedKube(MemoryKube):
            def __init__(self):
                super().__init__(c)
                self.objects[('nodes', None, None)] = {'items': [actual]}
                self.objects[('namespace', 'kube-system', None)] = {'metadata': {'uid': uid}}
                self.objects[('namespaces', None, None)] = {'items': [{'metadata': {'name': n}} for n in ('default', 'kube-system', 'kube-public', 'kube-node-lease', 'taskforge-old')]}
                self.objects[('service', 'kubernetes', 'default')] = {'spec': {'clusterIP': '10.53.0.1'}}
                self.objects[('service', 'kube-dns', 'kube-system')] = {'spec': {'clusterIP': c['clusterDNS']}}
                self.objects[('services', None, 'default')] = {'items': [{'metadata': {'name': 'kubernetes'}, 'spec': {'type': 'ClusterIP'}}]}
                self.objects[('services', None, 'kube-system')] = {'items': [{'metadata': {'name': 'kube-dns'}, 'spec': {'type': 'ClusterIP'}}]}
                self.objects[('deployments', None, 'kube-system')] = {'items': [
                    {'metadata': {'name': name}, 'status': {'readyReplicas': 1}}
                    for name in ('coredns', 'local-path-provisioner')]}
            def get(self, kind, name=None, namespace=None):
                if kind in ('pods', 'deployments', 'statefulsets', 'daemonsets', 'cronjobs', 'jobs', 'replicasets', 'services'):
                    return copy.deepcopy(self.objects.get((kind, name, namespace), {'items': []}))
                return super().get(kind, name, namespace)
            def run(self, *args, **kwargs):
                self.commands.append(args)
                if args[:2] == ('config', 'view'):
                    return json.dumps({'clusters': [{'cluster': {'server': c['apiEndpoint'], 'certificate-authority-data': base64.b64encode(ca).decode()}}]})
                return ''
        return c, state, SeedKube(), uid, fingerprint, proof

    def test_seed_adoption_rejects_foreign_or_active_resources_before_writes(self):
        with tempfile.TemporaryDirectory() as temporary:
            c, state, kube, uid, fingerprint, proof = self.seed_fixture(temporary)
            for bad_uid, bad_ca in (('2c6f7af3-9049-4a1b-9793-65c6c2b9fde0', fingerprint), (uid, '0'*64)):
                with self.assertRaises(ValueError):
                    tf.adopt_seed(c, state, kube, bad_uid, bad_ca, proof, ['taskforge-old'])
            kube.objects[('pods', None, 'taskforge-old')] = {'items': [{'metadata': {'name': 'old-db'}}]}
            with self.assertRaisesRegex(ValueError, 'non-system pods'):
                tf.adopt_seed(c, state, kube, uid, fingerprint, proof, ['taskforge-old'])
            self.assertFalse((state / 'cluster-binding.json').exists())
            self.assertFalse(any(args[0] == 'label' for args in kube.commands))

    def test_seed_adoption_rejects_unreviewed_system_workloads(self):
        with tempfile.TemporaryDirectory() as temporary:
            c, state, kube, uid, fingerprint, proof = self.seed_fixture(temporary)
            kube.objects[('daemonsets', None, 'kube-system')] = {'items': [{'metadata': {'name': 'foreign'}}]}
            with self.assertRaisesRegex(ValueError, 'unreviewed system daemonsets'):
                tf.adopt_seed(c, state, kube, uid, fingerprint, proof, ['taskforge-old'])
            self.assertFalse((state/'cluster-binding.json').exists())
            self.assertFalse(any(args[0] == 'label' for args in kube.commands))

    def test_seed_adoption_refuses_unreviewed_network_services(self):
        with tempfile.TemporaryDirectory() as temporary:
            c, state, kube, uid, fingerprint, proof = self.seed_fixture(temporary)
            kube.objects[('services', None, 'taskforge-old')] = {'items': [
                {'metadata': {'name': 'old-public-service'}, 'spec': {'type': 'NodePort'}}]}
            with self.assertRaisesRegex(ValueError, 'unreviewed services'):
                tf.adopt_seed(c, state, kube, uid, fingerprint, proof, ['taskforge-old'])
            self.assertFalse((state/'cluster-binding.json').exists())
            self.assertFalse(any(args[0] == 'label' for args in kube.commands))

    def test_seed_adoption_binds_exact_ca_uid_and_labels_only_reviewed_node(self):
        with tempfile.TemporaryDirectory() as temporary:
            c, state, kube, uid, fingerprint, proof = self.seed_fixture(temporary)
            tf.adopt_seed(c, state, kube, uid, fingerprint, proof, ['taskforge-old'])
            self.assertEqual(json.loads((state/'cluster-binding.json').read_text()), {'clusterId': c['clusterId'], 'kubeSystemUid': uid})
            labels = [args for args in kube.commands if args[0] == 'label']
            self.assertEqual(len(labels), 1)
            self.assertEqual(labels[0][1:3], ('node', 'taskforge-91'))
            self.assertIn('--resource-version=12', labels[0])

    def test_seed_adoption_refuses_unknown_namespaces_dns_and_unbound_token(self):
        with tempfile.TemporaryDirectory() as temporary:
            c, state, kube, uid, fingerprint, proof = self.seed_fixture(temporary)
            kube.objects[('namespaces', None, None)]['items'].append({'metadata': {'name': 'foreign'}})
            with self.assertRaisesRegex(ValueError, 'unreviewed namespaces'):
                tf.adopt_seed(c, state, kube, uid, fingerprint, proof, ['taskforge-old'])
            kube.objects[('namespaces', None, None)]['items'].pop()
            kube.objects[('configmap', 'coredns-custom', 'kube-system')] = {'data': {'old.server': 'forward old'}}
            with self.assertRaisesRegex(ValueError, 'custom DNS'):
                tf.adopt_seed(c, state, kube, uid, fingerprint, proof, ['taskforge-old'])
            kube.objects.pop(('configmap', 'coredns-custom', 'kube-system'))
            (state/'server-token').write_text('K10'+'f'*64+'::server:wrong\n')
            with self.assertRaisesRegex(ValueError, 'not bound'):
                tf.adopt_seed(c, state, kube, uid, fingerprint, proof, ['taskforge-old'])
            self.assertFalse((state/'cluster-binding.json').exists())
            self.assertFalse(any(args[0] == 'label' for args in kube.commands))

    def test_seed_adoption_refuses_stale_or_mismatched_server_proof(self):
        with tempfile.TemporaryDirectory() as temporary:
            c, state, kube, uid, fingerprint, proof = self.seed_fixture(temporary)
            file = proof/'config-safe.txt'
            os.utime(file, (1, 1))
            with self.assertRaisesRegex(ValueError, 'proof is stale'):
                tf.adopt_seed(c, state, kube, uid, fingerprint, proof, ['taskforge-old'])
            os.utime(file, None)
            (proof/'ca-sha256.txt').write_text('0'*64+'  server-ca.crt\n')
            with self.assertRaisesRegex(ValueError, 'host CA proof differs'):
                tf.adopt_seed(c, state, kube, uid, fingerprint, proof, ['taskforge-old'])
            (proof/'ca-sha256.txt').write_text(fingerprint+'  server-ca.crt\n')
            (proof/'datastore-check.txt').write_text('external-datastore\n')
            with self.assertRaisesRegex(ValueError, 'not verified'):
                tf.adopt_seed(c, state, kube, uid, fingerprint, proof, ['taskforge-old'])
            self.assertFalse(any(args[0] == 'label' for args in kube.commands))
    def test_multicluster_topology_cannot_enter_new_path(self):
        c = example()
        c['sites'] = [{'id': 'pc'}, {'id': 'site-b'}, {'id': 'site-c'}]
        with self.assertRaisesRegex(ValueError, 'Three separate'):
            config.validate(c)

    def test_shared_network_must_not_overlap_vpn_or_service_cidr(self):
        for field, value in (('podCIDR', '10.53.0.0/16'), ('serviceCIDR', '10.80.0.0/16')):
            c = example()
            c[field] = value
            with self.assertRaises(ValueError):
                config.validate(c)

    def test_mutable_image_cannot_be_a_release(self):
        with tempfile.TemporaryDirectory() as temporary:
            p = Path(temporary) / 'images.json'
            for tag in ('latest', 'cluster-v2', 'develop'):
                p.write_text(json.dumps({'front': 'ghcr.io/pivasya/taskforge-k3s-lab/front:' + tag}))
                with self.assertRaises(ValueError):
                    config.image_map(p)

    def test_adding_compute_only_node_does_not_change_control_plane_or_database_size(self):
        c = example()
        c['nodes'].append({'name': 'compute-4', 'vpnAddress': '10.80.0.5', 'sshHost': 'pivasya@10.80.0.5',
                           'roles': {'server': False, 'fullApi': False, 'compute': True, 'database': False}})
        validated = config.validate(c)
        self.assertEqual(sum(n['roles']['server'] for n in validated['nodes']), 3)
        self.assertEqual(sum(n['roles']['database'] for n in validated['nodes']), 3)
        actual = bootstrap.k3s_config(validated, validated['nodes'][-1], False)
        self.assertEqual(actual['server'], c['apiEndpoint'])
        self.assertNotIn('cluster-init', actual)
        self.assertNotIn('cluster-cidr', actual)

    def test_full_api_and_rating_worker_require_local_database(self):
        for role in ('fullApi', 'storageNode'):
            c = example()
            c['nodes'].append({'name': 'compute-4', 'vpnAddress': '10.80.0.5', 'sshHost': 'pivasya@10.80.0.5',
                               'roles': {'server': False, 'fullApi': role == 'fullApi', 'compute': True, 'database': False}})
            if role == 'storageNode': c['storageNode'] = 'compute-4'
            with self.assertRaisesRegex(ValueError, 'local database TServer'):
                config.validate(c)

    def test_bootstrap_initializes_only_first_server_with_same_network_flags(self):
        c = example()
        first = bootstrap.k3s_config(c, c['nodes'][0], True)
        second = bootstrap.k3s_config(c, c['nodes'][1], False)
        self.assertTrue(first['cluster-init'])
        self.assertNotIn('cluster-init', second)
        self.assertEqual(second['server'], c['apiEndpoint'])
        for flag in ('cluster-cidr', 'service-cidr', 'cluster-dns', 'cluster-domain', 'flannel-backend', 'secrets-encryption', 'disable'):
            self.assertEqual(first[flag], second[flag])
        self.assertEqual(first['flannel-iface'], c['vpnInterface'])
        self.assertNotIn('token', first)

    def test_single_server_uses_sqlite_and_nodes_can_use_distinct_vpn_interfaces(self):
        c = example()
        for node in c['nodes'][1:]:
            node['roles']['server'] = False
        c['nodes'][2]['vpnInterface'] = 'wg-taskforge-pc'
        c = config.validate(c)
        first = bootstrap.k3s_config(c, c['nodes'][0], True)
        agent = bootstrap.k3s_config(c, c['nodes'][2], False)
        self.assertNotIn('cluster-init', first)
        self.assertNotIn('server', first)
        self.assertEqual(first['flannel-iface'], 'wg-taskforge')
        self.assertEqual(agent['flannel-iface'], 'wg-taskforge-pc')
        self.assertEqual(agent['server'], c['apiEndpoint'])
        c['nodes'][2]['vpnInterface'] = 'not/a/device'
        with self.assertRaisesRegex(ValueError, 'Invalid node VPN interface'):
            config.validate(c)

    def test_invalid_per_node_ssh_port_is_rejected(self):
        for port in (0, 65536, '47391', True):
            c = example()
            c['nodes'][2]['sshPort'] = port
            with self.subTest(port=port), self.assertRaisesRegex(ValueError, 'Invalid node SSH port'):
                config.validate(c)

    def test_local_agent_requires_reviewed_hostname_vpn_and_no_old_k3s(self):
        c = example()
        node = c['nodes'][2]
        node['roles']['server'] = False
        node['local'] = True
        node['vpnInterface'] = 'wg-taskforge-pc'
        data = json.dumps([{'addr_info': [{'local': node['vpnAddress']}]}])
        with patch.object(bootstrap.socket, 'gethostname', return_value=node['name']), \
             patch.object(bootstrap.subprocess, 'check_output', return_value=data), \
             patch.object(bootstrap.Path, 'exists', return_value=False), \
             patch.object(bootstrap.shutil, 'which', return_value='/bin/fixture'):
            bootstrap.local_preflight(c, node)
            with patch.object(bootstrap.socket, 'gethostname', return_value='wrong-host'):
                with self.assertRaisesRegex(ValueError, 'hostname'):
                    bootstrap.local_preflight(c, node)
            with patch.object(bootstrap.Path, 'exists', return_value=True):
                with self.assertRaisesRegex(ValueError, 'Existing local K3s'):
                    bootstrap.local_preflight(c, node)

    def test_local_agent_install_uses_sudo_without_ssh(self):
        c = example()
        c['nodes'][1]['roles']['server'] = False
        node = c['nodes'][2]
        node['roles']['server'] = False
        node['local'] = True
        node['vpnInterface'] = 'wg-taskforge-pc'
        c = config.validate(c)
        with tempfile.TemporaryDirectory() as temporary:
            state = Path(temporary)
            kube_file = state/'kubeconfig'
            kube_file.touch(mode=0o600)
            c['kubeconfig'] = str(kube_file)
            token = state/'server-token'
            token.write_text('K10'+'a'*64+'::server:fixture\n')
            token.chmod(0o600)
            seen = []
            def execute(args, **kwargs):
                seen.append(args)
                self.assertEqual(args[:2], ['sudo', 'python3'])
                staged = Path(args[2]).parent
                self.assertEqual(json.loads((staged/'install.json').read_text())['vpnInterface'], 'wg-taskforge-pc')
                self.assertEqual((staged/'token').read_text(), token.read_text())
                return subprocess.CompletedProcess(args, 0)
            with patch.object(bootstrap, 'local_preflight') as local, \
                 patch.object(bootstrap, 'remote_preflight') as remote, \
                 patch.object(bootstrap.subprocess, 'run', side_effect=execute):
                bootstrap.install(c, state, node['name'])
            local.assert_called_once()
            remote.assert_not_called()
            self.assertEqual(len(seen), 1)

    def test_api_endpoint_server_is_bootstrapped_first_even_when_inventory_reordered(self):
        c = example()
        c['nodes'].reverse()
        self.assertEqual(bootstrap.bootstrap_server(c)['vpnAddress'], '10.80.0.1')

    def test_joining_nodes_receive_secure_token_after_first_server(self):
        c = example()
        c['nodes'][2]['vpnInterface'] = 'wg-taskforge-pc'
        c['nodes'][2]['sshPort'] = 47391
        with tempfile.TemporaryDirectory() as temporary:
            state = Path(temporary)
            c['kubeconfig'] = str(state / 'new-kubeconfig')
            uploaded_tokens = []
            uploaded_interfaces = []
            uploaded_ports = []
            calls = []
            def execute(args, **kw):
                calls.append(args)
                if args[0] == 'scp':
                    if args[-1].endswith('secure-server-token'):
                        Path(args[-1]).write_text('K10' + 'a' * 64 + '::server:' + 'b' * 64 + '\n')
                    elif args[-1] == c['kubeconfig']:
                        Path(args[-1]).write_text('private kubeconfig fixture')
                    else:
                        token = next(Path(p) for p in args[2:-1] if Path(p).name == 'token')
                        uploaded_tokens.append(token.read_text().strip())
                        installer_config = next(Path(p) for p in args[2:-1] if Path(p).name == 'install.json')
                        uploaded_interfaces.append(json.loads(installer_config.read_text())['vpnInterface'])
                        uploaded_ports.append(args[args.index('-P') + 1] if '-P' in args else None)
                return subprocess.CompletedProcess(args, 0)
            def capture(args, **kw):
                calls.append(args)
                return '/tmp/taskforge-enroll.ABCDEFGH\n' if args[0] == 'ssh' else 'default'
            with patch.object(bootstrap, 'remote_preflight') as preflight, patch.object(bootstrap.subprocess, 'run', side_effect=execute), \
                    patch.object(bootstrap.subprocess, 'check_output', side_effect=capture):
                bootstrap.install(c, state)
            self.assertEqual(len(uploaded_tokens), 3)
            self.assertFalse(uploaded_tokens[0].startswith('K10'))
            self.assertTrue(all(token.startswith('K10' + 'a' * 64 + '::server:') for token in uploaded_tokens[1:]))
            self.assertEqual(uploaded_interfaces, ['wg-taskforge', 'wg-taskforge', 'wg-taskforge-pc'])
            self.assertEqual(uploaded_ports, [None, None, '47391'])
            preflight.assert_any_call(c['nodes'][2]['sshHost'], 47391)
            for args in calls:
                if any(c['nodes'][2]['sshHost'] in str(arg) for arg in args):
                    option = '-P' if args[0] == 'scp' else '-p'
                    self.assertEqual(args[args.index(option) + 1], '47391')
            self.assertEqual((state / 'server-token').read_text().strip(), uploaded_tokens[-1])

    def test_preexisting_host_aborts_before_upload_or_install(self):
        c = example()
        with tempfile.TemporaryDirectory() as temporary, patch.object(bootstrap, 'remote_preflight', side_effect=ValueError('existing K3s')) as preflight, \
                patch.object(bootstrap.subprocess, 'run') as mutation:
            with self.assertRaisesRegex(ValueError, 'existing'):
                bootstrap.install(c, Path(temporary))
            mutation.assert_not_called()
            self.assertFalse((Path(temporary) / 'server-token').exists())
            preflight.assert_called_once()

    def test_one_of_three_old_cluster_nodes_is_not_a_valid_target(self):
        c = example()
        actual = nodes(c)
        actual['items'] = actual['items'][:1]
        with self.assertRaisesRegex(ValueError, 'inventory'):
            tf.verify_nodes(c, actual)

    def test_same_node_name_wrong_private_address_is_rejected(self):
        c = example()
        actual = nodes(c)
        actual['items'][0]['status']['addresses'][0]['address'] = '10.80.0.99'
        with self.assertRaisesRegex(ValueError, 'InternalIP'):
            tf.verify_nodes(c, actual)

    def test_same_nodes_from_a_different_cluster_id_are_rejected(self):
        c = example()
        actual = nodes(c)
        actual['items'][1]['metadata']['labels'][config.CLUSTER_LABEL] = 'foreign'
        with self.assertRaisesRegex(ValueError, 'different'):
            tf.verify_nodes(c, actual)

    def test_recreated_kubernetes_cluster_cannot_reuse_old_deployment_state(self):
        c = example()
        with tempfile.TemporaryDirectory() as temporary:
            state = Path(temporary)
            kube_file = state / 'kubeconfig'
            kube_file.touch(mode=0o600)
            c['kubeconfig'] = str(kube_file)
            tf.json_new(state / 'cluster-binding.json', {'clusterId': c['clusterId'], 'kubeSystemUid': 'prior-cluster-uid'})
            kube = MemoryKube(c)
            with self.assertRaisesRegex(ValueError, 'UID changed'):
                tf.guard(c, state, kube, initialize=True)
            self.assertEqual(kube.writes, [])

    def test_status_before_first_up_is_read_only(self):
        c = example()
        with tempfile.TemporaryDirectory() as temporary:
            state = Path(temporary)
            file = state / 'kubeconfig'
            file.touch(mode=0o600)
            c['kubeconfig'] = str(file)
            kube = MemoryKube(c)
            self.assertEqual(len(tf.guard(c, state, kube, allow_unbound=True)), 3)
            self.assertEqual(kube.writes, [])
            self.assertFalse((state / 'cluster-binding.json').exists())

    def test_foreign_namespace_cannot_be_relabeled_by_up(self):
        c = example()
        with tempfile.TemporaryDirectory() as temporary:
            state = Path(temporary)
            file = state / 'kubeconfig'
            file.touch(mode=0o600)
            c['kubeconfig'] = str(file)
            kube = MemoryKube(c)
            kube.objects[('namespace', c['namespace'], None)] = {'metadata': {'name': c['namespace']}}
            with self.assertRaisesRegex(ValueError, 'adopt'):
                tf.guard(c, state, kube, initialize=True)
            self.assertEqual(kube.writes, [])
            self.assertFalse((state / 'cluster-binding.json').exists())

    def test_existing_secret_cannot_be_rotated(self):
        c = example()
        kube = MemoryKube(c)
        kube.objects[('secret', 'taskforge-app-secrets', c['namespace'])] = {
            'metadata': {'annotations': {config.CLUSTER_LABEL: c['clusterId']}}, 'data': {'token': 'b2xk'}}
        with self.assertRaisesRegex(ValueError, 'rotation'):
            tf.ensure_secret(c, kube, 'taskforge-app-secrets', {'token': 'new'})
        self.assertEqual(kube.writes, [])

    def test_energy_credentials_are_separate_and_never_implicitly_rotated(self):
        c = example()
        kube = RolloutKube(c)
        with tempfile.TemporaryDirectory() as temporary:
            state = Path(temporary)
            tf.ensure_energy_secret(c, state, kube)
            path = state / 'energy-redis-credentials.json'
            self.assertEqual(path.stat().st_mode & 0o777, 0o600)
            self.assertEqual(len(json.loads(path.read_text())['password']), 64)
            self.assertEqual(len(kube.writes), 1)
            tf.ensure_energy_secret(c, state, kube)
            self.assertEqual(len(kube.writes), 1)
            path.unlink()
            with self.assertRaisesRegex(ValueError, 'no automatic rotation'):
                tf.ensure_energy_secret(c, state, kube)
            self.assertEqual(len(kube.writes), 1)

    def test_completed_migration_is_not_deleted_or_executed_again(self):
        c = example()
        kube = MemoryKube(c)
        job = {'kind': 'Job', 'metadata': {'name': 'migrate-identity-release1', 'namespace': c['namespace'],
                                         'annotations': {config.CLUSTER_LABEL: c['clusterId']}}}
        kube.objects[('Job', job['metadata']['name'], c['namespace'])] = {**job, 'status': {'succeeded': 1}}
        with tempfile.TemporaryDirectory() as temporary:
            path = Path(temporary) / 'jobs.json'
            path.write_text(json.dumps(job))
            tf.migrate(c, kube, path)
        self.assertEqual(kube.writes, [])
        self.assertEqual(kube.commands, [])

    def test_init_preserves_exported_identity_and_images(self):
        c = example()
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            source = root / 'bundle'
            source.mkdir()
            (source / 'cluster.json').write_text(json.dumps(c))
            images = {'front': 'ghcr.io/pivasya/taskforge-k3s-lab/front:' + 'a' * 40}
            (source / 'images.json').write_text(json.dumps(images))
            target = root / 'operator/cluster.json'
            tf.main(['--config', str(target), 'init', '--from', str(source / 'cluster.json')])
            self.assertEqual(json.loads(target.read_text())['clusterId'], c['clusterId'])
            self.assertEqual(json.loads((target.parent / 'images.json').read_text()), images)

    def test_export_is_deploy_only_and_can_render_without_application_source(self):
        c = example()
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            cfg = root / 'cluster.json'
            cfg.write_text(json.dumps(c))
            names = json.loads(subprocess.check_output(['node', '--input-type=module', '-e',
                "import {localImageNames} from './tools/k3s/local/generate.mjs';console.log(JSON.stringify(localImageNames('all-api')));"], cwd=tf.ROOT))
            images = root / 'images.json'
            images.write_text(json.dumps({name: f'ghcr.io/pivasya/taskforge-k3s-lab/{name}:' + 'a' * 40 for name in names}))
            bundle = root / 'k3s'
            with patch('schema_transition.validate_redis_migrations'):
                tf.export_bundle(c, cfg, images, bundle)
            self.assertFalse((bundle / 'services').exists())
            self.assertFalse((bundle / 'web').exists())
            self.assertTrue((bundle / 'infrastructure/k8s/taskforge-yugabyte/ysql_security.py').exists())
            subprocess.run([sys.executable, str(bundle / 'devops/cluster/tf.py'), '--config', str(cfg), '--images', str(images),
                            'render', str(root / 'rendered')], check=True, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
            all_resources = [v for filename in tf.STAGES for v in tf.resources(root / 'rendered' / filename)]
            self.assertGreater(len(all_resources), 70)
            self.assertTrue(all(tf.owned(c, value) for value in all_resources))
            self.assertEqual({v['metadata']['namespace'] for v in all_resources if v['metadata'].get('namespace')},
                             {c['namespace'], c['dbNamespace']})

    def test_export_from_dirty_operator_directory_never_packages_local_state(self):
        c = example()
        marker = 'DO_NOT_PACKAGE_OPERATOR_PRIVATE_STATE'
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            cfg = root / 'selected-cluster.json'
            cfg.write_text(json.dumps(c))
            source = root / 'source-tree'
            with patch('schema_transition.validate_redis_migrations'):
                tf.export_bundle(c, cfg, root / 'unused-images.json', source, code_only=True)
            operator = source / 'devops/cluster'
            # Reproduce the actual trigger: --config inside the source runtime
            # folder makes main create .operator.lock there during export.
            selected = operator / 'active-cluster.json'
            selected.write_text(json.dumps(c))
            contaminants = ('cluster.json', 'images.json', 'application-credentials.json',
                            'db-credentials.json', 'energy-redis-credentials.json', 'node-cache-redis-credentials.json', 'code-analyzer-private.pem', 'server-token',
                            'kubeconfig', 'cluster-binding.json', 'rendered/secrets.json',
                            'state/anything.json', '__pycache__/tf.pyc')
            for relative in contaminants:
                path = operator / relative
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_text(marker)
            (source / 'infrastructure/k8s/taskforge-yugabyte/cluster/private-backup.sql').write_text(marker)
            exported = root / 'bundle'
            with patch.object(tf, 'ROOT', source):
                tf.main(['--config', str(selected), 'export', str(exported), '--code-only'])
            self.assertTrue((operator / '.operator.lock').exists())
            for relative in (*contaminants, '.operator.lock', 'active-cluster.json'):
                self.assertFalse((exported / 'devops/cluster' / relative).exists(), relative)
            self.assertFalse((exported / 'infrastructure/k8s/taskforge-yugabyte/cluster/private-backup.sql').exists())
            self.assertTrue((exported / 'devops/cluster/tf.py').is_file())
            self.assertTrue((exported / 'infrastructure/k8s/taskforge-yugabyte/cluster/manage.py').is_file())
            for file in exported.rglob('*'):
                if file.is_file():
                    self.assertNotIn(marker.encode(), file.read_bytes(), str(file))
            manifest = json.loads((exported / 'bundle-manifest.json').read_text())['files']
            self.assertNotIn('devops/cluster/.operator.lock', manifest)
            self.assertNotIn('devops/cluster/application-credentials.json', manifest)

    def exercise_up(self, database_failure=False):
        c = example()
        c['sqlImages'] = {name: name + '@sha256:' + 'b' * 64 for name in ('postgres', 'mysql')}
        with tempfile.TemporaryDirectory() as temporary:
            state = Path(temporary)
            c['kubeconfig'] = str(state / 'kubeconfig')
            Path(c['kubeconfig']).touch(mode=0o600)
            cfg, images = state / 'cluster.json', state / 'images.json'
            cfg.write_text(json.dumps(c))
            names = json.loads(subprocess.check_output(['node', '--input-type=module', '-e',
                "import {localImageNames} from './tools/k3s/local/generate.mjs';console.log(JSON.stringify(localImageNames('all-api')));"], cwd=tf.ROOT))
            images.write_text(json.dumps({name: f'ghcr.io/pivasya/taskforge-k3s-lab/{name}:' + 'a' * 40 for name in names}))
            kube = RolloutKube(c)
            real_run = subprocess.run
            def execute(args, **kw):
                database_manager = str(tf.database_manager(c))
                if len(args) > 2 and args[1] == database_manager and args[2] in ('ensure', 'verify'):
                    kube.events.append(('database', args[2], ''))
                    if database_failure and args[2] == 'ensure':
                        raise ValueError('Database verification failed')
                    if args[2] == 'ensure':
                        kube.remember({'kind': 'ConfigMap', 'metadata': {'name': tf.database_state_name(c), 'namespace': c['dbNamespace'],
                            'annotations': {config.CLUSTER_LABEL: c['clusterId']}}, 'data': {'phase': 'ready'}})
                    return subprocess.CompletedProcess(args, 0)
                if len(args) > 2 and args[1] == database_manager and args[2] == 'schema-status':
                    current = {s: 'empty' for s in tf.SERVICES}
                    for job in kube.get('jobs', namespace=c['namespace'])['items']:
                        if job.get('status', {}).get('succeeded'):
                            current[job['metadata']['labels']['app'].removesuffix('-api')] = 'current'
                    return subprocess.CompletedProcess(args, 0, stdout=json.dumps(current).encode())
                return real_run(args, **kw)
            with patch.object(tf, 'Kube', return_value=kube), patch.object(tf.subprocess, 'run', side_effect=execute), \
                    patch.object(tf.shutil, 'which', side_effect=lambda name: '/usr/bin/' + name), \
                    patch('schema_transition.validate_redis_migrations'), patch.object(tf.storage, 'audit'):
                if database_failure:
                    with self.assertRaisesRegex(ValueError, 'Database verification'):
                        tf.up(c, cfg, state, images)
                else:
                    tf.up(c, cfg, state, images)
                    tf.up(c, cfg, state, images)
            return kube

    def test_up_integrates_render_secrets_database_and_exactly_once_migrations(self):
        kube = self.exercise_up()
        migrations = [e for e in kube.events if e[0] == 'create' and e[1] == 'Job']
        self.assertEqual(len(migrations), 10)
        self.assertFalse(any('minecraft-api' in e[2] for e in migrations))
        ensure = kube.events.index(('database', 'ensure', ''))
        first_workload = next(i for i, e in enumerate(kube.events) if e[0] == 'apply' and e[1] in ('Deployment', 'DaemonSet'))
        self.assertLess(ensure, first_workload)
        self.assertTrue(any(e[:2] == ('apply', 'DaemonSet') for e in kube.events))
        self.assertEqual(len([e for e in kube.events if e[:2] == ('database', 'verify')]), 2)

    def test_failed_database_check_stops_up_before_any_workload_or_migration(self):
        kube = self.exercise_up(database_failure=True)
        self.assertFalse(any(e[1] in ('Job', 'Deployment', 'DaemonSet') for e in kube.events if e[0] in ('create', 'apply')))


if __name__ == '__main__':
    unittest.main()
