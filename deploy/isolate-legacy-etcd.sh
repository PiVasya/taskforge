#!/usr/bin/env bash
# Move the single-member legacy Docker etcd's published ports off the K3s VPN IP.
set -Eeuo pipefail

[[ $(id -u) -eq 0 ]] || { echo 'Run as root.' >&2; exit 1; }
compose=/opt/taskforge/control/compose.sh
overlay=/opt/taskforge/control/cluster/compose.cluster.yaml
container=taskforge-prod-etcd-1
backup_dir=/root/taskforge-etcd-backups
[[ -r "$compose" && -f "$overlay" ]] || { echo 'Legacy Compose installation not found.' >&2; exit 1; }
[[ $(docker inspect -f '{{index .Config.Labels "com.docker.compose.service"}}' "$container") == etcd ]] || {
  echo 'Unexpected legacy etcd container.' >&2; exit 1;
}
docker exec "$container" etcdctl --endpoints=http://127.0.0.1:2379 member list -w json |
  python3 -c 'import json,sys; m=json.load(sys.stdin)["members"]; assert len(m)==1 and len(m[0].get("clientURLs",[]))>0, "Legacy etcd is not a running single-member cluster"'
docker exec "$container" etcdctl --endpoints=http://127.0.0.1:2379 endpoint health >/dev/null
curl --noproxy '*' -fsS --max-time 4 http://10.80.0.2:8008/primary >/dev/null
binding=$(bash "$compose" config --format json | python3 -c '
import json, sys
ports = json.load(sys.stdin)["services"]["etcd"].get("ports", [])
actual = {(int(p["target"]), p.get("protocol", "tcp").lower(), p.get("host_ip"), str(p["published"]))
          for p in ports}
isolated = {(2379, "tcp", "127.0.0.2", "2379"), (2380, "tcp", "127.0.0.2", "2380")}
original = {(2379, "tcp", "10.80.0.2", "2379"), (2380, "tcp", "10.80.0.2", "2380")}
if actual == isolated:
    print("isolated")
elif actual == original:
    print("original")
else:
    raise SystemExit("Unexpected legacy etcd port mappings; refusing to recreate container")
')
if [[ "$binding" == isolated ]]; then
  echo 'Legacy etcd ports are already isolated; PostgreSQL primary is healthy.'
  exit 0
fi
if ss -Htn state established '( sport = :2379 or sport = :2380 )' | grep -q .; then
  echo 'The published legacy etcd ports have active connections; inspect before isolation.' >&2
  exit 1
fi
install -d -m 0700 "$backup_dir"
backup=$(mktemp "$backup_dir/compose-cluster.XXXXXXXX.yaml")
cp -p "$overlay" "$backup"
restore() {
  cp -p "$backup" "$overlay"
  bash "$compose" up -d --no-deps --force-recreate --pull never etcd || true
  echo "Legacy Compose config restored from $backup; check etcd and Patroni." >&2
}
trap restore ERR
python3 - "$overlay" <<'PY'
from pathlib import Path
import sys
p = Path(sys.argv[1])
s = p.read_text()
for setting, target in (("CLIENT", 2379), ("PEER", 2380)):
    old = f'${{CLUSTER_ETCD_BIND:?render cluster node config}}:${{CLUSTER_ETCD_{setting}_PORT:-{target}}}:{target}'
    new = f'127.0.0.2:${{CLUSTER_ETCD_{setting}_PORT:-{target}}}:{target}'
    if s.count(old) != 1:
        raise ValueError(f'Unexpected legacy etcd {setting} port mapping')
    s = s.replace(old, new, 1)
p.write_text(s)
PY
bash "$compose" config --format json | python3 -c 'import json,sys; p=json.load(sys.stdin)["services"]["etcd"]["ports"]; assert len(p)==2 and all(x.get("host_ip")=="127.0.0.2" for x in p), "Incorrect etcd port isolation"'
bash "$compose" up -d --no-deps --force-recreate --pull never etcd
healthy=false
for _ in $(seq 1 30); do
  if docker exec "$container" etcdctl --endpoints=http://127.0.0.1:2379 endpoint health >/dev/null 2>&1 &&
      curl --noproxy '*' -fsS --max-time 3 http://10.80.0.2:8008/primary >/dev/null; then
    healthy=true
    break
  fi
  sleep 1
done
[[ "$healthy" == true ]] || { echo 'Legacy etcd or Patroni did not recover.' >&2; false; }
trap - ERR
echo "Legacy etcd and Patroni are healthy; Compose backup: $backup"
