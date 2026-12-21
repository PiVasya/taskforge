#!/usr/bin/env python3
"""Explicit, SSH-distributed WireGuard full mesh. Private keys never leave a node."""
from __future__ import annotations

import argparse
import base64
import copy
import hashlib
import ipaddress
import json
import os
import re
import shutil
import socket
import stat
import subprocess
import sys
import tempfile
import uuid
from pathlib import Path

NAME = re.compile(r"[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\Z")
IFACE = re.compile(r"[a-zA-Z0-9_.-]{1,15}\Z")
SSH = re.compile(r"(?:[a-zA-Z_][a-zA-Z0-9_.-]*@)?[a-zA-Z0-9][a-zA-Z0-9_.:-]*\Z")
HOST = re.compile(r"[a-zA-Z0-9](?:[a-zA-Z0-9_.:-]*[a-zA-Z0-9])?\Z")
SCHEMA = 1


def require(value, message):
    if not value:
        raise ValueError(message)


def endpoint(value):
    if value in (None, ""):
        return None
    require(isinstance(value, str) and value == value.strip() and len(value) <= 300, "Invalid endpoint")
    host, separator, port = value.rpartition(":")
    require(separator and host and port.isdigit() and 1 <= int(port) <= 65535, "Endpoint must be host:port")
    require(HOST.fullmatch(host.strip("[]")) is not None, "Invalid endpoint host")
    return value


def public_key(value):
    require(isinstance(value, str) and re.fullmatch(r"[A-Za-z0-9+/]{43}=", value or ""), "Invalid WireGuard public key")
    require(len(base64.b64decode(value, validate=True)) == 32, "Invalid WireGuard public key length")
    return value


def ssh_target(value, optional=True):
    if optional and value in (None, ""):
        return None
    require(isinstance(value, str) and SSH.fullmatch(value) and not value.startswith("-"), "Invalid SSH target")
    return value


def peer(value):
    require(isinstance(value, dict), "Invalid peer")
    require(set(value) <= {"name", "vpnAddress", "publicKey", "endpoint", "listenPort", "sshHost", "sshPort",
                           "persistentKeepalive", "mtu"}, "Unknown peer field")
    require(NAME.fullmatch(value.get("name", "")), "Invalid peer name")
    address = ipaddress.ip_address(value.get("vpnAddress"))
    require(address.version == 4 and address.is_private and not address.is_loopback and
            not address.is_unspecified and not address.is_multicast, "Peer VPN address must be usable private IPv4")
    value["vpnAddress"] = str(address)
    public_key(value.get("publicKey"))
    endpoint(value.get("endpoint"))
    require(type(value.get("listenPort")) is int and 1 <= value["listenPort"] <= 65535, "Invalid listenPort")
    ssh_target(value.get("sshHost"))
    require(type(value.get("sshPort", 22)) is int and 1 <= value.get("sshPort", 22) <= 65535, "Invalid SSH port")
    keepalive = value.get("persistentKeepalive")
    require(keepalive is None or (type(keepalive) is int and 5 <= keepalive <= 3600), "Invalid persistentKeepalive")
    require(type(value.get("mtu", 1420)) is int and 576 <= value.get("mtu", 1420) <= 9000, "Invalid MTU")
    return value


def registry(value):
    require(isinstance(value, dict) and value.get("schemaVersion") == SCHEMA, "Unsupported mesh registry")
    require(set(value) == {"schemaVersion", "clusterId", "clusterName", "interface", "coordinator", "generation", "peers"},
            "Invalid mesh registry fields")
    require(str(uuid.UUID(value.get("clusterId", ""))) == value.get("clusterId"), "Invalid mesh clusterId")
    require(NAME.fullmatch(value.get("clusterName", "")), "Invalid mesh clusterName")
    require(IFACE.fullmatch(value.get("interface", "")), "Invalid mesh interface")
    require(type(value.get("generation")) is int and value["generation"] >= 1, "Invalid mesh generation")
    coordinator = value.get("coordinator")
    require(isinstance(coordinator, dict) and set(coordinator) == {"name", "sshHost", "sshPort"}, "Invalid coordinator")
    require(NAME.fullmatch(coordinator.get("name", "")), "Invalid coordinator name")
    ssh_target(coordinator.get("sshHost"), optional=False)
    require(type(coordinator.get("sshPort")) is int and 1 <= coordinator["sshPort"] <= 65535, "Invalid coordinator SSH port")
    peers = value.get("peers")
    require(isinstance(peers, list) and 1 <= len(peers) <= 100, "Mesh supports 1..100 peers")
    peers = [peer(copy.deepcopy(p)) for p in peers]
    require(len({p["name"] for p in peers}) == len(peers), "Duplicate mesh peer name")
    require(len({p["vpnAddress"] for p in peers}) == len(peers), "Duplicate mesh VPN address")
    require(any(p["name"] == coordinator["name"] for p in peers), "Coordinator is not a mesh peer")
    value["peers"] = sorted(peers, key=lambda p: p["name"])
    return value


