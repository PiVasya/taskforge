import React, { useEffect, useState, useSyncExternalStore } from 'react';
import { Card, Button, Badge } from '../components/ui';
import CodeEditor from '../components/CodeEditor';
import { getMySolutionHistory, getMySolutionDetails } from '../api/solutions';
import { getMyTaskTestAttemptReview } from '../api/taskTestAttempts';
import { getMyImageSolutionDetails } from '../api/imageSolutions';
import { getMyMathAttemptReview } from '../api/mathTaskAttempts';
import MathAttemptReview from '../components/math/MathAttemptReview';
import QuizAttemptReviewQuestions from '../features/task-test/QuizAttemptReviewQuestions';
import { useNotify } from '../components/notify/NotifyProvider';
import { handleApiError } from '../utils/handleApiError';
import {
  formatDateTime,
  getImageReferenceUrl,
  getImageSimilarityPercent,
  getImageSubmittedUrl,
  getImageThresholdPercent,
  getSolutionCode,
  getSolutionDate,
  getSolutionAutomationState,
  getSolutionMessage,
  getSolutionOutput,
  getSolutionStatusIntent,
  getSolutionStatusLabel,
  getSolutionTitle,
} from '../utils/solutionUi';
import { useQueryClient } from '../data/QueryClientProvider';
import { MY_SOLUTIONS_PAGE_STATE_KEY } from '../utils/solutionTimeline';
import { createSolutionHistoryPages, historyTimelineEntry } from '../utils/solutionHistoryPages';

const PAGE_SIZE = 20;
const TIMELINE_LABELS = {
  code: 'Код', sql: 'SQL', tests: 'Тест', images: 'Картинка', math: 'Математика',
};
const MY_SOLUTIONS_CACHE_STALE_MS = 60_000;

const FILTER_OPTIONS = [
  { label: 'За всё время', value: null },
  { label: 'За сегодня', value: 1 },
  { label: 'За неделю', value: 7 },
  { label: 'За месяц', value: 30 },
];

function rowId(row) {
  return row?.id ?? row?.Id ?? row?.attemptId ?? row?.AttemptId;
}

function setLoadingFlag(setter, id, value) {
  setter((prev) => ({ ...prev, [id]: value }));
}
function renderOutputBlock(title, value) {
  if (!value) return null;
  return (
    <div>
      <div className="text-xs uppercase tracking-wide text-neutral-500 dark:text-neutral-400 mb-1">{title}</div>
      <pre className="text-xs whitespace-pre-wrap break-words rounded-xl border border-neutral-200 dark:border-neutral-700 bg-neutral-50 dark:bg-neutral-950/40 p-3 max-h-64 overflow-auto">
        {value}
      </pre>
    </div>
  );
}

function SolutionMeta({ solution }) {
  return (
    <div className="flex flex-wrap gap-2 items-center">
      <Badge intent={getSolutionStatusIntent(solution)}>{getSolutionStatusLabel(solution)}</Badge>
    </div>
  );
}

function CodeSolutionDetails({ solution, fallbackLanguage }) {
  if (!solution) return null;
  const code = getSolutionCode(solution);
  const isSql = fallbackLanguage === 'sql';
  const message = getSolutionMessage(solution);
  const stdout = getSolutionOutput(solution, 'stdout');
  const stderr = getSolutionOutput(solution, 'stderr');

  return (
    <div className="mt-3 space-y-3">
      {code ? (
        <div className="rounded-xl overflow-hidden border border-neutral-200 dark:border-neutral-700">
          <CodeEditor
            language={isSql ? 'sql' : solution.language || fallbackLanguage || 'text'}
            value={code}
            readOnly
            onChange={() => {}}
            height={360}
            automationId={`solution-code-${rowId(solution) || 'details'}`}
            automationRole="solution-code"
            automationState="readonly"
          />
        </div>
      ) : (
        <div className="rounded-xl border border-neutral-200 dark:border-neutral-700 bg-neutral-50 dark:bg-neutral-950/30 p-3 text-sm text-neutral-500 dark:text-neutral-400">
          {isSql ? 'SQL-запрос не найден в деталях решения.' : 'Код не найден в деталях решения.'}
        </div>
      )}

      {message ? (
        <div className="rounded-xl border border-neutral-200 dark:border-neutral-700 p-3 text-sm whitespace-pre-wrap">
          {message}
        </div>
      ) : null}

      {(stdout || stderr) ? (
        <div className="grid gap-3 md:grid-cols-2">
          {renderOutputBlock('stdout', stdout)}
          {renderOutputBlock('stderr', stderr)}
        </div>
      ) : null}
    </div>
  );
}

