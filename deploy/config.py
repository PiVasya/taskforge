#!/usr/bin/env python3
"""Strict validation for the file-driven TaskForge K3s configuration."""
from __future__ import annotations

import copy
import ipaddress
import json
import re
import uuid
from pathlib import Path
from urllib.parse import urlsplit

ROOT = Path(__file__).resolve().parents[1]
DNS = re.compile(r"[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\Z")
HEX64 = re.compile(r"[a-f0-9]{64}\Z")
VERSION = re.compile(r"v\d+\.\d+\.\d+\+k3s\d+\Z")


def require(value, message):
    if not value:
        raise ValueError(message)


def dns(value, field):
    require(isinstance(value, str) and DNS.fullmatch(value), f"Invalid {field}")
    return value


def load(path):
    source = Path(path).expanduser().resolve()
    c = json.loads(source.read_text(encoding="utf-8"))
    require(isinstance(c, dict) and c.get("schemaVersion") == 2, "Expected schemaVersion=2")
    require(str(uuid.UUID(c.get("clusterId", ""))) == c.get("clusterId"), "Invalid clusterId")
    dns(c.get("clusterName"), "clusterName")
    require(c.get("namespace") == "taskforge-v2", "Application namespace must be taskforge-v2")
    require(c.get("dbNamespace") == "taskforge-v2-db", "Database namespace must be taskforge-v2-db")
    require(VERSION.fullmatch(c.get("k3sVersion", "")), "k3sVersion must be an exact vX.Y.Z+k3sN version")
    require(HEX64.fullmatch(c.get("k3sInstallScriptSha256", "")) and
            c["k3sInstallScriptSha256"] != "0" * 64,
            "Set the reviewed SHA-256 of the K3s install script")
    require(re.fullmatch(r"[a-zA-Z0-9_.-]{1,15}", c.get("vpnInterface", "")), "Invalid vpnInterface")
    dns(c.get("releaseId"), "releaseId")
    require(len(c["releaseId"]) <= 24, "releaseId is too long")
    require(isinstance(c.get("clusterDomain"), str) and
            re.fullmatch(r"(?:[a-z0-9](?:[a-z0-9-]*[a-z0-9])?\.)+[a-z0-9-]+", c["clusterDomain"]),
            "Invalid clusterDomain")
    pod = ipaddress.ip_network(c.get("podCIDR"), strict=True)
    service = ipaddress.ip_network(c.get("serviceCIDR"), strict=True)
    require(pod.version == 4 and service.version == 4 and not pod.overlaps(service), "Invalid/overlapping cluster CIDRs")
    cluster_dns = ipaddress.ip_address(c.get("clusterDNS"))
    require(cluster_dns in service and cluster_dns != service.network_address, "clusterDNS must be inside serviceCIDR")
    nodes = c.get("nodes")
    require(isinstance(nodes, list) and len(nodes) >= 1, "Expected a non-empty node inventory")
    names, addresses = set(), set()
    for node in nodes:
        require(isinstance(node, dict), "Invalid node entry")
        dns(node.get("name"), "node name")
        require(node["name"] not in names, "Duplicate node name")
        names.add(node["name"])
        address = ipaddress.ip_address(node.get("vpnAddress"))
        require(address.version == 4 and address.is_private and not address.is_loopback and
                not address.is_unspecified and not address.is_multicast,
                "Node VPN addresses must be usable private IPv4")
        require(str(address) not in addresses, "Duplicate node VPN address")
        addresses.add(str(address))
        roles = node.get("roles")
        require(isinstance(roles, dict) and set(roles) == {"controlPlane", "fullApi", "compute", "database"} and
                all(type(v) is bool for v in roles.values()),
                "Each node needs explicit controlPlane/fullApi/compute/database roles")
        require(roles["database"] == roles["fullApi"],
                "PostgreSQL must be enabled exactly on configured Full API nodes")
        require(type(node.get("enabled", True)) is bool and type(node.get("draining", False)) is bool,
                "enabled/draining must be boolean")
        replicas = node.get("computeReplicas", {})
        require(isinstance(replicas, dict) and all(isinstance(k, str) and type(v) is int and 0 <= v <= 2147483647
                                                   for k, v in replicas.items()), "Invalid computeReplicas")
    require(c.get("controlPlaneNode") in names, "controlPlaneNode must name an existing node")
    bootstrap = next(n for n in nodes if n["name"] == c["controlPlaneNode"])
    require(bootstrap["roles"]["controlPlane"], "controlPlaneNode must be an embedded-etcd control-plane node")
    control_planes = sum(n["roles"]["controlPlane"] for n in nodes)
    require(control_planes >= 3,
            "At least three embedded-etcd control-plane nodes are required for HA")
    require(c.get("storageNode") in names, "storageNode must name an existing node")
    require(type(c.get("nodeScopedFileStores", False)) is bool, "nodeScopedFileStores must be boolean")
    require(isinstance(c.get("rabbitmqClaim", "rabbitmq-data"), str) and
            re.fullmatch(r"rabbitmq-data(?:-[a-z0-9][a-z0-9-]{0,47})?", c.get("rabbitmqClaim", "rabbitmq-data"))
            and not c.get("rabbitmqClaim", "rabbitmq-data").endswith("-"), "Invalid RabbitMQ claim name")
    file_store_nodes = c.get("fileStoreNodes", [n["name"] for n in nodes
                                                  if n["roles"]["fullApi"] or n["name"] == c["storageNode"]])
    require(isinstance(file_store_nodes, list) and len(file_store_nodes) == len(set(file_store_nodes)) and
            all(isinstance(name, str) and name in names for name in file_store_nodes),
            "fileStoreNodes must be a unique list of known nodes")
    require(c["storageNode"] in file_store_nodes and
            all(n["name"] in file_store_nodes for n in nodes if n["roles"]["fullApi"]),
            "fileStoreNodes must include storageNode and every full-API node")
    require(sum(n["roles"]["database"] for n in nodes) >= 2,
            "At least two PostgreSQL primary nodes are required for the full mesh")
    require(any(n["roles"]["fullApi"] for n in nodes), "At least one configured full-API node is required")
    database_config = c.get("database")
    require(isinstance(database_config, dict), "Database configuration is required")
    require(all(n["roles"]["database"] for n in nodes if n["roles"]["fullApi"]),
            "Every full-API node must own a local PostgreSQL primary")
    primary_bot = c.get("supportBotPrimaryNode")
    if primary_bot is not None:
        require(isinstance(primary_bot, str) and primary_bot in names and
                next(n for n in nodes if n["name"] == primary_bot)["roles"]["fullApi"],
                "supportBotPrimaryNode must name a configured full-API node")
    minecraft_enabled = c.get("minecraftEnabled", False)
    require(type(minecraft_enabled) is bool, "minecraftEnabled must be boolean")
    if minecraft_enabled:
        require(c.get("minecraftServerNode") in names,
                "minecraftServerNode must name an existing node when Minecraft is enabled")
    storage = next(n for n in nodes if n["name"] == c["storageNode"])
    require(storage["roles"]["fullApi"] and storage["roles"]["database"],
            "storageNode must be a Full API node with a PostgreSQL primary")
    endpoint = urlsplit(c.get("apiEndpoint", ""))
    require(endpoint.scheme == "https" and endpoint.port == 6443 and not endpoint.username and
            not endpoint.password and endpoint.path in ("", "/") and not endpoint.query and not endpoint.fragment,
            "apiEndpoint must be an HTTPS origin on port 6443")
    require(endpoint.hostname == bootstrap["vpnAddress"],
            "apiEndpoint must use the bootstrap control-plane VPN address")
    public = urlsplit(c.get("publicUrl", ""))
    require(public.scheme in ("http", "https") and public.hostname and not public.username and not public.password and
            not public.query and not public.fragment and public.path in ("", "/"), "publicUrl must be an origin")
    require(public.scheme == "https" or public.hostname in ("127.0.0.1", "localhost", "::1"),
            "Public HTTP is allowed only for a loopback lab origin")
    proxy_cidrs = c.get("gatewayProxyCidrs", [])
    require(isinstance(proxy_cidrs, list) and all(isinstance(item, str) for item in proxy_cidrs) and
            len(proxy_cidrs) == len(set(proxy_cidrs)), "gatewayProxyCidrs must be a unique string list")
    for item in proxy_cidrs:
        network = ipaddress.ip_network(item, strict=True)
        require(network.version == 4 and network.is_private, "gatewayProxyCidrs must be private IPv4 networks")
    if "gatewayNodePort" in c:
        require(type(c["gatewayNodePort"]) is int and 30000 <= c["gatewayNodePort"] <= 32767 and proxy_cidrs,
                "gatewayNodePort requires a valid port and gatewayProxyCidrs")
    require(type(c.get("publicEdge", False)) is bool, "publicEdge must be a boolean")
    if c.get("publicEdge"):
        require("gatewayNodePort" not in c and "gatewayVpnPort" not in c and not proxy_cidrs and
                public.scheme == "https" and public.port in (None, 443) and
                re.fullmatch(r"(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,63}", public.hostname),
                "publicEdge requires an HTTPS hostname without manual gateway ports or proxy ranges")
    database = c.get("database", {})
    require(database.get("engine") == "pgedge" and database.get("mode") == "new",
            "The only supported database topology is a new scalable pgEdge/Spock mesh with at least two primaries")
    dns(database.get("appName"), "database.appName")
    require(len(database["appName"]) <= 26, "database.appName is too long")
    for node in nodes:
        if node["roles"]["database"]:
            require(len(database["appName"] + "-" + node["name"] + "-rw") <= 63,
                    "PostgreSQL Service name exceeds 63 characters")
    result = copy.deepcopy(c)
    result["configPath"] = str(source)
    result["apiAccess"] = [{"ip": str(service.network_address + 1), "port": 443},
                           *[{"ip": n["vpnAddress"], "port": 6443} for n in nodes if n["roles"]["controlPlane"]]]
    return result


