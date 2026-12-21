"""Pure SeaweedFS/rclone audit helpers retained for disposable CI."""

AUDIT_IMAGE = "docker.io/rclone/rclone:1.76.1"

def require(value, message):
    if not value:
        raise ValueError(message)

def audit_script(mode, count, source_index=0):
    # Only numeric aliases, fixed verbs, and a generated probe key enter shell.
    require(mode in ('seed', 'check', 'probe') and 1 <= count <= 100 and 0 <= source_index < count,
            'Invalid file audit plan')
    peers = ' '.join('n'+str(i) for i in range(count))
    start = r'''set -eu
r() {
  rclone --config /dev/null --log-file /dev/null --log-level ERROR --stats 0 \
    --contimeout 5s --timeout 30s --retries 2 --low-level-retries 2 \
    --s3-no-check-bucket "$@" 2>/dev/null
}
for p in PEERS; do
  i=0
  until r lsf "$p:$BUCKET" --max-depth 1 >/dev/null; do
    i=$((i+1)); [ "$i" -lt 12 ] || { echo "TFSTORE S3 not ready $p"; exit 1; }
    sleep 3
  done
done
'''.replace('PEERS', peers)
    if mode == 'seed':
        return start + r'''for p in PEERS; do
  [ "$p" = SOURCE ] && continue
  echo "TFSTORE seeding SOURCE -> $p"
  # Copy only. No overwrite of different data, no deletion of target objects.
  r copy "SOURCE:$BUCKET" "$p:$BUCKET" --immutable --checksum --metadata --transfers 2 --checkers 4 --disable Copy ||
    { echo "TFSTORE seed failed $p"; exit 1; }
done
echo "TFSTORE seed passed"
'''.replace('PEERS', peers).replace('SOURCE', 'n'+str(source_index))
    if mode == 'check':
        return start + r'''for p in PEERS; do
  [ "$p" = SOURCE ] && continue
  echo "TFSTORE checking complete object set and bytes SOURCE <-> $p"
  r check "SOURCE:$BUCKET" "$p:$BUCKET" --download --checkers 2 ||
    { echo "TFSTORE mismatch or unavailable $p"; exit 1; }
done
r size "SOURCE:$BUCKET" --json
echo "TFSTORE byte verification passed"
'''.replace('PEERS', peers).replace('SOURCE', 'n'+str(source_index))
    return start + r'''prefix="_taskforge_replication_probe/$PROBE"
cleanup() {
  for origin in PEERS; do
    for target in PEERS; do
      r deletefile "$target:$BUCKET/$prefix/$origin.bin" >/dev/null 2>&1 || true
    done
  done
}
trap cleanup EXIT
for origin in PEERS; do
  # Different payload per origin proves every node accepts writes.
  printf 'taskforge file replication %s %s\n' "$PROBE" "$origin" > /tmp/expected
  r copyto /tmp/expected "$origin:$BUCKET/$prefix/$origin.bin" || exit 1
  for target in PEERS; do
    i=0
    until r cat "$target:$BUCKET/$prefix/$origin.bin" > /tmp/actual && cmp -s /tmp/expected /tmp/actual; do
      i=$((i+1)); [ "$i" -lt 40 ] || { echo "TFSTORE propagation failed $origin -> $target"; exit 1; }
      sleep 2
    done
    echo "TFSTORE replicated $origin -> $target"
  done
done
# Delete only our own exact test objects; confirm deletion reaches every peer.
for origin in PEERS; do
  r deletefile "$origin:$BUCKET/$prefix/$origin.bin" || exit 1
done
for target in PEERS; do
  i=0
  until r lsf "$target:$BUCKET" -R --files-only --include "/$prefix/**" > /tmp/list && [ ! -s /tmp/list ]; do
    i=$((i+1)); [ "$i" -lt 40 ] || { echo "TFSTORE probe deletion failed $target"; exit 1; }
    sleep 2
  done
done
trap - EXIT
echo "TFSTORE bidirectional replication and deletion passed"
'''.replace('PEERS', peers)


def remote_env(endpoints, bucket, probe=None):
    env = [{'name': 'BUCKET', 'value': bucket}]
    if probe:
        env.append({'name': 'PROBE', 'value': probe})
    for i, endpoint in enumerate(endpoints):
        for suffix, value in {'TYPE': 's3', 'PROVIDER': 'Other', 'ENV_AUTH': 'true',
                              'ENDPOINT': endpoint, 'REGION': 'us-east-1', 'FORCE_PATH_STYLE': 'true',
                              'NO_CHECK_BUCKET': 'true'}.items():
            env.append({'name': f'RCLONE_CONFIG_N{i}_{suffix}', 'value': value})
    return env
