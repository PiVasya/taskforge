import React from 'react';
import { render } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import api from '../api/http';
import AuthProvider, { useAuth } from '../auth/AuthContext';
import { NotifyProvider } from '../components/notify/NotifyProvider';

export const learner = {
  id: '5ace093d-a0d7-412a-b9c3-98390332ad9d',
  login: 'learner', email: 'learner@example.test',
  firstName: 'Анна', lastName: 'Иванова', fullName: 'Анна Иванова',
  phoneNumber: '+375291234567', profilePictureUrl: '/avatar.png', bio: '',
  role: 'User', baseRole: 'User', accountType: 'human', accountStatus: 'active',
  score: 125, solvedCount: 7, createdAt: '2026-01-03T10:00:00Z', lastLoginAt: '2026-06-05T12:30:00Z',
};

export function deferred() {
  let resolve;
  const promise = new Promise(done => { resolve = done; });
  return { promise, resolve };
}

// Replace the transport, not the feature, API clients, auth or query cache.
// Requests still pass through TaskForge's real serialization and interceptors.
export function installHttpServer(handle) {
  const previousAdapter = api.defaults.adapter;
  const previousFetch = window.fetch;
  const requests = [];
  const unexpected = [];
  // Error telemetry uses fetch independently of Axios. Keep that HTTP boundary
  // inside the fixture as well; an unhandled request must never reach the host.
  window.fetch = async (url, options = {}) => {
    const request = { method: options.method || 'GET', path: new URL(url, window.location.origin).pathname };
    if (request.method !== 'POST' || request.path !== '/api/activity/page-view') {
      unexpected.push(`${request.method} ${request.path}`);
      throw new Error('Unexpected fetch in admin user test');
    }
    return { ok: true, status: 204 };
  };
  api.defaults.adapter = async config => {
    const request = {
      method: String(config.method || 'get').toUpperCase(),
      path: new URL(config.url, window.location.origin).pathname,
      query: config.params || {},
      body: typeof config.data === 'string' ? JSON.parse(config.data) : config.data,
      signal: config.signal,
    };
    requests.push(request);
    const result = request.path === '/api/auth/session'
      ? { data: { authenticated: true, rememberMe: false, expiresAtUtc: '2099-01-01T00:00:00Z', user: { id: 'test-admin', role: 'Admin' } } }
      : await handle(request);
    if (!result) unexpected.push(`${request.method} ${request.path}`);
    const response = {
      data: result?.data ?? null, status: result?.status ?? (result ? 200 : 500),
      headers: result?.headers || {}, statusText: '', config,
    };
    if (response.status >= 400) {
      const error = new Error(`HTTP ${response.status}`);
      error.config = config;
      error.response = response;
      throw error;
    }
    return response;
  };
  return { requests, unexpected, restore: () => {
    api.defaults.adapter = previousAdapter;
    window.fetch = previousFetch;
  } };
}

function Authenticated({ children }) {
  const { ready, isAuthenticated } = useAuth();
  return ready && isAuthenticated ? children : <p role="status">Проверяем сессию</p>;
}

export function renderAuthenticated(children, path = '/admin/users') {
  return render(
    <MemoryRouter initialEntries={[path]} future={{ v7_startTransition: true, v7_relativeSplatPath: true }}>
      <AuthProvider><Authenticated><NotifyProvider>{children}</NotifyProvider></Authenticated></AuthProvider>
    </MemoryRouter>,
  );
}

export function directoryPage(items, { total = items.length, skip = 0 } = {}) {
  return { data: { items, total, skip, roles: ['User', 'Editor', 'Admin'], stats: { total, active: total, blocked: 0 }, warnings: [] } };
}

export const featureRoles = [
  { code: 'User', title: 'Пользователь', canAssign: true, canUseAsPrimary: true },
  { code: 'Editor', title: 'Редактор', canAssign: true, canUseAsPrimary: true },
  { code: 'Admin', title: 'Администратор', canAssign: false, canUseAsPrimary: false },
  { code: 'SuperAdmin', title: 'Суперадминистратор', canAssign: false, canUseAsPrimary: false },
];
