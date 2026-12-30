#!/usr/bin/env python3
"""Select affected isolated K3s images (the develop-build.yml change-matrix policy).

The inventory is explicit so shared Docker COPY inputs and local build contexts
stay reviewable. Inventory validation fails if any supported Dockerfile is
missing; a newly added image must never silently disappear from CI.
"""
from __future__ import annotations

import argparse
from dataclasses import dataclass
import json
import os
from pathlib import Path
import re
import sys

ROOT = Path(__file__).resolve().parents[2]

# These directories are dependency/build outputs excluded from Docker contexts.
# A local npm ci or dotnet build must not turn a dependency's Dockerfile into a
# newly supported TaskForge service.
GENERATED_DIRECTORIES = frozenset({
    '.git', 'node_modules', 'bin', 'obj', 'target', 'dist', 'build',
    'coverage', 'coverage-report', 'TestResults', 'test-results',
})

DOTNET_TEST_INPUTS = (
    'services/shared/testing/', 'scripts/tests/',
    'scripts/ci/k3s-image-impact.py', '.github/workflows/k3s-sandbox-ci.yml',
    'Directory.Build.props', 'Directory.Build.targets', 'global.json',
)


@dataclass(frozen=True)
class Image:
    name: str
    file: str
    context: str
    paths: tuple[str, ...]


def root_dotnet(name: str, directory: str, *shared: str) -> Image:
    return Image(name, f"{directory}/Dockerfile", ".", (
        f"{directory}/", *shared,
        "Directory.Build.props", "global.json", ".dockerignore",
    ))


IMAGES: tuple[Image, ...] = (
    Image("gateway", "apps/gateway/Dockerfile", "apps/gateway", ("apps/gateway/",)),
    Image("front", "apps/web/Dockerfile", "apps/web", ("apps/web/",)),
    root_dotnet("identity-api", "services/identity/api", "services/shared/Diagnostics/", "services/shared/Database/", "services/shared/Security/"),
    root_dotnet("education-api", "services/education/api", "services/shared/Import/", "services/shared/Cluster/", "services/shared/Diagnostics/", "services/shared/Database/", "services/shared/Security/"),
    root_dotnet("tasks-api", "services/tasks/assignment-api", "services/shared/Sql/", "services/shared/Realtime/", "services/shared/Import/", "services/shared/Messaging/", "services/shared/Cluster/", "services/shared/Diagnostics/", "services/shared/Database/", "services/shared/Security/"),
    root_dotnet("solutions-api", "services/solutions/api", "services/shared/Sql/", "services/shared/Realtime/", "services/shared/Diagnostics/", "services/shared/Database/", "services/shared/Cluster/", "services/shared/Security/"),
    root_dotnet("rating-worker", "services/solutions/rating-worker", "services/shared/Database/"),
    root_dotnet("execution-api", "services/execution/api", "services/shared/Sql/", "services/shared/Diagnostics/", "services/shared/Database/", "services/shared/Security/"),
    root_dotnet("execution-worker", "services/execution/worker"),
    Image("node-agent", "services/node-agent/Dockerfile", "services/node-agent", ("services/node-agent/",)),
    Image("sql-worker", "services/execution/sql-worker/Dockerfile", "services/execution/sql-worker", ("services/execution/sql-worker/",)),
    Image("csharp-runner", "services/execution/runners/csharp-runner/Dockerfile", "services/execution/runners/csharp-runner", ("services/execution/runners/csharp-runner/",)),
    Image("cpp-runner", "services/execution/runners/cpp-runner/Dockerfile", "services/execution/runners/cpp-runner", ("services/execution/runners/cpp-runner/",)),
    Image("java-runner", "services/execution/runners/java-runner/Dockerfile", "services/execution/runners/java-runner", ("services/execution/runners/java-runner/",)),
    Image("javascript-runner", "services/execution/runners/javascript-runner/Dockerfile", "services/execution/runners/javascript-runner", ("services/execution/runners/javascript-runner/",)),
    Image("pascal-runner", "services/execution/runners/pascal-runner/Dockerfile", "services/execution/runners/pascal-runner", ("services/execution/runners/pascal-runner/",)),
    Image("python-runner", "services/execution/runners/python-runner/Dockerfile", "services/execution/runners/python-runner", ("services/execution/runners/python-runner/",)),
    root_dotnet("ai-api", "services/ai/api", "services/shared/Import/", "services/shared/Messaging/", "services/shared/Diagnostics/", "services/shared/Database/", "services/shared/Security/"),
    Image("code-analyzer", "services/analyzers/code-analyzer/Dockerfile", "services/analyzers/code-analyzer", ("services/analyzers/code-analyzer/",)),
    Image("image-analyzer", "services/analyzers/image-analyzer/Dockerfile", "services/analyzers/image-analyzer", ("services/analyzers/image-analyzer/",)),
    root_dotnet("support-api", "services/support/api", "services/shared/Cluster/", "services/shared/Diagnostics/", "services/shared/Database/", "services/shared/Security/"),
    root_dotnet("support-bot", "services/bots/support-bot"),
    root_dotnet("minecraft-api", "services/minecraft/api", "services/shared/Cluster/", "services/shared/Database/", "services/shared/Security/", "services/shared/Diagnostics/"),
    root_dotnet("files-api", "services/files/api", "services/shared/Diagnostics/", "services/shared/Database/", "services/shared/Security/"),
    root_dotnet("notifications-api", "services/notifications/api", "services/shared/Diagnostics/", "services/shared/Database/", "services/shared/Security/"),
    root_dotnet("observability-api", "services/observability/api", "services/shared/Diagnostics/", "services/shared/Database/", "services/shared/Security/", "deploy/runtime/node-agent-pod.json", "scripts/ci/k3s-migration-fingerprints.py"),
    root_dotnet("browser-api", "services/browser/api"),
)


