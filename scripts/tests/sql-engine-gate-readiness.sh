#!/usr/bin/env bash
set -Eeuo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
source "$ROOT/scripts/sql/engine-gate-readiness.sh"

marker=abcdef
if sql_gate_final_daemons_ready bash bash "$marker" "$marker" "$marker"; then
  echo 'FAIL: temporary init daemons were accepted as final providers.' >&2
  exit 1
fi
if sql_gate_final_daemons_ready postgres bash "$marker" "$marker" "$marker"; then
  echo 'FAIL: temporary MySQL init daemon was accepted.' >&2
  exit 1
fi
if sql_gate_final_daemons_ready bash mysqld "$marker" "$marker" "$marker"; then
  echo 'FAIL: temporary PostgreSQL init daemon was accepted.' >&2
  exit 1
fi
if sql_gate_final_daemons_ready postgres mysqld wrong "$marker" "$marker"; then
  echo 'FAIL: wrong PostgreSQL guard marker was accepted.' >&2
  exit 1
fi
if ! sql_gate_final_daemons_ready postgres mysqld "$marker" "$marker" "$marker"; then
  echo 'FAIL: final providers with valid guard markers were rejected.' >&2
  exit 1
fi

echo 'PASS: SQL provider readiness rejects temporary init daemons.'

# Official SQL image entrypoints source non-executable init scripts and run
# executable ones in a child process. Exercise the real init files both ways
# without a database; the separate Docker gate proves actual SQL execution.
tmp="$(mktemp -d)"
trap 'rm -rf -- "$tmp"' EXIT
cat > "$tmp/mysql" <<'CLIENT'
#!/usr/bin/env bash
cat > "$SQL_INIT_TEST_CAPTURE"
exit "${SQL_INIT_TEST_CLIENT_STATUS:-0}"
CLIENT
cp "$tmp/mysql" "$tmp/psql"
chmod +x "$tmp/mysql" "$tmp/psql"
export PATH="$tmp:$PATH"
export SQL_INIT_TEST_CAPTURE="$tmp/received.sql"
export SQL_SANDBOX_MARKER="$(printf '%064d' 1)"
export MYSQL_ROOT_PASSWORD=test-only POSTGRES_USER=postgres

run_init() {
  env -u MYSQL_ONETIME_PASSWORD bash -c '
    set -eo pipefail
    set +u
    before_flags=$-
    before_options=$(set +o)
    case "$2" in
      sourced) source "$1" ;;
      executed) bash "$1" ;;
      *) exit 2 ;;
    esac
    if [[ "$-" != "$before_flags" || "$(set +o)" != "$before_options" ]]; then
      echo "FAIL: SQL init hook changed its caller shell options." >&2
      exit 1
    fi
    # MySQL checks this optional variable after the init hooks complete.
    [[ -z "$MYSQL_ONETIME_PASSWORD" ]]
  ' bash "$1" "$2"
}

for engine in mysql postgres; do
  init="$ROOT/infrastructure/sql/$engine-init/10-sandbox-guard.sh"
  for mode in sourced executed; do
    rm -f -- "$SQL_INIT_TEST_CAPTURE"
    run_init "$init" "$mode"
    grep -Fq "$SQL_SANDBOX_MARKER" "$SQL_INIT_TEST_CAPTURE"

    rm -f -- "$SQL_INIT_TEST_CAPTURE"
    if SQL_SANDBOX_MARKER= run_init "$init" "$mode" >/dev/null 2>&1; then
      echo "FAIL: $engine/$mode accepted a missing guard marker." >&2
      exit 1
    fi
    [[ ! -e "$SQL_INIT_TEST_CAPTURE" ]]

    if SQL_INIT_TEST_CLIENT_STATUS=23 run_init "$init" "$mode"; then
      echo "FAIL: $engine/$mode swallowed a SQL client failure." >&2
      exit 1
    else
      [[ "$?" == 23 ]]
    fi
    echo "PASS: $engine/$mode init preserves caller options and fails closed."
  done
done
