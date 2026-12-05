#!/bin/sh
# Portable authenticated S3 data-plane check; runs inside a disposable probe
# container. Never log the credentials, signed headers or object payload.
set -eu
: "${AWS_ACCESS_KEY_ID:?missing S3 access key}"
: "${AWS_SECRET_ACCESS_KEY:?missing S3 secret key}"
: "${S3_ENDPOINT:?missing S3 endpoint}"
: "${S3_BUCKET:?missing S3 bucket}"
case "$AWS_ACCESS_KEY_ID:$AWS_SECRET_ACCESS_KEY" in
  *[!a-zA-Z0-9:]*) echo 'Unexpected credential format in local S3 probe' >&2; exit 2;;
esac
MODE=${S3_PROBE_MODE:-direct}
case "$MODE" in direct|gateway) ;; *) echo 'Unknown S3 probe mode' >&2; exit 2;; esac
WORK=$(mktemp -d)
KEY="_taskforge_probe/$(basename "$WORK")"
URL="${S3_ENDPOINT%/}/$S3_BUCKET/$KEY"
BUCKET="${S3_ENDPOINT%/}/$S3_BUCKET"
CREATED=0
signed() {
  # curl reads authentication from stdin; no key in a process argument or log.
  printf 'user = "%s:%s"\n' "$AWS_ACCESS_KEY_ID" "$AWS_SECRET_ACCESS_KEY" | \
    curl --config - --aws-sigv4 'aws:amz:us-east-1:s3' --silent --show-error \
      --noproxy '*' --connect-timeout 4 --max-time 12 "$@"
}
cleanup() {
  rc=$?
  trap - EXIT
  if [ "$CREATED" = 1 ]; then
    signed --fail -X DELETE "$URL" -o /dev/null || echo 'WARNING: could not remove the probe object' >&2
  fi
  rm -rf "$WORK"
  exit "$rc"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
# Deployment Ready is not Service/data-plane readiness. In BOTH modes,
# use a bounded, authenticated, read-only barrier before the first PUT.
# Gateway exposes object paths only (not the bucket root); a signed GET of
# this unique, as-yet-unwritten key must return a real S3 NoSuchKey error.
# A generic nginx 404, 401/403 or wrong signature is never a success.
if [ "$MODE" = direct ]; then
  READY_URL="$BUCKET?list-type=2&max-keys=1"
else
  READY_URL="$URL"
fi
i=1
while :; do
  rc=0
  code=$(signed --max-time 5 -o "$WORK/ready" -w '%{http_code}' "$READY_URL") || rc=$?
  if [ "$rc" = 0 ]; then
    case "$MODE:$code" in
      direct:200) break ;;
      gateway:404)
        if grep -q '<Code>NoSuchKey</Code>' "$WORK/ready"; then break; fi
        echo 'Gateway returned HTTP 404 without S3 NoSuchKey; check the S3 route' >&2
        exit 1 ;;
      direct:404|*:408|*:429|*:500|*:502|*:503|*:504) ;;
      *) echo "S3 readiness ($MODE) rejected: HTTP $code" >&2; exit 1 ;;
    esac
  else
    # Only transient transport failures are retryable, not arbitrary curl errors.
    case "$rc" in 6|7|28|52|55|56) ;; *) echo "S3 readiness ($MODE): curl exit $rc" >&2; exit 1;; esac
  fi
  echo "S3 readiness ($MODE): attempt $i/12, curl=$rc HTTP=${code:-000}" >&2
  [ "$i" -lt 12 ] || { echo "S3 data plane not ready ($MODE)" >&2; exit 1; }
  i=$((i+1))
  sleep 3
done
printf 'taskforge isolated s3 probe %s\n' "$KEY" > "$WORK/input"
# Set cleanup before PUT in case the server commits but the response is lost.
CREATED=1
PAYLOAD_HASH=$(sha256sum "$WORK/input" | cut -d ' ' -f 1)
signed --fail -H "x-amz-content-sha256: $PAYLOAD_HASH" --upload-file "$WORK/input" "$URL" -o /dev/null
signed --fail "$URL" -o "$WORK/output"
cmp "$WORK/input" "$WORK/output"
# Verify private by default, rather than a falsely healthy anonymous store.
code=$(curl --silent --show-error --noproxy '*' --connect-timeout 4 --max-time 12 -o /dev/null -w '%{http_code}' "$URL")
case "$code" in 401|403) ;; *) echo "Anonymous S3 read was not rejected (HTTP $code)" >&2; exit 1;; esac
code=$(printf 'user = "%s:invalid-probe-secret"\n' "$AWS_ACCESS_KEY_ID" | \
  curl --config - --aws-sigv4 'aws:amz:us-east-1:s3' --silent --show-error --noproxy '*' --connect-timeout 4 --max-time 12 -o /dev/null -w '%{http_code}' "$URL")
case "$code" in 401|403) ;; *) echo "Invalid S3 credentials were not rejected (HTTP $code)" >&2; exit 1;; esac
signed --fail -X DELETE "$URL" -o /dev/null
CREATED=0
code=$(signed -o /dev/null -w '%{http_code}' "$URL")
[ "$code" = 404 ] || { echo "Deleted S3 object still accessible (HTTP $code)" >&2; exit 1; }
echo "PASS: S3 signed put/get/delete, matching bytes, anonymous and invalid credentials rejected ($MODE)"
