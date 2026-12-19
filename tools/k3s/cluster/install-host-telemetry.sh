#!/usr/bin/env bash
# Install only the telemetry collector on an existing node. Never reinstalls or
# reconfigures K3s, WireGuard, UFW, application namespaces or production DNS.
set -Eeuo pipefail
export LC_ALL=C

if (( EUID != 0 )); then
  printf 'Run as root: sudo %s\n' "$0" >&2
  exit 2
fi
source_dir=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
collector=/usr/local/libexec/taskforge-host-telemetry
install -m 0755 -- "$source_dir/host-telemetry.sh" "$collector"
install -d -m 0755 /var/lib/taskforge/node-agent

cat > /etc/systemd/system/taskforge-host-telemetry.service <<'EOF'
[Unit]
Description=TaskForge host telemetry (temperature, UFW, WireGuard)
After=network-online.target
Wants=network-online.target

[Service]
Type=oneshot
ExecStart=/usr/local/libexec/taskforge-host-telemetry
UMask=0077
NoNewPrivileges=true
PrivateTmp=true
ProtectHome=true
ProtectSystem=strict
ReadWritePaths=/var/lib/taskforge/node-agent
EOF

cat > /etc/systemd/system/taskforge-host-telemetry.timer <<'EOF'
[Unit]
Description=Refresh TaskForge host telemetry

[Timer]
OnBootSec=5s
OnUnitActiveSec=5s
AccuracySec=1s
Unit=taskforge-host-telemetry.service

[Install]
WantedBy=timers.target
EOF

systemctl daemon-reload
systemctl enable --now taskforge-host-telemetry.timer
systemctl start taskforge-host-telemetry.service
systemctl --no-pager --full status taskforge-host-telemetry.service taskforge-host-telemetry.timer
printf 'Telemetry file: /var/lib/taskforge/node-agent/host-report.json\n'
