import test from 'node:test';
import assert from 'node:assert/strict';
import { measureLeaderboardMarquee } from '../../src/components/leaderboardMarqueeMotion.mjs';
import { mergeLeaderboardPage } from '../../src/components/leaderboardPodiumModel.mjs';


test('marquee stays still when text fits and animates only for an actual overflow', () => {
  assert.deepEqual(measureLeaderboardMarquee(150, 180), { overflow: false, distance: 0, duration: 0 });
  assert.deepEqual(measureLeaderboardMarquee(180, 180), { overflow: false, distance: 0, duration: 0 });
  assert.deepEqual(measureLeaderboardMarquee(181, 180), { overflow: false, distance: 0, duration: 0 });
  const animated = measureLeaderboardMarquee(480, 180);
  assert.equal(animated.overflow, true);
  assert.equal(animated.distance, 508);
  assert.ok(animated.duration > 9 && animated.duration < 40);
  assert.equal(measureLeaderboardMarquee(50000, 120).duration, 40);
});

test('marquee handles hidden/invalid viewport measurements without starting an animation', () => {
  assert.equal(measureLeaderboardMarquee(500, 0).overflow, false);
  assert.equal(measureLeaderboardMarquee(Number.NaN, 180).overflow, false);
  assert.equal(measureLeaderboardMarquee(300, Number.POSITIVE_INFINITY).overflow, false);
});

test('long text triggers the marquee when it exceeds the viewport', () => {
  assert.equal(measureLeaderboardMarquee(800, 240).overflow, true);
});


test('overlapping pages do not duplicate or restart rows; resetting replaces the batch', () => {
  const first = { userId: 'old', rank: 1 };
  const next = { userId: 'new', rank: 2 };
  const previous = mergeLeaderboardPage({ entries: [], revealDelays: new Map() }, [first], true);
  const appended = mergeLeaderboardPage(previous, [{ ...first }, next, { ...next }]);
  assert.deepEqual(appended.entries, [first, next]);
  assert.equal(appended.entries[0], first);
  assert.equal(appended.revealDelays.get(first), previous.revealDelays.get(first));
  assert.equal(appended.revealDelays.get(next), 0);
  const reset = mergeLeaderboardPage(appended, [next], true);
  assert.deepEqual(reset.entries, [next]);
  assert.equal(reset.revealDelays.has(first), false);
});