def canonical(value):
    return json.dumps(registry(copy.deepcopy(value)), sort_keys=True, indent=2) + "\n"


def render_wireguard(reg, private, self_name):
    reg = registry(copy.deepcopy(reg))
    require(re.fullmatch(r"[A-Za-z0-9+/]{43}=", private or ""), "Invalid private key format")
    own = [p for p in reg["peers"] if p["name"] == self_name]
    require(len(own) == 1, "This node is not present in the approved registry")
    own = own[0]
    lines = ["# Generated by taskforge-mesh; local private key is never distributed.",
             "[Interface]", f"PrivateKey = {private}", f"Address = {own['vpnAddress']}/32",
             f"ListenPort = {own['listenPort']}", f"MTU = {own.get('mtu', 1420)}"]
    for p in reg["peers"]:
        if p["name"] == self_name:
            continue
        lines += ["", f"# {p['name']}", "[Peer]", f"PublicKey = {p['publicKey']}",
                  f"AllowedIPs = {p['vpnAddress']}/32"]
        if p.get("endpoint"):
            lines.append(f"Endpoint = {p['endpoint']}")
        if p.get("persistentKeepalive") is not None:
            lines.append(f"PersistentKeepalive = {p['persistentKeepalive']}")
    return "\n".join(lines) + "\n"


def atomic(path, content, mode=0o600):
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    fd, temporary = tempfile.mkstemp(prefix="." + path.name + ".", dir=path.parent)
    try:
        os.fchmod(fd, mode)
        with os.fdopen(fd, "w", encoding="utf-8") as stream:
            stream.write(content)
            stream.flush()
            os.fsync(stream.fileno())
        os.replace(temporary, path)
    finally:
        if os.path.exists(temporary):
            os.unlink(temporary)


def private_file(path):
    path = Path(path)
    require(path.is_file() and not path.is_symlink(), "Missing private state/key")
    mode = stat.S_IMODE(path.stat().st_mode)
    require(mode == 0o600, "Private mesh state/key must have mode 0600")


class Mesh:
    def __init__(self, state_dir, config_dir):
        self.state = Path(state_dir)
        self.config = Path(config_dir)
        self.registry_path = self.state / "registry.json"
        self.identity_path = self.state / "identity.json"
        self.key_path = self.state / "wireguard-private.key"

    def identity(self):
        private_file(self.identity_path)
        value = json.loads(self.identity_path.read_text())
        require(isinstance(value, dict) and NAME.fullmatch(value.get("name", "")) and IFACE.fullmatch(value.get("interface", "")),
                "Invalid local mesh identity")
        return value

    def new_key(self):
        require(shutil.which("wg") is not None, "wireguard-tools is required")
        private = subprocess.check_output(["wg", "genkey"], text=True, timeout=10).strip()
        public = subprocess.check_output(["wg", "pubkey"], input=private, text=True, timeout=10).strip()
        public_key(public)
        atomic(self.key_path, private + "\n", 0o600)
        return public

    def install_self(self):
        source = Path(__file__).resolve()
        target = Path("/usr/local/libexec/taskforge-mesh")
        link = Path("/usr/local/sbin/taskforge-mesh")
        target.parent.mkdir(parents=True, exist_ok=True)
        temporary = target.with_name(".taskforge-mesh.tmp")
        shutil.copyfile(source, temporary)
        temporary.chmod(0o755)
        os.replace(temporary, target)
        if link.exists() or link.is_symlink():
            require(link.is_symlink() and link.resolve() == target, "Unexpected existing taskforge-mesh launcher")
        else:
            link.symlink_to(target)

    def local_registry(self):
        return registry(json.loads(self.registry_path.read_text()))

    def apply(self, reg):
        identity = self.identity()
        require(reg["interface"] == identity["interface"], "Registry interface differs from local identity")
        current = self.local_registry() if self.registry_path.exists() else None
        if current:
            require(current["clusterId"] == reg["clusterId"], "Refusing to replace another mesh cluster")
            require(reg["generation"] >= current["generation"], "Refusing older mesh generation")
            if reg["generation"] == current["generation"]:
                require(canonical(reg) == canonical(current), "Same mesh generation has different content")
        private_file(self.key_path)
        private = self.key_path.read_text().strip()
        content = render_wireguard(reg, private, identity["name"])
        path = self.config / (reg["interface"] + ".conf")
        atomic(path, content, 0o600)
        atomic(self.registry_path, canonical(reg), 0o600)
        active = subprocess.run(["ip", "link", "show", "dev", reg["interface"]], stdout=subprocess.DEVNULL,
                                stderr=subprocess.DEVNULL, check=False).returncode == 0
        if active:
            stripped = self.state / "wireguard-sync.conf"
            with open(stripped, "w", encoding="utf-8") as stream:
                subprocess.run(["wg-quick", "strip", str(path)], stdout=stream, check=True, timeout=15)
            stripped.chmod(0o600)
            subprocess.run(["wg", "syncconf", reg["interface"], str(stripped)], check=True, timeout=15)
            stripped.unlink(missing_ok=True)
        else:
            subprocess.run(["systemctl", "enable", "--now", "wg-quick@" + reg["interface"]], check=True, timeout=60)

    def distribute(self):
        reg = self.local_registry()
        failures = []
        for p in reg["peers"]:
            if p["name"] == self.identity()["name"]:
                continue
            if not p.get("sshHost"):
                failures.append(p["name"] + ":missing-sshHost")
                continue
            command = ["ssh", "-o", "BatchMode=yes", "-o", "ConnectTimeout=10", "-p", str(p.get("sshPort", 22)),
                       p["sshHost"], "sudo", "-n", "/usr/local/sbin/taskforge-mesh", "receive-registry"]
            result = subprocess.run(command, input=canonical(reg), text=True, stdout=subprocess.PIPE,
                                    stderr=subprocess.PIPE, timeout=45)
            if result.returncode:
                failures.append(p["name"] + ":ssh-or-remote-apply-failed")
        require(not failures, "Mesh registry saved locally, but distribution was incomplete: " + ", ".join(failures) +
                "; rerun distribute or sync on the affected node")


