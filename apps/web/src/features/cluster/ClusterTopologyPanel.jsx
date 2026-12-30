import React, { useCallback, useEffect, useRef, useState } from 'react';
import api from '../../api/http';
import { emitAuthRequired } from '../../auth/authEvents';
import { Empty, Metric, ResourceBar, Row, Tag } from './ClusterShared';
import { bytes, dateTime, duration, nodeShortCode } from './clusterModel';

const path = '/api/admin/cluster/topology';
const emptyNodes = [];
const computeNames = ['execution-worker', 'sql-worker', 'code-analyzer', 'image-analyzer', 'cpp-runner', 'csharp-runner', 'java-runner', 'python-runner', 'pascal-runner', 'javascript-runner'];
const errorText = value => value ? <pre role="alert" className="tf-cluster-callout is-warn tf-cluster-error-text">{value}</pre> : null;
const describeError = e => {
  const code = e?.response?.data?.code;
  const message = e?.response?.data?.message;
  if (code === 'CLUSTER_REVISION_CONFLICT') return 'Конфигурация изменилась. Список обновлён; проверьте введённые значения и повторите действие.';
  if (code === 'DATABASE_REQUIRES_TOPOLOGY_OPERATION') return 'Сначала выведите PostgreSQL этого сервера из pgEdge через развёртывание конфигурации кластера. Роль Full API пока не изменена.';
  return [code, message].filter(Boolean).join(': ') || `Не удалось выполнить запрос (${e?.response?.status || 'сеть'})`;
};
const healthTone = value => value === 'Healthy' || value === 'Bound' ? 'good' : value === 'Unhealthy' || value === 'Lost' ? 'bad' : 'warn';
const handshake = value => value > 0 ? dateTime(Number(value) * 1000) : 'Не было';
const databaseStatus = node => {
  if (!node.appliedRoles) return 'Нет данных о БД';
  if (!node.appliedRoles.database) return 'Не развёрнута';
  if (!node.databasePodReady) return 'PostgreSQL не готова';
  if (node.databaseHealth === 'Healthy') return 'Готова';
  if (node.databaseHealth === 'Unhealthy') return 'Ошибка проверки Spock';
  return 'PostgreSQL готова · нет свежего отчёта Spock';
};

export function useClusterTopology(auto) {
  const [data, setData] = useState(null);
  const [error, setError] = useState('');
  const revision = useRef(0);
  const load = useCallback(async (signal) => {
    try {
      const r = await api.get(path, { signal });
      if (signal?.aborted || r.data.revision < revision.current) return;
      revision.current = r.data.revision;
      setData(r.data);
      setError('');
    } catch (e) {
      if (!signal?.aborted && e.response?.status !== 404) {
        if (Number(e?.response?.status) === 401) emitAuthRequired();
        setError(describeError(e));
      }
    }
  }, []);
  useEffect(() => {
    const c = new AbortController();
    load(c.signal);
    const timer = auto ? setInterval(() => load(c.signal), 10000) : null;
    return () => { c.abort(); if (timer) clearInterval(timer); };
  }, [auto, load]);
  return { data, error, setError, revision, load };
}

