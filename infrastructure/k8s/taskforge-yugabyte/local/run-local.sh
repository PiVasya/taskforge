#!/usr/bin/env bash
set -Eeuo pipefail

# Fail closed if this kubeconfig points outside the dedicated LOCAL K3s.
"$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/guard-local-context.sh"
# Usage: TASKFORGE_LOCAL_K3S_ACK=local-development-only bash run-local.sh /path/to/patched/taskforge [core|all-api]
SOURCE="${1:-}"
PROFILE="${2:-core}"
[[ "${TASKFORGE_LOCAL_K3S_ACK:-}" == local-development-only ]] || { echo 'export TASKFORGE_LOCAL_K3S_ACK=local-development-only' >&2; exit 2; }
[[ -n "$SOURCE" && -f "$SOURCE/00_AI_READ_THIS_FIRST.md" ]] || { echo 'Point to a patched TaskForge source checkout' >&2; exit 2; }
[[ "$PROFILE" == core || "$PROFILE" == all-api ]] || { echo 'Choose core or all-api' >&2; exit 2; }
for cmd in kubectl node helm openssl; do command -v "$cmd" >/dev/null || { echo "Missing $cmd" >&2; exit 2; }; done
# Do not touch even the isolated lab cluster until the EF migration files exist.
command -v python3 >/dev/null || { echo "Missing python3" >&2; exit 2; }
python3 "$SOURCE/scripts/ci/check-database-table-ownership.py" || {
  echo "Generate and review Tasks/Solutions EF migrations before starting K3s." >&2
  exit 2
}
THIS="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
DB_MODE="${TASKFORGE_DB_MODE:-rf1}"
case "$DB_MODE" in
  rf1) "$THIS/guard-rf1-db.sh" ;;
  distributed-existing) python3 "$THIS/../distributed/manage.py" check-local ;;
  *) echo 'BLOCKED: unknown TASKFORGE_DB_MODE' >&2; exit 2 ;;
esac
# Resolve the current broker before changing its Pod template. Preserve its
# existing quorum-node name/PVC; an unavailable legacy identity fails closed.
TASKFORGE_RABBITMQ_NODENAME="$(python3 "$THIS/prepare-rabbitmq-identity.py")"
export TASKFORGE_RABBITMQ_NODENAME
RENDER="$(mktemp -d)"
trap 'rm -rf "$RENDER"' EXIT
if [[ "$PROFILE" == all-api ]]; then
  TASKFORGE_SQL_IMAGES="$(python3 "$THIS/prepare-sql-runtime.py")"
  export TASKFORGE_SQL_IMAGES
  # The guard above proves this is the dedicated single-node loopback cluster.
  # Permit only the real Kubernetes service IP and local node API endpoint(s),
  # since CNIs differ on whether policy is evaluated before or after DNAT.
  api_objects="$(kubectl -n default get service/kubernetes endpoints/kubernetes -o json)"
  api_nodes="$(kubectl get nodes -o json)"
  api_access="$(python3 - "$api_objects" "$api_nodes" <<'PYKUBE'
import ipaddress,json,sys
objects=json.loads(sys.argv[1])['items']
nodes=json.loads(sys.argv[2])['items']
if len(nodes)!=1: sys.exit('BLOCKED: Kubernetes telemetry requires the guarded single-node lab')
local={x['address'] for x in nodes[0]['status']['addresses'] if x['type']=='InternalIP'}
service=next(x for x in objects if x['kind']=='Service' and x['metadata']['name']=='kubernetes')
endpoints=next(x for x in objects if x['kind']=='Endpoints' and x['metadata']['name']=='kubernetes')
if service['spec'].get('type','ClusterIP')!='ClusterIP': sys.exit('BLOCKED: unexpected Kubernetes API service type')
ports=[p['port'] for p in service['spec']['ports'] if p.get('name')=='https']
if ports!=[443]: sys.exit('BLOCKED: unexpected Kubernetes API service port')
access=set()
for ip in service['spec'].get('clusterIPs') or [service['spec']['clusterIP']]:
    addr=ipaddress.ip_address(ip)
    if addr.is_unspecified: sys.exit('BLOCKED: invalid Kubernetes service IP')
    access.add((str(addr),443))
local_endpoints=0
for subset in endpoints.get('subsets',[]):
    for address in subset.get('addresses',[]):
        ip=address['ip']; addr=ipaddress.ip_address(ip)
        if ip not in local and not addr.is_loopback: sys.exit('BLOCKED: Kubernetes API endpoint is not the local node')
        for port in subset.get('ports',[]):
            if port.get('name')=='https' and port.get('protocol','TCP')=='TCP':
                access.add((str(addr),port['port'])); local_endpoints+=1