def source_dockerfiles(root: Path) -> set[str]:
    discovered = set()
    for base in (root / 'services', root / 'apps'):
        for directory, children, files in os.walk(base):
            children[:] = [name for name in children if name not in GENERATED_DIRECTORIES]
            if 'Dockerfile' in files:
                discovered.add((Path(directory) / 'Dockerfile').relative_to(root).as_posix())
    return discovered


def validate(root: Path = ROOT) -> None:
    expected = set()
    names = set()
    for spec in IMAGES:
        if spec.name in names:
            raise ValueError(f"Duplicate OCI image name: {spec.name}")
        names.add(spec.name)
        if not spec.paths:
            raise ValueError(f"No dependencies listed for {spec.name}")
        p = root / spec.file
        if not p.is_file() or not (root / spec.context).is_dir():
            raise ValueError(f"Missing Dockerfile/context for {spec.name}: {spec.file} {spec.context}")
        expected.add(spec.file)
        # A root-context Dockerfile can COPY code from multiple services/shared
        # directories. Missing a shared dependency makes selective CI unsafe.
        if spec.context == ".":
            content = p.read_text(encoding="utf-8")
            for path in re.findall(r"^COPY\s+(services/shared/[A-Za-z0-9_-]+)(?:/|\s)", content, flags=re.M):
                if f"{path}/" not in spec.paths:
                    raise ValueError(f"Untracked shared Docker COPY for {spec.name}: {path}")
    discovered = source_dockerfiles(root)
    if expected != discovered:
        raise ValueError(f"Dockerfile coverage mismatch: missing={sorted(discovered - expected)}, obsolete={sorted(expected - discovered)}")
    if len(IMAGES) != 27:
        raise ValueError(f"Unexpected Docker inventory size: {len(IMAGES)}; review additions/deletions")


def select(changed: list[str], *, all_images: bool = False, requested: str = "") -> list[Image]:
    requested_names = {n.strip() for n in requested.split(",") if n.strip()}
    unknown = requested_names - {i.name for i in IMAGES}
    if unknown:
        raise ValueError(f"Unknown manual image name(s): {', '.join(sorted(unknown))}")
    paths = {p.strip().replace('\\', '/') for p in changed if p.strip()}
    return [
        img for img in IMAGES
        if all_images or img.name in requested_names
        or any(f == prefix or f.startswith(prefix) for f in paths for prefix in img.paths)
    ]


def selected_dotnet(selected: list[Image], changed: list[str] | None = None) -> dict:
    """Validate consumers of changed test inputs without publishing extra images."""
    paths = {p.strip().replace('\\', '/') for p in (changed or []) if p.strip()}
    all_tests = any(
        path == source or (source.endswith('/') and path.startswith(source))
        for path in paths for source in DOTNET_TEST_INPUTS
    )
    projects = []
    for image in IMAGES if all_tests else selected:
        docker = ROOT / image.file
        if 'RUN dotnet publish ' not in docker.read_text(encoding='utf-8'):
            continue
        project_paths = sorted(docker.parent.glob('*.csproj'))
        if len(project_paths) != 1:
            raise ValueError(f'Expected one .NET project next to {image.file}')
        project = project_paths[0]
        tests = sorted(project.parent.glob('tests/**/*.csproj'))
        if len(tests) > 1:
            raise ValueError(f'Ambiguous test projects for {image.name}: {tests}')
        projects.append({
            'service': image.name,
            'project': project.relative_to(ROOT).as_posix(),
            'test_project': tests[0].relative_to(ROOT).as_posix() if tests else '',
        })
    return {'include': projects}


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--all", action="store_true", help="explicit first-time bootstrap or manual full rebuild")
    parser.add_argument("--images", default="", help="optional comma-separated image names")
    parser.add_argument("--changed-file", type=Path, help="file with paths changed since last successful release")
    parser.add_argument("--validate", action="store_true", help="validate Dockerfile coverage only")
    parser.add_argument("--dotnet", action="store_true", help="return affected .NET project/test matrix")
    parser.add_argument("--explain", action="store_true", help="human-readable selection")
    args = parser.parse_args()
    try:
        validate()
        if args.validate:
            print(f"PASS: all {len(IMAGES)} K3s Dockerfiles covered, no retired PostgreSQL image")
            return 0
        if args.changed_file:
            changed = args.changed_file.read_text(encoding="utf-8").splitlines()
        else:
            changed = sys.stdin.read().splitlines()
        affected = select(changed, all_images=args.all, requested=args.images)
        if args.dotnet:
            print(json.dumps(selected_dotnet(affected, changed), separators=(",", ":")))
        elif args.explain:
            print(f"Changed paths: {len(changed)}; selected images: {len(affected)} / {len(IMAGES)}")
            for image in affected:
                print(f"  {image.name}: {image.file} (context: {image.context})")
        else:
            print(json.dumps({"include": [
                {"name": i.name, "context": i.context, "file": i.file} for i in affected
            ]}, separators=(",", ":")))
        return 0
    except (ValueError, OSError) as exc:
        print(f"FAIL: K3s image impact: {exc}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
