import React from 'react';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import MySolutionsPage from './MySolutionsPage';
import { getMySolutionHistory, getMySolutionDetails } from '../api/solutions';

const mockQueryClient = { getQueryData: jest.fn(), setQueryData: jest.fn() };
jest.mock('../data/QueryClientProvider', () => ({ useQueryClient: () => mockQueryClient }));
jest.mock('../components/notify/NotifyProvider', () => ({ useNotify: () => ({ warn: jest.fn(), error: jest.fn() }) }));
jest.mock('../utils/handleApiError', () => ({ handleApiError: jest.fn() }));
jest.mock('../api/solutions', () => ({ getMySolutionHistory: jest.fn(), getMySolutionDetails: jest.fn() }));
jest.mock('../api/taskTestAttempts', () => ({ getMyTaskTestAttemptReview: jest.fn() }));
jest.mock('../api/mathTaskAttempts', () => ({ getMyMathAttemptReview: jest.fn() }));
jest.mock('../api/imageSolutions', () => ({ getMyImageSolutionDetails: jest.fn() }));
jest.mock('../components/CodeEditor', () => ({ value }) => <pre>{value}</pre>);
jest.mock('../components/math/MathAttemptReview', () => () => null);
jest.mock('../features/task-test/QuizAttemptReviewQuestions', () => () => null);

const row = (id, kind = 'code') => ({ id, kind, assignmentTitle: `Task ${id}`, status: 'Accepted', language: 'python', submittedAt: '2026-12-14T12:00:00Z' });
const page = (items, nextCursor = null) => ({ items, nextCursor });
beforeEach(() => { jest.resetAllMocks(); });

test('cold all history loads one page; full source is fetched only by the details action', async () => {
  getMySolutionHistory.mockResolvedValue(page([row('first'), row('second', 'sql')]));
  getMySolutionDetails.mockResolvedValue({ id: 'first', code: 'print(42)' });
  render(<MySolutionsPage />);
  expect(await screen.findByText('Task first')).toBeTruthy();
  expect(screen.getByText('Task second')).toBeTruthy();
  expect(getMySolutionHistory).toHaveBeenCalledTimes(1);
  expect(getMySolutionHistory).toHaveBeenCalledWith(expect.objectContaining({ tab: 'all', cursor: null }));
  expect(getMySolutionDetails).not.toHaveBeenCalled();
  fireEvent.click(screen.getAllByRole('button', { name: 'Подробнее' })[0]);
  expect(await screen.findByText('print(42)')).toBeTruthy();
  expect(getMySolutionDetails).toHaveBeenCalledTimes(1);
  expect(getMySolutionDetails).toHaveBeenCalledWith('first');
  expect(getMySolutionHistory).toHaveBeenCalledTimes(1);
});

test('switching filters ignores late pages and loading more keeps existing entries visible', async () => {
  let oldResolve;
  let moreResolve;
  getMySolutionHistory.mockImplementation(({ days, cursor }) => {
    if (days === null) return new Promise(resolve => { oldResolve = resolve; });
    if (cursor) return new Promise(resolve => { moreResolve = resolve; });
    return Promise.resolve(page([row('fresh')], 'next'));
  });
  render(<MySolutionsPage />);
  await waitFor(() => expect(getMySolutionHistory).toHaveBeenCalledTimes(1));
  const signal = getMySolutionHistory.mock.calls[0][0].signal;
  fireEvent.click(screen.getByRole('button', { name: 'За неделю' }));
  expect(await screen.findByText('Task fresh')).toBeTruthy();
  expect(signal.aborted).toBe(true);
  await act(async () => oldResolve(page([row('obsolete')])));
  expect(screen.queryByText('Task obsolete')).toBeNull();
  fireEvent.click(screen.getByRole('button', { name: 'Загрузить ещё' }));
  await waitFor(() => expect(getMySolutionHistory).toHaveBeenCalledTimes(3));
  expect(screen.getByText('Task fresh')).toBeTruthy();
  await act(async () => moreResolve(page([row('older')])));
  expect(screen.getByText('Task fresh')).toBeTruthy();
  expect(screen.getByText('Task older')).toBeTruthy();
  expect(screen.queryByRole('button', { name: 'Загрузить ещё' })).toBeNull();
});
