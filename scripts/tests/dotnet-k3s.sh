#!/usr/bin/env bash
set -Eeuo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$ROOT"

# Use the complete service inventory: workers and auxiliary APIs have tests too.
exec bash scripts/tests/dotnet.sh "$@"
