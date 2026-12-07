import test from 'node:test';
import assert from 'node:assert/strict';
import {
  decisionFindingStatus,
  duplicateFindingStatus,
  filterAccountReviewFindings,
} from '../../src/pages/admin/accountDuplicateReview.mjs';

const pair = (id, status = 'open') => ({
  id, kind: 'duplicate', status, score: 95,
  findingKey: `pair-${id}`,
  data: { accounts: [
    { userId: 'A', displayName: 'Первый', login: 'userA' },
    { userId: 'B', displayName: 'Второй', login: 'userB' },
  ] },
});
const suspicious = { id: 'S', kind: 'suspicious', status: 'open', score: 78, data: { account: { userId: 'C' } } };
const review = (findings, options = {}) => filterAccountReviewFindings({
  findings, tab: 'duplicates', query: '', localActions: {},
  verifiedIds: new Set(), blockedIds: new Set(), ...options,
});

test('duplicate tab initially shows only open pairs, not suspicious accounts or historical merges', () => {
  assert.deepEqual(review([pair('one'), suspicious, pair('two', 'merge-queued'), pair('three', 'resolved-by-merge')]).map((x) => x.id), ['one']);
});

test('verified or blocked pairs are hidden unless just handled during this review session', () => {
  assert.deepEqual(review([pair('one')], { verifiedIds: new Set(['A']), blockedIds: new Set(['B']) }), []);
  assert.deepEqual(review([pair('one', 'merge-queued')], {
    verifiedIds: new Set(['A']), blockedIds: new Set(['B']),
    localActions: { one: { status: 'merge-queued', operationId: 'job' } },
  }).map((x) => x.id), ['one']);
});

test('just-merged and just-decided rows remain in their original order after the server updates them', () => {
  const findings = [pair('first', 'confirmed'), pair('second', 'merge-queued'), pair('third')];
  const localActions = {
    first: { status: 'confirmed' },
    second: { status: 'merge-queued', operationId: 'job-1' },
  };
  assert.deepEqual(review(findings, { localActions }).map((x) => x.id), ['first', 'second', 'third']);
  assert.deepEqual(review([pair('first', 'resolved-by-merge'), ...findings.slice(1)], { localActions }).map((x) => x.id), ['first', 'second', 'third']);
});

test('search still filters local handled entries and a fresh scan does not pin older actions', () => {
  const findings = [pair('first', 'merge-queued'), pair('second')];
  const localActions = { first: { status: 'merge-queued' } };
  assert.deepEqual(review(findings, { localActions, query: 'userA' }).map((x) => x.id), ['first', 'second']);
  assert.deepEqual(review(findings, { localActions, query: 'missing name' }), []);
  assert.deepEqual(review(findings).map((x) => x.id), ['second']);
});

test('suspicious tab keeps the original open/verified filtering', () => {
  const result = filterAccountReviewFindings({
    findings: [pair('first'), suspicious], tab: 'suspicious',
    verifiedIds: new Set(['C']), blockedIds: new Set(),
    localActions: { first: { status: 'confirmed' } },
  });
  assert.deepEqual(result, []);
});

test('decision mapping and asynchronous merge progress are unambiguous', () => {
  assert.equal(decisionFindingStatus('duplicate'), 'confirmed');
  assert.equal(decisionFindingStatus('different'), 'dismissed');
  assert.equal(decisionFindingStatus('ignored'), 'ignored');
  assert.equal(duplicateFindingStatus(pair('one'), { status: 'merge-queued' }), 'merge-queued');
  assert.equal(duplicateFindingStatus(pair('one', 'merge-queued'), { status: 'merge-queued' }, { status: 'completed' }), 'resolved-by-merge');
  assert.equal(duplicateFindingStatus(pair('one', 'merge-queued'), { status: 'merge-queued' }, { status: 'failed' }), 'merge-failed');
  assert.equal(duplicateFindingStatus(pair('one', 'merge-queued'), { status: 'merge-queued' }, { status: 'cancelled' }), 'merge-cancelled');
  assert.equal(duplicateFindingStatus(pair('one', 'resolved-by-merge'), { status: 'merge-queued' }, { status: 'failed' }), 'resolved-by-merge');
});
