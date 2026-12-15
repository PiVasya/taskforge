import api from './http';

function emitQuotaChanged() {
  try { window.dispatchEvent(new Event('quota:changed')); } catch {}
}

export async function getLeaderboard(params = {}, { signal } = {}) {
  const res = await api.get('/api/leaderboard', { params, signal });
  
  emitQuotaChanged();
  return res.data;
}
