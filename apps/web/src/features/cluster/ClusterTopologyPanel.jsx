import React, { useCallback, useEffect, useRef, useState } from 'react';
import api from '../../api/http';
import { emitAuthRequired } from '../../auth/authEvents';
import { Empty, Metric, ResourceBar, Row, Tag } from './ClusterShared';
import { bytes, dateTime, duration, nodeShortCode } from './clusterModel';

const path = '/api/admin/cluster/topology';
const emptyNode = { id: '', fullApi: true, compute: true, database: true, enabled: true, draining: false, priority: 100, originIp: '', rotateToken: false };
const errorText = value => value ? <pre role="alert" className="tf-cluster-callout is-warn tf-cluster-error-text">{value}</pre> : null;
const describeError = e => {
  const code = e?.response?.data?.code;
  const message = e?.response?.data?.message;
  if (code === 'CLUSTER_REVISION_CONFLICT') return 'Конфигурация изменилась. Список обновлён; проверьте введённые значения и повторите действие.';
  return [code, message].filter(Boolean).join(': ') || `Не удалось выполнить запрос (${e?.response?.status || 'сеть'})`;
};
const healthTone = value => value === 'Healthy' || value === 'Bound' ? 'good' : value === 'Unhealthy' || value === 'Lost' ? 'bad' : 'warn';
const handshake = value => value > 0 ? dateTime(Number(value) * 1000) : 'Не было';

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

function WorkersTab({ node, canManage, busy, token, drafts, setDrafts, change }) {
  const workloads = (node.report?.workloads || []).filter(w => w.editable && w.base);
  if (!workloads.length) return <Empty>Агент ещё не передал разрешённые compute Deployments этой ноды.</Empty>;
  return <>
    <p className="tf-cluster-muted">Кнопки меняют desired-state и поколение конфигурации. Node Agent применяет изменение со своей CAS-проверкой. При draining фактические реплики равны нулю, а настроенное число сохраняется.</p>
    <div className="tf-cluster-table-scroll"><table className="tf-cluster-table"><thead><tr><th>Worker</th><th>Ready / фактически</th><th>Desired реплики</th><th>Действия</th></tr></thead><tbody>
      {workloads.map(w => {
        const key = `${node.id}/${w.base}`;
        const configured = node.computeReplicas?.[w.base] ?? (w.desired > 0 ? w.desired : 1);
        const value = drafts[key] ?? configured;
        const invalid = !Number.isInteger(Number(value)) || Number(value) < 1 || Number(value) > 16;
        return <tr key={w.name}><th>{w.base}<small>{w.name} · {w.namespace}</small></th>
          <td>{w.ready} / {w.desired}<small>{w.current ? 'ObservedGeneration актуален' : 'Контроллер ещё применяет изменение'}</small></td>
          <td>{canManage ? <input className="tf-cluster-button" aria-label={`Реплики ${w.base} на ${node.id}`} type="number" min="1" max="16" value={value} disabled={busy || !!token} onChange={e => setDrafts(old => ({ ...old, [key]: e.target.value }))} /> : configured}</td>
          <td>{canManage && <div className="flex flex-wrap gap-2">
            <button type="button" className="tf-cluster-button" disabled={busy || !!token || invalid} onClick={() => change('put', `${path}/nodes/${encodeURIComponent(node.id)}/compute/${encodeURIComponent(w.base)}`, { replicas: Number(value) }, undefined, { draftKey: key, closeForm: false })}>Применить</button>
            <button type="button" className="tf-cluster-button" disabled={busy || !!token || !node.enabled || node.draining || !node.compute} onClick={() => change('post', `${path}/nodes/${encodeURIComponent(node.id)}/compute/${encodeURIComponent(w.base)}/restart`, {}, undefined, { closeForm: false })}>Restart</button>
          </div>}</td></tr>;
      })}
    </tbody></table></div>
  </>;
}

