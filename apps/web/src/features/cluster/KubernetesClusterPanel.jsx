import React, { useEffect, useRef, useState } from 'react';
import { Activity, AlertTriangle, Box, Database, FileArchive, Pause, Play, RefreshCw, Server } from 'lucide-react';
import { NavLink, useSearchParams } from 'react-router-dom';
import { downloadKubernetesLogs } from '../../api/systemStatus';
import { handleApiError } from '../../utils/handleApiError';
import { useNotify } from '../../components/notify/NotifyProvider';
import { Empty, Tag } from './ClusterShared';
import ClusterResourceCharts from './ClusterResourceCharts';
import ClusterTopologyPanel, { useClusterTopology } from './ClusterTopologyPanel';
import DatabaseReplicationFlow from './DatabaseReplicationFlow';
import EtcdPanel from './EtcdPanel';
import { bytes, cpuStealPercent, dateTime, nodeShortCode } from './clusterModel';

const hasNumber = value => value !== null && value !== undefined && Number.isFinite(Number(value));
const percentage = (value, total) => hasNumber(value) && Number(total) > 0
  ? `${Math.round(Number(value) / Number(total) * 100)}%`
  : '—';

const metricPercent = value => hasNumber(value) ? `${Number(value).toFixed(1)}%` : '—';
const stealPercent = value => `${cpuStealPercent(value).toFixed(2)}%`;

function Overview({ icon: Icon, label, value, good }) {
  return <div className={`tf-cluster-overview-item ${good === true ? 'is-good' : good === false ? 'is-warn' : 'is-muted'}`}>
    <Icon size={17} /><div><span>{label}</span><strong>{value}</strong></div>
  </div>;
}

const clusterSections = [
  { id: 'overview', label: 'Обзор', icon: Activity },
  { id: 'nodes', label: 'Узлы', icon: Server },
  { id: 'database', label: 'Базы данных', icon: Database },
  { id: 'etcd', label: 'etcd', icon: Box },
  { id: 'events', label: 'События', icon: AlertTriangle },
];

function DatabaseSection({ auto, refreshId }) {
  const { data: topologyData, error: topologyError } = useClusterTopology(auto, refreshId);
  const topology = topologyData
    ? { nodes: topologyData.nodes || [], error: topologyError || null }
    : topologyError ? { nodes: [], error: topologyError } : null;
  return <DatabaseReplicationFlow topology={topology} />;
}

