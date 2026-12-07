import test from 'node:test';
import assert from 'node:assert/strict';
import { BATCH_SIZE, DEFAULT_FILTERS, directoryRequest, createDirectorySession, selectSort, activeFilters, accountStatus, formatCount, formatDate } from '../../src/features/admin-users/directoryModel.mjs';

const users = (start, count) => Array.from({ length: count }, (_, i) => ({ id: `u${start+i}` }));
function fixture(fetchPage, filters = DEFAULT_FILTERS) {
  const snapshots = [];
  const session = createDirectorySession({ filters, fetchPage, publish: value => snapshots.push(value) });
  return { ...session, latest: () => snapshots.at(-1), snapshots };
}
const deferred = () => { let resolve, reject; const promise = new Promise((a,b) => {resolve=a; reject=b;}); return { promise, resolve, reject }; };

test('all filters go to the server with a fixed, bounded batch', () => {
  assert.deepEqual(directoryRequest({ ...DEFAULT_FILTERS, query: ' name ', status: '', role: 'Admin', accountType: 'ai', linkedOnly: true, sortBy: 'rating', sortDir: 'asc' }, 100),
    { query:'name', status:'all', role:'Admin', accountType:'ai', linkedOnly:true, sortBy:'rating', sortDir:'asc', skip:100, take:BATCH_SIZE });
});
test('first request loads only one batch; subsequent requests append and stop at total', async () => {
  const calls = [];
  const f = fixture(async request => {calls.push(request.skip); return {items:users(request.skip, Math.min(115-request.skip,50)),total:115,skip:request.skip};});
  await f.next(); assert.deepEqual(calls,[0]); assert.equal(f.latest().items.length,50); assert.equal(f.latest().hasMore,true);
  await f.next(); await f.next(); await f.next();
  assert.deepEqual(calls,[0,50,100]); assert.equal(f.latest().items.length,115); assert.equal(f.latest().hasMore,false);
});
test('scroll and click cannot start overlapping requests', async () => {
  const d=deferred(); let calls=0;
  const f=fixture(()=>{calls++;return d.promise;}); const p=f.next(); await f.next(); await f.next();
  assert.equal(calls,1); d.resolve({items:users(0,50),total:100}); await p; assert.equal(f.latest().loading,false);
});
test('stale generation ignores late response even if server ignores cancellation', async () => {
  const d=deferred(); let signal;
  const f=fixture((_,opts)=>{signal=opts.signal;return d.promise;}); const p=f.next(); const count=f.snapshots.length;
  f.cancel(); assert.equal(signal.aborted,true); d.resolve({items:users(0,50),total:100}); await p;
  assert.equal(f.snapshots.length,count);
  const fresh=fixture(async request=>({items:[{id:request.query}],total:1}),{...DEFAULT_FILTERS,query:'new'});
  await fresh.next(); assert.deepEqual(fresh.latest().items,[{id:'new'}]);
});
test('append error preserves list and retries exactly the failed offset', async () => {
  const calls=[]; let fail=true;
  const f=fixture(async req=>{calls.push(req.skip); if(req.skip===50&&fail){fail=false;throw new Error('test');}return {items:users(req.skip,50),total:100};});
  await f.next(); await f.next(); assert.equal(f.latest().items.length,50); assert.ok(f.latest().error); assert.equal(f.latest().nextOffset,50);
  await f.next(); assert.equal(f.latest().error,null); assert.equal(f.latest().items.length,100); assert.deepEqual(calls,[0,50,50]);
});
test('initial error is retryable', async () => {
  let calls=0; const f=fixture(async()=>{if(++calls===1)throw new Error('test');return {items:users(0,1),total:1};});
  await f.next(); assert.ok(f.latest().error); await f.next(); assert.equal(f.latest().items.length,1);
});
test('overlapping server pages deduplicate by UUID but advance raw offset', async () => {
  const calls=[]; const f=fixture(async req=>{calls.push(req.skip);return {items:req.skip===0?users(0,50):req.skip===50?users(49,50):users(100,1),total:101};});
  await f.next(); await f.next(); await f.next(); assert.deepEqual(calls,[0,50,100]); assert.equal(f.latest().items.length,100); assert.equal(f.latest().hasMore,false);
});
test('an empty page ends scrolling instead of retrying endlessly after deletion', async () => {
  let calls=0;const f=fixture(async()=>{calls++;return {items:[],total:70};}); await f.next();await f.next();assert.equal(calls,1);assert.equal(f.latest().hasMore,false);
});
test('malformed response fails closed and never appends partial data', async () => {
  for(const payload of [{items:users(0,51),total:51},{items:[{}],total:1},{items:users(0,1),total:-1},{items:users(0,1),total:1,skip:50}]) {
    const f=fixture(async()=>payload);await f.next();assert.ok(f.latest().error);assert.equal(f.latest().items.length,0);
  }
});
test('global summary and unavailable data are preserved, not calculated from the page', async () => {
  const stats={total:538,active:459,linked:null}; const f=fixture(async()=>({items:users(0,50),total:459,stats,warnings:['unavailable'],roles:['User']}));
  await f.next(); assert.equal(f.latest().stats,stats);assert.deepEqual(f.latest().warnings,['unavailable']);assert.equal(formatCount(null),'—');assert.equal(formatCount(0),'0');
});
test('sort controls preserve filters, use natural initial direction and reject unknown fields', () => {
  const filters={...DEFAULT_FILTERS,role:'Admin',linkedOnly:true};assert.deepEqual(selectSort(filters,'fullName'),{...filters,sortBy:'fullName',sortDir:'asc'});
  assert.equal(selectSort(filters,'x'),filters);assert.deepEqual(activeFilters(filters).map(x=>x.key),['role','linkedOnly']);
});
test('account states and invalid dates are explicit', () => {
  assert.equal(accountStatus({blocked:true}).tone,'blocked'); assert.equal(accountStatus({accountStatus:'deleted'}).label,'Удалён');
  assert.equal(formatDate(null),'—');assert.equal(formatDate('invalid'),'—');assert.match(formatDate('2026-12-06T12:15:00Z'),/06\.12\.2026/);
});