function NetworkDatabaseTab({ node, snapshot }) {
  const report = node.report || {};
  const network = report.network || {};
  const database = node.databaseReport;
  const cnpg = (snapshot?.databaseClusters || []).filter(c => c.name.endsWith(`-${node.id}`));
  const claims = (snapshot?.volumeClaims || []).filter(c => c.nodeId === node.id && c.name.includes('seaweedfs'));
  return <div className="grid gap-4">
    <section><h3>Сеть и firewall</h3>
      <Row label="Hostname / Internal IP">{network.hostname || '—'} · {network.internalIp || '—'}</Row>
      <Row label="WireGuard">{network.vpnInterface || '—'} · {network.vpnAddress || '—'}</Row>
      <Row label="UFW"><Tag tone={network.firewall === 'Status: active' ? 'good' : 'warn'}>{network.firewall || 'Нет данных'}</Tag></Row>
      {errorText(network.error)}
      <div className="tf-cluster-table-scroll"><table className="tf-cluster-table"><thead><tr><th>Peer / Allowed IPs</th><th>Handshake</th><th>RX</th><th>TX</th></tr></thead><tbody>
        {(network.wireGuardPeers || []).map((peer, i) => <tr key={`${peer.endpoint}/${i}`}><th>{peer.endpoint || 'endpoint не задан'}<small>{(peer.allowedIps || []).join(', ') || '—'}</small></th><td>{handshake(peer.latestHandshake)}</td><td>{bytes(peer.receiveBytes)}</td><td>{bytes(peer.transmitBytes)}</td></tr>)}
      </tbody></table>{!network.wireGuardPeers?.length && <Empty>WireGuard peers не получены. Private и preshared keys не собираются и не показываются.</Empty>}</div>
    </section>
    <section><h3>pgEdge / Spock</h3>
      <div className="flex flex-wrap gap-2 mb-2"><Tag tone={healthTone(node.databaseHealth)}>{node.databaseHealth}</Tag><Tag>{dateTime(node.databaseReportedAt)}</Tag>{database && <Tag>{database.database} · {database.version}</Tag>}</div>
      {database && <p>Primary: <strong>{String(database.primary)}</strong> · Spock nodes: {database.nodeCount} · local node: {database.nodeName}</p>}
      {errorText(database?.error)}
      <div className="tf-cluster-table-scroll"><table className="tf-cluster-table"><thead><tr><th>Channel</th><th>Статус</th><th>Provider</th><th>Lag</th></tr></thead><tbody>
        {(database?.channels || []).map(c => <tr key={c.name}><th>{c.name}</th><td><Tag tone={c.status === 'replicating' ? 'good' : 'bad'}>{c.status}</Tag></td><td>{c.providerNode}</td><td>{c.lagSeconds === null || c.lagSeconds === undefined ? '—' : `${Number(c.lagSeconds).toFixed(3)} с`} · {bytes(c.lagBytes)}</td></tr>)}
      </tbody></table>{!database?.channels?.length && <Empty>Spock channels не получены; freshness и health не подменяются успешным HTTP-ответом.</Empty>}</div>
    </section>
    <section><h3>CNPG на этой ноде</h3>{cnpg.map(c => <Row key={c.name} label={c.name}><Tag tone={c.ready ? 'good' : 'warn'}>{c.phase}</Tag> · {c.readyInstances}/{c.instances} · primary {c.currentPrimary || '—'}</Row>)}{!cnpg.length && <p className="tf-cluster-muted">CNPG Cluster не сопоставлен с этой нодой или ещё не получен.</p>}</section>
    <section><h3>SeaweedFS PVC</h3>{claims.map(c => <Row key={c.name} label={c.name}><Tag tone={healthTone(c.phase)}>{c.phase}</Tag> · {c.capacity || '—'} · {c.storageClass || 'default'}<small>{c.podNames.join(', ')}</small></Row>)}{!claims.length && <p className="tf-cluster-muted">SeaweedFS PVC на этой ноде не найдены.</p>}</section>
  </div>;
}

function NodeCard(props) {
  const { node } = props;
  const [tab, setTab] = useState('overview');
  return <article className="tf-cluster-subpanel">
    <div className="tf-cluster-panel-head"><div className="flex items-center gap-2 flex-wrap"><h3>{node.id}</h3><Tag tone="muted">{nodeShortCode(node.id)}</Tag><small>{[node.fullApi && 'Full API', node.compute && 'Compute', node.database && 'Database'].filter(Boolean).join(' · ')} · priority {node.priority}</small></div><Tag dot tone={healthTone(node.health)}>{node.health}</Tag></div>
    <div className="flex flex-wrap gap-2 my-3" role="tablist" aria-label={`Разделы ${node.id}`}>{[['overview', 'Обзор'], ['workers', 'Воркеры'], ['network', 'Сеть и БД']].map(([id, label]) => <button type="button" role="tab" aria-selected={tab === id} key={id} className={`tf-cluster-button ${tab === id ? 'is-primary' : ''}`} onClick={() => setTab(id)}>{label}</button>)}</div>
    {tab === 'overview' && <OverviewTab node={node} report={node.report || {}} />}
    {tab === 'workers' && <WorkersTab {...props} />}
    {tab === 'network' && <NetworkDatabaseTab node={node} snapshot={props.snapshot} />}
  </article>;
}

