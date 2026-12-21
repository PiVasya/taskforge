#!/usr/bin/env python3
"""Opt-in real acceptance against the guarded local K3s, with existing fixtures."""
import argparse
import http.client
import json
import os
from pathlib import Path
import re
import selectors
import subprocess
import time
import uuid

ROOT = Path(__file__).resolve().parents[2]
GUARD = ROOT / 'deploy/runtime/guard-taskforge-context.sh'
ENGINES = ('sqlite', 'postgresql', 'mysql')
KINDS = ('code', 'image', 'test', 'math')


def require(condition, label):
    if not condition:
        raise RuntimeError(label)


def uid(value):
    return str(uuid.UUID(value))


def fixtures(path, sql_only=False):
    data = json.loads(path.read_text())
    data['courseId'] = uid(data['courseId'])
    require(set(data['sql']) == set(ENGINES), 'All three SQL engines require fixtures')
    kinds = () if sql_only else KINDS
    for key, row in [(k, data[k]) for k in kinds] + list(data['sql'].items()):
        row['assignmentId'] = uid(row['assignmentId'])
        if key in ENGINES:
            require(isinstance(row['sql'], str) and row['sql'].strip(), key + ': missing SQL')
            if 'engineProfileId' in row:
                row['engineProfileId'] = uid(row['engineProfileId'])
        elif key in ('code', 'image'):
            require(all(isinstance(row.get(x), str) and row[x].strip() for x in ('language', 'code')), key + ': missing code/language')
        else:
            require(isinstance(row.get('answers'), list) and row['answers'], key + ': missing answers')
            for answer in row['answers']:
                uid(answer['questionId' if key == 'test' else 'blockId'])
    return data


class Site:
    def __init__(self, port, user, admin):
        self.port, self.user, self.admin = port, user, admin

    def connect(self, method, path, body=None, role='user', headers=None):
        conn = http.client.HTTPConnection('127.0.0.1', self.port, timeout=30)
        h = {'Accept': 'application/json', **(headers or {})}
        token = {'user': self.user, 'admin': self.admin, 'anon': ''}[role]
        if token:
            h['Authorization'] = 'Bearer ' + token
        if body is not None:
            h['Content-Type'] = 'application/json'
        try:
            conn.request(method, path, None if body is None else json.dumps(body), h)
            return conn, conn.getresponse()
        except BaseException:
            conn.close()
            raise

    def request(self, method, path, body=None, role='user', expected=None, raw=False):
        conn, resp = self.connect(method, path, body, role)
        try:
            require(resp.status == expected if expected is not None else 200 <= resp.status < 300,
                    f'{method} {path.split("?")[0]}: unexpected HTTP {resp.status}')
            if raw or expected is not None:
                return None
            return json.loads(resp.read())
        finally:
            conn.close()

    def poll(self, path, pending):
        deadline = time.monotonic() + 180
        while time.monotonic() < deadline:
            row = self.request('GET', path)
            require(isinstance(row.get(pending), bool), 'Missing pending flag')
            if not row[pending]:
                return row
            time.sleep(1)
        raise RuntimeError('Timed out waiting for a verdict; inspect attempt before retrying')

    def events(self, cursor, expected):
        conn, resp = self.connect('GET', '/api/admin/solution-events', role='admin',
                                  headers={'Accept': 'text/event-stream', 'Last-Event-ID': cursor})
        try:
            require(resp.status == 200 and 'text/event-stream' in resp.getheader('Content-Type', ''), 'Admin SSE unavailable')
            deadline = time.monotonic() + 90
            remaining = set(expected)
            while remaining and time.monotonic() < deadline:
                line = resp.readline(65536)
                require(bool(line), 'Admin SSE disconnected')
                if line.startswith(b'data: '):
                    event = json.loads(line[6:])
                    item = str(event.get('itemId', '')).lower()
                    if item in remaining and event.get('status') in ('Accepted', 'Passed', 'accepted', 'passed'):
                        remaining.remove(item)
            require(not remaining, f'Admin SSE missing {len(remaining)} successful attempts')
        finally:
            conn.close()


def access_checks(site, sql_only=False):
    # Middleware rejects missing credentials before the admin handler runs.
    site.request('GET', '/api/admin/solution-events', role='anon', expected=401)
    site.request('GET', '/api/admin/solution-events', role='user', expected=403)
    if not sql_only:
        # Browser API is not deployed or routed by the isolated K3s generator.
        site.request('POST', '/api/browser/sessions',
                     {'site': 'main', 'path': '/', 'readOnly': False}, role='anon', expected=404)