export default function KubernetesClusterPanel({ section = 'overview', data, loading, updating = false, rolloutProgress, rolloutNotice, error, auto, canUpdate = false, onAuto, onRefresh, onUpdate }) {
  const notify = useNotify();
  const [search, setSearch] = useSearchParams();
  const [refreshId, setRefreshId] = useState(0);
  const [warningsOnly, setWarningsOnly] = useState(false);
  const refresh = () => { setRefreshId(value => value + 1); return onRefresh(); };
  const [exporting, setExporting] = useState(false);
  const [downloaded, setDownloaded] = useState(0);
  const exportRequest = useRef(null);
  useEffect(() => () => exportRequest.current?.abort(), []);
  const nodes = data?.nodes || [];
  const pods = data?.pods || [];
  const workloads = data?.workloads || [];
  const events = data?.events || [];
  const shownEvents = warningsOnly ? events.filter(event => event.type === 'Warning') : events;
  const selectedNodeId = search.get('node') || nodes[0]?.id;
  const selectNode = id => {
    const next = new URLSearchParams(search);
    next.set('node', id);
    setSearch(next);
  };
  const readyNodes = nodes.filter(n => n.ready).length;
  const servicePods = pods.filter(p => p.ownerKind !== 'Job');
  const activePods = servicePods.filter(p => p.phase !== 'Succeeded');
  const readyPods = activePods.filter(p => p.ready && p.phase === 'Running' && !p.deletionTimestamp).length;
  const activeWorkloads = workloads.filter(w => w.desired > 0);
  const workloadProblems = activeWorkloads.filter(w => w.ready < w.desired || w.available < w.desired);
  const dbReady = data?.databaseClusters?.length > 0 && data.databaseClusters.every(c => c.ready);
  const healthy = activeWorkloads.length > 0 && activePods.length > 0 && !!data && !error && nodes.length > 0 && readyNodes === nodes.length && nodes.every(n => !n.warnings?.length)
    && readyPods === activePods.length && workloadProblems.length === 0 && dbReady;
  const sectionLabel = clusterSections.find(item => item.id === section)?.label || 'Обзор';
  const exportLogs = async () => {
    if (exportRequest.current) return;
    const controller = new AbortController();
    exportRequest.current = controller;
    setExporting(true);
    setDownloaded(0);
    try {
      const { blob, fileName } = await downloadKubernetesLogs({ signal: controller.signal, onProgress: p => setDownloaded(p.loaded) });
      if (controller.signal.aborted) return;
      const url = URL.createObjectURL(blob);
      const link = document.createElement('a');
      link.href = url;
      link.download = fileName;
      document.body.appendChild(link);
      link.click();
      link.remove();
      setTimeout(() => URL.revokeObjectURL(url), 30000);
      notify.success('Архив Kubernetes скачан. Проверьте manifest.json: в нём отмечены недоступные и ограниченные логи.');
    } catch (e) {
      if (!controller.signal.aborted) handleApiError(e, notify, 'Не удалось скачать логи Kubernetes');
    } finally {
      if (exportRequest.current === controller) exportRequest.current = null;
      if (!controller.signal.aborted) setExporting(false);
    }
  };

  return <div className="tf-cluster">
    <div className="tf-cluster-page-head">
      <div>
        <h1>{section === 'overview' ? 'Кластер' : `Кластер · ${sectionLabel}`} <span className={`tf-cluster-health ${healthy ? 'is-good' : !data ? 'is-muted' : 'is-warn'}`}><i />{error ? 'Нет свежих данных' : healthy ? 'Сервисы готовы' : !data ? 'Подключение' : 'Требует внимания'}</span></h1>
      </div>
      <div className="tf-cluster-header-actions">
        <span className="tf-cluster-updated">Снимок · {dateTime(data?.generatedAt)}</span>
        {canUpdate && <button type="button" className="tf-cluster-button tf-cluster-diagnostics-control" disabled={!data || exporting} onClick={exportLogs}><FileArchive size={15} />{exporting ? `Сбор / загрузка${downloaded ? ` · ${bytes(downloaded)}` : '…'}` : 'Скачать логи ZIP'}</button>}
        <button type="button" className="tf-cluster-button" onClick={onAuto} aria-pressed={auto}>{auto ? <Pause size={14} /> : <Play size={14} />}{auto ? 'Авто · 10 с' : 'Авто выключено'}</button>
        <button type="button" className="tf-cluster-button" disabled={loading || updating} onClick={refresh}><RefreshCw size={15} className={loading ? 'tf-cluster-spin' : ''} />Обновить состояние</button>
        <button type="button" className="tf-cluster-button is-primary" disabled={!canUpdate || updating} onClick={onUpdate}
          title={canUpdate
            ? 'Установить последнюю успешную сборку TaskForge и применить необходимые миграции.'
            : 'Запуск доступен только суперадминистратору.'}>
          <RefreshCw size={15} className={updating ? 'tf-cluster-spin' : ''} />{updating
            ? `Обновление ${rolloutProgress?.completed || 0}/${rolloutProgress?.workloadCount || '…'}`
            : 'Обновить кластер'}
        </button>
      </div>
    </div>
    {error && <div role="alert" className="tf-cluster-callout is-warn"><AlertTriangle size={18} />{error}</div>}
    {rolloutNotice && <div role="status" className="tf-cluster-callout is-warn"><AlertTriangle size={18} />{rolloutNotice}</div>}
    {!data ? <section className="tf-cluster-panel"><Empty>{loading ? 'Получаем состояние Kubernetes…' : 'Kubernetes API недоступен. Проверьте observability-api, RBAC и сеть.'}</Empty></section> : <>
      <nav className="tf-cluster-tabs tf-cluster-section-nav" aria-label="Страницы кластера">
        {clusterSections.map(({ id, label, icon: Icon }) => <NavLink key={id} to={id === 'overview' ? '/admin/cluster' : `/admin/cluster/${id}`} end>
          <Icon size={15} /><span>{label}</span>
          {id === 'nodes' && <Tag tone="muted">{nodes.length}</Tag>}
          {id === 'database' && <Tag tone="muted">{data.databaseClusters?.length || 0}</Tag>}
          {id === 'events' && <Tag tone="muted">{events.length}</Tag>}
        </NavLink>)}
      </nav>
      {section === 'overview' && <div className="tf-cluster-main-content">
        <section className="tf-cluster-overview" aria-label="Сводка Kubernetes">
          <Overview icon={Server} label="Узлы" value={`${readyNodes}/${nodes.length}`} good={nodes.length > 0 && readyNodes === nodes.length} />
          <Overview icon={Box} label="Поды сервисов" value={`${readyPods}/${activePods.length}`} good={activePods.length > 0 && readyPods === activePods.length} />
          <Overview icon={Activity} label="Сервисы" value={`${activeWorkloads.length - workloadProblems.length}/${activeWorkloads.length}`} good={activeWorkloads.length > 0 && workloadProblems.length === 0} />
          <Overview icon={Database} label="Узлы PostgreSQL" value={`${data.databaseClusters?.filter(c => c.ready).length || 0}/${data.databaseClusters?.length || 0}`} good={dbReady} />
        </section>
        {workloadProblems.length > 0 && <div className="tf-cluster-callout is-warn" role="status">Не готовы · {workloadProblems.map(w => w.name).join(', ')}</div>}
        <ClusterResourceCharts nodes={nodes} now={Date.parse(data.generatedAt) || Date.now()} />
      </div>}
      {section === 'nodes' && <div className="tf-cluster-main-content">
        <section className="tf-cluster-panel" aria-label="Выбор сервера">
          <div className="tf-cluster-server-grid">
            {nodes.map(node => (
              <button key={node.id} type="button" className={`tf-cluster-server-picker${selectedNodeId === node.id ? ' is-selected' : ''}`} onClick={() => selectNode(node.id)} aria-pressed={selectedNodeId === node.id}>
                <span className="tf-cluster-server-picker-head"><span className="tf-cluster-server-mark"><Server size={18} /></span><span className="tf-cluster-server-picker-name"><strong>{node.id}</strong><span><Tag>{nodeShortCode(node.id)}</Tag><Tag tone={node.ready ? 'good' : 'bad'} dot>{node.ready ? 'На связи' : 'Недоступен'}</Tag></span></span></span>
                <span className="tf-cluster-server-picker-metrics">
                  <span><small>CPU</small><strong>{metricPercent(node.cpuPercent)}</strong></span>
                  <span><small>STEAL</small><strong>{stealPercent(node.cpuStealPercent)}</strong></span>
                  <span><small>RAM</small><strong>{percentage(node.memoryUsedBytes, node.memoryTotalBytes)}</strong></span>
                  <span><small>ДИСК</small><strong>{percentage(node.diskUsedBytes, node.diskTotalBytes)}</strong></span>
                </span>
              </button>
            ))}
            {!nodes.length && <Empty>Узлы не найдены.</Empty>}
          </div>
        </section>
        <ClusterTopologyPanel auto={auto} refreshId={refreshId} snapshot={data} onRefresh={onRefresh} selectedNodeId={selectedNodeId} canViewLogs={canUpdate} onSelect={selectNode} />
      </div>}
      {section === 'database' && <div className="tf-cluster-main-content"><DatabaseSection auto={auto} refreshId={refreshId} /></div>}
      {section === 'etcd' && <div className="tf-cluster-main-content"><EtcdPanel refreshId={refreshId} nodes={nodes} auto={auto} canManage={canUpdate} /></div>}
      {section === 'events' && <div className="tf-cluster-main-content">
        <section className="tf-cluster-panel">
          <div className="tf-cluster-panel-head"><div className="tf-cluster-heading"><h2>События Kubernetes</h2><Tag>{shownEvents.length}</Tag></div><button type="button" className="tf-cluster-button" aria-pressed={warningsOnly} onClick={() => setWarningsOnly(value => !value)}>Только предупреждения</button></div>
          <div className="tf-cluster-table-scroll"><table className="tf-cluster-table"><thead><tr><th>Время</th><th>Объект</th><th>Причина</th><th>Сообщение</th></tr></thead><tbody>
            {shownEvents.map((event, i) => <tr key={`${event.namespace}/${event.object}/${event.at}/${i}`}><td>{dateTime(event.at)}</td><td>{event.object}<small>{event.namespace}</small></td><td><Tag tone={event.type === 'Warning' ? 'warn' : 'muted'}>{event.reason}</Tag>{event.count > 1 && <small>×{event.count}</small>}</td><td>{event.message}</td></tr>)}
          </tbody></table>{!shownEvents.length && <Empty>{warningsOnly ? 'Предупреждений нет.' : 'Событий нет.'}</Empty>}</div>
        </section>
        {canUpdate && <p className="tf-cluster-muted">ZIP содержит доступные текущие и предыдущие stdout/stderr контейнеров приложения и БД на всех узлах, init-контейнеры, снимок и manifest.json. До 2 МиБ на лог и 256 МиБ суммарно до сжатия. Удалённые Pod, старые ротации и системные журналы хоста недоступны через этот API. Архив может содержать приватные данные — не публикуйте его.</p>}
      </div>}
    </>}
  </div>;
}
