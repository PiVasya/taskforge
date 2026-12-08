#!/usr/bin/env bash
set -Eeuo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$ROOT/apps/web"
case "${1:-}" in
  ''|--after-fast) ;;
  *) echo "Usage: $0 [--after-fast]" >&2; exit 2 ;;
esac
if (( $# > 1 )); then echo "Usage: $0 [--after-fast]" >&2; exit 2; fi

for tool in node npm; do
  if ! command -v "$tool" >/dev/null 2>&1; then
    echo "ERROR: $tool is required for TaskForge frontend tests." >&2
    exit 2
  fi
done

if [ "${TASKFORGE_SKIP_NPM_CI:-0}" != "1" ]; then
  npm ci
else
  for app in web; do
    if [ ! -x "$ROOT/apps/$app/node_modules/.bin/react-scripts" ]; then
      echo "ERROR: $app dependencies are missing. Run: npm --prefix apps/$app ci" >&2
      exit 2
    fi
  done
fi

if [[ "${1:-}" != '--after-fast' ]]; then
  printf '\n========== FRONTEND BEHAVIOR ==========\n'
  npm run test:behavior
fi

printf '\n========== FRONTEND DEPENDENCY SECURITY ==========\n'
npm run test:dependencies

printf '\n========== FRONTEND JEST TESTS ==========\n'
if [[ "${TASKFORGE_COVERAGE:-0}" == 1 ]]; then
  CI=true npm run test:ui:coverage
else
  CI=true npm run test:ui
fi

printf '\n========== FRONTEND PRODUCTION BUILD ==========\n'
CI=true npm run build

printf '\nPASS: TaskForge frontend tests and production build passed.\n'
