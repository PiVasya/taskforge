#!/usr/bin/env python3
"""Read-only verification of the effective default RF of an existing YB universe.

YB stores an explicit placement RF in the universe config, or uses the master's
replication_factor flag when numReplicas is unset (protobuf default zero).
Neither a Pod count nor a Helm value establishes the effective RF.
"""
import argparse
import json
import re
import subprocess
import sys


def positive_rf(value, source, *, allow_unset=False):
    if type(value) is int and value >= 0:
        rf = value
    elif isinstance(value, str) and re.fullmatch(r"[0-9]+", value):
        rf = int(value)
    else:
        raise ValueError(f"Invalid replication factor in {source}: {value!r}")
    if rf == 0 and not allow_unset:
        raise ValueError(f"Zero replication factor in {source}")
    return rf


def object_field(obj, name):
    value = obj.get(name, {})
    if not isinstance(value, dict):
        raise ValueError(f"Invalid universe config: {name} is not an object")
    return value


def configured_rf(config):
    if not isinstance(config, dict) or not any(
        isinstance(config.get(key), str) and config[key]
        for key in ("clusterUuid", "universeUuid")
    ):
        raise ValueError("Invalid universe config: missing cluster/universe UUID")
    info = object_field(config, "replicationInfo")
    live = object_field(info, "liveReplicas")
    # The lab has no read-replica cluster. Never silently accept extra copies.
    if info.get("readReplicas", []):
        raise ValueError("Unexpected read replica placement in the lab universe")
    return positive_rf(live.get("numReplicas", 0), "universe config", allow_unset=True)


def flag_rf(document):
    flags = document.get("flags") if isinstance(document, dict) else None
    if not isinstance(flags, list) or not all(isinstance(flag, dict) for flag in flags):
        raise ValueError("Invalid YB-Master varz JSON")
    matches = [flag for flag in flags if flag.get("name") == "replication_factor"]
    if len(matches) != 1:
        raise ValueError("YB-Master varz must contain exactly one replication_factor flag")
    return positive_rf(matches[0].get("value"), "YB-Master varz")


def read_json(args):
    try:
        output = subprocess.run(args, check=True, stdout=subprocess.PIPE, text=True, timeout=60).stdout
        return json.loads(output)
    except json.JSONDecodeError as exc:
        raise ValueError(f"Invalid JSON from {args[0]} {args[-1]}: {exc.msg}") from exc


def verify(namespace, prefix, expected, read=read_json):
    masters = [f"{prefix}-yb-master-{i}" for i in range(expected)]
    addresses = ",".join(f"{pod}.{prefix}-yb-masters.{namespace}.svc.cluster.local:7100" for pod in masters)
    config = read(["kubectl", "-n", namespace, "exec", masters[0], "-c", "yb-master", "--",
                   "/home/yugabyte/bin/yb-admin", "--master_addresses", addresses, "get_universe_config"])
    rf = configured_rf(config)
    if rf:
        if rf != expected:
            raise ValueError(f"Expected RF={expected}, universe placement config has RF={rf}")
        print(f"PASS: default RF={expected} (explicit universe placement)")
        return
    # No explicit placement RF is normal on a freshly initialized universe.
    # Query all running masters: a leadership change must not change the RF.
    for pod in masters:
        path = f"/api/v1/namespaces/{namespace}/pods/{pod}:7000/proxy/api/v1/varz"
        rf = flag_rf(read(["kubectl", "--request-timeout=30s", "get", "--raw", path]))
        if rf != expected:
            raise ValueError(f"Expected RF={expected}, {pod} runtime replication_factor={rf}")
    print(f"PASS: default RF={expected} (runtime replication_factor on all {len(masters)} YB-Master(s); no explicit placement RF)")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("namespace")
    parser.add_argument("prefix")
    parser.add_argument("expected", type=int, choices=(1, 3))
    args = parser.parse_args()
    try:
        verify(args.namespace, args.prefix, args.expected)
    except (ValueError, OSError, subprocess.SubprocessError) as exc:
        print(f"ERROR: cannot verify default RF={args.expected}: {exc}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
