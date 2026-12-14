import api from './http';
import { getCodeSubmission } from './codeSolutions';

jest.mock('./http', () => ({ get: jest.fn() }));

beforeEach(() => api.get.mockReset().mockResolvedValue({ data: { id: 'submission', status: 'Accepted' } }));

test('result waits request the cheap status response with a bounded long-poll timeout', async () => {
  expect(await getCodeSubmission('assignment', 'submission', { waitMs: 20000 })).toEqual({ id: 'submission', status: 'Accepted' });
  expect(api.get).toHaveBeenCalledWith('/api/code-solutions/submission', {
    params: { waitMs: 20000 }, timeout: 25000, __longPoll: true,
  });
});

test('history detail keeps the existing response including assignment metadata', async () => {
  await getCodeSubmission('assignment', 'submission');
  expect(api.get).toHaveBeenCalledWith('/api/code-solutions/submission', {});
});

test('an oversized requested wait cannot keep a status connection indefinitely', async () => {
  await getCodeSubmission('assignment', 'submission', { waitMs: 999999 });
  expect(api.get.mock.calls[0][1].params.waitMs).toBe(20000);
  expect(api.get.mock.calls[0][1].timeout).toBe(25000);
});
