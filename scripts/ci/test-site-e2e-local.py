#!/usr/bin/env python3
"""Validate the live SQL acceptance driver's decisions with controlled responses.

No cluster is contacted here; this proves the driver rejects misleading PASS
results and that SQL-only acceptance does not depend on optional graphics.
"""
from contextlib import redirect_stdout
from copy import deepcopy
import importlib.util
import io
import json
from pathlib import Path
import tempfile
import unittest
import uuid

ROOT = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location('site_e2e', ROOT / 'scripts/tests/site-e2e-local.py')
e2e = importlib.util.module_from_spec(spec)
spec.loader.exec_module(e2e)


def fixture():
    return {'courseId': str(uuid.uuid4()), 'sql': {
        engine: {'assignmentId': str(uuid.uuid4()), 'engineProfileId': str(uuid.uuid4()),
                 'sql': 'select 42'} for engine in ('sqlite', 'postgresql', 'mysql')
    }}


class Response:
    def __init__(self, status, payload=None, stream=None):
        self.status = status
        self.content_type = 'text/event-stream' if stream is not None else 'application/json'
        self.body = io.BytesIO(stream if stream is not None else json.dumps(payload).encode())

    def read(self):
        return self.body.read()

    def readline(self, limit):
        return self.body.readline(limit)

    def getheader(self, name, default=None):
        return self.content_type if name.lower() == 'content-type' else default

    def close(self):
        self.body.close()


class ControlledSite(e2e.Site):
    """Substitute HTTP responses; execute the driver's real request/poll/SSE code.

    Route responses are independent of the status the caller expects. Unknown
    method/path combinations fail the fixture instead of silently passing.
    """
    def __init__(self, data, fault=None):
        super().__init__(0, 'test-user', 'test-admin')
        self.data, self.fault = data, fault
        self.posts, self.submissions, self.history = [], {}, {}
        self.connections, self.previews = [], {}
        self.event_ids = None

    def connect(self, method, path, body=None, role='user', headers=None):
        self.connections.append((method, path, role))
        response = self.route(method, path, body, role)
        return response, response

    def route(self, method, path, body, role):
        if method == 'GET' and path == '/health/gateway':
            return Response(200, {'ok': True})
        if method == 'GET' and path == '/api/admin/solution-events':
            status = {'anon': 401, 'user': 403, 'admin': 200}[role]
            if self.fault == 'anonymous-admin-access' and role == 'anon':
                status = 200
            if self.fault == 'ordinary-admin-access' and role == 'user':
                status = 200
            if status != 200:
                return Response(status, {'code': 'AUTH_REQUIRED' if status == 401 else 'ADMIN_REQUIRED'})
            self.event_ids = set(self.history)
            events = b''.join(('data: ' + json.dumps({'itemId': item, 'status': row['status']}) + '\n\n').encode()
                              for item, row in self.history.items())
            return Response(status, stream=events)
        if method == 'POST' and path == '/api/browser/sessions':
            return Response(201 if self.fault == 'retired-browser-enabled' else 404, {})
        if role != 'user':
            raise AssertionError('SQL acceptance fixture requires the ordinary test-user role')
        if method == 'GET' and path in ('/api/courses/' + self.data['courseId'], '/api/leaderboard?take=10'):
            return Response(200, {})
        if method == 'POST' and path in ('/api/sql-solutions/run', '/api/sql-solutions/check'):
            self.posts.append((path, deepcopy(body)))
            if path == '/api/sql-solutions/run':
                job = str(uuid.uuid4())
                self.previews[job] = {'status': 'Previewed', 'pending': False, 'result': {}}
                return Response(200, {'jobId': job})
            key = body['requestId']
            if key in self.submissions and self.fault == 'duplicate':
                return Response(200, {'id': str(uuid.uuid4())})
            status = 200 if key in self.submissions else 202
            if key not in self.submissions:
                item = str(uuid.uuid4())
                self.submissions[key] = item
                self.history[item] = {'status': 'Accepted', 'assignmentId': body['assignmentId'],
                                      'sqlEngineProfileId': body['engineProfileId'], 'isPending': False}
            return Response(status, {'id': self.submissions[key]})
        if method == 'GET':
            for engine, row in self.data['sql'].items():
                base = '/api/sql-assignments/' + row['assignmentId']
                if path == base + '/solve-shell':
                    return Response(200, {'courseId': str(uuid.uuid4()) if self.fault == 'wrong-course' else self.data['courseId']})
                if path == base:
                    return Response(200, {'targets': [{'engine': engine, 'engineProfileId': row['engineProfileId']}]})
            if path.startswith('/api/sql-solutions/previews/'):
                return Response(200, self.previews[path.rsplit('/', 1)[1]])
            if path.startswith('/api/me/solutions/'):
                return Response(200, self.history[path.rsplit('/', 1)[1]])
            if path.startswith('/api/sql-solutions/'):
                result = dict(self.history[path.rsplit('/', 1)[1]])
                if self.fault == 'wrong-profile':
                    result['sqlEngineProfileId'] = str(uuid.uuid4())
                if self.fault == 'wrong-verdict':
                    result['status'] = 'JudgeUnavailable'
                return Response(200, result)
        raise AssertionError('Unexpected method/path in the controlled HTTP fixture')


