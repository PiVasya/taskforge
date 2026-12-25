import { executionCaseLabel, solutionExecutionFailure } from '../../utils/executionOutcome';
import { ShortcutAnchor } from '../shortcuts/ShortcutControls';
import React, { useEffect, useMemo, useState } from 'react';
import { useLocation, useNavigate, useParams } from 'react-router-dom';
import { Card, Button, Badge } from '../../components/ui';
import { TaskTestSolve } from '../task-test';
import SqlTaskSolve from '../sql-task/SqlTaskSolve';
import { MathTaskSolve } from '../math-task';
import { useNotify } from '../../components/notify/NotifyProvider';
import StatementViewer from '../../components/tiptap/StatementViewer';
import { getAssignmentSolve } from '../../api/assignments';
import { getCodeSubmission, listCodeSubmissions, submitCodeSolution as submitCodeSolutionRequest, watchCodeSubmission } from '../../api/codeSolutions';
import { runImageCode } from '../../api/imageAssignments';
import { submitImageSolution } from '../../api/imageSolutions';
import { recordAssignmentActivityBatch, sendAssignmentActivityBeacon } from '../../api/assignmentActivity';
import { getApiErrorMessage } from '../../api/http';
import { Play, CheckCircle2, XCircle } from 'lucide-react';
import { useEditorUiSettings } from '../../contexts/UiSettingsContext';
import SolveDraftEditor from './components/SolveDraftEditor';
import SolveDraftLanguageSelect from './components/SolveDraftLanguageSelect';
import { useAssignmentNextNavigation } from './useAssignmentNextNavigation';
import { rememberCourseMapReturn } from '../course-assignments/courseMapCameraFocus';
import { useAuth } from '../../auth/AuthContext';
import AssignmentTaskConstraints from './components/AssignmentTaskConstraints';
import { getSolveDraftStore, getSolveDraftSnapshot, initializeSolveDraft, releaseSolveDraftStore } from './solveDraftStore';
import {
  ALL_LANGS,
  normalizeLang,
  parseAllowedLanguages,
  wait,
  useStableEvent,
  isPendingSolution,
  waitForSolutionVerdict,
  sameAssignmentId,
  createActivitySessionId,
  clampActivityText,
  hashActivityText,
  clipboardTextFromEvent,
  getSolutionCases,
  isCasePassed,
  getSolutionStatusKey,
  getSolutionOutput,
  getResultSummary,
  parsePolicyText,
  getSolutionPolicyUi,
} from './assignmentSolveSupport';
import {
  displayText,
  InputTextPreview,
  SolveSkeletonLines,
  SolvePart,
  AssignmentSolveHeader,
  NextAssignmentDock,
  SolveDraftActionDock,
  AssignmentFirstLoadSkeleton,
} from './components/AssignmentSolvePresentation';
import {
  displayRunnerText,
  isHiddenTestCase,
  buildImageTaskErrorText,
  imageReferenceUrlFromAssignment,
  imageTestCasesFromAssignment,
  buildImageTaskResponseText,
  hasImageResultPayload,
  normalizeImageTaskResult,
} from './imageTaskModel';
async function recoverRecentCodeSubmission(assignmentId, language, code, submitStartedAt) {
  const attempts = [0, 300, 900];
  for (const delayMs of attempts) {
    if (delayMs > 0) await wait(delayMs);
    try {
      const rows = await listCodeSubmissions(assignmentId);
      const match = (Array.isArray(rows) ? rows : []).find((row) => {
        const rowCode = String(row?.code ?? row?.submittedCode ?? '');
        const rowLanguage = normalizeLang(row?.language);
        const createdAt = Date.parse(row?.createdAtUtc || row?.submittedAt || row?.createdAt || '');
        const isRecent = !Number.isFinite(createdAt) || createdAt >= submitStartedAt - 5000;
        return rowCode === code && rowLanguage === normalizeLang(language) && isRecent;
      });
      if (match) return match;
    } catch {
      // Best-effort reconciliation after a transport/proxy failure. The original
      // submit error remains authoritative when no matching server-side row exists.
    }
  }
  return null;
}

function hasResolvedTestVerdict(testCase) {
  if (typeof testCase?.passed === 'boolean' || typeof testCase?.Passed === 'boolean') return true;
  const status = String(testCase?.status ?? testCase?.Status ?? '').trim().toLowerCase();
  return status !== '' && !['preparing', 'queued', 'running', 'pending', 'checking', 'inprogress', 'in_progress'].includes(status);
}

const HIDDEN_FAILURE_REVEAL_KEY = 'hidden-test-failure';
const TARGET_CHECK_PRESENTATION_MS = 2500;
const SUBMISSION_PROGRESS_STAGES = [
  { kind: 'received', label: 'Решение принято сервером' },
  { kind: 'claimed', label: 'Исполнитель забрал работу' },
  { kind: 'analyzing', label: 'Проверка безопасности решения' },
  { kind: 'compiling', label: 'Компиляция решения' },
  { kind: 'testing', label: 'Запущены тесты' },
];

export default function AssignmentSolvePage() {
  const { assignmentId } = useParams();
  return <AssignmentSolveScreen key={assignmentId} />;
}