if not local_endpoints: sys.exit('BLOCKED: Kubernetes API has no verified local HTTPS endpoint')
print(json.dumps([{'ip':ip,'port':port} for ip,port in sorted(access)]))
PYKUBE
)"
  node "$SOURCE/tools/k3s/local/generate.mjs" "$PROFILE" "$RENDER" "$api_access"
else
  node "$SOURCE/tools/k3s/local/generate.mjs" "$PROFILE" "$RENDER"
fi
# Check the actual CRI cache, not the earlier Docker/import success message.
python3 "$THIS/check-image-cache.py" --storage --inventory "$RENDER/inventory.json"
# Never silently apply manifests from stale directories.
if [[ "$DB_MODE" == rf1 ]]; then
  "$THIS/install-db.sh"
  "$THIS/create-databases.sh"
  "$THIS/smoke-write.sh"
fi
"$THIS/init-secrets.sh"
if [[ "$PROFILE" == all-api ]]; then
  python3 "$THIS/init-execution-keys.py"
  python3 "$THIS/prepare-sql-runtime.py" --apply
fi
# Protect first adoption against a legacy replacement Pod starting under a new
# hostname between inspection and apply. Later pinned deployments need no stop.
python3 "$THIS/prepare-rabbitmq-identity.py" --quiesce "$TASKFORGE_RABBITMQ_NODENAME" >/dev/null
kubectl apply -f "$RENDER/01-infra.json.yaml"
energy_redis="$(cd "$SOURCE" && node --input-type=module -e 'import {energyRedisName} from "./tools/k3s/local/generate.mjs"; console.log(energyRedisName("rf1-lab"));')"
infra_deployments=(redis rabbitmq seaweedfs "$energy_redis")
if [[ "$PROFILE" == all-api ]]; then infra_deployments+=(sql-postgres sql-mysql); fi
echo 'Waiting for local infrastructure...'
for dep in "${infra_deployments[@]}"; do
  if ! kubectl -n taskforge-k3s-lab rollout status "deployment/$dep" --timeout=360s; then
    kubectl -n taskforge-k3s-lab get pods -o wide >&2 || true
    kubectl -n taskforge-k3s-lab describe "deployment/$dep" >&2 || true
    kubectl -n taskforge-k3s-lab get events --sort-by=.lastTimestamp | tail -30 >&2 || true
    exit 1
  fi
done
"$THIS/verify-storage.sh" direct
# Image GC can run during DB/infra startup. Check again before deleting any Jobs.
python3 "$THIS/check-image-cache.py" --storage --inventory "$RENDER/inventory.json"
# For a shared database, migrations must be performed once by the designated
# site/operator, not independently by every app deployment. The existing Job
# workflow is available only after an explicit coordination acknowledgment.
if [[ "$DB_MODE" == rf1 || "${TASKFORGE_DISTRIBUTED_MIGRATIONS_ACK:-}" == single-coordinator ]]; then
echo 'Applying one-shot EF migrations (existing data preserved).'
# Job pod templates are immutable. Recreate only COMPLETED sandbox migration Jobs
# on re-deploy so a new local image runs its latest EF migrations.
for db in identity education tasks solutions execution ai support minecraft files notifications observability; do
  if [[ "$PROFILE" == core ]]; then
    case "$db" in identity|education|tasks|solutions|execution) ;; *) continue ;; esac
  fi
  job="migrate-$db-api-lab1"
  if kubectl -n taskforge-k3s-lab get job "$job" >/dev/null 2>&1; then
    active="$(kubectl -n taskforge-k3s-lab get job "$job" -o jsonpath='{.status.active}')"
    [[ -z "$active" || "$active" == 0 ]] || { echo "Refusing to delete active migration Job $job" >&2; exit 3; }
    kubectl -n taskforge-k3s-lab delete job "$job" --wait=true
  fi
done
# Migrate ONE logical service database at a time. Running many concurrent EF
# DDL migrations against a tiny RF1 YSQL cluster can race on catalog metadata.
# The migration lock override is safe ONLY because each DB has one Job at a time.
for db in identity education tasks solutions execution ai support minecraft files notifications observability; do
  if [[ "$PROFILE" == core ]]; then
    case "$db" in identity|education|tasks|solutions|execution) ;; *) continue ;; esac
  fi
  job="migrate-$db-api-lab1"
  echo "Applying migration Job: $job"
  python3 - "$RENDER/02-migrations.json.yaml" "$job" <<'PYDB' | kubectl -n taskforge-k3s-lab apply -f -
