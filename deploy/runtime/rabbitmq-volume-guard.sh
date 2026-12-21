#!/bin/sh
# Preserve the Erlang node identity of this single-node lab PVC. Renaming a
# quorum-queue node is not a supported data migration. Never move/remove data.
set -eu

blocked() { printf '%s\n' "BLOCKED: RabbitMQ volume identity $1" >&2; exit 2; }
root=${1:?RabbitMQ data root required}
node=${2:?RabbitMQ node name required}
mode=${3:-startup}
[ "$mode" = startup ] || [ "$mode" = pin-existing ] || [ "$mode" = run ] || blocked 'mode is invalid.'
case "$node" in rabbit@*) host=${node#rabbit@} ;; *) blocked 'name is invalid.' ;; esac
case "$host" in ''|*[!a-z0-9-]*|-*|*-) blocked 'hostname is invalid.' ;; esac
[ "${#host}" -le 63 ] || blocked 'hostname is too long.'
case "$root" in /*) ;; *) blocked 'requires an absolute data root.' ;; esac
[ -d "$root" ] && [ ! -L "$root" ] || blocked 'data root is unavailable or symlinked.'
if [ "$mode" = run ]; then
    [ "$#" -ge 4 ] || blocked 'requires a foreground broker command.'
    command -v flock >/dev/null 2>&1 || blocked 'kernel locking tool is unavailable.'
    # Recreate does not prevent overlap after manual Pod deletion. RWO also
    # permits two Pods on the same node. Keep an actual kernel flock for the
    # entire child lifetime, including graceful shutdown; never unlink it.
    lock=$root/.taskforge-broker.lock
    [ ! -L "$lock" ] && { [ ! -e "$lock" ] || [ -f "$lock" ]; } || blocked 'lock is not a regular file.'
    exec 9>>"$lock"
    flock -n 9 || blocked 'is already in use by another broker process.'
fi
base=$root/mnesia
marker=$root/.taskforge-node-name
directory=$base/$node
[ ! -L "$base" ] && [ ! -L "$directory" ] && [ ! -L "$marker" ] || blocked 'contains a symlink.'
[ ! -e "$base" ] || [ -d "$base" ] || blocked 'database root is not a directory.'
[ ! -e "$directory" ] || [ -d "$directory" ] || blocked 'node data is not a directory.'

others=0
for path in "$base"/rabbit@*; do
    [ -e "$path" ] || [ -L "$path" ] || continue
    [ ! -L "$path" ] || blocked 'contains a symlinked node entry.'
    [ -d "$path" ] || continue
    case "$path" in *-plugins-expand) continue ;; esac
    [ "$path" = "$directory" ] || others=$((others + 1))
done

if [ -e "$marker" ]; then
    [ -f "$marker" ] || blocked 'marker is not a regular file.'
    [ "$(cat "$marker")" = "$node" ] || blocked 'does not match the pinned node; no data was changed.'
    # A previous interrupted first boot may have a marker but no database yet.
    [ -d "$directory" ] || [ "$others" -eq 0 ] || blocked 'pinned node data is missing; foreign data was preserved.'
else
    if [ "$mode" = pin-existing ]; then
        # Only the guarded installer invokes this after querying the live node.
        [ -d "$directory" ] || blocked 'live node database is missing; refusing adoption.'
    else
        [ "$others" -eq 0 ] || blocked 'contains unselected node data; run the guarded local installer with the existing broker online.'
    fi
    # Link installs an immutable choice atomically without replacing a marker
    # created concurrently. The marker contains a node name, never credentials.
    temporary=$(mktemp "$root/.taskforge-node-name.XXXXXX")
    trap 'rm -f "$temporary"' EXIT HUP INT TERM
    printf '%s\n' "$node" > "$temporary"
    chmod 0644 "$temporary"
    if ! ln "$temporary" "$marker" 2>/dev/null; then
        [ ! -L "$marker" ] && [ -f "$marker" ] && [ "$(cat "$marker")" = "$node" ] \
            || blocked 'was pinned concurrently to another node.'
    fi
    rm -f "$temporary"
    trap - EXIT HUP INT TERM
fi
printf '%s\n' 'PASS: RabbitMQ PVC node identity preserved.'

if [ "$mode" = run ]; then
    shift 3
    child=
    stopping=0
    stop() {
        stopping=1
        if [ -n "$child" ]; then kill -TERM "$child" 2>/dev/null || true; fi
    }
    trap stop TERM INT
    "$@" &
    child=$!
    [ "$stopping" -eq 0 ] || stop
    # A trapped signal can interrupt wait before the broker has exited.
    # Stay alive (and keep fd 9 locked) until that child really terminates.
    while :; do
        status=0
        wait "$child" || status=$?
        kill -0 "$child" 2>/dev/null || exit "$status"
    done
fi
