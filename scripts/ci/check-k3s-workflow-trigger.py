#!/usr/bin/env python3
"""Preserve the existing CI/CD release gates while replacing only deployment."""
from pathlib import Path
import re
import sys

ROOT = Path(__file__).resolve().parents[2]
WORKFLOW = ROOT / ".github/workflows/k3s-sandbox-ci.yml"


def check():
    text = WORKFLOW.read_text()
    block = re.search(r"^on:\s*\n\s+push:\s*\n\s+branches:\s*\n((?:\s+- [^\n]+\n)+)", text, flags=re.M)
    assert block, "Missing push branch trigger"
    branches = [line.split("-", 1)[1].strip().strip("'\"") for line in block.group(1).splitlines()]
    assert set(branches) == {"cluster-v2", "k3s-*", "k3s/**"}
    guards = re.findall(r"^    if: (.+)$", text, flags=re.M)
    assert len(guards) == 9, f"Expected nine guarded CI jobs, found {len(guards)}"
    # The release map is intentionally published only from cluster-v2.
    for guard in guards[:-1]:
        assert "github.ref == 'refs/heads/cluster-v2'" in guard
        assert "startsWith(github.ref, 'refs/heads/k3s-')" in guard
        assert "startsWith(github.ref, 'refs/heads/k3s/')" in guard
    manifest_guard = guards[-1]
    assert "github.ref == 'refs/heads/cluster-v2'" in manifest_guard
    assert "needs.publish-lab-images.result == 'success'" in manifest_guard
    image_release_guard = next((guard for guard in guards if "needs.changes.outputs.count != '0'" in guard), None)
    assert image_release_guard, "Missing image release guard"
    assert "github.event_name == 'push'" in image_release_guard
    for name in ("deploy/database/manage.py", "deploy/runtime/runtime.mjs", "scripts/ci/pgedge-smoke.sh"):
        assert (ROOT / name).is_file(), name
    assert "needs: [changes, k3s-manifests, dotnet-build, stateful-api-tests, frontend, runtime-tests, pgedge-migrations]" in text
    assert "needs.stateful-api-tests.result == 'success'" in text
    assert "bash scripts/tests/stateful-api.sh" in text
    assert text.count("runs-on: ubuntu-24.04") == 9
    assert "tooling_prefixes=('deploy/'," in text
    assert "Export clean two-script deployment and WireGuard mesh" in text
    assert "devops/cluster/tf" not in text and "tools/k3s/" not in text
    assert "bash scripts/tests/repository-k3s.sh --tooling" in text
    assert "python3 scripts/ci/check-ef-migrations.py --targets all" in text
    assert "npm run test:ui:coverage" in text
    assert "bash scripts/ci/pgedge-mesh-smoke.sh" in text
    assert "bash scripts/sql/test-engines.sh" in text
    assert "scripts/tests/require-executed-tests.py" in text
    print("PASS: nine CI/release jobs retained; clean deployment artifact; no automatic live deployment")


if __name__ == "__main__":
    try:
        check()
    except (OSError, AssertionError) as exc:
        print("FAIL:", exc, file=sys.stderr)
        raise SystemExit(1)
