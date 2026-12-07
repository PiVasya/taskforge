#!/usr/bin/env python3
"""Stream Go test output and reject empty/skipped required integration runs."""
import json
import sys

required = sys.argv[1:]
if not required:
    raise SystemExit('ERROR: expected required test names or subtest names')

started = set()
passed = set()
skipped = set()
for line in sys.stdin:
    event = json.loads(line)
    if event.get('Output'):
        print(event['Output'], end='', flush=True)
    name = event.get('Test')
    if not name:
        continue
    action = event.get('Action')
    key = (event.get('Package', ''), name)
    if action == 'run':
        started.add(key)
    elif action == 'pass':
        passed.add(key)
    elif action == 'skip':
        skipped.add(key)

if not started or started != passed or skipped:
    raise SystemExit(f'ERROR: required integration tests: started={len(started)}, passed={len(passed)}, skipped={len(skipped)}')

for target in required:
    if not any(name == target or name.endswith('/' + target) for _, name in passed):
        raise SystemExit(f'ERROR: required integration test did not execute: {target}')

print(f'PASS: all {len(passed)} required Go tests/subtests executed successfully.')
