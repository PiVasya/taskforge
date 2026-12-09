#!/usr/bin/env bash
set -Eeuo pipefail

# Fail closed if this kubeconfig points outside the dedicated LOCAL K3s.
THIS="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
"$THIS/guard-local-context.sh"
"$THIS/guard-rf1-db.sh"
# Actual YSQL write + independent read, safely isolated from TaskForge business tables.
NS="taskforge-k3s-lab-db"
POD=taskforge-k3s-lab-yb-yb-tserver-0
ysql() {
  kubectl -n "$NS" exec "$POD" -c yb-tserver -- ysqlsh -X -h 127.0.0.1 -p 5433 -U yugabyte -d yugabyte -v ON_ERROR_STOP=1 -qAtc "$1"
}
ysql 'CREATE TABLE IF NOT EXISTS public.taskforge_k3s_lab_write_probe (id INT PRIMARY KEY, checked_at TIMESTAMPTZ NOT NULL);'
# Compare the exact committed write, not just the existence of a row from a previous run.
written="$(ysql 'INSERT INTO public.taskforge_k3s_lab_write_probe (id, checked_at) VALUES (1, clock_timestamp()) ON CONFLICT (id) DO UPDATE SET checked_at=excluded.checked_at RETURNING extract(epoch from checked_at);')"
read_back="$(ysql 'SELECT extract(epoch from checked_at) FROM public.taskforge_k3s_lab_write_probe WHERE id=1;')"
[[ "$written" =~ ^[0-9]+(\.[0-9]+)?$ && "$read_back" == "$written" ]] || {
  echo 'ERROR: independent YSQL session did not read back the new probe value' >&2; exit 1;
}
# Verify actual tablet placement via the YSQL metadata view (GA in YB 2026.1).
# Do not infer tablet RF from the master flag or from the number of Pods.
replicas_sql="$(cat "$THIS/verify-probe-replicas.sql")"
counts="$(ysql "$replicas_sql")"
if [[ ! "$counts" =~ ^([1-9][0-9]*)\|([0-9]+)$ || "${BASH_REMATCH[1]}" != "${BASH_REMATCH[2]}" ]]; then
  echo "ERROR: probe tablets must all be RUNNING with exactly one replica and a leader; total|healthy=$counts" >&2
  exit 1
fi
echo "PASS: real write/read and RF=1 placement confirmed for all ${BASH_REMATCH[1]} probe tablet(s)."
