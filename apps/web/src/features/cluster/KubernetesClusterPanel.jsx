import React, { useEffect, useRef, useState } from 'react';
import { Activity, AlertTriangle, Box, Database, FileArchive, Pause, Play, RefreshCw, Server } from 'lucide-react';
import { downloadKubernetesLogs } from '../../api/systemStatus';
import { handleApiError } from '../../utils/handleApiError';
import { useNotify } from '../../components/notify/NotifyProvider';
import { Empty, Tag, Metric, ResourceBar } from './ClusterShared';
import ClusterResourceCharts from './ClusterResourceCharts';
import KubernetesNodeDetails from './KubernetesNodeDetails';
import ClusterTopologyPanel from './ClusterTopologyPanel';
import { bytes, dateTime, duration, nodeShortCode } from './clusterModel';

const memory = (quantity) => {
  const match = /^(\d+)(Ki|Mi|Gi|Ti)?$/.exec(String(quantity || ''));
  if (!match) return quantity || '—';
  const scale = { Ki: 1024, Mi: 1024 ** 2, Gi: 1024 ** 3, Ti: 1024 ** 4 };
  return bytes(Number(match[1]) * (scale[match[2]] || 1));
};

function Overview({ icon: Icon, label, value, hint, good }) {
  return <div className={`tf-cluster-overview-item ${good === true ? 'is-good' : good === false ? 'is-warn' : 'is-muted'}`}>
    <Icon size={17} /><div><span>{label}</span><strong>{value}</strong><small>{hint}</small></div>
  </div>;
}

function PodState({ pod }) {
  const good = pod.phase === 'Succeeded' || (pod.ready && !pod.deletionTimestamp);
  return <Tag dot tone={good ? 'good' : pod.phase === 'Failed' ? 'bad' : 'warn'}>{pod.deletionTimestamp ? 'Terminating' : pod.phase === 'Running' && !pod.ready ? 'Not ready' : pod.phase}</Tag>;
}

