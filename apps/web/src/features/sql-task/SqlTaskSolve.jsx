import React, { useCallback, useEffect, useRef, useState } from 'react';
import { useNavigate } from 'react-router-dom';
import { Check, CheckCircle2, Database, XCircle } from 'lucide-react';
import { useAuth } from '../../auth/AuthContext';
import CodeEditor from '../../components/CodeEditor';
import { Button, Card, Select } from '../../components/ui';
import { getApiErrorMessage } from '../../api/http';
import { getSqlAssignment } from '../../api/sqlAssignments';
import { getSqlPreview, getSqlSubmission, runSqlSolution, submitSqlSolution } from '../../api/sqlSolutions';
import { datasetOverview, isPending, ownSnapshot, resultLabel, ruCountLabel, sqlErrorPresentation } from './sqlModel';
import { SolveActionDock } from '../assignment-solve/components/AssignmentSolvePresentation';
import SqlSnapshot from './SqlSnapshot';
import SqlCheckComparison from './SqlCheckComparison';

const read = key => { try { return JSON.parse(localStorage.getItem(key) || 'null'); } catch { return null; } };
const write = (key, value) => { try { if (value === null) localStorage.removeItem(key); else localStorage.setItem(key, JSON.stringify(value)); } catch {} };

const learnerResultDetail = (status, result) => {
  if (status === 'JudgeUnavailable') return 'SQL-движок временно недоступен. Попробуйте проверить решение ещё раз немного позже.';
  return result?.error?.message || '';
};

