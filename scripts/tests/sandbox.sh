#!/usr/bin/env bash
set -Eeuo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$ROOT"
for tool in dotnet javac java; do
  command -v "$tool" >/dev/null || { echo "ERROR: $tool is required for sandbox and plugin behavior checks." >&2; exit 2; }
done
# This gate includes real Unix-socket allow/deny tests. A host that denies the
# socket before our policy is loaded cannot validate that policy.
python3 - <<'PY'
import socket
import sys
try:
    with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM):
        pass
except OSError as error:
    print(f'ERROR: host blocks required Unix sockets before TaskForge isolation: {error}', file=sys.stderr)
    raise SystemExit(2)
PY
bash scripts/security/check-oj-security.sh --required
for project in \
  tools/csharp-runner-policy-check/TaskForge.CSharpRunner.PolicyCheck.csproj \
  tools/browser-url-policy-check/TaskForge.Browser.UrlPolicyCheck.csproj \
  tools/browser-session-access-check/TaskForge.Browser.SessionAccessCheck.csproj \
  tools/sql-domain-check/TaskForge.Sql.DomainCheck.csproj \
  tools/cluster-telemetry-check/ClusterTelemetryCheck.csproj; do
  dotnet run --project "$project" -c Release
done
bash plugins/minecraft/minecraft-plugin-folia/CustomMobTweaksPlugin/scripts/test-combat-rules.sh
echo 'PASS: runner/analyzer, access/SQL policies, telemetry and plugin behavior.'
