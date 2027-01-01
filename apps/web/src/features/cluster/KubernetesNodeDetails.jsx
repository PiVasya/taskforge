import React, { useEffect, useMemo, useRef, useState } from 'react';
import { Box, ChevronDown, Clock3, FileText, Search } from 'lucide-react';
import { getKubernetesContainerLogs } from '../../api/systemStatus';
import { Empty, Metric, Tag } from './ClusterShared';
import { bytes, containerState, cpuStealPercent, dateTime, duration } from './clusterModel';

const logKey = (pod, container, previous) => `${pod.namespace}/${pod.name}/${container.name}/${previous ? 'previous' : 'current'}`;

export default function KubernetesNodeDetails({ node, topologyNode, pods, canViewLogs = false }) {
  const [filter, setFilter] = useState('');
  const [problems, setProblems] = useState(false);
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
  const rows = nodePods.flatMap(pod => (pod.containers?.length ? pod.containers : [null]).map(container => {
    const [label, tone] = containerState(pod, container);
    return { pod, container, label, tone };
  }));
  const running = rows.filter(row => row.container?.state === 'running').length;
  const query = filter.trim().toLowerCase();
  const matches = rows.filter(({ pod, container, tone }) =>
    (!problems || tone === 'bad' || tone === 'warn') &&
    [pod.name, pod.namespace, container?.name, container?.image].some(value => value?.toLowerCase().includes(query)));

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
      request.current?.abort();
      setLoadingLog(false);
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
    <div className="tf-cluster-panel-head"><div className="tf-cluster-heading"><Box size={18} /><h2>{node.id}</h2><Tag>{running} запущено</Tag><Tag>{matches.length} из {rows.length}</Tag></div>
      <div className="tf-cluster-header-actions">
        <label className="tf-cluster-filter"><Search size={14} /><input type="search" value={filter} onChange={event => setFilter(event.target.value)} aria-label="Поиск контейнеров" placeholder="Имя, образ или пространство" /></label>
        <button type="button" className="tf-cluster-button" aria-pressed={problems} onClick={() => setProblems(value => !value)}>Только проблемы</button>
      </div></div>
    <div className="tf-cluster-node-metric-grid">
      <Metric label="CPU" value={cpuPercent === null || cpuPercent === undefined ? '—' : `${Number(cpuPercent).toFixed(1)}%`} hint={`CPU steal ${cpuStealPercent(node.cpuStealPercent).toFixed(2)}% · ${node.cpuCapacity || host.cpuCount || '—'} vCPU`} />
      <Metric label="Оперативная память" value={`${bytes(memoryUsedBytes)} / ${bytes(memoryTotalBytes)}`}  />
      <Metric label="Диск узла" value={`${bytes(diskUsedBytes)} / ${bytes(diskTotalBytes)}`} />
      <Metric label="Температура" value={temperatureC === null || temperatureC === undefined ? '—' : `${Number(temperatureC).toFixed(1)} °C`} hint={node.temperatureLabel || undefined} />
      <Metric label="Время работы" value={node.startedAt ? duration(Math.max(0, (Date.now() - Date.parse(node.startedAt)) / 1000)) : host.uptimeSeconds == null ? '—' : duration(Number(host.uptimeSeconds))} />
      <Metric label="Система" value={`${node.osImage || '—'} · ${node.architecture || '—'}`} hint={`${node.kubeletVersion || '—'} · ${dateTime(node.hostMetricsAt || node.metricsAt || host.metricsAt)}`} />
    </div>
    {node.warnings?.length > 0 && <div className="tf-cluster-node-warning-list">{node.warnings.map(warning => <Tag key={warning} tone="warn">{warning}</Tag>)}</div>}
    {node.metricsError && !topologyNode?.report?.host && <p className="tf-cluster-callout is-warn mx-3" role="status">{node.metricsError}</p>}
    {!matches.length ? <Empty>{nodePods.length ? 'Нет подходящих контейнеров.' : 'На сервере нет подов.'}</Empty> : <div className="tf-cluster-pod-list">{matches.map(({ pod, container, tone, label }) => {
        if (!container) return <article className="tf-cluster-container-row is-empty" key={`${pod.namespace}/${pod.name}`}>
          <span className="tf-cluster-pod-identity"><strong title={pod.name}>{pod.name}</strong><small>{pod.namespace}</small></span>
          <span>Нет контейнеров</span><Tag tone={tone}>{label}</Tag>
        </article>;
        const key = logKey(pod, container, false);
        const previousKey = logKey(pod, container, true);
        return <article className="tf-cluster-container-row" key={`${pod.namespace}/${pod.name}/${container.name}`}>
          <span className="tf-cluster-pod-identity"><strong title={pod.name}>{pod.name}</strong><small>{pod.namespace}</small></span>
          <span className="tf-cluster-container-identity"><strong>{container.init ? 'init · ' : container.ephemeral ? 'debug · ' : ''}{container.name}</strong><small title={container.image}>{container.image}</small></span>
          <Tag dot tone={tone} title={[pod.phase, container.state, container.reason].filter(Boolean).join(' · ')}>{label}</Tag>
          <span className="tf-cluster-container-restarts" title="Рестартов">R {container.restarts}</span>
          <div className="tf-cluster-container-log-actions">{canViewLogs && <><button type="button" className="tf-cluster-button" aria-expanded={activeLog === key} onClick={() => showLog(pod, container)}><FileText size={14} />{activeLog === key ? 'Скрыть' : 'Лог'}</button>{container.restarts > 0 && <button type="button" className="tf-cluster-button" aria-label={`Лог контейнера ${container.name} до последнего рестарта`} title="Лог экземпляра контейнера, завершившегося при последнем рестарте" aria-expanded={activeLog === previousKey} onClick={() => showLog(pod, container, true)}><Clock3 size={14} />{activeLog === previousKey ? 'Скрыть' : 'До рестарта'}</button>}</>}</div>
          {canViewLogs && (activeLog === key || activeLog === previousKey) ? <div className="tf-cluster-log-view">{loadingLog ? <p className="tf-cluster-muted"><ChevronDown size={14} /> Загружаем лог…</p> : logError ? <p className="tf-cluster-callout is-warn" role="alert">{logError}</p> : <><header><span>{activeLog === previousKey ? 'Контейнер до последнего рестарта' : 'Текущий контейнер'} · последние строки</span><span>Ограничено до 512 КиБ</span></header><pre>{logText}</pre></>}</div> : null}
        </article>;
      })}</div>}
  </section>;
}
