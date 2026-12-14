import api from './http';



export async function getMyUiSettings(options = {}) {
  const res = await api.get('/api/me/ui-settings', options);
  return res.data;
}

export async function saveMyUiSettings(payload) {
  const res = await api.put('/api/me/ui-settings', payload);
  return res.data;
}
