import base64
import copy
import json
import subprocess
import sys
import tempfile
import unittest
from argparse import Namespace
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "mesh"))
from mesh import canonical, command_join, public_key, registry, render_wireguard


def key(number):
    return base64.b64encode(bytes([number]) * 32).decode()


def peer(number):
    return {"name": f"node-{number}", "vpnAddress": f"10.80.0.{number}", "publicKey": key(number),
            "endpoint": f"192.0.2.{number}:51820", "listenPort": 51820,
            "sshHost": f"root@192.0.2.{number}", "sshPort": 22, "mtu": 1420}


def mesh(count=4):
    return registry({"schemaVersion": 1, "clusterId": "11111111-2222-3333-4444-555555555555",
                     "clusterName": "taskforge", "interface": "wg-taskforge",
                     "coordinator": {"name": "node-1", "sshHost": "root@192.0.2.1", "sshPort": 22},
                     "generation": 1, "peers": [peer(i) for i in range(1, count + 1)]})


class MeshTests(unittest.TestCase):
    def test_every_node_gets_every_other_peer(self):
        reg = mesh(5)
        private = key(99)
        for own in reg["peers"]:
            rendered = render_wireguard(reg, private, own["name"])
            self.assertEqual(rendered.count("[Peer]"), 4)
            self.assertNotIn("AllowedIPs = 0.0.0.0/0", rendered)
            self.assertNotIn("Table = off", rendered)
            for other in reg["peers"]:
                if other["name"] != own["name"]:
                    self.assertIn("AllowedIPs = " + other["vpnAddress"] + "/32", rendered)

    def test_registry_needs_no_private_key_and_is_deterministic(self):
        reg = mesh()
        self.assertNotIn("PrivateKey", canonical(reg))
        self.assertNotIn("privateKey", canonical(reg))
        reversed_reg = copy.deepcopy(reg)
        reversed_reg["peers"].reverse()
        self.assertEqual(canonical(reg), canonical(reversed_reg))

    def test_rejects_duplicate_identity_and_unknown_fields(self):
        value = mesh()
        value["peers"][1]["vpnAddress"] = value["peers"][0]["vpnAddress"]
        with self.assertRaisesRegex(ValueError, "Duplicate mesh VPN"):
            registry(value)
        value = mesh()
        value["peers"][0]["privateKey"] = "must-not-be-here"
        with self.assertRaisesRegex(ValueError, "Unknown peer field"):
            registry(value)

    def test_rejects_default_route_and_invalid_wireguard_key(self):
        value = mesh()
        value["peers"][0]["vpnAddress"] = "0.0.0.0"
        with self.assertRaisesRegex(ValueError, "private IPv4"):
            registry(value)
        with self.assertRaisesRegex(ValueError, "public key"):
            public_key("not-a-key")

    def test_keepalive_is_opt_in_and_nat_only(self):
        reg = mesh(2)
        reg["peers"][1]["persistentKeepalive"] = 25
        rendered = render_wireguard(reg, key(99), "node-1")
        self.assertEqual(rendered.count("PersistentKeepalive"), 1)
        self.assertIn("PersistentKeepalive = 25", rendered)

    def test_failed_join_request_does_not_mark_node_as_joined(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            mesh_state = Namespace(
                registry_path=root / "registry.json",
                identity_path=root / "identity.json",
                new_key=lambda: key(9),
                install_self=lambda: None,
            )
            args = Namespace(name="node-9", vpn_address="10.80.0.9", endpoint=None,
                             listen_port=51820, ssh_host="root@192.0.2.9", ssh_port=22,
                             persistent_keepalive=None, mtu=1420, cluster_name="taskforge",
                             coordinator="root@192.0.2.1", coordinator_port=22)
            with patch("mesh.subprocess.run", side_effect=subprocess.CalledProcessError(255, "ssh")):
                with self.assertRaises(subprocess.CalledProcessError):
                    command_join(mesh_state, args)
            self.assertFalse(mesh_state.identity_path.exists())
            self.assertFalse(mesh_state.registry_path.exists())


if __name__ == "__main__":
    unittest.main()
