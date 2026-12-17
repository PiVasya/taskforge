#!/usr/bin/env bash
# Exercise real bidirectional Spock replication between three disposable pgEdge nodes.
set -Eeuo pipefail

readonly NETWORK='taskforge-pgedge-mesh-ci'
readonly LABEL_KEY='taskforge.io/pgedge-mesh-ci'
readonly LABEL_VALUE='isolated-pgedge-mesh'
readonly IMAGE='ghcr.io/pgedge/pgedge-postgres:18-spock5-standard'
readonly PASSWORD='taskforge-pgedge-mesh-ci-only'
readonly DATABASE='taskforge_mesh_ci'

log() { printf '[pgedge-mesh-ci] %s\n' "$*"; }
fail() { printf '::error title=pgEdge mesh CI::%s\n' "$*" >&2; exit 1; }

container_name() {
  printf 'taskforge-pgedge-mesh-ci-%s' "$1"
}

psql_at() {
  local node="$1"
  local database="$2"
  shift 2
  docker exec --env "PGPASSWORD=$PASSWORD" "$node" \
    psql --username postgres --dbname "$database" --no-psqlrc --set ON_ERROR_STOP=1 "$@"
}

cleanup() {
  local node label network_label
  for ordinal in 1 2 3; do
    node="$(container_name "$ordinal")"
    if docker container inspect "$node" >/dev/null 2>&1; then
      label="$(docker inspect --format '{{index .Config.Labels "taskforge.io/pgedge-mesh-ci"}}' "$node" 2>/dev/null || true)"
      [[ "$label" == "$LABEL_VALUE" ]] || fail "Refusing to remove a non-CI container: $node"
      docker rm --force "$node" >/dev/null
    fi
  done
  if docker network inspect "$NETWORK" >/dev/null 2>&1; then
    network_label="$(docker network inspect --format '{{index .Labels "taskforge.io/pgedge-mesh-ci"}}' "$NETWORK" 2>/dev/null || true)"
    [[ "$network_label" == "$LABEL_VALUE" ]] || fail "Refusing to remove a non-CI network: $NETWORK"
    docker network rm "$NETWORK" >/dev/null
  fi
}

on_exit() {
  local status="$?"
  trap - EXIT
  if (( status != 0 )); then
    for ordinal in 1 2 3; do
      local node
      node="$(container_name "$ordinal")"
      if docker container inspect "$node" >/dev/null 2>&1; then
        printf '%s\n' "--- pgEdge mesh node $ordinal logs ---" >&2
        docker logs --tail 120 "$node" >&2 || true
      fi
    done
  fi
  cleanup || status=1
  exit "$status"
}
trap on_exit EXIT

if docker network inspect "$NETWORK" >/dev/null 2>&1; then
  fail "Disposable CI network already exists; refusing to reuse it: $NETWORK"
fi
for ordinal in 1 2 3; do
  node="$(container_name "$ordinal")"
  if docker container inspect "$node" >/dev/null 2>&1; then
    fail "Disposable CI node already exists; refusing to reuse it: $node"
  fi
done

docker pull --quiet "$IMAGE" >/dev/null
docker network create --label "$LABEL_KEY=$LABEL_VALUE" "$NETWORK" >/dev/null

for ordinal in 1 2 3; do
  node="$(container_name "$ordinal")"
  docker run --detach --name "$node" --hostname "$node" \
    --network "$NETWORK" --network-alias "$node" \
    --label "$LABEL_KEY=$LABEL_VALUE" \
    --env "POSTGRES_PASSWORD=$PASSWORD" \
    "$IMAGE" postgres \
      -c shared_preload_libraries=spock \
      -c listen_addresses='*' \
      -c logging_collector=off \
      -c wal_level=logical \
      -c track_commit_timestamp=on \
      -c output_plugin_libraries='pgoutput,test_decoding,spock_output' \
      -c max_worker_processes=32 \
      -c max_wal_senders=16 \
      -c max_replication_slots=16 \
      -c max_logical_replication_workers=16 \
      -c max_active_replication_origins=16 \
      -c spock.enable_ddl_replication=on \
      -c spock.include_ddl_repset=on \
      -c spock.conflict_resolution=last_update_wins >/dev/null
done

for ordinal in 1 2 3; do
  node="$(container_name "$ordinal")"
  ready=false
  for attempt in $(seq 1 80); do
    if docker exec --env "PGPASSWORD=$PASSWORD" "$node" \
       pg_isready --username postgres --dbname postgres >/dev/null 2>&1; then
      ready=true
      break
    fi
    sleep 3
  done
  [[ "$ready" == true ]] || fail "pgEdge node $ordinal did not become ready."
  psql_at "$node" postgres --quiet --command 'CREATE EXTENSION spock;'
  psql_at "$node" postgres --quiet --command "CREATE DATABASE $DATABASE;"
  psql_at "$node" "$DATABASE" --quiet --command 'CREATE EXTENSION spock;'
  psql_at "$node" "$DATABASE" --quiet \
    --command 'CREATE TABLE public.mesh_probe (id integer PRIMARY KEY, origin integer NOT NULL);'
