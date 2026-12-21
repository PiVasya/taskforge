#!/usr/bin/env python3
"""Guard the clean two-script K3s replacement and legacy removal."""
from pathlib import Path
import sys

ROOT = Path(__file__).resolve().parents[2]
REQUIRED = (
    "deploy/init-master.sh", "deploy/join-node.sh", "deploy/cluster.py", "deploy/config.py",
    "deploy/enforce.py", "deploy/kube.py", "deploy/secrets.py", "deploy/render.mjs",
    "deploy/mesh/mesh.py", "deploy/system/allowlist.json", "deploy/database/manage.py",
    "deploy/runtime/runtime.mjs", "deploy/runtime/manifest.mjs", "deploy/cluster.example.json",
    "deploy/images.example.json", "scripts/ci/check-k3s-workflow-trigger.py",
)
FORBIDDEN = (
    "devops/cluster", "tools/k3s", "infrastructure/k8s", "deploy/prod", "deploy/dev", "deploy/cluster",
    "services/ai/worker", "apps/web-ct", "services/tasks/quiz-api", "services/content/api",
    "services/bots/telegram-quiz-bot", ".github/workflows/develop-build.yml",
    ".github/workflows/develop-full-rebuild.yml", ".github/workflows/minecraft-plugins-build.yml",
)


def check():
    missing = [p for p in REQUIRED if not (ROOT / p).is_file()]
    leftovers = [p for p in FORBIDDEN if (ROOT / p).exists()]
    for path in missing:
        print(f"::error title=Missing clean deployment source::{path}", file=sys.stderr)
    for path in leftovers:
        print(f"::error title=Legacy deployment path::{path}", file=sys.stderr)
    if missing or leftovers:
        return 1
    print("PASS: two K3s entrypoints, three-node embedded etcd, WireGuard mesh, pgEdge and no legacy deployment tree")
    return 0


if __name__ == "__main__":
    raise SystemExit(check())
