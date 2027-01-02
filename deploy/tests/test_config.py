import copy
import json
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from config import effective, labels, load

ROOT = Path(__file__).resolve().parents[2]


class ConfigTests(unittest.TestCase):
    def setUp(self):
        self.base = json.loads((ROOT / "deploy/cluster.example.json").read_text())
        # Keep the shared baseline at three voters; scale-specific cases add
        # further peers and primaries independently below.
        self.base["nodes"] = [node for node in self.base["nodes"] if node["name"] != "taskforge-244"]
        self.base["fileStoreNodes"] = [name for name in self.base["fileStoreNodes"]
                                      if name in {node["name"] for node in self.base["nodes"]}]

    def write(self, value):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        path = Path(directory.name) / "cluster.json"
        path.write_text(json.dumps(value))
        return load(path)

    def test_automatic_edge_requires_https_and_no_manual_ports(self):
        value = copy.deepcopy(self.base)
        value.update(publicUrl="https://stage.taskforge.example", publicEdge=True)
        self.assertTrue(self.write(value)["publicEdge"])
        for bad in [{"publicUrl": "http://127.0.0.1"}, {"publicUrl": "https://example.com:8443"},
                    {"publicEdge": {"node": "static"}}, {"gatewayProxyCidrs": ["10.80.0.2/32"]},
                    {"gatewayNodePort": 30080, "gatewayProxyCidrs": ["10.80.0.2/32"]}]:
            with self.assertRaises(ValueError):
                self.write({**value, **bad})

    def test_effective_roles_do_not_rewrite_configuration(self):
        c = self.write(copy.deepcopy(self.base))
        c["nodes"][1]["computeReplicas"] = {"python-runner": 4}
        c["nodes"][1]["draining"] = True
        runtime = effective(c)
        self.assertFalse(runtime["nodes"][1]["roles"]["fullApi"])
        self.assertFalse(runtime["nodes"][1]["roles"]["compute"])
        self.assertTrue(runtime["nodes"][1]["roles"]["database"])
        self.assertEqual(c["nodes"][1]["computeReplicas"], {"python-runner": 4})
        self.assertEqual(labels(c, c["nodes"][1])["taskforge.io/compute"], "false")

    def test_three_embedded_etcd_control_planes_and_fixed_namespaces(self):
        c = self.write(copy.deepcopy(self.base))
        self.assertEqual(sum(n["roles"]["controlPlane"] for n in c["nodes"]), 3)
        self.assertEqual({x["ip"] for x in c["apiAccess"] if x["port"] == 6443},
                         {n["vpnAddress"] for n in c["nodes"]})
        self.assertEqual(labels(c, c["nodes"][0])["taskforge.io/control-plane"], "true")

        value = copy.deepcopy(self.base)
        value["controlPlaneNode"] = "missing"
        with self.assertRaisesRegex(ValueError, "controlPlaneNode"):
            self.write(value)
        value = copy.deepcopy(self.base)
        value["nodes"][1]["roles"]["controlPlane"] = False
        with self.assertRaisesRegex(ValueError, "At least three embedded-etcd"):
            self.write(value)
        value = copy.deepcopy(self.base)
        value["namespace"] = "other"
        with self.assertRaisesRegex(ValueError, "taskforge-v2"):
            self.write(value)

    def test_embedded_etcd_control_planes_have_no_fixed_ceiling(self):
        value = copy.deepcopy(self.base)
        value["nodes"].append({"name": "etcd-4", "vpnAddress": "10.80.0.6",
                               "roles": {"controlPlane": True, "fullApi": False,
                                         "compute": False, "database": False}})
        c = self.write(value)
        self.assertEqual(sum(n["roles"]["controlPlane"] for n in c["nodes"]), 4)
        self.assertIn("10.80.0.6", {x["ip"] for x in c["apiAccess"] if x["port"] == 6443})
        for ordinal in range(5, 13):
            value["nodes"].append({"name": f"etcd-{ordinal}", "vpnAddress": f"10.80.1.{ordinal}",
                                   "roles": {"controlPlane": True, "fullApi": False,
                                             "compute": False, "database": False}})
        c = self.write(value)
        self.assertEqual(sum(n["roles"]["controlPlane"] for n in c["nodes"]), 12)
        self.assertEqual(len(c["apiAccess"]), 13)

    def test_bootstrap_is_a_voter_and_additional_compute_node_is_an_agent(self):
        value = copy.deepcopy(self.base)
        value["controlPlaneNode"] = "taskforge-176"
        value["apiEndpoint"] = "https://10.80.0.2:6443"
        c = self.write(value)
        self.assertEqual(c["controlPlaneNode"], "taskforge-176")

        value = copy.deepcopy(self.base)
        value["controlPlaneNode"] = "taskforge-176"
        value["nodes"][1]["roles"]["controlPlane"] = False
        with self.assertRaisesRegex(ValueError, "must be an embedded-etcd control-plane"):
            self.write(value)

        value = copy.deepcopy(self.base)
        value["nodes"].append({"name": "worker-1", "vpnAddress": "10.80.0.5",
                               "roles": {"controlPlane": False, "fullApi": False,
                                         "compute": True, "database": False}})
        c = self.write(value)
        self.assertFalse(c["nodes"][-1]["roles"]["controlPlane"])
        self.assertNotIn("10.80.0.5", {x["ip"] for x in c["apiAccess"]})
        self.assertEqual(labels(c, c["nodes"][-1])["taskforge.io/control-plane"], "false")

    def test_two_primaries_keep_a_separate_etcd_quorum(self):
        value = copy.deepcopy(self.base)
        value["nodes"] = value["nodes"][:3]
        value["nodes"][0]["roles"].update(fullApi=False, compute=False, database=False)
        value["storageNode"] = "taskforge-176"
        value["fileStoreNodes"] = ["taskforge-176", "fedora"]
        value["nodeScopedFileStores"] = True
        value["rabbitmqClaim"] = "rabbitmq-data-176"
        self.assertEqual(len(self.write(value)["nodes"]), 3)
        value["nodes"][2]["roles"].update(fullApi=False, database=False)
        with self.assertRaisesRegex(ValueError, "At least two PostgreSQL"):
            self.write(value)

    def test_full_api_primaries_and_no_mutable_installer_pin(self):
        value = copy.deepcopy(self.base)
        value["nodes"][2]["roles"]["database"] = False
        with self.assertRaisesRegex(ValueError, "enabled exactly on configured Full API"):
            self.write(value)
        value = copy.deepcopy(self.base)
        for ordinal in range(4, 9):
            value["nodes"].append({"name": f"database-{ordinal}", "vpnAddress": f"10.80.1.{ordinal}",
                                   "roles": {"controlPlane": False, "fullApi": True,
                                             "compute": False, "database": True}})
            value["fileStoreNodes"].append(f"database-{ordinal}")
        c = self.write(value)
        self.assertEqual(sum(n["roles"]["database"] for n in c["nodes"]), 8)
        value = copy.deepcopy(self.base)
        value["k3sInstallScriptSha256"] = "0" * 64
        with self.assertRaisesRegex(ValueError, "SHA-256"):
            self.write(value)

    def test_vpn_identity_is_unique_and_api_uses_control_plane(self):
        value = copy.deepcopy(self.base)
        value["nodes"][1]["vpnAddress"] = value["nodes"][0]["vpnAddress"]
        with self.assertRaisesRegex(ValueError, "Duplicate node VPN"):
            self.write(value)
        value = copy.deepcopy(self.base)
        value["apiEndpoint"] = "https://10.80.0.2:6443"
        with self.assertRaisesRegex(ValueError, "control-plane"):
            self.write(value)


if __name__ == "__main__":
    unittest.main()