function ImageSolutionDetails({ solution, fallbackLanguage }) {
  if (!solution) return null;
  const code = getSolutionCode(solution);
  const referenceUrl = getImageReferenceUrl(solution);
  const submittedUrl = getImageSubmittedUrl(solution);
  const stdout = getSolutionOutput(solution, 'stdout');
  const stderr = getSolutionOutput(solution, 'stderr');
  const message = getSolutionMessage(solution) || solution.runnerError;
  const similarity = getImageSimilarityPercent(solution);
  const threshold = getImageThresholdPercent(solution);

  return (
    <div className="mt-4 space-y-4">
      {typeof similarity === 'number' ? <Badge intent={solution.passed ? 'success' : 'danger'}>{Math.round(similarity * 10) / 10}%{typeof threshold === 'number' ? ` / ${Math.round(threshold)}%` : ''}</Badge> : null}
      <div className="grid grid-cols-1 lg:grid-cols-2 gap-4">
        <Card className="p-3">
          <div className="text-sm font-medium mb-2">Эталон</div>
          {referenceUrl ? (
            <img src={referenceUrl} alt="Эталон" className="w-full rounded-lg border border-neutral-200 dark:border-neutral-700" />
          ) : (
            <div className="text-sm text-neutral-500 dark:text-neutral-400">Эталон недоступен в истории.</div>
          )}
        </Card>
        <Card className="p-3">
          <div className="text-sm font-medium mb-2">Результат</div>
          {submittedUrl ? (
            <img src={submittedUrl} alt="Результат" className="w-full rounded-lg border border-neutral-200 dark:border-neutral-700" />
          ) : (
            <div className="text-sm text-neutral-500 dark:text-neutral-400">Картинка результата не найдена.</div>
          )}
        </Card>
      </div>

      {code ? (
        <div className="rounded-xl overflow-hidden border border-neutral-200 dark:border-neutral-700">
          <CodeEditor
            language={solution.language || fallbackLanguage || 'text'}
            value={code}
            readOnly
            onChange={() => {}}
            height={320}
            automationId={`image-solution-code-${rowId(solution) || 'details'}`}
            automationRole="solution-code"
            automationState="readonly"
          />
        </div>
      ) : (
        <div className="rounded-xl border border-neutral-200 dark:border-neutral-700 bg-neutral-50 dark:bg-neutral-950/30 p-3 text-sm text-neutral-500 dark:text-neutral-400">
          Код не найден в деталях image-решения.
        </div>
      )}

      {message ? <div className="text-sm text-rose-700 dark:text-rose-300 whitespace-pre-wrap">{message}</div> : null}
      {(stdout || stderr) ? (
        <Card className="p-3 grid gap-3 md:grid-cols-2">
          {renderOutputBlock('stdout', stdout)}
          {renderOutputBlock('stderr', stderr)}
        </Card>
      ) : null}
    </div>
  );
}

