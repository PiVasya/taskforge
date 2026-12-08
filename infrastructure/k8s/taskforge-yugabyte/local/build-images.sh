#!/usr/bin/env bash
set -Eeuo pipefail

# Fail closed if this kubeconfig points outside the dedicated LOCAL K3s.
THIS="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
"$THIS/guard-local-context.sh"
# Build the exact patched sources locally, then import into K3s containerd.
# We DO NOT use stale develop images, and never push to GHCR.
ROOT="${1:-}"
PROFILE="${2:-core}"
IMPORT_ONLY=0
if (( $# > 3 )) || [[ -z "$ROOT" || ! -f "$ROOT/00_AI_READ_THIS_FIRST.md" || -n "${3:-}" && "${3:-}" != --import-only ]]; then
  echo 'Usage: build-images.sh /path/to/ALREADY_PATCHED/taskforge [core|all-api] [--import-only]' >&2; exit 2
fi
if [[ "${3:-}" == --import-only ]]; then IMPORT_ONLY=1; fi
[[ "$PROFILE" == core || "$PROFILE" == all-api ]] || { echo 'Invalid profile' >&2; exit 2; }
for cmd in docker k3s; do command -v "$cmd" >/dev/null || { echo "Missing $cmd" >&2; exit 2; }; done
# The Fedora installer explicitly selects the local Docker socket and can use
# sudo for builds without adding the developer to the root-equivalent docker group.
[[ "${TASKFORGE_LOCAL_DOCKER_HOST:-unix:///var/run/docker.sock}" == unix:///var/run/docker.sock ]] || { echo 'Only the local Docker socket is supported' >&2; exit 2; }
DOCKER=(docker --host unix:///var/run/docker.sock)
if [[ "${TASKFORGE_LOCAL_DOCKER_SUDO:-0}" == 1 ]]; then
  [[ "${TASKFORGE_LOCAL_DOCKER_HOST:-}" == unix:///var/run/docker.sock ]] || { echo 'Explicit local Docker socket required with sudo' >&2; exit 2; }
  DOCKER=(sudo "$(command -v docker)" --host "$TASKFORGE_LOCAL_DOCKER_HOST")
fi
"${DOCKER[@]}" info >/dev/null || { echo 'Docker daemon unavailable' >&2; exit 2; }
ROOT="$(cd "$ROOT" && pwd)"
cd "$ROOT"
# Refuse images built from source whose EF migrations still describe the old owners.
command -v python3 >/dev/null || { echo "Missing python3" >&2; exit 2; }
python3 "$ROOT/scripts/ci/check-database-table-ownership.py" || {
  echo "Generate and review Tasks/Solutions EF migrations before building images." >&2
  exit 2
}
python3 "$THIS/check-image-cache.py" --storage
PREFIX='ghcr.io/pivasya/taskforge-k3s-lab'
TAG='lab-local-v1'
images=(identity-api education-api tasks-api solutions-api execution-api rating-worker)
if [[ "$PROFILE" == all-api ]]; then
  images+=(ai-api support-api minecraft-api files-api notifications-api observability-api node-agent)
  # Use the same runtime inventory as the generator.
  mapfile -t runtime_images < <(node --input-type=module -e 'import {EXECUTION_IMAGES} from "./tools/k3s/local/generate.mjs"; console.log(EXECUTION_IMAGES.join("\n"))' )
  ((${#runtime_images[@]} == 10)) || { echo "Missing runtime inventory" >&2; exit 2; }
  images+=("${runtime_images[@]}")
fi
images+=(front)
if ((IMPORT_ONLY)); then
  echo 'RECOVERY: reusing existing local Docker images; source equality is not verified. Only use after a completed build of this checkout.'
  # Verify the full recovery source before importing any image.
  for name in "${images[@]}"; do
    image="$PREFIX/$name:$TAG"
    "${DOCKER[@]}" image inspect "$image" >/dev/null 2>&1 || { echo "BLOCKED: recovery image missing in Docker: $image; use a normal build or GHCR mode" >&2; exit 2; }
  done
fi
build(){
  local name="$1" dockerfile context image
  case "$name" in
    identity-api) dockerfile=services/identity/api/Dockerfile; context=. ;;
    education-api) dockerfile=services/education/api/Dockerfile; context=. ;;
    tasks-api) dockerfile=services/tasks/assignment-api/Dockerfile; context=. ;;
    solutions-api) dockerfile=services/solutions/api/Dockerfile; context=. ;;
    execution-api) dockerfile=services/execution/api/Dockerfile; context=. ;;
    rating-worker) dockerfile=services/solutions/rating-worker/Dockerfile; context=. ;;
    ai-api) dockerfile=services/ai/api/Dockerfile; context=. ;;
    support-api) dockerfile=services/support/api/Dockerfile; context=. ;;
    minecraft-api) dockerfile=services/minecraft/api/Dockerfile; context=. ;;
    files-api) dockerfile=services/files/api/Dockerfile; context=. ;;
    notifications-api) dockerfile=services/notifications/api/Dockerfile; context=. ;;
    observability-api) dockerfile=services/observability/api/Dockerfile; context=. ;;
    node-agent) context=services/node-agent; dockerfile="$context/Dockerfile" ;;
    sql-worker) context=services/execution/sql-worker; dockerfile="$context/Dockerfile" ;;
    execution-worker) dockerfile=services/execution/worker/Dockerfile; context=. ;;
    code-analyzer|image-analyzer) context="services/analyzers/$name"; dockerfile="$context/Dockerfile" ;;
    cpp-runner|csharp-runner|java-runner|python-runner|pascal-runner|javascript-runner) context="services/execution/runners/$name"; dockerfile="$context/Dockerfile" ;;
    front) dockerfile=apps/web/Dockerfile; context=apps/web ;;
    *) echo "Unknown image: $name" >&2; exit 2 ;;
  esac
  image="$PREFIX/$name:$TAG"
  if (( ! IMPORT_ONLY )); then
    echo "== BUILD $image =="
    (cd "$ROOT" && "${DOCKER[@]}" build -f "$dockerfile" -t "$image" "$context")
  fi
  # An unchanged image config (including its rootfs diff IDs) means K3s
  # already has the exact runnable image. Avoid copying large cached images.
  local docker_id cri_id
  docker_id="$("${DOCKER[@]}" image inspect --format '{{.Id}}' "$image")"
  if [[ "$docker_id" =~ ^sha256:[a-f0-9]{64}$ ]] && \
     cri_id="$(sudo "$(command -v k3s)" crictl inspecti "$image" 2>/dev/null | python3 -c 'import json,sys; print(json.load(sys.stdin)["status"]["id"])' 2>/dev/null)" && \
     [[ "$cri_id" == "$docker_id" ]]; then
    echo "PASS: already imported $image"
    return
  fi
  # Stream instead of creating a large intermediate tar on disk or tmpfs.
  "${DOCKER[@]}" save "$image" | sudo "$(command -v k3s)" ctr -n k8s.io images import -
  sudo "$(command -v k3s)" crictl inspecti "$image" >/dev/null || { echo "BLOCKED: imported image unavailable in CRI: $image" >&2; exit 2; }
}
for name in "${images[@]}"; do build "$name"; done
# An earlier image may have been collected while the remaining images built.
# Verify the entire set in CRI, not just the last successful import.
for name in "${images[@]}"; do
  image="$PREFIX/$name:$TAG"
  sudo "$(command -v k3s)" crictl inspecti "$image" >/dev/null 2>&1 || { echo "BLOCKED: image disappeared from K3s CRI: $image; check image GC/free disk" >&2; exit 2; }
done
echo 'All selected images are available in the local K3s containerd namespace k8s.io.'
