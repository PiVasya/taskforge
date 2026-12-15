import React from 'react';
import { act, fireEvent, render, screen } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import CoursesPage from './CoursesPage';
import { getCourses } from '../api/courses';
import { getCourseProgressByCourses } from '../api/assignments';

const mockQueryClient = { getQueryData: jest.fn(), setQueryData: jest.fn() };
const mockNotify = { error: jest.fn(), warn: jest.fn() };
jest.mock('../data/QueryClientProvider', () => ({ useQueryClient: () => mockQueryClient }));
jest.mock('../auth/AuthContext', () => ({ useAuth: () => ({ user: { id: 'student' } }) }));
jest.mock('../contexts/EditorModeContext', () => ({ useEditorMode: () => ({ canEdit: false, isEditorMode: false }) }));
jest.mock('../components/notify/NotifyProvider', () => ({ useNotify: () => mockNotify }));
jest.mock('../utils/handleApiError', () => ({ handleApiError: jest.fn() }));
jest.mock('../api/courses', () => ({ getCourses: jest.fn(), createCourse: jest.fn(), moveCoursePosition: jest.fn() }));
jest.mock('../api/assignments', () => ({ getCourseProgressByCourses: jest.fn() }));

const course = (id, sort = 0) => ({ id, title: `Course ${id}`, description: 'Description', sort });
const renderPage = () => render(<MemoryRouter><CoursesPage /></MemoryRouter>);

beforeEach(() => {
  jest.resetAllMocks();
  getCourseProgressByCourses.mockResolvedValue([]);
});

test('cold catalog fills the existing placeholder cards in place and keeps identities when filtering', async () => {
  let resolve;
  getCourses.mockReturnValueOnce(new Promise((done) => { resolve = done; }));
  const { container } = renderPage();
  const grid = container.querySelector('.course-catalog-grid');
  const skeletons = Array.from(grid.querySelectorAll('.course-catalog-card'));
  expect(skeletons).toHaveLength(6);
  expect(grid.getAttribute('aria-busy')).toBe('true');
  expect(skeletons.every((card) => card.getAttribute('aria-hidden') === 'true')).toBe(true);
  await act(async () => resolve([course('second', 1), course('first', 0)]));
  const first = screen.getByText('Course first').closest('.course-catalog-card');
  const second = screen.getByText('Course second').closest('.course-catalog-card');
  expect(container.querySelector('.course-catalog-grid')).toBe(grid);
  expect(first).toBe(skeletons[0]);
  expect(second).toBe(skeletons[1]);
  expect(grid.querySelectorAll('.course-catalog-card')).toHaveLength(2);
  expect(grid.getAttribute('aria-busy')).toBe('false');
  expect(first.querySelector('.tf-skeleton')).toBeNull();
  fireEvent.change(screen.getByPlaceholderText('Поиск по названию/описанию…'), { target: { value: 'second' } });
  expect(screen.queryByText('Course first')).toBeNull();
  expect(screen.getByText('Course second').closest('.course-catalog-card')).toBe(second);
});

test('stale cached courses remain visible while refreshing; an error does not remove them', async () => {
  mockQueryClient.getQueryData.mockReturnValue({ items: [course('cached')], dataLoadedAt: Date.now() - 120000 });
  let reject;
  getCourses.mockReturnValueOnce(new Promise((_, fail) => { reject = fail; }));
  const { container } = renderPage();
  const card = screen.getByText('Course cached').closest('.course-catalog-card');
  expect(container.querySelectorAll('.course-catalog-card')).toHaveLength(1);
  expect(container.querySelector('.course-catalog-grid').getAttribute('aria-busy')).toBe('true');
  await act(async () => reject(new Error('unavailable')));
  expect(screen.getByText('Course cached').closest('.course-catalog-card')).toBe(card);
  expect(screen.getByText('Не удалось загрузить курсы')).toBeTruthy();
});
