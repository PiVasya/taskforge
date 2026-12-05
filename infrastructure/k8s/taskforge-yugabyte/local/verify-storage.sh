#!/usr/bin/env bash
set -Eeuo pipefail
THIS="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
"$THIS/guard-local-context.sh"
MODE="${1:-direct}"
case "$MODE" in direct|gateway) ;; *) echo 'Usage: verify-storage.sh [direct|gateway]' >&2; exit 2;; esac
NS=taskforge-k3s-lab
# Generate a distinct disposable Job on every run. Do not delete or adopt any
# pre-existing workload, Job, object store or persistent data.
JOB=$(python3 - "$THIS/s3-smoke.sh" "$MODE" <<'PY' | kubectl -n "$NS" create -f - -o name
import json,sys
from pathlib import Path
script,mode=sys.argv[1:]
secret='taskforge-s3-secrets'
def env(name,key):
    return {'name':name,'valueFrom':{'secretKeyRef':{'name':secret,'key':key}}}
print(json.dumps({'apiVersion':'batch/v1','kind':'Job','metadata':{'namespace':'taskforge-k3s-lab','generateName':'tf-s3-probe-'+mode+'-','labels':{'taskforge.io/use':'s3-probe'}},'spec':{'backoffLimit':0,'activeDeadlineSeconds':240,'ttlSecondsAfterFinished':600,'template':{'metadata':{'labels':{'app':'s3-probe'}},'spec':{'restartPolicy':'Never','automountServiceAccountToken':False,'containers':[{'name':'s3-probe','image':'docker.io/curlimages/curl:8.20.0','imagePullPolicy':'IfNotPresent','command':['/bin/sh','-ec',Path(script).read_text()], 'env':[env('AWS_ACCESS_KEY_ID','S3_ACCESS_KEY'),env('AWS_SECRET_ACCESS_KEY','S3_SECRET_KEY'),{'name':'S3_ENDPOINT','value':'http://seaweedfs:8333' if mode=='direct' else 'http://local-gateway:8080'},{'name':'S3_BUCKET','value':'taskforge-k3s-lab-files'},{'name':'S3_PROBE_MODE','value':mode}], 'securityContext':{'allowPrivilegeEscalation':False,'capabilities':{'drop':['ALL']},'runAsNonRoot':True,'runAsUser':10001,'runAsGroup':10001},'resources':{'requests':{'cpu':'10m','memory':'16Mi'},'limits':{'memory':'64Mi'}}}]}}}}))
PY
)
[[ "$JOB" == job.batch/tf-s3-probe-* || "$JOB" == job/tf-s3-probe-* ]] || { echo 'Unexpected probe Job identifier' >&2; exit 2; }
# Poll both terminal conditions so an image/pod error is not disguised by a wait.
for attempt in $(seq 1 85); do
  state=$(kubectl -n "$NS" get "$JOB" -o jsonpath='{range .status.conditions[?(@.status=="True")]}{.type}{" "}{end}')
  if [[ " $state " == *' Complete '* ]]; then
    kubectl -n "$NS" logs "$JOB"
    exit 0
  fi
  if [[ " $state " == *' Failed '* ]]; then break; fi
  sleep 3
done
kubectl -n "$NS" logs "$JOB" --tail=80 >&2 || true
kubectl -n "$NS" describe "$JOB" >&2 || true
kubectl -n "$NS" get pods -l "job-name=${JOB#*/}" -o wide >&2 || true
# Surface the actual Service/endpoint state without dumping Secret values or
# nginx access logs (which may contain signed object URLs).
for svc in seaweedfs local-gateway; do
  kubectl -n "$NS" get service "$svc" -o wide >&2 || true
  kubectl -n "$NS" get endpointslice -l "kubernetes.io/service-name=$svc" -o wide >&2 || true
  kubectl -n "$NS" get pods -l "app=$svc" -o wide >&2 || true
done
kubectl -n "$NS" get events --sort-by=.lastTimestamp | tail -25 >&2 || true
echo "FAIL: real S3 verification ($MODE)" >&2
exit 1
