#!/usr/bin/env python3
"""Verify the checked-in pgEdge configuration renders a three-primary Spock mesh."""
from __future__ import annotations

import ast
import json
from pathlib import Path
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[2]
MANAGER = ROOT / "infrastructure/k8s/pgedge/cluster/manage.py"
CONFIG = ROOT / "devops/cluster/cluster.example.json"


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

    pg_edge = values["pgEdge"]
    nodes = pg_edge["nodes"]
    require(len(nodes) == 3, "the rendered topology must contain exactly three PostgreSQL primaries")
    names = [node["name"] for node in nodes]
    require(len(set(names)) == 3, "primary node names must be distinct")
    require(pg_edge["initSpock"] is True, "rendered values must enable Spock initialization")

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
            "database isolation policy must select exactly the three primaries")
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
    ), "the pgEdge policy must not retain Yugabyte YSQL TCP 5433")

    print("PASS: three single-instance PostgreSQL primaries, active Spock initialization, and isolated mesh policy.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
