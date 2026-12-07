#!/usr/bin/env python3
"""A required integration gate must execute tests, not return green after skips."""
import sys
from pathlib import Path
from xml.etree import ElementTree

if len(sys.argv) != 2:
    raise SystemExit('Usage: require-executed-tests.py REPORT.trx')
try:
    root = ElementTree.parse(Path(sys.argv[1])).getroot()
    counters = root.find('.//{*}Counters')
    if counters is None:
        raise ValueError('TRX has no test counters')
    total = int(counters.get('total', '0'))
    executed = int(counters.get('executed', '0'))
    passed = int(counters.get('passed', '0'))
    if total < 1 or executed != total or passed != total:
        raise ValueError(f'required tests: total={total}, executed={executed}, passed={passed}; skips are not a pass')
except (OSError, ValueError, ElementTree.ParseError) as error:
    raise SystemExit(f'ERROR: {error}') from error
print(f'PASS: all {total} required integration tests executed successfully.')
