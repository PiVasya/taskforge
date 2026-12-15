export const FRONTEND_LOG_LIMIT_CHOICES_MB = Object.freeze([25, 50, 100, 250, 500]);
export const DEFAULT_FRONTEND_LOG_LIMIT_MB = 100;
export const MAX_FRONTEND_LOG_LIMIT_MB = 500;
export const MAX_DIAGNOSTIC_STRING = 4096;
export const MAX_DIAGNOSTIC_STACK = 16000;

const ROUTE_FAMILIES = new Set(['courses','groups','assignments','task-graph','imports','taskgraph','auth','me','admin','sql','sql-assignments','sql-solutions','code-assignments','code-solutions','image-assignments','image-solutions','test-assignments','math-assignments','leaderboard','activity','browser','site','compiler','files','support','notifications','register','login','profile','assignment','health','news']);
const SAFE_NUMERIC = new Set(['status','durationMs','elapsedMs','startMs','bytes','transferSize','responseBytes','contentLength','width','height','dpr','x','y','count','nodes','edges','lockedNodes','syntheticEdges','version','revision','segmentCount','retry','windowMs','maxEvents','suppressed','staleTime','updatedAt','lineno','colno','sizeBytes','errorCount']);
const SAFE_FLAGS = new Set(['online','persisted','force','fresh','checked','ctrl','meta','alt','shift','accepted','refetch','bypass','dirty','loading','enabled']);
const SAFE_STRINGS = new Set(['GET','HEAD','POST','PUT','PATCH','DELETE','OPTIONS','course-map','support','minecraft-chat','hidden','visible','button','a','input','select','textarea','form','unknown','checkbox','radio','text','fetch','xhr','script','link','img','[redacted]']);

const CONSOLE_SOURCES = new Map([
  ['[BgFxSolarWebgl]', 'background-webgl'],
  ['[BgFxSolarWebgl] WebGL context creation error', 'background-webgl'],
  ['[AETHER]', 'background-aether'],
  ['[TaskForge route]', 'route-boundary'],
  ['TaskForge particles: WebGL unavailable, using CSS fallback', 'leaderboard-webgl-fallback'],
]);
const SAFE_CONSOLE_SOURCES = new Set([...CONSOLE_SOURCES.values(), 'react', 'other']);
const SAFE_ERROR_KINDS = new Set(['Error', 'TypeError', 'RangeError', 'ReferenceError', 'SyntaxError', 'DOMException', 'AbortError', 'other']);

// PerformanceObserver itself can exist in browsers without Long Tasks support.
export function supportsPerformanceEntryType(observer, type) {
  return Array.isArray(observer?.supportedEntryTypes) && observer.supportedEntryTypes.includes(type);
}