def make_peer(args, key):
    return peer({"name": args.name, "vpnAddress": args.vpn_address, "publicKey": key,
                 "endpoint": args.endpoint, "listenPort": args.listen_port, "sshHost": args.ssh_host,
                 "sshPort": args.ssh_port, "persistentKeepalive": args.persistent_keepalive, "mtu": args.mtu})


def command_init(mesh, args):
    require(not mesh.registry_path.exists() and not mesh.identity_path.exists(), "Mesh is already initialized")
    key = mesh.new_key()
    own = make_peer(args, key)
    reg = registry({"schemaVersion": SCHEMA, "clusterId": str(uuid.uuid4()), "clusterName": args.cluster_name,
                    "interface": args.interface, "coordinator": {"name": args.name, "sshHost": args.ssh_host,
                    "sshPort": args.ssh_port}, "generation": 1, "peers": [own]})
    atomic(mesh.identity_path, json.dumps({"name": args.name, "interface": args.interface}) + "\n")
    mesh.install_self()
    mesh.apply(reg)
    print("Initialized mesh as " + args.name + "; clusterId=" + reg["clusterId"])


def command_join(mesh, args):
    require(not mesh.registry_path.exists() and not mesh.identity_path.exists(), "Node already joined a mesh")
    key = mesh.new_key()
    own = make_peer(args, key)
    request = {"schemaVersion": SCHEMA, "clusterName": args.cluster_name, "peer": own}
    mesh.install_self()
    command = ["ssh", "-o", "BatchMode=yes", "-o", "ConnectTimeout=10", "-p", str(args.coordinator_port),
               args.coordinator, "sudo", "-n", "/usr/local/sbin/taskforge-mesh", "receive-request"]
    subprocess.run(command, input=json.dumps(request) + "\n", text=True, check=True, timeout=45)
    # A failed SSH request must remain retryable. Do not mark this host as joined
    # before the coordinator has actually accepted the public request over SSH.
    atomic(mesh.identity_path, json.dumps({"name": args.name, "interface": args.interface}) + "\n")
    print("Join request sent. The coordinator must explicitly approve " + args.name)


def command_receive_request(mesh, args):
    reg = mesh.local_registry()
    require(reg["coordinator"]["name"] == mesh.identity()["name"], "Only the coordinator can receive join requests")
    value = json.load(sys.stdin)
    require(isinstance(value, dict) and set(value) == {"schemaVersion", "clusterName", "peer"} and
            value["schemaVersion"] == SCHEMA and NAME.fullmatch(value.get("clusterName", "")), "Invalid join request")
    own = peer(value["peer"])
    require(value["clusterName"] == reg["clusterName"], "Join request is for another cluster")
    target = mesh.state / "requests" / (own["name"] + ".json")
    if target.exists():
        require(target.read_text() == json.dumps(value, sort_keys=True, indent=2) + "\n", "Join request already differs")
        return
    atomic(target, json.dumps(value, sort_keys=True, indent=2) + "\n", 0o600)
    print("Pending join request: " + own["name"])


