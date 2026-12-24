import api from './http';

function emitQuotaChanged() {
  try { window.dispatchEvent(new Event('quota:changed')); } catch {}
}

export async function submitCodeSolution(assignmentId, payload) {
  const res = await api.post('/api/code-solutions', { assignmentId, ...payload });
  emitQuotaChanged();
  return res.data;
}

export const listCodeSubmissions = async (assignmentId) =>
  (await api.get('/api/code-solutions', { params: { assignmentId } })).data;

export const getCodeSubmission = async (_assignmentId, submissionId, options = {}) => {
  const waitMs = Number.isFinite(options.waitMs) ? Math.min(20_000, Math.max(0, options.waitMs)) : null;
  return (await api.get(`/api/code-solutions/${submissionId}`, waitMs === null ? {} : {
    params: { waitMs }, timeout: waitMs + 5000, __longPoll: true,
  })).data;
};

export function watchCodeSubmission(submissionId, onProgress, { timeoutMs = 180_000 } = {}) {
  return new Promise((resolve, reject) => {
    if (typeof EventSource === 'undefined') {
      reject(new Error('Live submission events are unavailable in this browser.'));
      return;
    }
    const source = new EventSource(`/api/code-solutions/${encodeURIComponent(submissionId)}/events`, { withCredentials: true });
    let settled = false;
    let disconnectTimer = null;
    const finish = (action, value) => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      clearTimeout(disconnectTimer);
      source.close();
      action(value);
    };
    const timer = setTimeout(() => finish(reject, new Error('Live submission event stream timed out.')), timeoutMs);
    source.onopen = () => clearTimeout(disconnectTimer);
    source.addEventListener('progress', event => {
      let payload;
      try { payload = JSON.parse(event.data); } catch { return; }
      onProgress?.(payload);
      if (payload?.kind === 'finished') finish(resolve, payload);
    });
    source.onerror = () => {
      clearTimeout(disconnectTimer);
      disconnectTimer = setTimeout(() => finish(reject, new Error('Live submission event stream closed.')), 3000);
    };
  });
}

export const getCodeTopSolutions = async (assignmentId, top = 20) =>
  (await api.get('/api/code-solutions/top', { params: { assignmentId, top } })).data;
