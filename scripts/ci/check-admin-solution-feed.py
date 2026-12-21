#!/usr/bin/env python3
"""Structural ownership and access boundaries of the administrative SSE feed."""
from pathlib import Path
from local_gateway_contract import assert_admin_feed_gateway
import sys

root = Path(__file__).resolve().parents[2]
def body(path):
    return (root / path).read_text(encoding='utf-8-sig')

try:
    # The physical owner is also checked against every EF snapshot by
    # check-database-table-ownership.py and against PostgreSQL by pgedge-smoke.sh.
    route = body('services/solutions/api/Endpoints/Realtime/AdminSolutionEventsEndpoints.cs')
    assert 'IsAdmin(http, cfg)' in route, 'Admin SSE authorization guard is missing'
    assert_admin_feed_gateway()
    for retired in (
        'services/tasks/assignment-api/Endpoints/Realtime/AdminTaskSolutionEventsEndpoints.cs',
        'services/shared/Realtime/AdminSolutionEventPublisher.cs',
        'services/solutions/api/Services/Realtime/AdminSolutionEventBroker.cs',
        'services/education/api/Services/CourseMaps/CourseMapPresenceStore.cs',
    ):
        assert not (root / retired).exists(), f'Retired duplicate owner: {retired}'
    print('PASS: Solutions-owned admin SSE routes and access boundary')
except (AssertionError, OSError) as error:
    print('FAIL: administrative feed boundary:', error, file=sys.stderr)
    sys.exit(1)
