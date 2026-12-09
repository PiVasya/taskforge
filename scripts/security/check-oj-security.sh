#!/usr/bin/env bash
set -euo pipefail

ROOT=$(CDPATH= cd -- "$(dirname -- "$0")/../.." && pwd)
cd "$ROOT"

case "${1:-}" in
  '') ;;
  --required)
    for tool in go cargo gcc g++ node python3; do
      command -v "$tool" >/dev/null || { echo "ERROR: $tool is required for the complete sandbox source gate." >&2; exit 2; }
    done
    ;;
  *) echo "Usage: $0 [--required]" >&2; exit 2 ;;
esac
if (( $# > 1 )); then echo "Usage: $0 [--required]" >&2; exit 2; fi

fail() {
  printf 'OJ security invariant failed: %s\n' "$*" >&2
  exit 1
}

printf '[oj-security] static architecture checks\n'
python3 - <<'PY'
from __future__ import annotations

import hashlib
import pathlib
import re
import sys

root = pathlib.Path('.')
runners = [
    'cpp-runner', 'java-runner', 'javascript-runner', 'python-runner',
    'pascal-runner',
]
runner_services = runners + ['csharp-runner']


def die(message: str) -> None:
    raise SystemExit(f'OJ security invariant failed: {message}')

analyzer_attestation = (root / 'services/analyzers/code-analyzer/src/attestation.rs').read_text()
match = re.search(r'pub const POLICY_VERSION: &str = "([^"]+)";', analyzer_attestation)
if not match:
    die('cannot read analyzer policy version')
policy_version = match.group(1)

schema_match = re.search(r'pub const ATTESTATION_SCHEMA: &str = "([^"]+)";', analyzer_attestation)
if not schema_match:
    die('cannot read attestation schema')
schema = schema_match.group(1)

verifier_hashes: set[str] = set()
for runner in runners:
    directory = root / 'services/execution/runners' / runner
    verifier = directory / 'policy_attestation.go'
    if not verifier.is_file():
        die(f'{runner} has no attestation verifier')
    text = verifier.read_text()
    if schema not in text or policy_version not in text:
        die(f'{runner} verifier schema/version drift')
    verifier_hashes.add(hashlib.sha256(verifier.read_bytes()).hexdigest())

    dockerfile = (directory / 'Dockerfile').read_text()
    if 'COPY *.go ./' not in dockerfile:
        die(f'{runner} Dockerfile can omit security Go files')
    main = (directory / 'main.go').read_text()
    if 'verifyPolicyAttestation' not in main:
        die(f'{runner} does not enforce attestation')
    if 'policyAttestationReady' not in main:
        die(f'{runner} readiness does not validate the public key')

if len(verifier_hashes) != 1:
    die('Go attestation verifiers are not byte-identical')

csharp_verifier = (root / 'services/execution/runners/csharp-runner/Services/PolicyAttestationVerifier.cs').read_text()
if schema not in csharp_verifier or policy_version not in csharp_verifier:
    die('C# verifier schema/version drift')
if 'Verify("csharp", "standard"' not in (root / 'services/execution/runners/csharp-runner/Controllers/RunController.cs').read_text():
    die('C# endpoints do not enforce attestation')

csharp_compiler = (root / 'services/execution/runners/csharp-runner/Services/RoslynCompilationService.cs').read_text()
if '_frameworkReferences = CreateFrameworkReferences()' not in csharp_compiler or 'concurrentBuild: false' not in csharp_compiler:
    die('C# compiler resource reuse/serialization drift')
for marker in ('ImplicitUsingsSyntaxTree', 'global using System;', 'syntaxTrees: [ImplicitUsingsSyntaxTree, syntax]'):
    if marker not in csharp_compiler:
        die(f'C# compiler SDK-style implicit using support drift: {marker}')
if csharp_compiler.count('encoding: Encoding.UTF8') < 2:
    die('C# compiler syntax-tree encoding drift can reintroduce CS8055 during PDB emit')
if 'usings:' in csharp_compiler:
    die('C# compiler incorrectly relies on CSharpCompilationOptions.Usings for implicit usings')
if 'CompilationFailureKind.InfrastructureError' not in csharp_compiler or 'catch (OutOfMemoryException' not in csharp_compiler:
    die('C# compiler parent resource failures can be misclassified as CompileError')
compile_body = csharp_compiler.split('public RoslynCompilationResult Compile', 1)[-1].split('private static MetadataReference[] CreateFrameworkReferences', 1)[0]
if 'MetadataReference.CreateFromFile' in compile_body:
    die('C# compiler recreates framework metadata references per submission')

csharp_execution = (root / 'services/execution/runners/csharp-runner/Services/ExecutionService.cs').read_text()
if 'TASKFORGE_LIMIT_NOFILE"] = "128"' not in csharp_execution:
    die('C# student child nofile limit drift')
if 'judge_unavailable' not in csharp_execution or 'Too many open files' not in csharp_execution:
    die('C# runner no longer distinguishes parent infrastructure exhaustion')

worker_source = (root / 'services/execution/worker/Worker.cs').read_text()
worker_sanitization = (root / 'services/execution/worker/Worker.Sanitization.cs').read_text()
if 'Judge:RunnerAttempts' not in worker_source or 'IsJudgeUnavailableResult' not in worker_source:
    die('execution worker lost bounded runner recovery')
for marker in ('Judge:CompletionAttempts', 'incompleteSuccessfulBatch', 'Failed to complete execution job'):
    if marker not in worker_source:
        die(f'execution worker finalization recovery drift: {marker}')
if 'Too many open files' not in worker_sanitization or 'EMFILE' not in worker_sanitization:
    die('execution worker lost backward-compatible infrastructure classification')

solutions_results = (root / 'services/solutions/api/Services/Results/SolutionsApiResultsService.cs').read_text()
solutions_internal = (root / 'services/solutions/api/Endpoints/Internal/InternalEndpoints.cs').read_text()
if 'ShouldApplyIncomingVerdict' not in solutions_results or 'JudgeUnavailable' not in solutions_results:
    die('solutions verdict monotonicity guard is missing')
if '!ShouldApplyIncomingVerdict(previous, incomingVerdict)' not in solutions_internal:
    die('internal verdict endpoint can overwrite a deterministic terminal verdict during stale execution replay')

analyzer_source = (root / 'services/analyzers/code-analyzer/src/main.rs').read_text()
for marker in ('find_identifier_sequence_pos', 'task_rule_needs_strings', 'format-string fragments such as `%.2f`', 'python_task_identifier_rule_accepts_function_reference_in_map'):
    if marker not in analyzer_source:
        die(f'code-analyzer task-rule matcher regression: {marker}')

python_a = root / 'services/execution/runners/python-runner/security/python_policy.py'
if not python_a.is_file():
    die('Python execution policy is missing')
if (root / 'services/execution/runners/python-runner/server.py').exists():
    die('obsolete unprotected Python server returned')

js_docker = (root / 'services/execution/runners/javascript-runner/Dockerfile').read_text()
if 'FROM node:22-bookworm-slim' not in js_docker:
    die('JavaScript runner is not pinned to the hardened Node 22 runtime image')
if '--experimental-permission' not in (root / 'services/execution/runners/javascript-runner/main.go').read_text():
    die('JavaScript permission model is not enforced')

analyzer_dockerfile = (root / 'services/analyzers/code-analyzer/Dockerfile').read_text()
if 'FROM rust:slim-bookworm AS build' not in analyzer_dockerfile:
    die('code-analyzer Rust builder must be pinned to bookworm to avoid GLIBC drift')
if 'FROM debian:bookworm-slim' not in analyzer_dockerfile:
    die('code-analyzer runtime must remain on the same bookworm GLIBC generation')

required_analyzer_files = [
    'services/analyzers/code-analyzer/src/security_policy.rs',
    'services/analyzers/code-analyzer/src/attestation.rs',
]
for value in required_analyzer_files:
    if not (root / value).is_file():
        die(f'missing {value}')

for header in ('CTurtle.hpp', 'taskforge_turtle.h'):
    analyzer_header = root / 'services/analyzers/code-analyzer/include' / header
    runner_header = root / 'services/execution/runners/cpp-runner/include' / header
    if not analyzer_header.is_file() or analyzer_header.read_bytes() != runner_header.read_bytes():
        die(f'image C++ analyzer header drift: {header}')

for stale in root.glob('services/execution/**/taskforge-oj-security'):
    die(f'legacy compiler wrapper returned: {stale}')
if (root / 'services/execution/runners/csharp-runner/Infrastructure/Caching/TaskForgeCache.cs').exists():
    die('C# runner Redis cache returned')

callers = {
    'execution worker': ('services/execution/worker/Worker.cs', '/analyze'),
    'execution API': ('services/execution/api/Services/Results/ExecutionApiResultsService.cs', '/analyze'),
    'image assignment API': ('services/tasks/assignment-api/Services/Image/AssignmentApiImageService.cs', 'AnalyzeCodePolicyForAssignment'),
    'assignment analyzer client': ('services/tasks/assignment-api/Services/Common/AssignmentApiCommonService.cs', '/analyze'),
}
for name, (path, analyzer_marker) in callers.items():
    text = (root / path).read_text()
    if analyzer_marker not in text or 'attestation' not in text.lower():
        die(f'{name} can bypass mandatory analyzer attestation')

# This isolated K3s source does not ship dev/prod Compose. Runner
# network/secret isolation must be validated against the actual deployment
# before runner containers are enabled. The code/attestation checks above
# are still enforced here.

print(f'[oj-security] schema={schema} policy={policy_version}')
PY

printf '[oj-security] Python policy smoke tests\n'
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT HUP INT TERM
cat > "$tmp/safe.py" <<'PY'
import math
print(math.factorial(6))
PY
python3 services/execution/runners/python-runner/security/python_policy.py "$tmp/safe.py" standard

cat > "$tmp/syntax.py" <<'PY'
print("Value:" a)
PY
set +e
python3 services/execution/runners/python-runner/security/python_policy.py "$tmp/syntax.py" standard >/dev/null 2>&1
syntax_status=$?
set -e
if [ "$syntax_status" -ne 87 ]; then
  fail "Python policy must distinguish SyntaxError from a security-policy rejection"
fi

for payload in \
  'open("/etc/passwd").read()' \
  'getattr(object, "__subclasses__")' \
  'import os' \
  'import numpy as np; print(np.fromfile("/etc/passwd"))'; do
  printf '%s\n' "$payload" > "$tmp/bad.py"
  profile=standard
  case "$payload" in *numpy*) profile=image ;; esac
  set +e
  python3 services/execution/runners/python-runner/security/python_policy.py "$tmp/bad.py" "$profile" >/dev/null 2>&1
  policy_status=$?
  set -e
  if [ "$policy_status" -eq 0 ]; then
    fail "Python policy accepted a forbidden payload"
  fi
  if [ "$policy_status" -eq 87 ]; then
    fail "Python policy mislabeled a forbidden payload as SyntaxError"
  fi
done

printf '[oj-security] JavaScript bootstrap behavior\n'
python3 scripts/security/test-javascript-bootstrap.py

printf '[oj-security] C sandbox sources\n'
if command -v gcc >/dev/null 2>&1; then
  while IFS= read -r file; do
    case "$file" in
      *sandbox_preload.c)
        gcc -shared -fPIC -O2 -Wall -Wextra -Werror -fstack-protector-strong -D_FORTIFY_SOURCE=2 \
          -Wl,-z,relro,-z,now,-z,noexecstack -o "$tmp/$(basename "$(dirname "$file")")-preload.so" "$file"
        ;;
      *sandbox_guard.c)
        gcc -c -O2 -Wall -Wextra -Werror -fstack-protector-strong -D_FORTIFY_SOURCE=2 \
          -o "$tmp/$(printf '%s' "$file" | sha256sum | cut -c1-16).o" "$file"
        ;;
    esac
  done < <(find services/execution/runners -path '*/security/*.c' -type f | sort)
  python3 scripts/security/test-csharp-process-status.py
