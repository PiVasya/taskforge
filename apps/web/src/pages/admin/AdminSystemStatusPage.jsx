import React, { useCallback, useEffect, useRef, useState } from 'react';
import { getSystemStatus, getKubernetesClusterRollout, updateKubernetesCluster } from '../../api/systemStatus';
import { useAuth } from '../../auth/AuthContext';
import { handleApiError } from '../../utils/handleApiError';
import { useNotify } from '../../components/notify/NotifyProvider';
import KubernetesClusterPanel from '../../features/cluster/KubernetesClusterPanel';
import '../../features/cluster/cluster.css';

export default function AdminSystemStatusPage() {
  const user = useAuth()?.user;
  const notify = useNotify();
  const [data, setData] = useState(null);
  const [loading, setLoading] = useState(false);
  const [updating, setUpdating] = useState(false);
  const [rolloutProgress, setRolloutProgress] = useState(null);
  const [error, setError] = useState('');
  const [auto, setAuto] = useState(true);
  const request = useRef(null);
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

  const updateCluster = useCallback(async () => {
    if (updating) return;
    setUpdating(true);
    setRolloutProgress(null);
    try {
      let result = await updateKubernetesCluster();
      setRolloutProgress(result);
      while (result.phase === 'running') {
        await new Promise(resolve => setTimeout(resolve, 3000));
        result = await getKubernetesClusterRollout(result.updateId);
        setRolloutProgress(result);
      }
      if (result.phase === 'failed') {
        notifyRef.current.error(`Обновление остановлено на ${result.failedWorkload || 'workload'}: ${result.error || 'не удалось дождаться готовности'}`);
      } else {
        notifyRef.current.success(`Обновление завершено: ${result.completed}/${result.workloadCount} workload готовы.`);
      }
      await load(true);
    } catch (e) {
      handleApiError(e, notifyRef.current, 'Не удалось запустить обновление кластера');
    } finally {
      setUpdating(false);
    }
  }, [load, updating]);

  useEffect(() => {
    load();
    return () => { request.current?.abort(); request.current = null; };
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

  return <KubernetesClusterPanel data={data} loading={loading} updating={updating} error={error} auto={auto}
    rolloutProgress={rolloutProgress} canUpdate={String(user?.role || '').toLowerCase() === 'superadmin'}
    onAuto={() => setAuto(value => !value)} onRefresh={() => load()} onUpdate={updateCluster} />;
}
