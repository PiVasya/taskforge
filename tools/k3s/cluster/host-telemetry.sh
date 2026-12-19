#!/usr/bin/env bash
# Run as root through the bundled systemd timer. The WireGuard dump contains
# private/preshared keys; only explicitly selected peer fields reach JSON.
set -Eeuo pipefail
export LC_ALL=C
umask 077

output=${1:-/var/lib/taskforge/node-agent/host-report.json}
errors=()
peers=()
interfaces=()
vpn_address=''
firewall=''
temperature=''

json_escape() {
  local value=${1-}
  value=${value//\\/\\\\}
  value=${value//\"/\\\"}
  value=${value//$'\n'/\\n}
  value=${value//$'\r'/\\r}
  value=${value//$'\t'/\\t}
  printf '%s' "$value"
}
json_string() { printf '"%s"' "$(json_escape "${1-}")"; }
add_error() { errors+=("${1:0:2000}"); }

hostname_value=$(hostname 2>&1) || { add_error "hostname: $hostname_value"; hostname_value=''; }
reported_at=$(date -u +'%Y-%m-%dT%H:%M:%SZ')

# Report the highest valid thermal-zone reading; absent sensors remain null.
max_milli=-1
for sensor in /sys/class/thermal/thermal_zone*/temp; do
  [[ -r "$sensor" ]] || continue
  reading=''
  IFS= read -r reading < "$sensor" || true
  if [[ "$reading" =~ ^-?[0-9]+$ ]] && (( reading >= -100000 && reading <= 200000 && reading > max_milli )); then
    max_milli=$reading
  fi
done
if (( max_milli != -1 )); then
  temperature=$(awk -v value="$max_milli" 'BEGIN { printf "%.3f", value / 1000 }')
fi

if command -v ufw >/dev/null 2>&1; then
  set +e
  ufw_output=$(ufw status 2>&1)
  ufw_rc=$?
  set -e
  if (( ufw_rc == 0 )); then
    IFS=$'\n' read -r firewall _ <<< "$ufw_output"
  else
    add_error "ufw status exited $ufw_rc: $ufw_output"
  fi
else
  add_error 'ufw is not installed'
fi

if command -v wg >/dev/null 2>&1; then
  set +e
  wg_dump=$(wg show all dump 2>&1)
  wg_rc=$?
  set -e
  if (( wg_rc != 0 )); then
    add_error "wg show all dump exited $wg_rc: $wg_dump"
  else
    while IFS=$'\t' read -r -a fields; do
      if (( ${#fields[@]} == 5 )); then
        [[ "${fields[0]}" =~ ^[a-zA-Z0-9_.-]{1,64}$ ]] && interfaces+=("${fields[0]}")
      elif (( ${#fields[@]} >= 9 )); then
        endpoint=${fields[3]}
        allowed=${fields[4]}
        handshake=${fields[5]}
        rx=${fields[6]}
        tx=${fields[7]}
        [[ "$handshake" =~ ^[0-9]+$ ]] || handshake=0
        [[ "$rx" =~ ^[0-9]+$ ]] || rx=0
        [[ "$tx" =~ ^[0-9]+$ ]] || tx=0
        allowed_json=''
        IFS=',' read -r -a allowed_rows <<< "$allowed"
        for cidr in "${allowed_rows[@]}"; do
          [[ -n "$allowed_json" ]] && allowed_json+=','
          allowed_json+=$(json_string "$cidr")
        done
        peer="{\"endpoint\":$(json_string "$endpoint"),\"allowedIps\":[${allowed_json}],\"latestHandshake\":${handshake},\"receiveBytes\":${rx},\"transmitBytes\":${tx}}"
        peers+=("$peer")
      fi
    done <<< "$wg_dump"
  fi
else
  add_error 'wireguard-tools (wg) is not installed'
fi

if (( ${#interfaces[@]} > 0 )); then
  vpn_interface=${interfaces[0]}
  if command -v ip >/dev/null 2>&1; then
    set +e
    ip_output=$(ip -4 -o addr show dev "$vpn_interface" 2>&1)
    ip_rc=$?
    set -e
    if (( ip_rc == 0 )); then
      while read -r _ _ family address _; do
        [[ "$family" == 'inet' ]] || continue
        vpn_address=${address%%/*}
        break
      done <<< "$ip_output"
    else
      add_error "ip address for $vpn_interface exited $ip_rc: $ip_output"
    fi
  else
    add_error 'ip command is not installed'
  fi
else
  vpn_interface=''
fi

errors_json=''
for message in "${errors[@]}"; do
  [[ -n "$errors_json" ]] && errors_json+=','
  errors_json+=$(json_string "$message")
done
peers_json=''
for peer in "${peers[@]}"; do
  [[ -n "$peers_json" ]] && peers_json+=','
  peers_json+=$peer
done
if [[ -n "$temperature" ]]; then temperature_json=$temperature; else temperature_json=null; fi

install -d -m 0755 -- "$(dirname -- "$output")"
temporary="${output}.tmp.$$"
trap 'rm -f -- "$temporary"' EXIT
cat > "$temporary" <<EOF
{"reportedAt":$(json_string "$reported_at"),"hostname":$(json_string "$hostname_value"),"temperatureC":${temperature_json},"firewall":$(json_string "$firewall"),"vpnAddress":$(json_string "$vpn_address"),"vpnInterface":$(json_string "$vpn_interface"),"wireGuardPeers":[${peers_json}],"errors":[${errors_json}]}
EOF
chmod 0644 "$temporary"
mv -f -- "$temporary" "$output"
trap - EXIT
