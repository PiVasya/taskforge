#!/usr/bin/env python3
"""Fingerprint migration inputs in the exact source commit used by each image."""
from __future__ import annotations

import argparse
import hashlib
import json
from pathlib import Path
import re
import subprocess
import sys

ROOT = Path(__file__).resolve().parents[2]
SERVICES = {
    'identity-api': 'services/identity/api',
    'education-api': 'services/education/api',
    'tasks-api': 'services/tasks/assignment-api',
    'solutions-api': 'services/solutions/api',
    'execution-api': 'services/execution/api',
    'ai-api': 'services/ai/api',
    'support-api': 'services/support/api',
    'minecraft-api': 'services/minecraft/api',
    'files-api': 'services/files/api',
    'notifications-api': 'services/notifications/api',
    'observability-api': 'services/observability/api',
}


def fingerprint(root: Path, commit: str, directory: str) -> str:
    if not re.fullmatch(r'[0-9a-f]{40}', commit):
        raise ValueError('migration image does not have a full source commit')
    result = subprocess.run(['git', 'ls-tree', '-r', '-z', commit, '--', directory,
                             'Directory.Build.props', 'Directory.Build.targets', 'global.json'],
                            cwd=root, capture_output=True, check=True).stdout
    entries = []
    for row in result.split(b'\0'):
        if not row:
            continue
        meta, raw_path = row.split(b'\t', 1)
        path = raw_path.decode('utf-8')
        rel = path.removeprefix(directory + '/')
        if (path in ('Directory.Build.props', 'Directory.Build.targets', 'global.json') or
            path.startswith(directory + '/') and (rel.startswith(('Migrations/', 'Data/')) or
                rel == 'Program.cs' or ('/' not in rel and rel.endswith('.csproj')))):
            entries.append(meta + b'\t' + raw_path + b'\0')
    if not any((directory + '/Migrations/').encode() in entry for entry in entries):
        raise ValueError(f'migration inputs missing in {commit}: {directory}')
    return hashlib.sha256(b'taskforge-migration-inputs-v1\0' + b''.join(sorted(entries))).hexdigest()


def fingerprints(images: dict[str, str], root: Path = ROOT) -> dict[str, str]:
    result = {}
    for service, directory in SERVICES.items():
        image = images.get(service, '')
        prefix = f'ghcr.io/pivasya/taskforge-k3s-lab/{service}:'
        if not image.startswith(prefix):
            raise ValueError(f'invalid migration image: {service}')
        result[service] = fingerprint(root, image[len(prefix):], directory)
    return result


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--images-json', required=True, help='JSON object of immutable image references')
    args = parser.parse_args()
    print(json.dumps(fingerprints(json.loads(Path(args.images_json).read_text())), sort_keys=True))


if __name__ == '__main__':
    try:
        main()
    except (ValueError, OSError, subprocess.CalledProcessError) as error:
        print(f'Cannot calculate migration fingerprints: {error}', file=sys.stderr)
        raise SystemExit(1)