function OverviewTab({ node, report }) {
  const host = report.host || {};
  const network = report.network || {};
  const desiredFullApi = node.fullApi && node.enabled && !node.draining;
  const applied = node.generation === node.appliedGeneration && node.appliedGeneration > 0;
  return <>
    <div className="flex flex-wrap gap-2 mb-3">
      <Tag tone={node.enabled ? 'good' : 'muted'}>{node.enabled ? 'Enabled' : 'Disabled'}</Tag>
      {node.draining && <Tag tone="warn">Draining</Tag>}
      <Tag tone={applied ? 'good' : 'warn'}>Desired {node.generation} / Applied {node.appliedGeneration || '—'}</Tag>
      <Tag tone={desiredFullApi ? report.fullApiApplied ? 'good' : 'warn' : 'muted'}>Full API: desired {String(desiredFullApi)} / applied {String(!!report.fullApiApplied)}</Tag>
      <Tag tone={report.fullApiWorkloadsReady ? 'good' : desiredFullApi ? 'warn' : 'muted'}>API workloads {report.fullApiWorkloadsReady ? 'Ready' : 'Not ready'}</Tag>
    </div>
    <div className="tf-cluster-metrics mb-3">
      <ResourceBar label="CPU" used={host.cpuPercent} total={100} unit="percent" hint={host.cpuCount ? `${host.cpuCount} vCPU` : ''} />
      <ResourceBar label="RAM" used={host.memoryUsed} total={host.memoryTotal} />
      <ResourceBar label="Disk" used={host.diskUsed} total={host.diskTotal} />
      <Metric label="Uptime" value={duration(host.uptimeSeconds)} hint={`Метрики: ${dateTime(host.metricsAt)}`} />
      <Metric label="Температура" value={host.temperatureC === null || host.temperatureC === undefined ? '—' : `${Number(host.temperatureC).toFixed(1)} °C`} hint={`Host collector: ${dateTime(network.hostReportedAt)}`} />
      <Metric label="Kubelet / kernel" value={network.kernel || '—'} hint={network.hostname || node.id} />
    </div>
    {errorText(report.controlError)}
    {errorText(host.error)}
    <p className="tf-cluster-muted">Node Agent: {dateTime(node.reportedAt)} · наблюдение: {dateTime(report.observedAt)}. Unknown означает устаревшие, отсутствующие или неприменённые данные, а не доказанный отказ.</p>
  </>;
}

function WorkersTab({ node, snapshot, canManage, busy, drafts, setDrafts, change }) {
  const workloads = (snapshot?.workloads || []).filter(w => w.kind === 'Deployment' && computeNames.some(base => w.name === `${base}--${node.id}`))
    .map(w => ({ ...w, base: computeNames.find(base => w.name === `${base}--${node.id}`), current: true }));
  if (!workloads.length) return <Empty>Для этой ноды вычислительные Deployments не установлены.</Empty>;
  return <>
      <p className="tf-cluster-muted">Изменение применяется прямо к Deployment этой ноды. При отключении вычислений реплики становятся нулём, а настроенное число сохраняется.</p>
    <div className="tf-cluster-table-scroll"><table className="tf-cluster-table"><thead><tr><th>Worker</th><th>Ready / фактически</th><th>Desired реплики</th><th>Действия</th></tr></thead><tbody>
      {workloads.map(w => {
        const key = `${node.id}/${w.base}`;
        const configured = node.computeReplicas?.[w.base] ?? (w.desired > 0 ? w.desired : 1);
        const value = drafts[key] ?? configured;
        const invalid = !Number.isSafeInteger(Number(value)) || Number(value) < 1;
        return <tr key={w.name}><th>{w.base}<small>{w.name} · {w.namespace}</small></th>
          <td>{w.ready} / {w.desired}<small>{w.current ? 'ObservedGeneration актуален' : 'Контроллер ещё применяет изменение'}</small></td>
          <td>{canManage ? <input className="tf-cluster-button" aria-label={`Реплики ${w.base} на ${node.id}`} type="number" min="1" value={value} disabled={busy} onChange={e => setDrafts(old => ({ ...old, [key]: e.target.value }))} /> : configured}</td>
          <td>{canManage && <div className="flex flex-wrap gap-2">
            <button type="button" className="tf-cluster-button" disabled={busy || invalid} onClick={() => change('put', `${path}/nodes/${encodeURIComponent(node.id)}/compute/${encodeURIComponent(w.base)}`, { replicas: Number(value) }, undefined, { draftKey: key, closeForm: false })}>Применить</button>
            <button type="button" className="tf-cluster-button" disabled={busy || !node.enabled || node.draining || !node.compute} onClick={() => change('post', `${path}/nodes/${encodeURIComponent(node.id)}/compute/${encodeURIComponent(w.base)}/restart`, {}, undefined, { closeForm: false })}>Перезапустить</button>
          </div>}</td></tr>;
      })}
    </tbody></table></div>
  </>;
}

