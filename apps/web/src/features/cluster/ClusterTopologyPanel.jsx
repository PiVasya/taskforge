import React, { useCallback, useEffect, useRef, useState } from 'react';
import api from '../../api/http';
import { Tag } from './ClusterShared';
import { dateTime } from './clusterModel';

const path = '/api/admin/cluster/topology';
const emptyNode = { id: '', fullApi: true, compute: true, database: true, enabled: true, draining: false, priority: 100, originIp: '', rotateToken: false };
const describeError = e => e?.response?.data?.code === 'CLUSTER_REVISION_CONFLICT'
  ? 'Конфигурация изменилась. Обновите список и повторите действие.'
  : e?.response?.data?.code || `Не удалось выполнить запрос (${e?.response?.status || 'сеть'})`;

export default function ClusterTopologyPanel({ auto }) {
  const [data, setData] = useState(null);
  const [error, setError] = useState('');
  const [form, setForm] = useState(null);
  const [token, setToken] = useState('');
  const [busy, setBusy] = useState(false);
  const revision = useRef(0);
  const load = useCallback(async (signal) => {
    try {
      const r = await api.get(path, { signal });
      if (signal?.aborted || r.data.revision < revision.current) return;
      revision.current = r.data.revision;
      setData(r.data);
    } catch (e) {
      if (!signal?.aborted && e.response?.status !== 404) setError(describeError(e));
    }
  }, []);
  useEffect(() => {
    const c = new AbortController();
    load(c.signal);
    const timer = auto ? setInterval(() => load(c.signal), 10000) : null;
    return () => { c.abort(); if (timer) clearInterval(timer); };
  }, [auto, load]);
  const change = async (method, url, values, expectedRevision = data.revision) => {
    setBusy(true); setError(''); setToken('');
    try {
      const r = await api.request({ method, url, data: { ...values, expectedRevision } });
      revision.current = Math.max(revision.current, r.data.revision);
      if (r.data.agentToken) setToken(r.data.agentToken);
      setForm(null);
      await load();
    } catch (e) { setError(describeError(e)); await load(); }
    finally { setBusy(false); }
  };
  if (!data && !error) return null;
  const nodes = data?.nodes || [];
  return <section className="tf-cluster-panel">
    <div className="tf-cluster-panel-head"><h2>Физические ноды · Node Agent</h2><button className="tf-cluster-button" disabled={busy} onClick={() => load()}>Обновить</button></div>
    <div className="tf-cluster-detail-content grid gap-3">
      {error && <div role="alert" className="tf-cluster-callout is-warn">{error}</div>}
      {data && <>
        <p>DNS Controller: <strong>{data.controllerNodeId || 'не назначен'}</strong> · {data.dnsMode} · ревизия {data.revision}</p>
        <p className="tf-cluster-muted">Роли здесь задают топологию и публикацию DNS, а не автоматически устанавливают компоненты. Unknown не является подтверждением отказа сервера.</p>
        {data.canManage && <div className="flex flex-wrap gap-2">
          <button className="tf-cluster-button" disabled={busy || !!token} onClick={() => setForm({ ...emptyNode, expectedRevision: data.revision })}>Добавить ноду</button>
          {['Off', 'DryRun', 'Auto'].map(mode => <button key={mode} className="tf-cluster-button" disabled={busy || mode === data.dnsMode || (mode === 'Auto' && !data.allowDnsWrites) || !!token} onClick={() => change('post', `${path}/dns-mode`, { mode })}>{mode}</button>)}
        </div>}
        <div className="tf-cluster-table-scroll"><table className="tf-cluster-table"><thead><tr><th>Нода</th><th>Роли</th><th>Состояние</th><th>Действия</th></tr></thead><tbody>
          {nodes.map(n => <tr key={n.id}><th>{n.id}<small>{n.originIp || 'private only'} · {n.priority}</small></th><td>{[n.fullApi && 'API', n.compute && 'Compute', n.database && 'DB'].filter(Boolean).join(' / ')}</td><td><Tag tone={n.health === 'Healthy' ? 'good' : n.health === 'Unhealthy' ? 'bad' : 'warn'}>{!n.enabled ? 'Disabled' : n.draining ? 'Draining' : n.health}</Tag><small>{dateTime(n.reportedAt)}</small></td><td>{data.canManage && <div className="flex flex-wrap gap-2"><button className="tf-cluster-button" disabled={busy || !!token} onClick={() => setForm({ ...n, rotateToken: false, originalId: n.id, expectedRevision: data.revision })}>Изменить</button><button className="tf-cluster-button" disabled={busy || !!token || n.id === data.controllerNodeId || !n.fullApi || !n.enabled || n.draining} onClick={() => change('post', `${path}/controller`, { controllerNodeId: n.id })}>Назначить DNS Controller</button></div>}</td></tr>)}
        </tbody></table></div>
        {!nodes.length && <p className="tf-cluster-muted">Ни одной ноды не настроено.</p>}
        {form && data.canManage && <form className="grid gap-3" onSubmit={e => { e.preventDefault(); const {id, originalId, expectedRevision, ...values} = form; const {fullApi, compute, database, enabled, draining, priority, originIp, rotateToken} = values; change('put', `${path}/nodes/${encodeURIComponent(id)}`, { fullApi, compute, database, enabled, draining, priority: Number(priority), originIp: fullApi ? originIp : null, rotateToken }, expectedRevision); }}>
          <label>Node ID <input className="tf-cluster-button" required pattern="[a-z0-9][a-z0-9-]*" maxLength={64} value={form.id} disabled={!!form.originalId || busy} onChange={e => setForm({...form,id:e.target.value})} /></label>
          <label>Origin IPv4 <input className="tf-cluster-button" value={form.originIp || ''} required={form.fullApi} disabled={!form.fullApi || busy} onChange={e => setForm({...form,originIp:e.target.value})} /></label>
          <label>Приоритет <input className="tf-cluster-button" type="number" min="0" max="10000" required value={form.priority} disabled={busy} onChange={e => setForm({...form,priority:e.target.value})} /></label>
          <div className="flex flex-wrap gap-3">{['fullApi','compute','database','enabled','draining',...(form.originalId ? ['rotateToken'] : [])].map(key => <label key={key}><input type="checkbox" checked={!!form[key]} disabled={busy} onChange={e => setForm({...form,[key]:e.target.checked})} /> {key}</label>)}</div>
          <div className="flex gap-2"><button className="tf-cluster-button is-primary" type="submit" disabled={busy}>Сохранить</button><button className="tf-cluster-button" type="button" disabled={busy} onClick={() => setForm(null)}>Отмена</button></div>
        </form>}
        {token && <div className="grid gap-2"><p>Токен Node Agent показан один раз. Перенесите его в Kubernetes Secret выбранной ноды.</p><input className="tf-cluster-button" type="password" readOnly value={token} aria-label="Node Agent token" autoComplete="off" /><div className="flex gap-2"><button className="tf-cluster-button" onClick={async () => { try { await navigator.clipboard.writeText(token); } catch { setError('Не удалось скопировать токен'); } }}>Копировать</button><button className="tf-cluster-button" onClick={() => setToken('')}>Закрыть</button></div></div>}
      </>}
    </div>
  </section>;
}
