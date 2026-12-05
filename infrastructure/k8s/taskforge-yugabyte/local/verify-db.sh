#!/usr/bin/env bash
set -Eeuo pipefail

# Fail closed if this kubeconfig points outside the dedicated LOCAL K3s.
THIS="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
"$THIS/guard-local-context.sh"
for cmd in kubectl python3; do command -v "$cmd" >/dev/null || { echo "Missing $cmd" >&2; exit 2; }; done
NAMESPACE="taskforge-k3s-lab-db"
RELEASE=tf-k3s-lab-yb
for COMPONENT in yb-master yb-tserver; do
  pods="$(kubectl -n "$NAMESPACE" get pods -l "app.kubernetes.io/name=$COMPONENT,release=$RELEASE" -o json)"
  PODS="$pods" ROLE="$COMPONENT" python3 - <<'PY'
import json,os,sys
p=json.loads(os.environ['PODS'])['items']
ready=[x for x in p if x.get('spec',{}).get('nodeName') and any(c.get('type')=='Ready' and c.get('status')=='True' for c in x.get('status',{}).get('conditions',[]))]
if len(p)!=1 or len(ready)!=1:sys.exit('ERROR: '+os.environ['ROLE']+' must have ONE Ready pod, got '+str(len(ready)))
print(os.environ['ROLE']+': Ready on '+ready[0]['spec']['nodeName'])
PY
done
T=taskforge-k3s-lab-yb-yb-tserver-0
python3 "$THIS/../db/verify-replication.py" "$NAMESPACE" taskforge-k3s-lab-yb 1
count="$(kubectl -n "$NAMESPACE" exec "$T" -c yb-tserver -- ysqlsh -h 127.0.0.1 -p 5433 -U yugabyte -d yugabyte -X -v ON_ERROR_STOP=1 -Atqc 'SELECT count(*) FROM yb_servers()')"
[[ "$count" == "1" ]] || { echo "ERROR: expected 1 YSQL data node, got $count" >&2; exit 1; }
version="$(kubectl -n "$NAMESPACE" exec "$T" -c yb-tserver -- ysqlsh -h 127.0.0.1 -p 5433 -U yugabyte -d yugabyte -X -v ON_ERROR_STOP=1 -Atqc 'SELECT version()')"
[[ "$version" == *-YB-* ]] || { echo 'ERROR: connected database does not identify as YugabyteDB YSQL' >&2; exit 1; }
echo 'PASS: one Ready master/tserver, default RF=1 and real YSQL connectivity.'