else
  printf '[oj-security] gcc unavailable; C sandbox compilation skipped\n'
fi

printf '[oj-security] Go runner tests and vet\n'
if command -v go >/dev/null 2>&1; then
  while IFS= read -r module; do
    (
      directory="$(dirname "$module")"
      name="${directory#services/execution/runners/}"
      name="${name//\//-}"
      cd "$directory"
      coverage_args=()
      if [[ "${TASKFORGE_COVERAGE:-0}" == 1 ]]; then
        results="$ROOT/artifacts/coverage/go/$name"
        mkdir -p "$results"
        coverage_args=(-covermode=atomic -coverprofile="$results/coverage.out")
      fi
      go test -race -count=1 -v "${coverage_args[@]}" ./...
      go vet ./...
      if [[ "${TASKFORGE_COVERAGE:-0}" == 1 ]]; then
        go tool cover -func="$results/coverage.out" > "$results/summary.txt"
        go tool cover -html="$results/coverage.out" -o "$results/index.html"
      fi
    )
  done < <(find services/execution/runners -type d \( -name bin -o -name obj -o -name target \) -prune -o -type f -name go.mod -print | sort)
else
  printf '[oj-security] go unavailable; Go tests skipped\n'
fi

printf '[oj-security] Rust analyzer tests\n'
if command -v cargo >/dev/null 2>&1; then
  (cd services/analyzers/code-analyzer && cargo test --locked)
else
  printf '[oj-security] cargo unavailable; analyzer compilation is verified by its Docker image build\n'
fi

printf '[oj-security] source gates passed; deployed container/network isolation requires a real cluster test\n'
