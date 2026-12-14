import api from './http';
import { emitAuthRequired } from '../auth/authEvents';
import { publishSessionChange } from '../auth/cookieSession';

export async function getProfile(options = {}) {
  const res = await api.get('/api/profile', options);
  return res.data;
}

export async function getProfileActivitySummary() {
  const res = await api.get('/api/profile/activity-summary');
  return res.data;
}

export async function updateProfile(payload) {
  const res = await api.put('/api/profile', payload);
  return res.data;
}



export async function changePassword(currentPassword, newPassword) {
  const res = await api.post('/api/profile/change-password', {
    currentPassword,
    newPassword,
  });
  if (res.data?.requiresLogin) {
    emitAuthRequired();
    publishSessionChange('logout');
  }
  return res.data;
}



export async function changeEmail(newEmail, password) {
  const res = await api.post('/api/profile/change-email', {
    newEmail,
    password,
  });
  return res.data;
}


export async function revealEmail(password) {
  const res = await api.post('/api/profile/reveal-email', { password });
  return res.data;
}
