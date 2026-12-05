#!/usr/bin/env bash
set -Eeuo pipefail
# Read-only verification of cluster placement, default RF and YSQL peer visibility.
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
for cmd in kubectl python3; do command -v "$cmd" >/dev/null || { echo "Missing: $cmd" >&2; exit 2; }; done
"$HERE/guard-rf3-context.sh"
NAMESPACE="${YB_NAMESPACE:-taskforge-v2-db}"
RELEASE="tf-yugabyte-v2"
PREFIX="taskforge-v2-yb"
for component in yb-master yb-tserver; do
  pods="$(kubectl -n "$NAMESPACE" get pods -l "app.kubernetes.io/name=$component,release=$RELEASE" -o json)"
  ROLE="$component" PODS="$pods" python3 - <<'PY'
import json,os,sys
role=os.environ['ROLE']
items=json.loads(os.environ['PODS'])['items']
ready=lambda p: any(c.get('type')=='Ready' and c.get('status')=='True' for c in p.get('status',{}).get('conditions',[]))
active=[p for p in items if ready(p) and p.get('spec',{}).get('nodeName')]
nodes=[p['spec']['nodeName'] for p in active]
if len(items)!=3 or len(active)!=3 or len(set(nodes))!=3:
    sys.exit(f'ERROR: {role} has {len(active)} ready pods on {len(set(nodes))} physical nodes, require exactly 3 distinct nodes. Placement: {nodes}')
print(f'{role}: three ready pods on distinct nodes: {nodes}')
PY
done
python3 "$HERE/verify-replication.py" "$NAMESPACE" "$PREFIX" 3
count="$(kubectl -n "$NAMESPACE" exec "$PREFIX-yb-tserver-0" -c yb-tserver -- ysqlsh -h 127.0.0.1 -p 5433 -U yugabyte -d yugabyte -X -v ON_ERROR_STOP=1 -Atqc 'SELECT COUNT(*) FROM yb_servers()')"
[[ "$count" == '3' ]] || { echo "ERROR: YSQL sees $count tablet servers, expected 3" >&2; exit 1; }
echo 'PASS: default RF=3; 3 masters/3 tservers on 3 separate nodes; YSQL sees 3 data nodes.'
echo 'This verifies metadata/topology, NOT a destructive node-failure test; do that in an isolated lab.'