function AssignmentSolveScreen() {
  const { assignmentId } = useParams();
  const nav = useNavigate();
  const location = useLocation();
  const { user } = useAuth();
  const notify = useNotify();
  const { codeSolveLayout } = useEditorUiSettings();

  const [a, setA] = useState(null);
  const [loading, setLoading] = useState(true);
  const [assignmentSwitching, setAssignmentSwitching] = useState(false);
  const [partLoading, setPartLoading] = useState({ shell: true, statement: true, tests: true });

  

  const draftStore = useMemo(() => getSolveDraftStore(assignmentId), [assignmentId]);
  const readDraft = React.useCallback(() => getSolveDraftSnapshot(assignmentId), [assignmentId]);

  const [submitting, setSubmitting] = useState(false);
  const [submitPhase, setSubmitPhase] = useState('idle');
  const [liveEvents, setLiveEvents] = useState([]);
  const [error, setError] = useState('');
  const [result, setResult] = useState(null);
  const [checkedDraftKey, setCheckedDraftKey] = useState('');
  const [testVerdictReveal, setTestVerdictReveal] = useState({ key: '', revealed: new Set() });
  const submissionStartedAtRef = React.useRef(0);
  const terminalResultReceivedAtRef = React.useRef(0);
  const hiddenTestFailed = result?.hiddenTestFailed === true || result?.result?.hiddenTestFailed === true;
  const canViewHiddenTests = a?.canEdit === true;
  const resultRevealKey = result
    ? [assignmentId, result?.id || result?.Id || result?.solutionId || result?.SolutionId || result?.createdAtUtc || result?.submittedAt || checkedDraftKey || 'current'].join(':')
    : '';
  const testVerdictQueueRef = React.useRef({
    key: '', queued: new Set(), waiting: [], cases: new Map(), revealed: new Set(),
    stopped: false, stepDelayMs: null, active: false, timerId: null,
  });

  useEffect(() => {
    if (!result) {
      const current = testVerdictQueueRef.current;
      if (current.timerId) window.clearTimeout(current.timerId);
      testVerdictQueueRef.current = {
        key: '', queued: new Set(), waiting: [], cases: new Map(), revealed: new Set(),
        stopped: false, stepDelayMs: null, active: false, timerId: null,
      };
      setTestVerdictReveal({ key: '', revealed: new Set() });
      return undefined;
    }

    const submissionPending = isPendingSolution(result);
    const finalCases = getSolutionCases(result);
    const fallbackCases = finalCases.length === 0 && !submissionPending && canViewHiddenTests
      ? (Array.isArray(result?.__liveTests) ? result.__liveTests : liveEvents.filter(event => event.kind === 'test')).map(event => ({
        testIndex: event.testIndex,
        passed: event.passed === true,
        status: event.passed === true ? 'Accepted' : 'Rejected',
      }))
      : [];
    const visibleCases = (finalCases.length > 0 ? finalCases : fallbackCases)
      .map((testCase, index) => ({ testCase, index }))
      .filter(({ testCase }) => canViewHiddenTests || !isHiddenTestCase(testCase))
      .filter(({ testCase }) => !submissionPending || hasResolvedTestVerdict(testCase));

    let queueState = testVerdictQueueRef.current;
    if (queueState.key !== resultRevealKey) {
      if (queueState.timerId) window.clearTimeout(queueState.timerId);
      queueState = {
        key: resultRevealKey, queued: new Set(), waiting: [], cases: new Map(), revealed: new Set(),
        stopped: false, stepDelayMs: null, active: false, timerId: null,
      };
      testVerdictQueueRef.current = queueState;
      setTestVerdictReveal({ key: resultRevealKey, revealed: new Set() });
    }

    const queuedCountBeforeUpdate = queueState.queued.size;
    if (!queueState.stopped) {
      visibleCases.forEach(({ testCase, index }) => {
        const testIndex = Number(testCase?.testIndex ?? testCase?.TestIndex ?? index + 1);
        queueState.cases.set(testIndex, testCase);
        if (queueState.queued.has(testIndex)) return;
        queueState.queued.add(testIndex);
        queueState.waiting.push(testIndex);
      });
      if (hiddenTestFailed && !canViewHiddenTests && !submissionPending && !queueState.queued.has(HIDDEN_FAILURE_REVEAL_KEY)) {
        queueState.queued.add(HIDDEN_FAILURE_REVEAL_KEY);
        queueState.waiting.push(HIDDEN_FAILURE_REVEAL_KEY);
      }
    }

    if (queueState.queued.size > queuedCountBeforeUpdate) {
      setTestVerdictReveal({ key: resultRevealKey, revealed: new Set(queueState.revealed) });
    }

    if (queueState.stepDelayMs === null && queueState.queued.size > 0) {
      const start = submissionStartedAtRef.current;
      const receivedAt = terminalResultReceivedAtRef.current || Date.now();
      const elapsedMs = start > 0 ? Math.max(0, receivedAt - start) : 0;
      queueState.stepDelayMs = Math.max(0, TARGET_CHECK_PRESENTATION_MS - elapsedMs) / queueState.queued.size;
    }

    const revealNext = () => {
      const current = testVerdictQueueRef.current;
      if (current.key !== resultRevealKey) return;
      const testIndex = current.waiting.shift();
      if (testIndex === undefined) {
        current.active = false;
        current.timerId = null;
        return;
      }
      current.revealed.add(testIndex);
      setTestVerdictReveal({ key: resultRevealKey, revealed: new Set(current.revealed) });
      const revealedCase = current.cases.get(testIndex);
      if (revealedCase && hasResolvedTestVerdict(revealedCase) && !isCasePassed(revealedCase)) {
        current.stopped = true;
        current.waiting = [];
      }
      if (current.waiting.length > 0) current.timerId = window.setTimeout(revealNext, current.stepDelayMs || 0);
      else {
        current.active = false;
        current.timerId = null;
      }
    };

    if (!queueState.active && queueState.waiting.length > 0) {
      queueState.active = true;
      queueState.timerId = window.setTimeout(revealNext, queueState.stepDelayMs || 0);
    }
    return undefined;
  }, [canViewHiddenTests, hiddenTestFailed, liveEvents, result, resultRevealKey]);

  useEffect(() => () => {
    const timerId = testVerdictQueueRef.current.timerId;
    if (timerId) window.clearTimeout(timerId);
  }, []);

  const revealedTestVerdicts = testVerdictReveal.key === resultRevealKey
    ? testVerdictReveal.revealed : new Set();
  const pendingResultCases = result ? isPendingSolution(result) : false;
  const rawResultCases = result ? getSolutionCases(result) : [];
  const liveFallbackResultCases = result && rawResultCases.length === 0 && !pendingResultCases && canViewHiddenTests
    ? (Array.isArray(result?.__liveTests) ? result.__liveTests : liveEvents.filter(event => event.kind === 'test')).map(event => ({
      testIndex: event.testIndex,
      passed: event.passed === true,
      status: event.passed === true ? 'Accepted' : 'Rejected',
    }))
    : [];
  const allResultCases = rawResultCases.length > 0 ? rawResultCases : liveFallbackResultCases;
  const resolvedVisibleResultCases = result
    ? allResultCases
      .map((testCase, index) => ({ testCase, index }))
      .filter(({ testCase }) => canViewHiddenTests || !isHiddenTestCase(testCase))
      .filter(({ testCase }) => !pendingResultCases || hasResolvedTestVerdict(testCase))
    : [];
  const hiddenFailureIsRevealable = !!result && hiddenTestFailed && !canViewHiddenTests && !pendingResultCases;
  const revealedResultCaseCount = resolvedVisibleResultCases.filter(({ testCase, index }) =>
    revealedTestVerdicts.has(Number(testCase?.testIndex ?? testCase?.TestIndex ?? index + 1))).length
    + (hiddenFailureIsRevealable && revealedTestVerdicts.has(HIDDEN_FAILURE_REVEAL_KEY) ? 1 : 0);
  const totalResultCaseCount = resolvedVisibleResultCases.length + (hiddenFailureIsRevealable ? 1 : 0);
  const testVerdictsAreRevealing = !!result && !pendingResultCases && totalResultCaseCount > 0
    && !testVerdictQueueRef.current.stopped && revealedResultCaseCount < totalResultCaseCount;
  const currentRevealKey = testVerdictQueueRef.current.key === resultRevealKey
    ? testVerdictQueueRef.current.waiting[0]
    : undefined;
  const currentRevealIsHiddenFailure = hiddenFailureIsRevealable && currentRevealKey === HIDDEN_FAILURE_REVEAL_KEY;

  const activitySessionIdRef = React.useRef('');
  const activityQueueRef = React.useRef([]);
  const activitySendingRef = React.useRef(false);
  const lastCodeActivityRef = React.useRef({ initialized: false, length: 0, at: 0 });
  const lastLanguageActivityRef = React.useRef('');
  const activityStatsRef = React.useRef({ startedAt: Date.now(), hiddenAt: 0, blurAt: 0, hiddenDurationMs: 0, blurDurationMs: 0 });
  const activitySeqRef = React.useRef(0);
  const latestActivityRef = React.useRef({ code: '', language: 'cpp', type: 'code-test' });
  const codeSolveLayoutRef = React.useRef(codeSolveLayout);
  codeSolveLayoutRef.current = codeSolveLayout;

  React.useEffect(() => {
    const rootCourseId = location.state?.courseMapRootId;
    const mapLocationKey = location.state?.courseMapEntryKey;
    if (!rootCourseId || !mapLocationKey || !assignmentId) return;
    rememberCourseMapReturn({
      userId: user?.id || user?.userId || user?.uuid,
      rootCourseId, mapLocationKey, assignmentId,
    });
  }, [assignmentId, location.state?.courseMapEntryKey, location.state?.courseMapRootId, user?.id, user?.userId, user?.uuid]);

  
  const [imgBusy, setImgBusy] = useState(false);
  const [imgError, setImgError] = useState('');
  const [imgCompare, setImgCompare] = useState(null); 
  const [imageInput, setImageInput] = useState('');

  
  const allowedLangs = useMemo(() => {
    
    
    const raw =
      a?.allowedLanguages ??
      a?.allowedLanguagesCsv ??
      a?.courseAllowedLanguages ??
      a?.course?.allowedLanguages ??
      null;

    const parsed = parseAllowedLanguages(raw);

    
    if (String(a?.type || '').trim() === 'image-test') {
      return parsed.length > 0 ? parsed : ['python', 'pascal', 'cpp'];
    }

    return parsed;
  }, [a]);

  
  const langsForSelect = useMemo(() => {
    if (!allowedLangs || allowedLangs.length === 0) return ALL_LANGS;

    
    const set = new Set(allowedLangs);
    return ALL_LANGS.filter(x => set.has(x.value));
  }, [allowedLangs]);

  useEffect(() => {
    if (!draftStore) return undefined;
    const syncDraftActivity = () => {
      const draft = draftStore.getSnapshot();
      latestActivityRef.current = { code: draft.code, language: draft.language, type: a?.type || 'code-test' };
    };
    syncDraftActivity();
    return draftStore.subscribe(syncDraftActivity);
  }, [a?.type, draftStore]);


  const flushActivity = React.useCallback((useBeacon = false) => {
    const events = activityQueueRef.current.splice(0, activityQueueRef.current.length);
    if (!assignmentId || events.length === 0) return;
    const payload = {
      sessionId: activitySessionIdRef.current || createActivitySessionId(assignmentId),
      events,
    };
    activitySessionIdRef.current = payload.sessionId;

    if (useBeacon) {
      sendAssignmentActivityBeacon(assignmentId, payload);
      return;
    }

    if (activitySendingRef.current) {
      activityQueueRef.current.unshift(...events);
      return;
    }

    activitySendingRef.current = true;
    recordAssignmentActivityBatch(assignmentId, payload)
      .catch(() => {})
      .finally(() => {
        activitySendingRef.current = false;
      });
  }, [assignmentId]);

  const queueActivity = React.useCallback((eventType, event = {}) => {
    if (!a?.id || a.activityEnabled === false || !sameAssignmentId(a.id, assignmentId)) return;
    if (!activitySessionIdRef.current) activitySessionIdRef.current = createActivitySessionId(assignmentId);
    const stats = activityStatsRef.current || {};
    const now = Date.now();
    const seq = activitySeqRef.current + 1;
    activitySeqRef.current = seq;
    const latest = latestActivityRef.current || {};
    activityQueueRef.current.push({
      eventType,
      eventUid: `${activitySessionIdRef.current}:${seq}`,
      sequence: seq,
      clientTime: new Date().toISOString(),
      language: event.language ?? latest.language ?? 'cpp',
      activeDurationMs: Math.max(0, now - (stats.startedAt || now) - (stats.hiddenDurationMs || 0) - (stats.blurDurationMs || 0)),
      hiddenDurationMs: Math.max(0, stats.hiddenDurationMs || 0),
      blurDurationMs: Math.max(0, stats.blurDurationMs || 0),
      ...event,
    });

    const important = ['assignment_closed', 'page_unloaded', 'submit_started', 'submit_finished', 'submit_failed', 'paste', 'visibility_hidden', 'window_blur', 'fullscreen_exit'];
    if (activityQueueRef.current.length >= 25 || important.includes(eventType)) {
      flushActivity(false);
    }
  }, [a?.id, a?.activityEnabled, assignmentId, flushActivity]);

  useEffect(() => {
    if (!a?.id || a.activityEnabled === false || !sameAssignmentId(a.id, assignmentId)) return undefined;
    activitySessionIdRef.current = createActivitySessionId(assignmentId);
    activityStatsRef.current = { startedAt: Date.now(), hiddenAt: 0, blurAt: 0, hiddenDurationMs: 0, blurDurationMs: 0 };
    activitySeqRef.current = 0;
    lastCodeActivityRef.current = { initialized: false, length: latestActivityRef.current.code.length, at: Date.now() };
    lastLanguageActivityRef.current = latestActivityRef.current.language;
    const activityQueue = activityQueueRef.current;
    queueActivity('assignment_opened', {
      codeLength: latestActivityRef.current.code.length,
      payload: { type: latestActivityRef.current.type || 'code-test', layout: codeSolveLayoutRef.current },
    });

    const timer = window.setInterval(() => flushActivity(false), 10000);
    return () => {
      window.clearInterval(timer);
      const latest = latestActivityRef.current || { code: '', language: 'cpp', type: 'code-test' };
      const closeNow = Date.now();
      if (activityStatsRef.current.hiddenAt) {
        activityStatsRef.current.hiddenDurationMs += Math.max(0, closeNow - activityStatsRef.current.hiddenAt);
        activityStatsRef.current.hiddenAt = 0;
      }
      if (activityStatsRef.current.blurAt) {
        activityStatsRef.current.blurDurationMs += Math.max(0, closeNow - activityStatsRef.current.blurAt);
        activityStatsRef.current.blurAt = 0;
      }
      const seq = activitySeqRef.current + 1;
      activitySeqRef.current = seq;
      activityQueue.push({
        eventType: 'assignment_closed',
        eventUid: `${activitySessionIdRef.current}:${seq}`,
        sequence: seq,
        clientTime: new Date().toISOString(),
        language: latest.language,
        codeLength: latest.code.length,
        codeHash: hashActivityText(latest.code),
        activeDurationMs: Math.max(0, Date.now() - (activityStatsRef.current.startedAt || Date.now()) - (activityStatsRef.current.hiddenDurationMs || 0) - (activityStatsRef.current.blurDurationMs || 0)),
        hiddenDurationMs: Math.max(0, activityStatsRef.current.hiddenDurationMs || 0),
        blurDurationMs: Math.max(0, activityStatsRef.current.blurDurationMs || 0),
        payload: { type: latest.type || 'code-test' },
      });
      flushActivity(true);
    };
  }, [a?.id, a?.activityEnabled, assignmentId, queueActivity, flushActivity]);

  useEffect(() => {
    if (!a?.id || a.activityEnabled === false) return undefined;

    const onVisibility = () => {
      const stats = activityStatsRef.current;
      if (document.visibilityState === 'hidden') {
        stats.hiddenAt = Date.now();
      } else if (stats.hiddenAt) {
        stats.hiddenDurationMs += Math.max(0, Date.now() - stats.hiddenAt);
        stats.hiddenAt = 0;
      }
      const latest = latestActivityRef.current;
      queueActivity(document.visibilityState === 'hidden' ? 'visibility_hidden' : 'visibility_visible', {
        codeLength: latest.code.length,
        codeHash: hashActivityText(latest.code),
        language: latest.language,
        payload: { visibilityState: document.visibilityState },
      });
    };
    const onBlur = () => {
      activityStatsRef.current.blurAt = Date.now();
      const latest = latestActivityRef.current;
      queueActivity('window_blur', { codeLength: latest.code.length, codeHash: hashActivityText(latest.code), language: latest.language });
    };
    const onFocus = () => {
      const stats = activityStatsRef.current;
      if (stats.blurAt) {
        stats.blurDurationMs += Math.max(0, Date.now() - stats.blurAt);
        stats.blurAt = 0;
      }
      const latest = latestActivityRef.current;
      queueActivity('window_focus', { codeLength: latest.code.length, codeHash: hashActivityText(latest.code), language: latest.language });
    };
    const onCopy = (event) => {
      const sample = clipboardTextFromEvent(event);
      const latest = latestActivityRef.current;
      queueActivity('copy', { textLength: sample.length, textHash: hashActivityText(sample), textSample: clampActivityText(sample), codeLength: latest.code.length, codeHash: hashActivityText(latest.code), language: latest.language });
    };
    const onCut = (event) => {
      const sample = clipboardTextFromEvent(event);
      const latest = latestActivityRef.current;
      queueActivity('cut', { textLength: sample.length, textHash: hashActivityText(sample), textSample: clampActivityText(sample), codeLength: latest.code.length, codeHash: hashActivityText(latest.code), language: latest.language });
    };
    const onPaste = (event) => {
      const sample = clipboardTextFromEvent(event);
      const latest = latestActivityRef.current;
      queueActivity('paste', { textLength: sample.length, textHash: hashActivityText(sample), textSample: clampActivityText(sample), codeLength: latest.code.length, codeHash: hashActivityText(latest.code), codeSample: clampActivityText(latest.code), language: latest.language });
    };
    const onFullscreen = () => {
      const latest = latestActivityRef.current;
      queueActivity(document.fullscreenElement ? 'fullscreen_enter' : 'fullscreen_exit', { codeLength: latest.code.length, codeHash: hashActivityText(latest.code), language: latest.language });
    };
    const onBeforeUnload = () => {
      const closeNow = Date.now();
      if (activityStatsRef.current.hiddenAt) {
        activityStatsRef.current.hiddenDurationMs += Math.max(0, closeNow - activityStatsRef.current.hiddenAt);
        activityStatsRef.current.hiddenAt = 0;
      }
      if (activityStatsRef.current.blurAt) {
        activityStatsRef.current.blurDurationMs += Math.max(0, closeNow - activityStatsRef.current.blurAt);
        activityStatsRef.current.blurAt = 0;
      }
      const seq = activitySeqRef.current + 1;
      activitySeqRef.current = seq;
      activityQueueRef.current.push({
        eventType: 'page_unloaded',
        eventUid: `${activitySessionIdRef.current}:${seq}`,
        sequence: seq,
        clientTime: new Date().toISOString(),
        language: latestActivityRef.current.language,
        codeLength: latestActivityRef.current.code.length,
        codeHash: hashActivityText(latestActivityRef.current.code),
        activeDurationMs: Math.max(0, Date.now() - (activityStatsRef.current.startedAt || Date.now()) - (activityStatsRef.current.hiddenDurationMs || 0) - (activityStatsRef.current.blurDurationMs || 0)),
        hiddenDurationMs: Math.max(0, activityStatsRef.current.hiddenDurationMs || 0),
        blurDurationMs: Math.max(0, activityStatsRef.current.blurDurationMs || 0),
      });
      flushActivity(true);
    };

    document.addEventListener('visibilitychange', onVisibility);
    window.addEventListener('blur', onBlur);
    window.addEventListener('focus', onFocus);
    document.addEventListener('copy', onCopy);
    document.addEventListener('cut', onCut);
    document.addEventListener('paste', onPaste);
    document.addEventListener('fullscreenchange', onFullscreen);
    window.addEventListener('beforeunload', onBeforeUnload);

    return () => {
      document.removeEventListener('visibilitychange', onVisibility);
      window.removeEventListener('blur', onBlur);
      window.removeEventListener('focus', onFocus);
      document.removeEventListener('copy', onCopy);
      document.removeEventListener('cut', onCut);
      document.removeEventListener('paste', onPaste);
      document.removeEventListener('fullscreenchange', onFullscreen);
      window.removeEventListener('beforeunload', onBeforeUnload);
    };
  }, [a?.id, a?.activityEnabled, queueActivity, flushActivity]);

  useEffect(() => {
    if (!a?.id || !draftStore) return undefined;
    let previous = draftStore.getSnapshot();
    latestActivityRef.current = { code: previous.code, language: previous.language, type: a?.type || 'code-test' };
    lastCodeActivityRef.current = { initialized: true, length: previous.code.length, at: Date.now() };
    lastLanguageActivityRef.current = previous.language;

    return draftStore.subscribe(() => {
      const draft = draftStore.getSnapshot();
      const now = Date.now();
      latestActivityRef.current = { code: draft.code, language: draft.language, type: a?.type || 'code-test' };

      if (draft.code !== previous.code) {
        const last = lastCodeActivityRef.current;
        const delta = draft.code.length - last.length;
        if (Math.abs(delta) >= 200 || now - last.at >= 5000) {
          queueActivity('code_changed_aggregate', {
            codeLength: draft.code.length,
            codeDelta: delta,
            codeHash: hashActivityText(draft.code),
            codeSample: Math.abs(delta) >= 500 ? clampActivityText(draft.code) : undefined,
            payload: { layout: codeSolveLayout },
          });
          lastCodeActivityRef.current = { initialized: true, length: draft.code.length, at: now };
        }
        if (result && checkedDraftKey && `${draft.language}\n${draft.code}` !== checkedDraftKey) {
          setResult(null);
          setCheckedDraftKey('');
        }
      }

      if (draft.language !== previous.language) {
        queueActivity('language_changed', { payload: { from: previous.language, to: draft.language }, language: draft.language });
        lastLanguageActivityRef.current = draft.language;
      }
      previous = draft;
    });
  }, [a?.id, a?.type, checkedDraftKey, codeSolveLayout, draftStore, queueActivity, result]);

  useEffect(() => {
    let alive = true;
    const controller = new AbortController();
    setA(null);
    setLoading(true);
    setAssignmentSwitching(true);
    setPartLoading({ shell: true, statement: true, tests: true });
    setError('');
    setResult(null);
    setCheckedDraftKey('');
    setSubmitPhase('idle');
    setImgError('');
    setImgCompare(null);
    setImageInput('');
    (async () => {
      try {
        const shell = await getAssignmentSolve(assignmentId, { signal: controller.signal });
        if (!alive || controller.signal.aborted) return;
        if (!sameAssignmentId(shell?.id, assignmentId)) throw new Error('Invalid assignment response');
        const defaultLangFromApi = normalizeLang(shell?.language || shell?.defaultLanguage) || 'cpp';
        const parsedAllowed = parseAllowedLanguages(
          shell?.allowedLanguages ??
          shell?.courseAllowedLanguages ??
          shell?.course?.allowedLanguages
        );
        const effectiveAllowed = (String(shell?.type || '').trim() === 'image-test')
          ? (parsedAllowed.length > 0 ? parsedAllowed : ['pascal','cpp'])
          : parsedAllowed;

        let nextLang = defaultLangFromApi;
        if (effectiveAllowed.length > 0 && !effectiveAllowed.includes(nextLang)) {
          nextLang = effectiveAllowed[0];
        }

        const initializedDraft = initializeSolveDraft(assignmentId, {
          code: typeof shell?.starterCode === 'string' ? shell.starterCode : '',
          language: nextLang,
        });
        const persistedLang = normalizeLang(initializedDraft.language);
        if (effectiveAllowed.length > 0 && !effectiveAllowed.includes(persistedLang)) {
          draftStore?.setLanguage(effectiveAllowed[0]);
        }
        setA({
          ...shell,
          description: typeof shell?.description === 'string' ? shell.description : '',
          tests: shell?.tests ?? shell?.testCases ?? [],
          testCases: shell?.testCases ?? shell?.tests ?? [],
        });
      } catch (e) {
        if (alive && !controller.signal.aborted) {
          const msg = getApiErrorMessage(e, 'Не удалось загрузить задание');
          setError(msg);
          notify.error(msg);
        }
      } finally {
        if (alive && !controller.signal.aborted) {
          setLoading(false);
          setAssignmentSwitching(false);
          setPartLoading({ shell: false, statement: false, tests: false });
        }
      }
    })();
    return () => { alive = false; controller.abort(); };
  }, [assignmentId, draftStore, notify]);

  useEffect(() => () => releaseSolveDraftStore(assignmentId), [assignmentId]);

  const {
    nextOptions,
    nextNavigationLoading,
    refreshProgression,
    goNextAssignment,
  } = useAssignmentNextNavigation({ assignment: a, assignmentId });

  const resetSolveUi = React.useCallback(() => {
    setResult(null);
    setCheckedDraftKey('');
    setSubmitPhase('idle');
    setError('');
    setImgError('');
    setImgCompare(null);
  }, []);

  
  
  useEffect(() => {
    if (!allowedLangs || allowedLangs.length === 0 || !draftStore) return;
    const currentLanguage = draftStore.getSnapshot().language;
    if (!allowedLangs.includes(currentLanguage)) draftStore.setLanguage(allowedLangs[0]);
  }, [allowedLangs, draftStore]);

  const onSubmit = async () => {
    const { code, language } = readDraft();
    if (!code.trim()) {
      notify.warn('Введите код перед отправкой');
      return;
    }
    setSubmitting(true);
    setSubmitPhase('submitting');
    setError('');
    setResult({ status: 'Preparing', isPending: true });
    setLiveEvents([]);
    setCheckedDraftKey('');
    requestAnimationFrame(() => document.getElementById('solution-check-result')?.scrollIntoView({ behavior: 'smooth', block: 'start' }));
    queueActivity('submit_started', {
      codeLength: code.length,
      codeHash: hashActivityText(code),
      codeSample: clampActivityText(code),
      fullCode: code,
      textLength: code.length,
      payload: { type: 'code-test' },
      language,
    });

    try {
      const submitStartedAt = Date.now();
      submissionStartedAtRef.current = submitStartedAt;
      terminalResultReceivedAtRef.current = 0;
      let r;
      try {
        r = await submitCodeSolutionRequest(assignmentId, { language, code });
      } catch (submitError) {
        const status = Number(submitError?.response?.status || 0);
        if (submitError?.response && status < 500) throw submitError;
        r = await recoverRecentCodeSubmission(assignmentId, language, code, submitStartedAt);
        if (!r) throw submitError;
        notify.info('Связь с ответом прервалась, но решение уже принято сервером. Результат восстановлен.');
      }
      let solutionId = r?.id || r?.Id || r?.solutionId || r?.SolutionId || null;
      let timedOut = false;
      setResult(r);
      setSubmitPhase(isPendingSolution(r) ? 'queued' : 'final');

      let liveFinal = null;
      let observedLiveEvents = [];
      if (solutionId) {
        try {
          liveFinal = await watchCodeSubmission(solutionId, event => {
            if (!observedLiveEvents.some(item => item.sequence === event.sequence && item.kind === event.kind)) {
              observedLiveEvents = [...observedLiveEvents, event];
              setLiveEvents(observedLiveEvents);
            }
            if (['claimed', 'analyzing', 'compiling', 'testing', 'test'].includes(event.kind)) setSubmitPhase('running');
          });
          if (liveFinal) {
            const detailedResult = await getCodeSubmission(assignmentId, solutionId, { waitMs: 20000 });
            if (detailedResult && !isPendingSolution(detailedResult)) r = detailedResult;
            const passed = liveFinal.passedAllTests === true;
            r = {
              ...r,
              status: liveFinal.status || r?.status,
              verdict: liveFinal.status || r?.verdict,
              score: liveFinal.score ?? r?.score,
              isPending: false,
              passedAllTests: passed,
              passedAll: passed,
              __liveTests: true,
            };
          }
        } catch {
          // Keep the durable status read as a fallback if the event stream is unavailable.
          if (isPendingSolution(r)) {
            const pollResult = await waitForSolutionVerdict(assignmentId, solutionId, {
              maxAttempts: 18,
              onUpdate: (latest) => {
                const status = String(latest?.status || latest?.verdict || '').trim().toLowerCase();
                if (status === 'running') setSubmitPhase('running');
                else if (isPendingSolution(latest)) setSubmitPhase('queued');
              },
            });
            if (pollResult?.solution) {
              r = pollResult.solution;
              solutionId = r?.id || r?.Id || solutionId;
            }
            timedOut = pollResult?.timedOut === true && isPendingSolution(r);
          }
        }
      }
      setSubmitPhase(timedOut ? 'timeout' : 'final');
      if (!isPendingSolution(r) && !terminalResultReceivedAtRef.current) terminalResultReceivedAtRef.current = Date.now();

      const cases = getSolutionCases(r);
      const liveTests = observedLiveEvents.filter(event => event.kind === 'test');
      const statusKey = getSolutionStatusKey(r);
      const explicitPassedAll = r?.passedAllTests === true || r?.passedAll === true || r?.PassedAllTests === true || r?.PassedAll === true;
      const explicitFailed = r?.passedAllTests === false || r?.passedAll === false || r?.PassedAllTests === false || r?.PassedAll === false;
      const allOk = explicitFailed
        ? false
        : explicitPassedAll || statusKey === 'accepted' || (cases.length > 0 && cases.every(isCasePassed));

      const nextResult = { ...r, __liveTests: liveFinal ? liveTests : r?.__liveTests, __allPassed: allOk };
      queueActivity('submit_finished', {
        codeLength: code.length,
        codeHash: hashActivityText(code),
        codeSample: clampActivityText(code),
        fullCode: code,
        textLength: code.length,
        submissionId: solutionId || null,
        payload: { status: statusKey || null, passed: allOk, timedOut: !!timedOut },
        language,
      });
      setCheckedDraftKey(`${language}\n${code}`);
      setResult(nextResult);
      try { localStorage.setItem(`results:${assignmentId}`, JSON.stringify({ result: nextResult })); } catch {}
      if (timedOut || isPendingSolution(r)) {
        notify.info('Проверка ещё выполняется. Код остался на странице, результат обновится здесь и в «Моих решениях».');
      } else if (allOk) {
        refreshProgression();
        notify.success('Все тесты пройдены!');
      } else {
        const policyInfo = getSolutionPolicyUi(nextResult);
        if (policyInfo?.kind === 'platform') {
          notify.error('Решение отклонено системой безопасности. Уберите запрещённые системные возможности.');
        } else if (policyInfo) {
          const short = policyInfo.bullets?.[0] ? `: ${policyInfo.bullets[0]}` : '';
          notify.error(`Отклонено по правилам задания${short}`);
        } else if (r?.compileError || statusKey === 'compileerror') {
          notify.error('Ошибка компиляции');
        } else if (solutionExecutionFailure(statusKey)) {
          notify.error(solutionExecutionFailure(statusKey).title);
        } else if (statusKey === 'notestsconfigured') {
          notify.error('Для задания не настроены тесты');
        } else if (statusKey === 'judgeunavailable') {
          notify.error('Система проверки временно недоступна');
        } else {
          notify.error('Не все тесты пройдены');
        }
      }
    } catch (e) {
      const msg = getApiErrorMessage(e, 'Не удалось отправить решение');
      queueActivity('submit_failed', {
        codeLength: code.length,
        codeHash: hashActivityText(code),
        codeSample: clampActivityText(code),
        fullCode: code,
        textLength: code.length,
        payload: { message: msg },
        language,
      });
      setSubmitPhase('error');
      setResult(null);
      setError(msg);
      notify.error(msg);
    } finally {
      flushActivity(false);
      setSubmitting(false);
    }
  };
  const submitCodeSolution = useStableEvent(onSubmit);

  const policyUi = getSolutionPolicyUi(result);

  const submitMessage = ({
    submitting: 'Отправляю решение…',
    queued: 'Решение поставлено в очередь проверки',
    running: 'Исполнитель проверяет решение…',
    timeout: 'Проверка ещё выполняется. Результат появится в «Моих решениях».',
    final: result?.__allPassed ? 'Проверка завершена: все тесты пройдены' : 'Проверка завершена',
    error: 'Ошибка отправки решения',
  })[submitPhase] || '';

  const renderSubmitState = () => {
    const text = ({
      submitting: 'Отправляю решение…',
      queued: 'Решение поставлено в очередь проверки…',
      running: 'Исполнитель проверяет решение…',
      timeout: 'Проверка ещё выполняется. Страница результатов обновится автоматически.',
      final: result?.__allPassed ? 'Готово: решение принято.' : 'Проверка завершена.',
      error: error || 'Ошибка отправки',
    })[submitPhase] || '';
    if (!text || submitPhase === 'idle') return null;
    const danger = submitPhase === 'error';
    const success = submitPhase === 'final' && result?.__allPassed;
    const tone = danger ? 'danger' : success ? 'success' : 'info';
    return (
      <div
        className={`solve-tone-panel is-${tone} rounded-xl px-3 py-2 text-sm`}
        data-taskforge-automation-id="solution-submit-state"
        data-taskforge-agent-role="solution-status"
        data-taskforge-agent-state={submitPhase === 'final' ? (result?.__allPassed ? 'accepted' : 'rejected') : submitPhase}
      >
        {text}
      </div>
    );
  };

  const renderSolutionResultCard = () => {
    if (!result) return null;

    const cases = allResultCases
      .map((testCase, index) => ({ testCase, index }))
      .filter(({ testCase }) => canViewHiddenTests || !isHiddenTestCase(testCase));
    const visibleCases = cases.filter(({ testCase, index }) => {
      const testIndex = Number(testCase.testIndex ?? testCase.TestIndex ?? index + 1);
      return revealedTestVerdicts.has(testIndex) || currentRevealKey === testIndex;
    });
    const hiddenFailureRevealed = hiddenFailureIsRevealable && revealedTestVerdicts.has(HIDDEN_FAILURE_REVEAL_KEY);
    const summary = getResultSummary(result);
    const output = getSolutionOutput(result);
    const pending = isPendingSolution(result);
    const progressEvents = liveEvents.filter(event => ['received', 'claimed', 'analyzing', 'compiling', 'testing'].includes(event.kind));
    const observedStageIndex = progressEvents.reduce((latest, event) => Math.max(
      latest,
      SUBMISSION_PROGRESS_STAGES.findIndex(stage => stage.kind === event.kind),
    ), -1);
    const fallbackStageIndex = submitPhase === 'submitting' ? -1 : submitPhase === 'queued' ? 0 : submitPhase === 'running' ? 1 : -1;
    const activeProgressIndex = !pending && !testVerdictsAreRevealing
      ? SUBMISSION_PROGRESS_STAGES.length
      : Math.max(observedStageIndex, fallbackStageIndex, testVerdictsAreRevealing ? SUBMISSION_PROGRESS_STAGES.length - 1 : -1);
    const claimedProgressEvent = progressEvents.find(event => event.kind === 'claimed');
    const runnerCode = claimedProgressEvent?.nodeCode && !['XX', 'EX'].includes(claimedProgressEvent.nodeCode)
      ? String(claimedProgressEvent.nodeCode).toUpperCase()
      : '';
    const solutionId = result?.id || result?.Id || result?.solutionId || result?.SolutionId || null;
    const resultUrl = `/assignment/${assignmentId}/results${solutionId ? `?solutionId=${encodeURIComponent(solutionId)}` : ''}`;

    const displaySummary = testVerdictsAreRevealing
      ? { title: 'Результат получен', description: 'Показываю тесты по одному.', tone: 'info' }
      : summary;
    const tone = ['success', 'danger', 'info'].includes(displaySummary.tone) ? displaySummary.tone : 'info';

    return (
      <Card
        id="solution-check-result"
        className={`solve-result-card is-${tone} scroll-mt-24`}
        data-taskforge-automation-id="solution-status"
        data-taskforge-agent-role="solution-status"
        data-taskforge-agent-state={pending ? "running" : result?.__allPassed ? "accepted" : "rejected"}
      >
        <div className="flex flex-col gap-4">
          <div className="flex flex-col gap-3 md:flex-row md:items-start md:justify-between">
            <div>
              <div className="flex items-center gap-2 flex-wrap">
                <span className={`solve-result-badge is-${tone} rounded-full px-3 py-1 text-xs font-semibold`}>
                  {pending && submitPhase === 'submitting' ? 'Отправляем решение' : pending && submitPhase === 'running' ? 'Решение проверяется' : displaySummary.title}
                </span>
              </div>
              <div className="solve-muted-copy solve-result-summary-copy mt-2 text-sm">{pending && submitPhase === 'submitting' ? 'Ожидаем ответа сервера.' : pending && submitPhase === 'running' ? 'Исполнитель проверяет решение.' : displaySummary.description}</div>
            </div>
            {solutionId ? (
              <ShortcutAnchor shortcut="results" href={resultUrl} target="_blank" rel="noreferrer" className="btn-outline shrink-0">
                Открыть подробно
              </ShortcutAnchor>
            ) : null}
          </div>

          {policyUi ? (
            <div className="solve-policy-panel rounded-2xl p-4 text-sm">
              <div className="solve-policy-title font-semibold mb-2">{policyUi.title}</div>
              <ul className="solve-policy-list list-disc pl-5 space-y-1">
                {(policyUi.bullets || []).slice(0, 8).map((item, idx) => (
                  <li key={idx}>{item}</li>
                ))}
              </ul>
              {policyUi.hitLines?.length ? (
                <div className="solve-policy-hit-lines mt-3 rounded-xl p-3 text-xs whitespace-pre-wrap">
                  {policyUi.hitLines.map((x) => `• ${x}`).join('\n')}
                </div>
              ) : null}
            </div>
          ) : null}

          {(output.message || output.stdout || output.stderr) ? (
            <div className="grid gap-3">
              {output.message && !policyUi && !(pending && submitPhase === 'running') ? (
                <div className="solve-output-panel rounded-2xl p-3 text-sm">
                  {displayRunnerText(output.message)}
                </div>
              ) : null}
              {output.stdout ? (
                <div>
                  <div className="text-xs text-neutral-500 mb-1">stdout</div>
                  <pre className="solve-output-panel rounded-2xl p-3 text-xs whitespace-pre-wrap overflow-x-auto">
                    {displayText(output.stdout)}
                  </pre>
                </div>
              ) : null}
              {output.stderr && !policyUi ? (
                <div>
                  <div className="text-xs text-neutral-500 mb-1">stderr / compile error</div>
                  <pre className="solve-output-panel is-error rounded-2xl p-3 text-xs whitespace-pre-wrap overflow-x-auto">
                    {displayRunnerText(output.stderr)}
                  </pre>
                </div>
              ) : null}
            </div>
          ) : null}

          <div id="solution-tests-result" className="space-y-3 scroll-mt-24">
            <div className="font-semibold">Результаты тестов</div>
            <div className="solve-progress" aria-label="Этапы проверки" aria-live="off" role="list">
              {SUBMISSION_PROGRESS_STAGES.map((stage, index) => {
                const state = index < activeProgressIndex ? 'complete' : index === activeProgressIndex ? 'active' : 'upcoming';
                const label = stage.kind === 'claimed' && runnerCode ? `${stage.label}: ${runnerCode}` : stage.label;
                return (
                  <div
                    key={stage.kind}
                    className={`solve-progress-step is-${state}`}
                    role="listitem"
                    aria-current={state === 'active' ? 'step' : undefined}
                  >
                    <CheckCircle2 size={16} aria-hidden="true" />
                    <span className="solve-progress-label">{stage.label}</span>
                    <span className="solve-progress-node" aria-hidden={!runnerCode || stage.kind !== 'claimed'}>
                      {stage.kind === 'claimed' ? runnerCode : '\u00a0'}
                    </span>
                    {state === 'active' && <span className="sr-only" role="status" aria-live="polite">{label}</span>}
                  </div>
                );
              })}
            </div>
            {visibleCases.length > 0 || currentRevealIsHiddenFailure || hiddenFailureRevealed ? <>{visibleCases.map(({ testCase: c, index: i }) => {
              const passed = isCasePassed(c);
              const testIndex = Number(c.testIndex ?? c.TestIndex ?? i + 1);
              const verdictRevealed = revealedTestVerdicts.has(testIndex);
              const expectedText = c.expected ?? c.expectedOutput ?? c.ExpectedOutput ?? '';
              const actualText = c.actual ?? c.actualOutput ?? c.ActualOutput ?? '';
              const hasExpectedText = c.expected != null || c.expectedOutput != null || c.ExpectedOutput != null;
              const hasActualText = c.actual != null || c.actualOutput != null || c.ActualOutput != null;
              const hasInputText = c.input != null || c.Input != null;
              const inputText = hasInputText ? (c.input ?? c.Input) : '';
              const errorText = c.compileStderr || c.stderr || c.error || '';
              const casePolicy = parsePolicyText(errorText);
              const hasTestDetails = hasInputText || hasExpectedText || hasActualText || errorText
                || c.referenceUrl || c.ReferenceUrl || c.expectedUrl || c.submittedUrl || c.SubmittedUrl || c.actualUrl
                || typeof (c.similarityPercent ?? c.SimilarityPercent ?? c.similarity) === 'number';
              return (
                <div key={`${result?.id || result?.solutionId || checkedDraftKey || 'solution'}-case-${c.testIndex ?? i}`} className={`solve-test-case-reveal solve-test-case-panel rounded-2xl p-3${isHiddenTestCase(c) ? ' is-hidden-test' : ''}`}>
                  <div className="flex min-h-7 items-center justify-between gap-3">
                    <div className="flex items-center gap-2">
                      <div className="text-sm font-medium">Тест #{c.testIndex ?? i + 1}</div>
                      {isHiddenTestCase(c) && <Badge intent="warning">Скрытый тест</Badge>}
                    </div>
                    <span className={"solve-test-verdict " + (verdictRevealed ? (passed ? 'is-passed' : 'is-failed') : 'is-waiting') + " rounded-full px-2 py-0.5 text-xs"}>
                      {verdictRevealed ? executionCaseLabel(c, passed) : 'Проверяется'}
                    </span>
                  </div>

                  {hasTestDetails ? (
                    <details className="solve-test-case-details" open={verdictRevealed && !passed}>
                      <summary>{verdictRevealed && !passed ? 'Данные проваленного теста' : 'Показать данные теста'}</summary>
                      <div className="solve-test-case-details-body">
                        {hasInputText ? (
                          <div>
                            <div className="text-xs text-neutral-500 mb-1">Ввод</div>
                            <InputTextPreview value={inputText} />
                          </div>
                        ) : null}

                        {hasExpectedText ? (
                          <div>
                            <div className="text-xs text-neutral-500 mb-1">Ожидаемый вывод</div>
                            <pre className="whitespace-pre-wrap text-sm">{expectedText === '' ? '(пусто)' : displayText(expectedText)}</pre>
                          </div>
                        ) : null}

                        {hasActualText ? (
                          <div>
                            <div className="text-xs text-neutral-500 mb-1">Фактически</div>
                            <pre className="whitespace-pre-wrap text-sm">{actualText === '' ? '(пусто)' : displayText(actualText)}</pre>
                          </div>
                        ) : null}

                        {(c.referenceUrl || c.ReferenceUrl || c.expectedUrl || c.submittedUrl || c.SubmittedUrl || c.actualUrl) ? (
                          <div className="grid sm:grid-cols-2 gap-3">
                            {(c.referenceUrl || c.ReferenceUrl || c.expectedUrl) ? (
                              <div>
                                <div className="text-xs text-neutral-500 mb-1">Ожидаемая картинка</div>
                                <img className="max-h-56 rounded-xl border border-white/10 bg-white object-contain" src={c.referenceUrl || c.ReferenceUrl || c.expectedUrl} alt={`expected-${i + 1}`} />
                              </div>
                            ) : null}
                            {(c.submittedUrl || c.SubmittedUrl || c.actualUrl) ? (
                              <div>
                                <div className="text-xs text-neutral-500 mb-1">Полученная картинка</div>
                                <img className="max-h-56 rounded-xl border border-white/10 bg-white object-contain" src={c.submittedUrl || c.SubmittedUrl || c.actualUrl} alt={`actual-${i + 1}`} />
                              </div>
                            ) : null}
                          </div>
                        ) : null}

                        {typeof (c.similarityPercent ?? c.SimilarityPercent ?? c.similarity) === 'number' ? (
                          <div className="text-xs text-neutral-400">
                            Схожесть: {Math.round(c.similarityPercent ?? c.SimilarityPercent ?? c.similarity)}% · порог: {Math.round(c.thresholdPercent ?? c.ThresholdPercent ?? c.threshold ?? 0)}%
                          </div>
                        ) : null}

                        {errorText && !casePolicy ? (
                          <div>
                            <div className="text-xs text-neutral-500 mb-1">Ошибки</div>
                            <pre className="solve-error-output whitespace-pre-wrap text-xs">{displayRunnerText(errorText)}</pre>
                          </div>
                        ) : null}
                      </div>
                    </details>
                  ) : null}

                  {verdictRevealed && !passed ? (
                    <div className="solve-test-failure-note solve-error-output mt-2 rounded-xl p-3 text-sm">
                      Что-то не так: тест не пройден. Сравните ожидаемый и фактический вывод.
                    </div>
                  ) : null}
                </div>
              );
            })}
            {currentRevealIsHiddenFailure || hiddenFailureRevealed ? (
              <div className="solve-test-case-panel is-hidden-test rounded-2xl p-3" role="status">
                <div className="flex items-center justify-between gap-3">
                  <div className="text-sm font-medium">Скрытый тест</div>
                  <span className={`solve-test-verdict rounded-full px-2 py-0.5 text-xs ${hiddenFailureRevealed ? 'is-failed' : 'is-waiting'}`}>
                    {hiddenFailureRevealed ? 'Не пройден' : 'Проверяется'}
                  </span>
                </div>
                <div className={`solve-hidden-failure-copy solve-error-output${hiddenFailureRevealed ? ' is-revealed' : ''}`} aria-hidden={!hiddenFailureRevealed}>
                  Что-то не так: решение не прошло один из скрытых тестов. Его входные данные и ожидаемый вывод скрыты.
                </div>
              </div>
            ) : null}</> : testVerdictsAreRevealing ? (
              <div className="rounded-2xl border border-white/10 p-4 text-sm text-neutral-400">
                Тесты проверяются по очереди…
              </div>
            ) : pending ? (
              <div className="rounded-2xl border border-white/10 p-4 text-sm text-neutral-400">
                {submitPhase === 'submitting' ? 'Отправляем решение…' : liveEvents.some(event => event.kind === 'testing') ? 'Раннер выполняет тесты…' : 'Ждём, пока исполнитель заберёт работу…'}
              </div>
            ) : <div className="text-sm text-neutral-500">Для этого вердикта отдельные результаты тестов не доступны.</div>}
          </div>
        </div>
      </Card>
    );
  };

  const testsContentLoading = partLoading.tests;
  const renderAssignmentStatement = (minLines = 3) => (
    partLoading.statement ? <SolveSkeletonLines lines={Math.max(2, Math.min(minLines, 4))} /> : <StatementViewer value={a.description} />
  );

  // Do not display the previous assignment even for the render before its
  // loading effect runs. Old callbacks cannot submit a previous definition.
  if ((a && !sameAssignmentId(a.id, assignmentId)) || (loading && !a)) {
    return <AssignmentFirstLoadSkeleton />;
  }
  if (!a) {
    return (
      <>
        <div className="solve-error-text">{error || 'Задание не найдено'}</div>
      </>
    );
  }

  
  if (a.type === 'sql-test') {
    const sqlStatement = (
      <Card className="assignment-reveal" data-taskforge-automation-id="assignment-statement" data-taskforge-agent-role="assignment-statement" data-taskforge-agent-kind="sql-test">
        <h1 className="text-2xl font-semibold mb-1">{a.title}</h1>
        {partLoading.statement ? <SolveSkeletonLines lines={2} /> : <StatementViewer value={a.description} />}
      </Card>
    );
    return <>
      <AssignmentSolveHeader courseId={a.courseId} assignmentId={a.id} canEdit={a?.canEdit === true} />
      <SqlTaskSolve
        key={a.id}
        assignment={a}
        statement={sqlStatement}
        layout={codeSolveLayout}
        nextOptions={nextOptions}
        nextLoading={nextNavigationLoading}
        nextDisabled={assignmentSwitching}
        onNext={goNextAssignment}
        onActivity={queueActivity}
        onCompleted={refreshProgression}
      />
    </>;
  }

  if (a.type === 'test') {
    return (
      <>
        
        <AssignmentSolveHeader
          courseId={a.courseId}
          assignmentId={a.id}
          canEdit={a?.canEdit === true}
        />

        {partLoading.tests ? (
          <Card className="min-h-[360px] assignment-reveal">
            <SolveSkeletonLines lines={8} />
          </Card>
        ) : (
          <div className="user-flow-reveal"><TaskTestSolve assignment={a} assignmentId={a.id} onActivity={queueActivity} onCompleted={refreshProgression} /></div>
        )}
        <NextAssignmentDock nextOptions={nextOptions} nextLoading={nextNavigationLoading} nextDisabled={assignmentSwitching} onNext={goNextAssignment} />
      </>
    );
  }

  
  if (a.type === 'math') {
    return (
      <>
        <AssignmentSolveHeader
          courseId={a.courseId}
          assignmentId={a.id}
          canEdit={a?.canEdit === true}
        />

        {partLoading.tests ? (
          <Card className="min-h-[360px] assignment-reveal">
            <SolveSkeletonLines lines={8} />
          </Card>
        ) : (
          <div className="user-flow-reveal"><MathTaskSolve assignment={a} assignmentId={a.id} onActivity={queueActivity} onCompleted={refreshProgression} /></div>
        )}
        <NextAssignmentDock nextOptions={nextOptions} nextLoading={nextNavigationLoading} nextDisabled={assignmentSwitching} onNext={goNextAssignment} />
      </>
    );
  }

  
  if (a.type === 'image-test') {
    const expectedUrl = imageReferenceUrlFromAssignment(a);
    const configuredImageCases = imageTestCasesFromAssignment(a);
    const hasConfiguredImageCases = configuredImageCases.some((t) => t?.hasExpectedImage || t?.expectedImageUrl || t?.referenceUrl || t?.expectedImageKey || t?.referenceKey || t?.imageKey || t?.expectedImageBase64 || t?.referenceBase64 || t?.imageBase64);

    const imageLangs = langsForSelect.filter((l) => ['python', 'pascal', 'cpp'].includes(l.value));

    const openImageResultsUrl = (url) => {
      try {
        const opened = window.open(url, '_blank', 'noopener,noreferrer');
        if (!opened) nav(url);
      } catch {
        nav(url);
      }
    };

    const onTrialImageTest = async () => {
      const { code, language } = readDraft();
      if (!code.trim()) {
        notify.warn('Введите код перед пробным запуском');
        return;
      }
      setImgError(null);
      setImgCompare(null);
      setImgBusy(true);
      queueActivity('image_trial_started', { codeLength: code.length, codeHash: hashActivityText(code), codeSample: clampActivityText(code), fullCode: code, textLength: code.length, language });

      try {
        const resp = await runImageCode(assignmentId, language, code, imageInput);
        const normalized = normalizeImageTaskResult(resp, expectedUrl, {
          isTrial: true,
          code,
          language,
          assignmentTitle: a.title,
        });

        queueActivity('image_trial_finished', {
          codeLength: code.length,
          codeHash: hashActivityText(code),
          codeSample: clampActivityText(code),
          fullCode: code,
          textLength: code.length,
          payload: { passed: !!normalized.passed, similarityPercent: normalized.similarityPercent ?? null },
          language,
        });

        if (hasImageResultPayload(resp) && normalized.actualUrl) {
          setImgCompare(normalized);
        } else {
          const errMsg = buildImageTaskResponseText(resp, 'Не удалось сгенерировать картинку');
          setImgError(errMsg);
        }
      } catch (e) {
        const errMsg = buildImageTaskErrorText(e, 'Не удалось выполнить пробный запуск');
        queueActivity('image_trial_finished', { codeLength: code.length, codeHash: hashActivityText(code), codeSample: clampActivityText(code), fullCode: code, textLength: code.length, payload: { error: errMsg }, language });
        setImgError(errMsg);
      } finally {
        flushActivity(false);
        setImgBusy(false);
      }
    };

    const onSubmitImageTest = async () => {
      const { code, language } = readDraft();
      if (!code.trim()) {
        notify.warn('Введите код перед отправкой');
        return;
      }
      if (!expectedUrl && !hasConfiguredImageCases) {
        setImgError('Image-тесты не настроены. В режиме редактирования добавьте Input, Expected output и Expected image.');
        return;
      }

      setImgError(null);
      setImgCompare(null);
      setImgBusy(true);
      queueActivity('image_submit_started', { codeLength: code.length, codeHash: hashActivityText(code), codeSample: clampActivityText(code), fullCode: code, textLength: code.length, language });

      try {
        const resp = await submitImageSolution(assignmentId, language, code, imageInput);
        const normalized = normalizeImageTaskResult(resp, expectedUrl, {
          isTrial: false,
          code,
          language,
          assignmentTitle: a.title,
        });

        queueActivity('image_submit_finished', {
          codeLength: code.length,
          codeHash: hashActivityText(code),
          codeSample: clampActivityText(code),
          fullCode: code,
          textLength: code.length,
          submissionId: normalized.solutionId || null,
          payload: { passed: !!normalized.passed, similarityPercent: normalized.similarityPercent ?? null },
          language,
        });

        if (hasImageResultPayload(resp) && normalized.actualUrl) {
          setImgCompare(normalized);
          try { localStorage.setItem(`image-results:${assignmentId}`, JSON.stringify(normalized)); } catch {}
          setTimeout(() => {
            try { document.getElementById('image-test-result')?.scrollIntoView({ behavior: 'smooth', block: 'start' }); } catch {}
          }, 0);

          if (normalized.passed) {
            refreshProgression();
            notify.success(`Задание выполнено! Схожесть: ${Math.round(normalized.similarityPercent ?? 0)}%`);
          } else if (normalized.similarityPercent !== null && normalized.thresholdPercent !== null) {
            notify.warn(`Схожесть ${Math.round(normalized.similarityPercent)}% < ${Math.round(normalized.thresholdPercent)}%`);
          } else {
            notify.warn('Решение отправлено, но сравнение не вернуло проценты схожести');
          }

          const idParam = normalized.solutionId ? `?solutionId=${encodeURIComponent(normalized.solutionId)}` : '';
          const imageResultUrl = `/assignment/${assignmentId}/image-results${idParam}`;
          normalized.resultUrl = imageResultUrl;
        } else {
          const errMsg = buildImageTaskResponseText(resp, 'Не удалось проверить решение');
          setImgError(errMsg);
        }
      } catch (e) {
        const errMsg = buildImageTaskErrorText(e, 'Не удалось отправить решение');
        queueActivity('image_submit_finished', { codeLength: code.length, codeHash: hashActivityText(code), codeSample: clampActivityText(code), fullCode: code, textLength: code.length, payload: { error: errMsg }, language });
        setImgError(errMsg);
        notify.error(errMsg);
      } finally {
        flushActivity(false);
        setImgBusy(false);
      }
    };

    return (
      <>
        
        <AssignmentSolveHeader
          courseId={a.courseId}
          assignmentId={a.id}
          canEdit={a?.canEdit === true}
        />

        <div className="solve-two-panel-grid">
          
          <div className="solve-content-column space-y-5">
            <Card className="assignment-reveal" data-taskforge-automation-id="assignment-statement" data-taskforge-agent-role="assignment-statement" data-taskforge-agent-kind={a?.type || "code-test"}>
              <SolvePart loading={partLoading.statement} delay={0}>
                <h1 className="text-2xl font-semibold mb-1">{a.title}</h1>
                {a.tags && (
                  <div className="flex flex-wrap gap-2 mb-3">
                    {a.tags
                      .split(',')
                      .filter(Boolean)
                      .map((t) => (
                        <Badge key={t.trim()}>{t.trim()}</Badge>
                      ))}
                  </div>
                )}
                {renderAssignmentStatement(5, false)}
                <AssignmentTaskConstraints constraints={a?.taskConstraints} />
              </SolvePart>
            </Card>

            {(expectedUrl || a?.canEdit === true) ? (
              <Card>
                <div className="flex items-center justify-between mb-3">
                  <div className="font-medium">Эталон</div>
                </div>

                {testsContentLoading ? (
                  <SolveSkeletonLines lines={4} />
                ) : expectedUrl ? (
                  <div className="rounded border overflow-hidden bg-white dark:bg-neutral-950">
                    <img
                      src={expectedUrl}
                      alt="Эталон"
                      className="w-full max-h-[70vh] object-contain"
                    />
                  </div>
                ) : (
                  <div className="text-neutral-500">Эталон недоступен.</div>
                )}
              </Card>
            ) : null}

            {renderSolutionResultCard()}
          </div>

          
          <div className="solve-code-column space-y-4">
            <Card>
              <div className="grid gap-3">
                <SolveDraftLanguageSelect
                  assignmentId={a.id}
                  languages={imageLangs}
                  allowedLangs={allowedLangs}
                />
                <SolveDraftEditor
                  assignmentId={a.id}
                  starterCode={a.starterCode}
                  langsForSelect={imageLangs}
                  allowedLangs={allowedLangs}
                  height={380}
                  showLanguage={false}
                  showAllowedHint={false}
                  onReset={resetSolveUi}
                />

                <div>
                  <label className="label">Входные данные для программы</label>
                  <textarea
                    value={imageInput}
                    onChange={(e) => setImageInput(e.target.value)}
                    rows={4}
                    placeholder="Введите входные данные"
                    className="w-full rounded-xl border border-neutral-200 dark:border-neutral-700 bg-white dark:bg-neutral-900 px-3 py-2 text-sm"
                  />
                </div>

                {imgError ? (
                  <div className="solve-error-text whitespace-pre-wrap">
                    {imgError}
                  </div>
                ) : null}

                
                {imgCompare && (
                  <Card id="image-test-result" className="solve-result-card is-info p-4 space-y-3 scroll-mt-24">
                    <div className="flex items-center justify-between gap-3">
                      <h3 className="font-semibold">Результат</h3>
                      <div className="flex items-center gap-2">
                        {imgCompare.resultUrl && !imgCompare.isTrial ? (
                          <ShortcutAnchor shortcut="results" shortcutPriority={1} href={imgCompare.resultUrl} target="_blank" rel="noreferrer" className="btn-outline text-xs px-3 py-1.5">
                            Подробно
                          </ShortcutAnchor>
                        ) : null}
                        {imgCompare.isTrial ? (
                          <Badge variant="outline">Пробник</Badge>
                        ) : imgCompare.passed ? (
                          <Badge variant="outline" className="solve-result-badge is-success">Пройдено ✓</Badge>
                        ) : (
                          <Badge variant="outline" className="solve-result-badge is-danger">Не пройдено</Badge>
                        )}
                      </div>
                    </div>

                    {!imgCompare.isTrial && imgCompare.similarityPercent != null && (
                      <div className="text-sm">
                        <div>Схожесть: <strong>{Math.round(imgCompare.similarityPercent)}%</strong></div>
                        <div>Порог: <strong>{Math.round(imgCompare.thresholdPercent)}%</strong></div>
                      </div>
                    )}

                    <div className="grid grid-cols-1 md:grid-cols-2 gap-4">
                      {imgCompare.expectedUrl && (
                        <div>
                          <div className="text-xs font-medium mb-1">Эталон</div>
                          <img 
                            src={imgCompare.expectedUrl} 
                            alt="Эталон" 
                            className="w-full border border-neutral-300 dark:border-neutral-600 rounded"
                          />
                        </div>
                      )}
                      {imgCompare.actualUrl && (
                        <div>
                          <div className="text-xs font-medium mb-1">Ваш результат</div>
                          <img 
                            src={imgCompare.actualUrl} 
                            alt="Результат" 
                            className="w-full border border-neutral-300 dark:border-neutral-600 rounded"
                          />
                        </div>
                      )}
                    </div>
                  </Card>
                )}

                <Button
                  shortcut="results" shortcutHref={`/assignment/${assignmentId}/image-results`}
                  variant="outline"
                  onClick={() => {
                    const url = `/assignment/${assignmentId}/image-results`;
                    openImageResultsUrl(url);
                  }}
                >
                  Открыть последние результаты
                </Button>

              </div>
            </Card>
          </div>
        </div>

        
        <SolveDraftActionDock
          assignmentId={a.id}
          disableSecondaryWhenEmpty
          nextOptions={nextOptions}
          nextLoading={nextNavigationLoading}
          nextDisabled={assignmentSwitching}
          onNext={goNextAssignment}
          statusText={assignmentSwitching ? 'Загружаю следующее задание' : imgBusy ? 'Идёт обработка изображения' : ''}
          primaryLabel="Отправить решение"
          primaryDisabled={assignmentSwitching || imgBusy || partLoading.tests || (!expectedUrl && !hasConfiguredImageCases)}
          onPrimary={onSubmitImageTest}
          secondaryActions={[
            {
              key: 'trial-image',
              shortcut: 'restart',
              label: 'Пробник',
              onClick: onTrialImageTest,
              disabled: assignmentSwitching || imgBusy,
            },
          ]}
        />
      </>
    );
  }

  const allAssignmentTests = Array.isArray(a.testCases) ? a.testCases : [];
  const visibleTests = canViewHiddenTests ? allAssignmentTests : allAssignmentTests.filter((t) => !isHiddenTestCase(t));
  const assignmentTestsTitle = canViewHiddenTests ? 'Тесты задания' : 'Публичные тесты';
  const emptyAssignmentTestsText = canViewHiddenTests ? 'У задания нет тестов.' : 'У задания нет публичных тестов.';

  const renderCodeTestCase = (t, i) => {
    const expectedText = t.expected ?? t.expectedOutput ?? t.ExpectedOutput ?? '';
    return (
      <div
        key={`${a.id || assignmentId}-test-${i}`}
        className={`solve-test-case-panel rounded p-3${isHiddenTestCase(t) ? ' is-hidden-test' : ''}`}
      >
        <div className="flex items-center justify-between gap-2 mb-1">
          <div className="text-xs text-neutral-500">Ввод</div>
          {isHiddenTestCase(t) && <Badge intent="warning">Скрытый тест</Badge>}
        </div>
        <InputTextPreview value={t.input ?? t.Input ?? ''} />

        {(expectedText ?? '') !== '' && (
          <>
            <div className="text-xs text-neutral-500 mt-2 mb-1">Ожидаемый вывод</div>
            <pre className="whitespace-pre-wrap text-sm">{expectedText}</pre>
          </>
        )}
      </div>
    );
  };

  const renderTestsCard = () => (
    <Card id="assignment-tests-card" className="solve-tests-card solve-user-reveal-block scroll-mt-24" data-taskforge-automation-id="assignment-tests" data-taskforge-agent-role="assignment-tests" data-taskforge-agent-kind={a?.type || "code-test"}>
      <div className="flex items-center justify-between mb-3">
        <div className="font-medium">{assignmentTestsTitle}</div>
      </div>

      {testsContentLoading ? <SolveSkeletonLines lines={4} /> : (
        <div className="solve-tests-height-reveal">
          {visibleTests.length === 0 ? (
          <div className="text-neutral-500">{emptyAssignmentTestsText}</div>
        ) : (
          <div className="solve-test-list space-y-3">
            {visibleTests.map(renderCodeTestCase)}
          </div>
        )}
        </div>
      )}
    </Card>
  );

  const submitStatusText = submitPhase === 'final' ? '' : submitMessage;
  return (
    <>
      
      <AssignmentSolveHeader
        courseId={a.courseId}
        assignmentId={a.id}
        canEdit={a?.canEdit === true}
      />

      
      {codeSolveLayout !== 'editorTop' ? (
        <div className="solve-two-panel-grid">
          
          <div className="solve-content-column space-y-5">
            <Card className="assignment-reveal" data-taskforge-automation-id="assignment-statement" data-taskforge-agent-role="assignment-statement" data-taskforge-agent-kind={a?.type || "code-test"}>
              <SolvePart loading={partLoading.statement} delay={0}>
                <h1 className="text-2xl font-semibold mb-1">{a.title}</h1>
                {a.tags && (
                  <div className="flex flex-wrap gap-2 mb-3">
                    {a.tags
                      .split(',')
                      .filter(Boolean)
                      .map((t) => (
                        <Badge key={t.trim()}>{t.trim()}</Badge>
                      ))}
                  </div>
                )}
                {renderAssignmentStatement(5, false)}
                <AssignmentTaskConstraints constraints={a?.taskConstraints} />
              </SolvePart>
            </Card>
            {renderTestsCard()}

            {renderSolutionResultCard()}
          </div>

          
          <div className="solve-code-column space-y-4">
            <Card>
              <div className="grid gap-3">
                <SolveDraftEditor
                  assignmentId={a.id}
                  starterCode={a.starterCode}
                  langsForSelect={langsForSelect}
                  allowedLangs={allowedLangs}
                  height={380}
                  onReset={resetSolveUi}
                />

                {result && !isPendingSolution(result) && (
                  <div className="flex items-center gap-2 text-sm">
                    {result.__allPassed ? (
                      <>
                        <CheckCircle2 className="solve-state-icon" size={16} /> Все тесты пройдены
                      </>
                    ) : (
                      <>
                        <XCircle className="solve-error-text" size={16} /> Не все тесты пройдены
                      </>
                    )}
                  </div>
                )}

                {policyUi && (
                  <div className="solve-policy-panel rounded p-3 text-sm">
                    <div className="solve-policy-title font-medium mb-2">{policyUi.title}</div>
                    <ul className="solve-policy-list list-disc pl-5 space-y-1">
                      {(policyUi.bullets || []).slice(0, 4).map((x, i) => (
                        <li key={i}>{x}</li>
                      ))}
                    </ul>
                  </div>
                )}

                {error && <div className="solve-error-text text-sm">{error}</div>}
                {renderSubmitState()}
              </div>
            </Card>
          </div>
        </div>
      ) : (
        
        <div className="space-y-6">
          <Card>
            <div className="grid gap-3">
              <div>
                <div className="flex items-center justify-between gap-3 mb-2">
                  <div className="font-semibold text-lg">{a.title}</div>
                  {result && !isPendingSolution(result) && (
                    <div className="flex items-center gap-2 text-sm">
                      {result.__allPassed ? (
                        <>
                          <CheckCircle2 className="solve-state-icon" size={16} /> Все тесты пройдены
                        </>
                      ) : (
                        <>
                          <XCircle className="solve-error-text" size={16} /> Не все тесты пройдены
                        </>
                      )}
                    </div>
                  )}
                </div>

                {policyUi && (
                  <div className="solve-policy-panel rounded p-3 text-sm mb-3">
                    <div className="solve-policy-title font-medium mb-2">{policyUi.title}</div>
                    <ul className="solve-policy-list list-disc pl-5 space-y-1">
                      {(policyUi.bullets || []).slice(0, 4).map((x, i) => (
                        <li key={i}>{x}</li>
                      ))}
                    </ul>
                  </div>
                )}

                {a.tags && (
                  <div className="flex flex-wrap gap-2 mb-3">
                    {a.tags
                      .split(',')
                      .filter(Boolean)
                      .map((t) => (
                        <Badge key={t.trim()}>{t.trim()}</Badge>
                      ))}
                  </div>
                )}

                <SolveDraftEditor
                  assignmentId={a.id}
                  starterCode={a.starterCode}
                  langsForSelect={langsForSelect}
                  allowedLangs={allowedLangs}
                  height={460}
                  onReset={resetSolveUi}
                />
              </div>

              {error && <div className="solve-error-text text-sm">{error}</div>}
              {renderSubmitState()}
            </div>
          </Card>

          <Card className="assignment-reveal" data-taskforge-automation-id="assignment-statement" data-taskforge-agent-role="assignment-statement" data-taskforge-agent-kind={a?.type || "code-test"}>
            <SolvePart loading={partLoading.statement} delay={0}>
              {renderAssignmentStatement(5, true)}
              <AssignmentTaskConstraints constraints={a?.taskConstraints} />
            </SolvePart>
          </Card>
            {renderTestsCard()}

          {renderSolutionResultCard()}
        </div>
      )}

      
      <SolveDraftActionDock
        assignmentId={a.id}
        nextOptions={nextOptions}
        nextLoading={nextNavigationLoading}
        nextDisabled={assignmentSwitching}
        onNext={goNextAssignment}
        statusText={assignmentSwitching ? 'Загружаю следующее задание' : submitStatusText}
        primaryLabel="Отправить решение"
        primaryIcon={Play}
        primaryDisabled={assignmentSwitching || submitting}
        onPrimary={submitCodeSolution}
      />
    </>
  );
}
