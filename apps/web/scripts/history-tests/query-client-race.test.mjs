import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs/promises';

const source = (await fs.readFile(new URL('../../src/data/queryClient.js', import.meta.url), 'utf8'))
  .replace("import { logFrontendEvent } from '../devtools/frontendDiagnostics';", 'const logFrontendEvent = () => {};');
const { QueryClient } = await import(`data:text/javascript;base64,${Buffer.from(source).toString('base64')}`);
const deferred = () => { let resolve, reject; const promise = new Promise((yes, no) => { resolve = yes; reject = no; }); return { promise, resolve, reject }; };

test('route return starts a new request and an aborted response cannot overwrite it', async () => {
  const client = new QueryClient();
  const key = ['course', 'one'];
  const old = deferred();
  const next = deferred();
  let oldSignal;
  const unsubscribe = client.subscribe(key, () => {});
  const first = client.fetchQuery({ queryKey: key, queryFn: ({signal}) => { oldSignal = signal; return old.promise; } });
  await Promise.resolve();
  unsubscribe();
  assert.equal(oldSignal.aborted, true);
  const dispose = client.subscribe(key, () => {});
  const second = client.fetchQuery({ queryKey: key, queryFn: () => next.promise });
  next.resolve('fresh');
  assert.equal(await second, 'fresh');
  old.resolve('obsolete');
  await first;
  assert.equal(client.getQueryData(key), 'fresh');
  dispose(); client.clear();
});

test('a local mutation and account cache clear win over late requests', async () => {
  const client = new QueryClient();
  const key = ['profile', 'me'];
  const old = deferred();
  const first = client.fetchQuery({ queryKey: key, queryFn: () => old.promise });
  await Promise.resolve();
  client.setQueryData(key, 'saved');
  old.resolve('stale');
  await first;
  assert.equal(client.getQueryData(key), 'saved');
  const abandoned = deferred();
  const pending = client.fetchQuery({ queryKey: key, force: true, queryFn: () => abandoned.promise });
  await Promise.resolve();
  client.clear();
  client.setQueryData(key, 'other account');
  abandoned.reject(new Error('old error'));
  await pending;
  assert.equal(client.getQueryState(key).error, null);
  assert.equal(client.getQueryData(key), 'other account');
  client.clear();
});

test('synchronous query failure does not permanently pin a rejected promise', async () => {
  const client = new QueryClient();
  const key = ['news'];
  await assert.rejects(client.fetchQuery({ queryKey: key, retry: 0, queryFn: () => { throw new Error('offline'); } }), /offline/);
  assert.equal(await client.fetchQuery({ queryKey: key, queryFn: () => 'recovered' }), 'recovered');
  client.clear();
});