def acceptance(site, data, sql_only=False):
    site.request('GET', '/health/gateway', raw=True)
    site.request('GET', '/api/courses/' + data['courseId'])
    site.request('GET', '/api/leaderboard?take=10')
    access_checks(site, sql_only=sql_only)
    # Check every fixture and SQL profile before creating any attempt.
    kinds = () if sql_only else KINDS
    for kind, row in [(k, data[k]) for k in kinds] + [('sql', data['sql'][k]) for k in ENGINES]:
        shell = site.request('GET', f'/api/{kind}-assignments/{row["assignmentId"]}/solve-shell')
        require(str(shell.get('courseId', '')).lower() == data['courseId'], 'Fixture is outside the designated test course')
    for engine in ENGINES:
        row = data['sql'][engine]
        spec = site.request('GET', '/api/sql-assignments/' + row['assignmentId'])
        matches = [uid(x['engineProfileId']) for x in spec['targets'] if x['engine'] == engine]
        chosen = row.get('engineProfileId')
        require(chosen in matches if chosen else len(matches) == 1, engine + ': specify an unambiguous enabled profile')
        row['engineProfileId'] = chosen or matches[0]
    cursor = f'{int(time.time() * 1000)}:{uuid.uuid4().hex}'
    # Verify administrator access before consuming quota.
    site.events(cursor, set())
    print('PASS: existing fixtures, gateway, leaderboard and access rules', flush=True)
    ids = set()
    for engine in ENGINES:
        row = data['sql'][engine]
        payload = {**row, 'requestId': str(uuid.uuid4())}
        job = uid(site.request('POST', '/api/sql-solutions/run', payload)['jobId'])
        result = site.poll('/api/sql-solutions/previews/' + job, 'pending')
        require(result.get('status') == 'Previewed' and isinstance(result.get('result'), dict), engine + ': preview failed')
        payload['requestId'] = str(uuid.uuid4())
        item = uid(site.request('POST', '/api/sql-solutions/check', payload)['id'])
        replay = uid(site.request('POST', '/api/sql-solutions/check', payload)['id'])
        require(replay == item, engine + ': repeated request created another submission')
        result = site.poll('/api/sql-solutions/' + item, 'isPending')
        require(result.get('status') == 'Accepted' and str(result.get('sqlEngineProfileId', '')).lower() == row['engineProfileId'], engine + ': graded SQL/profile mismatch')
        hist = site.request('GET', '/api/me/solutions/' + item)
        require(hist.get('status') == 'Accepted' and str(hist.get('assignmentId', '')).lower() == row['assignmentId'], engine + ': missing accepted history')
        ids.add(item)
        print('PASS: SQL ' + engine + ' preview, grading, request replay and history', flush=True)
    for kind in kinds:
        row = data[kind]
        if kind == 'code':
            item = uid(site.request('POST', '/api/code-solutions', row)['id'])
            result = site.poll('/api/code-solutions/' + item, 'isPending')
            require(result.get('status') == 'Accepted', 'code: incorrect verdict')
            hist = site.request('GET', '/api/me/solutions/' + item)
            require(hist.get('status') == 'Accepted', 'code: incorrect history verdict')
        elif kind == 'image':
            result = site.request('POST', '/api/image-solutions', row)
            require(result.get('passed') is True, 'image: incorrect verdict')
            item = uid(result['id'])
            hist = site.request('GET', '/api/me/image-solutions/' + item)
            require(hist.get('passed') is True, 'image: incorrect history verdict')
        else:
            path = f'/api/{kind}-assignments/{row["assignmentId"]}/attempts'
            started = site.request('POST', path)
            item = uid(started['attemptId'])
            payload = {'answers': row['answers']}
            if kind == 'test' and started.get('testRevision'):
                payload['testRevision'] = started['testRevision']
            result = site.request('POST', f'{path}/{item}/submit', payload)
            require(result.get('passed') is True, kind + ': incorrect verdict')
            hist = site.request('GET', f'/api/me/{kind}-attempts/{item}')
            require(hist.get('passed') is True, kind + ': incorrect history verdict')
        require(str(hist.get('assignmentId', hist.get('taskAssignmentId', ''))).lower() == row['assignmentId'], kind + ': history assignment mismatch')
        ids.add(item)
        print('PASS: ' + kind + ' grading and history', flush=True)
    site.events(cursor, ids)
    site.request('GET', '/api/leaderboard?take=10')
    scope = 'SQL-only' if sql_only else 'full-site'
    print(f'PASS: {scope}: {len(ids)} successful attempts in admin SSE and leaderboard readable', flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--fixtures', type=Path, required=True)
    parser.add_argument('--allow-test-attempts', action='store_true', required=True)
    parser.add_argument('--sql-only', action='store_true',
                        help='Exercise all three SQL engines without requiring code/image/test/math fixtures')
    args = parser.parse_args()
    try:
        data = fixtures(args.fixtures, sql_only=args.sql_only)
        user = os.environ.get('TASKFORGE_E2E_USER_TOKEN', '').strip()
        admin = os.environ.get('TASKFORGE_E2E_ADMIN_TOKEN', '').strip()
        require(user and admin and user != admin, 'Separate test-user and admin access tokens required')
        subprocess.run(['bash', str(GUARD)], check=True, timeout=45)
        # Only our own loopback port-forward; never take a caller-supplied URL.
        kubeconfig = os.environ.get('TASKFORGE_KUBECONFIG', '/var/lib/taskforge/kubeconfig')
        proc = subprocess.Popen(['kubectl', '--kubeconfig', kubeconfig, '-n', 'taskforge-v2', 'port-forward', '--address', '127.0.0.1', 'svc/local-gateway', ':8080'], stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
        try:
            with selectors.DefaultSelector() as sel:
                sel.register(proc.stdout, selectors.EVENT_READ)
                deadline = time.monotonic() + 30
                port = None
                while time.monotonic() < deadline and proc.poll() is None:
                    if not sel.select(1):
                        continue
                    match = re.search(rb'Forwarding from 127\.0\.0\.1:(\d+) -> 8080', proc.stdout.readline())
                    if match:
                        port = int(match[1]); break
                require(port is not None, 'Local gateway port-forward not ready')
            acceptance(Site(port, user, admin), data, sql_only=args.sql_only)
        finally:
            proc.terminate()
            try:
                proc.wait(timeout=5)
            except subprocess.TimeoutExpired:
                proc.kill(); proc.wait()
    except RuntimeError as exc:
        print('FAIL:', str(exc), flush=True)
        return 1
    except (OSError, ValueError, KeyError, TypeError, subprocess.SubprocessError, http.client.HTTPException) as exc:
        # Never echo exception text (could include response data or fixture contents).
        print('FAIL:', type(exc).__name__, flush=True)
        return 1
    return 0


if __name__ == '__main__':
    raise SystemExit(main())
