import React, { useEffect, useMemo, useRef, useState } from "react";
import { useLocation, useNavigate, useParams, useSearchParams } from "react-router-dom";
import { Card, Button, Input } from "../../components/ui";
import { getCourse, getCourses, createCourse, updateCourseSort, moveCoursePosition } from "../../api/courses";
import { getApiErrorMessage } from "../../api/http";
import { getLearningCourseMap, getCourseMap } from "../../api/courseMaps";
import {
  getAssignmentsByCourse,
  getCourseProgressByCourses,
  previewAssignmentsFromJson,
  exportAssignmentsToJson,
  updateAssignmentSort,
} from "../../api/assignments";
import { apiForAssignmentType } from '../../api/assignmentKindApi';
import { Plus, Layers, FileJson, Download, ExternalLink, Pencil, FilePlus2, FolderPlus } from "lucide-react";
import IfEditor from "../../components/IfEditor";
import { useNotify } from "../../components/notify/NotifyProvider";
import { handleApiError } from "../../utils/handleApiError";
import { notifyOnce } from "../../utils/notifyOnce";
import { resolveCardDropIntent, resolveFlowNodeDropIntent } from "../../utils/gridDragDrop";
import useQuery from '../../hooks/useQuery';
import { useQueryClient } from '../../data/QueryClientProvider';
import { useEditorMode } from '../../contexts/EditorModeContext';
import { useCourseUiSettings } from '../../contexts/UiSettingsContext';
import { ContextMenu, ContextMenuItem, ContextMenuLabel, ContextMenuSeparator, claimContextMenuEvent } from '../../components/ui/ContextMenu';
import {
  isAssignmentSolved,
  resolveCourseContentPresentation,
  reuseProgressMapIfEqual,
  normalizeProgressRows,
  buildChildrenByParent,
  collectCourseSubtreeIds,
  sumCourseProgress,
  SORT_OPTIONS,
  compareCourses,
  contentKey,
  contentTitle,
  contentCreatedAt,
  compareContentItems,
  collectLearnerVisibleEntityIds,
  filterLearnerCardCourses,
  filterLearnerCardAssignments,
  collectLearnerCardLocks,
  makeCourseContentItem,
  makeAssignmentContentItem,
  makeLockedContentItem,
  CREATE_OPTIONS,
  buildDefaultAssignmentPayload,
} from './courseAssignmentsModel';
import CourseContentGrid from './components/CourseContentGrid';
import CourseFlowEditor from './components/CourseFlowEditor';
import CourseLayoutToggle from './components/CourseLayoutToggle';
import JsonTaskGraphExportDialog from './components/JsonTaskGraphExportDialog';
import JsonTaskGraphImportDialog from './components/JsonTaskGraphImportDialog';
import JsonTaskGraphDiffModal from './components/JsonTaskGraphDiffModal';
import {
  TASK_GRAPH_AI_PROMPT,
  buildTaskGraphImportDiff,
  FULL_JSON_EXPORT_OPTIONS,
  DEFAULT_JSON_IMPORT_OPTIONS,
  taskGraphExampleToText,
  taskGraphJsonParseMessage,
} from './courseTaskGraphJson';
import { resolveRootCourseId } from './courseMapModel';
import { useAuth } from '../../auth/AuthContext';
import { applyServerGraphBindings, captureTaskGraphPreviewSnapshot } from './taskGraphPreviewSnapshot';
import TaskGraphImportStatus, { TaskGraphImportHistory } from './components/TaskGraphImportStatus';
import GraphTransferProgress from './components/GraphTransferProgress';
import useGraphTransfers from './useGraphTransfers';
import useTaskGraphExport from './useTaskGraphExport';
import { isTransferActive, previewExportOptions, withPreviewMetadata } from './graphTransferModel';
import useTaskGraphImportActions from './useTaskGraphImportActions';
import useTaskGraphImportJournal from './useTaskGraphImportJournal';
import useTaskGraphJsonInput from './useTaskGraphJsonInput';
import { isImportPending } from './courseTaskGraphOperation';
import { navigateToCourseEditor } from './courseMapNavigation';
import { courseMapConsole } from './courseMapDebug';
const EMPTY_LIST = Object.freeze([]);
const EMPTY_COURSE_BUNDLE = Object.freeze({
  course: null,
  allCourses: EMPTY_LIST,
  childCourses: EMPTY_LIST,
  courseCanEdit: false,
  learnerVisibleCourseIds: EMPTY_LIST,
  learnerVisibleAssignmentIds: EMPTY_LIST,
  learnerLocks: EMPTY_LIST,
});
export default function CourseAssignmentsPage() {
  const { courseId } = useParams();
  const nav = useNavigate();
  const location = useLocation();
  const [params, setParams] = useSearchParams();
  const notify = useNotify();
  const queryClient = useQueryClient();
  const { isEditorMode } = useEditorMode();
  const { user } = useAuth();
  const importUserId = String(user?.id || user?.userId || user?.uuid || "");
  const { courseContentLayout } = useCourseUiSettings();
  const learnerCards = !isEditorMode && courseContentLayout === 'cards';
  const courseBundleMode = isEditorMode ? 'editor' : learnerCards ? 'learner-cards' : 'learner-flow';
  const assignmentsKey = useMemo(() => ['course-assignments', courseId], [courseId]);
  const courseBundleKey = useMemo(() => ['course-bundle', courseId, courseBundleMode], [courseId, courseBundleMode]);
  const loadAssignmentsForCourse = React.useCallback(async (targetCourseId) => {
    const data = await getAssignmentsByCourse(targetCourseId);
    return (data || []).map((item, index) => ({
      ...item,
      sort: typeof item.sort === 'number' ? item.sort : index,
    }));
  }, []);
  const loadCourseBundleFor = React.useCallback(async (targetCourseId, { force = false } = {}) => {
    const courseKey = ['course-meta', targetCourseId];
    const loadedCoursePromise = queryClient.fetchQuery({
      queryKey: courseKey,
      queryFn: () => getCourse(targetCourseId),
      staleTime: 30_000,
      force,
    });
    if (!isEditorMode && !learnerCards) {
      const loadedCourse = await loadedCoursePromise;
      return {
        course: loadedCourse || null,
        allCourses: loadedCourse ? [loadedCourse] : [],
        childCourses: [],
        courseCanEdit: typeof loadedCourse?.canEdit === 'boolean' ? Boolean(loadedCourse.canEdit) : false,
        learnerVisibleCourseIds: EMPTY_LIST,
        learnerVisibleAssignmentIds: EMPTY_LIST,
        learnerLocks: EMPTY_LIST,
      };
    }
    const courseTreePromise = queryClient.fetchQuery({
      queryKey: ['course-tree', 'all'],
      queryFn: () => getCourses({ tree: true }).catch(() => []),
      staleTime: 30_000,
      force,
    });
    const learnerMapPromise = learnerCards
      ? queryClient.fetchQuery({
          queryKey: ['learning-course-map', targetCourseId],
          queryFn: () => getLearningCourseMap(targetCourseId),
          staleTime: 15_000,
          force,
        })
      : Promise.resolve(null);
    const [loadedCourse, coursesPayload, learnerMap] = await Promise.all([
      loadedCoursePromise,
      courseTreePromise,
      learnerMapPromise,
    ]);
    const payloadItems = Array.isArray(coursesPayload?.items) ? coursesPayload.items : coursesPayload;
    const all = Array.isArray(payloadItems) ? payloadItems : [];
    const learnerVisibility = learnerCards
      ? collectLearnerVisibleEntityIds(learnerMap)
      : { courseIds: null, assignmentIds: null };
    const children = (learnerCards
      ? filterLearnerCardCourses(all, targetCourseId, learnerVisibility.courseIds)
      : all.filter((item) => String(item?.parentCourseId || '') === String(targetCourseId)))
      .sort(compareCourses);
    return {
      course: loadedCourse || null,
      allCourses: all,
      childCourses: children,
      courseCanEdit: typeof loadedCourse?.canEdit === 'boolean' ? Boolean(loadedCourse.canEdit) : false,
      learnerVisibleCourseIds: learnerCards ? Array.from(learnerVisibility.courseIds) : EMPTY_LIST,
      learnerVisibleAssignmentIds: learnerCards ? Array.from(learnerVisibility.assignmentIds) : EMPTY_LIST,
      learnerLocks: learnerCards ? collectLearnerCardLocks(learnerMap, targetCourseId) : EMPTY_LIST,
    };
  }, [isEditorMode, learnerCards, queryClient]);
  const assignmentsQuery = useQuery({
    queryKey: assignmentsKey,
    queryFn: () => loadAssignmentsForCourse(courseId),
    enabled: Boolean(courseId) && Boolean(isEditorMode || learnerCards),
    staleTime: 20_000,
    keepPreviousData: false,
  });
  const courseBundleQuery = useQuery({
    queryKey: courseBundleKey,
    queryFn: () => loadCourseBundleFor(courseId),
    enabled: Boolean(courseId),
    staleTime: 30_000,
    keepPreviousData: false,
  });
  const courseBundle = courseBundleQuery.data || EMPTY_COURSE_BUNDLE;
  const learnerVisibleAssignmentIds = useMemo(
    () => new Set((courseBundle.learnerVisibleAssignmentIds || EMPTY_LIST).map((id) => String(id))),
    [courseBundle.learnerVisibleAssignmentIds]
  );
  const assignmentRows = assignmentsQuery.data || EMPTY_LIST;
  const items = useMemo(() => {
    if (isEditorMode) return assignmentRows;
    if (learnerCards) return filterLearnerCardAssignments(assignmentRows, learnerVisibleAssignmentIds);
    return EMPTY_LIST;
  }, [assignmentRows, isEditorMode, learnerCards, learnerVisibleAssignmentIds]);
  const course = courseBundle.course || null;
  const childCourses = courseBundle.childCourses || EMPTY_LIST;
  const allCourses = courseBundle.allCourses || EMPTY_LIST;
  const courseCanEdit = courseBundle.courseCanEdit === true;
  const loading = courseBundleQuery.isLoading || ((isEditorMode || learnerCards) && assignmentsQuery.isLoading);
  const err = courseBundleQuery.error
    ? getApiErrorMessage(courseBundleQuery.error, 'Не удалось загрузить доступное содержимое курса')
    : ((isEditorMode || learnerCards) && assignmentsQuery.error ? getApiErrorMessage(assignmentsQuery.error, 'Не удалось загрузить задания') : '');
  const setItems = React.useCallback((updater) => {
    queryClient.setQueryData(assignmentsKey, (previous = []) => (
      typeof updater === 'function' ? updater(previous || []) : updater
    ));
  }, [assignmentsKey, queryClient]);
  const setChildCourses = React.useCallback((updater) => {
    queryClient.setQueryData(courseBundleKey, (previous = {}) => {
      const currentChildren = previous.childCourses || [];
      const nextChildren = typeof updater === 'function' ? updater(currentChildren) : updater;
      const nextById = new Map((nextChildren || []).map((item) => [String(item.id), item]));
      const childIds = new Set(currentChildren.map((item) => String(item.id)));
      const retained = (previous.allCourses || []).filter((item) => !childIds.has(String(item.id)));
      return {
        ...previous,
        childCourses: nextChildren || [],
        allCourses: [...retained, ...Array.from(nextById.values())],
      };
    });
  }, [courseBundleKey, queryClient]);
  const [childProgressByCourseId, setChildProgressByCourseId] = useState({});
  const [courseProgressByCourseId, setCourseProgressByCourseId] = useState({});
  const [learnerFlowProgress, setLearnerFlowProgress] = useState(null);
  const [q, setQ] = useState('');
  const [contentLayout, setContentLayout] = useState(() => (
    courseContentLayout === 'cards' ? 'grid' : 'flow'
  ));
  const [jsonImportDialogOpen, setJsonImportDialogOpen] = useState(false);
  const [jsonExportDialogOpen, setJsonExportDialogOpen] = useState(false);
  const [jsonDocsOpen, setJsonDocsOpen] = useState(false);
  const [createBusyType, setCreateBusyType] = useState('');
  const [jsonImportBusy, setJsonImportBusy] = useState(false);
  const [jsonExportBusy, setJsonExportBusy] = useState(false);
  const [jsonImportDiffOpen, setJsonImportDiffOpen] = useState(false);
  const [jsonImportDiff, setJsonImportDiff] = useState(null);
  const [jsonImportParsed, setJsonImportParsed] = useState(null);
  const [jsonImportCurrentExport, setJsonImportCurrentExport] = useState(null);
  const [jsonImportApplyError, setJsonImportApplyError] = useState(null);
  const [jsonExportOptions, setJsonExportOptions] = useState({ ...FULL_JSON_EXPORT_OPTIONS, includeGuide: false });
  const [jsonExportFormat, setJsonExportFormat] = useState('json');
  const [jsonExportGallery, setJsonExportGallery] = useState(false);
  const [jsonImportOptions, setJsonImportOptions] = useState({ ...DEFAULT_JSON_IMPORT_OPTIONS });
  const [graphImportRequest, setGraphImportRequest] = useState(null);
  const [jsonMapRecovery, setJsonMapRecovery] = useState(false);
  const [importReloadKey, setImportReloadKey] = useState(0);
  const lastImportDiffRef = useRef(null);
  const importContextRef = useRef('');
  importContextRef.current = `${courseId}:${importUserId}`;
  const importJournal = useTaskGraphImportJournal({ courseId, userId: importUserId, enabled: Boolean(isEditorMode && courseCanEdit) });
  const transfers = useGraphTransfers({ courseId, userId: importUserId, enabled: Boolean(isEditorMode && courseCanEdit), journal: importJournal,
    onError: (error) => handleApiError(error, notify) });
  const transferBusy = transfers.rows.some((row) => isTransferActive(row) && ['import', 'resume', 'map'].includes(row.kind));
  const hasPendingImport = isImportPending(importJournal.operation) && importJournal.operation?.state !== 'missing';
  const otherPendingImport = importJournal.history.some((entry) => entry.operationId !== importJournal.operation?.operationId && isImportPending(entry));
  const importBlocked = !importJournal.ready || hasPendingImport || otherPendingImport || Boolean(graphImportRequest);
  useEffect(() => { setGraphImportRequest(null); setJsonMapRecovery(false); setJsonImportDiffOpen(false); setJsonImportBusy(false); setJsonExportBusy(false); lastImportDiffRef.current = null; jsonPreviewSequenceRef.current++; }, [courseId, importUserId]);
  const jsonPreviewSequenceRef = useRef(0);
  const jsonPreviewMapVersionRef = useRef(null);
  const {
    text: jsonImportText, source: jsonImportSource, preview: jsonImportPreview,
    loading: jsonInputBusy, assetProgress: jsonAssetProgress, onTextChange: handleJsonImportTextChange,
    onPaste: handleJsonImportPaste, onFile: handleJsonFile,
  } = useTaskGraphJsonInput({
    notify, courseId,
    onChange: () => {
      setJsonImportOptions((current) => (current.allowDeletes || current.allowConnectionDeletes || current.allowDuplicates)
        ? { ...current, allowDeletes: false, allowConnectionDeletes: false, allowDuplicates: false }
        : current);
      setJsonImportApplyError(null);
      jsonPreviewSequenceRef.current += 1;
      setJsonImportParsed(null);
      setJsonImportDiff(null);
      setJsonImportCurrentExport(null);
      setJsonImportDiffOpen(false);
      setJsonMapRecovery(false);
    },
  });
  useEffect(() => {
    if (importJournal.operation?.state === 'stopped') {
      setGraphImportRequest(null); setImportReloadKey((n) => n + 1);
    }
  }, [importJournal.operation?.operationId, importJournal.operation?.state]);
  const [draggedContentKey, setDraggedContentKey] = useState(null);
  const [dragOverContentKey, setDragOverContentKey] = useState(null);
  const [dragOverContentMode, setDragOverContentMode] = useState('before');
  const [dragOverContentEdge, setDragOverContentEdge] = useState('top');
  const [extractDropActive, setExtractDropActive] = useState(false);
  const [contextMenu, setContextMenu] = useState({ open: false, x: 0, y: 0, entry: null, canEdit: false });
  const [createMenu, setCreateMenu] = useState({ open: false, x: 0, y: 0 });
  const dragStartedRef = useRef(false);
  const sortMode = params.get('sort') || 'default';
  const preferredPresentation = resolveCourseContentPresentation(courseContentLayout, isEditorMode, courseCanEdit);
  const presentation = resolveCourseContentPresentation(courseContentLayout, isEditorMode, courseCanEdit, contentLayout);
  const showFlowLayout = presentation.showFlowLayout;
  const mapEditorMode = presentation.mapEditorMode;
  const prefetchLearnerCourse = React.useCallback((targetCourseId) => {
    if (!learnerCards || !targetCourseId) return Promise.resolve();
    const id = String(targetCourseId);
    return Promise.all([
      queryClient.prefetchQuery({
        queryKey: ['course-bundle', id, courseBundleMode],
        queryFn: () => loadCourseBundleFor(id),
        staleTime: 30_000,
        gcTime: 60_000,
      }),
      queryClient.prefetchQuery({
        queryKey: ['course-assignments', id],
        queryFn: () => loadAssignmentsForCourse(id),
        staleTime: 20_000,
        gcTime: 60_000,
      }),
    ]);
  }, [courseBundleMode, learnerCards, loadAssignmentsForCourse, loadCourseBundleFor, queryClient]);

  useEffect(() => {
    setContentLayout(preferredPresentation.contentLayout);
  }, [courseId, preferredPresentation.contentLayout]);

  useEffect(() => {
    if (!isEditorMode || !course?.id || courseCanEdit) return;
    notify.warn('Вы не можете редактировать данный курс — открыт режим просмотра');
  }, [course?.id, courseCanEdit, isEditorMode, notify]);

  useEffect(() => {
    if (!showFlowLayout || !course?.id || !course?.parentCourseId) return;
    const root = resolveRootCourseId(course.id, [...(allCourses || []), course]);
    if (!root || String(root) === String(course.id)) return;
    const next = new URLSearchParams();
    next.set('focusCourse', String(course.id));
    nav(`/course/${root}?${next.toString()}`, { replace: true });
  }, [allCourses, course, nav, showFlowLayout]);

  const closeContextMenu = React.useCallback(() => {
    setContextMenu((current) => current.open ? { ...current, open: false } : current);
  }, []);

  const closeCreateMenu = React.useCallback(() => {
    setCreateMenu((current) => current.open ? { ...current, open: false } : current);
  }, []);

  const openCreateMenu = React.useCallback((event) => {
    const rect = event.currentTarget.getBoundingClientRect();
    setCreateMenu({ open: true, x: rect.left, y: rect.bottom + 7 });
  }, []);

  const openContextMenu = React.useCallback((event, entry = null, canEditEntry = false) => {
    const canCreate = isEditorMode && courseCanEdit;
    if (!entry && !canCreate) return;
    if (!claimContextMenuEvent(event)) return;
    setContextMenu({
      open: true,
      x: event.clientX,
      y: event.clientY,
      entry,
      canEdit: Boolean(canEditEntry),
    });
  }, [courseCanEdit, isEditorMode]);

  const openJsonImportDialog = React.useCallback(() => {
    courseMapConsole('IMPORT_MODAL_OPEN_ATTEMPT', {
      courseId, graphImportRequest: Boolean(graphImportRequest),
      operationPending: hasPendingImport || otherPendingImport, mapEditorMode, courseCanEdit,
      currentlyOpen: jsonImportDialogOpen,
    });
    // A pending operation must not block access to its recovery controls in the import dialog.
    closeContextMenu();
    closeCreateMenu();
    setJsonDocsOpen(false);
    setJsonImportOptions((current) => ({ ...current, allowDeletes: false, allowConnectionDeletes: false, allowDuplicates: false }));
    setJsonImportDialogOpen(true);
    courseMapConsole('IMPORT_MODAL_OPEN_DISPATCHED', { courseId });
  }, [closeContextMenu, closeCreateMenu, courseCanEdit, courseId, graphImportRequest, hasPendingImport, otherPendingImport, jsonImportDialogOpen, mapEditorMode]);

  useEffect(() => {
    courseMapConsole('IMPORT_MODAL_STATE', { courseId, open: jsonImportDialogOpen });
  }, [courseId, jsonImportDialogOpen]);

  const openJsonExportDialog = React.useCallback(() => {
    closeContextMenu();
    closeCreateMenu();
    setJsonExportDialogOpen(true);
  }, [closeContextMenu, closeCreateMenu]);

  useEffect(() => {
    if (!jsonImportDiffOpen) return undefined;

    const previousBodyOverflow = document.body.style.overflow;
    document.body.style.overflow = 'hidden';

    const handleKeyDown = (event) => {
      if (event.key === 'Escape' && !jsonImportBusy) setJsonImportDiffOpen(false);
    };

    window.addEventListener('keydown', handleKeyDown);
    return () => {
      document.body.style.overflow = previousBodyOverflow;
      window.removeEventListener('keydown', handleKeyDown);
    };
  }, [jsonImportDiffOpen, jsonImportBusy]);

  const reloadAssignments = React.useCallback(async () => queryClient.fetchQuery({
    queryKey: assignmentsKey,
    queryFn: () => loadAssignmentsForCourse(courseId),
    staleTime: 0,
    force: true,
  }), [assignmentsKey, courseId, loadAssignmentsForCourse, queryClient]);

  const reloadCourseData = React.useCallback(async () => {
    const next = await queryClient.fetchQuery({
      queryKey: courseBundleKey,
      queryFn: () => loadCourseBundleFor(courseId, { force: true }),
      staleTime: 0,
      force: true,
    });
    return next?.childCourses || [];
  }, [courseBundleKey, courseId, loadCourseBundleFor, queryClient]);

  const contentItems = useMemo(() => {
    const courses = (childCourses || []).map(makeCourseContentItem);
    const assignments = (items || []).map((assignment, index) => makeAssignmentContentItem(assignment, index));
    const base = [...courses, ...assignments];
    if (!learnerCards) return base;

    const sortByEntityId = new Map();
    for (const entry of base) {
      const entityId = String(entry?.id || '');
      if (entityId) sortByEntityId.set(entityId, Number(entry?.sort) || 0);
    }
    const maxBaseSort = base.reduce((max, entry) => Math.max(max, Number(entry?.sort) || 0), -1);
    const locks = (courseBundle.learnerLocks || EMPTY_LIST).map((lock, index) => {
      const sourceSorts = (lock?.sourceEntityIds || [])
        .map((id) => sortByEntityId.get(String(id)))
        .filter((value) => Number.isFinite(value));
      const anchorSort = sourceSorts.length ? Math.max(...sourceSorts) : maxBaseSort;
      return makeLockedContentItem(lock, anchorSort + 0.5 + (index / 1000));
    });
    return [...base, ...locks];
  }, [childCourses, courseBundle.learnerLocks, items, learnerCards]);


  const progressContext = useMemo(() => {
    if (!courseId || !courseBundleQuery.isSuccess) return null;
    const knownCourses = [...allCourses];
    if (course?.id && !knownCourses.some((item) => String(item?.id || '') === String(course.id))) {
      knownCourses.push(course);
    }
    const childrenByParent = buildChildrenByParent(knownCourses);
    const courseIds = collectCourseSubtreeIds(courseId, childrenByParent);
    return {
      childrenByParent,
      courseIds,
      requestKey: courseIds.map(String).sort().join(','),
    };
  }, [allCourses, course, courseBundleQuery.isSuccess, courseId]);

  const progressRevision = `${courseBundleQuery.updatedAt || 0}:${assignmentsQuery.updatedAt || 0}`;

  useEffect(() => {
    let cancelled = false;
    if (showFlowLayout || !progressContext || assignmentsQuery.isLoading || !progressContext.requestKey) {
      return () => {
        cancelled = true;
      };
    }

    const { childrenByParent, courseIds } = progressContext;
    setCourseProgressByCourseId((previous) => {
      if (previous[courseId]?.loading) return previous;
      return {
        ...previous,
        [courseId]: previous[courseId] || { loading: true, total: 0, solved: 0, percent: 0, isComplete: false },
      };
    });
    setChildProgressByCourseId((previous) => {
      let changed = false;
      const next = { ...previous };
      for (const child of childCourses) {
        if (child?.id && !next[child.id]) {
          next[child.id] = { loading: true, total: 0, solved: 0, percent: 0, isComplete: false };
          changed = true;
        }
      }
      return changed ? next : previous;
    });

    getCourseProgressByCourses(courseIds)
      .then((rows) => {
        if (cancelled) return;
        const directProgress = normalizeProgressRows(rows);
        const currentProgress = sumCourseProgress(courseIds, directProgress);
        const nextChildProgress = {};
        for (const child of childCourses) {
          if (!child?.id) continue;
          const childSubtreeIds = collectCourseSubtreeIds(child.id, childrenByParent);
          nextChildProgress[child.id] = sumCourseProgress(childSubtreeIds, directProgress);
        }
        setCourseProgressByCourseId((previous) => reuseProgressMapIfEqual(previous, { [courseId]: currentProgress }));
        setChildProgressByCourseId((previous) => reuseProgressMapIfEqual(previous, nextChildProgress));
      })
      .catch(() => {
        if (cancelled) return;
        const directTotal = items.length;
        const directSolved = items.filter(isAssignmentSolved).length;
        const directPercent = directTotal > 0 ? Math.round((directSolved / directTotal) * 100) : 0;
        const failedCurrent = { total: directTotal, solved: directSolved, percent: directPercent, isComplete: directTotal > 0 && directSolved === directTotal, loading: false, failed: true };
        const failedChildren = {};
        for (const child of childCourses) {
          if (child?.id) failedChildren[child.id] = failedCurrent;
        }
        setCourseProgressByCourseId((previous) => reuseProgressMapIfEqual(previous, { [courseId]: failedCurrent }));
        setChildProgressByCourseId((previous) => reuseProgressMapIfEqual(previous, failedChildren));
      });

    return () => {
      cancelled = true;
    };
  }, [assignmentsQuery.isLoading, childCourses, courseId, items, progressContext, progressRevision, showFlowLayout]);


  const filtered = useMemo(() => {
    const query = q.trim().toLowerCase();
    const s = (contentItems || []).filter((x) => {
      if (!query) return true;
      return (
        contentTitle(x).toLowerCase().includes(query) ||
        String(x.description || "").toLowerCase().includes(query) ||
        String(x.tags || "").toLowerCase().includes(query)
      );
    });

    const byTitle = (a, b, dir = 1) =>
      contentTitle(a).localeCompare(contentTitle(b), "ru", { sensitivity: "base" }) * dir;
    const byCreated = (a, b, dir = 1) =>
      ((new Date(contentCreatedAt(a) || 0).getTime()) - (new Date(contentCreatedAt(b) || 0).getTime())) * dir;

    switch (sortMode) {
      case "title_asc":
        return [...s].sort((a, b) => byTitle(a, b, +1));
      case "title_desc":
        return [...s].sort((a, b) => byTitle(a, b, -1));
      case "created_asc":
        return [...s].sort((a, b) => byCreated(a, b, +1));
      case "created_desc":
        return [...s].sort((a, b) => byCreated(a, b, -1));
      case "default":
      default:
        return [...s].sort(compareContentItems);
    }
  }, [contentItems, q, sortMode]);

  const orderedAll = useMemo(() => [...(contentItems || [])].sort(compareContentItems), [contentItems]);

  const positionByKey = useMemo(() => {
    const m = new Map();
    orderedAll.forEach((x, idx) => m.set(x.key, idx + 1));
    return m;
  }, [orderedAll]);

  const canEdit = useMemo(() => {
    if (!items || items.length === 0) return true;
    const any = items.find((x) => typeof x?.canEdit === "boolean");
    return any ? !!any.canEdit : true;
  }, [items]);

  const directCourseProgress = useMemo(() => {
    const total = (items || []).length;
    const solved = (items || []).filter(isAssignmentSolved).length;
    const percent = total > 0 ? Math.round((solved / total) * 100) : 0;
    return { total, solved, percent, isComplete: total > 0 && solved === total, loading: false };
  }, [items]);

  const courseProgress = useMemo(() => {
    if (!isEditorMode && showFlowLayout && learnerFlowProgress) return learnerFlowProgress;
    return courseProgressByCourseId[courseId] || directCourseProgress;
  }, [courseProgressByCourseId, courseId, directCourseProgress, isEditorMode, learnerFlowProgress, showFlowLayout]);

  const setSortMode = (mode) => {
    const next = new URLSearchParams(params);
    next.set("sort", mode);
    setParams(next, { replace: true });
  };

  const canReorderContentItem = (item) => {
    if (!courseCanEdit || item?.kind === 'locked') return false;
    if (item?.kind === "course") return item.course?.canEdit !== false;
    return canEdit && item?.assignment?.canEdit !== false;
  };

  const contentDropIntentFromEvent = (event, targetEntry) => {
    const sourceKey = event?.dataTransfer?.getData?.('text/plain') || draggedContentKey;
    const source = orderedAll.find((entry) => entry.key === sourceKey);
    const allowInside = source?.kind === 'course'
      && targetEntry?.kind === 'course'
      && source.key !== targetEntry.key
      && canReorderContentItem(targetEntry);
    const isFlowNode = event?.currentTarget?.dataset?.courseFlowNode === 'true';
    return isFlowNode
      ? resolveFlowNodeDropIntent(event, { allowInside })
      : resolveCardDropIntent(event, { allowInside });
  };

  const moveCourseIntoParent = async (sourceKey, parentCourseId) => {
    const source = orderedAll.find((x) => x.key === sourceKey);
    if (!source || source.kind !== "course" || !canReorderContentItem(source)) {
      notify.error("Недостаточно прав");
      return;
    }

    const parentId = parentCourseId || null;
    setChildCourses((prev) => prev.filter((x) => String(x.id) !== String(source.id)));
    try {
      await moveCoursePosition(source.id, parentId, null);
      notify.success(parentId ? "Курс вложен" : "Курс вынесен на уровень выше");
      await reloadCourseData();
    } catch (e) {
      handleApiError(e, notify, "Не удалось переместить курс");
      await reloadCourseData().catch(() => []);
    }
  };

  const saveMixedOrder = async (nextOrder) => {
    const calls = [];
    nextOrder.forEach((entry, index) => {
      if (entry.sort === index) return;
      if (entry.kind === "course") calls.push(updateCourseSort(entry.id, index));
      else calls.push(updateAssignmentSort(entry.id, index));
    });
    if (calls.length > 0) await Promise.all(calls);
  };

  const moveContentRelativeToTarget = async (sourceKey, targetKey, mode) => {
    if (!courseCanEdit) {
      notify.error("Недостаточно прав");
      return;
    }
    if (sortMode !== "default") {
      notify.info("Изменение позиции доступно только в стандартной сортировке");
      return;
    }

    const source = orderedAll.find((x) => x.key === sourceKey);
    const target = orderedAll.find((x) => x.key === targetKey);
    if (!source || !target || source.key === target.key) return;
    if (!canReorderContentItem(source)) {
      notify.error("Недостаточно прав");
      return;
    }

    const nextOrder = orderedAll.filter((entry) => entry.key !== sourceKey);
    const targetIndex = nextOrder.findIndex((entry) => entry.key === targetKey);
    if (targetIndex < 0) return;
    const insertIndex = targetIndex + (mode === 'after' ? 1 : 0);
    nextOrder.splice(insertIndex, 0, source);

    const newSort = new Map(nextOrder.map((entry, index) => [entry.key, index]));
    setItems((prev) => prev.map((item) => {
      const next = newSort.get(contentKey("assignment", item.id));
      return Number.isFinite(next) ? { ...item, sort: next } : item;
    }));
    setChildCourses((prev) => prev.map((item) => {
      const next = newSort.get(contentKey("course", item.id));
      return Number.isFinite(next) ? { ...item, sort: next } : item;
    }));

    try {
      await saveMixedOrder(nextOrder);
      notify.success("Порядок обновлён");
    } catch (e) {
      handleApiError(e, notify, "Не удалось изменить порядок");
      await Promise.all([
        reloadAssignments(true).catch(() => []),
        reloadCourseData().catch(() => []),
      ]);
    }
  };

  const handleDropOnContentItem = async (targetKey, sourceFromEvent, mode = dragOverContentMode) => {
    const sourceKey = sourceFromEvent || draggedContentKey;
    setDraggedContentKey(null);
    setDragOverContentKey(null);
    setDragOverContentMode('before');
    setDragOverContentEdge('top');
    if (!sourceKey || !targetKey || sourceKey === targetKey) return;
    if (sortMode !== "default") {
      notify.info("Перетаскивание доступно только в стандартной сортировке");
      return;
    }

    if (mode === 'inside') {
      const source = orderedAll.find((entry) => entry.key === sourceKey);
      const target = orderedAll.find((entry) => entry.key === targetKey);
      if (source?.kind !== 'course' || target?.kind !== 'course') return;
      if (!canReorderContentItem(target)) {
        notify.warn('Нельзя вкладывать курс в курс без прав на целевой курс');
        return;
      }
      await moveCourseIntoParent(sourceKey, target.id);
      return;
    }

    await moveContentRelativeToTarget(sourceKey, targetKey, mode === 'after' ? 'after' : 'before');
  };

  const dragHandlersRef = useRef({});
  dragHandlersRef.current = {
    contentDropIntentFromEvent,
    handleDropOnContentItem,
    draggedContentKey,
    dragOverContentKey,
    setDraggedContentKey,
    setDragOverContentKey,
    setDragOverContentMode,
    setDragOverContentEdge,
    setExtractDropActive,
    dragStartedRef,
    nav,
  };
  const dragApi = useMemo(() => ({
    openAfterDrag(href) {
      const current = dragHandlersRef.current;
      if (current.dragStartedRef.current) {
        current.dragStartedRef.current = false;
        return;
      }
      current.nav(href);
    },
    onStart(event, entry) {
      const current = dragHandlersRef.current;
      current.dragStartedRef.current = true;
      event.dataTransfer.effectAllowed = 'move';
      event.dataTransfer.setData('text/plain', entry.key);
      current.setDraggedContentKey(entry.key);
    },
    onEnter(event, entry) {
      const current = dragHandlersRef.current;
      if (!current.draggedContentKey || current.draggedContentKey === entry.key) return;
      event.preventDefault();
      const intent = current.contentDropIntentFromEvent(event, entry);
      current.setDragOverContentKey(entry.key);
      current.setDragOverContentMode(intent.mode);
      current.setDragOverContentEdge(intent.edge);
    },
    onOver(event, entry) {
      const current = dragHandlersRef.current;
      if (!current.draggedContentKey || current.draggedContentKey === entry.key) return;
      event.preventDefault();
      event.dataTransfer.dropEffect = 'move';
      const intent = current.contentDropIntentFromEvent(event, entry);
      current.setDragOverContentKey(entry.key);
      current.setDragOverContentMode(intent.mode);
      current.setDragOverContentEdge(intent.edge);
    },
    onLeave(event, entry) {
      const current = dragHandlersRef.current;
      if (event.currentTarget?.contains?.(event.relatedTarget)) return;
      if (current.dragOverContentKey === entry.key) {
        current.setDragOverContentKey(null);
        current.setDragOverContentMode('before');
        current.setDragOverContentEdge('top');
      }
    },
    onDrop(event, entry) {
      event.preventDefault();
      event.stopPropagation();
      const sourceKey = event.dataTransfer.getData('text/plain');
      const current = dragHandlersRef.current;
      const intent = current.contentDropIntentFromEvent(event, entry);
      current.handleDropOnContentItem(entry.key, sourceKey, intent.mode);
    },
    onEnd() {
      const current = dragHandlersRef.current;
      current.setDraggedContentKey(null);
      current.setDragOverContentKey(null);
      current.setDragOverContentMode('before');
      current.setDragOverContentEdge('top');
      current.setExtractDropActive(false);
      setTimeout(() => { current.dragStartedRef.current = false; }, 0);
    },
  }), []);

  const handleDropCourseOneLevelUp = async (event) => {
    event.preventDefault();
    setExtractDropActive(false);
    const sourceKey = event.dataTransfer.getData("text/plain") || draggedContentKey;
    setDraggedContentKey(null);
    setDragOverContentKey(null);
    setDragOverContentMode('before');
    setDragOverContentEdge('top');
    if (!sourceKey) return;
    const source = orderedAll.find((x) => x.key === sourceKey);
    if (!source || source.kind !== 'course') return;
    await moveCourseIntoParent(sourceKey, course?.parentCourseId || null);
  };

  const getDraggedCourseItem = () => orderedAll.find((x) => x.key === draggedContentKey && x.kind === 'course');

  const handleExtractZoneDragOver = (event) => {
    const source = getDraggedCourseItem();
    if (!source || !canReorderContentItem(source) || sortMode !== "default") return;
    event.preventDefault();
    event.dataTransfer.dropEffect = "move";
    setExtractDropActive(true);
  };

  const handleExtractZoneDragLeave = (event) => {
    if (event.currentTarget.contains(event.relatedTarget)) return;
    setExtractDropActive(false);
  };

  const ensureCanManageAssignments = (actionText = "изменять задания") => {
    if (items.length > 0 && items[0].canEdit === false) {
      notifyOnce("no-edit-course", () =>
        notify.warn(`Вы не владелец курса — ${actionText} нельзя`)
      );
      return false;
    }
    if (!courseCanEdit) {
      notify.warn(`Вы не владелец курса — ${actionText} нельзя`);
      return false;
    }
    return true;
  };

  const handleCreateType = async (type) => {
    if (!ensureCanManageAssignments("создавать задания")) return;
    setCreateBusyType(type);
    try {
      const payload = buildDefaultAssignmentPayload(type, orderedAll.length);
      const res = await apiForAssignmentType(type).create(courseId, payload);
      const id = res && res.id;
      setJsonImportDialogOpen(false);
      notify.success("Задание создано");
      if (id) nav(`/assignment/${id}/edit`);
    } catch (e) {
      if (e?.response?.status === 403) {
        notifyOnce("no-edit-course", () =>
          notify.error(getApiErrorMessage(e, "Создание запрещено"))
        );
        return;
      }
      handleApiError(e, notify, "Не удалось создать задание");
    } finally {
      setCreateBusyType("");
    }
  };

  const handleCreateChildCourse = async () => {
    if (!ensureCanManageAssignments("создавать вложенный курс")) return;
    setCreateBusyType("course");
    try {
      const res = await createCourse({
        title: "Новый вложенный курс",
        description: "Описание курса",
        isPublic: false,
        visibleGroupIds: [],
        ownerIds: [],
        parentCourseId: courseId,
        sort: orderedAll.length,
      });
      const id = res && res.id;
      setJsonImportDialogOpen(false);
      notify.success("Вложенный курс создан");
      if (id) navigateToCourseEditor(nav, location, courseId, id);
    } catch (e) {
      handleApiError(e, notify, "Не удалось создать вложенный курс");
    } finally {
      setCreateBusyType("");
    }
  };

  const handleUseJsonExample = (example) => {
    handleJsonImportTextChange(taskGraphExampleToText(example));
    notify.info(`В редактор вставлен пример: ${example.title}`);
  };

  const handleCopyJsonExample = async (example) => {
    try {
      await navigator.clipboard.writeText(taskGraphExampleToText(example));
      notify.success(`Скопирован пример: ${example.title}`);
    } catch {
      notify.warn("Браузер не дал скопировать автоматически");
    }
  };

  const handleCopyJsonAiPrompt = async () => {
    try {
      await navigator.clipboard.writeText(TASK_GRAPH_AI_PROMPT);
      notify.success("Промпт для генерации JSON скопирован");
    } catch {
      notify.warn("Браузер не дал скопировать автоматически");
    }
  };

  const { installImportedGraph, applyJsonImport, handleGraphImportComplete, prepareMapRecovery, resumeImport } = useTaskGraphImportActions({
    courseId, importContextRef, importJournal, jsonImportDiff, jsonImportOptions, lastImportDiffRef, jsonPreviewMapVersionRef,
    reloadAssignments, reloadCourseData, notify, setContentLayout, setGraphImportRequest,
    setJsonImportBusy, setJsonImportApplyError, setJsonImportDiffOpen, setJsonImportDialogOpen, setJsonImportDiff,
    setJsonImportParsed, setJsonMapRecovery, setJsonImportOptions, setJsonImportCurrentExport, setImportReloadKey,
  });

  const handlePrepareJsonImportDiff = async () => {
    if (jsonInputBusy) return;
    if (importBlocked) {
      notify.warn('Сначала завершите или восстановите предыдущий импорт в этом окне.');
      return;
    }
    setJsonMapRecovery(false);
    if (!ensureCanManageAssignments("импортировать JSON")) return;
    if (!String(jsonImportText || "").trim()) {
      notify.warn("Вставьте JSON для импорта");
      return;
    }

    let parsed;
    try {
      parsed = JSON.parse(jsonImportText);
    } catch (e) {
      notify.error(taskGraphJsonParseMessage(e, jsonImportText));
      return;
    }

    const context = importContextRef.current;
    setJsonImportBusy(true);
    setJsonImportApplyError(null);
    try {
      const sequence = ++jsonPreviewSequenceRef.current;
      const [snapshot, preflight] = await Promise.all([
        captureTaskGraphPreviewSnapshot({ readMap: () => getCourseMap(courseId), readExport: () => exportAssignmentsToJson(courseId, previewExportOptions(parsed, jsonImportOptions)) }),
        previewAssignmentsFromJson(courseId, parsed, jsonImportOptions),
      ]);
      const { mapVersion } = snapshot;
      const currentExport = withPreviewMetadata(snapshot.currentExport, preflight);
      if (sequence !== jsonPreviewSequenceRef.current) return;
      jsonPreviewMapVersionRef.current = mapVersion;
      const prepared = applyServerGraphBindings(parsed, preflight);
      const diff = buildTaskGraphImportDiff(prepared, currentExport, jsonImportOptions, preflight);
      setJsonImportCurrentExport(currentExport);
      setJsonImportParsed(prepared);
      setJsonImportDiff(diff);
      setJsonImportDiffOpen(true);
      if (!diff.hasImportWork) notify.warn("В JSON нет данных, которые можно применить");
      if (diff.validationErrorCount > 0) notify.warn(`В JSON есть ошибки: ${diff.validationErrorCount}`);
    } catch (e) {
      if (context !== importContextRef.current) return;
      if (e?.response?.status === 413) {
        notify.error('Сервер отклонил размер JSON (HTTP 413). Разделите импорт на меньшие пакеты; содержимое не применено.');
      } else {
        handleApiError(e, notify, "Не удалось подготовить дифф импорта");
      }
    } finally {
      if (context === importContextRef.current) setJsonImportBusy(false);
    }
  };

  const handleJsonImportOptionChange = async (key, value) => {
    const next = { ...jsonImportOptions, [key]: value };
    if (!['allowDeletes', 'allowConnectionDeletes', 'allowDuplicates'].includes(key)) {
      next.allowConnectionDeletes = false;
      next.allowDuplicates = false;
    }
    setJsonImportOptions(next);
    setJsonImportApplyError(null);
    if (!jsonImportParsed || !jsonImportCurrentExport) return;
    const sequence = ++jsonPreviewSequenceRef.current;
    setJsonImportBusy(true);
    try {
      const [snapshot, preflight] = await Promise.all([
        captureTaskGraphPreviewSnapshot({ readMap: () => getCourseMap(courseId),
          readExport: () => exportAssignmentsToJson(courseId, previewExportOptions(jsonImportParsed, next)) }),
        previewAssignmentsFromJson(courseId, jsonImportParsed, next),
      ]);
      if (sequence !== jsonPreviewSequenceRef.current) return;
      const current = withPreviewMetadata(snapshot.currentExport, preflight);
      jsonPreviewMapVersionRef.current = snapshot.mapVersion;
      setJsonImportCurrentExport(current);
      setJsonImportDiff(buildTaskGraphImportDiff(jsonImportParsed, current, next, preflight));
    } catch (error) {
      if (sequence === jsonPreviewSequenceRef.current) setJsonImportApplyError(handleApiError(error, false, 'Не удалось проверить импорт на сервере. Применение заблокировано.'));
    } finally {
      if (sequence === jsonPreviewSequenceRef.current) setJsonImportBusy(false);
    }
  };

  const handleJsonExportOptionChange = (key, value) => {
    setJsonExportOptions((current) => ({ ...current, [key]: value }));
  };

  const handleApplyPreparedJsonImport = async () => {
    if (!jsonImportParsed) {
      notify.error("Сначала подготовьте дифф импорта");
      return;
    }
    if (jsonImportDiff?.validationErrorCount > 0) {
      notify.error("Сначала исправьте ошибки JSON");
      return;
    }
    if (jsonImportBusy || transferBusy || jsonImportApplyError || (!jsonMapRecovery && importBlocked)) return;
    if (jsonImportDiff?.requiresConnectionDeleteConfirmation || jsonImportDiff?.requiresDuplicateConfirmation) {
      notify.error('Подтвердите удаление связей или создание возможных дублей в проверке импорта.');
      return;
    }
    if (jsonImportDiff?.requiresDeleteConfirmation) {
      notify.error("Подтвердите удаление заданий в проверке импорта");
      return;
    }
    if (jsonMapRecovery) {
      const op = importJournal.operation;
      if (!op?.response) return;
      lastImportDiffRef.current = { operationId: op.operationId, diff: jsonImportDiff };
      const context = importContextRef.current;
      setJsonImportBusy(true);
      try {
        // Reload the authoritative map before applying a confirmed rebase.
        setImportReloadKey((n) => n + 1);
        await installImportedGraph(op, { replaceConflicted: ['map-conflict', 'map-rejected'].includes(op.state), attempt: Date.now(),
          taskGraph: { ...op.response.taskGraph, apply: { ...op.response.taskGraph.apply,
            connections: jsonImportOptions.updateConnections, connectionAccess: jsonImportOptions.updateConnectionAccess,
            layout: jsonImportOptions.updateLayout, connectionMode: jsonImportOptions.connectionMode } } });
        if (context === importContextRef.current) setJsonImportDiffOpen(false);
      } catch (error) {
        if (context === importContextRef.current) handleApiError(error, notify, 'Не удалось получить импортированные задания. Повторите сохранение карты.');
      } finally {
        if (context === importContextRef.current) setJsonImportBusy(false);
      }
      return;
    }
    await applyJsonImport(jsonImportParsed);
  };

  const handleExportJson = useTaskGraphExport({ courseId, jsonExportOptions, jsonExportFormat, jsonExportGallery, importContextRef, ensureCanManageAssignments,
    notify, setJsonExportBusy, setJsonExportDialogOpen });

  const activeImportTransfer = transfers.rows.some((row) => isTransferActive(row) && ['import', 'resume', 'map'].includes(row.kind));
  const pendingImport = isImportPending(importJournal.operation) && (importJournal.ready || importJournal.lookupError);
  const pendingImportStatus = pendingImport && !activeImportTransfer ? (
    <TaskGraphImportStatus importJournal={importJournal} graphImportRequest={graphImportRequest}
      jsonImportBusy={jsonImportBusy || transferBusy} prepareMapRecovery={prepareMapRecovery} resumeImport={resumeImport}
      notify={notify} lastImportDiffRef={lastImportDiffRef} />
  ) : null;
  const importHistory = importJournal.history.length ? <TaskGraphImportHistory importJournal={importJournal}
    courseId={courseId} notify={notify} lastImportDiffRef={lastImportDiffRef} /> : null;
  const transferProgress = <GraphTransferProgress controller={transfers} operation={importJournal.operation}
    busy={jsonImportBusy || jsonExportBusy} showHistory historyContent={importHistory} />;
  const diffProgress = <GraphTransferProgress controller={transfers} operation={importJournal.operation}
    busy={jsonImportBusy || jsonExportBusy} showHistory={false} />;
  return (
    <>
      {!showFlowLayout ? (
      <div className="page-hero-card mb-6 rounded-[28px] p-5 sm:p-6">
      <div className="flex flex-col gap-5 xl:flex-row xl:items-start xl:justify-between">
        <div className="min-w-0 flex-1">
          <div className="flex min-w-0 flex-col gap-3 lg:flex-row lg:items-center">
            <div className="flex min-w-0 items-center gap-2 sm:gap-3">
              <Button
                variant="outline"
                title={course?.parentCourseId ? "Вернуться на уровень выше" : "Вернуться к курсам"}
                className="shrink-0"
                onClick={() => nav(course?.parentCourseId ? `/course/${course.parentCourseId}` : "/courses")}
                onDragOver={(e) => {
                  if (!draggedContentKey) return;
                  const source = orderedAll.find((x) => x.key === draggedContentKey);
                  if (source?.kind !== 'course') return;
                  e.preventDefault();
                }}
                onDrop={handleDropCourseOneLevelUp}
              >
                {course?.parentCourseId ? "← Назад" : "← Курсы"}
              </Button>
              <h1 className="min-w-0 text-xl font-semibold leading-tight sm:text-2xl flex items-center gap-2 flex-wrap">
                <Layers size={22} className="shrink-0" /> <span className="break-words">{course?.title || "Задания курса"}</span>
              </h1>
            </div>
            <div className="w-full max-w-[420px] rounded-2xl border border-[rgba(var(--border)/0.65)] bg-[rgba(var(--muted)/0.18)] px-4 py-3 lg:ml-2 lg:max-w-[360px]">
              <div className="mb-2 text-xs font-medium text-neutral-500">{courseProgress.solved}/{courseProgress.total}</div>
              <div className="h-2 overflow-hidden rounded-full bg-neutral-200/70 dark:bg-white/10">
                <div
                  className="h-full rounded-full bg-[rgb(var(--accent))] transition-all duration-500"
                  style={{ width: `${courseProgress.total > 0 ? courseProgress.percent : 0}%` }}
                />
              </div>
            </div>
          </div>
          {course?.description ? (
            <p className="mt-4 max-w-3xl text-sm leading-6 text-neutral-500">{course.description}</p>
          ) : null}
        </div>

        <div className="grid grid-cols-1 gap-2 sm:grid-cols-2 xl:flex xl:flex-wrap xl:items-center xl:justify-end xl:gap-3">
          <IfEditor>
            {courseCanEdit ? (
              <CourseLayoutToggle
                value={contentLayout}
                onChange={(layout) => {
                  setContentLayout(layout);
                  if (layout === 'flow' && sortMode !== 'default') setSortMode('default');
                }}
              />
            ) : null}
          </IfEditor>

          {!showFlowLayout ? (
            <div className="min-w-0 xl:min-w-[190px]">
              <select value={sortMode} onChange={(e) => setSortMode(e.target.value)} className="input w-full" title="Сортировка">
                {SORT_OPTIONS.map((o) => (
                  <option key={o.v} value={o.v}>
                    {o.label}
                  </option>
                ))}
              </select>
            </div>
          ) : null}

          <IfEditor>
            {courseCanEdit ? (
              <>
                <Button variant="outline" className="w-full sm:w-auto" shortcut={showFlowLayout ? undefined : "export"} onClick={openJsonExportDialog} disabled={jsonExportBusy}>
                  <Download size={16} /> Экспорт JSON
                </Button>
                <Button className="w-full sm:w-auto" onClick={(event) => showFlowLayout ? openJsonImportDialog() : openCreateMenu(event)}>
                  {showFlowLayout ? <FileJson size={16} /> : <Plus size={16} />} {showFlowLayout ? 'Импорт JSON' : 'Создать'}
                </Button>
              </>
            ) : null}
          </IfEditor>
        </div>
      </div>
      </div>
      ) : null}


      <IfEditor>
        {!showFlowLayout && courseCanEdit && childCourses.length > 0 && getDraggedCourseItem() ? (
          <div
            className={
              "fixed bottom-5 left-1/2 z-[1000] w-[calc(100%-2rem)] max-w-xl -translate-x-1/2 rounded-2xl border border-dashed px-5 py-4 text-sm shadow-2xl backdrop-blur transition sm:bottom-7 " +
              (extractDropActive
                ? "border-[rgb(var(--accent))] bg-[rgba(var(--accent)/0.16)] text-[rgb(var(--accent))]"
                : "border-[rgba(var(--border)/0.9)] bg-[rgba(var(--card)/0.96)] text-neutral-500")
            }
            onDragOver={handleExtractZoneDragOver}
            onDragEnter={handleExtractZoneDragOver}
            onDragLeave={handleExtractZoneDragLeave}
            onDrop={handleDropCourseOneLevelUp}
          >
            <div className="font-medium text-current">
              Вынести курс на уровень выше
            </div>
            <div className="mt-1 text-xs opacity-80">
              Отпусти здесь курс: он переместится {course?.parentCourseId ? "в родительский курс" : "в корень каталога"}.
            </div>
          </div>
        ) : null}
      </IfEditor>

      <JsonTaskGraphDiffModal
        progress={diffProgress}
        open={jsonImportDiffOpen}
        diff={jsonImportDiff}
        busy={jsonImportBusy || transferBusy}
        error={jsonImportApplyError}
        onClose={() => {
          setJsonImportApplyError(null);
          setJsonImportDiffOpen(false);
        }}
        onApply={handleApplyPreparedJsonImport}
        mapOnly={jsonMapRecovery}
        importOptions={jsonImportOptions}
        onImportOptionChange={handleJsonImportOptionChange}
      />

      <JsonTaskGraphExportDialog
        progress={transferProgress}
        open={jsonExportDialogOpen}
        busy={jsonExportBusy}
        onClose={() => setJsonExportDialogOpen(false)}
        onExport={handleExportJson}
        onPreset={(preset) => setJsonExportOptions({ ...preset })}
        exportOptions={jsonExportOptions}
        exportFormat={jsonExportFormat}
        onExportFormatChange={setJsonExportFormat}
        includeGallery={jsonExportGallery}
        onIncludeGalleryChange={setJsonExportGallery}
        onExportOptionChange={handleJsonExportOptionChange}
      />

      <JsonTaskGraphImportDialog
        progress={transferProgress}
        recovery={pendingImportStatus}
        blocked={importBlocked}
        courseId={courseId}
        notify={notify}
        assetProgress={jsonAssetProgress}
        open={jsonImportDialogOpen}
        busy={jsonImportBusy || transferBusy || jsonInputBusy || Boolean(createBusyType)}
        preview={jsonImportPreview}
        text={jsonImportText}
        source={jsonImportSource}
        docsOpen={jsonDocsOpen}
        onClose={() => setJsonImportDialogOpen(false)}
        onFile={handleJsonFile}
        onCopy={async () => {
          try {
            await navigator.clipboard.writeText(jsonImportText);
            notify.success('JSON скопирован');
          } catch {
            notify.warn('Браузер не дал скопировать автоматически');
          }
        }}
        onFormat={() => {
          try {
            handleJsonImportTextChange(JSON.stringify(JSON.parse(jsonImportText), null, 2));
          } catch (error) {
            notify.error(`Нельзя форматировать: ${error.message}`);
          }
        }}
        onToggleDocs={() => setJsonDocsOpen((value) => !value)}
        onTextChange={handleJsonImportTextChange}
        onPaste={handleJsonImportPaste}
        onClear={() => handleJsonImportTextChange('')}
        onCopyAiPrompt={handleCopyJsonAiPrompt}
        onCopyExample={handleCopyJsonExample}
        onUseExample={handleUseJsonExample}
        onPrepareDiff={handlePrepareJsonImportDiff}
      />

      {!showFlowLayout ? (
      <Card className="page-search-card mb-6 rounded-[24px] p-3 sm:p-4">
        <div className="flex flex-col gap-3 lg:flex-row lg:items-center">
          <div className="relative flex-1">
            <Input
              placeholder="Поиск по названию или тегам"
              value={q}
              onChange={(e) => setQ(e.target.value)}
            />
          </div>        </div>
      </Card>
      ) : null}

      {err && <div className="text-red-500 mb-4">{err}</div>}
      {loading && !showFlowLayout ? <div className="text-neutral-500">Загрузка…</div> : null}

      {showFlowLayout ? (
        <CourseFlowEditor
          course={course}
          allCourses={allCourses}
          courseCanEdit={courseCanEdit}
          editorMode={mapEditorMode}
          query={q}
          onQueryChange={setQ}
          onShowGrid={isEditorMode && courseCanEdit ? () => setContentLayout('grid') : null}
          onExportJson={isEditorMode && courseCanEdit ? openJsonExportDialog : null}
          onImportJson={isEditorMode && courseCanEdit ? openJsonImportDialog : null}
          exportBusy={jsonExportBusy}
          focusCourseId={params.get('focusCourse') || ''}
          dataRevision={assignmentsQuery.updatedAt || 0}
          onLearnerProgress={mapEditorMode ? null : setLearnerFlowProgress}
          graphImportRequest={graphImportRequest}
          allowPendingImportDialog={hasPendingImport || otherPendingImport || Boolean(graphImportRequest)}
          importReloadKey={importReloadKey}
          onGraphImportComplete={handleGraphImportComplete}
          onRefreshCourseData={async () => {
            if (isEditorMode) {
              await Promise.all([reloadCourseData(), reloadAssignments()]);
              return;
            }
            await reloadCourseData();
          }}
        />
      ) : (
        <CourseContentGrid
          entries={filtered}
          positionByKey={positionByKey}
          canReorderContentItem={canReorderContentItem}
          courseCanEdit={courseCanEdit}
          sortMode={sortMode}
          draggedContentKey={draggedContentKey}
          dragOverContentKey={dragOverContentKey}
          dragOverContentMode={dragOverContentMode}
          dragOverContentEdge={dragOverContentEdge}
          setDragOverContentKey={setDragOverContentKey}
          setDragOverContentMode={setDragOverContentMode}
          setDragOverContentEdge={setDragOverContentEdge}
          childProgressByCourseId={childProgressByCourseId}
          dragApi={dragApi}
          onPrefetchCourse={prefetchLearnerCourse}
          onContextMenu={openContextMenu}
          onDropContent={handleDropOnContentItem}
        />
      )}

      {!loading && !showFlowLayout && filtered.length === 0 && (
        <div className="card-muted p-8 text-center text-neutral-500 mt-6" onContextMenu={(event) => openContextMenu(event)}>
          {isEditorMode ? 'Пока здесь ничего нет. Создайте первое задание или вложенный курс.' : (q.trim() ? 'По вашему запросу ничего не найдено.' : 'В этом курсе пока нет доступных заданий или вложенных курсов.')}
        </div>
      )}

      <ContextMenu
        open={createMenu.open}
        x={createMenu.x}
        y={createMenu.y}
        onClose={closeCreateMenu}
        ariaLabel="Создать в курсе"
      >
        <ContextMenuLabel>Создать</ContextMenuLabel>
        <ContextMenuItem
          icon={FolderPlus}
          disabled={Boolean(createBusyType || jsonImportBusy)}
          onClick={() => { closeCreateMenu(); void handleCreateChildCourse(); }}
        >
          Вложенный курс
        </ContextMenuItem>
        <ContextMenuSeparator />
        <ContextMenuLabel>Задание</ContextMenuLabel>
        {CREATE_OPTIONS.map((option) => (
          <ContextMenuItem
            key={option.type}
            icon={FilePlus2}
            disabled={Boolean(createBusyType || jsonImportBusy)}
            onClick={() => { closeCreateMenu(); void handleCreateType(option.type); }}
          >
            {option.title}
          </ContextMenuItem>
        ))}
        <ContextMenuSeparator />
        <ContextMenuItem icon={FileJson} onClick={openJsonImportDialog}>Импорт из JSON</ContextMenuItem>
      </ContextMenu>

      <ContextMenu
        open={contextMenu.open}
        x={contextMenu.x}
        y={contextMenu.y}
        onClose={closeContextMenu}
        ariaLabel="Быстрые действия курса"
      >
        {contextMenu.entry ? (
          <>
            <ContextMenuLabel>{contextMenu.entry.kind === 'course' ? 'Курс' : 'Задание'}</ContextMenuLabel>
            <ContextMenuItem
              icon={ExternalLink}
              onClick={() => {
                const entry = contextMenu.entry;
                closeContextMenu();
                nav(entry.kind === 'course' ? `/course/${entry.id}` : `/assignment/${entry.id}`);
              }}
            >
              Открыть
            </ContextMenuItem>
            {contextMenu.canEdit ? (
              <ContextMenuItem
                icon={Pencil}
                onClick={() => {
                  const entry = contextMenu.entry;
                  closeContextMenu();
                  if (entry.kind === 'course') navigateToCourseEditor(nav, location, courseId, entry.id);
                  else nav(`/assignment/${entry.id}/edit`);
                }}
              >
                Редактировать
              </ContextMenuItem>
            ) : null}
            <ContextMenuSeparator />
          </>
        ) : null}

        {isEditorMode && courseCanEdit ? (
          <>
            <ContextMenuLabel>Создать</ContextMenuLabel>
            <ContextMenuItem
              icon={FolderPlus}
              disabled={Boolean(createBusyType || jsonImportBusy)}
              onClick={() => {
                closeContextMenu();
                void handleCreateChildCourse();
              }}
            >
              Вложенный курс
            </ContextMenuItem>
            <ContextMenuSeparator />
            <ContextMenuLabel>Задание</ContextMenuLabel>
            {CREATE_OPTIONS.map((option) => (
              <ContextMenuItem
                key={option.type}
                icon={FilePlus2}
                disabled={Boolean(createBusyType || jsonImportBusy)}
                onClick={() => { closeContextMenu(); void handleCreateType(option.type); }}
              >
                {option.title}
              </ContextMenuItem>
            ))}
            <ContextMenuSeparator />
            <ContextMenuItem icon={FileJson} onClick={openJsonImportDialog}>Импорт из JSON</ContextMenuItem>
          </>
        ) : null}
      </ContextMenu>
    </>
  );
}