export default function MySolutionsPage() {
  const notify = useNotify();
  const queryClient = useQueryClient();
  const [cachedState] = useState(() => queryClient.getQueryData(MY_SOLUTIONS_PAGE_STATE_KEY) || {});
  const [tab, setTab] = useState(() => cachedState.tab || 'all');
  const [filterDays, setFilterDays] = useState(() => cachedState.filterDays ?? null);
  const [store] = useState(() => createSolutionHistoryPages(getMySolutionHistory,
    cachedState.savedAt > 0 ? Object.fromEntries(Object.entries(cachedState.pages || {})
      .filter(([, page]) => page.loaded && Date.now() - page.updatedAt < MY_SOLUTIONS_CACHE_STALE_MS)) : {},
    (error) => handleApiError(error, notify, 'Не удалось загрузить решения')));
  const pages = useSyncExternalStore(store.subscribe, store.getSnapshot);
  const page = pages[tab];
  const items = page?.items || [];
  const loading = !page || !!page.loading;
  const hasMore = !!page?.nextCursor;
  const failed = !!page?.error;
  const visibleTimeline = tab === 'all' ? items.map(historyTimelineEntry) : [];
  const displayedSolutions = tab === 'code' ? items : [];
  const displayedSqlSolutions = tab === 'sql' ? items : [];
  const displayedAttempts = tab === 'tests' ? items : [];
  const displayedImageSolutions = tab === 'images' ? items : [];
  const displayedMathAttempts = tab === 'math' ? items : [];

  const [expandedTimelineKey, setExpandedTimelineKey] = useState(null);
  const [timelineDetailsLoading, setTimelineDetailsLoading] = useState({});
  const [details, setDetails] = useState({});
  const [codeDetailsLoading, setCodeDetailsLoading] = useState({});
  const [expandedId, setExpandedId] = useState(null);
  const [testDetails, setTestDetails] = useState({});
  const [expandedTestAttemptId, setExpandedTestAttemptId] = useState(null);
  const [imageDetails, setImageDetails] = useState({});
  const [imageDetailsLoading, setImageDetailsLoading] = useState({});
  const [expandedImageId, setExpandedImageId] = useState(null);
  const [mathDetails, setMathDetails] = useState({});
  const [expandedMathAttemptId, setExpandedMathAttemptId] = useState(null);

  useEffect(() => {
    // Deliberately independent of pages/loading: a response cannot start another
    // history request. The store also deduplicates synchronous double clicks.
    store.load(tab, filterDays);
  }, [store, tab, filterDays]);
  useEffect(() => () => store.reset(), [store]);
  useEffect(() => {
    const ready = Object.fromEntries(Object.entries(pages).filter(([, value]) => value.loaded)
      .map(([key, value]) => [key, { ...value, loading: false, error: false }]));
    queryClient.setQueryData(MY_SOLUTIONS_PAGE_STATE_KEY, {
      tab, filterDays, pages: ready,
      savedAt: Math.max(0, ...Object.values(ready).map((value) => value.updatedAt)),
    });
  }, [queryClient, pages, tab, filterDays]);

  const loadMore = () => store.load(tab, filterDays, 'more');
  const retry = () => store.load(tab, filterDays, 'retry');
  const changeFilter = (value) => {
    if (value === filterDays) return;
    store.reset();
    setFilterDays(value);
    setExpandedTimelineKey(null);
    setExpandedId(null);
    setExpandedTestAttemptId(null);
    setExpandedImageId(null);
    setExpandedMathAttemptId(null);
  };

  const handleToggleCode = async (id) => {
    if (expandedId === id) {
      setExpandedId(null);
      return;
    }

    setExpandedId(id);
    if (!details[id]) {
      setLoadingFlag(setCodeDetailsLoading, id, true);
      try {
        const full = await getMySolutionDetails(id);
        setDetails((prev) => ({ ...prev, [id]: full }));
      } catch (e) {
        handleApiError(e, notify, 'Не удалось загрузить детали решения');
        setExpandedId(null);
      } finally {
        setLoadingFlag(setCodeDetailsLoading, id, false);
      }
    }
  };

  const handleToggleImageSolution = async (id) => {
    if (expandedImageId === id) {
      setExpandedImageId(null);
      return;
    }

    setExpandedImageId(id);
    if (!imageDetails[id]) {
      setLoadingFlag(setImageDetailsLoading, id, true);
      try {
        const full = await getMyImageSolutionDetails(id);
        setImageDetails((prev) => ({ ...prev, [id]: full }));
      } catch (e) {
        handleApiError(e, notify, 'Не удалось загрузить решение по картинке');
        setExpandedImageId(null);
      } finally {
        setLoadingFlag(setImageDetailsLoading, id, false);
      }
    }
  };

  const handleToggleTestAttempt = async (attempt) => {
    const id = attempt.attemptId;
    if (expandedTestAttemptId === id) {
      setExpandedTestAttemptId(null);
      return;
    }
    if (attempt.allowReview === false) {
      notify.warn('Просмотр результатов для этого теста отключён');
      return;
    }
    if (!testDetails[id]) {
      try {
        const dto = await getMyTaskTestAttemptReview(id);
        setTestDetails((p) => ({ ...p, [id]: dto }));
      } catch (e) {
        if (e?.response?.status === 403) notify.warn('Просмотр результатов для этого теста отключён');
        else handleApiError(e, notify, 'Не удалось загрузить просмотр попытки');
        return;
      }
    }
    setExpandedTestAttemptId(id);
  };

  const handleToggleMathAttempt = async (attempt) => {
    const id = attempt.attemptId;
    if (expandedMathAttemptId === id) {
      setExpandedMathAttemptId(null);
      return;
    }
    if (attempt.allowReview === false) {
      notify.warn('Просмотр результатов для этого math-задания отключён');
      return;
    }
    if (!mathDetails[id]) {
      try {
        const dto = await getMyMathAttemptReview(id);
        setMathDetails((prev) => ({ ...prev, [id]: dto }));
      } catch (e) {
        if (e?.response?.status === 403) notify.warn('Просмотр результатов для этого math-задания отключён');
        else handleApiError(e, notify, 'Не удалось загрузить просмотр math-попытки');
        return;
      }
    }
    setExpandedMathAttemptId(id);
  };

  const handleToggleTimelineEntry = async (entry) => {
    if (expandedTimelineKey === entry.key) {
      setExpandedTimelineKey(null);
      return;
    }
    const { kind, id, item } = entry;
    if ((kind === 'tests' || kind === 'math') && item.allowReview === false) {
      notify.warn('Просмотр результатов для этого задания отключён');
      return;
    }
    setExpandedTimelineKey(entry.key);
    setTimelineDetailsLoading((prev) => ({ ...prev, [entry.key]: true }));
    try {
      if ((kind === 'code' || kind === 'sql') && !details[id]) {
        const value = await getMySolutionDetails(id);
        setDetails((prev) => ({ ...prev, [id]: value }));
      } else if (kind === 'tests' && !testDetails[id]) {
        const value = await getMyTaskTestAttemptReview(id);
        setTestDetails((prev) => ({ ...prev, [id]: value }));
      } else if (kind === 'images' && !imageDetails[id]) {
        const value = await getMyImageSolutionDetails(id);
        setImageDetails((prev) => ({ ...prev, [id]: value }));
      } else if (kind === 'math' && !mathDetails[id]) {
        const value = await getMyMathAttemptReview(id);
        setMathDetails((prev) => ({ ...prev, [id]: value }));
      }
    } catch (e) {
      if (e?.response?.status === 403) notify.warn('Просмотр результатов этого задания отключён');
      else handleApiError(e, notify, 'Не удалось загрузить детали решения');
      setExpandedTimelineKey((current) => current === entry.key ? null : current);
    } finally {
      setTimelineDetailsLoading((prev) => ({ ...prev, [entry.key]: false }));
    }
  };

  const renderAttemptReview = (dto) => {
    if (!dto) return null;
    return (
      <div className="mt-4 space-y-4">
        <div className="flex flex-wrap items-center gap-2 text-sm">
          <Badge intent={dto.passed ? 'success' : 'danger'}>{dto.passed ? 'Зачёт' : 'Не зачтено'}</Badge>
          <Badge intent="secondary">{dto.scorePercent}% • {dto.correctQuestions}/{dto.totalQuestions}</Badge>
          {dto.timeExpired ? <Badge intent="danger">Время вышло</Badge> : null}
        </div>
        {dto.questionsReflectCurrentVersion && dto.allowReview !== false ? (
          <div className="text-xs text-neutral-500 dark:text-neutral-400">Вопросы показаны в текущей редакции. Итоговый балл сохранён с момента сдачи.</div>
        ) : null}
        {dto.allowReview !== false ? <QuizAttemptReviewQuestions questions={dto.questions} /> : null}
      </div>
    );
  };

  return (
    <>
      <div
        className="py-6 space-y-4 min-w-0"
        data-taskforge-automation-id="solution-history"
        data-taskforge-agent-role="solution-history"
        data-taskforge-agent-state={tab}
      >
        <h1 className="text-2xl font-semibold">Мои решения</h1>

        <Card className="p-4 space-y-3">
          <div className="flex flex-wrap items-center gap-2">
            <Button variant={tab === 'all' ? 'primary' : 'outline'} shortcut="tab.1" onClick={() => setTab('all')}>Все</Button>
            <Button variant={tab === 'code' ? 'primary' : 'outline'} shortcut="tab.2" onClick={() => setTab('code')}>Код</Button>
            <Button variant={tab === 'sql' ? 'primary' : 'outline'} shortcut="tab.3" onClick={() => setTab('sql')}>SQL</Button>
            <Button variant={tab === 'tests' ? 'primary' : 'outline'} shortcut="tab.4" onClick={() => setTab('tests')}>Тесты</Button>
            <Button variant={tab === 'images' ? 'primary' : 'outline'} shortcut="tab.5" onClick={() => setTab('images')}>Картинки</Button>
            <Button variant={tab === 'math' ? 'primary' : 'outline'} shortcut="tab.6" onClick={() => setTab('math')}>Математика</Button>
          </div>

          <div className="flex flex-wrap gap-2 items-center">
            <span className="label">Период:</span>
            {FILTER_OPTIONS.map((opt) => (
              <Button key={opt.label} variant={filterDays === opt.value ? 'primary' : 'outline'} onClick={() => changeFilter(opt.value)}>
                {opt.label}
              </Button>
            ))}
          </div>

          {loading && !items.length ? <div className="text-neutral-500 dark:text-neutral-400">Загружаю решения…</div> : null}
          {failed ? (
            <div className="flex flex-wrap items-center gap-2 text-sm text-amber-700 dark:text-amber-300">
              <span>Не удалось загрузить решения.</span>
              <Button variant="outline" disabled={loading} onClick={retry}>Повторить загрузку</Button>
            </div>
          ) : null}
          {!loading && !failed && !items.length ? <div className="text-neutral-500 dark:text-neutral-400">За выбранный период решений нет.</div> : null}
        </Card>

        {tab === 'all' && visibleTimeline.length > 0 ? (
          <Card className="p-4 space-y-4" data-taskforge-agent-role="unified-solution-timeline">
            <div className="flex flex-wrap items-center justify-between gap-2">
              <div className="font-medium">Последние решения</div>
              <span className="text-sm text-neutral-500 dark:text-neutral-400">
                Показано {visibleTimeline.length} {hasMore ? 'последних попыток' : 'попыток'}
              </span>
            </div>
            <div className="space-y-3">
              {visibleTimeline.map((entry, index) => {
                const { id, item, kind } = entry;
                const expanded = expandedTimelineKey === entry.key;
                const loadingDetails = expanded && !!timelineDetailsLoading[entry.key];
                const reviewDisabled = (kind === 'tests' || kind === 'math') && item.allowReview === false;
                const full = kind === 'code' || kind === 'sql' ? details[id]
                  : kind === 'tests' ? testDetails[id]
                    : kind === 'images' ? imageDetails[id] : mathDetails[id];
                const isCode = kind === 'code' || kind === 'sql';
                return (
                  <div
                    key={entry.key}
                    className="rounded-xl border border-neutral-200 dark:border-neutral-700 bg-[rgb(var(--card))] p-4 tf-reveal-item"
                    style={{ '--tf-reveal-delay': `${(index % PAGE_SIZE) * 25}ms` }}
                    data-taskforge-automation-id={`unified-solution-${entry.key}`}
                    data-taskforge-agent-role="solution-history-item"
                    data-taskforge-agent-kind={item.kind === 'compiler' ? 'compiler' : kind === 'tests' ? 'test' : kind === 'images' ? 'image' : kind}
                  >
                    <div className="flex flex-col gap-2 sm:flex-row sm:items-center sm:justify-between">
                      <div className="min-w-0 space-y-1">
                        <div className="flex flex-wrap items-center gap-2">
                          <Badge intent="secondary">{item.kind === 'compiler' ? 'Компилятор' : TIMELINE_LABELS[kind]}</Badge>
                          <div className="font-medium break-words">{getSolutionTitle(item)}</div>
                        </div>
                        <div className="text-xs text-neutral-500 dark:text-neutral-400">
                          {formatDateTime(getSolutionDate(item) || item.submittedAt)}
                          {isCode ? ` • ${kind === 'sql' ? 'SQL' : item.language || 'Код'}` : null}
                          {(kind === 'tests' || kind === 'math') && item.attemptNumber ? ` • попытка #${item.attemptNumber}` : null}
                        </div>
                      </div>
                      <div className="flex flex-wrap items-center gap-2">
                        {isCode ? <SolutionMeta solution={item} /> : null}
                        {(kind === 'tests' || kind === 'math') ? (
                          <Badge intent={item.passed ? 'success' : 'danger'}>{item.scorePercent ?? (item.passed ? 'Зачёт' : 'Не зачтено')}{item.scorePercent != null ? '%' : ''}</Badge>
                        ) : null}
                        {kind === 'images' && item.passed != null ? (
                          <Badge intent={item.passed ? 'success' : 'danger'}>{item.passed ? 'Пройдено' : 'Не пройдено'}</Badge>
                        ) : null}
                        {reviewDisabled ? <Badge intent="secondary">Просмотр скрыт</Badge> : (
                          <Button variant="outline" disabled={loadingDetails} onClick={() => handleToggleTimelineEntry(entry)}
                            data-taskforge-agent-role="solution-history-action"
                            data-taskforge-agent-action={expanded ? 'hide-details' : 'show-details'}>
                            {loadingDetails ? 'Загрузка…' : expanded ? 'Скрыть' : 'Подробнее'}
                          </Button>
                        )}
                      </div>
                    </div>
                    {expanded && !reviewDisabled ? (
                      <div className="mt-3 border-t border-neutral-200 dark:border-neutral-800 pt-3">
                        {loadingDetails ? <div className="text-sm text-neutral-500 dark:text-neutral-400">Загружаю детали…</div> : null}
                        {!loadingDetails && isCode ? <CodeSolutionDetails solution={full || item} fallbackLanguage={kind === 'sql' ? 'sql' : item.language} /> : null}
                        {!loadingDetails && kind === 'tests' ? renderAttemptReview(full) : null}
                        {!loadingDetails && kind === 'images' ? <ImageSolutionDetails solution={full || item} fallbackLanguage={item.language} /> : null}
                        {!loadingDetails && kind === 'math' ? <MathAttemptReview dto={full} /> : null}
                      </div>
                    ) : null}
                  </div>
                );
              })}
            </div>
          </Card>
        ) : null}

        {(tab === 'code' || tab === 'sql') && (tab === 'sql' ? displayedSqlSolutions : displayedSolutions).length > 0 ? (
          <Card className="p-4 space-y-4">
            <div className="text-sm text-neutral-500 dark:text-neutral-400 mb-2">Показано {tab === 'sql' ? 'SQL-решений' : 'решений по коду'}: {(tab === 'sql' ? displayedSqlSolutions : displayedSolutions).length}</div>
            <div className="space-y-6">
              {(tab === 'sql' ? displayedSqlSolutions : displayedSolutions).map((item, index) => {
                const id = rowId(item);
                const full = details[id] || null;
                const expanded = expandedId === id;
                const loadingDetails = expanded && codeDetailsLoading[id];
                return (
                  <div
                    key={id}
                    className="border border-neutral-200 dark:border-neutral-700 rounded-xl p-4 bg-[rgb(var(--card))] tf-reveal-item"
                    style={{ "--tf-reveal-delay": `${(index % PAGE_SIZE) * 30}ms` }}
                    data-taskforge-automation-id={`solution-history-${id}`}
                    data-taskforge-agent-role="solution-history-item"
                    data-taskforge-agent-state={getSolutionAutomationState(item)}
                    data-taskforge-agent-kind={item.kind === 'compiler' ? 'compiler' : tab}
                  >
                    <div className="flex flex-col sm:flex-row sm:items-center sm:justify-between gap-2 mb-2">
                      <div className="min-w-0">
                        <div className="font-medium">{getSolutionTitle(item)}</div>
                        <div className="text-xs text-neutral-500 dark:text-neutral-400">
                          {formatDateTime(getSolutionDate(item))} • {tab === 'sql' ? 'SQL' : item.language || 'язык не указан'}
                        </div>
                      </div>
                      <div className="flex gap-2 items-center flex-wrap">
                        <SolutionMeta solution={item} />
                        <Button
                          onClick={() => handleToggleCode(id)}
                          disabled={loadingDetails}
                          data-taskforge-automation-id={`solution-history-${id}-code`}
                          data-taskforge-agent-role="solution-history-action"
                          data-taskforge-agent-action={expanded ? 'hide-code' : 'show-code'}
                        >
                          {expanded ? (tab === 'sql' ? 'Скрыть SQL' : 'Скрыть код') : (tab === 'sql' ? 'Показать SQL' : 'Показать код')}
                        </Button>
                      </div>
                    </div>
                    {loadingDetails ? <div className="mt-3 text-sm text-neutral-500 dark:text-neutral-400">Загружаю детали решения…</div> : null}
                    {expanded && !loadingDetails ? <CodeSolutionDetails solution={full || item} fallbackLanguage={tab === 'sql' ? 'sql' : item.language} /> : null}
                  </div>
                );
              })}
            </div>
          </Card>
        ) : null}

        {tab === 'tests' && displayedAttempts.length > 0 ? (
          <Card className="p-4 space-y-4">
            <div className="text-sm text-neutral-500 dark:text-neutral-400 mb-2">Всего попыток тестов: {displayedAttempts.length}</div>
            <div className="space-y-6">
              {displayedAttempts.map((a, index) => {
                const id = a.attemptId;
                const dto = testDetails[id] || null;
                const expanded = expandedTestAttemptId === id;
                return (
                  <div
                    key={id}
                    className="border border-neutral-200 dark:border-neutral-700 rounded-xl p-4 bg-[rgb(var(--card))] tf-reveal-item"
                    style={{ "--tf-reveal-delay": `${(index % PAGE_SIZE) * 30}ms` }}
                    data-taskforge-automation-id={`test-attempt-${id}`}
                    data-taskforge-agent-role="solution-history-item"
                    data-taskforge-agent-state={a.passed ? 'accepted' : 'rejected'}
                    data-taskforge-agent-kind="test"
                  >
                    <div className="flex flex-col sm:flex-row sm:items-center sm:justify-between gap-2">
                      <div>
                        <div className="font-medium">{getSolutionTitle(a)}</div>
                        <div className="text-xs text-neutral-500 dark:text-neutral-400">{formatDateTime(a.submittedAt)} • попытка #{a.attemptNumber}</div>
                      </div>
                      <div className="flex gap-2 items-center">
                        <Badge intent={a.passed ? 'success' : 'danger'}>{a.scorePercent}%</Badge>
                        {a.allowReview === false ? <Badge intent="secondary">Просмотр скрыт</Badge> : null}
                        {a.allowReview !== false ? (
                          <Button
                            variant="primary"
                            onClick={() => handleToggleTestAttempt(a)}
                            data-taskforge-automation-id={`test-attempt-${id}-review`}
                            data-taskforge-agent-role="solution-history-action"
                            data-taskforge-agent-action={expanded ? 'hide-review' : 'show-review'}
                          >
                            {expanded ? 'Скрыть' : 'Просмотреть'}
                          </Button>
                        ) : null}
                      </div>
                    </div>
                    {expanded ? renderAttemptReview(dto) : null}
                  </div>
                );
              })}
            </div>
          </Card>
        ) : null}


        {tab === 'images' && displayedImageSolutions.length > 0 ? (
          <Card className="p-4 space-y-4">
            <div className="text-sm text-neutral-500 dark:text-neutral-400 mb-2">Всего решений по картинкам: {displayedImageSolutions.length}</div>
            <div className="space-y-6">
              {displayedImageSolutions.map((item, index) => {
                const id = rowId(item);
                const full = imageDetails[id] || null;
                const expanded = expandedImageId === id;
                const loadingDetails = expanded && imageDetailsLoading[id];
                const similarity = item.similarityPercent;
                const openResult = () => {
                  if (item.assignmentId) window.open(`/assignment/${item.assignmentId}/image-results?solutionId=${id}`, '_blank', 'noopener,noreferrer');
                };
                return (
                  <div
                    key={id}
                    className="border border-neutral-200 dark:border-neutral-700 rounded-xl p-4 bg-[rgb(var(--card))] tf-reveal-item"
                    style={{ "--tf-reveal-delay": `${(index % PAGE_SIZE) * 30}ms` }}
                    data-taskforge-automation-id={`image-solution-${id}`}
                    data-taskforge-agent-role="solution-history-item"
                    data-taskforge-agent-state={item.passed === true ? 'accepted' : item.passed === false ? 'rejected' : 'unknown'}
                    data-taskforge-agent-kind="image"
                  >
                    <div className="flex flex-col sm:flex-row sm:items-center sm:justify-between gap-2">
                      <div className="min-w-0">
                        <div className="font-medium">{getSolutionTitle(item)}</div>
                        <div className="text-xs text-neutral-500 dark:text-neutral-400">
                          {formatDateTime(getSolutionDate(item))} • {item.language || '—'}
                        </div>
                      </div>
                      <div className="flex flex-wrap gap-2 items-center">
                        {item.isTrial ? <Badge intent="secondary">Пробник</Badge> : null}
                        {item.passed === true ? <Badge intent="success">Пройдено</Badge> : null}
                        {item.passed === false ? <Badge intent="danger">Не пройдено</Badge> : null}
                        {typeof similarity === 'number' ? <Badge intent={item.passed ? 'success' : 'danger'}>{similarity}%</Badge> : null}
                        {item.assignmentId ? <Button variant="outline" onClick={openResult}>Открыть</Button> : null}
                        <Button
                          onClick={() => handleToggleImageSolution(id)}
                          disabled={loadingDetails}
                          data-taskforge-automation-id={`image-solution-${id}-details`}
                          data-taskforge-agent-role="solution-history-action"
                          data-taskforge-agent-action={expanded ? 'hide-details' : 'show-details'}
                        >
                          {expanded ? 'Скрыть' : 'Подробнее'}
                        </Button>
                      </div>
                    </div>
                    {loadingDetails ? <div className="mt-3 text-sm text-neutral-500 dark:text-neutral-400">Загружаю детали image-решения…</div> : null}
                    {expanded && !loadingDetails ? <ImageSolutionDetails solution={full || item} fallbackLanguage={item.language} /> : null}
                  </div>
                );
              })}
            </div>
          </Card>
        ) : null}


        {tab === 'math' && displayedMathAttempts.length > 0 ? (
          <Card className="p-4 space-y-4">
            <div className="text-sm text-neutral-500 dark:text-neutral-400 mb-2">Всего math-попыток: {displayedMathAttempts.length}</div>
            <div className="space-y-6">
              {displayedMathAttempts.map((a, index) => {
                const id = a.attemptId;
                const dto = mathDetails[id] || null;
                const expanded = expandedMathAttemptId === id;
                return (
                  <div
                    key={id}
                    className="border border-neutral-200 dark:border-neutral-700 rounded-xl p-4 bg-[rgb(var(--card))] tf-reveal-item"
                    style={{ "--tf-reveal-delay": `${(index % PAGE_SIZE) * 30}ms` }}
                    data-taskforge-automation-id={`math-attempt-${id}`}
                    data-taskforge-agent-role="solution-history-item"
                    data-taskforge-agent-state={a.passed ? 'accepted' : 'rejected'}
                    data-taskforge-agent-kind="math"
                  >
                    <div className="flex flex-col sm:flex-row sm:items-center sm:justify-between gap-2">
                      <div>
                        <div className="font-medium">{getSolutionTitle(a)}</div>
                        <div className="text-xs text-neutral-500 dark:text-neutral-400">{formatDateTime(a.submittedAt)} • попытка #{a.attemptNumber}</div>
                      </div>
                      <div className="flex gap-2 items-center flex-wrap">
                        <Badge intent={a.passed ? 'success' : 'danger'}>{a.scorePercent}%</Badge>
                        <Badge intent="secondary">{a.earnedScore}/{a.totalScore}</Badge>
                        {a.allowReview === false ? <Badge intent="secondary">Просмотр скрыт</Badge> : null}
                        {a.allowReview !== false ? (
                          <Button
                            variant="primary"
                            onClick={() => handleToggleMathAttempt(a)}
                            data-taskforge-automation-id={`math-attempt-${id}-review`}
                            data-taskforge-agent-role="solution-history-action"
                            data-taskforge-agent-action={expanded ? 'hide-review' : 'show-review'}
                          >
                            {expanded ? 'Скрыть' : 'Просмотреть'}
                          </Button>
                        ) : null}
                      </div>
                    </div>
                    {expanded ? <MathAttemptReview dto={dto} /> : null}
                  </div>
                );
              })}
            </div>
          </Card>
        ) : null}

        {hasMore && !failed ? (
          <div className="pt-2 flex justify-center">
            <Button variant="outline" onClick={loadMore} disabled={loading}>{loading ? 'Загрузка…' : 'Загрузить ещё'}</Button>
          </div>
        ) : null}
      </div>
    </>
  );
}
