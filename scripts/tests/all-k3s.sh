#!/usr/bin/env bash
# Full source + disposable integration suite. No existing K3s deployment is used.
set -Eeuo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$ROOT"
failures=()
run_suite() {
  local name="$1"
  shift
  printf '\n========== FULL: %s ==========\n' "$name"
  # Child scripts keep their own errexit; independent gates still execute after a failure.
  if "$@"; then
    printf 'PASS: %s\n' "$name"
  else
    local result=$?
    failures+=("$name (exit $result)")
    printf 'FAIL/BLOCKED: %s (exit %d)\n' "$name" "$result" >&2
  fi
}
run_suite 'Repository, all .NET APIs/workers, migrations, frontend models, SQL' bash scripts/tests/fast-k3s.sh --tooling
run_suite 'React interactions and production bundle' bash scripts/tests/frontend.sh --after-fast
run_suite 'Runner/analyzer and plugin behavior' bash scripts/tests/sandbox.sh
run_suite 'Content/media contracts' npm --prefix apps/web run check:content
run_suite 'Task graph repair behavior' python3 -m unittest discover -s tools/task-graph/tests -v
run_suite 'Minecraft model geometry' python3 -m unittest discover -s tools/minecraft-mob-renderer -p 'test_*.py' -v
run_suite 'Real Redis atomic sessions and interactive leases' bash scripts/tests/redis.sh
run_suite 'Real password-session revocation and compute outbox recovery' bash scripts/tests/stateful-api.sh
run_suite 'Real Nginx routing and streaming' env TF_GATEWAY_TEST_DOCKER=1 python3 scripts/ci/test-local-gateway.py
run_suite 'Real SeaweedFS S3 access and persistence (disposable GitHub Actions runner required)' bash scripts/ci/seaweedfs-smoke.sh
run_suite 'Real PostgreSQL/MySQL/RabbitMQ execution' bash scripts/sql/test-engines.sh
run_suite 'Real YugabyteDB migrations and advisory locks' bash scripts/tests/integration-k3s.sh

if (( ${#failures[@]} )); then
  printf '\nFULL SUITE INCOMPLETE: %d failed or blocked gate(s)\n' "${#failures[@]}" >&2
  printf '  %s\n' "${failures[@]}" >&2
  exit 1
fi
echo 'PASS: all source and disposable integration gates.'
echo 'Live K3s end-to-end submissions, failover and backup/restore drills remain separate.'