def command_approve(mesh, args):
    reg = mesh.local_registry()
    require(reg["coordinator"]["name"] == mesh.identity()["name"], "Only the coordinator can approve join requests")
    request_path = mesh.state / "requests" / (args.name + ".json")
    request = json.loads(request_path.read_text())
    own = peer(request.get("peer"))
    require(own["name"] == args.name, "Request identity mismatch")
    require(all(p["name"] != own["name"] for p in reg["peers"]), "Peer name already approved")
    require(all(p["vpnAddress"] != own["vpnAddress"] for p in reg["peers"]), "Peer VPN address already approved")
    reg["peers"].append(own)
    reg["generation"] += 1
    mesh.apply(reg)
    request_path.unlink()
    mesh.distribute()
    print("Approved and distributed full-mesh generation " + str(reg["generation"]))


def command_receive_registry(mesh, args):
    mesh.apply(registry(json.load(sys.stdin)))


def command_sync(mesh, args):
    identity = mesh.identity()
    current = mesh.local_registry()
    coordinator = current["coordinator"]
    if coordinator["name"] == identity["name"]:
        mesh.distribute()
        return
    command = ["ssh", "-o", "BatchMode=yes", "-o", "ConnectTimeout=10", "-p", str(coordinator["sshPort"]),
               coordinator["sshHost"], "sudo", "-n", "/usr/local/sbin/taskforge-mesh", "show-registry"]
    raw = subprocess.check_output(command, text=True, timeout=45)
    mesh.apply(registry(json.loads(raw)))


def command_revoke(mesh, args):
    reg = mesh.local_registry()
    require(reg["coordinator"]["name"] == mesh.identity()["name"], "Only the coordinator can revoke")
    require(args.name != reg["coordinator"]["name"], "Cannot revoke the coordinator")
    require(any(p["name"] == args.name for p in reg["peers"]), "Unknown peer")
    reg["peers"] = [p for p in reg["peers"] if p["name"] != args.name]
    reg["generation"] += 1
    mesh.apply(reg)
    mesh.distribute()
    print("Revoked " + args.name + "; remaining peers removed it from WireGuard")


def add_peer_arguments(parser):
    parser.add_argument("--name", required=True)
    parser.add_argument("--vpn-address", required=True)
    parser.add_argument("--endpoint")
    parser.add_argument("--listen-port", type=int, default=51820)
    parser.add_argument("--ssh-host", required=True)
    parser.add_argument("--ssh-port", type=int, default=22)
    parser.add_argument("--persistent-keepalive", type=int)
    parser.add_argument("--mtu", type=int, default=1420)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--state-dir", default=os.environ.get("TASKFORGE_MESH_STATE", "/var/lib/taskforge/mesh"))
    parser.add_argument("--config-dir", default=os.environ.get("TASKFORGE_WG_CONFIG", "/etc/wireguard"))
    sub = parser.add_subparsers(dest="command", required=True)
    p = sub.add_parser("init"); add_peer_arguments(p)
    p.add_argument("--cluster-name", default="taskforge"); p.add_argument("--interface", default="wg-taskforge")
    p = sub.add_parser("join"); add_peer_arguments(p)
    p.add_argument("--cluster-name", default="taskforge"); p.add_argument("--interface", default="wg-taskforge")
    p.add_argument("--coordinator", required=True); p.add_argument("--coordinator-port", type=int, default=22)
    sub.add_parser("receive-request")
    p = sub.add_parser("approve"); p.add_argument("name")
    sub.add_parser("receive-registry")
    sub.add_parser("show-registry")
    sub.add_parser("distribute")
    sub.add_parser("sync")
    p = sub.add_parser("revoke"); p.add_argument("name")
    sub.add_parser("status")
    args = parser.parse_args(argv)
    try:
        require(os.geteuid() == 0, "Mesh commands must run as root")
        mesh = Mesh(args.state_dir, args.config_dir)
        if args.command == "init": command_init(mesh, args)
        elif args.command == "join": command_join(mesh, args)
        elif args.command == "receive-request": command_receive_request(mesh, args)
        elif args.command == "approve": command_approve(mesh, args)
        elif args.command == "receive-registry": command_receive_registry(mesh, args)
        elif args.command == "show-registry": sys.stdout.write(canonical(mesh.local_registry()))
        elif args.command == "distribute": mesh.distribute()
        elif args.command == "sync": command_sync(mesh, args)
        elif args.command == "revoke": command_revoke(mesh, args)
        elif args.command == "status":
            reg = mesh.local_registry()
            print(json.dumps({"clusterId": reg["clusterId"], "generation": reg["generation"],
                              "peers": [{"name": p["name"], "vpnAddress": p["vpnAddress"]} for p in reg["peers"]]}, indent=2))
        return 0
    except (ValueError, KeyError, OSError, subprocess.CalledProcessError, subprocess.TimeoutExpired, json.JSONDecodeError) as error:
        print("BLOCKED: " + (str(error) if isinstance(error, ValueError) else type(error).__name__), file=sys.stderr)
        return 2


if __name__ == "__main__":
    raise SystemExit(main())
