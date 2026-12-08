#!/usr/bin/env python3
"""Resolve the local profile to successful, source-compatible GHCR SHA tags.

CI publishes incrementally: unchanged images need not have the HEAD tag. Only
successful jobs of successful runs on this branch are eligible. No mutable
branch tag, build fallback, remote deployment, or registry credentials needed
for the public repository's Actions metadata.
"""
from __future__ import annotations

import argparse
import importlib.util
import json
import os
from pathlib import Path
import re
import subprocess
import sys
from urllib.error import HTTPError, URLError
from urllib.parse import urlencode
from urllib.request import Request, urlopen

ROOT = Path(__file__).resolve().parents[4]
REPO = 'PiVasya/taskforge'
API = f'https://api.github.com/repos/{REPO}/actions'
SHA = re.compile(r'[0-9a-f]{40}')
JOB_PREFIX = '04 | GHCR release - '
PAGE_SIZE = 100

spec = importlib.util.spec_from_file_location('taskforge_local_image_impact', ROOT / 'scripts/ci/k3s-image-impact.py')
impact = importlib.util.module_from_spec(spec)
sys.modules[spec.name] = impact
spec.loader.exec_module(impact)


def git(root, *args):
    return subprocess.check_output(['git', '-C', str(root), *args], timeout=30)


def paths(raw):
    return [os.fsdecode(p) for p in raw.split(b'\0') if p]


def changed(root, *refs):
    # --no-renames reports both sides, including deleted Docker COPY inputs.
    return paths(git(root, 'diff', '--name-only', '-z', '--no-renames', *refs, '--'))


def affected(files):
    return {i.name for i in impact.select(files)}


def api(path, **params):
    headers = {'Accept': 'application/vnd.github+json', 'User-Agent': 'TaskForge-local-lab',
               'X-GitHub-Api-Version': '2022-11-28'}
    # Optional: GitHub's unauthenticated API quota can be exhausted. The token
    # is only sent to GitHub's REST API, never to shell args or Kubernetes.
    if os.environ.get('GH_TOKEN'):
        headers['Authorization'] = 'Bearer ' + os.environ['GH_TOKEN']
    request = Request(f'{API}/{path}?{urlencode(params)}', headers=headers)
    with urlopen(request, timeout=30) as response:
        return json.load(response)


def pages(fetch, path, key, **params):
    for page in range(1, 11):
        rows = fetch(path, per_page=PAGE_SIZE, page=page, **params)[key]
        if not isinstance(rows, list):
            raise ValueError('Invalid GitHub Actions response')
        yield from rows
        if len(rows) < PAGE_SIZE:
            return
    raise ValueError('GitHub Actions history limit reached; request a full CI image release')


def published(job):
    if job.get('status') != 'completed' or job.get('conclusion') != 'success':
        return None
    name = job.get('name', '')
    if not name.startswith(JOB_PREFIX):
        return None
    steps = job.get('steps') or []
    if not any(s.get('name', '').startswith('Run docker/build-push-action@') and s.get('conclusion') == 'success' for s in steps):
        return None
    if not any(s.get('name') == 'Record published artifact' and s.get('conclusion') == 'success' for s in steps):
        return None
    return name[len(JOB_PREFIX):]


def profile_names(profile):
    out = subprocess.check_output(['node', '--input-type=module', '-e',
        'import {localImageNames} from "./tools/k3s/local/generate.mjs"; console.log(JSON.stringify(localImageNames(process.argv[1])));',
        profile], cwd=ROOT, timeout=30)
    return set(json.loads(out))


def resolve(root, names, fetch=api):
    if not names or not names <= {i.name for i in impact.IMAGES}:
        raise ValueError('Local profile contains an unknown image')
    branch = git(root, 'branch', '--show-current').decode().strip()
    if not (branch == 'cluster-v2' or branch.startswith(('k3s-', 'k3s/'))):
        raise ValueError('Check out cluster-v2 or a supported K3s branch (not detached HEAD)')
    head = git(root, 'rev-parse', 'HEAD').decode().strip()
    dirty = affected(changed(root, 'HEAD') + paths(git(root, 'ls-files', '--others', '--exclude-standard', '-z')))
    if dirty:
        raise ValueError('Local image sources changed: ' + ', '.join(sorted(dirty)) + '; use --images local or commit and wait for CI')
    remaining = set(names)
    result = {}
    for run in pages(fetch, 'workflows/k3s-sandbox-ci.yml/runs', 'workflow_runs', branch=branch, status='success'):
        if (run.get('status') != 'completed' or run.get('conclusion') != 'success' or
                run.get('event') not in ('push', 'workflow_dispatch') or run.get('head_branch') != branch or
                (run.get('head_repository') or {}).get('full_name', '').lower() != REPO.lower()):
            continue
        sha = run.get('head_sha', '')
        if not SHA.fullmatch(sha) or not isinstance(run.get('id'), int):
            continue
        # Never use a future/side-branch commit; a shallow clone may need fetch.
        if subprocess.run(['git', '-C', str(root), 'merge-base', '--is-ancestor', sha, head],
                          stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=30).returncode:
            continue
        compatible = remaining - affected(changed(root, sha, head))
        if not compatible:
            continue
        # Include earlier attempts of this successful run: a failed-job-only
        # rerun does not necessarily execute every original release job again.
        for job in pages(fetch, f'runs/{run["id"]}/jobs', 'jobs', filter='all'):
            name = published(job)
            if name in compatible and name in remaining and job.get('head_sha', sha) == sha:
                result[name] = sha
                remaining.remove(name)
        if not remaining:
            return dict(sorted(result.items()))
    raise ValueError('No successful source-compatible image release for: ' + ', '.join(sorted(remaining)) +
                     '; use --images local, fetch full git history, or wait for a successful CI release')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('profile', choices=('core', 'all-api'))
    args = parser.parse_args()
    try:
        result = resolve(ROOT, profile_names(args.profile))
        print(f'PASS: {len(result)} compatible application images from successful GitHub Actions runs.', file=sys.stderr)
        for name, sha in result.items():
            print(f'  {name}: {sha}', file=sys.stderr)
        print(json.dumps(result, separators=(',', ':')))
    except HTTPError as exc:
        print(f'BLOCKED: GitHub Actions API HTTP {exc.code}; check access/rate limit (optional GH_TOKEN).', file=sys.stderr)
        return 2
    except (ValueError, KeyError, TypeError, OSError, URLError, subprocess.SubprocessError) as exc:
        print(f'BLOCKED: published image resolution: {exc}', file=sys.stderr)
        return 2
    return 0


if __name__ == '__main__':
    raise SystemExit(main())
