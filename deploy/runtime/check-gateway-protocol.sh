#!/usr/bin/env bash
# Real protocol negotiation on an existing, temporary loopback port-forward.
set -Eeuo pipefail
BASE="${1:?loopback HTTP base required}"
[[ "$BASE" =~ ^http://127\.0\.0\.1:[0-9]+$ ]] || { echo 'BLOCKED: protocol probe accepts loopback HTTP only' >&2; exit 2; }
if ! curl -V | grep -qw HTTP2; then
  echo 'BLOCKED: curl with HTTP2 support is required for the gateway protocol check' >&2
  exit 2
fi
probe(){
  local flag="$1" expected="$2" result
  result=$(curl -q --noproxy '*' "$flag" -fsS --connect-timeout 4 --max-time 15 \
    -o /dev/null -w '%{http_code} %{http_version}' "$BASE/health/gateway")
  [[ "$result" == "200 $expected" ]] || { echo "FAIL: $flag expected HTTP 200 / protocol $expected, got $result" >&2; exit 1; }
  echo "PASS: HTTP/$expected negotiated through local Gateway"
}
probe --http1.1 1.1
probe --http2-prior-knowledge 2
