import React, { act } from 'react';
import { cleanup, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { Link, Route, Routes } from 'react-router-dom';
import { QueryClientProvider } from '../../data/QueryClientProvider';
import AdminUserProfileFeature from './AdminUserProfileFeature';
import { deferred, featureRoles, installHttpServer, learner, renderAuthenticated } from '../../test-support/adminUsers';

let server;
let currentUser;
const profilePath = `/api/admin/users/${learner.id}`;
const secondUser = { ...learner, id: 'd5017916-12a6-46ce-86a3-ac993422e4ab', firstName: 'Борис', fullName: 'Борис Иванов', login: 'boris' };

beforeEach(() => {
  window.localStorage.clear();
  window.sessionStorage.clear();
  currentUser = { ...learner };
});

afterEach(() => {
  cleanup();
  server?.restore();
  expect(server?.unexpected || []).toEqual([]);
});

function renderProfile(handle = () => undefined) {
  server = installHttpServer(async request => {
    const custom = await handle(request);
    if (custom !== undefined) return custom;
    if (request.method === 'GET' && request.path === profilePath) return { data: { ...currentUser } };
    if (request.method === 'GET' && request.path === `/api/admin/users/${secondUser.id}`) return { data: secondUser };
    if (request.path === '/api/admin/feature-roles') return { data: featureRoles };
    if (request.path === `/api/admin/rating/users/${learner.id}/summary` || request.path === `/api/admin/rating/users/${secondUser.id}/summary`) {
      return { data: { ready: true, score: 125, solvedCount: 7, totalAttempts: 15 } };
    }
    return undefined;
  });
  return renderAuthenticated(<QueryClientProvider>
    <Link to={`/admin/users/${secondUser.id}`}>Другой пользователь</Link>
    <Routes><Route path="/admin/users/:userId" element={<AdminUserProfileFeature />} /></Routes>
  </QueryClientProvider>, `/admin/users/${learner.id}`);
}

async function editName(user, name) {
  const input = await screen.findByLabelText('Имя');
  await waitFor(() => expect(input.disabled).toBe(false));
  await user.clear(input);
  await user.type(input, name);
}

const saves = () => server.requests.filter(request => request.method === 'PUT' && request.path === profilePath);

test('saving clears optional fields, disables duplicate submission and accepts the canonical response', async () => {
  const user = userEvent.setup();
  const saving = deferred();
  renderProfile(async request => {
    if (request.method !== 'PUT' || request.path !== profilePath) return undefined;
    await saving.promise;
    currentUser = { ...currentUser, ...request.body, firstName: 'Анна-Мария' };
    return { data: currentUser };
  });

  await editName(user, 'Анна-Мария ');
  await user.clear(screen.getByLabelText('Телефон'));
  await user.click(screen.getByText('Аватар и описание', { selector: 'summary' }));
  await user.clear(screen.getByLabelText('Аватар / URL картинки'));
  await user.click(screen.getByRole('button', { name: 'Сохранить', exact: true }));
  const pendingButton = await screen.findByRole('button', { name: 'Сохранение…' });
  expect(pendingButton.disabled).toBe(true);
  await user.click(pendingButton);
  expect(saves()).toHaveLength(1);
  expect(saves()[0].body).toEqual(expect.objectContaining({ firstName: 'Анна-Мария ', phoneNumber: '', profilePictureUrl: '' }));

  await act(async () => { saving.resolve(); });
  await waitFor(() => expect(screen.getByRole('button', { name: 'Сохранить', exact: true }).disabled).toBe(true));
  expect(screen.getByLabelText('Имя').value).toBe('Анна-Мария');
  expect(screen.getByLabelText('Телефон').value).toBe('');
  expect(screen.getByLabelText('Аватар / URL картинки').value).toBe('');
  expect(screen.queryByText('Не сохранено')).toBeNull();
});

test('a failed save retains the draft and allows retry without retyping', async () => {
  const user = userEvent.setup();
  let attempts = 0;
  renderProfile(request => {
    if (request.method !== 'PUT' || request.path !== profilePath) return undefined;
    attempts += 1;
    if (attempts === 1) return { status: 503, data: { message: 'Сохранение временно недоступно' } };
    currentUser = { ...currentUser, ...request.body };
    return { data: currentUser };
  });

  await editName(user, 'Новое имя');
  await user.click(screen.getByRole('button', { name: 'Сохранить', exact: true }));
  await screen.findByRole('alert');
  expect(screen.getByLabelText('Имя').value).toBe('Новое имя');
  expect(screen.getByText('Не сохранено')).toBeTruthy();
  const retry = screen.getByRole('button', { name: 'Сохранить', exact: true });
  expect(retry.disabled).toBe(false);
  await user.click(retry);

  await waitFor(() => expect(screen.queryByText('Не сохранено')).toBeNull());
  expect(saves()).toHaveLength(2);
  expect(saves()[1].body.firstName).toBe('Новое имя');
  expect(screen.getByLabelText('Имя').value).toBe('Новое имя');
});

test('tab navigation and refetch preserve edited fields while receiving untouched server fields', async () => {
  const user = userEvent.setup();
  renderProfile(request => {
    if (request.path === `/api/admin/minecraft-links/users/${learner.id}/rating`) return { data: { activeLinks: [] } };
    if (request.method === 'PUT' && request.path === profilePath) {
      currentUser = { ...currentUser, ...request.body };
      return { data: currentUser };
    }
    return undefined;
  });

  await editName(user, 'Черновик');
  await user.click(screen.getByRole('button', { name: 'Интеграции', exact: true }));
  await screen.findByText('Активных Minecraft-профилей нет.');
  await user.click(screen.getByRole('button', { name: 'Профиль', exact: true }));
  expect(screen.getByLabelText('Имя').value).toBe('Черновик');

  currentUser = { ...currentUser, lastName: 'Новая фамилия' };
  await user.click(screen.getByRole('button', { name: 'Обновить профиль' }));
  await waitFor(() => expect(screen.getByLabelText('Фамилия').value).toBe('Новая фамилия'));
  expect(screen.getByLabelText('Имя').value).toBe('Черновик');
  await user.click(screen.getByRole('button', { name: 'Сохранить', exact: true }));
  await waitFor(() => expect(saves()).toHaveLength(1));
  expect(saves()[0].body).toEqual(expect.objectContaining({ firstName: 'Черновик', lastName: 'Новая фамилия' }));
});

test('opening another user clears the old draft and selected section', async () => {
  const user = userEvent.setup();
  renderProfile(request => request.path === `/api/admin/minecraft-links/users/${learner.id}/rating`
    ? { data: { activeLinks: [] } } : undefined);

  await editName(user, 'Чужой черновик');
  await user.click(screen.getByRole('button', { name: 'Интеграции', exact: true }));
  await screen.findByText('Активных Minecraft-профилей нет.');
  await user.click(screen.getByRole('link', { name: 'Другой пользователь' }));

  const input = await screen.findByLabelText('Имя');
  expect(input.value).toBe('Борис');
  expect(screen.getByRole('button', { name: 'Сохранить', exact: true }).disabled).toBe(true);
  expect(screen.queryByText('Не сохранено')).toBeNull();
  expect(saves()).toHaveLength(0);
});

test('history loads only when opened and a late SQL response cannot replace selected math attempts', async () => {
  const user = userEvent.setup();
  const sql = deferred();
  renderProfile(request => {
    if (request.path === `${profilePath}/solutions`) {
      return request.query.kind === 'sql' ? sql.promise : { data: [{ id: 'code-attempt', assignmentTitle: 'Задача по коду', status: 'Accepted' }] };
    }
    if (request.path === `${profilePath}/math-attempts`) return { data: [{ id: 'math-attempt', assignmentTitle: 'Квадратное уравнение', passed: true }] };
    return undefined;
  });

  await screen.findByLabelText('Имя');
  expect(server.requests.some(request => /solutions|attempts|minecraft|operations/.test(request.path))).toBe(false);
  await user.click(screen.getByRole('button', { name: 'Активность', exact: true }));
  await screen.findByText('Задача по коду');
  expect(server.requests.find(request => request.path === `${profilePath}/solutions`).query).toEqual(expect.objectContaining({ kind: 'code', take: 10 }));
  await user.click(screen.getByRole('button', { name: 'SQL', exact: true }));
  await waitFor(() => expect(server.requests.some(request => request.query.kind === 'sql')).toBe(true));
  await user.click(screen.getByRole('button', { name: 'Математика', exact: true }));
  await screen.findByText('Квадратное уравнение');

  await act(async () => { sql.resolve({ data: [{ id: 'sql-attempt', assignmentTitle: 'Запоздалая SQL-задача' }] }); });
  expect(screen.queryByText('Запоздалая SQL-задача')).toBeNull();
  expect(screen.queryByText('Задача по коду')).toBeNull();
  expect(screen.getByText('Квадратное уравнение')).toBeTruthy();
});

test('role changes stay disabled until operations are loaded and never enable a higher role', async () => {
  const user = userEvent.setup();
  const operations = deferred();
  renderProfile(request => {
    if (request.path === '/api/admin/ai/account-manager/operations') return operations.promise;
    if (request.path === '/api/admin/groups' || request.path === `${profilePath}/groups`) return { data: [] };
    if (request.method === 'POST' && request.path === `/api/admin/feature-roles/users/${learner.id}/roles`) {
      currentUser = { ...currentUser, assignedFeatureRoles: ['Editor'] };
      return { data: {} };
    }
    return undefined;
  });

  await screen.findByLabelText('Имя');
  await user.click(screen.getByRole('button', { name: 'Роли и группы', exact: true }));
  const editor = await screen.findByRole('checkbox', { name: /Редактор/ });
  expect(editor.disabled).toBe(true);
  await user.click(editor);
  expect(server.requests.filter(request => request.method === 'POST')).toHaveLength(0);

  await act(async () => { operations.resolve({ data: [] }); });
  await waitFor(() => expect(editor.disabled).toBe(false));
  expect(screen.getByRole('checkbox', { name: /^Администратор/ }).disabled).toBe(true);
  expect(screen.getByRole('checkbox', { name: /Суперадминистратор/ }).disabled).toBe(true);
  await user.click(editor);
  await waitFor(() => expect(server.requests.filter(request => request.method === 'POST')).toHaveLength(1));
  expect(server.requests.find(request => request.method === 'POST')).toEqual(expect.objectContaining({
    path: `/api/admin/feature-roles/users/${learner.id}/roles`, body: { code: 'Editor' },
  }));
  await waitFor(() => expect(editor.checked).toBe(true));
});