// Console events must remain useful without retaining messages, stacks,
// URLs, response payloads, user content or arbitrary object properties.
export function summarizeConsoleDiagnostic(args) {
  const list = Array.isArray(args) ? args : [];
  const first = typeof list[0] === 'string' ? list[0] : '';
  let source = CONSOLE_SOURCES.get(first) || 'other';
  if (source === 'other' && /^(?:Warning: |Minified React error #)/.test(first)) source = 'react';
  let errorCount = 0;
  let errorKind;
  for (const arg of list) {
    if (!(arg instanceof Error)) continue;
    errorCount++;
    if (!errorKind) {
      const name = arg.name;
      errorKind = SAFE_ERROR_KINDS.has(name) ? name : 'other';
    }
  }
  return { source, count: list.length, errorCount, ...(errorKind ? { errorKind } : {}) };
}

export function advanceDiagnosticRateLimit(state, now, maxEvents = 150, windowMs = 1000) {
  const currentTime = Number(now) || 0;
  const limit = Math.max(1, Number(maxEvents) || 1);
  const span = Math.max(1, Number(windowMs) || 1000);
  const previous = state && Number.isFinite(state.startedAt)
    ? state
    : { startedAt: currentTime, count: 0, suppressed: 0 };

  if (currentTime - previous.startedAt >= span || currentTime < previous.startedAt) {
    return {
      state: { startedAt: currentTime, count: 1, suppressed: 0 },
      allowed: true,
      reportSuppressed: Number(previous.suppressed || 0),
    };
  }

  if (previous.count < limit) {
    return {
      state: { ...previous, count: previous.count + 1 },
      allowed: true,
      reportSuppressed: 0,
    };
  }

  return {
    state: { ...previous, suppressed: Number(previous.suppressed || 0) + 1 },
    allowed: false,
    reportSuppressed: 0,
  };
}

export function clampFrontendLogLimitMb(value) {
  const n = Number(value);
  if (!Number.isFinite(n)) return DEFAULT_FRONTEND_LOG_LIMIT_MB;
  return Math.max(25, Math.min(MAX_FRONTEND_LOG_LIMIT_MB, Math.round(n)));
}

export function sanitizeDiagnosticUrl(value) {
  try {
    const parsed = new URL(String(value || ''), 'https://taskforge.invalid');
    const segments = parsed.pathname.split('/').filter(Boolean);
    if (!segments.length) return '/';
    const api = segments[0] === 'api';
    const family = segments[api ? 1 : 0];
    return `${api ? '/api' : ''}/${ROUTE_FAMILIES.has(family) ? family : ':other'}`;
  } catch { return '/:other'; }
}

export function sanitizeDiagnosticValue(value, options = {}, depth = 0, seen = new WeakSet(), key = '') {
  if (value == null) return null;
  if (depth > 4) return '[redacted]';
  if (typeof value === 'string') {
    if (key === 'source') return SAFE_CONSOLE_SOURCES.has(value) ? value : '[redacted]';
    if (key === 'errorKind') return SAFE_ERROR_KINDS.has(value) ? value : '[redacted]';
    if (['url','route','href','pathname','filename'].includes(key)) return sanitizeDiagnosticUrl(value);
    return ['method','hub','state','tag','role','type','transport','initiatorType'].includes(key) && SAFE_STRINGS.has(value) ? value : '[redacted]';
  }
  if (typeof value === 'number') return SAFE_NUMERIC.has(key) && Number.isFinite(value) ? value : '[redacted]';
  if (typeof value === 'boolean') return SAFE_FLAGS.has(key) ? value : '[redacted]';
  if (value instanceof Error) return { error: true };
  if (typeof value !== 'object') return '[redacted]';
  if (seen.has(value)) return '[redacted]';
  seen.add(value);
  if (Array.isArray(value)) return { count: value.length };
  const out = {};
  for (const [childKey, childValue] of Object.entries(value).slice(0, 80)) {
    if (SAFE_NUMERIC.has(childKey) || SAFE_FLAGS.has(childKey) || ['url','route','href','pathname','filename','method','hub','state','tag','role','type','transport','initiatorType','target','error','reason','detail','nested','source','errorKind'].includes(childKey)) {
      out[childKey] = sanitizeDiagnosticValue(childValue, options, depth + 1, seen, childKey);
    }
  }
  return out;
}

export function describeDiagnosticTarget(target) {
  if (!target || typeof target !== 'object') return null;
  const element = target.closest?.('button,a,input,select,textarea,[role],[data-testid]') || target;
  const tag = String(element.tagName || '').toLowerCase() || 'unknown';
  return sanitizeDiagnosticValue({ tag });
}

export function approximateDiagnosticBytes(record) {
  try {
    return new TextEncoder().encode(JSON.stringify(record)).byteLength + 1;
  } catch {
    try { return JSON.stringify(record).length * 2 + 1; } catch { return 256; }
  }
}


// A focused export keeps the map state timeline alongside relevant HTTP,
// navigation and UI errors, without exporting unrelated application activity.
export function isCourseMapDiagnosticEvent(record) {
  const category = String(record?.category || '');
  if (['course-map', 'navigation', 'runtime', 'react', 'stream', 'diagnostics'].includes(category)) return true;
  if (category === 'interaction') return ['click', 'submit'].includes(String(record?.event || ''));
  if (category === 'console') return ['warn', 'error'].includes(String(record?.event || ''));
  if (category === 'realtime') return String(record?.detail?.hub || '') === 'course-map';
  if (category !== 'api' && category !== 'fetch') return false;
  const url = String(record?.detail?.url || '').toLowerCase();
  return /\/api\/(?:courses|assignments|task-graph|imports|taskgraph)(?:\/|\?|$)/.test(url);
}
