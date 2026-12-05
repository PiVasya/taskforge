#!/usr/bin/env bash
# Targeted local update; no API rebuild, database migration, credentials or PVC changes.
set -Eeuo pipefail
THIS="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$THIS/../../../.." && pwd)"
"$THIS/guard-local-context.sh"
NS=taskforge-k3s-lab
# This is an update, not a way to create a lab from scratch.
kubectl -n "$NS" get configmap/local-gateway-config deployment/local-gateway service/local-gateway >/dev/null
cd "$ROOT"
# Check the exact new image before modifying any Kubernetes resources.
IMAGE=$(node --input-type=module -e "import {GATEWAY_IMAGE} from './tools/k3s/local/generate.mjs'; console.log(GATEWAY_IMAGE)")
K3S_BIN=$(command -v k3s)
if ! sudo "$K3S_BIN" crictl inspecti "$IMAGE" >/dev/null 2>&1; then
  echo "Pulling gateway image: $IMAGE"
  sudo timeout 300 "$K3S_BIN" crictl pull "$IMAGE" || { echo 'BLOCKED: gateway image unavailable; existing Gateway was not changed.' >&2; exit 1; }
fi
node --input-type=module - <<'JS' | kubectl -n "$NS" apply -f -
import {buildLocalManifests} from './tools/k3s/local/generate.mjs';
const resources=buildLocalManifests('all-api').web.filter(r=>
 (r.kind==='ConfigMap' && r.metadata.name==='local-gateway-config') ||
 (r.kind==='Deployment' && r.metadata.name==='local-gateway'));
if(resources.length!==2 || resources.some(r=>r.metadata.namespace!=='taskforge-k3s-lab'))throw new Error('Unexpected gateway resource set');
process.stdout.write(resources.map(r=>JSON.stringify(r)).join('\n---\n')+'\n');
JS
# The config digest in the Pod template triggers a rollout only when needed.
kubectl -n "$NS" rollout status deployment/local-gateway --timeout=300s
"$THIS/verify-storage.sh" gateway
"$THIS/verify-gateway-http.sh"
echo 'SUCCESS: isolated gateway updated and verified; no other Deployment changed.'
