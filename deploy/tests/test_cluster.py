import json
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import Mock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from cluster import (await_system, ensure_firewalld_pod_mesh, ensure_ufw_control_plane, k3s_wireguard_dropin, reconcile_core_dns, reconcile_node_labels, require_ready_control_planes,
                     wait_ready, write_k3s_config)
from kube import Kube


class ClusterTests(unittest.TestCase):
    def test_firewalld_allows_agent_control_ports_without_reload(self):
        c = {'podCIDR': '10.52.0.0/16', 'nodes': [
            {'name': 'a', 'vpnAddress': '10.80.0.1', 'roles': {'controlPlane': True}},
            {'name': 'b', 'vpnAddress': '10.80.0.2', 'roles': {'controlPlane': True}},
            {'name': 'worker', 'vpnAddress': '10.80.0.3', 'roles': {'controlPlane': False}},
        ]}
        calls = []
        def firewall(args, **kwargs):
            calls.append(args)
            if '--get-policies' in args: return 'taskforge-k3s-db'
            return ''
        with patch('cluster.shutil.which', return_value='/usr/bin/firewall-cmd'), \
             patch('cluster.subprocess.run', return_value=Mock(returncode=0, stdout='running')), \
             patch('cluster.run', side_effect=firewall):
            ensure_firewalld_pod_mesh(c)
        rules = [item for call in calls for item in call if item.startswith('--add-rich-rule=')]
        self.assertEqual(len(rules), 10)
        self.assertTrue(any('10.80.0.2/32' in rule and 'port="2379"' in rule for rule in rules))
        self.assertTrue(any('10.80.0.1/32' in rule and 'port="6443"' in rule for rule in rules))
        self.assertFalse(any('10.80.0.3/32' in rule for rule in rules))
        self.assertFalse(any('--reload' in call for call in calls))

    def test_control_plane_firewall_allows_only_configured_peers(self):
        nodes = [{'name': name, 'vpnAddress': ip, 'roles': {'controlPlane': cp}}
                 for name, ip, cp in [('a', '10.80.0.1', True), ('b', '10.80.0.2', True),
                                      ('c', '10.80.0.4', True), ('d', '10.80.0.6', True),
                                      ('worker', '10.80.0.7', False)]]
        c = {'vpnInterface': 'wg-taskforge', 'nodes': nodes}
        status = ('Status: active\n10.80.0.2 2379/tcp on wg-taskforge ALLOW 10.80.0.1\n'
                  '10.80.0.2 2380/tcp on wg-taskforge ALLOW 10.80.0.1\n')
        with patch('cluster.shutil.which', return_value='/usr/sbin/ufw'), \
             patch('cluster.subprocess.run', return_value=Mock(returncode=0, stdout=status)), \
             patch('cluster.run') as apply:
            ensure_ufw_control_plane(c, nodes[1])
        rules = [call.args[0] for call in apply.call_args_list]
        self.assertEqual(len(rules), 8)
        self.assertFalse(any('10.80.0.1' in rule and '2379' in rule for rule in rules))
        self.assertTrue(any('10.80.0.4' in rule and '2380' in rule for rule in rules))
        self.assertTrue(any('10.80.0.7' in rule and '6443' in rule for rule in rules))
        self.assertFalse(any('10.80.0.7' in rule and '2379' in rule for rule in rules))

    def test_k3s_units_follow_wireguard_restart_and_start_after_interface(self):
        dropin = k3s_wireguard_dropin("wg-taskforge")
        self.assertIn("Requires=wg-quick@wg-taskforge.service", dropin)
        self.assertIn("After=wg-quick@wg-taskforge.service", dropin)
        self.assertIn("PartOf=wg-quick@wg-taskforge.service", dropin)

    def test_core_dns_replicas_follow_active_api_nodes_and_exclude_etcd_only_nodes(self):
        c = {"nodes": [
            {"roles": {"fullApi": True, "compute": False}},
            {"roles": {"fullApi": True, "compute": False}},
            {"roles": {"fullApi": False, "compute": False}},
        ]}
        current = {"spec": {"replicas": 1, "template": {"spec": {"nodeSelector": {
            "kubernetes.io/os": "linux"}}}}, "status": {"readyReplicas": 1}}
        calls = []

        class FakeKube:
            def run(self, *args, **kwargs):
                calls.append((args, kwargs))
                if args[:5] == ("-n", "kube-system", "get", "deployment", "coredns"):
                    return json.dumps(current)
                if args[:5] == ("-n", "kube-system", "patch", "deployment", "coredns"):
                    patch = json.loads(args[-1])
                    current["spec"].update(patch["spec"])
                    current["status"]["readyReplicas"] = patch["spec"]["replicas"]
                    return "{}"
                if args[:5] == ("-n", "kube-system", "rollout", "status", "deployment/coredns"):
                    return "deployment \"coredns\" successfully rolled out"
                raise AssertionError(args)

        result = reconcile_core_dns(c, FakeKube())
        self.assertEqual(result, {"replicas": 2, "ready": 2})
        patch_call = next(args for args, _ in calls if args[:3] == ("-n", "kube-system", "patch"))
        patch = json.loads(patch_call[-1])
        self.assertEqual(patch["spec"]["replicas"], 2)
        self.assertEqual(patch["spec"]["template"]["spec"]["nodeSelector"], {
            "kubernetes.io/os": "linux", "taskforge.io/full-api": "true"})
        spread = patch["spec"]["template"]["spec"]["topologySpreadConstraints"]
        self.assertEqual(spread[0]["minDomains"], 2)
        self.assertEqual(spread[0]["topologyKey"], "kubernetes.io/hostname")

    def test_metadata_inventory_treats_null_items_as_an_empty_page(self):
        kube = Kube({"apiEndpoint": "https://10.80.0.1:6443"}, "/var/lib/taskforge/kubeconfig")
        with patch.object(kube, "api_request", return_value=(200, json.dumps({
                "kind": "PartialObjectMetadataList", "items": None, "metadata": None}).encode())):
            self.assertEqual(kube.list_metadata("v1", "configmaps", "kube-system", "ConfigMap"), [])

    def test_metadata_inventory_restores_concrete_kind_from_api_discovery(self):
        kube = Kube({"apiEndpoint": "https://10.80.0.1:6443"}, "/var/lib/taskforge/kubeconfig")
        metadata = {"name": "coredns", "uid": "uid-1"}
        payload = {"kind": "PartialObjectMetadataList", "items": [{"kind": "PartialObjectMetadata",
                   "metadata": metadata}], "metadata": {}}
        with patch.object(kube, "api_request", return_value=(200, json.dumps(payload).encode())):
            items = kube.list_metadata("v1", "deployments", "kube-system", "Deployment")
        self.assertEqual(items[0]["kind"], "Deployment")
        self.assertEqual(items[0]["name"], "coredns")

    def test_kubernetes_errors_identify_the_operation_without_dumping_stdin(self):
        with patch("kube.subprocess.run", return_value=type("Result", (), {
                "returncode": 1, "stdout": "", "stderr": "secret payload must stay hidden"})()):
            kube = Kube({}, "/var/lib/taskforge/kubeconfig")
            with self.assertRaisesRegex(ValueError,
                                        r"kubectl -n taskforge-v2 rollout status daemonset/front --timeout=10m") as error:
                kube.run("-n", "taskforge-v2", "rollout", "status", "daemonset/front", "--timeout=10m",
                         data="secret payload must stay hidden")
        self.assertNotIn("secret payload", str(error.exception))

    def test_kubernetes_errors_include_bounded_stderr_for_read_only_commands(self):
        detail = "deployment frontend exceeded its progress deadline"
        with patch("kube.subprocess.run", return_value=type("Result", (), {
                "returncode": 1, "stdout": "", "stderr": detail})()):
            kube = Kube({}, "/var/lib/taskforge/kubeconfig")
            with self.assertRaisesRegex(ValueError, "progress deadline"):
                kube.run("-n", "taskforge-v2", "rollout", "status", "deployment/frontend")

    def test_kubernetes_error_stderr_is_bounded(self):
        with patch("kube.subprocess.run", return_value=type("Result", (), {
                "returncode": 1, "stdout": "", "stderr": "x" * 1000})()):
            kube = Kube({}, "/var/lib/taskforge/kubeconfig")
            with self.assertRaises(ValueError) as error:
                kube.run("get", "pods")
        self.assertLessEqual(len(str(error.exception)), 600)

    def test_embedded_etcd_bootstrap_and_join_configs_are_distinct(self):
        root = Path(__file__).resolve().parents[2]
        c = json.loads((root / "deploy/cluster.example.json").read_text())
        with tempfile.TemporaryDirectory() as temporary:
            base = Path(temporary)
            k3s_root, state = base / "k3s", base / "state"
            with patch("cluster.K3S_ROOT", k3s_root), patch("cluster.STATE", state):
                write_k3s_config(c, c["nodes"][0], "server")
                bootstrap = (k3s_root / "config.yaml").read_text()
                bootstrap_token = (state / "k3s-token").read_text()
                write_k3s_config(c, c["nodes"][1], "server")
                joined = (k3s_root / "config.yaml").read_text()
                self.assertEqual(bootstrap_token, (state / "k3s-token").read_text())
                agent = {"name": "worker-1", "vpnAddress": "10.80.0.5",
                         "roles": {"controlPlane": False, "fullApi": False,
                                   "compute": True, "database": False}}
                write_k3s_config(c, agent, "agent")
                agent_config = (k3s_root / "config.yaml").read_text()

        self.assertIn("cluster-init: true", bootstrap)
        self.assertNotIn("server:", bootstrap)
        for address in ("10.80.0.1", "10.80.0.2", "10.80.0.4"):
            self.assertIn(address, bootstrap)
        self.assertIn('server: "https://10.80.0.1:6443"', joined)
        self.assertNotIn("cluster-init", joined)
        self.assertIn('node-name: "taskforge-176"', joined)
        self.assertIn('advertise-address: "10.80.0.2"', joined)
        self.assertIn('server: "https://10.80.0.1:6443"', agent_config)
        self.assertNotIn("cluster-init", agent_config)
        self.assertNotIn("bind-address", agent_config)
        self.assertNotIn("secrets-encryption", agent_config)
        for config in (bootstrap, joined, agent_config):
            self.assertNotIn('taskforge.io/full-api=', config)
            self.assertNotIn('taskforge.io/compute=', config)
            self.assertNotIn('taskforge.io/database=', config)
            self.assertIn('taskforge.io/member=true', config)

    def test_existing_mutable_node_roles_are_not_reset_by_deployment(self):
        root = Path(__file__).resolve().parents[2]
        c = json.loads((root / 'deploy/cluster.example.json').read_text())
        n = c['nodes'][0]
        from config import labels
        live_labels = labels(c, n)
        live_labels['taskforge.io/full-api'] = 'false' if live_labels['taskforge.io/full-api'] == 'true' else 'true'
        del live_labels['taskforge.io/compute']
        kube = Mock()
        kube.run.return_value = json.dumps({'items': [{'metadata': {'name': n['name'], 'labels': live_labels}}]})
        reconcile_node_labels(c, kube)
        args = kube.run.call_args_list[-1].args
        self.assertIn('taskforge.io/compute=' + labels(c, n)['taskforge.io/compute'], args)
        self.assertFalse(any(arg.startswith('taskforge.io/full-api=') for arg in args))

    def test_system_allowlist_waits_for_initial_k3s_convergence(self):
        with patch("cluster.audit_system", side_effect=[ValueError("not ready"), None]) as audit, \
                patch("cluster.time.sleep") as sleep:
            await_system(object())
        self.assertEqual(audit.call_count, 2)
        sleep.assert_called_once_with(3)

    def test_full_apply_requires_three_ready_etcd_members(self):
        root = Path(__file__).resolve().parents[2]
        c = json.loads((root / "deploy/cluster.example.json").read_text())
        items = [{"metadata": {"name": n["name"], "labels": {
            "node-role.kubernetes.io/control-plane": "true",
            "node-role.kubernetes.io/etcd": "true"}},
            "status": {"conditions": [{"type": "Ready", "status": "True"}]}}
            for n in c["nodes"]]

        class FakeKube:
            def run(self, *args, **kwargs):
                return json.dumps({"items": items})

        require_ready_control_planes(c, FakeKube())
        items[1]["metadata"]["labels"]["node-role.kubernetes.io/etcd"] = "false"
        with self.assertRaisesRegex(ValueError, "not an embedded-etcd K3s server"):
            require_ready_control_planes(c, FakeKube())
        items[1]["metadata"]["labels"]["node-role.kubernetes.io/etcd"] = "true"
        items.pop()
        with self.assertRaisesRegex(ValueError, "has not joined"):
            require_ready_control_planes(c, FakeKube())

    def test_migration_stage_does_not_wait_for_unapplied_workloads(self):
        with tempfile.TemporaryDirectory() as temporary:
            desired = Path(temporary)
            (desired / "inventory.json").write_text(json.dumps({"resources": [
                {"kind": "Job", "name": "migrate-tasks", "namespace": "taskforge-v2"},
                {"kind": "Deployment", "name": "future-api", "namespace": "taskforge-v2"}
            ]}))

            class FakeKube:
                def __init__(self):
                    self.calls = []

                def run(self, *args, **kwargs):
                    self.calls.append(args)
                    return ""

            kube = FakeKube()
            wait_ready({"namespace": "taskforge-v2"}, kube, desired, workloads=False)
            self.assertEqual(len(kube.calls), 1)
            self.assertIn("job/migrate-tasks", kube.calls[0])
            self.assertFalse(any("rollout" in call for call in kube.calls))

            wait_ready({"namespace": "taskforge-v2"}, kube, desired)
            self.assertTrue(any("rollout" in call and "deployment/future-api" in call
                                for call in kube.calls))


if __name__ == "__main__":
    unittest.main()
