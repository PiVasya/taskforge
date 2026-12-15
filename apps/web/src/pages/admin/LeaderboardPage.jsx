import { ShortcutHint, shortcutAttributes } from '../../features/shortcuts/ShortcutControls';


import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { getLeaderboard } from '../../api/leaderboard';
import { getCourses } from '../../api/courses';
import { getGroups } from '../../api/groups';
import LeaderboardCard from '../../components/LeaderboardCard';
import LeaderboardPodium from '../../components/LeaderboardPodium';
import LeaderboardProfileDialog from '../../components/LeaderboardProfileDialog';
import { splitLeaderboardEntries, mergeLeaderboardPage } from '../../components/leaderboardPodiumModel.mjs';
import QuotaPill from '../../components/QuotaPill';
import { Card, Input, Select, Button } from '../../components/ui';
import { useNotify } from '../../components/notify/NotifyProvider';
import { handleApiError } from '../../utils/handleApiError';
import { getApiErrorMessage } from '../../api/http';
import { AlertTriangle } from 'lucide-react';

const LEADERBOARD_PAGE_SIZE = 24;

function createLeaderboardViewId() {
  if (window.crypto?.randomUUID) return window.crypto.randomUUID();
  return 'xxxxxxxx-xxxx-4xxx-yxxx-xxxxxxxxxxxx'.replace(/[xy]/g, (char) => {
    const value = Math.floor(Math.random() * 16);
    return (char === 'x' ? value : (value & 0x3) | 0x8).toString(16);
  });
}

function normalizePagedLeaderboard(payload) {
  if (Array.isArray(payload)) return { items: payload, page: 1, hasMore: false, total: payload.length };
  const items = Array.isArray(payload?.items) ? payload.items : [];
  return {
    items,
    page: Number(payload?.page || 1),
    hasMore: Boolean(payload?.hasMore),
    total: Number(payload?.total || items.length),
  };
}

