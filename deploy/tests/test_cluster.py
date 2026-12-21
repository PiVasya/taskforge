import json
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from cluster import await_system, require_ready_control_planes, wait_ready, write_k3s_config


class ClusterTests(unittest.TestCase):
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