function StorageInventory({ snapshot }) {
  if (!snapshot) return null;
  const sync = (snapshot.workloads || []).filter(w => w.name.startsWith('seaweedfs-sync-'));
  const claims = (snapshot.volumeClaims || []).filter(c => c.name.includes('seaweedfs'));
  return <section className="tf-cluster-panel"><div className="tf-cluster-panel-head"><h2>SeaweedFS · хранилище и репликация</h2><Tag>{claims.length} PVC · {sync.length} sync</Tag></div><div className="tf-cluster-detail-content">
    <div className="tf-cluster-callout">{snapshot.storageNote || 'SeaweedFS readiness не доказывает побайтовую синхронизацию объектов.'}</div>
    <div className="tf-cluster-table-scroll"><table className="tf-cluster-table"><thead><tr><th>Объект</th><th>Нода</th><th>Готовность</th><th>Детали</th></tr></thead><tbody>
      {sync.map(w => <tr key={w.name}><th>{w.name}<small>filer.sync</small></th><td>{(snapshot.pods || []).filter(p => p.ownerName === w.name).map(p => p.nodeName).join(', ') || '—'}</td><td><Tag tone={w.ready >= w.desired && w.available >= w.desired ? 'good' : 'warn'}>{w.ready}/{w.desired}</Tag></td><td>Только состояние процесса синхронизации</td></tr>)}
      {claims.map(c => <tr key={`${c.namespace}/${c.name}`}><th>{c.name}<small>{c.podNames.join(', ')}</small></th><td>{c.nodeId || '—'}</td><td><Tag tone={healthTone(c.phase)}>{c.phase}</Tag></td><td>{c.capacity || '—'} · {c.storageClass || 'default'}</td></tr>)}
    </tbody></table>{!sync.length && !claims.length && <Empty>SeaweedFS ресурсы не найдены.</Empty>}</div>
  </div></section>;
}

