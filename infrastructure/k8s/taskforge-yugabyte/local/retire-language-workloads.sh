#!/usr/bin/env bash
# Remove only the two retired applications from an already-owned LOCAL lab.
# Never delete any database, PVC, host container, image, namespace or credential file.
set -Eeuo pipefail
THIS="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
python3 "$THIS/retire-language-workloads.py"
