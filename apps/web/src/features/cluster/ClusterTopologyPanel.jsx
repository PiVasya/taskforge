import React, { useCallback, useEffect, useRef, useState } from 'react';
import api from '../../api/http';
import { emitAuthRequired } from '../../auth/authEvents';
import { Empty, Row, Tag } from './ClusterShared';
import { bytes, computeSummary, dateTime, nodeComputeStatus } from './clusterModel';

import KubernetesNodeDetails from './KubernetesNodeDetails';

const path = '/api/admin/cluster/topology';
const emptyNodes = [];
const errorText = value => value ? <pre role="alert" className="tf-cluster-callout is-warn tf-cluster-error-text">{value}</pre> : null;
const describeError = e => {
  const code = e?.response?.data?.code;
  const message = e?.response?.data?.message;
  if (code === 'CLUSTER_REVISION_CONFLICT') return 'Конфигурация изменилась. Список обновлён; проверьте введённые значения и повторите действие.';
  if (code === 'CLUSTER_ROLE_APPLY_FAILED') return `Настройки сохранены, но K3s не подтвердил применение. ${message || ''}`;
  if (code === 'DATABASE_REQUIRES_TOPOLOGY_OPERATION') return 'Сначала выведите PostgreSQL этого сервера из pgEdge через развёртывание конфигурации кластера. Роль Full API пока не изменена.';
  return [code, message].filter(Boolean).join(': ') || `Не удалось выполнить запрос (${e?.response?.status || 'сеть'})`;
};
const handshake = value => value > 0 ? dateTime(Number(value) * 1000) : 'Не было';
const databaseStatus = node => {
  if (!node.appliedRoles) return 'Нет данных о БД';
  if (!node.appliedRoles.database) return 'Не развёрнута';
  if (!node.databasePodReady) return 'PostgreSQL не готова';
  if (node.databaseHealth === 'Healthy') return 'Готова';
  if (node.databaseHealth === 'Unhealthy') return 'Ошибка проверки Spock';
  return 'PostgreSQL готова · нет свежего отчёта Spock';
};

export function useClusterTopology(auto, refreshId) {
  const [data, setData] = useState(null);
  const [error, setError] = useState('');
  const revision = useRef(0);
  const latest = useRef(0);
  const load = useCallback(async (signal) => {
    const seq = ++latest.current;
    try {
      const r = await api.get(path, { signal });
      if (seq !== latest.current || signal?.aborted || r.data.revision < revision.current) return;
      revision.current = r.data.revision;
      setData(r.data);
      setError('');
    } catch (e) {
      if (!signal?.aborted && seq === latest.current) {
        if (Number(e?.response?.status) === 401) emitAuthRequired();
        setError(describeError(e));
      }
    }
  }, []);
  useEffect(() => {
    const c = new AbortController();
    let pending = false;
    const update = async () => {
      if (document.hidden || pending || c.signal.aborted) return;
      pending = true;
      try { await load(c.signal); } finally { pending = false; }
    };
    update();
    const timer = auto ? setInterval(update, 10000) : null;
    if (auto || document.hidden) document.addEventListener('visibilitychange', update, { once: !auto });
    return () => { c.abort(); document.removeEventListener('visibilitychange', update); if (timer) clearInterval(timer); };
  }, [auto, load, refreshId]);
  return { data, error, setError, revision, load };
}

function WorkersTab({ node, snapshot, revision, canManage, busy, drafts, setDrafts, change }) {
  const workloads = nodeComputeStatus(node, snapshot);
  if (!workloads.length) return <Empty>На этом узле нет вычислительных сервисов.</Empty>;
  return <>
      <p className="tf-cluster-muted">{computeSummary(node, snapshot)}</p>
    <div className="tf-cluster-table-scroll"><table className="tf-cluster-table"><thead><tr><th>Сервис</th><th>Готово / запрошено</th><th>Реплики</th><th>Действия</th></tr></thead><tbody>
      {workloads.map(w => {
        const key = `${node.id}/${w.base}`;
        const configured = w.configured;
        const draft = drafts[key];
        const value = draft?.value ?? configured;
        const stale = draft && draft.revision !== revision;
        const invalid = String(value).trim() === '' || !Number.isSafeInteger(Number(value)) || Number(value) < 0 || Number(value) > 2147483647;
        return <tr key={w.name}><th>{w.base}</th>
          <td>{w.ready} / {w.target} <Tag tone={w.settled ? w.target ? 'good' : 'muted' : 'warn'}>{w.status}</Tag><small>В K3s {w.desired} · Pod {w.pods}</small></td>
          <td>{canManage ? <input className="tf-cluster-button" aria-label={`Реплики ${w.base} на ${node.id}`} type="number" min="0" value={value} disabled={busy} onChange={e => setDrafts(old => ({ ...old, [key]: { value: e.target.value, revision: old[key]?.revision ?? revision } }))} /> : configured}</td>
          <td>{canManage && <div className="flex flex-wrap gap-2">
            <button type="button" className="tf-cluster-button" disabled={busy || invalid || stale || !node.compute || (Number(value) === configured && w.settled)} onClick={() => change('put', `${path}/nodes/${encodeURIComponent(node.id)}/compute/${encodeURIComponent(w.base)}`, { replicas: Number(value) }, draft?.revision ?? revision, { draftKey: key, closeForm: false })}>Применить</button>
            {draft && <button type="button" className="tf-cluster-button" disabled={busy} onClick={() => setDrafts(old => ({ ...old, [key]: undefined }))}>{stale ? 'Настройки изменились · сбросить' : 'Сбросить'}</button>}
            <button type="button" className="tf-cluster-button" disabled={busy || !w.target || !w.settled} onClick={() => change('post', `${path}/nodes/${encodeURIComponent(node.id)}/compute/${encodeURIComponent(w.base)}/restart`, {}, undefined, { closeForm: false })}>Перезапустить</button>
          </div>}</td></tr>;
      })}
    </tbody></table></div>
  </>;
}