export default function ClusterTopologyPanel({ auto, snapshot }) {
  const [data, setData] = useState(null);
  const [error, setError] = useState('');
  const [form, setForm] = useState(null);
  const [token, setToken] = useState('');
  const [busy, setBusy] = useState(false);
  const [drafts, setDrafts] = useState({});
  const revision = useRef(0);
  const load = useCallback(async (signal) => {
    try {
      const r = await api.get(path, { signal });
      if (signal?.aborted || r.data.revision < revision.current) return;
      revision.current = r.data.revision;
      setData(r.data);
      setForm(current => current ? { ...current, expectedRevision: r.data.revision } : current);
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
  const change = async (method, url, values, expectedRevision = data?.revision ?? 0, options = {}) => {
    setBusy(true); setError(''); setToken('');
    try {
      const r = await api.request({ method, url, data: { ...values, expectedRevision } });
      revision.current = Math.max(revision.current, r.data.revision);
      if (r.data.agentToken) setToken(r.data.agentToken);
      if (options.draftKey) setDrafts(old => { const next = { ...old }; delete next[options.draftKey]; return next; });
      if (options.closeForm !== false) setForm(null);
      await load();
    } catch (e) { const message = describeError(e); await load(); setError(message); }
    finally { setBusy(false); }
  };
  if (!data && !error) return null;
  const nodes = data?.nodes || [];
  return <>
    <section className="tf-cluster-panel">
      <div className="tf-cluster-panel-head"><h2>Физические ноды · Node Agent</h2><button type="button" className="tf-cluster-button" disabled={busy} onClick={() => load()}>Обновить</button></div>
      <div className="tf-cluster-detail-content grid gap-3">
        {error && <div role="alert" className="tf-cluster-callout is-warn">{error}</div>}
        {data && <>
          <p>DNS Controller: <strong>{data.controllerNodeId || 'не назначен'}</strong> · {data.dnsMode} · ревизия {data.revision}</p>
          <p className="tf-cluster-muted">Full API и Compute применяются агентом через desired-state. Draining не означает удаление ноды или базы. Отчёт Node Agent и метрики имеют независимую freshness.</p>
          {data.canManage && <div className="flex flex-wrap gap-2">
            <button type="button" className="tf-cluster-button" disabled={busy || !!token} onClick={() => setForm({ ...emptyNode, expectedRevision: data.revision })}>Добавить ноду</button>
            {['Off', 'DryRun', 'Auto'].map(mode => <button type="button" key={mode} className="tf-cluster-button" disabled={busy || mode === data.dnsMode || (mode === 'Auto' && !data.allowDnsWrites) || !!token} onClick={() => change('post', `${path}/dns-mode`, { mode })}>{mode}</button>)}
          </div>}
          <div className="tf-cluster-table-scroll"><table className="tf-cluster-table"><thead><tr><th>Нода</th><th>Origin / роли</th><th>Поколение</th><th>Действия</th></tr></thead><tbody>
            {nodes.map(n => <tr key={n.id}><th>{n.id}<small>{dateTime(n.reportedAt)}</small></th><td>{n.originIp || 'private only'}<small>{[n.fullApi && 'API', n.compute && 'Compute', n.database && 'DB'].filter(Boolean).join(' / ')}</small></td><td>{n.appliedGeneration || 0} / {n.generation}</td><td>{data.canManage && <div className="flex flex-wrap gap-2"><button type="button" className="tf-cluster-button" disabled={busy || !!token} onClick={() => setForm({ ...n, rotateToken: false, originalId: n.id, expectedRevision: data.revision })}>Изменить</button><button type="button" className="tf-cluster-button" disabled={busy || !!token || n.id === data.controllerNodeId || !n.fullApi || !n.enabled || n.draining} onClick={() => change('post', `${path}/controller`, { controllerNodeId: n.id })}>Назначить DNS Controller</button></div>}</td></tr>)}
          </tbody></table></div>
          {!nodes.length && <p className="tf-cluster-muted">Ни одной ноды не настроено.</p>}
          {form && data.canManage && <form className="grid gap-3" onSubmit={e => { e.preventDefault(); const { id, originalId, expectedRevision, ...values } = form; const { fullApi, compute, database, enabled, draining, priority, originIp, rotateToken } = values; change('put', `${path}/nodes/${encodeURIComponent(id)}`, { fullApi, compute, database, enabled, draining, priority: Number(priority), originIp: fullApi ? originIp : null, rotateToken }, expectedRevision); }}>
            <label>Node ID <input className="tf-cluster-button" required pattern="[a-z0-9][a-z0-9-]*" maxLength={64} value={form.id} disabled={!!form.originalId || busy} onChange={e => setForm({ ...form, id: e.target.value })} /></label>
            <label>Origin IPv4 <input className="tf-cluster-button" value={form.originIp || ''} required={form.fullApi} disabled={!form.fullApi || busy} onChange={e => setForm({ ...form, originIp: e.target.value })} /></label>
            <label>Приоритет <input className="tf-cluster-button" type="number" min="0" max="10000" required value={form.priority} disabled={busy} onChange={e => setForm({ ...form, priority: e.target.value })} /></label>
            <div className="flex flex-wrap gap-3">{['fullApi', 'compute', 'database', 'enabled', 'draining', ...(form.originalId ? ['rotateToken'] : [])].map(key => <label key={key}><input type="checkbox" checked={!!form[key]} disabled={busy} onChange={e => setForm({ ...form, [key]: e.target.checked })} /> {key}</label>)}</div>
            <div className="flex gap-2"><button className="tf-cluster-button is-primary" type="submit" disabled={busy}>Сохранить</button><button className="tf-cluster-button" type="button" disabled={busy} onClick={() => setForm(null)}>Отмена</button></div>
          </form>}
          {token && <div className="grid gap-2"><p>Токен Node Agent показан один раз. Перенесите его в Kubernetes Secret выбранной ноды.</p><input className="tf-cluster-button" type="password" readOnly value={token} aria-label="Node Agent token" autoComplete="off" /><div className="flex gap-2"><button type="button" className="tf-cluster-button" onClick={async () => { try { await navigator.clipboard.writeText(token); } catch { setError('Не удалось скопировать токен'); } }}>Копировать</button><button type="button" className="tf-cluster-button" onClick={() => setToken('')}>Закрыть</button></div></div>}
        </>}
      </div>
    </section>
    <div className="grid gap-3 xl:grid-cols-2">{nodes.map(node => <NodeCard key={node.id} node={node} snapshot={snapshot} canManage={data?.canManage} busy={busy} token={token} drafts={drafts} setDrafts={setDrafts} change={change} />)}</div>
    <StorageInventory snapshot={snapshot} />
    {data?.audits && <section className="tf-cluster-panel"><div className="tf-cluster-panel-head"><h2>Аудит управления кластером</h2><Tag>{data.audits.length}</Tag></div><div className="tf-cluster-detail-content tf-cluster-table-scroll"><table className="tf-cluster-table"><thead><tr><th>Ревизия / время</th><th>Действие</th><th>Нода / actor</th><th>Детали</th></tr></thead><tbody>{data.audits.map(a => <tr key={a.revision}><td>{a.revision}<small>{dateTime(a.createdAt)}</small></td><td>{a.action}</td><td>{a.nodeId || '—'}<small>{a.actorId}</small></td><td><code>{a.details ? JSON.stringify(a.details) : '—'}</code></td></tr>)}</tbody></table></div></section>}
  </>;
}
