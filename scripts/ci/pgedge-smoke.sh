#!/usr/bin/env bash
# Disposable single-node pgEdge CI smoke test. Never targets a user cluster.
set -Eeuo pipefail

readonly CONTAINER='taskforge-pgedge-ci-db'
readonly LABEL_KEY='taskforge.io/pgedge-ci'
readonly LABEL_VALUE='isolated-pgedge'
readonly IMAGE='ghcr.io/pgedge/pgedge-postgres:18-spock5-standard'
readonly HOSTPORT='15432'
readonly PASSWORD='taskforge-pgedge-ci-only'
readonly READY_SECONDS='240'
readonly DIAG_DIR='artifacts/ci/pgedge-diagnostics'

log() { printf '[pgedge-ci] %s\n' "$*"; }
fail() { printf '::error title=pgEdge CI::%s\n' "$*" >&2; exit 1; }
summary() {
  if printenv GITHUB_STEP_SUMMARY >/dev/null 2>&1; then
    printf '%s\n' "$*" >> "$GITHUB_STEP_SUMMARY"
  fi
}

require_owned_container() {
  local label
  label="$(docker inspect --format '{{index .Config.Labels "taskforge.io/pgedge-ci"}}' "$CONTAINER" 2>/dev/null || true)"
  [[ "$label" == "$LABEL_VALUE" ]] || fail "Refusing to use or remove a non-CI container: $CONTAINER"
}

psql() {
  local database="$1"
  shift
  docker exec --env "PGPASSWORD=$PASSWORD" "$CONTAINER" \
    psql --username postgres --dbname "$database" --no-psqlrc --set ON_ERROR_STOP=1 "$@"
}

start_database() {
  if docker container inspect "$CONTAINER" >/dev/null 2>&1; then
    fail "Disposable CI container $CONTAINER already exists; refusing to reuse it"
  fi
  log "Pulling pinned pgEdge image: $IMAGE"
  docker pull --quiet "$IMAGE" >/dev/null
  docker run --detach --name "$CONTAINER" --hostname "$CONTAINER" \
    --label "$LABEL_KEY=$LABEL_VALUE" \
    --publish "127.0.0.1:$HOSTPORT:5432" \
    --env "POSTGRES_PASSWORD=$PASSWORD" \
    "$IMAGE" postgres \
      -c shared_preload_libraries=spock \
      -c listen_addresses='*' \
      -c logging_collector=off \
      -c wal_level=logical \
      -c track_commit_timestamp=on \
      -c output_plugin_libraries='pgoutput,test_decoding,spock_output' \
      -c max_worker_processes=64 \
      -c max_wal_senders=32 \
      -c max_replication_slots=32 \
      -c max_logical_replication_workers=32 \
      -c max_active_replication_origins=32 \
      -c spock.enable_ddl_replication=on \
      -c spock.include_ddl_repset=on \
      -c spock.conflict_resolution=last_update_wins >/dev/null

  local started_at=$SECONDS state='' value=''
  while (( SECONDS - started_at < READY_SECONDS )); do
    state="$(docker inspect --format '{{.State.Status}}' "$CONTAINER" 2>/dev/null || true)"
    [[ "$state" == 'running' ]] || fail "pgEdge container stopped during startup (state=$state)"
    if value="$(timeout 10s docker exec --env "PGPASSWORD=$PASSWORD" "$CONTAINER" \
       pg_isready --username postgres --dbname postgres 2>&1)"; then
      if [[ "$value" == *'accepting connections'* ]]; then
        local version
        version="$(psql postgres --no-align --tuples-only --quiet --command 'SELECT version();')"
        [[ "$version" == *'PostgreSQL 18'* ]] || fail "Unexpected pgEdge server version: $version"
        psql postgres --quiet --command 'CREATE EXTENSION spock;'
        log "pgEdge PostgreSQL 18 and Spock are ready after $(( SECONDS - started_at ))s."
        summary '- **pgEdge runtime:** PostgreSQL 18 with the Spock extension started in an isolated CI container.'
        return 0
      fi
    fi
    if (( (SECONDS - started_at) % 20 == 0 )); then
      log "Waiting for pgEdge: elapsed=$(( SECONDS - started_at ))s / $READY_SECONDS."
    fi
    sleep 3
  done
  fail "pgEdge readiness deadline ($READY_SECONDS seconds) exceeded."
}

