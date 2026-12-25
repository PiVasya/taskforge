import { getResultSummary, getSolutionOutput } from './assignmentSolveSupport';

test('a live verdict replaces the queued message while preserving actual errors', () => {
  const result = {
    status: 'Accepted', passedAllTests: true,
    result: { pending: true, message: 'Решение поставлено в очередь проверки.' },
  };
  expect(getResultSummary(result).title).toBe('Все тесты пройдены');
  expect(getSolutionOutput(result).message).toBe('');
  expect(getSolutionOutput({ status: 'Queued', result: { pending: true, message: 'Очередь' } }).message).toBe('Очередь');
  expect(getSolutionOutput({ status: 'CompileError', result: { stderr: 'Ошибка' } }).stderr).toBe('Ошибка');
});
