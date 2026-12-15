export function splitLeaderboardEntries(entries) {
  const list = Array.isArray(entries) ? entries : [];
  const ranks = new Map();
  for (const entry of list) {
    const rank = Number(entry?.rank);
    if ([1, 2, 3].includes(rank) && !ranks.has(rank)) ranks.set(rank, entry);
  }

  // The first-page ranking must contain the entire top three. Search and
  // pagination may yield fewer participants; in that case use ordinary cards.
  if (![1, 2, 3].every((rank) => ranks.has(rank))) {
    return { podium: [], regular: list };
  }

  const podium = [ranks.get(2), ranks.get(1), ranks.get(3)];
  const hiddenFromGrid = new Set(podium);
  return { podium, regular: list.filter((entry) => !hiddenFromGrid.has(entry)) };
}

export function getLeaderboardName(entry) {
  const login = String(entry?.login || entry?.userLogin || entry?.username || '').trim();
  return entry?.displayName || entry?.userName || entry?.fullName || login || entry?.maskedEmail || entry?.email || 'Пользователь';
}

export function getLeaderboardLogin(entry) {
  return String(entry?.login || entry?.userLogin || entry?.username || '').trim();
}

export function getLeaderboardSolved(entry) {
  return entry?.solvedAssignments ?? entry?.solvedCount ?? entry?.solved ?? 0;
}

// A page is a new animation batch, independent of global rank and podium size.
// Keep delays short even on a large page, and preserve previous row identities.
export function mergeLeaderboardPage(previous, incoming, reset = false) {
  const entries = reset ? [] : [...previous.entries];
  const revealDelays = reset ? new Map() : new Map(previous.revealDelays);
  const seen = new Set(entries.map((entry) => entry?.userId).filter(Boolean).map(String));
  let batchIndex = 0;
  for (const entry of Array.isArray(incoming) ? incoming : []) {
    if (!entry || typeof entry !== 'object') continue;
    const userId = entry.userId ? String(entry.userId) : '';
    if (userId && seen.has(userId)) continue;
    if (userId) seen.add(userId);
    entries.push(entry);
    revealDelays.set(entry, Math.min(batchIndex * 20, 120));
    batchIndex++;
  }
  return { entries, revealDelays };
}

// Rebuilding the GPU scene when more rows are appended causes avoidable gaps
// and lost animation state. Only a change in the actual winners requires it.
export function getLeaderboardPodiumIdentity(entries) {
  if (!Array.isArray(entries)) return '';
  return entries.map((entry) => `${Number(entry?.rank)}:${String(entry?.userId || '')}`).join('|');
}