create_databases() {
  local service
  require_owned_container
  for service in identity education tasks solutions execution ai support minecraft files notifications observability; do
    log "Creating isolated service database: taskforge_k3s_$service"
    psql postgres --command "CREATE DATABASE taskforge_k3s_$service;"
    psql "taskforge_k3s_$service" --quiet --command 'CREATE EXTENSION spock;'
  done
  summary '- **Database bootstrap:** created the eleven isolated TaskForge service databases with Spock available.'
}

run_migration() {
  local service="$1"
  local project="$2"
  local log_file="$DIAG_DIR/ef-$service.log"
  log "Applying EF Core migrations: taskforge_k3s_$service"
  if ( export "ConnectionStrings__DefaultConnection=Host=127.0.0.1;Port=$HOSTPORT;Database=taskforge_k3s_$service;Username=postgres;Password=$PASSWORD;SSL Mode=Disable;Timeout=10;Command Timeout=90"; \
       timeout 300s dotnet run --project "$project" --configuration Release --no-launch-profile ) 2>&1 | tee "$log_file"; then
    summary "- **EF Core ($service):** migrations applied to the disposable pgEdge database."
  else
    local reason
    grep -Ei 'Unhandled exception|Exception:|PostgresException|SQLSTATE|error (CS|NU)[0-9]+|^fail:|^error:' "$log_file" | tail -n 24 || tail -n 28 "$log_file"
    reason="$(grep -Eim1 'Unhandled exception|PostgresException|error (CS|NU)[0-9]+|^fail:|^error:' "$log_file" || true)"
    fail "EF migrations failed for $service. $reason"
  fi
}

migrate() {
  require_owned_container
  mkdir -p "$DIAG_DIR"
  run_migration identity services/identity/api/TaskForge.Identity.Api.csproj
  run_migration education services/education/api/TaskForge.Education.Api.csproj
  run_migration tasks services/tasks/assignment-api/TaskForge.Tasks.Api.csproj
  run_migration solutions services/solutions/api/TaskForge.Solutions.Api.csproj
  run_migration execution services/execution/api/TaskForge.Execution.Api.csproj
  run_migration ai services/ai/api/TaskForge.Ai.Api.csproj
  run_migration support services/support/api/TaskForge.Support.Api.csproj
  run_migration minecraft services/minecraft/api/TaskForge.Minecraft.Api.csproj
  run_migration files services/files/api/TaskForge.Files.Api.csproj
  run_migration notifications services/notifications/api/TaskForge.Notifications.Api.csproj
  run_migration observability services/observability/api/TaskForge.Observability.Api.csproj
}

