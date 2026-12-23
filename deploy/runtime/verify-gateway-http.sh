#!/usr/bin/env bash
# Real browser-facing HTTP contract, without creating accounts or printing secrets.
set -Eeuo pipefail
umask 077
THIS="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
"$THIS/guard-taskforge-context.sh"
TMP=$(mktemp -d)
PF_PID=''
cleanup(){
  local rc=$?
  trap - EXIT
  if [[ -n "$PF_PID" ]]; then kill "$PF_PID" 2>/dev/null || true; wait "$PF_PID" 2>/dev/null || true; fi
  rm -rf "$TMP"
  exit "$rc"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
kubectl --kubeconfig "${TASKFORGE_KUBECONFIG:-/var/lib/taskforge/kubeconfig}" -n taskforge-v2 port-forward --address 127.0.0.1 svc/local-gateway :8080 > "$TMP/port-forward.log" 2>&1 &
PF_PID=$!
PORT=''
for attempt in $(seq 1 30); do
  PORT=$(sed -n 's/^Forwarding from 127\.0\.0\.1:\([0-9][0-9]*\) ->.*/\1/p' "$TMP/port-forward.log" | head -n1)
  [[ -z "$PORT" ]] || break
  kill -0 "$PF_PID" 2>/dev/null || break
  sleep 1
done
[[ -n "$PORT" ]] || { cat "$TMP/port-forward.log" >&2; echo 'FAIL: could not start gateway HTTP probe' >&2; exit 1; }
BASE="http://127.0.0.1:$PORT"
ORIGIN="${TASKFORGE_PUBLIC_ORIGIN:-}"
if [[ -z "$ORIGIN" ]]; then
  CONFIG="${TASKFORGE_CONFIG:-$THIS/../cluster.json}"
  if [[ -f "$CONFIG" ]]; then
    ORIGIN=$(python3 - "$CONFIG" <<'PY'
import json, sys
with open(sys.argv[1], encoding='utf-8') as stream:
    print(json.load(stream).get('publicUrl', ''))
PY
)
  else
    # Source-level probe fixtures have no operator config. Production runs use
    # the publicUrl from cluster.json, matching the Host set by Nginx.
    ORIGIN="$BASE"
  fi
fi
[[ "$ORIGIN" =~ ^https?://[^/]+$ ]] || { echo 'BLOCKED: public origin must be an HTTP(S) origin' >&2; exit 2; }
curl -q --noproxy '*' -fsS --retry 3 --retry-all-errors --connect-timeout 3 --max-time 15 "$BASE/health/gateway" -o /dev/null
curl -q --noproxy '*' -fsS --retry 3 --retry-all-errors --connect-timeout 3 --max-time 15 "$BASE/register" -o "$TMP/front.html"
[[ -s "$TMP/front.html" ]] || { echo 'FAIL: empty frontend' >&2; exit 1; }
bash "$THIS/check-gateway-protocol.sh" "$BASE"
# Negative registration calls contain an invalid login/password and must be
# rejected by the original Identity CSRF middleware. The positive request is
# cookie-less logout: same auth route and same middleware, no registration
# rate-limit consumption, DB mutation, or real browser session involved.
probe(){
  local label="$1" expected="$2" origin="$3" endpoint="$4"; shift 4
  local status
  status=$(curl -q --noproxy '*' -sS --connect-timeout 4 --max-time 20 \
    -D "$TMP/headers" -o "$TMP/body" -w '%{http_code}' \
    -H 'Content-Type: application/json' -H 'Sec-Fetch-Site: same-origin' \
    -H "Origin: $origin" "$@" --data '{"login":"","password":""}' "$BASE/api/auth/$endpoint")
  python3 - "$label" "$expected" "$status" "$TMP/headers" "$TMP/body" <<'PY'
import json, sys
from datetime import datetime, timezone
from email.utils import parsedate_to_datetime
from http.cookies import CookieError, SimpleCookie
from pathlib import Path
label, expected, actual, headers, body = sys.argv[1:]
try:
    payload = json.loads(Path(body).read_text())
    if not isinstance(payload, dict): payload = {}
except (ValueError, OSError):
    payload = {}
# Trace IDs identify requests, not services. Identity's diagnostics reuses
# X-Request-ID (a 32-hex Nginx request ID) and is optional when debug is off.
# Do not make a security check depend on diagnostics or on a trace prefix.
response_headers = Path(headers).read_text().splitlines()
trace_present = any(line.partition(':')[0].lower() == 'x-taskforge-trace-id'
                    and line.partition(':')[2].strip() for line in response_headers)
code = payload.get('code')
# The real Identity logout endpoint clears both auth cookies even when the
# request does not contain cookies. Check its behavior rather than a log ID.
cleared = set()
for line in response_headers:
    name, _, value = line.partition(':')
    if name.lower() != 'set-cookie':
        continue
    try:
        cookies = SimpleCookie()
        cookies.load(value.strip())
        for key in ('tf_at', 'tf_rt'):
            if key not in cookies:
                continue
            cookie = cookies[key]
            # Discard earlier evidence if the same cookie is set again.
            cleared.discard(key)
            if cookie['max-age']:
                expired = int(cookie['max-age']) <= 0
            elif cookie['expires']:
                expiry = parsedate_to_datetime(cookie['expires'])
                expired = expiry is not None and expiry <= datetime.now(timezone.utc)
            else:
                expired = False
            if (not cookie.value and expired and cookie['path'] == '/'
                    and cookie['httponly'] and cookie['samesite'].lower() == 'lax'
                    and not cookie['secure']):
                cleared.add(key)
    except (ValueError, TypeError, OverflowError, CookieError):
        continue
rejected = code == 'CSRF_VALIDATION_FAILED'
logout_contract = payload.get('message') == 'ok' and cleared == {'tf_at', 'tf_rt'}
valid = actual == expected and (rejected if expected == '403' else logout_contract)
if not valid:
    sys.exit(f'FAIL: {label}: HTTP {actual}, CSRF rejection={rejected}, logout contract={logout_contract}; expected HTTP {expected}')
print(f'PASS: {label} (HTTP {actual}; diagnostic trace present={trace_present})')
PY
}
probe 'registration: missing CSRF header rejected' 403 "$ORIGIN" register
probe 'registration: foreign origin rejected' 403 'http://127.0.0.1:1' register -H 'X-TaskForge-CSRF: 1'
probe 'same origin accepted by auth middleware' 200 "$ORIGIN" logout -H 'X-TaskForge-CSRF: 1' -H 'X-Forwarded-Proto: https' -H 'X-Forwarded-Host: forged.invalid'
echo 'PASS: frontend, Identity and browser-origin contract through loopback gateway'
