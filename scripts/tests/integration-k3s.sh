#!/usr/bin/env bash
# Real disposable YSQL integration; never reuse an existing database/container.
set -Eeuo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$ROOT"
if ! command -v docker >/dev/null 2>&1 || ! docker info >/dev/null 2>&1; then
  echo 'ERROR: a working Docker daemon is required for the disposable YugabyteDB gate.' >&2
  exit 2
fi

# Use only a dedicated disposable CI container, never the existing K3s DB/PVC.
export ASPNETCORE_ENVIRONMENT=Development
export Cluster__MultiNode=true
export Database__RequireYugabyte=true
export Database__MigrationJobOnly=true
export Database__MigrateOnStartup=true
export Database__EnsureCreated=false
export Seed__InitialCatalog=false
export Jwt__Key='taskforge-k3s-local-smoke-test-key-never-for-production'
export Jwt__SigningKey="$Jwt__Key"
export Jwt__Issuer=TaskForgeK3sLab
export Jwt__Audience=TaskForgeK3sLab
export InternalApi__Key='taskforge-k3s-smoke-test-internal-key-never-for-production'

cleanup_ci_db() {
  local rc=$?
  trap - EXIT
  if ! bash scripts/ci/yugabyte-smoke.sh cleanup; then
    printf 'ERROR: could not safely clean up owned lab database container.\n' >&2
    exit 1
  fi
  exit "$rc"
}
# Install cleanup only after a successful start: a refused pre-existing
# disposable container must not be deleted by our error-handling trap.
bash scripts/ci/yugabyte-smoke.sh start
trap cleanup_ci_db EXIT
bash scripts/ci/yugabyte-smoke.sh create
bash scripts/ci/yugabyte-smoke.sh migrate
bash scripts/ci/yugabyte-smoke.sh verify

# Verify the actual database provider's advisory-lock behavior too.
export TASKFORGE_TEST_POSTGRES="Host=127.0.0.1;Port=${YB_CI_PORT:-15433};Database=taskforge_k3s_ai;Username=yugabyte;SSL Mode=Disable;Pooling=false"
results="$ROOT/artifacts/test-results/ysql"
mkdir -p "$results"
rm -f -- "$results/ysql.trx"
dotnet test services/ai/api/tests/TaskForge.Ai.Api.Tests/TaskForge.Ai.Api.Tests.csproj \
  -c Release --filter 'Category=Ysql' --logger 'trx;LogFileName=ysql.trx' --results-directory "$results"
python3 scripts/tests/require-executed-tests.py "$results/ysql.trx"
echo 'PASS: disposable YugabyteDB schema, persistence and cross-connection advisory locks.'