function NetworkTab({ node }) {
  const report = node.report || {};
  const network = report.network || {};
  return <section className="grid gap-3"><h3>Сетевые подключения</h3>
      <Row label="Узел и внутренний IP">{network.hostname || '—'} · {network.internalIp || '—'}</Row>
      <Row label="WireGuard">{network.vpnInterface || '—'} · {network.vpnAddress || '—'}</Row>
      <Row label="UFW"><Tag tone={network.firewall === 'Status: active' ? 'good' : 'warn'}>{network.firewall || 'Нет данных'}</Tag></Row>
      {errorText(network.error)}
      <div className="tf-cluster-table-scroll"><table className="tf-cluster-table"><thead><tr><th>Узел и маршруты</th><th>Последняя связь</th><th>Получено</th><th>Отправлено</th></tr></thead><tbody>
        {(network.wireGuardPeers || []).map((peer, i) => <tr key={`${peer.endpoint}/${i}`}><th>{peer.endpoint || 'endpoint не задан'}<small>{(peer.allowedIps || []).join(', ') || '—'}</small></th><td>{handshake(peer.latestHandshake)}</td><td>{bytes(peer.receiveBytes)}</td><td>{bytes(peer.transmitBytes)}</td></tr>)}
      </tbody></table>{!network.wireGuardPeers?.length && <Empty>Нет данных о подключениях WireGuard.</Empty>}</div>
  </section>;
}

const tabs = [['containers', 'Контейнеры'], ['workers', 'Вычисления'], ['roles', 'Роли'], ['network', 'Сеть']];

function Roles({ node, data, snapshot, busy, form, setForm, change }) {
  const actual = node.appliedRoles;
  const showRole = (label, wanted, applied) => <Row label={label}>
    <Tag tone={applied == null || wanted !== applied ? 'warn' : applied ? 'good' : 'muted'}>
      {applied == null ? 'Нет данных' : applied ? 'Включено' : 'Отключено'}
    </Tag>
    {wanted !== applied && <span> Ожидается {wanted ? 'включение' : 'отключение'}</span>}
  </Row>;
  const active = node.enabled && !node.draining;
  const conflict = form && form.expectedRevision !== data.revision;
  return <div className="tf-cluster-roles">
    <div className="tf-cluster-heading"><h3>{node.id}</h3><Tag>Ревизия {data.revision}</Tag>
      {data.canManage && !form && <button type="button" className="tf-cluster-button" disabled={busy} onClick={() => setForm({ ...node, expectedRevision: data.revision })}>Настроить</button>}
    </div>
    {!actual?.ready && <Tag tone="warn">Узел недоступен. Применение ролей не подтверждено.</Tag>}
    {showRole('Full API', node.fullApi && active, actual?.fullApi)}
    {showRole('Вычисления', node.compute && active, actual?.compute)}
    {showRole('PostgreSQL', node.database, actual?.database)}
    <Row label="Состояние БД">{databaseStatus(node)}</Row>
    <Row label="Воркеры">{computeSummary(node, snapshot)}</Row>
    <Row label="Новые поды">{actual ? actual.schedulable ? 'Разрешены' : 'Запрещены' : 'Нет данных'}</Row>
    {errorText(node.report?.controlError)}
          {form && data.canManage && <form className="grid gap-3" onSubmit={e => { e.preventDefault(); if (busy || conflict) return; const { id, expectedRevision, ...values } = form; const { fullApi, compute, database, enabled, draining, priority, originIp } = values; change('put', `${path}/nodes/${encodeURIComponent(id)}`, { fullApi, compute, database, enabled, draining, priority: Number(priority), originIp }, expectedRevision); }}>
            <h3>Роли сервера {form.id}</h3>
            <label><input type="checkbox" checked={!!form.fullApi} disabled={busy || (form.fullApi ? actual?.database : !node.databaseReady)} onChange={e => setForm({ ...form, fullApi: e.target.checked, database: e.target.checked })} /> Full API</label>
            {(!node.databaseReady || actual?.database) && <p className="tf-cluster-muted">{actual?.database ? 'Для отключения Full API сначала перенесите локальную БД через конфигурацию кластера.' : 'Для Full API нужна готовая локальная БД с репликацией Spock.'}</p>}
            <label><input type="checkbox" checked={!!form.compute} disabled={busy} onChange={e => setForm({ ...form, compute: e.target.checked })} /> Вычислительные воркеры</label>
            <label><input type="checkbox" checked={!!form.enabled} disabled={busy} onChange={e => setForm({ ...form, enabled: e.target.checked })} /> Узел включён</label>
            <label><input type="checkbox" checked={!!form.draining} disabled={busy} onChange={e => setForm({ ...form, draining: e.target.checked })} /> Остановить воркеры и запретить размещение новых подов</label>
            {conflict && <p role="alert">Настройки уже изменились. Откройте форму заново.</p>}
            <div className="flex gap-2"><button className="tf-cluster-button is-primary" type="submit" disabled={busy || conflict}>Применить в K3s</button><button className="tf-cluster-button" type="button" disabled={busy} onClick={() => setForm(null)}>Отмена</button></div>
          </form>}

  </div>;
}