// A real Kubernetes snapshot, not an imitation of the retired HA/Patroni panel.
// A completed migration Job is not a broken Pod; scaled-down deployments are
// shown explicitly even when no Pod exists for them.
export default function KubernetesClusterPanel({ data, loading, updating = false, rolloutProgress, rolloutNotice, error, auto, canUpdate = false, onAuto, onRefresh, onUpdate }) {
  const notify = useNotify();
  const [scope, setScope] = useState('all');
  const [issuesOnly, setIssuesOnly] = useState(false);
  const [selectedNodeId, setSelectedNodeId] = useState(null);
  const [exporting, setExporting] = useState(false);
  const [downloaded, setDownloaded] = useState(0);
  const exportRequest = useRef(null);
  const detailsRef = useRef(null);
  useEffect(() => () => exportRequest.current?.abort(), []);
  const nodes = data?.nodes || [];
  const pods = data?.pods || [];
  const workloads = data?.workloads || [];
  const events = data?.events || [];
  const namespaces = [...new Set([data?.appNamespace, data?.databaseNamespace,
    ...pods.map(p => p.namespace), ...workloads.map(w => w.namespace)].filter(Boolean))].sort();
  const databaseNamespace = data?.databaseNamespace;
  const selectedNode = nodes.find(node => node.id === selectedNodeId) || null;
  const readyNodes = nodes.filter(n => n.ready).length;
  const activePods = pods.filter(p => p.phase !== 'Succeeded');
  const readyPods = activePods.filter(p => p.ready && p.phase === 'Running' && !p.deletionTimestamp).length;
  const workloadProblems = workloads.filter(w => w.desired === 0 || w.ready < w.desired || w.available < w.desired);
  const dbReady = data?.databaseClusters?.length > 0 && data.databaseClusters.every(c => c.ready);
  const healthy = !!data && !error && nodes.length > 0 && readyNodes === nodes.length && nodes.every(n => !n.warnings?.length)
    && readyPods === activePods.length && workloadProblems.length === 0 && dbReady;
  const visiblePods = pods.filter(p => (scope === 'all' || p.namespace === scope) && (!issuesOnly || (!p.ready && p.phase !== 'Succeeded') || p.deletionTimestamp));
  const visibleWorkloads = workloads.filter(w => (scope === 'all' || w.namespace === scope) && (!issuesOnly || workloadProblems.includes(w)));
  useEffect(() => {
    if (selectedNodeId && detailsRef.current) detailsRef.current.scrollIntoView({ behavior: 'smooth', block: 'start' });
  }, [selectedNodeId]);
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
        <div className="tf-cluster-eyebrow"><Activity size={14} /> TASKFORGE / KUBERNETES</div>
        <h1>Кластер <span className={`tf-cluster-health ${healthy ? 'is-good' : !data ? 'is-muted' : 'is-warn'}`}><i />{healthy ? 'Работает штатно' : !data ? 'Подключение' : 'Требует внимания'}</span></h1>
      </div>
      <div className="tf-cluster-header-actions">
        <span className="tf-cluster-updated">Снимок · {dateTime(data?.generatedAt)}</span>
        <button type="button" className="tf-cluster-button tf-cluster-diagnostics-control" disabled={!data || exporting} onClick={exportLogs}><FileArchive size={15} />{exporting ? `Сбор / загрузка${downloaded ? ` · ${bytes(downloaded)}` : '…'}` : 'Скачать логи ZIP'}</button>
        <button type="button" className="tf-cluster-button" onClick={onAuto} aria-pressed={auto}>{auto ? <Pause size={14} /> : <Play size={14} />}{auto ? 'Авто · 10 с' : 'Авто выключено'}</button>
        <button type="button" className="tf-cluster-button" disabled={loading || updating} onClick={onRefresh}><RefreshCw size={15} className={loading ? 'tf-cluster-spin' : ''} />Обновить состояние</button>
        <button type="button" className="tf-cluster-button is-primary" disabled={!canUpdate || updating} onClick={onUpdate}
          title={canUpdate
            ? 'Последовательно перезапустить готовые управляемые Deployment, DaemonSet и StatefulSet по текущим образам. Образы и миграции не меняются; K3s, pgEdge и сам observability-api не перезапускаются.'
            : 'Запуск доступен только суперадминистратору.'}>
          <RefreshCw size={15} className={updating ? 'tf-cluster-spin' : ''} />{updating
            ? `Обновление ${rolloutProgress?.completed || 0}/${rolloutProgress?.workloadCount || '…'}`
            : 'Обновить кластер'}
        </button>
      </div>
    </div>
    {error && <div role="alert" className="tf-cluster-callout is-warn"><AlertTriangle size={18} />{error}</div>}
    {rolloutNotice && <div role="status" className="tf-cluster-callout is-warn"><AlertTriangle size={18} />{rolloutNotice}</div>}
    <ClusterTopologyPanel auto={auto} snapshot={data} />
    {!data ? <section className="tf-cluster-panel"><Empty>{loading ? 'Получаем состояние Kubernetes…' : 'Kubernetes API недоступен. Проверьте observability-api, RBAC и сеть.'}</Empty></section> : <>
      <div className="tf-cluster-callout"><Server size={17} />Состояние всех узлов и сервисов из общего Kubernetes API. Готовность Pod не заменяет проверку работы приложения и базы данных.</div>
      <section className="tf-cluster-overview" aria-label="Сводка Kubernetes">
        <Overview icon={Server} label="Узлы Ready" value={`${readyNodes}/${nodes.length}`} hint="Фактические узлы" good={nodes.length > 0 && readyNodes === nodes.length} />
        <Overview icon={Box} label="Pod готовы" value={`${readyPods}/${activePods.length}`} hint="Без завершённых Jobs" good={readyPods === activePods.length} />
        <Overview icon={Activity} label="Workload готовы" value={`${workloads.length - workloadProblems.length}/${workloads.length}`} hint="Deployment, DaemonSet и StatefulSet" good={workloadProblems.length === 0} />
        <Overview icon={Database} label="pgEdge / CNPG" value={dbReady ? 'Готово' : 'Проверить'} hint="CNPG Cluster readiness; Spock показан по нодам" good={dbReady} />
      </section>
      <ClusterResourceCharts nodes={nodes} />
      <section className="tf-cluster-panel">
        <div className="tf-cluster-panel-head"><h2>Серверы</h2><Tag>{nodes.length} узел(ов)</Tag></div>
        <div className="tf-cluster-detail-content grid gap-3 md:grid-cols-2 xl:grid-cols-3">
          {nodes.map(node => <div key={node.id} className="tf-cluster-subpanel">
            <button type="button" className={`tf-cluster-title-group tf-cluster-node-open mb-4${selectedNodeId === node.id ? ' is-selected' : ''}`} onClick={() => setSelectedNodeId(current => current === node.id ? null : node.id)} aria-expanded={selectedNodeId === node.id}>
              <span className="tf-cluster-server-mark"><Server size={24} /></span><span className="tf-cluster-node-open-label"><span className="flex items-center gap-2 flex-wrap"><strong>{node.id}</strong><Tag tone="muted">{nodeShortCode(node.id)}</Tag><Tag tone={node.ready ? 'good' : 'bad'} dot>{node.ready ? 'Ready' : 'NotReady'}</Tag></span><small>Нажми, чтобы открыть Pod, контейнеры и логи</small></span>
            </button>
            <div className="tf-cluster-resource-grid">
              <ResourceBar label="CPU · сейчас" used={node.cpuPercent} total={100} unit="percent" hint={`${node.cpuCapacity || '—'} vCPU`} />
              <ResourceBar label="Оперативная память" used={node.memoryUsedBytes} total={node.memoryTotalBytes} />
              <ResourceBar label="Диск узла" used={node.diskUsedBytes} total={node.diskTotalBytes} />
            </div>
            <div className="tf-cluster-metrics mt-3">
              <Metric label="CPU для workload" value={`${node.cpuAllocatable || '—'} / ${node.cpuCapacity || '—'} vCPU`} />
              <Metric label="RAM для workload" value={`${memory(node.memoryAllocatable)} / ${memory(node.memoryCapacity)}`} />
              <Metric label="Uptime" value={node.startedAt ? duration(Math.max(0, (Date.now() - Date.parse(node.startedAt)) / 1000)) : '—'} />
              <Metric label="Температура" value="—" hint="Kubelet не передаёт показания датчика" />
            </div>
            <div className="tf-cluster-muted">{node.osImage || '—'} · {node.architecture || '—'}</div>
            <div className="tf-cluster-muted mt-1">Kubelet {node.kubeletVersion || '—'} · узел создан {dateTime(node.createdAt)} · измерено {dateTime(node.metricsAt)}</div>
            {node.warnings?.map(w => <Tag key={w} tone="warn">{w}</Tag>)}
            {node.metricsError && <p className="tf-cluster-callout is-warn mt-3" role="status">{node.metricsError}</p>}
          </div>)}
          {!nodes.length && <Empty>Узлы не найдены.</Empty>}
        </div>
      </section>
      {selectedNode && <div ref={detailsRef}><KubernetesNodeDetails node={selectedNode} pods={pods} onClose={() => setSelectedNodeId(null)} /></div>}
      <section className="tf-cluster-panel">
        <div className="tf-cluster-panel-head"><h2>Микросервисы и базы данных</h2><div className="flex flex-wrap gap-3 items-center">
          <select className="tf-cluster-button" aria-label="Namespace" value={scope} onChange={e => setScope(e.target.value)}><option value="all">Все namespaces</option>{namespaces.map(ns => <option key={ns} value={ns}>{ns === data?.appNamespace ? 'TaskForge' : ns === databaseNamespace ? 'pgEdge / PostgreSQL' : ns}</option>)}</select>
          <label className="flex items-center gap-2"><input type="checkbox" checked={issuesOnly} onChange={e => setIssuesOnly(e.target.checked)} /> Только проблемы</label>
        </div></div>
        <div className="tf-cluster-table-scroll"><table className="tf-cluster-table"><thead><tr><th>Workload</th><th>Тип</th><th>Ready / желаемое</th><th>Состояние</th></tr></thead><tbody>
          {visibleWorkloads.map(w => <tr key={`${w.namespace}/${w.kind}/${w.name}`}><th>{w.name}<small>{w.namespace}</small></th><td>{w.kind}</td><td>{w.ready} / {w.desired}</td><td><Tag tone={w.desired > 0 && w.ready >= w.desired && w.available >= w.desired ? 'good' : 'warn'}>{w.desired === 0 ? 'Остановлен' : w.ready >= w.desired && w.available >= w.desired ? 'Готов' : 'Не готов'}</Tag></td></tr>)}
        </tbody></table>{!visibleWorkloads.length && <Empty>Нет подходящих workload.</Empty>}</div>
      </section>
      <section className="tf-cluster-panel">
        <div className="tf-cluster-panel-head"><h2>Pod и контейнеры</h2><Tag>{visiblePods.length} / {pods.length}</Tag></div>
        <div className="tf-cluster-table-scroll"><table className="tf-cluster-table"><thead><tr><th>Pod</th><th>Узел</th><th>Состояние</th><th>Контейнеры</th><th>Рестарты</th></tr></thead><tbody>
          {visiblePods.map(p => <tr key={`${p.namespace}/${p.name}`}><th>{p.name}<small>{p.namespace}</small></th><td>{p.nodeName || '—'}</td><td><PodState pod={p} /></td><td>{p.containers.map(c => <div key={c.name} className="mb-1"><Tag tone={c.ready || (c.state === 'terminated' && c.reason === 'Completed') ? 'good' : 'muted'}>{c.init ? 'init · ' : ''}{c.name} · {c.reason || c.state}</Tag><small>{c.image}</small></div>)}</td><td>{p.containers.reduce((n, c) => n + c.restarts, 0)}</td></tr>)}
        </tbody></table>{!visiblePods.length && <Empty>Нет подходящих Pod.</Empty>}</div>
      </section>
      <section className="tf-cluster-panel">
        <div className="tf-cluster-panel-head"><h2>Последние события Kubernetes</h2><Tag>{events.length}</Tag></div>
        <div className="tf-cluster-table-scroll"><table className="tf-cluster-table"><thead><tr><th>Время</th><th>Объект</th><th>Причина</th><th>Сообщение</th></tr></thead><tbody>
          {events.map((event, i) => <tr key={`${event.namespace}/${event.object}/${event.at}/${i}`}><td>{dateTime(event.at)}</td><td>{event.object}<small>{event.namespace}</small></td><td><Tag tone={event.type === 'Warning' ? 'warn' : 'muted'}>{event.reason}</Tag><small>×{event.count}</small></td><td>{event.message}</td></tr>)}
        </tbody></table>{!events.length && <Empty>Событий нет.</Empty>}</div>
      </section>
      <p className="tf-cluster-muted">ZIP содержит доступные текущие и предыдущие stdout/stderr контейнеров приложения и БД на всех узлах, init-контейнеры, снимок и manifest.json. До 2 МиБ на лог и 256 МиБ суммарно до сжатия. Удалённые Pod, старые ротации и системные журналы хоста недоступны через этот API. Архив может содержать приватные данные — не публикуйте его.</p>
    </>}
  </div>;
}