function NetworkTab({ node }) {
  const report = node.report || {};
  const network = report.network || {};
  return <section className="grid gap-3"><h3>Сеть и firewall</h3>
      <Row label="Hostname / Internal IP">{network.hostname || '—'} · {network.internalIp || '—'}</Row>
      <Row label="WireGuard">{network.vpnInterface || '—'} · {network.vpnAddress || '—'}</Row>
      <Row label="UFW"><Tag tone={network.firewall === 'Status: active' ? 'good' : 'warn'}>{network.firewall || 'Нет данных'}</Tag></Row>
      {errorText(network.error)}
      <div className="tf-cluster-table-scroll"><table className="tf-cluster-table"><thead><tr><th>Peer / Allowed IPs</th><th>Handshake</th><th>RX</th><th>TX</th></tr></thead><tbody>
        {(network.wireGuardPeers || []).map((peer, i) => <tr key={`${peer.endpoint}/${i}`}><th>{peer.endpoint || 'endpoint не задан'}<small>{(peer.allowedIps || []).join(', ') || '—'}</small></th><td>{handshake(peer.latestHandshake)}</td><td>{bytes(peer.receiveBytes)}</td><td>{bytes(peer.transmitBytes)}</td></tr>)}
      </tbody></table>{!network.wireGuardPeers?.length && <Empty>WireGuard peers не получены. Private и preshared keys не собираются и не показываются.</Empty>}</div>
  </section>;
}

function NodeCard(props) {
  const { node } = props;
  const [tab, setTab] = useState('overview');
  return <article className="tf-cluster-subpanel">
    <div className="tf-cluster-panel-head"><div className="flex items-center gap-2 flex-wrap"><h3>{node.id}</h3><Tag tone="muted">{nodeShortCode(node.id)}</Tag><small>{[node.fullApi && 'Full API', node.compute && 'Compute', node.database && 'Database'].filter(Boolean).join(' · ')} · priority {node.priority}</small></div><Tag dot tone={healthTone(node.health)}>{node.health}</Tag></div>
    <div className="flex flex-wrap gap-2 my-3" role="tablist" aria-label={`Разделы ${node.id}`}>{[['overview', 'Обзор'], ['workers', 'Воркеры'], ['network', 'Сеть']].map(([id, label]) => <button type="button" role="tab" aria-selected={tab === id} key={id} className={`tf-cluster-button ${tab === id ? 'is-primary' : ''}`} onClick={() => setTab(id)}>{label}</button>)}</div>
    {tab === 'overview' && <OverviewTab node={node} report={node.report || {}} />}
    {tab === 'workers' && <WorkersTab {...props} />}
    {tab === 'network' && <NetworkTab node={node} />}
  </article>;
}

