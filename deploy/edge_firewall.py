"""Reconcile narrowly scoped host rules for the local K3s public-https Pod."""
import ipaddress
import json
import os
from pathlib import Path
import re
import shlex
import shutil
import subprocess
import time

ROOT = Path("/var/lib/taskforge/edge-firewall")
UNIT = "taskforge-edge-firewall"
MARKER = "# Managed by TaskForge public-https"


def call(*args, optional=False):
    result = subprocess.run(args, text=True, stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=30)
    if result.returncode and not optional:
        raise RuntimeError(f"{args[0]} failed: {result.stderr[:220]}")
    return result.stdout.strip() if not result.returncode else ""


def listen_addresses(lines, pod_uids, cgroup):
    # A host process, Docker or a different Pod listening on 443 must never
    # trigger these rules. Only match the sockets of the selected K3s Pod.
    result = set()
    for line in lines.splitlines():
        fields = line.split()
        if len(fields) < 6:
            continue
        address, _, port = fields[3].rpartition(":")
        if port not in ("80", "443") or not re.fullmatch(r"[0-9.]+", address):
            continue
        for pid in re.findall(r'"nginx",pid=(\d+)', line):
            try:
                path = cgroup(pid).replace("_", "-")
            except (FileNotFoundError, ProcessLookupError):
                continue
            if any("pod" + uid in path for uid in pod_uids):
                result.add((str(ipaddress.IPv4Address(address)), port))
                break
    return result


def active(config, lines):
    if '"nginx",pid=' not in lines:
        return set()
    pods = json.loads(call("k3s", "crictl", "pods", "--label", "app=public-https", "--label",
                           "taskforge.io/cluster-id=" + config["cluster"], "-o", "json"))
    uids = {p["metadata"]["uid"] for p in pods["items"] if p["state"] == "SANDBOX_READY"
            and p["metadata"]["namespace"] == "taskforge-v2" and p["metadata"]["uid"]}
    return listen_addresses(lines, uids, lambda pid: Path("/proc", pid, "cgroup").read_text())


def desired(config, addresses, allowed):
    peers = {str(ipaddress.IPv4Network(net)) for net in allowed if net.endswith("/32") and ":" not in net
             and net.split("/")[0] in config["peers"]}
    result = set()
    for dest, port in addresses:
        if dest == config["vpn"]:
            sources = peers
        elif ipaddress.IPv4Address(dest).is_global and not ipaddress.IPv4Address(dest).is_multicast:
            sources = config["cloudflare"]
        else:
            continue
        for source in sources:
            result.add((source, dest, port))
    return result


def ufw_rules(config, targets):
    tag = "tf-https-" + config["cluster"][:12]
    existing = [shlex.split(line)[1:] for line in call("ufw", "show", "added").splitlines()
                if line.startswith("ufw allow ")]
    def rule(source, dest, port):
        iface = ["in", "on", config["interface"]] if dest == config["vpn"] else []
        return ["allow", *iface, "from", source.removesuffix("/32"), "to", dest, "port", port, "proto", "tcp"]
    wanted = {tuple(rule(*row)) for row in targets}
    for words in existing:
        if words[-2:] == ["comment", tag] and tuple(words[:-2]) not in wanted:
            call("ufw", "--force", "delete", *words[:-2])
    for words in sorted(wanted):
        # Keep any pre-existing operator rule as-is, including its comment.
        prefix = list(words)
        broad = list(words)
        broad[broad.index("to") + 1] = "any"
        if any(row[:len(words)] in (prefix, broad) for row in existing):
            continue
        call("ufw", "allow", *words[1:], "comment", tag)


def firewalld_rules(config, targets):
    state = ROOT / "installed.json"
    owned = {tuple(v) for v in json.loads(state.read_text())} if state.exists() else set()
    zone = call("firewall-cmd", "--get-default-zone")
    links = json.loads(call("ip", "-j", "-4", "addr", "show"))
    devices = {a["local"]: link["ifname"] for link in links for a in link.get("addr_info", [])}
    zones = {dest: (call("firewall-cmd", "--get-zone-of-interface=" + devices[dest], optional=True) or zone)
             for dest in {v[1] for v in targets} if dest in devices}
    wanted = {(zones[dest], f'rule priority="-12641" family="ipv4" source address="{src.removesuffix("/32")}" '
               f'destination address="{dest}" port port="{port}" protocol="tcp" accept')
              for src, dest, port in targets if dest in zones}
    def save():
        tmp = state.with_suffix(".tmp")
        tmp.write_text(json.dumps(sorted(owned)))
        tmp.replace(state)
    for z, rule in sorted(owned - wanted):
        if call("firewall-cmd", "--zone=" + z, "--query-rich-rule=" + rule, optional=True) == "yes":
            call("firewall-cmd", "--zone=" + z, "--remove-rich-rule=" + rule)
        owned.remove((z, rule))
        save()
    for z in {z for z, _ in wanted}:
        live = set(call("firewall-cmd", "--zone=" + z, "--list-rich-rules").splitlines())
        for zone_name, rule in sorted(wanted):
            if zone_name != z or rule in live:
                continue
            if call("firewall-cmd", "--zone=" + z, "--query-rich-rule=" + rule, optional=True) == "yes":
                continue
            call("firewall-cmd", "--zone=" + z, "--add-rich-rule=" + rule)
            owned.add((z, rule))
            save()


