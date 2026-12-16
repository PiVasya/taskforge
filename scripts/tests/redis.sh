#!/usr/bin/env bash
# Actual Lua/session/lease behavior against an explicitly supplied or disposable Redis.
set -Eeuo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$ROOT"
for tool in dotnet python3; do
  command -v "$tool" >/dev/null || { echo "ERROR: $tool is required." >&2; exit 2; }
done

redis_pid=''
container=''
temporary=''
cleanup() {
  local result=$?
  trap - EXIT
  if [[ -n "$redis_pid" ]]; then
    kill "$redis_pid" 2>/dev/null || true
    wait "$redis_pid" 2>/dev/null || true
  fi
  if [[ -n "$container" ]]; then
    docker rm -f "$container" >/dev/null || result=1
  fi
  if [[ -n "$temporary" ]]; then rm -rf -- "$temporary"; fi
  exit "$result"
}
trap cleanup EXIT

if [[ -z "${TASKFORGE_TEST_REDIS:-}" ]]; then
  if command -v redis-server >/dev/null && command -v redis-cli >/dev/null; then
    temporary="$(mktemp -d -t taskforge-redis-tests.XXXXXXXX)"
    port="$(python3 - <<'PY'
import socket
with socket.socket() as listener:
    listener.bind(('127.0.0.1', 0))
    print(listener.getsockname()[1])
PY
    )"
    redis-server --bind 127.0.0.1 --port "$port" --save '' --appendonly no \
      --dir "$temporary" > "$temporary/redis.log" 2>&1 &
    redis_pid=$!
    ready=false
    for _ in {1..50}; do
      kill -0 "$redis_pid" 2>/dev/null || { cat "$temporary/redis.log" >&2; exit 1; }
      if [[ "$(redis-cli -h 127.0.0.1 -p "$port" ping 2>/dev/null)" == PONG ]]; then
        ready=true
        break
      fi
      sleep 0.1
    done
    [[ "$ready" == true ]] || { cat "$temporary/redis.log" >&2; exit 1; }
  elif command -v docker >/dev/null && docker info >/dev/null 2>&1; then
    # Keep only the ID of the newly created container; never reuse an existing name.
    container="$(docker run -d --rm --label taskforge.test=redis \
      -p 127.0.0.1::6379 public.ecr.aws/docker/library/redis:7.4-alpine redis-server --save '' --appendonly no)"
    port="$(docker port "$container" 6379/tcp)"
    port="${port##*:}"
    ready=false
    for _ in {1..50}; do
      if [[ "$(docker exec "$container" redis-cli ping 2>/dev/null)" == PONG ]]; then ready=true; break; fi
      sleep 0.1
    done
    [[ "$ready" == true ]] || { echo 'ERROR: disposable Redis is not ready.' >&2; exit 1; }
  else
    echo 'ERROR: install redis-server/redis-cli or start Docker for the disposable Redis gate.' >&2
    exit 2
  fi
  export TASKFORGE_TEST_REDIS="127.0.0.1:$port,abortConnect=false"
fi

results="$ROOT/artifacts/test-results/redis"
mkdir -p "$results"
for project in \
  services/identity/api/tests/TaskForge.Identity.Api.Tests/TaskForge.Identity.Api.Tests.csproj \
  services/execution/api/tests/TaskForge.Execution.Api.Tests/TaskForge.Execution.Api.Tests.csproj \
  services/solutions/api/tests/TaskForge.Solutions.Api.Tests/TaskForge.Solutions.Api.Tests.csproj; do
  name="$(basename "${project%.csproj}")"
  report="$results/$name/redis.trx"
  rm -f -- "$report"
  dotnet test "$project" -c Release --filter 'Category=Redis' \
    --logger 'trx;LogFileName=redis.trx' --results-directory "$results/$name"
  python3 scripts/tests/require-executed-tests.py "$report"
done
