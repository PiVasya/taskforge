import React, { act } from 'react';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { Route, Routes, useParams } from 'react-router-dom';
import AdminUsersFeature from './AdminUsersFeature';
import { deferred, directoryPage, installHttpServer, learner, renderAuthenticated } from '../../test-support/adminUsers';

let server;

beforeEach(() => {
  window.localStorage.clear();
  window.sessionStorage.clear();
});

afterEach(() => {
  cleanup();
  server?.restore();
  expect(server?.unexpected || []).toEqual([]);
});

function ProfileDestination() {
  const { userId } = useParams();
  return <h1>Профиль {userId}</h1>;
}

function renderDirectory(handlePage) {
  server = installHttpServer(request => {
    if (request.path === '/api/admin/rating/rebuild') return { data: { pending: false } };
    if (request.path === '/api/admin/users/page') return handlePage(request);
    return undefined;
  });
  return renderAuthenticated(<Routes>
    <Route path="/admin/users" element={<AdminUsersFeature />} />
    <Route path="/admin/users/:userId" element={<ProfileDestination />} />
  </Routes>);
}

test('clicking the rating area opens the same profile as the card link', async () => {
  const user = userEvent.setup();
  renderDirectory(() => directoryPage([learner]));

  const card = await screen.findByRole('link', { name: /Открыть профиль: Анна Иванова/ });
  expect(card.getAttribute('href')).toBe(`/admin/users/${learner.id}`);
  expect(screen.getByText(learner.id)).toBeTruthy();
  await user.click(screen.getByText('125'));

  expect(await screen.findByRole('heading', { name: `Профиль ${learner.id}` })).toBeTruthy();
});

test('a later search wins even when the previous request finishes last', async () => {
  const user = userEvent.setup();
  const oldSearch = deferred();
  const newer = { ...learner, id: 'b6ad268f-bf08-49c5-b4c4-a012efb727a3', login: 'boris', fullName: 'Борис Петров' };
  renderDirectory(request => {
    if (request.query.query === 'Анна') return oldSearch.promise;
    if (request.query.query === 'Борис') return directoryPage([newer]);
    return directoryPage([]);
  });

  const search = await screen.findByRole('searchbox', { name: 'Поиск пользователей' });
  await user.type(search, 'Анна');
  await waitFor(() => expect(server.requests.some(request => request.query.query === 'Анна')).toBe(true));
  await user.clear(search);
  await user.type(search, 'Борис');
  expect(await screen.findByRole('link', { name: /Открыть профиль: Борис Петров/ })).toBeTruthy();

  await act(async () => { oldSearch.resolve(directoryPage([learner])); });
  expect(screen.queryByRole('link', { name: /Открыть профиль: Анна Иванова/ })).toBeNull();
  expect(screen.getAllByRole('link', { name: /Открыть профиль:/ })).toHaveLength(1);
  expect(search.value).toBe('Борис');
});

test('a failed next page preserves existing users and retry requests the same offset', async () => {
  const user = userEvent.setup();
  const second = { ...learner, id: 'd5017916-12a6-46ce-86a3-ac993422e4ab', fullName: 'Игорь Сидоров' };
  let nextPageAttempts = 0;
  let pageLength;
  renderDirectory(request => {
    if (request.query.skip === 0) {
      pageLength = request.query.take;
      const items = [learner, ...Array.from({ length: pageLength - 1 }, (_, index) => ({
        ...learner, id: `page-user-${index}`, fullName: `Пользователь ${index}`,
      }))];
      return directoryPage(items, { total: pageLength + 1 });
    }
    nextPageAttempts += 1;
    if (nextPageAttempts === 1) return { status: 503, data: { message: 'Список временно недоступен' } };
    return directoryPage([second], { total: pageLength + 1, skip: pageLength });
  });

  await user.click(await screen.findByRole('button', { name: 'Загрузить ещё' }));
  const retry = await screen.findByRole('button', { name: 'Повторить' });
  expect(screen.getByRole('link', { name: /Открыть профиль: Анна Иванова/ })).toBeTruthy();
  expect(screen.queryByText('Пользователи не найдены')).toBeNull();
  await user.click(retry);

  expect(await screen.findByRole('link', { name: /Открыть профиль: Игорь Сидоров/ })).toBeTruthy();
  expect(screen.getAllByRole('link', { name: /Открыть профиль:/ })).toHaveLength(pageLength + 1);
  expect(server.requests.filter(request => request.path === '/api/admin/users/page').map(request => request.query.skip)).toEqual([0, pageLength, pageLength]);
  expect(screen.queryByRole('button', { name: 'Загрузить ещё' })).toBeNull();
});

test('status and role controls filter on the server and restart pagination', async () => {
  const user = userEvent.setup();
  renderDirectory(request => directoryPage([{
    ...learner, blocked: request.query.status === 'blocked', role: request.query.role || 'User',
  }]));

  await screen.findByRole('link', { name: /Открыть профиль:/ });
  await user.click(screen.getByRole('button', { name: /Заблокированные/ }));
  await user.click(screen.getByRole('button', { name: /Фильтры/ }));
  await user.selectOptions(screen.getByLabelText('Роль'), 'Editor');

  const card = await screen.findByRole('link', { name: /Открыть профиль:/ });
  expect(within(card).getByText('Заблокирован')).toBeTruthy();
  expect(within(card).getByText('Editor')).toBeTruthy();
  const lastRequest = server.requests.filter(request => request.path === '/api/admin/users/page').at(-1);
  expect(lastRequest.query).toEqual(expect.objectContaining({ status: 'blocked', role: 'Editor', skip: 0 }));
});