export default function ClusterTopologyPanel({ auto, refreshId, snapshot, selectedNodeId, onRefresh, canViewLogs, onSelect }) {
  const [tab, setTab] = useState('containers');
  const [actionError, setActionError] = useState('');
  const [form, setForm] = useState(null);
  const [busy, setBusy] = useState(false);
  const [drafts, setDrafts] = useState({});
  const { data, error, revision, load } = useClusterTopology(auto, refreshId);
  const refresh = () => Promise.all([load(), onRefresh?.()]);
  const change = async (method, url, values, expectedRevision = data?.revision ?? 0, options = {}) => {
    if (busy || !data?.canManage) return;
    setBusy(true); setActionError('');
    try {
      const r = await api.request({ method, url, data: { ...values, expectedRevision } });
      revision.current = Math.max(revision.current, r.data.revision);
      if (options.draftKey) setDrafts(old => { const next = { ...old }; delete next[options.draftKey]; return next; });
      if (options.closeForm !== false) setForm(null);
      await refresh();
    } catch (e) {
      const result = e.response?.data;
      if (result?.revision > revision.current) revision.current = result.revision;
      if (result?.code === 'CLUSTER_REVISION_CONFLICT' || result?.code === 'CLUSTER_ROLE_APPLY_FAILED') setForm(null);
      await refresh();
      setActionError(describeError(e));
    }
    finally { setBusy(false); }
  };
  const nodes = data?.nodes || emptyNodes;
  const selectedNode = nodes.find(node => node.id === selectedNodeId) || null;

  const physical = snapshot.nodes.find(n => n.id === selectedNodeId);
  const missing = nodes.filter(n => !snapshot.nodes.some(known => known.id === n.id));
  const props = { node: selectedNode, snapshot, busy, change };
  useEffect(() => { setForm(null); setActionError(''); }, [selectedNodeId]);
  return <>
    {missing.length > 0 && <div className="tf-cluster-callout is-warn">Нет связи с узлами
      {missing.map(n => <button key={n.id} className="tf-cluster-button" type="button" onClick={() => { onSelect(n.id); setTab('roles'); }}>{n.id}</button>)}
    </div>}
    {(actionError || error) && <div className="tf-cluster-callout is-warn" role="alert">{actionError || error}</div>}
    {selectedNodeId && <>
      <div className="tf-cluster-node-tabs" role="group" aria-label="Разделы сервера">
        {tabs.map(([id, label]) => <button key={id} type="button" className="tf-cluster-button" aria-pressed={tab === id} onClick={() => setTab(id)}>{label}</button>)}
      </div>
      {tab === 'containers' && physical
        ? <KubernetesNodeDetails key={physical.id} node={physical} topologyNode={selectedNode} pods={snapshot.pods || []} canViewLogs={canViewLogs} />
        : <section className="tf-cluster-panel tf-cluster-detail-content">
          {!selectedNode ? <Empty>{!data && !error ? 'Получаем роли…' : 'Сервер не найден в конфигурации.'}</Empty>
            : tab === 'workers' ? <WorkersTab {...props} canManage={data.canManage && !error} revision={data.revision} drafts={drafts} setDrafts={setDrafts} />
            : tab === 'roles' ? <Roles {...props} data={data} busy={busy || !!error} form={form?.id === selectedNode.id ? form : null} setForm={setForm} />
            : tab === 'network' ? <NetworkTab node={selectedNode} />
            : <Empty>Сервер не найден в K3s.</Empty>}
        </section>}
    </>}
  </>;
}
