import React, { useEffect, useMemo, useRef, useState } from 'react';
import { Box, ChevronDown, Clock3, FileText, X } from 'lucide-react';
import { getKubernetesContainerLogs } from '../../api/systemStatus';
import { Empty, Tag } from './ClusterShared';

const stateLabels = { running: 'Работает', waiting: 'Ожидает', terminated: 'Завершён', unknown: 'Нет состояния' };
const logKey = (pod, container, previous) => `${pod.namespace}/${pod.name}/${container.name}/${previous ? 'previous' : 'current'}`;

export default function KubernetesNodeDetails({ node, pods, onClose }) {
  const [activeLog, setActiveLog] = useState(null);
  const [logText, setLogText] = useState('');
  const [logError, setLogError] = useState('');
  const [loadingLog, setLoadingLog] = useState(false);
  const request = useRef(null);
  const nodePods = useMemo(() => pods.filter(pod => pod.nodeName === node.id), [pods, node.id]);
  const running = nodePods.reduce((count, pod) => count + pod.containers.filter(container => container.state === 'running').length, 0);

  useEffect(() => () => request.current?.abort(), []);
  useEffect(() => {
    request.current?.abort();
    setActiveLog(null);
    setLogText('');
    setLogError('');
  }, [node.id]);

  const showLog = async (pod, container, previous = false) => {
    const key = logKey(pod, container, previous);
    if (activeLog === key) {
      setActiveLog(null);
      setLogText('');
      setLogError('');
      return;
    }
    request.current?.abort();
    const controller = new AbortController();
    request.current = controller;
    setActiveLog(key);
    setLoadingLog(true);
    setLogError('');
    setLogText('');
    try {
      const text = await getKubernetesContainerLogs({ namespace: pod.namespace, pod: pod.name, container: container.name, previous, signal: controller.signal });
      if (!controller.signal.aborted) setLogText(text || 'Лог пуст.');
    } catch (error) {
      if (!controller.signal.aborted) setLogError(error?.response?.data?.message || error?.message || 'Не удалось прочитать лог контейнера.');
    } finally {
      if (request.current === controller) request.current = null;
      if (!controller.signal.aborted) setLoadingLog(false);
    }
  };

  return <section id="tf-cluster-node-details" className="tf-cluster-panel tf-cluster-node-details" aria-label={`Сервер ${node.id}: запущенные контейнеры`}>
    <div className="tf-cluster-panel-head"><div className="tf-cluster-heading"><Box size={18} /><h2>{node.id}</h2><Tag>{running} запущено</Tag><Tag tone="muted">{nodePods.length} Pod</Tag></div><button type="button" className="tf-cluster-icon" onClick={onClose} aria-label="Закрыть детали сервера"><X size={18} /></button></div>
    {!nodePods.length ? <Empty>На этом сервере сейчас нет Pod.</Empty> : <div className="tf-cluster-pod-list">{nodePods.map(pod => <article className="tf-cluster-pod-card" key={`${pod.namespace}/${pod.name}`}>
      <header><div><strong>{pod.name}</strong><small>{pod.namespace} · {pod.phase}{pod.deletionTimestamp ? ' · удаляется' : ''}</small></div><Tag tone={pod.ready && pod.phase === 'Running' ? 'good' : pod.phase === 'Failed' ? 'bad' : 'warn'}>{pod.ready ? 'Готов' : pod.phase}</Tag></header>
      {!pod.containers.length ? <p className="tf-cluster-muted">Контейнеры не объявлены.</p> : <div className="tf-cluster-container-list">{pod.containers.map(container => {
        const key = logKey(pod, container, false);
        const previousKey = logKey(pod, container, true);
        const state = container.state || 'unknown';
        return <div className="tf-cluster-running-container" key={`${pod.namespace}/${pod.name}/${container.name}`}>
          <div className="tf-cluster-running-container-head"><div><strong>{container.init ? 'init · ' : container.ephemeral ? 'debug · ' : ''}{container.name}</strong><small>{container.image}</small></div><Tag dot tone={state === 'running' && container.ready ? 'good' : state === 'terminated' ? 'muted' : 'warn'}>{stateLabels[state] || state}{container.reason ? ` · ${container.reason}` : ''}</Tag></div>
          <div className="tf-cluster-running-container-meta"><span>Рестартов: {container.restarts}</span>{container.ready && <span>Ready</span>}</div>
          <div className="tf-cluster-container-log-actions"><button type="button" className="tf-cluster-button" disabled={loadingLog} aria-expanded={activeLog === key} onClick={() => showLog(pod, container)}><FileText size={14} />{activeLog === key ? 'Скрыть лог' : 'Текущий лог'}</button>{container.restarts > 0 && <button type="button" className="tf-cluster-button" disabled={loadingLog} aria-expanded={activeLog === previousKey} onClick={() => showLog(pod, container, true)}><Clock3 size={14} />Предыдущий запуск</button>}</div>
          {activeLog === key || activeLog === previousKey ? <div className="tf-cluster-log-view">{loadingLog ? <p className="tf-cluster-muted"><ChevronDown size={14} /> Загружаем лог…</p> : logError ? <p className="tf-cluster-callout is-warn" role="alert">{logError}</p> : <><header><span>{activeLog === previousKey ? 'Предыдущий контейнер' : 'Текущий контейнер'} · последние строки</span><span>Ограничено до 512 КиБ</span></header><pre>{logText}</pre></>}</div> : null}
        </div>;
      })}</div>}
    </article>)}</div>}
  </section>;
}
