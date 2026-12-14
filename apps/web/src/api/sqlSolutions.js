import api from './http';

const body = (promise) => promise.then((response) => response.data);
function emitQuotaChanged() {
  try { window.dispatchEvent(new Event('quota:changed')); } catch {}
}

export const runSqlSolution = (assignmentId, input) =>
  body(api.post('/api/sql-solutions/run', { assignmentId, ...input }));

export const getSqlPreview = (_assignmentId, jobId) =>
  body(api.get(`/api/sql-solutions/previews/${jobId}`));

export const getSqlSubmission = async (_assignmentId, submissionId, { signal, waitMs = 0 } = {}) =>
  body(api.get(`/api/sql-solutions/${submissionId}`, {
    params: waitMs > 0 ? { waitMs: Math.min(waitMs, 20_000) } : undefined,
    signal,
    timeout: waitMs > 0 ? 25_000 : undefined,
    __longPoll: waitMs > 0,
  }));

export async function submitSqlSolution(assignmentId, input) {
  try { return await body(api.post('/api/sql-solutions/check', { assignmentId, ...input })); }
  finally { emitQuotaChanged(); }
}