export default function LeaderboardPage() {
  const notify = useNotify();
  const [{ entries, revealDelays }, setLeaderboard] = useState(() => ({ entries: [], revealDelays: new Map() }));
  const [loading, setLoading] = useState(true);
  const [loadingMore, setLoadingMore] = useState(false);
  const [error, setError] = useState(null);
  const [page, setPage] = useState(1);
  const [hasMore, setHasMore] = useState(false);
  const [total, setTotal] = useState(0);
  const requestRef = useRef(null);
  const appliedFiltersRef = useRef({ courseFilter: "", daysFilter: "", groupFilter: "", queryFilter: "" });
  const { podium, regular } = useMemo(() => splitLeaderboardEntries(entries), [entries]);
  const [profileEntry, setProfileEntry] = useState(null);
  const profileTriggerRef = useRef(null);
  const openProfile = useCallback((entry, trigger) => {
    if (!entry?.userId) return;
    profileTriggerRef.current = trigger || document.activeElement;
    setProfileEntry(entry);
  }, []);
  const closeProfile = useCallback(() => setProfileEntry(null), []);
  const leaderboardViewId = useRef(null);
  if (!leaderboardViewId.current) leaderboardViewId.current = createLeaderboardViewId();

  
  const [courses, setCourses] = useState([]);
  const [groups, setGroups] = useState([]);
  const [courseId, setCourseId] = useState('');
  const [days, setDays] = useState('');
  const [groupId, setGroupId] = useState('');
  const [query, setQuery] = useState('');

  
  useEffect(() => {
    (async () => {
      try {
        const list = await getCourses();
        setCourses(Array.isArray(list) ? list : []);
      } catch (e) {
        handleApiError(e, notify, 'Не удалось загрузить курсы');
      }
      try {
        const gs = await getGroups();
        setGroups(Array.isArray(gs) ? gs : []);
      } catch (e) {
        handleApiError(e, notify, 'Не удалось загрузить группы');
      }
    })();
  }, [notify]);

  const fetchEntries = useCallback(async ({ reset = true, courseFilter = '', daysFilter = '', groupFilter = '', queryFilter = '', currentPage = 0 } = {}) => {
    if (!reset && requestRef.current) return;
    requestRef.current?.abort();
    const controller = new AbortController();
    requestRef.current = controller;
    try {
      if (reset) {
        setLoading(true);
        setLoadingMore(false);
      } else setLoadingMore(true);
      setError(null);

      const params = { viewId: leaderboardViewId.current };

      if (courseFilter) params.courseId = courseFilter;

      const daysInt = parseInt(daysFilter, 10);
      if (!Number.isNaN(daysInt) && daysInt > 0) {
        params.days = daysInt;
      }

      if (groupFilter) params.groupId = groupFilter;
      if (queryFilter.trim()) params.q = queryFilter.trim();

      const nextPage = reset ? 1 : currentPage + 1;
      params.page = nextPage;
      params.pageSize = LEADERBOARD_PAGE_SIZE;

      const data = await getLeaderboard(params, { signal: controller.signal });
      if (controller.signal.aborted || requestRef.current !== controller) return;
      const parsed = normalizePagedLeaderboard(data);
      if (reset) appliedFiltersRef.current = { courseFilter, daysFilter, groupFilter, queryFilter };
      setLeaderboard((prev) => mergeLeaderboardPage(prev, parsed.items, reset));
      setPage(parsed.page);
      setHasMore(parsed.hasMore);
      setTotal(parsed.total);
    } catch (e) {
      if (controller.signal.aborted || requestRef.current !== controller) return;
      if (e?.response?.status === 429) {
        const ra = e.response?.data?.retryAfterSeconds;
        const msg = getApiErrorMessage(e, 'Энергия рейтинга закончилась');
        setError(ra ? `${msg}. Повтори через ~${Math.ceil(ra / 60)} мин.` : msg);
      } else {
        const parsed = handleApiError(e, notify, 'Не удалось загрузить топ');
        setError(parsed?.userMessage || 'Не удалось загрузить топ');
      }
    } finally {
      if (requestRef.current === controller) {
        requestRef.current = null;
        setLoading(false);
        setLoadingMore(false);
      }
    }
  }, [notify]);


  const loadEntries = ({ reset = true } = {}) => fetchEntries({
    reset,
    ...(reset ? {
      courseFilter: courseId,
      daysFilter: days,
      groupFilter: groupId,
      queryFilter: query,
    } : appliedFiltersRef.current),
    currentPage: page,
  });

  useEffect(() => {
    fetchEntries({ reset: true });
    return () => {
      requestRef.current?.abort();
      requestRef.current = null;
    };
  }, [fetchEntries]);

  return (
    <>
      <div className="space-y-4">
        <div className="flex flex-wrap items-center justify-between gap-3">
          <h1 className="text-2xl font-semibold">Топ студентов</h1>
          <QuotaPill bucket="top" />
        </div>

        
        <Card className="p-4 space-y-2">
          <div className="flex flex-wrap gap-4 items-end">
            
            <div className="flex flex-col min-w-[220px]">
              <label {...shortcutAttributes("search")} htmlFor="leaderboard-search" className="tf-hotkey-control text-xs font-medium mb-1">
                Поиск участника<ShortcutHint shortcut="search" />
              </label>
              <Input
                id="leaderboard-search"
                type="search"
                placeholder="Имя, фамилия, почта, id"
                value={query}
                onChange={(e) => setQuery(e.target.value)}
                onKeyDown={(e) => { if (e.key === 'Enter') loadEntries({ reset: true }); }}
              />
            </div>

            <div className="flex flex-col min-w-[140px]">
              <label htmlFor="course-filter" className="text-xs font-medium mb-1">
                Курс
              </label>
              <Select
                id="course-filter"
                value={courseId}
                onChange={(e) => setCourseId(e.target.value)}
              >
                <option value="">Все курсы</option>
                {courses.map((c) => (
                  <option key={c.id} value={c.id}>
                    {c.title}
                  </option>
                ))}
              </Select>
            </div>

            
            <div className="flex flex-col w-24">
              <label htmlFor="days-filter" className="text-xs font-medium mb-1">
                За последние, дней
              </label>
              <Input
                id="days-filter"
                type="number"
                min={0}
                placeholder="Напр. 7"
                value={days}
                onChange={(e) => setDays(e.target.value)}
              />
            </div>

            
            <div className="flex flex-col min-w-[180px]">
              <label htmlFor="group-filter" className="text-xs font-medium mb-1">
                Группа
              </label>
              <Select
                id="group-filter"
                value={groupId}
                onChange={(e) => setGroupId(e.target.value)}
                disabled={!groups.length}
              >
                <option value="">Все группы</option>
                {groups.map((g) => (
                  <option key={g.id} value={g.id}>
                    {g.name}
                  </option>
                ))}
              </Select>
            </div>

            
            <Button
              type="button"
              variant="primary"
              className="h-8"
              shortcut="filter" onClick={() => loadEntries({ reset: true })}
            >
              Применить
            </Button>
          </div>
        </Card>

        {loading && !entries.length && (
          <div className="tf-leaderboard-grid grid gap-3 md:grid-cols-2 xl:grid-cols-3" aria-busy="true">
            {Array.from({ length: 6 }).map((_, index) => (
              <div key={index} className="tf-leaderboard-skeleton border border-neutral-200/70 bg-[rgb(var(--card))] dark:border-neutral-800/70">
                <div className="flex h-full items-center gap-3">
                  <div className="tf-leaderboard-avatar tf-skeleton" />
                  <div className="min-w-0 flex-1">
                    <div className="tf-skeleton tf-skeleton-line mb-1.5 w-1/2" />
                    <div className="tf-skeleton tf-skeleton-line mb-1.5 w-3/4" />
                    <div className="tf-skeleton tf-skeleton-line w-2/3" />
                  </div>
                </div>
              </div>
            ))}
          </div>
        )}


        {(entries.length > 0 || (!loading && !error)) && (
          
          <>
            {podium.length === 3 && <LeaderboardPodium entries={podium} onOpenProfile={openProfile} profileOpen={Boolean(profileEntry)} />}
            <div className="tf-leaderboard-grid grid items-stretch gap-3 md:grid-cols-2 xl:grid-cols-3" aria-busy={loading || loadingMore}>
              {regular.map((e, index) => {
                const revealDelay = revealDelays.get(e) ?? 0;
                return (
                  <div
                    key={e.userId || index}
                    className="tf-leaderboard-row-enter h-full min-w-0"
                    style={{ '--tf-leaderboard-enter-delay': `${revealDelay}ms` }}
                  >
                    <LeaderboardCard entry={e} onOpenProfile={openProfile} />
                  </div>
                );
              })}
            </div>
            {entries.length > 0 && (
              <div className="mt-4 flex flex-col items-center gap-2">
                <div className="text-xs text-neutral-500">Показано {entries.length}{total ? ` из ${total}` : ''}</div>
                {hasMore && (
                  <Button variant="outline" onClick={() => loadEntries({ reset: false })} disabled={loading || loadingMore}>
                    {loadingMore ? 'Загружаем ещё…' : 'Показать ещё'}
                  </Button>
                )}
              </div>
            )}
          </>
        )}
        {error && (
          <Card className="border-rose-300 bg-rose-50 text-rose-700">
            <div className="flex items-start gap-2">
              <AlertTriangle size={18} className="mt-0.5" />
              <div className="text-sm whitespace-pre-wrap">{error}</div>
            </div>
          </Card>
        )}
      </div>
      {profileEntry && (
        <LeaderboardProfileDialog
          userId={profileEntry.userId}
          onClose={closeProfile}
          returnFocusElement={profileTriggerRef.current}
        />
      )}
    </>
  );
}
