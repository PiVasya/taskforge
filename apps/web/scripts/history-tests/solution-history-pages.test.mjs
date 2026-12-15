import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';

const source = readFileSync(new URL('../../src/utils/solutionHistoryPages.js', import.meta.url), 'utf8');
const { createSolutionHistoryPages, historyTimelineEntry } = await import(`data:text/javascript;base64,${Buffer.from(source).toString('base64')}`);
const item = (id, kind = 'code') => ({ id, kind });
const page = (items, nextCursor = null) => ({ items, nextCursor });
function deferred() {
  let resolve, reject;
  const promise = new Promise((ok, fail) => { resolve = ok; reject = fail; });
  return { promise, resolve, reject };
}

test('cold all tab issues exactly one request even on repeated initial loads', async () => {
  const pending = deferred();
  const calls = [];
  const store = createSolutionHistoryPages((args) => { calls.push(args); return pending.promise; });
  const first = store.load('all', null);
  assert.equal(first, store.load('all', null));
  assert.equal(first, store.load('all', null));
  pending.resolve(page([item('sql', 'sql'), item('math', 'math')]));
  await first;
  await store.load('all', null);
  assert.deepEqual(calls.map(x => [x.tab, x.cursor]), [['all', null]]);
  assert.deepEqual(store.getSnapshot().all.items.map(x => x.id), ['sql', 'math']);
});

test('a tab only loads its own page, returning to it reuses the loaded page', async () => {
  const calls = [];
  const store = createSolutionHistoryPages(async ({tab}) => { calls.push(tab); return page([item(tab, tab)]); });
  await store.load('all', null);
  await store.load('sql', null);
  await store.load('all', null);
  assert.deepEqual(calls, ['all', 'sql']);
});

test('pagination is single-flight, preserves server order and stops at end', async () => {
  const calls = [];
  const store = createSolutionHistoryPages(async ({cursor}) => {
    calls.push(cursor);
    return cursor ? page([item('b', 'sql'), item('c', 'test')]) : page([item('b', 'sql'), item('a')], 'next');
  });
  await store.load('all', null);
  const more = store.load('all', null, 'more');
  assert.equal(more, store.load('all', null, 'more'));
  assert.deepEqual(store.getSnapshot().all.items.map(x => x.id), ['b', 'a']);
  await more;
  await store.load('all', null, 'more');
  assert.deepEqual(calls, [null, 'next']);
  assert.deepEqual(store.getSnapshot().all.items.map(x => x.id), ['b', 'a', 'c']);
  assert.equal(store.getSnapshot().all.nextCursor, null);
});

test('failed append retains rows and retries the same cursor', async () => {
  const calls = [];
  const store = createSolutionHistoryPages(async ({cursor}) => {
    calls.push(cursor);
    if (calls.length === 2) throw new Error('unavailable');
    return cursor ? page([item('b')]) : page([item('a')], 'next');
  });
  await store.load('all', null);
  await store.load('all', null, 'more');
  assert.equal(store.getSnapshot().all.error, true);
  assert.equal(store.getSnapshot().all.nextCursor, 'next');
  assert.deepEqual(store.getSnapshot().all.items.map(x => x.id), ['a']);
  await store.load('all', null); // no unsolicited retry
  await store.load('all', null, 'retry');
  assert.deepEqual(calls, [null, 'next', 'next']);
  assert.deepEqual(store.getSnapshot().all.items.map(x => x.id), ['a', 'b']);
});

test('reset aborts obsolete filters and late completion cannot replace new rows', async () => {
  const old = deferred();
  let oldSignal;
  const store = createSolutionHistoryPages(({days, signal}) => {
    if (days === null) { oldSignal = signal; return old.promise; }
    return Promise.resolve(page([item('new')]));
  });
  const first = store.load('all', null);
  await Promise.resolve();
  store.reset();
  assert.equal(oldSignal.aborted, true);
  await store.load('all', 7);
  old.resolve(page([item('old')]));
  await first;
  assert.deepEqual(store.getSnapshot().all.items.map(x => x.id), ['new']);
});

test('a failure before first page is retryable and never cached as an empty success', async () => {
  let count = 0;
  const store = createSolutionHistoryPages(async () => {
    if (++count === 1) throw new Error('unavailable');
    return page([]);
  });
  await store.load('all', null);
  assert.equal(store.getSnapshot().all.error, true);
  assert.notEqual(store.getSnapshot().all.loaded, true);
  await store.load('all', null, 'retry');
  assert.equal(store.getSnapshot().all.loaded, true);
  assert.equal(store.getSnapshot().all.error, false);
});

test('invalid response cursor does not advance history', async () => {
  const store = createSolutionHistoryPages(async () => page([], 'next'));
  await store.load('all', null);
  assert.equal(store.getSnapshot().all.error, true);
});

test('all six stored kinds map to the correct existing detail endpoint category', () => {
  const kinds = ['compiler', 'code', 'sql', 'test', 'math', 'image'];
  assert.deepEqual(kinds.map(kind => historyTimelineEntry(item('a', kind)).kind), ['code', 'code', 'sql', 'tests', 'math', 'images']);
});
