#!/usr/bin/env bash
set -Eeuo pipefail
[[ "${TASKFORGE_YUGABYTE_LAB_ACK:-}" == yes-lab-only ]] || { echo 'RF3 lab acknowledgement required' >&2; exit 2; }
[[ -n "${KUBECONFIG:-}" && -f "$KUBECONFIG" ]] || { echo 'Explicit dedicated RF3 lab KUBECONFIG required' >&2; exit 2; }
[[ "${YB_NAMESPACE:-taskforge-v2-db}" == taskforge-v2-db ]] || { echo 'RF3 lab must use the independent taskforge-v2-db namespace' >&2; exit 2; }
ns=$(kubectl get namespace taskforge-v2-db --ignore-not-found -o jsonpath='{.metadata.name}{"|"}{.metadata.labels.taskforge\.io/use}')
if [[ -z "$ns" && "${1:-}" == install ]]; then
  kubectl create namespace taskforge-v2-db --dry-run=client -o json | python3 -c 'import json,sys; v=json.load(sys.stdin); v["metadata"].setdefault("labels",{})["taskforge.io/use"]="k3s-v2-rf3-lab"; print(json.dumps(v))' | kubectl create -f -
elif [[ "$ns" != 'taskforge-v2-db|k3s-v2-rf3-lab' ]]; then
  echo 'Refusing missing or foreign RF3 namespace' >&2; exit 2
fi
