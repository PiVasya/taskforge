#!/usr/bin/env bash
set -Eeuo pipefail
THIS="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
"$THIS/guard-local-context.sh"
ROOT="${1:?source checkout required}"
PROFILE="${2:-all-api}"
TMP=$(mktemp -d)
trap 'rm -rf "$TMP"' EXIT
if [[ "$PROFILE" == all-api ]]; then
  TASKFORGE_SQL_IMAGES="$(python3 "$THIS/prepare-sql-runtime.py")"
  export TASKFORGE_SQL_IMAGES
fi
node "$ROOT/tools/k3s/local/generate.mjs" "$PROFILE" "$TMP"
python3 - "$TMP/inventory.json" > "$TMP/third-party.list" <<'PY'
import json,sys
with open(sys.argv[1],encoding='utf-8') as f:
    images=json.load(f)['thirdPartyImages']
for image in images: print(image)
PY
K3S_BIN=$(command -v k3s)
while IFS= read -r image; do
  [[ -n "$image" ]] || continue
  if sudo "$K3S_BIN" crictl inspecti "$image" >/dev/null 2>&1; then
    echo "PASS: cached $image"
    continue
  fi
  echo "Pulling infrastructure image: $image"
  # Pull via the same runtime/registry settings Kubernetes actually uses.
  # Stop before expensive app builds and DB changes if registry is unavailable.
  if ! sudo timeout 300 "$K3S_BIN" crictl pull "$image"; then
    echo "BLOCKED: unable to pull $image via K3s containerd; check registry/network/disk." >&2
    exit 1
  fi
done < "$TMP/third-party.list"