done

for ordinal in 1 2 3; do
  node="$(container_name "$ordinal")"
  node_name="tfci$ordinal"
  dsn="host=$node port=5432 dbname=$DATABASE user=postgres password=$PASSWORD sslmode=disable"
  psql_at "$node" "$DATABASE" --quiet \
    --command "SELECT spock.node_create('$node_name', '$dsn');"
done

for subscriber in 1 2 3; do
  subscriber_container="$(container_name "$subscriber")"
  for provider in 1 2 3; do
    if [[ "$subscriber" != "$provider" ]]; then
      provider_container="$(container_name "$provider")"
      subscription_name="ci_node$subscriber"_"node$provider"
      provider_dsn="host=$provider_container port=5432 dbname=$DATABASE user=postgres password=$PASSWORD sslmode=disable"
      psql_at "$subscriber_container" "$DATABASE" --quiet --command \
        "SELECT spock.sub_create(subscription_name := '$subscription_name', provider_dsn := '$provider_dsn', replication_sets := ARRAY['default','default_insert_only','ddl_sql'], synchronize_structure := false, synchronize_data := false, forward_origins := ARRAY[]::text[]);"
    fi
  done
done

for ordinal in 1 2 3; do
  node="$(container_name "$ordinal")"
  psql_at "$node" "$DATABASE" --quiet \
    --command "SELECT spock.repset_add_all_tables('default', ARRAY['public'], false);"
done

for ordinal in 1 2 3; do
  node="$(container_name "$ordinal")"
  active=''
  for attempt in $(seq 1 60); do
    active="$(psql_at "$node" "$DATABASE" --no-align --tuples-only --quiet \
      --command "SELECT count(*) FROM spock.sub_show_status() WHERE status = 'replicating';")"
    [[ "$active" == 2 ]] && break
    sleep 3
  done
  if [[ "$active" != 2 ]]; then
    psql_at "$node" "$DATABASE" --no-align --tuples-only --quiet \
      --command 'SELECT subscription_name, status, provider_node FROM spock.sub_show_status();' || true
    fail "Expected two replicating Spock peer subscriptions on node $ordinal; found $active."
  fi
done

node="$(container_name 1)"
psql_at "$node" "$DATABASE" --quiet \
  --command 'CREATE TABLE public.mesh_ddl_probe (id integer PRIMARY KEY);'
ddl_converged=false
for attempt in $(seq 1 60); do
  ddl_converged=true
  for ordinal in 2 3; do
    node="$(container_name "$ordinal")"
    ddl_table="$(psql_at "$node" "$DATABASE" --no-align --tuples-only --quiet \
      --command "SELECT to_regclass('public.mesh_ddl_probe');")"
    if [[ -z "$ddl_table" ]]; then
      ddl_converged=false
    fi
  done
  [[ "$ddl_converged" == true ]] && break
  sleep 2
done
[[ "$ddl_converged" == true ]] || fail 'DDL created on the first primary did not reach both peer primaries.'

for ordinal in 1 2 3; do
  node="$(container_name "$ordinal")"
  psql_at "$node" "$DATABASE" --quiet \
    --command "INSERT INTO public.mesh_probe(id, origin) VALUES ($ordinal, $ordinal);"
done

converged=false
for attempt in $(seq 1 60); do
  converged=true
  for ordinal in 1 2 3; do
    node="$(container_name "$ordinal")"
    rows="$(psql_at "$node" "$DATABASE" --no-align --tuples-only --quiet \
      --command 'SELECT count(*) FROM public.mesh_probe WHERE id IN (1,2,3);')"
    if [[ "$rows" != 3 ]]; then
      converged=false
    fi
  done
  [[ "$converged" == true ]] && break
  sleep 2
done
[[ "$converged" == true ]] || fail 'Rows written on the three primaries did not converge through Spock.'

log 'PASS: three pgEdge PostgreSQL 18 primaries have two active peer subscriptions each and replicate writes in both directions.'
if printenv GITHUB_STEP_SUMMARY >/dev/null 2>&1; then
  printf '%s\n' '- **Spock mesh:** 3 disposable pgEdge primaries, 6 active peer subscriptions, and writes from every node converged on all three.' >> "$GITHUB_STEP_SUMMARY"
fi
