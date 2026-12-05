#!/usr/bin/env bash
# Real integration gate; only new disposable resources on an ephemeral CI runner.
set -Eeuo pipefail
[[ "${GITHUB_ACTIONS:-}" == true && "${CI:-}" == true ]] || { echo 'Disposable CI runner required' >&2; exit 2; }
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$ROOT"
readarray -t images < <(node --input-type=module -e "import {STORAGE_IMAGE,STORAGE_PROBE_IMAGE,buildLocalManifests} from './tools/k3s/local/generate.mjs'; console.log(STORAGE_IMAGE); console.log(STORAGE_PROBE_IMAGE); console.log(buildLocalManifests('core').web.find(x=>x.kind==='Deployment'&&x.metadata.name==='local-gateway').spec.template.spec.containers[0].image)")
((${#images[@]}==3))
SUFFIX=$(openssl rand -hex 12)
NAME="tf-v2-s3-ci-$SUFFIX"; NET="$NAME-net"; VOL="$NAME-data"
GATEWAY="$NAME-gateway"
TMP=$(mktemp -d)
CREATED_NET=0; CREATED_VOL=0; CREATED_CONTAINER=0; CREATED_GATEWAY=0
cleanup(){
  rc=$?; trap - EXIT; set +e
  if ((CREATED_GATEWAY)); then docker rm -f "$GATEWAY" >/dev/null; fi
  if ((CREATED_CONTAINER)); then
    if ((rc)); then docker logs --tail 60 "$NAME" 2>&1 | sed -E 's/(password|secret|access.key)([=: ]+)[^ ,]+/\1\2[redacted]/Ig' >&2 || true; fi
    docker rm -f "$NAME" >/dev/null
  fi
  if ((CREATED_VOL)); then docker volume rm "$VOL" >/dev/null; fi
  if ((CREATED_NET)); then docker network rm "$NET" >/dev/null; fi
  rm -rf "$TMP"
  exit "$rc"
}
trap cleanup EXIT
export AWS_ACCESS_KEY_ID="tf$(openssl rand -hex 12)"
export AWS_SECRET_ACCESS_KEY="$(openssl rand -hex 32)"
export WEED_ADMIN_PASSWORD="$(openssl rand -hex 32)"
export S3_BUCKET=taskforge-k3s-lab-files
# Mask even unexpected diagnostic output on GitHub Actions.
for key in "$AWS_ACCESS_KEY_ID" "$AWS_SECRET_ACCESS_KEY" "$WEED_ADMIN_PASSWORD"; do echo "::add-mask::$key"; done
for image in "${images[@]}"; do docker pull "$image"; done
docker network create --label taskforge.io/use=disposable-s3-ci "$NET" >/dev/null; CREATED_NET=1
docker volume create --label taskforge.io/use=disposable-s3-ci "$VOL" >/dev/null; CREATED_VOL=1
docker run -d --name "$NAME" --network "$NET" --network-alias seaweedfs --network-alias seaweedfs.taskforge-k3s-lab.svc.cluster.local --label taskforge.io/use=disposable-s3-ci -v "$VOL:/data" -e AWS_ACCESS_KEY_ID -e AWS_SECRET_ACCESS_KEY -e WEED_ADMIN_PASSWORD -e S3_BUCKET "${images[0]}" mini -dir=/data -ip.bind=0.0.0.0 -admin.allowInsecureBind=false -webdav.allowInsecureBind=false >/dev/null; CREATED_CONTAINER=1
# Use the actual lab nginx config, including its S3 route and Host forwarding.
# Docker's embedded DNS is the only substitution for the Kubernetes resolver.
node --input-type=module -e "import {gatewayConfig} from './tools/k3s/local/generate.mjs'; process.stdout.write(gatewayConfig().replaceAll('__DNS__','127.0.0.11'))" > "$TMP/site.conf"
chmod 644 "$TMP/site.conf"
docker run -d --name "$GATEWAY" --network "$NET" --network-alias local-gateway --label taskforge.io/use=disposable-s3-ci -v "$TMP/site.conf:/etc/nginx/conf.d/default.conf:ro" "${images[2]}" >/dev/null; CREATED_GATEWAY=1
probe(){
  local mode="$1" endpoint=http://seaweedfs:8333
  if [[ "$mode" == gateway ]]; then endpoint=http://local-gateway:8080; fi
  docker run --rm --network "$NET" -e AWS_ACCESS_KEY_ID -e AWS_SECRET_ACCESS_KEY -e S3_BUCKET -e "S3_ENDPOINT=$endpoint" -e "S3_PROBE_MODE=$mode" -v "$ROOT/infrastructure/k8s/taskforge-yugabyte/local/s3-smoke.sh:/probe.sh:ro" --entrypoint /bin/sh "${images[1]}" /probe.sh
}
probe direct
probe gateway
docker restart --time 15 "$NAME" >/dev/null
probe direct
probe gateway
echo 'PASS: fresh and restarted SeaweedFS, directly and through the real lab nginx config'
