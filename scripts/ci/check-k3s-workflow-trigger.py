#!/usr/bin/env python3
"""Guard against a repeat of the cluster-v2 workflow-not-triggered incident."""
from pathlib import Path
import re
import sys

ROOT = Path(__file__).resolve().parents[2]
WORKFLOW = ROOT / '.github/workflows/k3s-sandbox-ci.yml'

def check():
    text = WORKFLOW.read_text(encoding='utf-8')
    block = re.search(r'^on:\s*\n\s+push:\s*\n\s+branches:\s*\n((?:\s+- [^\n]+\n)+)', text, flags=re.M)
    assert block, 'K3s workflow must have a push trigger with explicit branches'
    branches = [line.split('-',1)[1].strip().strip("'\"") for line in block.group(1).splitlines()]
    assert set(branches) == {'cluster-v2','k3s-*','k3s/**'}, f'Unexpected push targets: {branches}'
    assert 'develop' not in branches and 'main' not in branches
    job_guards = re.findall(r'^    if: (.+)$', text, flags=re.M)
    assert len(job_guards) == 8, f'Expected eight guarded jobs, found {len(job_guards)}'
    for guard in job_guards:
        assert "github.ref == 'refs/heads/cluster-v2'" in guard, guard
        assert "startsWith(github.ref, 'refs/heads/k3s-')" in guard, guard
        assert "startsWith(github.ref, 'refs/heads/k3s/')" in guard, guard
    assert "github.event_name == 'push'" in job_guards[-1], 'Publishing must be restricted to branch pushes'
    legacy = [
        '.github/workflows/develop-build.yml',
        '.github/workflows/develop-full-rebuild.yml',
        '.github/workflows/minecraft-plugins-build.yml',
        'deploy/prod', 'deploy/dev', 'deploy/cluster',
        'services/ai/worker', 'apps/web-ct', 'services/tasks/quiz-api',
        'services/content/api', 'services/bots/telegram-quiz-bot',
    ]
    extra = [str(p) for name in legacy if (p := ROOT/name).exists()]
    assert not extra, f'Legacy files will break CI or compromise isolation: {extra}'
    for name in [
        'infrastructure/k8s/taskforge-yugabyte/db/create-k3s-lab-databases.sql',
        'infrastructure/k8s/taskforge-yugabyte/db/create-databases.sql',
        'tools/k3s/local/generate.mjs',
    ]:
        assert (ROOT/name).is_file(), f'Missing K3s/YSQL source: {name}'
    # The GitHub graph is an explicit release gate, not a collection of independent builds.
    release_gate = 'needs: [changes, k3s-manifests, dotnet-build, stateful-api-tests, frontend, runtime-tests, pgedge-migrations]'
    assert release_gate in text, 'Image publication must depend on source, API/SQL/Redis behavior, React, SQL/runners and pgEdge gates'
    assert "needs.stateful-api-tests.result == 'success'" in text, 'Skipped SQL/Redis API integration must not authorize image publication'
    assert 'bash scripts/tests/stateful-api.sh' in text, 'Stateful API integration gate is missing'
    # Keep all Redis test fixtures on the same official image family. Service
    # container pulls occur before any job step (including docker login).
    ci_redis = 'public.ecr.aws/docker/library/redis:7.4-alpine'
    assert re.search(r'^      redis:\n(?:        #[^\n]*\n)*        image: '+re.escape(ci_redis)+r'$', text, re.M), 'CI Redis must use Docker ECR Public'
    for fixture in ('scripts/tests/stateful-api.sh', 'scripts/tests/redis.sh'):
        fixture_text = (ROOT / fixture).read_text(encoding='utf-8')
        assert ci_redis in fixture_text, f'{fixture}: Redis image source differs from CI'
        assert not re.search(r'(?<![\w/])redis:7\.4-alpine\b', fixture_text), f'{fixture}: legacy Docker Hub test pull'
    for stage in ('start', 'create', 'migrate', 'verify', 'diagnose', 'cleanup'):
        assert f'bash scripts/ci/pgedge-smoke.sh {stage}' in text, f'Missing pgEdge stage: {stage}'
    assert 'bash scripts/ci/pgedge-mesh-smoke.sh' in text, 'Three-primary Spock replication smoke test is missing'
    assert "Database__LocalHost: '127.0.0.1'" in text, 'Disposable pgEdge migrations need a local host override'
    assert 'name: Upload pgEdge diagnostics' in text
    assert 'name: Destroy disposable pgEdge database\n        if: always()' in text
    assert 'name: Capture pgEdge diagnostics on failure\n        if: failure()' in text
    assert text.count('runs-on: ubuntu-24.04') == 8, 'All CI runners must use a pinned Ubuntu image'
    assert 'actions/checkout@v4' not in text and 'actions/setup-dotnet@v4' not in text
    assert 'ghcr.io/${{ steps.owner.outputs.owner }}/taskforge-k3s-lab/' in text
    assert 'git diff --name-only "$baseline" "$GITHUB_SHA"' in text, 'Image selection must use last successful workflow run'
    assert 'git cat-file -e "$baseline:scripts/ci/k3s-image-impact.py"' in text, 'First complete image release must bootstrap all images once'
    assert 'bash scripts/tests/repository-k3s.sh' in text, 'Shared repository gate is missing'
    assert 'bash scripts/tests/repository-k3s.sh --tooling' in text, 'Tooling changes must exercise the safety regression suite'
    assert 'tooling_changed: ${{ steps.impact.outputs.tooling_changed }}' in text
    assert 'needs.changes.outputs.tooling_changed' in text
    gate = (ROOT / 'scripts/tests/repository-k3s.sh').read_text(encoding='utf-8')
    for check_name in ('test-yugabyte-smoke', 'test-k3s-image-impact', 'test-k3s-docker-context',
                       'test-fedora-installer', 'test-retire-language-workloads', 'test-single-cluster-yugabyte'):
        assert check_name in gate, f'Missing tooling safety regression: {check_name}'
    assert 'tools/k3s/cluster/cluster.test.mjs' in gate, 'Unified-cluster resources must be tested'
    assert 'unittest discover -s devops/cluster/tests' in gate, 'Single-cluster lifecycle safety tests must run'
    assert "tooling_prefixes=('devops/'," in text, 'Deploy tooling changes must trigger the regression gate'
    assert 'name: Upload deployment tools for taskforge-deploy' in text, 'Missing standalone deploy tools artifact'
    assert 'python3 scripts/ci/check-ef-migrations.py --targets all' in text, 'All DbContext migrations must be covered'
    assert 'dotnet_matrix: ${{ steps.impact.outputs.dotnet_matrix }}' in text, 'Affected .NET jobs must follow the image matrix'
    assert 'matrix: ${{ fromJson(needs.changes.outputs.matrix) }}' in text, 'Build only affected OCI images'
    assert "needs.changes.outputs.count != '0'" in text, 'No image changes must skip Docker builds'
    assert '${{ matrix.name }}:${{ steps.owner.outputs.branch_tag }}' in text, 'Unchanged images need stable branch tags'
    assert 'docker-build-smoke:' not in text, 'Do not build every changed image twice'
    assert 'npm run test:ui:coverage' in text, 'React interactions must run before release'
    assert 'bash scripts/check-sql-go.sh' in text and 'bash scripts/tests/sandbox.sh' in text
    assert 'bash scripts/sql/test-engines.sh' in text, 'Real SQL/RabbitMQ integration must gate release'
    assert 'scripts/tests/require-executed-tests.py' in text, 'Required PostgreSQL integration must not silently skip'
    print('PASS: branch triggers, eight CI jobs, incremental release, stateful API/runtime/pgEdge gates and reports')

if __name__ == '__main__':
    try: check()
    except (OSError, AssertionError) as exc:
        print('FAIL:', exc, file=sys.stderr)
        sys.exit(1)
