#!/usr/bin/env python3
"""Render the actual example release and validate its closed-world boundaries."""
from __future__ import annotations

import json
from pathlib import Path
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[2]
GATEWAY_IMAGE = "docker.io/library/nginx:1.30.8-alpine"


def require(ok, issue):
    if not ok:
        raise AssertionError(issue)


def check():
    config = json.loads((ROOT / "deploy/cluster.example.json").read_text())
    root_markdown = {p.name for p in ROOT.iterdir() if p.is_file() and p.suffix.lower() in (".md", ".markdown")}
    require(root_markdown == {"00_AI_READ_THIS_FIRST.md"}, "Unexpected root documentation")
    require((ROOT / "apps/gateway/Dockerfile").read_text().splitlines()[0] == "FROM " + GATEWAY_IMAGE,
            "Gateway Dockerfile version differs from reviewed runtime")
    with tempfile.TemporaryDirectory(prefix="taskforge-clean-render-") as temp:
        output = Path(temp) / "release"
        subprocess.run([sys.executable, "deploy/cluster.py", "render", "--config", "deploy/cluster.example.json",
                        "--images", "deploy/images.example.json", "--output", str(output)], cwd=ROOT, check=True)
        desired = output / "desired"
        inventory = json.loads((desired / "inventory.json").read_text())
        resources = []
        for file in sorted(desired.glob("*.json.yaml")):
            resources.extend(json.loads(part) for part in file.read_text().strip().split("\n---\n") if part.strip())
    require(inventory["schemaVersion"] == 2, "Wrong desired schema")
    require(resources, "Empty release")
    identities = set()
    app_images = set(json.loads((ROOT / "deploy/images.example.json").read_text()).values())
    for item in resources:
        metadata = item["metadata"]
        identity = (item["apiVersion"], item["kind"], metadata.get("namespace"), metadata["name"])
        require(identity not in identities, "Duplicate desired identity: " + str(identity))
        identities.add(identity)
        require(item["kind"] != "Namespace" or metadata["name"] == "taskforge-v2", "Unexpected Namespace")
        if metadata.get("namespace"):
            require(metadata["namespace"] in ("taskforge-v2", "taskforge-v2-db"), "Desired object escapes TaskForge namespaces")
        require("taskforge-node-agent" not in json.dumps(item), "Node Agent returned")
        if item["kind"] == "Service":
            require(item["spec"].get("type", "ClusterIP") == "ClusterIP" and not item["spec"].get("externalIPs"),
                    "Public Service in default desired")
        if item["kind"] in ("Deployment", "DaemonSet", "Job"):
            pod = item["spec"]["template"]["spec"]
            require(not pod.get("hostNetwork") and not pod.get("hostPID") and not pod.get("hostIPC"),
                    "Host namespace exposure")
            require(not pod.get("hostPath"), "hostPath volume")
            require(pod.get("automountServiceAccountToken") is False, "Automatic API token")
            for container in [*pod.get("containers", []), *pod.get("initContainers", [])]:
                image = container["image"]
                require(not image.endswith(":latest") and not image.endswith(":develop"), "Mutable application image")
                require(not container.get("securityContext", {}).get("privileged"), "Privileged container")
                if image.startswith("ghcr.io/pivasya/taskforge-k3s-lab/"):
                    require(image in app_images, "Image outside explicit release map")
    require(len(resources) == len(identities) == len(inventory["resources"]), "Inventory/resources mismatch")
    deployments = [r for r in resources if r["kind"] == "Deployment"]
    caches = [r for r in deployments if r["metadata"]["name"].startswith("cache-redis-")]
    stores = [r for r in deployments if r["metadata"]["labels"].get("taskforge.io/file-store") == "true"]
    sync = [r for r in deployments if r["metadata"]["labels"].get("taskforge.io/file-control") == "sync"]
    cache_nodes = sum(node["roles"]["fullApi"] or node["roles"]["compute"] or
                      node["name"] == config["storageNode"] for node in config["nodes"])
    store_nodes = len(config["fileStoreNodes"])
    sync_pairs = store_nodes * (store_nodes - 1) // 2
    require(len(caches) == cache_nodes, "Expected exactly one node-local Redis per eligible node")
    require(len(stores) == store_nodes and len(sync) == sync_pairs,
            "Expected one SeaweedFS store per configured node and one sync pair per node pair")
    require(not any(r["kind"] == "Deployment" and r["metadata"]["name"] == "redis" for r in resources),
            "Legacy shared Redis returned")
    print(f"PASS: clean desired release, {len(resources)} unique resources, {len(caches)} caches, "
          f"{len(stores)} stores and {len(sync)} sync pairs, no node writer")


if __name__ == "__main__":
    try:
        check()
    except (AssertionError, OSError, subprocess.CalledProcessError, KeyError, ValueError) as exc:
        print("FAIL: K3s release boundaries:", exc, file=sys.stderr)
        raise SystemExit(1)
