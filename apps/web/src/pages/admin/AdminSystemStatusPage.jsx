import React, { useCallback, useEffect, useRef, useState } from 'react';
import { Navigate, useParams } from 'react-router-dom';
import { getSystemStatus, getKubernetesClusterRollout, getActiveKubernetesClusterRollout, updateKubernetesCluster } from '../../api/systemStatus';
import { useAuth } from '../../auth/AuthContext';
import { emitAuthRequired } from '../../auth/authEvents';
import { handleApiError } from '../../utils/handleApiError';
import { useNotify } from '../../components/notify/NotifyProvider';
import KubernetesClusterPanel from '../../features/cluster/KubernetesClusterPanel';
import '../../features/cluster/cluster.css';

const wait = (milliseconds, signal) => new Promise(resolve => {
  let timer;
  const finish = () => {
    clearTimeout(timer);
    signal?.removeEventListener('abort', finish);
    resolve();
  };
  timer = setTimeout(finish, milliseconds);
  signal?.addEventListener('abort', finish, { once: true });
  if (signal?.aborted) finish();
});

export default function AdminSystemStatusPage() {
  const { section: routeSection } = useParams();
  const section = routeSection || 'overview';
  const user = useAuth()?.user;
  const notify = useNotify();
  const [data, setData] = useState(null);
  const [loading, setLoading] = useState(false);
  const [updating, setUpdating] = useState(false);
  const [rolloutProgress, setRolloutProgress] = useState(null);
  const [rolloutNotice, setRolloutNotice] = useState('');
  const [error, setError] = useState('');
  const [auto, setAuto] = useState(true);
  const request = useRef(null);
  const rolloutRequest = useRef(null);
  const notifyRef = useRef(notify);
  notifyRef.current = notify;

  const load = useCallback(async (silent = false) => {
    if (request.current) return;
    const controller = new AbortController();
    request.current = controller;
    setLoading(true);
    try {
      const snapshot = await getSystemStatus({ signal: controller.signal });
      if (snapshot?.mode !== 'kubernetes'
        || !['nodes', 'pods', 'workloads', 'events'].every(key => Array.isArray(snapshot[key]))) {
        throw new Error('Некорректный ответ телеметрии Kubernetes');
      }
      if (!controller.signal.aborted) {
        setData(snapshot);
        setError('');
      }
    } catch (e) {
      if (!controller.signal.aborted) {
        if (Number(e?.response?.status) === 401) emitAuthRequired();
        setError(e?.response?.data?.code === 'KUBERNETES_TELEMETRY_DISABLED'
          ? 'Телеметрия Kubernetes отключена в observability-api.'
          : 'Не удалось обновить состояние Kubernetes. Последний полученный снимок может быть устаревшим.');
        if (!silent) handleApiError(e, notifyRef.current, 'Не удалось получить состояние кластера');
      }
    } finally {
      if (request.current === controller) request.current = null;
      if (!controller.signal.aborted) setLoading(false);
    }
  }, []);

  const monitorRollout = useCallback(async (initial, controller) => {
    let result = initial;
    let retryDelay = 3000;
    setRolloutProgress(result);
    setRolloutNotice('');
    while (result?.phase === 'running' && !controller.signal.aborted) {
      await wait(retryDelay, controller.signal);
      if (controller.signal.aborted) return;
      try {
        const next = await getKubernetesClusterRollout(result.updateId, { signal: controller.signal });
        if (!next) throw new Error('Empty Kubernetes rollout status');
        result = next;
        setRolloutProgress(result);
        setRolloutNotice('');
        retryDelay = 3000;
      } catch (e) {
        if (controller.signal.aborted) return;
        if (Number(e?.response?.status) === 401) {
          setRolloutNotice('Сессия истекла. Войди снова — обновление продолжится, а его статус восстановится после входа.');
          emitAuthRequired();
          return;
        }
        setRolloutNotice('Связь со статусом обновления временно потеряна. Обновление продолжает выполняться; повторяю проверку.');
        retryDelay = Math.min(Math.max(3000, retryDelay * 2), 15000);
      }
    }
    if (controller.signal.aborted) return;
    if (result?.phase === 'failed') {
      notifyRef.current.error(`Обновление остановлено на ${result.failedWorkload || 'workload'}: ${result.error || 'не удалось дождаться готовности'}`);
    } else if (result?.phase === 'succeeded') {
      const release = result.releaseCommit ? ` · ${result.releaseCommit.slice(0, 12)}` : '';
      notifyRef.current.success(`CI release применён${release}: ${result.completed}/${result.workloadCount} этапов выполнено.`);
    }
    setRolloutNotice('');
    await load(true);
  }, [load]);

  const followRollout = useCallback(async (initial, controller) => {
    if (rolloutRequest.current !== controller) return;
    try {
      await monitorRollout(initial, controller);
    } finally {
      if (rolloutRequest.current === controller) {
        rolloutRequest.current = null;
        setUpdating(false);
        setRolloutNotice('');
      }
    }
  }, [monitorRollout]);

  const updateCluster = useCallback(async () => {
    if (rolloutRequest.current) return;
    const controller = new AbortController();
    rolloutRequest.current = controller;
    setUpdating(true);
    setRolloutProgress(null);
    setRolloutNotice('');
    try {
      let result;
      try {
        result = await updateKubernetesCluster({ signal: controller.signal });
      } catch (e) {
        if (controller.signal.aborted) return;
        // The API may accept the background rollout even if the response is lost.
        // Reconcile before telling the user to retry, so we never hide an active run.
        try {
          result = await getActiveKubernetesClusterRollout({ signal: controller.signal });
        } catch (reconcileError) {
          if (Number(e?.response?.status) === 401 || Number(reconcileError?.response?.status) === 401) emitAuthRequired();
          if (!controller.signal.aborted) handleApiError(e, notifyRef.current, 'Не удалось подтвердить запуск обновления кластера');
          return;
        }
        if (!result) {
          handleApiError(e, notifyRef.current, 'Не удалось запустить обновление кластера');
          return;
        }
      }
      await followRollout(result, controller);
    } catch (e) {
      if (!controller.signal.aborted) {
        if (Number(e?.response?.status) === 401) emitAuthRequired();
        handleApiError(e, notifyRef.current, 'Не удалось запустить обновление кластера');
      }
    } finally {
      if (rolloutRequest.current === controller) {
        rolloutRequest.current = null;
        setUpdating(false);
        setRolloutNotice('');
      }
    }
  }, [followRollout]);

  useEffect(() => {
    const lookup = new AbortController();
    getActiveKubernetesClusterRollout({ signal: lookup.signal }).then(active => {
      if (!active || lookup.signal.aborted || rolloutRequest.current) return;
      const controller = new AbortController();
      rolloutRequest.current = controller;
      setUpdating(true);
      void followRollout(active, controller);
    }).catch(() => {
      // Initial recovery is best-effort. The explicit update action also reconciles
      // with the active server-side rollout before it can create another one.
    });
    return () => lookup.abort();
  }, [followRollout]);

  useEffect(() => {
    load();
    return () => {
      request.current?.abort();
      request.current = null;
      rolloutRequest.current?.abort();
      rolloutRequest.current = null;
    };
  }, [load]);

  useEffect(() => {
    if (!auto) return undefined;
    const refreshVisible = () => { if (document.visibilityState !== 'hidden') load(true); };
    const timer = setInterval(refreshVisible, 10000);
    document.addEventListener('visibilitychange', refreshVisible);
    return () => {
      clearInterval(timer);
      document.removeEventListener('visibilitychange', refreshVisible);
    };
  }, [load, auto]);

  if (routeSection === 'overview' || (routeSection && !['nodes', 'database', 'etcd', 'events'].includes(routeSection))) return <Navigate to="/admin/cluster" replace />;

  return <KubernetesClusterPanel section={section} data={data} loading={loading} updating={updating} error={error} auto={auto}
    rolloutProgress={rolloutProgress} rolloutNotice={rolloutNotice} canUpdate={String(user?.role || '').toLowerCase() === 'superadmin'}
    onAuto={() => setAuto(value => !value)} onRefresh={() => load()} onUpdate={updateCluster} />;
}
