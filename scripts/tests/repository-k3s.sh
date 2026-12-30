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

printf '\n========== REPOSITORY, SECURITY AND CLEAN DEPLOYMENT ==========\n'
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

python3 -m unittest discover -s deploy/tests -p 'test_*.py' -v
node --test deploy/runtime/tests/runtime.test.mjs deploy/tests/renderer.test.mjs
python3 scripts/ci/test-pgedge-render.py
python3 scripts/ci/test-k3s-retired-language-contract.py
python3 scripts/ci/test-k3s-migration-fingerprints.py
bash scripts/tests/sql-engine-gate-readiness.sh
for f in deploy/init-master.sh deploy/join-node.sh deploy/runtime/*.sh scripts/generate-migrations.sh; do
  bash -n "$f"
done
python3 -m py_compile deploy/*.py deploy/mesh/mesh.py deploy/database/*.py

if [[ "$tooling" == true ]]; then
  printf '\n========== RETAINED TOOLING REGRESSIONS ==========\n'
  for check in \
    test-k3s-docker-context \
    test-k3s-image-impact \
    test-ef-migration-check \
    test-generate-migrations-cli \
    test-s3-storage; do
    python3 "scripts/ci/$check.py"
  done
else
  echo 'NOTE: extended tooling regression suite not requested; use --tooling after tooling changes.'
fi

printf '\nPASS: clean deployment, mesh, ownership and runtime boundaries.\n'
printf 'Live host/K3s integration is separate and is never performed by this gate.\n'
