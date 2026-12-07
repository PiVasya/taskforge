import test from 'node:test';
import assert from 'node:assert/strict';
import {
  positionLeaderboardInlinePreview,
  LEADERBOARD_INLINE_GAP,
} from '../../src/components/leaderboardInlinePreviewPosition.mjs';


test('the preview is placed beside the actual avatar within the viewport', () => {
  const second = positionLeaderboardInlinePreview({
    avatar: { left: 462, right: 540, top: 185, height: 78 },
    viewportWidth: 1700, preferredWidth: 550,
  });
  assert.equal(second.side, 'right');
  assert.ok(second.width > 0 && second.left + second.width <= 1700);
  assert.equal(second.left - LEADERBOARD_INLINE_GAP, 540);
  const first = positionLeaderboardInlinePreview({
    avatar: { left: 810, right: 900, top: 116, height: 90 },
    viewportWidth: 1700, preferredWidth: 550,
  });
  assert.equal(first.side, 'right');
  assert.equal(first.left - LEADERBOARD_INLINE_GAP, 900);
  assert.ok(first.top >= 0 && first.left + first.width <= 1700);
});

test('a right-edge portrait reveals the row on its left instead of clipping off the screen', () => {
  const result = positionLeaderboardInlinePreview({
    avatar: { left: 1402, right: 1480, top: 260, height: 78 },
    viewportWidth: 1700, preferredWidth: 550,
  });
  assert.equal(result.side, 'left');
  assert.equal(result.left + result.width + LEADERBOARD_INLINE_GAP, 1402);
  assert.ok(result.left >= 12);
  assert.ok(result.left + result.width <= 1700 - 12);
  const narrow = positionLeaderboardInlinePreview({
    avatar: { left: 360, right: 450, top: 560, height: 90 },
    viewportWidth: 900, viewportHeight: 600, preferredWidth: 550,
  });
  assert.ok(narrow.top >= 0 && narrow.top < 600);
  assert.ok(narrow.left >= 12);
  assert.ok(narrow.left + narrow.width <= 888);
});