def effective(c):
    """Runtime roles disappear when disabled/draining; configured replicas remain intact."""
    result = copy.deepcopy(c)
    for node in result["nodes"]:
        node["configuredFullApi"] = node["roles"]["fullApi"]
        active = node.get("enabled", True) and not node.get("draining", False)
        node["roles"]["fullApi"] = node["roles"]["fullApi"] and active
        node["roles"]["compute"] = node["roles"]["compute"] and active
    return result


def node(c, name):
    matches = [n for n in c["nodes"] if n["name"] == name]
    require(len(matches) == 1, "Unknown node: " + name)
    return matches[0]


def labels(c, n):
    active = n.get("enabled", True) and not n.get("draining", False)
    result = {"taskforge.io/member": "true", "taskforge.io/cluster-id": c["clusterId"],
              "taskforge.io/control-plane": str(n["roles"]["controlPlane"]).lower(),
              "taskforge.io/full-api": str(n["roles"]["fullApi"] and active).lower(),
              "taskforge.io/compute": str(n["roles"]["compute"] and active).lower(),
              "taskforge.io/database": str(n["roles"]["database"]).lower()}
    return result


def load_images(path):
    data = json.loads(Path(path).expanduser().read_text(encoding="utf-8"))
    require(isinstance(data, dict) and data, "Image map must be a non-empty object")
    pattern = re.compile(r"ghcr\.io/pivasya/taskforge-k3s-lab/[a-z0-9-]+(?::[a-f0-9]{40}|@sha256:[a-f0-9]{64})\Z")
    for name, image in data.items():
        require(isinstance(name, str) and DNS.fullmatch(name) and isinstance(image, str) and pattern.fullmatch(image),
                "Every application image must be an immutable reviewed GHCR reference: " + str(name))
    return data
