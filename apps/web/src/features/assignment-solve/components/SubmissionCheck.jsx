import React, { useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react';
import { ArrowUpRight, CheckCircle2, ChevronDown, Circle, Clock, LoaderCircle, XCircle } from 'lucide-react';
import { Card } from '../../../components/ui';
import { executionCaseLabel } from '../../../utils/executionOutcome';
import { ShortcutAnchor } from '../../shortcuts/ShortcutControls';
import {
  getResultSummary, getSolutionCases, getSolutionOutput, getSolutionPolicyUi,
  getSolutionStatusKey, isCasePassed, parsePolicyText,
} from '../assignmentSolveSupport';
import { displayRunnerText, isHiddenTestCase } from '../imageTaskModel';
import { InputTextPreview } from './AssignmentSolvePresentation';

const PRESENTATION_MS = 2500;
const STAGES = [
  ['received', 'Отправка решения'],
  ['claimed', 'Назначение раннера'],
  ['analyzing', 'Анализ кода'],
  ['compiling', 'Компиляция'],
  ['testing', 'Проверка тестов'],
];

function caseRows(result, canViewHidden) {
  if (!result) return [];
  let cases = getSolutionCases(result);
  // События раннера не содержат признака скрытого теста.
  if (!cases.length && canViewHidden && Array.isArray(result.__liveTests)) {
    cases = result.__liveTests;
  }

  const rows = [];
  for (const [index, test] of cases.entries()) {
    const passed = isCasePassed(test);
    if (!canViewHidden && isHiddenTestCase(test)) {
      if (passed) continue;
      return [...rows, { hiddenFailure: true }];
    }
    const number = test.testIndex ?? test.TestIndex ?? index + 1;
    rows.push({ test, number, passed });
    if (!passed) return rows;
  }
  if (!canViewHidden && (result.hiddenTestFailed || result.result?.hiddenTestFailed)) {
    rows.push({ hiddenFailure: true });
  }
  return rows;
}

export function useTestReveal(result, canViewHidden) {
  const [startedAt, setStartedAt] = useState(0);
  const [revealed, setRevealed] = useState(0);
  const rows = useMemo(() => caseRows(result, canViewHidden), [result, canViewHidden]);

  function begin(time) {
    setStartedAt(time);
    setRevealed(0);
  }

  useEffect(() => {
    if (!rows.length) return undefined;
    const receivedAt = Date.now();
    const remaining = Math.max(0, startedAt + PRESENTATION_MS - receivedAt);
    const step = remaining / rows.length;
    let timer;
    function schedule(count) {
      const due = receivedAt + step * count;
      timer = window.setTimeout(() => {
        setRevealed(count);
        if (count < rows.length) schedule(count + 1);
      }, Math.max(0, due - Date.now()));
    }
    schedule(1);
    return () => window.clearTimeout(timer);
  }, [startedAt, rows]);

  return { begin, startedAt, rows, revealed, revealing: revealed < rows.length };
}

const icons = { waiting: Circle, active: LoaderCircle, done: CheckCircle2, failed: XCircle, paused: Clock };

function CheckIcon({ state }) {
  const Icon = icons[state];
  return <Icon className={'solve-check-icon is-' + state} size={17} aria-hidden="true" />;
}

function CheckStages({ events, phase, result, finished, passed }) {
  const runner = events.find(event => event.kind === 'claimed')?.nodeCode?.toUpperCase();
  const status = getSolutionStatusKey(result);
  const last = STAGES.length - 1;
  let current = phase === 'submitting' ? 0 : phase === 'running' ? 2 : 1;
  for (const { kind } of events) {
    const index = kind === 'test' ? last : STAGES.findIndex(([key]) => key === kind);
    if (index >= 0) current = Math.max(current, index < 2 ? index + 1 : index);
  }
  if (phase === 'error') current = 0;
  if (phase === 'final') {
    if (status === 'languagenotallowed') current = 0;
    else if (status === 'policyfailed') current = 2;
    else if (status === 'compileerror' || result?.compileError) current = 3;
    else if (status !== 'judgeunavailable') current = last;
  }
  const active = phase === 'timeout' ? 'paused' : !finished ? 'active' : passed ? 'done' : 'failed';

  return (
    <ol className="solve-check-stages" aria-label="Этапы проверки">
      {STAGES.map(([kind, label], index) => {
        const state = index < current ? 'done' : index === current ? active : 'waiting';
        return (
          <li key={kind} aria-current={state === 'active' ? 'step' : undefined}>
            <CheckIcon state={state} />
            <span>{label}</span>
            {kind === 'claimed' && runner && !['XX', 'EX'].includes(runner) && (
              <span className="solve-check-runner">{runner}</span>
            )}
          </li>
        );
      })}
    </ol>
  );
}

function TestRow({ row, revealed }) {
  const { test, number, passed, hiddenFailure } = row;
  const state = !revealed ? 'active' : passed ? 'done' : 'failed';
  const label = hiddenFailure ? 'Скрытый тест' : (isHiddenTestCase(test) ? 'Скрытый тест №' : 'Тест №') + number;
  const line = (
    <>
      <CheckIcon state={state} />
      <span>{label}</span>
      <span className="solve-check-verdict">
        {revealed ? executionCaseLabel(test, passed) : <span className="sr-only">Проверяется</span>}
      </span>
    </>
  );

  if (!revealed || hiddenFailure) return <div className="solve-check-line">{line}</div>;

  const input = test.input ?? test.Input;
  const expected = test.expected ?? test.expectedOutput ?? test.ExpectedOutput;
  const actual = test.actual ?? test.actualOutput ?? test.ActualOutput;
  const error = test.compileStderr || test.stderr || test.error;
  const showError = error && !parsePolicyText(error);
  if (input == null && expected == null && actual == null && !showError) {
    return <div className="solve-check-line">{line}</div>;
  }
  return (
    <details open={!passed}>
      <summary className="solve-check-line">{line}<ChevronDown size={16} aria-hidden="true" /></summary>
      <div className="solve-check-data">
        {input != null && <div><span>Ввод</span><InputTextPreview value={input} /></div>}
        {expected != null && <div><span>Ожидаемый вывод</span><pre>{String(expected) || '(пусто)'}</pre></div>}
        {actual != null && <div><span>Фактический вывод</span><pre>{String(actual) || '(пусто)'}</pre></div>}
        {showError && <pre className="solve-check-error">{displayRunnerText(error)}</pre>}
      </div>
    </details>
  );
}

function ResultDetails({ result, rows, summary }) {
  if (rows.some(row => row.hiddenFailure)) {
    return <p>Решение не прошло скрытый тест. Входные данные и ответ скрыты.</p>;
  }
  const policy = getSolutionPolicyUi(result);
  if (policy) {
    return (
      <div className="solve-check-policy">
        <strong>{policy.title}</strong>
        <ul className="list-disc pl-5">
          {policy.bullets?.slice(0, 8).map((text, index) => <li key={index}>{text}</li>)}
        </ul>
        {policy.hitLines?.length > 0 && <pre>{policy.hitLines.join('\n')}</pre>}
      </div>
    );
  }
  const { message, stdout, stderr } = getSolutionOutput(result);
  return (
    <>
      {!rows.length && <p>{summary.description}</p>}
      {!rows.length && summary.tone !== 'success' && message && <p>{displayRunnerText(message)}</p>}
      {stdout && <pre>{String(stdout)}</pre>}
      {stderr && <pre className="solve-check-error">{displayRunnerText(stderr)}</pre>}
    </>
  );
}

export default function SubmissionCheck({ assignmentId, phase, events, result, error, check }) {
  const panel = useRef(null);
  const { rows, revealed, revealing } = check;
  const final = phase === 'final' && !revealing;
  const summary = final ? getResultSummary(result) : null;
  const passed = summary?.tone === 'success';
  const state = final ? (passed ? 'accepted' : 'rejected') : phase === 'error' || phase === 'timeout' ? phase : 'running';
  const title = summary?.title || (phase === 'error' ? 'Ошибка отправки' : phase === 'timeout' ? 'Проверка продолжается' : 'Проверка решения');
  const id = result?.id || result?.Id || result?.solutionId || result?.SolutionId;
  const href = '/assignment/' + assignmentId + '/results?solutionId=' + encodeURIComponent(id);

  useLayoutEffect(() => {
    const reduced = window.matchMedia?.('(prefers-reduced-motion: reduce)').matches;
    panel.current?.scrollIntoView({ block: 'nearest', behavior: reduced ? 'instant' : 'smooth' });
  }, []);

  return (
    <section ref={panel} id="solution-check-result" className="solve-check" aria-labelledby="solution-check-title"
      data-taskforge-automation-id="solution-status" data-taskforge-agent-role="solution-status" data-taskforge-agent-state={state}>
      <Card>
        <div className="solve-check-header">
          <h2 id="solution-check-title" role="status" data-taskforge-automation-id="solution-submit-state">{title}</h2>
          {id && (
            <ShortcutAnchor shortcut="results" href={href} target="_blank" rel="noreferrer" className="solve-check-link">
              Подробнее <ArrowUpRight size={16} aria-hidden="true" />
            </ShortcutAnchor>
          )}
        </div>
        <div className="solve-check-body">
          <CheckStages events={events} phase={phase} result={result} finished={final || phase === 'error'} passed={passed} />
          <div id="solution-tests-result" className="solve-check-results" aria-label="Результаты тестов">
            {rows.slice(0, revealed + 1).map((row, index) => (
              <div key={row.hiddenFailure ? 'hidden' : row.number} className="solve-test-case-reveal">
                <TestRow row={row} revealed={index < revealed} />
              </div>
            ))}
            {phase === 'error' && <p role="alert">{error}</p>}
            {phase === 'timeout' && <p>Результат появится в «Моих решениях» после завершения проверки.</p>}
            {final && <ResultDetails result={result} rows={rows} summary={summary} />}
          </div>
        </div>
      </Card>
    </section>
  );
}