def reconcile(config):
    # Re-check immediately on socket/process changes. Avoid starting crictl
    # and both firewall clients on every tick of an unchanged host.
    lines = call("ss", "-H", "-4", "-ltnp", "( sport = :443 or sport = :80 )")
    snapshot = json.dumps([config, lines], sort_keys=True)
    cache = Path("/run/taskforge-edge-firewall.snapshot")
    if (cache.is_file() and 0 <= time.time() - cache.stat().st_mtime < 300
            and cache.read_text() == snapshot):
        return
    addresses = active(config, lines) if config["enabled"] else set()
    allowed = []
    if addresses:
        for line in call("wg", "show", config["interface"], "allowed-ips").splitlines():
            allowed.extend(line.split()[1:])
    targets = desired(config, addresses, allowed)
    if shutil.which("ufw") and call("ufw", "status").startswith("Status: active"):
        ufw_rules(config, targets)
    if shutil.which("firewall-cmd") and call("firewall-cmd", "--state", optional=True) == "running":
        firewalld_rules(config, targets)
    cache.write_text(snapshot)


def install(c, node):
    enabled = c.get("publicEdge", False)
    unit = Path("/etc/systemd/system") / UNIT
    if not enabled and not (ROOT / "config.json").exists():
        return
    root = Path(__file__).resolve().parent
    cf = (root / "runtime/cloudflare-real-ip.conf").read_text()
    networks = re.findall(r"^set_real_ip_from ([\d./]+);", cf, re.M)
    if not networks or not all(ipaddress.IPv4Network(x).is_global for x in networks):
        raise ValueError("Invalid Cloudflare peer inventory")
    config = dict(cluster=c["clusterId"], vpn=node["vpnAddress"], interface=c["vpnInterface"],
                  cloudflare=networks, enabled=enabled,
                  peers=[n["vpnAddress"] for n in c["nodes"] if n.get("enabled", True) and n["name"] != node["name"]])
    ROOT.mkdir(mode=0o700, parents=True, exist_ok=True)
    if ROOT.is_symlink() or ROOT.stat().st_uid or ROOT.stat().st_mode & 0o022:
        raise ValueError("Unsafe host firewall configuration directory")
    for suffix in [".service", ".timer"]:
        path = unit.with_suffix(suffix)
        if path.is_symlink() or path.exists() and not path.read_text().startswith(MARKER):
            raise ValueError("Unmanaged host firewall unit: " + str(path))
    service = f"""{MARKER}
[Unit]
Description=TaskForge Full API HTTP and HTTPS firewall rules
After=network-online.target firewalld.service ufw.service
[Service]
Type=oneshot
Environment=LC_ALL=C
ExecStart=/usr/bin/python3 -I {ROOT}/edge_firewall.py
TimeoutStartSec=180
NoNewPrivileges=yes
"""
    timer = f"""{MARKER}
[Unit]
Description=Follow local TaskForge HTTPS Pod placement
[Timer]
OnBootSec=15s
OnUnitInactiveSec=30s
AccuracySec=3s
[Install]
WantedBy=timers.target
"""
    for path, content in [(ROOT / "config.json", json.dumps(config)), (ROOT / "edge_firewall.py", Path(__file__).read_text()),
                          (unit.with_suffix(".service"), service), (unit.with_suffix(".timer"), timer)]:
        if not path.exists() or path.read_text() != content:
            tmp = path.with_suffix(path.suffix + ".tmp")
            tmp.write_text(content)
            tmp.replace(path)
    Path("/run/taskforge-edge-firewall.snapshot").unlink(missing_ok=True)
    call("systemctl", "daemon-reload")
    call("systemctl", "enable" if enabled else "disable", "--now", UNIT + ".timer")
    call("systemctl", "start", UNIT + ".service")


if __name__ == "__main__":
    os.umask(0o077)
    os.environ["LC_ALL"] = "C"
    reconcile(json.loads((ROOT / "config.json").read_text()))