export default function SqlTaskSolve({
  assignment,
  statement,
  layout = 'split',
  nextOptions = [],
  nextLoading = false,
  nextDisabled = false,
  onNext,
  onActivity,
  onCompleted,
}) {
  const navigate = useNavigate();
  const { user } = useAuth();
  const owner = user?.id || user?.userId || 'session';
  const key = `taskforge-sql:${owner}:${assignment.id}`;
  const [spec, setSpec] = useState(null);
  const [engineId, setEngineId] = useState('');
  const [source, setSource] = useState('');
  const [loading, setLoading] = useState(true);
  const [sending, setSending] = useState(false);
  const [error, setError] = useState('');
  const [availabilityError, setAvailabilityError] = useState(null);
  const [receipt, setReceipt] = useState(null);
  const [retry, setRetry] = useState(null);
  const [result, setResult] = useState(null);
  const [status, setStatus] = useState('');
  const [lastKind, setLastKind] = useState('');
  const mounted = useRef(true);
  const completed = useRef(new Set());
  const completedCallback = useRef(onCompleted);
  const activityCallback = useRef(onActivity);
  completedCallback.current = onCompleted;
  activityCallback.current = onActivity;

  const currentDraftKey = spec && engineId ? `${key}:${spec.specVersionId}:${engineId}` : '';

  useEffect(() => {
    let live = true;
    mounted.current = true;
    (async () => {
      try {
        const data = assignment.sqlSpec ?? await getSqlAssignment(assignment.id);
        if (!live) return;
        setSpec(data);
        const savedEngine = read(`${key}:engine`);
        const target = data.targets.find(x => x.engineProfileId === savedEngine) || data.targets[0];
        setEngineId(target?.engineProfileId || '');
        const draft = target ? read(`${key}:${data.specVersionId}:${target.engineProfileId}`) : null;
        setSource(typeof draft === 'string' ? draft : target?.starterSql || '');
        setReceipt(read(`${key}:receipt`));
        setRetry(read(`${key}:request`));
      } catch (e) {
        if (live) setAvailabilityError(sqlErrorPresentation(e, getApiErrorMessage(e)));
      } finally {
        if (live) setLoading(false);
      }
    })();
    return () => {
      live = false;
      mounted.current = false;
    };
  }, [assignment.id, assignment.sqlSpec, key]);

  useEffect(() => {
    if (currentDraftKey && !loading) write(currentDraftKey, source);
  }, [currentDraftKey, source, loading]);

  const finish = useCallback((kind, data) => {
    setLastKind(kind);
    setStatus(data.status || data.verdict);
    setResult(ownSnapshot(data.result));
    setError('');
    if (kind === 'check') {
      window.dispatchEvent(new Event('quota:changed'));
      if (!completed.current.has(data.id)) {
        completed.current.add(data.id);
        completedCallback.current?.();
      }
    }
    activityCallback.current?.(
      kind === 'check' ? 'submit_finished' : 'sql_preview_finished',
      { language: 'sql', payload: { status: data.status || data.verdict, engineProfileId: data.sqlEngineProfileId || engineId } },
    );
  }, [engineId]);

  useEffect(() => {
    if (!receipt?.id) return undefined;
    let stopped = false;
    let timer;
    const request = new AbortController();
    const poll = async () => {
      const started = Date.now();
      let failed = false;
      try {
        const data = receipt.kind === 'check'
          ? await getSqlSubmission(assignment.id, receipt.id, { signal: request.signal, waitMs: 20_000 })
          : await getSqlPreview(assignment.id, receipt.id);
        if (stopped) return;
        setStatus(data.status || data.verdict);
        if (!isPending(data.status || data.verdict)) {
          finish(receipt.kind, data);
          setReceipt(null);
          write(`${key}:receipt`, null);
          return;
        }
      } catch (e) {
        if (stopped) return;
        failed = true;
        setError(sqlErrorPresentation(e, getApiErrorMessage(e)).detail);
        if ([403, 404, 410].includes(e?.response?.status)) {
          setReceipt(null);
          write(`${key}:receipt`, null);
          return;
        }
      }
      // The server holds a check request until a committed verdict notification.
      // Reconnect immediately after its bounded wait; back off on transport errors.
      // Older API replicas ignore waitMs during rolling upgrades. Avoid a tight
      // request loop until every replica supports the bounded wait.
      const delay = receipt.kind === 'check' && !failed ? Math.max(0, 800 - (Date.now() - started)) : 800;
      if (!stopped) timer = setTimeout(poll, delay);
    };
    void poll();
    return () => {
      stopped = true;
      request.abort();
      clearTimeout(timer);
    };
  }, [assignment.id, finish, key, receipt?.id, receipt?.kind]);

  const submit = async (kind, savedRequest = null) => {
    if (sending || receipt) return;
    const request = savedRequest || {
      kind,
      input: {
        assignmentId: assignment.id,
        engineProfileId: engineId,
        sql: source,
        requestId: crypto.randomUUID(),
      },
    };
    if (!request.input.sql.trim()) return;
    setSending(true);
    setLastKind(request.kind);
    setError('');
    setStatus('queued');
    setRetry(request);
    write(`${key}:request`, request);
    try {
      const data = request.kind === 'check' ? await submitSqlSolution(assignment.id, request.input) : await runSqlSolution(assignment.id, request.input);
      if (!mounted.current) return;
      setRetry(null);
      write(`${key}:request`, null);
      activityCallback.current?.(
        request.kind === 'check' ? 'submit_started' : 'sql_preview_started',
        {
          language: 'sql',
          codeLength: request.input.sql.length,
          fullCode: request.input.sql,
          payload: { engineProfileId: request.input.engineProfileId },
        },
      );
      if (request.kind === 'check' && !isPending(data.status || data.verdict)) {
        finish('check', data);
      } else {
        const active = {
          id: data.jobId || data.id,
          kind: request.kind,
          engineProfileId: request.input.engineProfileId,
        };
        write(`${key}:receipt`, active);
        setReceipt(active);
        setStatus(data.status || 'queued');
      }
    } catch (e) {
      if (!mounted.current) return;
      setError(sqlErrorPresentation(e, getApiErrorMessage(e)).detail);
      setStatus('');
      if (e?.response?.status && e.response.status < 500) {
        setRetry(null);
        write(`${key}:request`, null);
      }
    } finally {
      if (mounted.current) setSending(false);
    }
  };

  const selectEngine = id => {
    write(currentDraftKey, source);
    setEngineId(id);
    write(`${key}:engine`, id);
    const draft = read(`${key}:${spec.specVersionId}:${id}`);
    const target = spec.targets.find(item => item.engineProfileId === id);
    setSource(typeof draft === 'string' ? draft : target?.starterSql || '');
    setResult(null);
    setLastKind('');
    setStatus('');
    setError('');
    setRetry(null);
    write(`${key}:request`, null);
  };

  if (loading) {
    return <Card className="sql-loading-card" role="status">Загрузка…</Card>;
  }
  if (!spec) {
    const unavailable = availabilityError || {
      title: 'SQL-\u0437\u0430\u0434\u0430\u043d\u0438\u0435 \u0432\u0440\u0435\u043c\u0435\u043d\u043d\u043e \u043d\u0435\u0434\u043e\u0441\u0442\u0443\u043f\u043d\u043e',
      detail: '\u041f\u043e\u043f\u0440\u043e\u0431\u0443\u0439\u0442\u0435 \u043e\u0442\u043a\u0440\u044b\u0442\u044c \u0437\u0430\u0434\u0430\u043d\u0438\u0435 \u0447\u0443\u0442\u044c \u043f\u043e\u0437\u0436\u0435.',
    };
    return (
      <Card className="sql-unavailable-card" role="alert">
        <Database size={20} aria-hidden="true" />
        <div className="sql-unavailable-copy">
          <div className="sql-unavailable-title">{unavailable.title}</div>
          <div className="sql-unavailable-detail">{unavailable.detail}</div>
        </div>
      </Card>
    );
  }

  const target = spec.targets.find(item => item.engineProfileId === engineId);
  const busy = sending || !!receipt;
  const disabled = busy || !source.trim() || !engineId;
  const successful = status === 'Accepted';
  const showFeedback = Boolean(!busy && status && status !== 'Previewed' && !(lastKind === 'check' && result?.check?.comparison));
  const feedbackDetail = learnerResultDetail(status, result);
  const feedbackText = error || (showFeedback ? resultLabel(status) : '');
  const feedbackTone = error || (showFeedback && !successful) ? 'error' : successful ? 'success' : 'info';
  const statusText = busy ? (String(status).toLowerCase() === 'running' ? 'Выполняется…' : 'В очереди…') : '';
  const engineLabel = target?.displayName || target?.engine || 'SQL';
  const modeLabel = spec.mode === 'state' ? 'Проверка данных' : spec.mode === 'schema' ? 'Проверка структуры' : 'Проверка результата';

  const editorCard = (
    <Card className="sql-editor-card">
      <div className="sql-editor-header">
        <div className="sql-editor-heading-row">
          <div className="sql-editor-heading-main">
            <div className="sql-editor-title">SQL-запрос</div>
            <div className="sql-editor-context" aria-label="Параметры SQL-задания">
              <span className="sql-context-pill">{engineLabel}</span>
              <span className="sql-context-pill">{modeLabel}</span>
            </div>
          </div>
        </div>
        {spec.targets.length > 1 ? (
          <div className="sql-editor-tools has-engine">
            <Select
              className="sql-engine-select"
              aria-label="SQL-движок"
              value={engineId}
              disabled={busy}
              onChange={event => selectEngine(event.target.value)}
            >
              {spec.targets.map(item => (
                <option value={item.engineProfileId} key={item.engineProfileId}>{item.displayName}</option>
              ))}
            </Select>
          </div>
        ) : null}
      </div>

      <div className="sql-editor-wrap">
        <CodeEditor
          language="sql"
          modelPath={`sql-solve-${owner}-${assignment.id}-${spec.specVersionId}-${engineId}`}
          value={source}
          onChange={value => {
            setSource(value || '');
            setError('');
            if (retry) {
              setRetry(null);
              write(`${key}:request`, null);
            }
          }}
          readOnly={sending}
          height={layout === 'editorTop' ? 460 : 390}
          automationId={`sql-source-${assignment.id}`}
        />
      </div>

    </Card>
  );

  const resultCard = result && !result?.error ? (lastKind === 'check' && result?.check?.comparison ? <SqlCheckComparison snapshot={result} /> : <SqlSnapshot snapshot={result} />) : null;
  const database = datasetOverview(spec.definition, spec.seed);
  const databasePanel = (
    <Card className="sql-database-card">
      <div className="sql-database-card-header">
        <div className="sql-database-card-icon" aria-hidden="true"><Database size={18} /></div>
        <div className="sql-database-card-copy">
          <strong>Учебная база</strong>
          <span>
            {database.tables.length
              ? `${database.tables.length} ${ruCountLabel(database.tables.length, 'таблица', 'таблицы', 'таблиц')} · ${database.totalRows} ${ruCountLabel(database.totalRows, 'строка', 'строки', 'строк')}`
              : 'Структура базы доступна для просмотра'}
          </span>
        </div>
      </div>
      {database.tables.length ? (
        <div className="sql-database-table-list" aria-label="Таблицы учебной базы">
          {database.tables.slice(0, 4).map(table => (
            <div className="sql-database-table" key={table.name}>
              <code>{table.name}</code>
              <span>{table.columns.slice(0, 4).join(', ')}{table.columns.length > 4 ? '…' : ''}</span>
            </div>
          ))}
          {database.tables.length > 4 ? <div className="sql-database-more">Ещё {database.tables.length - 4}</div> : null}
        </div>
      ) : null}
      <Button
        type="button"
        variant="outline"
        className="sql-db-button"
        aria-label="Открыть базу данных"
        title="Открыть базу данных"
        onClick={() => navigate(`/assignment/${assignment.id}/database`)}
      >
        <Database size={16} />
        <span>Открыть базу</span>
      </Button>
    </Card>
  );
  const statementPanel = (
    <div className="sql-learner-context-column">
      {statement}
      {databasePanel}
    </div>
  );

  return (
    <div className="sql-task-solve">
      <div className={`sql-learner-workspace ${layout === 'editorTop' ? 'is-editor-first' : ''}`}>
        {layout === 'editorTop' ? editorCard : statementPanel}
        {layout === 'editorTop' ? statementPanel : editorCard}
        {resultCard ? <div className="sql-learner-result">{resultCard}</div> : null}
      </div>

      {feedbackText ? (
        <Card className={`sql-solve-feedback is-${feedbackTone}`} role={feedbackTone === 'error' ? 'alert' : 'status'}>
          {feedbackTone === 'success' ? <CheckCircle2 size={18} /> : <XCircle size={18} />}
          <div className="sql-solve-feedback-copy">
            <strong>{feedbackText}</strong>
            {!error && feedbackDetail ? <span>{feedbackDetail}</span> : null}
          </div>
        </Card>
      ) : null}

      <SolveActionDock
        nextOptions={nextOptions}
        nextLoading={nextLoading}
        nextDisabled={nextDisabled}
        onNext={onNext}
        statusText={statusText}
        primaryLabel="Проверить"
        primaryIcon={Check}
        primaryDisabled={disabled}
        primaryAutomationId="submit-sql-solution"
        primaryAgentAction="submit-sql-solution"
        onPrimary={() => void submit(retry?.kind || 'check', retry)}
      />
    </div>
  );
}
