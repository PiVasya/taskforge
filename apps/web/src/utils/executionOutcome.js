// Use trusted runner metadata. A numeric exit code alone is not a CPU timeout.
const reasonLabels = {
  completed: 'Программа завершилась успешно',
  cpu_limit: 'Превышен лимит процессорного времени',
  time_limit: 'Превышен лимит времени выполнения',
  compile_time_limit: 'Превышен лимит времени компиляции',
  batch_time_limit: 'Превышен общий лимит времени проверки',
  output_limit: 'Превышен лимит вывода',
  input_limit: 'Превышен лимит ввода',
  stopped: 'Остановлено пользователем',
  interrupted: 'Программа прервана (Ctrl+C)',
  compile_error: 'Ошибка компиляции',
  policy_error: 'Код отклонён системой безопасности',
  judge_unavailable: 'Среда выполнения временно недоступна',
  runtime_error: 'Ошибка выполнения',
  segmentation_fault: 'Ошибка обращения к памяти (SIGSEGV)',
  arithmetic_fault: 'Арифметическая ошибка (SIGFPE)',
  illegal_instruction: 'Недопустимая инструкция (SIGILL)',
  aborted: 'Программа аварийно завершилась (SIGABRT)',
  bad_system_call: 'Недопустимый системный вызов (SIGSYS)',
  file_size_limit: 'Превышен лимит размера файла',
  killed: 'Процесс принудительно завершён (причина неизвестна)',
  signal: 'Процесс завершён системным сигналом',
  disconnected: 'Соединение с консолью прервано',
  input_error: 'Не удалось передать ввод программе',
};

function formatLimit(ms) {
  if (!Number.isFinite(ms) || ms <= 0) return '';
  return `${ms / 1000} сек.`;
}

export function compilerExitLabel(info) {
  if (!info) return 'Сессия закрыта';
  const reason = info.reason;
  const label = reasonLabels[reason] || 'Программа завершилась; причина неизвестна';
  const limit = reason === 'cpu_limit' ? formatLimit(info.cpuLimitMs)
    : reason === 'time_limit' ? formatLimit(info.timeLimitMs)
    : reason === 'compile_time_limit' ? formatLimit(info.compileLimitMs) : '';
  if (limit) return `${label} (${limit})`;
  if (reason === 'output_limit') return `${label} (2 МБ)`;
  if (reason === 'input_limit') return `${label} (1 МБ)`;
  if (reason === 'signal' && info.signal > 0) return `${label} ${info.signal}`;
  return label;
}

export function compilerExitMessage(info) {
  const details = [];
  if (Number.isInteger(info?.exitCode)) details.push(`код выхода ${info.exitCode}`);
  if (Number.isFinite(info?.durationMs) && info.durationMs > 0) details.push(`прошло ${info.durationMs} мс`);
  if (Number.isFinite(info?.cpuTimeMs) && info.cpuTimeMs >= 0) details.push(`CPU: ${info.cpuTimeMs} мс`);
  return `${compilerExitLabel(info)}${details.length ? ` · ${details.join(' · ')}` : ''}.`;
}

export function compilerExitTone(info) {
  if (['cpu_limit', 'time_limit', 'compile_time_limit', 'output_limit', 'input_limit', 'file_size_limit'].includes(info?.reason)) return 'limited';
  if (['completed', 'stopped', 'interrupted'].includes(info?.reason)) return 'finished';
  return 'failed';
}

export function solutionExecutionFailure(status) {
  switch (String(status || '').trim().toLowerCase()) {
    case 'timelimitexceeded':
    case 'timeexceeded':
      return { title: 'Превышен лимит времени', description: 'Проверка остановлена по лимиту времени. Проверьте циклы, ожидание ввода и сложность алгоритма.' };
    case 'outputlimitexceeded':
      return { title: 'Превышен лимит вывода', description: 'Программа вывела слишком много данных. Проверьте количество выводимых значений.' };
    case 'runtimeerror':
      return { title: 'Ошибка выполнения', description: 'Программа аварийно завершилась или вернула ненулевой код выхода.' };
    default: return null;
  }
}

export function executionCaseLabel(testCase, passed) {
  if (passed) return 'OK';
  const status = String(testCase?.status ?? testCase?.Status ?? '').trim().toLowerCase();
  if (status === 'ok' || status === 'wrong_answer' || status === 'wronganswer') return 'Неверный ответ';
  return reasonLabels[status] || solutionExecutionFailure(status)?.title || 'Не пройден';
}
