#!/usr/bin/env bash
# Guard explicit loopback diagnostics: only the annotated clean TaskForge namespace.
set -Eeuo pipefail
KUBECONFIG_PATH="${TASKFORGE_KUBECONFIG:-/var/lib/taskforge/kubeconfig}"
[[ -f "$KUBECONFIG_PATH" && ! -L "$KUBECONFIG_PATH" ]] || {
  echo 'BLOCKED: private TaskForge kubeconfig is missing or symlinked' >&2
  exit 2
}
identity="$(kubectl --kubeconfig "$KUBECONFIG_PATH" get namespace taskforge-v2 \
  -o jsonpath='{.metadata.annotations.taskforge\.io/cluster-id}')"
[[ "$identity" =~ ^[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}$ ]] || {
  echo 'BLOCKED: taskforge-v2 has no valid TaskForge cluster identity' >&2
  exit 2
}
