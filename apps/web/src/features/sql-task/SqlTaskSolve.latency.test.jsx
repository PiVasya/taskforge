import React from 'react';
import { act, render } from '@testing-library/react';
import SqlTaskSolve from './SqlTaskSolve';
import { getSqlAssignment } from '../../api/sqlAssignments';
import { getSqlSubmission } from '../../api/sqlSolutions';

jest.mock('react-router-dom', () => ({ useNavigate: () => jest.fn() }));
jest.mock('../../auth/AuthContext', () => ({ useAuth: () => ({ user: { id: 'student' } }) }));
jest.mock('../../components/CodeEditor', () => () => <div data-testid="editor" />);
jest.mock('../../api/sqlAssignments', () => ({ getSqlAssignment: jest.fn() }));
jest.mock('../../api/sqlSolutions', () => ({
  getSqlSubmission: jest.fn(), getSqlPreview: jest.fn(), runSqlSolution: jest.fn(), submitSqlSolution: jest.fn(),
}));
jest.mock('../../api/http', () => ({ getApiErrorMessage: () => 'Unavailable' }));
jest.mock('../assignment-solve/components/AssignmentSolvePresentation', () => ({
  SolveActionDock: ({ statusText }) => <div data-testid="execution-status">{statusText}</div>,
}));

beforeEach(() => {
  jest.useFakeTimers();
  jest.clearAllMocks();
  localStorage.clear();
  getSqlAssignment.mockResolvedValue({
    specVersionId: 'spec', mode: 'result', definition: { tables: [] }, seed: {},
    targets: [{ engineProfileId: 'mysql', engine: 'mysql', starterSql: 'SELECT 1' }],
  });
  localStorage.setItem('taskforge-sql:student:assignment:receipt', JSON.stringify({ id: 'attempt', kind: 'check' }));
});
afterEach(() => jest.useRealTimers());

async function open(props = {}) {
  let page;
  await act(async () => { page = render(<SqlTaskSolve assignment={{ id: 'assignment' }} {...props} />); });
  return page;
}

test('a committed verdict renders immediately when the held request responds', async () => {
  let deliver;
  getSqlSubmission.mockImplementation(() => new Promise(resolve => { deliver = resolve; }));
  const completed = jest.fn();
  const page = await open({ onCompleted: completed });
  expect(getSqlSubmission).toHaveBeenCalledTimes(1);
  expect(getSqlSubmission).toHaveBeenCalledWith('assignment', 'attempt', expect.objectContaining({ waitMs: 20_000 }));
  await act(async () => { deliver({ id: 'attempt', status: 'Accepted', result: null }); });
  // No fake-timer advance: there is no 800ms delay after a received verdict.
  expect(completed).toHaveBeenCalledTimes(1);
  expect(page.getByText('Принято')).toBeTruthy();
  expect(localStorage.getItem('taskforge-sql:student:assignment:receipt')).toBeNull();
  page.unmount();
});

test('an older replica ignoring waitMs cannot create a tight request loop during rollout', async () => {
  getSqlSubmission.mockResolvedValue({ id: 'attempt', status: 'Queued' });
  const page = await open();
  expect(getSqlSubmission).toHaveBeenCalledTimes(1);
  await act(async () => { jest.advanceTimersByTime(799); });
  expect(getSqlSubmission).toHaveBeenCalledTimes(1);
  await act(async () => { jest.advanceTimersByTime(1); });
  expect(getSqlSubmission).toHaveBeenCalledTimes(2);
  page.unmount();
});

test('leaving the task aborts its held result request and ignores a late response', async () => {
  let deliver;
  getSqlSubmission.mockImplementation(() => new Promise(resolve => { deliver = resolve; }));
  const completed = jest.fn();
  const page = await open({ onCompleted: completed });
  const signal = getSqlSubmission.mock.calls[0][2].signal;
  expect(signal.aborted).toBe(false);
  page.unmount();
  expect(signal.aborted).toBe(true);
  await act(async () => { deliver({ id: 'attempt', status: 'Accepted' }); });
  expect(completed).not.toHaveBeenCalled();
});
