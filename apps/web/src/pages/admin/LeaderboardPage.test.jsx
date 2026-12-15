import React from 'react';
import { act, fireEvent, render, screen } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import LeaderboardPage from './LeaderboardPage';
import { getLeaderboard } from '../../api/leaderboard';
import { getCourses } from '../../api/courses';
import { getGroups } from '../../api/groups';

const mockNotify = { error: jest.fn(), warn: jest.fn() };
jest.mock('../../api/leaderboard', () => ({ getLeaderboard: jest.fn() }));
jest.mock('../../api/courses', () => ({ getCourses: jest.fn() }));
jest.mock('../../api/groups', () => ({ getGroups: jest.fn() }));
jest.mock('../../api/http', () => ({ getApiErrorMessage: jest.fn() }));
jest.mock('../../components/QuotaPill', () => () => null);
jest.mock('../../components/notify/NotifyProvider', () => ({ useNotify: () => mockNotify }));
jest.mock('../../utils/handleApiError', () => ({ handleApiError: jest.fn() }));
jest.mock('../../components/LeaderboardProfileDialog', () => () => null);
jest.mock('../../components/LeaderboardPodium', () => () => <div data-testid="podium" />);

const row = (n) => ({ userId: String(n), rank: n, displayName: `User ${n}` });
const response = (items, page = 1, hasMore = false) => ({ items, page, hasMore, total: 48 });
const renderPage = () => render(<MemoryRouter><LeaderboardPage /></MemoryRouter>);
const card = (id) => document.querySelector(`[data-leaderboard-user-id="${id}"]`);

beforeEach(() => {
  jest.resetAllMocks();
  getCourses.mockResolvedValue([]);
  getGroups.mockResolvedValue([]);
});

test('loading more keeps existing card and podium DOM, starts a new reveal batch, and uses committed filters', async () => {
  const rows = Array.from({ length: 24 }, (_, i) => row(i + 1));
  let resolveMore;
  getLeaderboard.mockResolvedValueOnce(response(rows, 1, true))
    .mockReturnValueOnce(new Promise(resolve => { resolveMore = resolve; }));
  renderPage();
  await screen.findByText('User 24');
  const existing = card(24);
  const previousDelay = existing.parentElement.style.getPropertyValue('--tf-leaderboard-enter-delay');
  const podium = screen.getByTestId('podium');
  fireEvent.change(screen.getByPlaceholderText('Имя, фамилия, почта, id'), { target: { value: 'not applied' } });
  fireEvent.click(screen.getByRole('button', { name: 'Показать ещё' }));
  expect(card(24)).toBe(existing);
  expect(getLeaderboard.mock.calls[1][0]).toEqual(expect.objectContaining({ page: 2 }));
  expect(getLeaderboard.mock.calls[1][0].q).toBeUndefined();
  await act(async () => resolveMore(response([row(24), row(25), row(26)], 2, false)));
  expect(card(24)).toBe(existing);
  expect(existing.parentElement.style.getPropertyValue('--tf-leaderboard-enter-delay')).toBe(previousDelay);
  expect(card(25).parentElement.style.getPropertyValue('--tf-leaderboard-enter-delay')).toBe('0ms');
  expect(card(26).parentElement.style.getPropertyValue('--tf-leaderboard-enter-delay')).toBe('20ms');
  expect(screen.getByTestId('podium')).toBe(podium);
  expect(document.querySelectorAll('[data-leaderboard-user-id="24"]')).toHaveLength(1);
});

test('an append error preserves loaded rows and a late old page cannot replace a newly filtered result', async () => {
  let resolveOld;
  getLeaderboard.mockResolvedValueOnce(response([row(4)], 1, true))
    .mockRejectedValueOnce(new Error('unavailable'))
    .mockReturnValueOnce(new Promise(resolve => { resolveOld = resolve; }))
    .mockResolvedValueOnce(response([row(99)]));
  renderPage();
  await screen.findByText('User 4');
  const existing = card(4);
  fireEvent.click(screen.getByRole('button', { name: 'Показать ещё' }));
  await screen.findByText('Не удалось загрузить топ');
  expect(card(4)).toBe(existing);
  fireEvent.click(screen.getByRole('button', { name: 'Показать ещё' }));
  const signal = getLeaderboard.mock.calls[2][1].signal;
  fireEvent.change(screen.getByPlaceholderText('Имя, фамилия, почта, id'), { target: { value: 'fresh' } });
  fireEvent.click(screen.getByRole('button', { name: 'Применить' }));
  await screen.findByText('User 99');
  expect(signal.aborted).toBe(true);
  await act(async () => resolveOld(response([row(5)], 2)));
  expect(card(5)).toBeNull();
  expect(card(99)).toBeTruthy();
});
