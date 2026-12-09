#!/usr/bin/env bash
set -Eeuo pipefail
THIS="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
"$THIS/guard-local-context.sh"
NS=taskforge-k3s-lab-db
PREFIX=taskforge-k3s-lab-yb
# Do not replace credentials for a previously adopted RF3 universe even if
# its DB namespace has become unavailable or was removed by another operator.
app_ns="$(kubectl get namespace taskforge-k3s-lab --ignore-not-found -o name)"
if [[ -n "$app_ns" ]]; then
  adopted="$(kubectl -n taskforge-k3s-lab get secret taskforge-db-connections --ignore-not-found -o jsonpath='{.metadata.annotations.taskforge\.io/yugabyte-universe}')"
  [[ -z "$adopted" ]] || { echo 'BLOCKED: app is bound to an existing distributed YugabyteDB' >&2; exit 3; }
fi
# A successful empty response is distinct from forbidden/unreachable Kubernetes.
existing="$(kubectl get namespace "$NS" --ignore-not-found -o name)"
if [[ -z "$existing" ]]; then exit 0; fi
# Inspect names only; never dump Helm or Kubernetes Secret contents.
objects="$(kubectl -n "$NS" get statefulsets,persistentvolumeclaims,secrets -o name)"
if [[ -z "$objects" ]]; then exit 0; fi
# An unavailable or partially initialized universe is NOT safe to overwrite.
if ! "$THIS/verify-db.sh"; then
  echo 'BLOCKED: existing YugabyteDB is not a verified RF1 lab; no RF1 upgrade or credential reset permitted. See distributed/README.md.' >&2
  exit 3
fi
address="$PREFIX-yb-master-0.$PREFIX-yb-masters.$NS.svc.cluster.local:7100"
masters="$(kubectl -n "$NS" exec "$PREFIX-yb-master-0" -c yb-master -- /home/yugabyte/bin/yb-admin --master_addresses "$address" list_all_masters)"
# Detect transitional universes with extra masters even when placement is RF1.
printf '%s\n' "$masters" | python3 -c '
import sys
lines=[x.split() for x in sys.stdin if x.strip()]
if len(lines)!=2 or lines[0][:2]!=["Master", "UUID"] or len(lines[1])<4 or lines[1][1]!=sys.argv[1] or lines[1][2:4]!=["ALIVE", "LEADER"]:
    sys.exit("BLOCKED: existing master membership is not exactly the local RF1 master")
' "$address"
echo 'PASS: existing DB is an isolated RF1 universe before mutation.'