class SqlAcceptanceTests(unittest.TestCase):
    def load(self, data, sql_only):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / 'fixtures.json'
            path.write_text(json.dumps(data))
            return e2e.fixtures(path, sql_only=sql_only)

    def test_sql_only_needs_no_graphics_or_other_assignment_fixtures(self):
        data = fixture()
        self.assertEqual(self.load(data, True), data)

    def test_all_three_engines_are_required_even_in_sql_only_mode(self):
        data = fixture()
        del data['sql']['mysql']
        with self.assertRaisesRegex(RuntimeError, 'All three SQL engines'):
            self.load(data, True)

    def test_full_site_mode_still_requires_its_assignment_fixtures(self):
        with self.assertRaises(KeyError):
            self.load(fixture(), False)

    def test_sql_only_checks_preview_idempotency_history_and_three_sse_results(self):
        data = fixture()
        site = ControlledSite(data)
        output = io.StringIO()
        with redirect_stdout(output):
            e2e.acceptance(site, data, sql_only=True)
        previews = [payload for path, payload in site.posts if path.endswith('/run')]
        checks = [payload for path, payload in site.posts if path.endswith('/check')]
        self.assertEqual(len(previews), 3)
        self.assertEqual(len(checks), 6)
        self.assertEqual(len(site.submissions), 3)
        self.assertEqual(site.event_ids, set(site.submissions.values()))
        for index in range(0, 6, 2):
            self.assertEqual(checks[index], checks[index + 1])
        self.assertIn('SQL-only: 3 successful attempts', output.getvalue())
        self.assertNotIn('full-site', output.getvalue())
        self.assertNotIn(('POST', '/api/browser/sessions', 'anon'), site.connections)
        self.assertIn(('GET', '/api/admin/solution-events', 'anon'), site.connections)
        self.assertIn(('GET', '/api/admin/solution-events', 'user'), site.connections)

    def test_controlled_transport_enforces_actual_auth_status_and_rejects_unknown_routes(self):
        site = ControlledSite(fixture())
        with self.assertRaisesRegex(RuntimeError, 'unexpected HTTP 401'):
            site.request('GET', '/api/admin/solution-events', role='anon', expected=403)
        with self.assertRaisesRegex(RuntimeError, 'unexpected HTTP 403'):
            site.request('GET', '/api/admin/solution-events', role='user', expected=200)
        with self.assertRaisesRegex(RuntimeError, 'unexpected HTTP 404'):
            site.request('POST', '/api/browser/sessions', {}, role='anon', expected=401)
        with self.assertRaisesRegex(AssertionError, 'Unexpected method/path'):
            site.request('DELETE', '/api/sql-solutions', {})

    def test_full_site_preflight_checks_the_actual_unrouted_browser_endpoint(self):
        site = ControlledSite(fixture())
        e2e.access_checks(site, sql_only=False)
        self.assertEqual(site.connections, [
            ('GET', '/api/admin/solution-events', 'anon'),
            ('GET', '/api/admin/solution-events', 'user'),
            ('POST', '/api/browser/sessions', 'anon')])
        with self.assertRaisesRegex(RuntimeError, 'unexpected HTTP 201'):
            e2e.access_checks(ControlledSite(fixture(), 'retired-browser-enabled'), sql_only=False)

    def test_incorrect_admin_access_fails_before_any_sql_submission(self):
        for fault in ('anonymous-admin-access', 'ordinary-admin-access'):
            with self.subTest(fault=fault):
                data = fixture()
                site = ControlledSite(data, fault)
                with self.assertRaisesRegex(RuntimeError, 'unexpected HTTP 200'):
                    e2e.acceptance(site, data, sql_only=True)
                self.assertEqual(site.posts, [])

    def test_changed_replay_id_wrong_profile_and_failed_verdict_are_rejected(self):
        for fault, error in [('duplicate', 'another submission'),
                             ('wrong-profile', 'SQL/profile mismatch'),
                             ('wrong-verdict', 'SQL/profile mismatch')]:
            with self.subTest(fault=fault), redirect_stdout(io.StringIO()):
                data = fixture()
                with self.assertRaisesRegex(RuntimeError, error):
                    e2e.acceptance(ControlledSite(data, fault), data, sql_only=True)

    def test_wrong_course_is_rejected_before_consuming_user_quota(self):
        data = fixture()
        site = ControlledSite(data, 'wrong-course')
        with self.assertRaisesRegex(RuntimeError, 'outside the designated test course'):
            e2e.acceptance(site, data, sql_only=True)
        self.assertEqual(site.posts, [])


if __name__ == '__main__':
    unittest.main(verbosity=2)