export default function ClusterTopologyPanel({ auto, snapshot, selectedNodeId, onSelectedNodeReport }) {
  const [form, setForm] = useState(null);
  const [busy, setBusy] = useState(false);
  const [drafts, setDrafts] = useState({});
  const { data, error, setError, revision, load } = useClusterTopology(auto);
  useEffect(() => { setForm(current => current ? { ...current, expectedRevision: data?.revision } : current); }, [data?.revision]);
  const change = async (method, url, values, expectedRevision = data?.revision ?? 0, options = {}) => {
    setBusy(true); setError('');
    try {
      const r = await api.request({ method, url, data: { ...values, expectedRevision } });
      revision.current = Math.max(revision.current, r.data.revision);
      if (options.draftKey) setDrafts(old => { const next = { ...old }; delete next[options.draftKey]; return next; });
      if (options.closeForm !== false) setForm(null);
      await load();
    } catch (e) { const message = describeError(e); await load(); setError(message); }
    finally { setBusy(false); }
  };
  const nodes = data?.nodes || emptyNodes;
  const selectedNode = nodes.find(node => node.id === selectedNodeId) || null;
  useEffect(() => { onSelectedNodeReport?.(selectedNode); }, [selectedNode, onSelectedNodeReport]);
  if (!data && !error) return null;
  return <>
    <section className="tf-cluster-panel">
      <div className="tf-cluster-panel-head"><h2>Управление серверами</h2><button type="button" className="tf-cluster-button" disabled={busy} onClick={() => load()}>Обновить</button></div>
      <div className="tf-cluster-detail-content grid gap-3">
        {error && <div role="alert" className="tf-cluster-callout is-warn">{error}</div>}
        {data && <>
          <p>Для Full API нужны готовая локальная БД и свежий отчёт Spock. Ревизия {data.revision}.</p>
          <div className="tf-cluster-table-scroll"><table className="tf-cluster-table"><thead><tr><th>Сервер</th><th>Желаемая роль</th><th>Фактическая роль</th><th>Локальная БД</th><th>Действие</th></tr></thead><tbody>
            {nodes.map(n => <tr key={n.id}><th>{n.id}<small>{n.appliedRoles?.ready ? 'K3s Ready' : 'K3s не Ready'}{n.appliedRoles && ` · ${n.appliedRoles.schedulable ? 'принимает Pods' : 'cordoned'}`}</small></th><td>{[n.fullApi && 'Full API', n.compute && 'Вычисления', n.database && 'PostgreSQL'].filter(Boolean).join(' · ') || 'Дополнительные роли выключены'}</td><td>{[n.appliedRoles?.fullApi && 'Full API', n.appliedRoles?.compute && 'Вычисления', n.appliedRoles?.database && 'PostgreSQL'].filter(Boolean).join(' · ') || 'Дополнительные роли выключены'}</td><td><Tag tone={n.databaseReady ? 'good' : 'warn'}>{databaseStatus(n)}</Tag></td><td>{data.canManage && <button type="button" className="tf-cluster-button" disabled={busy} onClick={() => setForm({ ...n, originalId: n.id, expectedRevision: data.revision })}>Настроить</button>}</td></tr>)}
          </tbody></table></div>
          {!nodes.length && <p className="tf-cluster-muted">Ноды этого кластера не найдены.</p>}
          {form && data.canManage && <form className="grid gap-3" onSubmit={e => { e.preventDefault(); const { id, originalId, expectedRevision, ...values } = form; const { fullApi, compute, database, enabled, draining, priority, originIp } = values; change('put', `${path}/nodes/${encodeURIComponent(id)}`, { fullApi, compute, database, enabled, draining, priority: Number(priority), originIp }, expectedRevision); }}>
            <h3>Роли сервера {form.id}</h3>
            <label><input type="checkbox" checked={!!form.fullApi} disabled={busy || (!form.databaseReady && !form.fullApi)} onChange={e => setForm({ ...form, fullApi: e.target.checked, database: e.target.checked })} /> Full API</label>
            {!form.databaseReady && <p className="tf-cluster-muted">Для Full API требуется подтверждение состояния локальной БД и Spock: {databaseStatus(form)}.</p>}
            <label><input type="checkbox" checked={!!form.compute} disabled={busy} onChange={e => setForm({ ...form, compute: e.target.checked })} /> Вычислительные воркеры</label>
            <label><input type="checkbox" checked={!!form.enabled} disabled={busy} onChange={e => setForm({ ...form, enabled: e.target.checked })} /> Узел включён</label>
            <label><input type="checkbox" checked={!!form.draining} disabled={busy} onChange={e => setForm({ ...form, draining: e.target.checked })} /> Запретить новые Pods (cordon)</label>
            <p className="tf-cluster-muted">PostgreSQL включается вместе с Full API. Cordon оставляет БД и существующие Pods на месте. PostgreSQL: {databaseStatus(form)}.</p>
            <div className="flex gap-2"><button className="tf-cluster-button is-primary" type="submit" disabled={busy}>Применить в K3s</button><button className="tf-cluster-button" type="button" disabled={busy} onClick={() => setForm(null)}>Отмена</button></div>
          </form>}
        </>}
      </div>
    </section>
    {selectedNodeId && <div className="grid gap-3">{nodes.filter(node => node.id === selectedNodeId).map(node => <NodeCard key={node.id} node={node} snapshot={snapshot} canManage={data?.canManage} busy={busy} drafts={drafts} setDrafts={setDrafts} change={change} />)}</div>}
  </>;
}
