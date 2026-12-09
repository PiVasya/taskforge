import assert from 'node:assert/strict';
import test from 'node:test';
import { loadSourceModule } from '../test-utils/load-source-module.mjs';
const { compilerExitLabel, compilerExitMessage, compilerExitTone, solutionExecutionFailure, executionCaseLabel } =
  await loadSourceModule(new URL('../../src/utils/executionOutcome.js', import.meta.url));

test('CPU exhaustion has a distinct label and reports the configured CPU budget', () => {
  const info = { reason: 'cpu_limit', exitCode: 137, cpuLimitMs: 5000, cpuTimeMs: 5001, durationMs: 7000 };
  assert.equal(compilerExitLabel(info), 'Превышен лимит процессорного времени (5 сек.)');
  assert.match(compilerExitMessage(info), /CPU: 5001 мс/);
  assert.equal(compilerExitTone(info), 'limited');
});
test('wall timeout, manual stop, and unknown kill are not CPU exhaustion', () => {
  assert.match(compilerExitLabel({ reason: 'time_limit', timeLimitMs: 120000 }), /120 сек\./);
  assert.equal(compilerExitLabel({ reason: 'stopped' }), 'Остановлено пользователем');
  assert.equal(compilerExitTone({ reason: 'interrupted' }), 'finished');
  assert.match(compilerExitLabel({ reason: 'killed', exitCode: 137 }), /причина неизвестна/);
  assert.equal(compilerExitLabel({ reason: 'runtime_error', exitCode: 137 }), 'Ошибка выполнения');
  assert.doesNotMatch(compilerExitMessage({ reason: 'cpu_limit', exitCode: null }), /код выхода/);
});
test('assignment timeout, crash and wrong answer have distinct labels', () => {
  assert.equal(solutionExecutionFailure('TimeLimitExceeded').title, 'Превышен лимит времени');
  assert.equal(solutionExecutionFailure('RuntimeError').title, 'Ошибка выполнения');
  assert.equal(executionCaseLabel({ status: 'time_limit' }, false), 'Превышен лимит времени выполнения');
  assert.equal(executionCaseLabel({ status: 'cpu_limit' }, false), 'Превышен лимит процессорного времени');
  assert.equal(executionCaseLabel({ status: 'ok' }, false), 'Неверный ответ');
  assert.equal(executionCaseLabel({ status: 'ok' }, true), 'OK');
});
