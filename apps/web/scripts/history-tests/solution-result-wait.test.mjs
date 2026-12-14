import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';

const source = readFileSync(new URL('../../src/utils/solutionResultWait.js', import.meta.url), 'utf8');
const { waitForResult } = await import(`data:text/javascript;base64,${Buffer.from(source).toString('base64')}`);
const pending = (row) => row.status === 'Queued';

test('completed long-poll returns immediately without a client poll delay', async () => {
  const calls = [];
  const result = await waitForResult(async waitMs => { calls.push(waitMs); return { status: 'Accepted' }; }, pending, {
    now: () => 0, sleep: () => { throw new Error('A committed result must not sleep'); },
  });
  assert.deepEqual(calls, [20_000]);
  assert.equal(result.timedOut, false);
  assert.equal(result.solution.status, 'Accepted');
});

test('actual server wait consumes the elapsed budget without an extra browser pause', async () => {
  let time = 0;
  const calls = [];
  const updates = [];
  const result = await waitForResult(async waitMs => {
    calls.push(waitMs);
    if (calls.length === 1) { time += waitMs; return { status: 'Queued' }; }
    time += 12;
    return { status: 'Accepted' };
  }, pending, {
    maxAttempts: 18, now: () => time,
    sleep: () => { throw new Error('Server already performed the wait'); },
    onUpdate: row => updates.push(row.status),
  });
  assert.deepEqual(calls, [20_000, 1600]);
  assert.deepEqual(updates, ['Queued', 'Accepted']);
  assert.equal(result.timedOut, false);
});

test('old immediate-poll API cannot create a busy retry loop during a rolling update', async () => {
  let time = 0;
  let calls = 0;
  const sleeps = [];
  const result = await waitForResult(async () => { calls++; return { status: 'Queued' }; }, pending, {
    maxAttempts: 3, now: () => time, sleep: async ms => { sleeps.push(ms); time += ms; },
  });
  assert.equal(calls, 3);
  assert.deepEqual(sleeps, [800, 800, 800]);
  assert.equal(result.timedOut, true);
});

test('a permanently queued result stops at the original wall-time budget', async () => {
  let time = 0;
  const calls = [];
  const result = await waitForResult(async waitMs => {
    calls.push(waitMs); time += waitMs; return { status: 'Queued' };
  }, pending, { maxAttempts: 18, now: () => time, sleep: () => { throw new Error('Unexpected sleep'); } });
  assert.deepEqual(calls, [20_000, 1600]);
  assert.equal(time, 21_600);
  assert.equal(result.timedOut, true);
});

test('network errors remain errors instead of claiming a terminal verdict', async () => {
  await assert.rejects(() => waitForResult(async () => { throw new Error('connection lost'); }, pending), /connection lost/);
});
