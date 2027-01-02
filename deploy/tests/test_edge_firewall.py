import sys
import unittest
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import edge_firewall as edge

CFG = dict(cluster="1dc4db4a-86bb-4515-b35a-daeac11771c4", vpn="10.80.0.4",
           interface="wg-taskforge", peers=["10.80.0.2"], cloudflare=["173.245.48.0/20"])


class EdgeFirewallTests(unittest.TestCase):
    def test_only_socket_owned_by_local_gateway_pod(self):
        lines = """LISTEN 0 511 10.80.0.4:80 0.0.0.0:* users:(("nginx",pid=100,fd=5))
LISTEN 0 511 10.80.0.4:443 0.0.0.0:* users:(("nginx",pid=101,fd=6))
LISTEN 0 511 91.149.153.106:443 0.0.0.0:* users:(("caddy",pid=102,fd=6))
LISTEN 0 511 10.80.0.4:30080 0.0.0.0:* users:(("nginx",pid=100,fd=7))"""
        groups = {"100": "/kubepods-pod111_222.slice/c.scope", "101": "/docker/other"}
        self.assertEqual(edge.listen_addresses(lines, {"111-222"}, groups.__getitem__), {("10.80.0.4", "80")})
        self.assertEqual(edge.listen_addresses(lines, set(), groups.__getitem__), set())

    def test_only_configured_wireguard_peers_and_cloudflare(self):
        self.assertEqual(edge.desired(CFG, {("10.80.0.4", "443"), ("192.168.0.6", "443"),
                                           ("93.184.216.34", "80")}, ["10.80.0.2/32", "10.80.0.6/32", "10.44.0.0/16"]),
                         {("10.80.0.2/32", "10.80.0.4", "443"), ("173.245.48.0/20", "93.184.216.34", "80")})

    def test_reconcile_preserves_existing_rules_and_removes_only_owned_entries(self):
        operator = "ufw allow from 173.245.48.0/20 to any port 80 proto tcp comment 'TaskForge Cloudflare web'"
        owned = "ufw allow in on wg-taskforge from 10.80.0.2 to 10.80.0.4 port 443 proto tcp comment 'tf-https-1dc4db4a-86b'"
        with patch.object(edge, "call", return_value=operator + "\n" + owned) as call:
            edge.ufw_rules(CFG, {("173.245.48.0/20", "93.184.216.34", "80"), ("10.80.0.2/32", "10.80.0.4", "443")})
            call.assert_called_once_with("ufw", "show", "added")
            call.reset_mock()
            edge.ufw_rules(CFG, set())
            self.assertEqual(call.call_count, 2)
            self.assertEqual(call.call_args.args, ("ufw", "--force", "delete", "allow", "in", "on", "wg-taskforge",
                                                   "from", "10.80.0.2", "to", "10.80.0.4", "port", "443", "proto", "tcp"))
