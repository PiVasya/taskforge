import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs/promises';

const source = await fs.readFile(new URL('../../src/devtools/frontendDiagnosticsModel.js', import.meta.url), 'utf8');
const model = await import(`data:text/javascript;base64,${Buffer.from(source).toString('base64')}`);

test('frontend log limit is bounded and defaults safely', () => {
  assert.equal(model.clampFrontendLogLimitMb(undefined), 100);
  assert.equal(model.clampFrontendLogLimitMb(1), 25);
  assert.equal(model.clampFrontendLogLimitMb(500), 500);
  assert.equal(model.clampFrontendLogLimitMb(9999), 500);
});

test('diagnostic sanitizer drops arbitrary fields and raw exception content', () => {
  const marker = 'private-unique-sentinel';
  const value = model.sanitizeDiagnosticValue({
    authorization: marker, password: marker, code: marker, answer: marker,
    nested: {status: 500, [marker]: marker}, safe: marker,
    method: 'POST', durationMs: 42, error: new Error(marker),
    url: `/api/courses/${marker}?arbitrary=${marker}`, args: [marker],
  });
  assert.doesNotMatch(JSON.stringify(value), new RegExp(marker));
  assert.equal(value.nested.status, 500);
  assert.equal(value.method, 'POST');
  assert.equal(value.durationMs, 42);
  assert.equal(value.url, '/api/courses');
  assert.equal(model.sanitizeDiagnosticValue(marker), '[redacted]');
});

test('diagnostic URL preserves only the allowlisted route family', () => {
  assert.equal(model.sanitizeDiagnosticUrl('/assignment/123?tab=tests&token=abc#secret'), '/assignment');
  assert.equal(model.sanitizeDiagnosticUrl('https://secret-host.test/api/courses/secret?arbitrary=secret'), '/api/courses');
  assert.equal(model.sanitizeDiagnosticUrl('/private-secret-path?value=secret'), '/:other');
});

test('prefetch cache is garbage-collected even when it never had a subscriber', async () => {
  let source = await fs.readFile(new URL('../../src/data/queryClient.js', import.meta.url), 'utf8');
  source = source.replace("import { logFrontendEvent } from '../devtools/frontendDiagnostics';", "const logFrontendEvent = () => {};");
  const query = await import(`data:text/javascript;base64,${Buffer.from(source).toString('base64')}`);
  const client = new query.QueryClient({ defaultGcTime: 15 });
  await client.prefetchQuery({ queryKey: ['course-bundle', 'child'], queryFn: async () => ({ heavy: true }), staleTime: 1000 });
  assert.deepEqual(client.getQueryData(['course-bundle', 'child']), { heavy: true });
  await new Promise((resolve) => setTimeout(resolve, 35));
  assert.equal(client.getQueryData(['course-bundle', 'child']), undefined);
});

test('diagnostic flood limiter records a bounded sample and reports suppressed bursts', () => {
  let state = null;
  let allowed = 0;
  for (let index = 0; index < 500; index += 1) {
    const gate = model.advanceDiagnosticRateLimit(state, 1000, 150, 1000);
    state = gate.state;
    if (gate.allowed) allowed += 1;
  }
  assert.equal(allowed, 150);
  assert.equal(state.suppressed, 350);

  const nextWindow = model.advanceDiagnosticRateLimit(state, 2001, 150, 1000);
  assert.equal(nextWindow.allowed, true);
  assert.equal(nextWindow.reportSuppressed, 350);
  assert.equal(nextWindow.state.count, 1);
  assert.equal(nextWindow.state.suppressed, 0);
});


test('focused course map export keeps map events and related requests but drops unrelated activity', () => {
  const entry = (category, event, detail = {}) => ({ category, event, detail });
  assert.equal(model.isCourseMapDiagnosticEvent(entry('course-map', 'DIRTY_SET', { version: 80 })), true);
  assert.equal(model.isCourseMapDiagnosticEvent(entry('api', 'response', { url: '/api/courses/olympiad/map', status: 409 })), true);
  assert.equal(model.isCourseMapDiagnosticEvent(entry('fetch', 'request', { url: '/api/courses/olympiad/learning-map/stream' })), true);
  assert.equal(model.isCourseMapDiagnosticEvent(entry('navigation', 'route')), true);
  assert.equal(model.isCourseMapDiagnosticEvent(entry('runtime', 'window-error')), true);
  assert.equal(model.isCourseMapDiagnosticEvent(entry('interaction', 'click')), true);
  assert.equal(model.isCourseMapDiagnosticEvent(entry('interaction', 'key')), false);
  assert.equal(model.isCourseMapDiagnosticEvent(entry('api', 'response', { url: '/api/admin/cluster/stats' })), false);
  assert.equal(model.isCourseMapDiagnosticEvent(entry('realtime', 'connected', { hub: 'support' })), false);
  assert.equal(model.isCourseMapDiagnosticEvent(entry('realtime', 'reconnecting', { hub: 'course-map' })), true);
  assert.equal(model.isCourseMapDiagnosticEvent(entry('console', 'warn', { args: ['unrelated'] })), true);
});


test('Firefox-like performance observers subscribe only to supported entry types', () => {
  assert.equal(model.supportsPerformanceEntryType({ supportedEntryTypes: ['resource', 'mark'] }, 'longtask'), false);
  assert.equal(model.supportsPerformanceEntryType({ supportedEntryTypes: ['resource', 'mark'] }, 'resource'), true);
  assert.equal(model.supportsPerformanceEntryType({ supportedEntryTypes: ['longtask'] }, 'longtask'), true);
  assert.equal(model.supportsPerformanceEntryType({}, 'longtask'), false);
  assert.equal(model.supportsPerformanceEntryType(undefined, 'resource'), false);
});

test('console reports an allowlisted component and exception kind without leaking content', () => {
  const secret = 'private-console-sentinel';
  const summary = model.summarizeConsoleDiagnostic(['[TaskForge route]', new TypeError(secret), { token: secret }]);
  assert.deepEqual(summary, { source: 'route-boundary', count: 3, errorCount: 1, errorKind: 'TypeError' });
  assert.deepEqual(model.sanitizeDiagnosticValue(summary), summary);
  const unknown = new Error(secret);
  unknown.name = secret;
  assert.deepEqual(model.summarizeConsoleDiagnostic([secret, unknown]), { source: 'other', count: 2, errorCount: 1, errorKind: 'other' });
  assert.doesNotMatch(JSON.stringify(model.sanitizeDiagnosticValue({ source: secret, errorKind: secret })), new RegExp(secret));
});
