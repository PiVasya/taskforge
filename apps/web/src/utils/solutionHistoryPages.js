// A single in-flight request per tab. Keep the current cursor on failure and
// ignore completions belonging to an abandoned filter, even if abort is ignored.
export function createSolutionHistoryPages(fetchPage, initial = {}, onError = () => {}) {
  let pages = { ...initial };
  const active = new Map();
  const listeners = new Set();
  const publish = (next) => {
    pages = next;
    for (const listener of listeners) listener();
  };
  const put = (tab, page) => publish({ ...pages, [tab]: page });

  function load(tab, days, mode = 'initial') {
    if (active.has(tab)) return active.get(tab).promise;
    const previous = pages[tab];
    if (mode === 'initial' && previous) return Promise.resolve(previous);
    if (mode === 'more' && (!previous?.loaded || !previous.nextCursor)) return Promise.resolve(previous);
    const append = (mode === 'more' || mode === 'retry') && !!previous?.loaded;
    if (append && !previous.nextCursor) return Promise.resolve(previous);
    const cursor = append ? previous.nextCursor : null;
    const controller = new AbortController();
    const request = { controller, promise: null };
    active.set(tab, request);
    request.promise = Promise.resolve().then(() => {
      if (controller.signal.aborted) return null;
      return fetchPage({ tab, days, cursor, signal: controller.signal });
    }).then((result) => {
      if (active.get(tab) !== request || controller.signal.aborted) return null;
      if (!Array.isArray(result?.items) || (result.nextCursor != null && typeof result.nextCursor !== 'string')) {
        throw new Error('Invalid solution history page');
      }
      if (result.nextCursor != null && (result.items.length === 0 || result.nextCursor === cursor)) {
        throw new Error('Invalid solution history cursor');
      }
      // Preserve server order including sub-millisecond timestamp ties.
      const items = append ? [...previous.items] : [];
      const seen = new Set(items.map((item) => `${item.kind}:${item.id}`));
      for (const item of result.items) {
        const key = `${item.kind}:${item.id}`;
        if (!seen.has(key)) { seen.add(key); items.push(item); }
      }
      const next = { loaded: true, loading: false, error: false, items, nextCursor: result.nextCursor ?? null, updatedAt: Date.now() };
      put(tab, next);
      return next;
    }).catch((error) => {
      if (active.get(tab) !== request || controller.signal.aborted) return null;
      const next = { ...previous, loading: false, error: true };
      put(tab, next);
      onError(error);
      return next;
    }).finally(() => {
      if (active.get(tab) === request) active.delete(tab);
    });
    put(tab, { ...previous, loading: true, error: false });
    return request.promise;
  }

  function reset() {
    for (const request of active.values()) request.controller.abort();
    active.clear();
    publish({});
  }

  return {
    load, reset,
    getSnapshot: () => pages,
    subscribe(listener) { listeners.add(listener); return () => listeners.delete(listener); },
  };
}

export function historyTimelineEntry(item) {
  const kind = { compiler: 'code', test: 'tests', image: 'images' }[item.kind] || item.kind;
  return { kind, id: item.id, key: `${kind}:${item.id}`, item };
}
