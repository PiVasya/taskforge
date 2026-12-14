// read(waitMs) waits on the server's committed-result notification. The only
// client sleep protects rolling updates whose old APIs still ignore waitMs.
export async function waitForResult(read, isPending, options = {}) {
  const { maxAttempts = 30, onUpdate, now = Date.now,
    sleep = (ms) => new Promise(resolve => setTimeout(resolve, ms)) } = options;
  const deadline = now() + maxAttempts * 1200;
  let latest = null;
  for (let i = 0; i < maxAttempts; i += 1) {
    const remaining = deadline - now();
    if (remaining <= 0) break;
    const started = now();
    latest = await read(Math.min(20_000, remaining));
    onUpdate?.(latest, i + 1);
    if (!isPending(latest)) return { solution: latest, timedOut: false };
    const delay = Math.min(Math.max(0, 800 - (now() - started)), deadline - now());
    if (delay > 0) await sleep(delay);
  }
  return { solution: latest, timedOut: true };
}
