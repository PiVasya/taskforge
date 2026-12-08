#!/usr/bin/env bash
set -Eeuo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$ROOT"

repository_args=()
case "${1:-}" in
  '') ;;
  --tooling) repository_args+=(--tooling) ;;
  *) echo "Usage: $0 [--tooling]" >&2; exit 2 ;;
esac
if (( $# > 1 )); then echo "Usage: $0 [--tooling]" >&2; exit 2; fi

failures=()
run_suite() {
  local name="$1"
  shift
  printf '\n========== K3S FAST: %s ==========\n' "$name"
  if "$@"; then
    printf 'PASS: %s\n' "$name"
  else
    local result=$?
    failures+=("$name (exit $result)")
    printf 'FAIL: %s (exit %d)\n' "$name" "$result" >&2
  fi
}

run_suite 'Repository, ownership and K3s manifests' bash scripts/tests/repository-k3s.sh "${repository_args[@]}"
run_suite 'EF pending model changes' python3 scripts/ci/check-ef-migrations.py --targets all
run_suite 'All .NET services and behavior suites' bash scripts/tests/dotnet-k3s.sh
run_suite 'Frontend architecture' node apps/web/scripts/check-architecture.js
run_suite 'Frontend behavior' npm --prefix apps/web run test:behavior
run_suite 'Node Agent control and DNS planning' bash -c 'cd services/node-agent && go test -race ./... && go vet ./...'
run_suite 'Native SQL worker Go/security gate' bash scripts/check-sql-go.sh

if (( ${#failures[@]} > 0 )); then
  printf '\nK3S FAST FAILED: %d gate(s)\n' "${#failures[@]}" >&2
  printf '  %s\n' "${failures[@]}" >&2
  exit 1
fi
printf '\nPASS: K3s fast source, frontend, API and native SQL gates.\n'
printf 'Real YugabyteDB/K3s and React production build still require the full integration gates.\n'
