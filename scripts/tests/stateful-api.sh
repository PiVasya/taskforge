#!/usr/bin/env bash
# Real API state transitions with fresh, private PostgreSQL and Redis containers.
# No existing K3s deployment, databases, credentials or volumes are reused.
set -Eeuo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$ROOT"
for tool in docker dotnet python3; do
  command -v "$tool" >/dev/null || { echo "ERROR: $tool is required for the stateful API gate." >&2; exit 2; }
done
docker info >/dev/null 2>&1 || { echo 'ERROR: a working Docker daemon is required.' >&2; exit 2; }

pg=''
redis=''
cleanup() {
  local result=$?
  trap - EXIT
  # IDs come only from docker create in this invocation; never delete by a
  # supplied name or touch a host-mounted database directory.
  for container in "$pg" "$redis"; do
    if [[ -n "$container" ]]; then
      docker rm -fv "$container" >/dev/null || result=1
    fi
  done
  exit "$result"
}
trap cleanup EXIT

stateful_test_password="$(python3 -c 'import secrets; print(secrets.token_hex(24))')"
pg="$(docker create --label taskforge.test=stateful-api \
  -p 127.0.0.1::5432 --memory 512m --memory-swap 512m --cpus 1 --pids-limit 128 \
  --tmpfs /var/lib/postgresql:rw,size=256m --tmpfs /tmp:rw,size=32m \
  -e POSTGRES_USER=taskforge -e POSTGRES_PASSWORD="$stateful_test_password" \
  -e POSTGRES_DB=postgres postgres:18-bookworm \
  -c shared_buffers=32MB -c max_connections=32 \
  -c log_min_error_statement=panic -c log_error_verbosity=terse)"
docker start "$pg" >/dev/null
redis="$(docker create --label taskforge.test=stateful-api \
  -p 127.0.0.1::6379 --memory 128m --memory-swap 128m --cpus 1 --pids-limit 64 \
  --tmpfs /data:rw,size=32m redis:7.4-alpine redis-server --save '' --appendonly no)"
docker start "$redis" >/dev/null

ready=false
for _ in {1..120}; do
  # The entrypoint's temporary init server only listens on a Unix socket.
  # A TCP query waits for the final PostgreSQL process before tests begin.
  if docker exec -e PGPASSWORD="$stateful_test_password" "$pg" \
      psql -h 127.0.0.1 -U taskforge -d postgres -Atc 'SELECT 1' >/dev/null 2>&1 \
    && [[ "$(docker exec "$redis" redis-cli ping 2>/dev/null)" == PONG ]]; then
    ready=true
    break
  fi
  if [[ "$(docker inspect "$pg" --format '{{.State.Running}}')" != true ]] \
    || [[ "$(docker inspect "$redis" --format '{{.State.Running}}')" != true ]]; then
    echo 'ERROR: a newly created test database stopped during startup.' >&2
    exit 1
  fi
  sleep 0.5
done
[[ "$ready" == true ]] || { echo 'ERROR: disposable PostgreSQL/Redis did not become ready.' >&2; exit 1; }

pg_port="$(docker port "$pg" 5432/tcp)"; pg_port="${pg_port##*:}"
redis_port="$(docker port "$redis" 6379/tcp)"; redis_port="${redis_port##*:}"
[[ "$pg_port" =~ ^[0-9]+$ && "$redis_port" =~ ^[0-9]+$ ]] || { echo 'ERROR: invalid loopback test ports.' >&2; exit 1; }
export TASKFORGE_TEST_REDIS="127.0.0.1:$redis_port,abortConnect=false"
results="$ROOT/artifacts/test-results/stateful-api"
mkdir -p "$results"

run_gate() {
  local database="$1" category="$2" project="$3" report
  docker exec -e PGPASSWORD="$stateful_test_password" "$pg" \
    createdb -h 127.0.0.1 -U taskforge "$database"
  export TASKFORGE_TEST_POSTGRES="Host=127.0.0.1;Port=$pg_port;Database=$database;Username=taskforge;Password=$stateful_test_password;Pooling=false;Include Error Detail=false"
  report="$results/$category/tests.trx"
  rm -f -- "$report"
  dotnet test "$project" -c Release --filter "Category=$category" \
    --logger 'trx;LogFileName=tests.trx' --results-directory "$results/$category"
  python3 scripts/tests/require-executed-tests.py "$report"
}

run_gate taskforge_broker_recovery_test BrokerRecovery \
  services/execution/api/tests/TaskForge.Execution.Api.Tests/TaskForge.Execution.Api.Tests.csproj
run_gate taskforge_identity_security_test IdentitySecurity \
  services/identity/api/tests/TaskForge.Identity.Api.Tests/TaskForge.Identity.Api.Tests.csproj
run_gate taskforge_compiler_history_test CompilerHistory \
  services/solutions/api/tests/TaskForge.Solutions.Api.Tests/TaskForge.Solutions.Api.Tests.csproj
run_gate taskforge_submission_latency_test SubmissionLatency \
  services/solutions/api/tests/TaskForge.Solutions.Api.Tests/TaskForge.Solutions.Api.Tests.csproj
echo 'PASS: stateful API integration tests ran against disposable PostgreSQL and Redis without skips.'
