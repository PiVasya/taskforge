import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
const source = await readFile(new URL('../../src/features/cluster/clusterModel.js', import.meta.url), 'utf8');
const model = await import(`data:text/javascript;base64,${Buffer.from(source).toString('base64')}`);

test('missing metrics stay missing; zero is a valid measurement', () => {
  for (const missing of [null, undefined, '', 'not-a-number', NaN]) {
    assert.equal(model.number(missing), null);
    assert.equal(model.bytes(missing), model.DASH);
  }
  assert.equal(model.bytes(0), '0 Б');
  assert.equal(model.percent(null, 100), null);
  assert.equal(model.percent(0, 100), 0);
  assert.equal(model.percent(5, 0), null);
  assert.equal(model.percent(150, 100), 100);
});

test('missing CPU steal is displayed as zero percent', () => {
  for (const missing of [null, undefined, '', 'not-a-number', NaN]) assert.equal(model.cpuStealPercent(missing), 0);
  assert.equal(model.cpuStealPercent(0), 0);
  assert.equal(model.cpuStealPercent(1.25), 1.25);
});

test('boolean, whitespace and object metrics are not measurements', () => {
  for (const input of [true, false, '   ', [], {}]) assert.equal(model.number(input), null);
  assert.equal(model.bytes(0.5).includes('undefined'), false);
  assert.equal(model.bytes(-1), model.DASH);
  assert.equal(model.bytes(1024), '1 КБ');
});

test('uptime uses real seconds and keeps missing values unknown', () => {
  assert.equal(model.duration(null), model.DASH);
  assert.equal(model.duration(-1), model.DASH);
  assert.equal(model.duration(0), '0 ч 0 мин');
  assert.equal(model.duration(90061), '1 д 1 ч 1 мин');
});

test('invalid timestamps remain unknown', () => {
  for (const input of [null, undefined, '', 'not a date']) assert.equal(model.dateTime(input), model.DASH);
  assert.notEqual(model.dateTime('2026-12-08T09:00:00Z'), model.DASH);
});

test('compute status requires controller confirmation and matching live pods on the selected node', () => {
  const node = { id: 'a', enabled: true, compute: true, appliedRoles: { ready: true, schedulable: true, compute: true } };
  const dep = { namespace: 'tf', kind: 'Deployment', name: 'execution-worker--a', computeBase: 'execution-worker', nodeId: 'a', ready: 1, desired: 1, current: true };
  const pod = { namespace: 'tf', nodeName: 'a', workloadName: dep.name, phase: 'Running', ready: true };
  const snapshot = { appNamespace: 'tf', workloads: [dep, { ...dep, namespace: 'other' }], pods: [pod, { ...pod, nodeName: 'b' }] };
  const status = () => model.nodeComputeStatus(node, snapshot)[0];
  assert.equal(model.nodeComputeStatus(node, snapshot).length, 1);
  assert.equal(status().settled, true);
  assert.equal(status().ready, 1);
  dep.current = false;
  assert.equal(status().settled, false);
  dep.current = true;
  pod.deletionTimestamp = '2026-12-31T02:00:00Z';
  assert.equal(status().ready, 0);
  node.computeReplicas = { 'execution-worker': 0 };
  dep.ready = dep.desired = 0;
  assert.equal(status().status, 'Останавливается');
  node.appliedRoles.ready = false;
  snapshot.pods = [];
  assert.equal(status().status, 'Остановка не подтверждена');
  assert.equal(status().settled, false);
  node.appliedRoles.ready = true;
  assert.equal(status().status, 'Отключено');
  assert.equal(status().settled, true);
});
