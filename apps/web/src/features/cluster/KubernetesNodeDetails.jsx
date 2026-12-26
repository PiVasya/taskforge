import React, { useEffect, useMemo, useRef, useState } from 'react';
import { Box, ChevronDown, Clock3, FileText, X } from 'lucide-react';
import { getKubernetesContainerLogs } from '../../api/systemStatus';
import { Empty, Metric, Tag } from './ClusterShared';
import { bytes, cpuStealPercent, dateTime, duration } from './clusterModel';

const stateLabels = { running: 'Работает', waiting: 'Ожидает', terminated: 'Завершён', unknown: 'Нет состояния' };
const logKey = (pod, container, previous) => `${pod.namespace}/${pod.name}/${container.name}/${previous ? 'previous' : 'current'}`;

export default function KubernetesNodeDetails({ node, topologyNode, pods, canViewLogs = false, onClose }) {
  const [activeLog, setActiveLog] = useState(null);
  const [logText, setLogText] = useState('');
  const [logError, setLogError] = useState('');
  const [loadingLog, setLoadingLog] = useState(false);
  const request = useRef(null);
  const nodePods = useMemo(() => pods.filter(pod => pod.nodeName === node.id), [pods, node.id]);
  const host = topologyNode?.report?.host || {};
  const cpuPercent = node.cpuPercent ?? host.cpuPercent;
  const memoryUsedBytes = node.memoryUsedBytes ?? host.memoryUsed;
  const memoryTotalBytes = node.memoryTotalBytes ?? host.memoryTotal;
  const diskUsedBytes = node.diskUsedBytes ?? host.diskUsed;
  const diskTotalBytes = node.diskTotalBytes ?? host.diskTotal;
  const temperatureC = node.temperatureC ?? host.temperatureC;
  const cpuSteal = cpuStealPercent(node.cpuStealPercent);
  const running = nodePods.reduce((count, pod) => count + pod.containers.filter(container => container.state === 'running').length, 0);

  useEffect(() => () => request.current?.abort(), []);
  useEffect(() => {
    request.current?.abort();
    setActiveLog(null);
    setLogText('');
    setLogError('');
  }, [node.id]);
  useEffect(() => {
    if (!canViewLogs) {
      request.current?.abort();
      setActiveLog(null);
      setLogText('');
      setLogError('');
      setLoadingLog(false);
    }
  }, [canViewLogs]);

  const showLog = async (pod, container, previous = false) => {
    if (!canViewLogs) return;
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
    <div className="tf-cluster-node-metric-grid">
      <Metric label="CPU" value={cpuPercent === null || cpuPercent === undefined ? '—' : `${Number(cpuPercent).toFixed(1)}%`} hint={`CPU steal ${cpuSteal.toFixed(2)}% · ${node.cpuCapacity || host.cpuCount || '—'} vCPU`} />
      <Metric label="Оперативная память" value={`${bytes(memoryUsedBytes)} / ${bytes(memoryTotalBytes)}`} hint={`${node.memoryAllocatable || '—'} / ${node.memoryCapacity || '—'} для workload`} />
      <Metric label="Диск узла" value={`${bytes(diskUsedBytes)} / ${bytes(diskTotalBytes)}`} />
      <Metric label="Температура" value={temperatureC === null || temperatureC === undefined ? '—' : `${Number(temperatureC).toFixed(1)} °C`} hint={node.temperatureLabel || undefined} />
      <Metric label="Uptime" value={node.startedAt ? duration(Math.max(0, (Date.now() - Date.parse(node.startedAt)) / 1000)) : host.uptimeSeconds == null ? '—' : duration(Number(host.uptimeSeconds))} />
      <Metric label="Система" value={`${node.osImage || '—'} · ${node.architecture || '—'}`} hint={`${node.kubeletVersion || '—'} · ${dateTime(node.hostMetricsAt || node.metricsAt || host.metricsAt)}`} />
    </div>
    {node.warnings?.length > 0 && <div className="tf-cluster-node-warning-list">{node.warnings.map(warning => <Tag key={warning} tone="warn">{warning}</Tag>)}</div>}
    {node.metricsError && !topologyNode?.report?.host && <p className="tf-cluster-callout is-warn mx-3" role="status">{node.metricsError}</p>}
    {!nodePods.length ? <Empty>На этом сервере сейчас нет Pod.</Empty> : <div className="tf-cluster-pod-list">{nodePods.flatMap(pod => !pod.containers.length
      ? [<article className="tf-cluster-container-row is-empty" key={`${pod.namespace}/${pod.name}`}>
          <span className="tf-cluster-pod-identity"><strong title={pod.name}>{pod.name}</strong><small>{pod.namespace}</small></span>
          <span className="tf-cluster-container-identity"><span>Нет контейнеров</span></span>
          <Tag tone={pod.ready && pod.phase === 'Running' ? 'good' : pod.phase === 'Failed' ? 'bad' : 'warn'}>{pod.deletionTimestamp ? 'Удаляется' : pod.ready ? 'Готов' : pod.phase}</Tag>
          <span className="tf-cluster-container-restarts">—</span>
          <span />
        </article>]
      : pod.containers.map(container => {
        const key = logKey(pod, container, false);
        const previousKey = logKey(pod, container, true);
        const state = container.state || 'unknown';
        const podStatus = pod.deletionTimestamp ? 'Удаляется' : pod.phase === 'Running' && !pod.ready ? 'Pod не готов' : pod.ready ? 'Готов' : pod.phase;
        const containerStatus = state === 'running' && container.ready ? 'Работает' : stateLabels[state] || state;
        const completedSuccessfully = state === 'terminated' && container.reason === 'Completed';
        const tone = pod.phase === 'Failed' || state === 'waiting' ? 'bad' : (completedSuccessfully || (pod.ready && state === 'running' && container.ready)) ? 'good' : 'warn';
        return <article className="tf-cluster-container-row" key={`${pod.namespace}/${pod.name}/${container.name}`}>
          <span className="tf-cluster-pod-identity"><strong title={pod.name}>{pod.name}</strong><small>{pod.namespace}</small></span>
          <span className="tf-cluster-container-identity"><strong>{container.init ? 'init · ' : container.ephemeral ? 'debug · ' : ''}{container.name}</strong><small title={container.image}>{container.image}</small></span>
          <Tag dot tone={tone}>{podStatus} · {containerStatus}{container.reason ? ` · ${container.reason}` : ''}</Tag>
          <span className="tf-cluster-container-restarts" title="Рестартов">R {container.restarts}</span>
          <div className="tf-cluster-container-log-actions">{canViewLogs && <><button type="button" className="tf-cluster-button" disabled={loadingLog} aria-expanded={activeLog === key} onClick={() => showLog(pod, container)}><FileText size={14} />{activeLog === key ? 'Скрыть' : 'Лог'}</button>{container.restarts > 0 && <button type="button" className="tf-cluster-button" disabled={loadingLog} aria-label={`Лог контейнера ${container.name} до последнего рестарта`} title="Лог экземпляра контейнера, завершившегося при последнем рестарте" aria-expanded={activeLog === previousKey} onClick={() => showLog(pod, container, true)}><Clock3 size={14} />{activeLog === previousKey ? 'Скрыть' : 'До рестарта'}</button>}</>}</div>
          {canViewLogs && (activeLog === key || activeLog === previousKey) ? <div className="tf-cluster-log-view">{loadingLog ? <p className="tf-cluster-muted"><ChevronDown size={14} /> Загружаем лог…</p> : logError ? <p className="tf-cluster-callout is-warn" role="alert">{logError}</p> : <><header><span>{activeLog === previousKey ? 'Контейнер до последнего рестарта' : 'Текущий контейнер'} · последние строки</span><span>Ограничено до 512 КиБ</span></header><pre>{logText}</pre></>}</div> : null}
        </article>;
      }))}</div>}
  </section>;
}
