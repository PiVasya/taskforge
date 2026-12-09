#!/usr/bin/env bash
set -Eeuo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$ROOT"

case "${1:-}" in
  '') tooling=false ;;
  --tooling) tooling=true ;;
  *) echo "Usage: $0 [--tooling]" >&2; exit 2 ;;
esac
if (( $# > 1 )); then echo "Usage: $0 [--tooling]" >&2; exit 2; fi

printf '\n========== REPOSITORY, SECURITY AND DEPLOYMENT BOUNDARIES ==========\n'
python3 scripts/ci/check-k3s-branch-layout.py
python3 scripts/ci/check-k3s-workflow-trigger.py
python3 scripts/ci/check-k3s-docker-context.py
python3 scripts/ci/check-k3s-release-boundaries.py
python3 scripts/ci/check-k3s-migration-contract.py
python3 scripts/ci/check-migration-tooling-safety.py
python3 scripts/ci/check-database-table-ownership.py
python3 scripts/ci/check-attempt-ownership-source.py
python3 scripts/ci/check-admin-solution-feed.py
bash scripts/security/check-browser-api-security.sh
for directory in \
  services/identity/api/Migrations \
  services/education/api/Migrations \
  services/tasks/assignment-api/Migrations \
  services/solutions/api/Migrations \
  services/execution/api/Migrations; do
  python3 scripts/ci/check-ef-migration-history.py --dir "$directory"
done
# Cross-check actual generated resources and deployment inventories.
node --test tools/k3s/local/local.test.mjs tools/k3s/local/sandbox.test.mjs tools/k3s/cluster/cluster.test.mjs
python3 scripts/ci/test-k3s-retired-language-contract.py
bash scripts/tests/sql-engine-gate-readiness.sh
for f in infrastructure/k8s/taskforge-yugabyte/{local,db}/*.sh scripts/ci/yugabyte-smoke.sh scripts/generate-migrations.sh; do
  bash -n "$f"
done
bash -n devops/cluster/tf

if [[ "$tooling" == true ]]; then
  printf '\n========== TOOLING REGRESSIONS (DISPOSABLE FIXTURES) ==========\n'
  # Exercise the actual scripts/guards against controlled input, including
  # refusing unsafe database/container/host mutations and failing closed.
  for check in \
    test-k3s-docker-context \
    test-k3s-image-impact \
    test-ef-migration-check \
    test-generate-migrations-cli \
    test-yugabyte-smoke \
    test-k3s-yugabyte-replication \
    test-distributed-yugabyte \
    test-single-cluster-yugabyte \
    test-fedora-installer \
    test-local-runtime \
    test-site-e2e-local \
    test-rabbitmq-identity \
    test-local-release-images \
    test-local-image-cache \
    test-retire-language-workloads \
    test-s3-storage; do
    python3 "scripts/ci/$check.py"
  done
  python3 -m unittest discover -s devops/cluster/tests -p 'test_*.py' -v
else
  echo 'NOTE: tooling regression suite not requested; run repository.sh --tooling after tooling changes.'
fi

printf '\nPASS: repository, ownership and generated deployment boundaries.\n'
printf 'Runtime API, real EF model drift and integration are separate checks.\n'
