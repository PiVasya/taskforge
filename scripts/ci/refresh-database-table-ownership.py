#!/usr/bin/env python3
"""Explicitly synchronize one owner's inventory from an EF-generated snapshot.

This never generates or applies migrations and never moves database tables.
Run only after reviewing the new EF migration for that service.
"""
import argparse
import importlib.util
import json
import re
from pathlib import Path

spec = importlib.util.spec_from_file_location('ownership', Path(__file__).with_name('check-database-table-ownership.py'))
owner = importlib.util.module_from_spec(spec)
spec.loader.exec_module(owner)
parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument('service', choices=sorted(owner.SOURCES))
args = parser.parse_args()
source = owner.ROOT / owner.SOURCES[args.service]
actual = sorted(set(re.findall(r'\.ToTable\("([^"]+)"', source.read_text(encoding='utf-8-sig'))))
if not actual:
    raise SystemExit('Refusing to refresh from an empty snapshot')
mapping = json.loads(owner.MAPPING.read_text(encoding='utf-8'))
if set(mapping) != set(owner.SOURCES):
    raise SystemExit('Unexpected database owners; review manually')
if set(mapping[args.service]) == set(actual):
    print('No inventory changes')
else:
    print('Added:', sorted(set(actual) - set(mapping[args.service])))
    print('Removed:', sorted(set(mapping[args.service]) - set(actual)))
    mapping[args.service] = actual
    owner.MAPPING.write_text(json.dumps(mapping, indent=2, ensure_ascii=False) + '\n', encoding='utf-8')
