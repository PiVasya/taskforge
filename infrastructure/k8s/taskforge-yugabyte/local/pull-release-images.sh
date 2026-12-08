#!/usr/bin/env bash
set -Eeuo pipefail
THIS="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
"$THIS/guard-local-context.sh"
ROOT="${1:?source checkout required}"
PROFILE="${2:-all-api}"
: "${TASKFORGE_LOCAL_RELEASE_IMAGES:?Resolve successful release images first}"
cd "$ROOT"
# Validate the complete inventory with the very same manifest generator used
# by run-local. Never pull an arbitrary registry reference from user input.
refs="$(node --input-type=module -e '
  import {buildLocalManifests, LOCAL_IMAGE_PREFIX} from "./tools/k3s/local/generate.mjs";
  const map=JSON.parse(process.env.TASKFORGE_LOCAL_RELEASE_IMAGES);
  if(map===null)throw new Error("Missing release images");
  buildLocalManifests(process.argv[1],null,undefined,map);
  for(const [name,sha] of Object.entries(map))console.log(`${LOCAL_IMAGE_PREFIX}/${name}:${sha}`);
' "$PROFILE")"
[[ -n "$refs" ]] || { echo 'BLOCKED: empty application image inventory' >&2; exit 2; }
K3S_BIN=$(command -v k3s)
# Prefer direct CRI downloads: no separate Docker copy, no tar files, no
# compilation. Existing K3s registry settings are respected. Private GHCR
# packages can alternatively use the local Docker client's existing login.
via_docker=0
while IFS= read -r image; do
  if sudo "$K3S_BIN" crictl inspecti "$image" >/dev/null 2>&1; then
    echo "PASS: cached $image"
    continue
  fi
  echo "Pulling published image: $image"
  if (( ! via_docker )); then
    if sudo timeout 900 "$K3S_BIN" crictl pull "$image"; then
      sudo "$K3S_BIN" crictl inspecti "$image" >/dev/null
      continue
    fi
    echo 'Direct K3s pull failed; trying the local Docker client (existing GHCR login only).' >&2
    via_docker=1
  fi
  DOCKER=(docker --host unix:///var/run/docker.sock)
  if [[ "${TASKFORGE_LOCAL_DOCKER_SUDO:-0}" == 1 ]]; then
    DOCKER=(sudo "$(command -v docker)" --host unix:///var/run/docker.sock)
  fi
  if ! timeout 900 "${DOCKER[@]}" pull --platform linux/amd64 "$image"; then
    echo 'BLOCKED: GHCR pull failed. Check free disk, registry access and Docker login (sudo docker login ghcr.io if installer uses sudo).' >&2
    exit 2
  fi
  "${DOCKER[@]}" save "$image" | sudo "$K3S_BIN" ctr -n k8s.io images import -
  sudo "$K3S_BIN" crictl inspecti "$image" >/dev/null
done <<< "$refs"
# Earlier images may disappear during large pulls under disk pressure.
while IFS= read -r image; do
  sudo "$K3S_BIN" crictl inspecti "$image" >/dev/null 2>&1 || { echo "BLOCKED: published image disappeared from K3s CRI: $image; check image GC/free disk" >&2; exit 2; }
done <<< "$refs"
echo 'PASS: all selected published images available in local K3s (no source builds).'
