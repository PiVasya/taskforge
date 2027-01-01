#!/usr/bin/env python3
"""Verify that the checked-in pgEdge configuration renders a scalable Spock mesh."""
from __future__ import annotations

import ast
import ipaddress
import json
from pathlib import Path
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[2]
MANAGER = ROOT / "deploy/database/manage.py"
CONFIG = ROOT / "deploy/cluster.example.json"
sys.path.insert(0, str(ROOT / "deploy/database"))
from security import SERVICES


def require(condition: bool, message: str) -> None:
    if not condition:
        raise SystemExit("FAIL: " + message)


def main() -> int:
    tree = ast.parse(MANAGER.read_text())
    values_function = next(
        node for node in tree.body
        if isinstance(node, (ast.FunctionDef, ast.AsyncFunctionDef))
        and node.name == "values"
    )
    pg_edge_dict = None
    for node in ast.walk(values_function):
        if not isinstance(node, ast.Dict):
            continue
        keys = [key.value if isinstance(key, ast.Constant) else None for key in node.keys]
        if "pgEdge" in keys:
            pg_edge_dict = node.values[keys.index("pgEdge")]
            break
    require(isinstance(pg_edge_dict, ast.Dict), "values() must return a pgEdge settings object")
    keys = [key.value if isinstance(key, ast.Constant) else None for key in pg_edge_dict.keys]
    require(keys.count("initSpock") == 1, "pgEdge.initSpock must be defined exactly once")
    init_value = pg_edge_dict.values[keys.index("initSpock")]
    require(isinstance(init_value, ast.Constant) and init_value.value is True,
            "pgEdge.initSpock must be true")

    with tempfile.TemporaryDirectory(prefix="taskforge-pgedge-render-") as output:
        subprocess.run(
            [sys.executable, str(MANAGER), "render", str(CONFIG), output],
            cwd=ROOT,
            check=True,
        )
        values = json.loads((Path(output) / "helm-values.json").read_text())
        policy = json.loads((Path(output) / "network-policy.json").read_text())

        # Exercise the next horizontal scale step too. This used to fail at
        # four primaries even though the runtime topology is additive.
        scaled_config = json.loads(CONFIG.read_text())
        primaries = [node["name"] for node in scaled_config["nodes"] if node["roles"]["database"]]
        require(len(primaries) >= 2, "the example must include at least two PostgreSQL primaries")
        pair_config = json.loads(CONFIG.read_text())
        for node in pair_config["nodes"]:
            if node["name"] not in primaries[:2]:
                node["roles"].update(database=False, fullApi=False)
        pair_path = Path(output) / "cluster-pair.json"
        pair_path.write_text(json.dumps(pair_config))
        pair_output = Path(output) / "pair"
        subprocess.run(
            [sys.executable, str(MANAGER), "render", str(pair_path), str(pair_output)],
            cwd=ROOT, check=True,
        )
        pair_values = json.loads((pair_output / "helm-values.json").read_text())
        require(sorted(n["name"] for n in pair_values["pgEdge"]["nodes"]) == sorted(primaries[:2]),
                "only the two Full API nodes may host PostgreSQL")
        existing_names = {node["name"] for node in scaled_config["nodes"]}
        existing_ips = {node["vpnAddress"] for node in scaled_config["nodes"]}
        probe_name = "scale-probe"
        suffix = 1
        while probe_name in existing_names:
            suffix += 1
            probe_name = f"scale-probe-{suffix}"
        probe_ip_value = int(ipaddress.ip_address("10.255.255.254"))
        for offset in range(len(existing_ips) + 1):
            probe_ip = str(ipaddress.ip_address(probe_ip_value - offset))
            if probe_ip not in existing_ips:
                break
        scaled_config["nodes"].append({
            "name": probe_name,
            "vpnAddress": probe_ip,
            "sshHost": f"pivasya@{probe_ip}",
            "roles": {"controlPlane": True, "fullApi": True, "compute": False, "database": True},
            "enabled": True,
            "draining": False,
        })
        scaled_config_path = Path(output) / "cluster-scaled.json"
        scaled_config_path.write_text(json.dumps(scaled_config))
        scaled_output = Path(output) / "scaled"
        subprocess.run(
            [sys.executable, str(MANAGER), "render", str(scaled_config_path), str(scaled_output)],
            cwd=ROOT,
            check=True,
        )
        scaled_values = json.loads((scaled_output / "helm-values.json").read_text())

    pg_edge = values["pgEdge"]
    nodes = pg_edge["nodes"]
    require(sorted(node["name"] for node in nodes) == sorted(primaries),
            "the rendered PostgreSQL nodes must match the configured primaries")
    names = [node["name"] for node in nodes]
    require(len(set(names)) == len(nodes), "primary node names must be distinct")
    require(pg_edge["initSpock"] is True, "rendered values must enable Spock initialization")

    scaled_nodes = scaled_values["pgEdge"]["nodes"]
    require(len(scaled_nodes) == len(nodes) + 1,
            "the rendered topology must accept an additional PostgreSQL primary")
    capacity = max(32, (len(scaled_nodes) - 1) * len(SERVICES) + 8)
    expected_capacity = {
        "max_wal_senders": str(capacity),
        "max_replication_slots": str(capacity),
        "max_logical_replication_workers": str(capacity),
        "max_active_replication_origins": str(capacity),
        "max_worker_processes": str(max(64, capacity + 16)),
    }
    for node in scaled_nodes:
        parameters = node["clusterSpec"]["postgresql"]["parameters"]
        require(all(parameters.get(key) == value for key, value in expected_capacity.items()),
                f'{node["name"]} must get replication limits derived from the {len(scaled_nodes)}-primary topology')

    cluster_names = []
    for node in nodes:
        spec = node["clusterSpec"]
        require(spec["instances"] == 1, f'{node["name"]} must have exactly one PostgreSQL instance')
        require(spec["imageName"] == "ghcr.io/pgedge/pgedge-postgres:18-spock5-standard",
                "all primaries must use the reviewed pgEdge PostgreSQL 18 image")
        parameters = spec["postgresql"]["parameters"]
        require(parameters.get("wal_level") == "logical", "logical WAL must be enabled")
        require(parameters.get("spock.enable_ddl_replication") == "on",
                "Spock DDL replication must be enabled")
        output_plugins = {
            item.strip()
            for item in parameters.get("output_plugin_libraries", "").split(",")
        }
        require({"pgoutput", "test_decoding", "spock_output"} <= output_plugins,
                "PostgreSQL 18.6+ must allow the Spock logical decoding output plugin")
        cluster_names.append(f'{pg_edge["appName"]}-{node["name"]}')

    spec = policy["spec"]
    selector_values = next(
        expression["values"]
        for expression in spec["podSelector"]["matchExpressions"]
        if expression.get("key") == "cnpg.io/cluster"
    )
    require(sorted(selector_values) == sorted(cluster_names),
            "database isolation policy must select exactly the configured primaries")
    database_peer_rules = [
        rule for rule in spec.get("egress", [])
        if any("namespaceSelector" in target for target in rule.get("to", []))
    ]
    require(any(
        any(port.get("protocol") == "TCP" and port.get("port") == 5432
            for port in rule.get("ports", []))
        for rule in database_peer_rules
    ), "Spock peer egress must allow PostgreSQL TCP 5432")
    require(not any(
        port.get("protocol") == "TCP" and port.get("port") == 5433
        for rule in spec.get("egress", [])
        for port in rule.get("ports", [])
    ), "the pgEdge policy must not expose TCP 5433")

    print(f"PASS: {len(nodes)} single-instance PostgreSQL primaries, active Spock initialization, and isolated mesh policy.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
