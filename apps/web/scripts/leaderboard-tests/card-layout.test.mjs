import test from 'node:test';
import assert from 'node:assert/strict';
import { measureLeaderboardMarquee } from '../../src/components/leaderboardMarqueeMotion.mjs';
import { getLeaderboardRowRevealDelay } from '../../src/components/leaderboardPodiumModel.mjs';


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


test('row reveal delay applies only to initial rows', () => {
  // The podium occupies three slots of page one. Newly fetched rows must not
  // be delayed behind that offset on page two.
  assert.equal(getLeaderboardRowRevealDelay(20, 3, 24), 700);
  assert.equal(getLeaderboardRowRevealDelay(21, 3, 24), null);
  assert.equal(getLeaderboardRowRevealDelay(22, 3, 24), null);
  assert.equal(getLeaderboardRowRevealDelay(23, 3, 24), null);
});