verify() {
  local service database migrations tables value extension_count
  require_owned_container
  for service in identity education tasks solutions execution ai support minecraft files notifications observability; do
    database="taskforge_k3s_$service"
    migrations="$(psql "$database" --no-align --tuples-only --quiet \
      --command 'SELECT count(*) FROM "__EFMigrationsHistory";')" || fail "Migration history unreadable: $database"
    [[ "$migrations" =~ ^[1-9][0-9]*$ ]] || fail "Migration history empty: $database ($migrations)"
    tables="$(psql "$database" --no-align --tuples-only --quiet \
      --command "SELECT count(*) FROM pg_catalog.pg_tables WHERE schemaname='public' AND tablename<>'__EFMigrationsHistory';")" \
      || fail "Application tables unreadable: $database"
    [[ "$tables" =~ ^[1-9][0-9]*$ ]] || fail "No application tables in $database"
    extension_count="$(psql "$database" --no-align --tuples-only --quiet \
      --command "SELECT count(*) FROM pg_extension WHERE extname='spock';")"
    [[ "$extension_count" == '1' ]] || fail "Spock extension missing from $database"
    psql "$database" --quiet --command 'CREATE TABLE IF NOT EXISTS __pgedge_ci_write_probe (id int PRIMARY KEY, n int NOT NULL);' >/dev/null
    psql "$database" --quiet --command 'INSERT INTO __pgedge_ci_write_probe(id,n) VALUES(1,1) ON CONFLICT (id) DO UPDATE SET n=EXCLUDED.n;' >/dev/null
    value="$(psql "$database" --no-align --tuples-only --quiet \
      --command 'SELECT n FROM __pgedge_ci_write_probe WHERE id=1;')"
    [[ "$value" == '1' ]] || fail "PostgreSQL write/read verification failed: $database"
    log "Verified $database: migrations=$migrations, tables=$tables, Spock installed, write/read=OK"
    summary "- **$database:** $migrations migrations, $tables application tables, Spock installed, write/read passed."
  done

  local education_course assignment_table attempt_table obsolete
  education_course="$(psql taskforge_k3s_education --no-align --tuples-only --quiet \
    --command "SELECT to_regclass('public.\"Courses\"');")"
  assignment_table="$(psql taskforge_k3s_tasks --no-align --tuples-only --quiet \
    --command "SELECT to_regclass('public.\"Assignments\"');")"
  attempt_table="$(psql taskforge_k3s_solutions --no-align --tuples-only --quiet \
    --command "SELECT to_regclass('public.\"TaskAttempts\"');")"
  [[ -n "$education_course" && -n "$assignment_table" && -n "$attempt_table" ]] \
    || fail 'Single-owner tables missing: Education.Courses, Tasks.Assignments, Solutions.TaskAttempts'
  obsolete="$(psql taskforge_k3s_tasks --no-align --tuples-only --quiet \
    --command "SELECT to_regclass('public.\"TaskAttempts\"');")"
  [[ -z "$obsolete" ]] || fail 'TaskAttempts still exist in Tasks instead of Solutions'
  log 'PASS: all eleven service databases migrated and writable; task ownership boundaries verified.'
  summary '- **Single-owner contract:** Tasks assignments and Solutions attempts are in their owning databases.'
}

diagnose() {
  mkdir -p "$DIAG_DIR"
  if docker container inspect "$CONTAINER" >/dev/null 2>&1; then
    require_owned_container
    {
      echo '# pgEdge CI diagnostics'
      date -u
      docker inspect --format 'status={{.State.Status}} exit={{.State.ExitCode}} oom_killed={{.State.OOMKilled}} error={{.State.Error}}' "$CONTAINER" 2>&1 || true
      docker logs --tail 200 "$CONTAINER" 2>&1 || true
    } > "$DIAG_DIR/summary.txt"
  else
    printf '%s\n' 'No disposable pgEdge CI container was created or remains.' > "$DIAG_DIR/summary.txt"
  fi
  cat "$DIAG_DIR/summary.txt"
  summary '- **pgEdge diagnostics:** see taskforge-pgedge-diagnostics artifact.'
}

cleanup() {
  if docker container inspect "$CONTAINER" >/dev/null 2>&1; then
    require_owned_container
    docker rm --force "$CONTAINER" >/dev/null
    log "Disposed of CI pgEdge container: $CONTAINER"
  fi
}

case "$1" in
  start) start_database ;;
  create) create_databases ;;
  migrate) migrate ;;
  verify) verify ;;
  diagnose) diagnose ;;
  cleanup) cleanup ;;
  *) printf 'Usage: %s {start|create|migrate|verify|diagnose|cleanup}\n' "$0" >&2; exit 2 ;;
esac