import json,sys
objects=[json.loads(x) for x in open(sys.argv[1],encoding='utf-8').read().strip().split('\n---\n')]
for obj in objects:
    if obj['kind']=='Job' and obj['metadata']['name']==sys.argv[2]:
        print(json.dumps(obj))
        break
else:
    sys.exit('No manifest for requested migration Job '+sys.argv[2])
PYDB
  # A Never-pull container with a missing image cannot migrate. Do not spend
  # ten minutes waiting for a condition that cannot become true on its own.
  deadline=$((SECONDS + 600))
  until kubectl -n taskforge-k3s-lab wait --for=condition=complete "job/$job" --timeout=15s >/dev/null 2>&1; do
    if ! python3 "$THIS/check-image-cache.py" --migration "$job" || ((SECONDS >= deadline)); then
      kubectl -n taskforge-k3s-lab get pods -l "job-name=$job" -o wide >&2 || true
      kubectl -n taskforge-k3s-lab logs "job/$job" --tail=200 || true
      exit 1
    fi
  done
  echo "PASS: migration Job $job completed"
done
else
  echo 'Shared YSQL: skipping migration Jobs; schema must already match this release.'
fi
python3 "$THIS/check-image-cache.py" --storage --inventory "$RENDER/inventory.json"
kubectl -n taskforge-k3s-lab apply -f "$RENDER/03-apis.json.yaml"
kubectl -n taskforge-k3s-lab apply -f "$RENDER/04-web.json.yaml"
# Derive deployment names from the exact selected manifests. Previously all-api
# only restarted/checked the core subset, hiding failures in optional APIs.
python3 - "$RENDER/03-apis.json.yaml" "$RENDER/04-web.json.yaml" > "$RENDER/deployments.list" <<'PYDEP'
import json,sys
for path in sys.argv[1:]:
    for segment in open(path,encoding='utf-8').read().strip().split('\n---\n'):
        item=json.loads(segment)
        if item['kind']=='Deployment':
            print(item['metadata']['name'])
PYDEP
mapfile -t deployments < "$RENDER/deployments.list"
((${#deployments[@]})) || { echo 'No rendered deployments' >&2; exit 1; }
# Local builds use a mutable local tag; published builds use CI SHA tags.
# Restart all rendered deployments to apply rebuilt images and updated ConfigMaps.
for dep in "${deployments[@]}"; do
  kubectl -n taskforge-k3s-lab rollout restart "deployment/$dep"
done
stop_local_runtime() {
  if [[ "$PROFILE" == all-api ]]; then
    echo 'BLOCKED: stopping ONLY local runtime deployments after unsuccessful verification.' >&2
    kubectl -n taskforge-k3s-lab scale deployment -l taskforge.io/local-runtime=true --replicas=0 || echo 'WARNING: failed to stop local runtime; inspect the lab immediately.' >&2
  fi
}
for dep in "${deployments[@]}"; do
  echo "Checking deployment/$dep"
  if ! kubectl -n taskforge-k3s-lab rollout status "deployment/$dep" --timeout=600s; then
    kubectl -n taskforge-k3s-lab get pods || true
    stop_local_runtime
    exit 1
  fi
done
if [[ "$PROFILE" == all-api ]]; then
  # The Node Agent is a DaemonSet, not an API or a runtime Deployment.
  kubectl -n taskforge-k3s-lab rollout restart daemonset/taskforge-node-agent
  if ! kubectl -n taskforge-k3s-lab rollout status daemonset/taskforge-node-agent --timeout=180s; then
    stop_local_runtime
    exit 1
  fi
fi
if ! "$THIS/verify-storage.sh" gateway; then
  stop_local_runtime
  exit 1
fi
if [[ "$PROFILE" == all-api ]]; then
  if ! python3 "$THIS/verify-code-runtime.py"; then
    stop_local_runtime
    exit 1
  fi
fi
"$THIS/retire-language-workloads.sh"
echo
printf '%s\n' 'K3s starter deployed. In a new terminal run:' \
  '  kubectl -n taskforge-k3s-lab port-forward --address 127.0.0.1 svc/local-gateway 18080:8080' \
  'Open http://127.0.0.1:18080' \
  "Database mode: $DB_MODE"
