#!/usr/bin/env bash
# Real integration gate; disposable CI resources only.
set -Eeuo pipefail
[[ "${GITHUB_ACTIONS:-}" == true && "${CI:-}" == true ]] || { echo 'Disposable CI runner required' >&2; exit 2; }
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$ROOT"
TMP=$(mktemp -d)
chmod 755 "$TMP"
PREFIX="tf-file-ci-$(openssl rand -hex 12)"
NET="$PREFIX-net"
containers=(); volumes=(); network=0
cleanup(){
  local rc=$?
  trap - EXIT; set +e
  for x in "${containers[@]}"; do docker rm -f "$x" >/dev/null 2>&1; done
  for x in "${volumes[@]}"; do docker volume rm "$x" >/dev/null 2>&1; done
  if ((network)); then docker network rm "$NET" >/dev/null 2>&1; fi
  rm -rf "$TMP"
  exit "$rc"
}
trap cleanup EXIT
export AWS_ACCESS_KEY_ID="tf$(openssl rand -hex 12)"
export AWS_SECRET_ACCESS_KEY="$(openssl rand -hex 32)"
export WEED_ADMIN_PASSWORD="$(openssl rand -hex 32)"
export S3_BUCKET=taskforge-k3s-lab-files
for key in "$AWS_ACCESS_KEY_ID" "$AWS_SECRET_ACCESS_KEY" "$WEED_ADMIN_PASSWORD"; do echo "::add-mask::$key"; done
STORAGE_IMAGE=$(node --input-type=module -e "import {STORAGE_IMAGE} from './tools/k3s/local/generate.mjs';console.log(STORAGE_IMAGE)")
AUDIT_IMAGE=$(python3 -c 'import sys; sys.path.insert(0,"devops/cluster"); import storage; print(storage.AUDIT_IMAGE)')
docker pull "$STORAGE_IMAGE"
docker pull "$AUDIT_IMAGE"
docker network create --label taskforge.io/use=disposable-s3-ci "$NET" >/dev/null; network=1
for i in 0 1 2; do
  vol="$PREFIX-data-$i"
  docker volume create --label taskforge.io/use=disposable-s3-ci "$vol" >/dev/null
  volumes+=("$vol")
  name="$PREFIX-store-$i"
  docker run -d --name "$name" --network "$NET" --network-alias "store$i" \
    -v "$vol:/data" -e AWS_ACCESS_KEY_ID -e AWS_SECRET_ACCESS_KEY -e WEED_ADMIN_PASSWORD -e S3_BUCKET \
    "$STORAGE_IMAGE" mini -dir=/data -ip.bind=0.0.0.0 -admin.allowInsecureBind=false -webdav.allowInsecureBind=false \
    -filer.port=8888 -filer.port.grpc=18888 -s3.port=8333 -master.telemetry=false >/dev/null
  containers+=("$name")
done
python3 - "$TMP" <<'PYTHON'
import os, pathlib, sys
sys.path.insert(0,'devops/cluster')
import storage
d=pathlib.Path(sys.argv[1])
env=storage.remote_env(['http://store'+str(i)+':8333' for i in range(3)],os.environ['S3_BUCKET'])
(d/'env').write_text(''.join(x['name']+'='+x['value']+'\n' for x in env))
for mode in ('seed','check','probe'):
    (d/(mode+'.sh')).write_text(storage.audit_script(mode,3))
PYTHON
node --input-type=module - "$TMP" <<'JS'
import fs from 'node:fs';
import {fileSyncArgs,fileSyncCommand} from './tools/k3s/cluster/generate.mjs';
const dir=process.argv[2];
fs.writeFileSync(dir+'/sync.sh',fileSyncCommand);
for(const [a,b] of [[0,1],[0,2],[1,2]])
 fs.writeFileSync(dir+'/sync-'+a+'-'+b+'.args',fileSyncArgs('store'+a,'store'+b,process.env.S3_BUCKET).join('\n')+'\n');
JS
chmod 644 "$TMP/"*
audit(){
  docker run --rm --network "$NET" --user 65534:65534 --read-only --tmpfs /tmp:rw,mode=1777 \
    --env-file "$TMP/env" -e HOME=/tmp -e AWS_ACCESS_KEY_ID -e AWS_SECRET_ACCESS_KEY -e PROBE \
    -v "$TMP:/work:ro" --entrypoint /bin/sh "$AUDIT_IMAGE" -ec "$1"
}
# A pre-existing immutable object, before replication starts.
audit '
r(){ rclone --config /dev/null --stats 0 --contimeout 3s --timeout 15s --s3-no-check-bucket "$@" >/dev/null 2>&1; }
for i in 0 1 2; do
  n=0
  until r lsf "n$i:$BUCKET"; do
    n=$((n+1)); [ "$n" -lt 30 ]; sleep 2
  done
done
printf "historical-object" >/tmp/image
r copyto /tmp/image "n0:$BUCKET/public/historical.bin"
'
audit 'sh /work/seed.sh'
audit 'sh /work/check.sh'
start_pairs(){
  local stage="$1" a b name
  local offset=$(( ($(date +%s)-2)*1000 ))
  for pair in 0-1 0-2 1-2; do
    name="$PREFIX-sync-$pair"
    mapfile -t args < "$TMP/sync-$pair.args"
    if [[ "$stage" == initial ]]; then args+=("-a.fromTsMs=$offset" "-b.fromTsMs=$offset"); fi
    docker run -d --restart unless-stopped --name "$name" --network "$NET" --user 65534:65534 --read-only --tmpfs /tmp:rw,mode=1777 \
      -v "$TMP/sync.sh:/sync.sh:ro" --entrypoint /bin/sh "$STORAGE_IMAGE" /sync.sh "${args[@]}" >/dev/null
    containers+=("$name")
  done
}
start_pairs initial
export PROBE="$(openssl rand -hex 12)"
audit 'sh /work/probe.sh'
for pair in 0-1 0-2 1-2; do docker rm -f "$PREFIX-sync-$pair" >/dev/null; done
start_pairs normal
export PROBE="$(openssl rand -hex 12)"
audit 'sh /work/probe.sh'
# A third store is offline; the other two must still accept and replicate.
docker stop --time 15 "$PREFIX-store-2" >/dev/null
audit '
r(){ rclone --config /dev/null --stats 0 --contimeout 3s --timeout 15s --s3-no-check-bucket "$@" 2>/dev/null; }
printf "written-during-outage" >/tmp/expected
r copyto /tmp/expected "n0:$BUCKET/public/outage.bin"
n=0
until r cat "n1:$BUCKET/public/outage.bin" >/tmp/actual && cmp -s /tmp/actual /tmp/expected; do
  n=$((n+1)); [ "$n" -lt 45 ]; sleep 2
done
'
docker start "$PREFIX-store-2" >/dev/null
# Native log checkpoints, not another seed copy, must catch up.
audit '
r(){ rclone --config /dev/null --stats 0 --contimeout 3s --timeout 15s --s3-no-check-bucket "$@" 2>/dev/null; }
printf "written-during-outage" >/tmp/expected
n=0
until r cat "n2:$BUCKET/public/outage.bin" >/tmp/actual && cmp -s /tmp/actual /tmp/expected; do
  n=$((n+1)); [ "$n" -lt 60 ]; sleep 2
done
'
audit 'sh /work/check.sh'
echo 'PASS: historical bytes, all write origins, resumed checkpoints, outage and catch-up'
