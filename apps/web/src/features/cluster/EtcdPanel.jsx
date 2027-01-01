import React, { useCallback, useEffect, useRef, useState } from 'react';
import { getEtcdStatus, transferEtcdLeader } from '../../api/systemStatus';
import { etcdSummary } from './clusterModel';
import { Empty, Tag } from './ClusterShared';

export default function EtcdPanel({ nodes, auto, refreshId, canManage }) {
  const [preferred, setPreferred] = useState('');
  const [confirm, setConfirm] = useState(null);
  const [transferring, setTransferring] = useState(false);
  const node = nodes.find(item => item.ready && item.id === preferred)?.id || nodes.find(item => item.ready)?.id || '';
  const [status, setStatus] = useState(null);
  const [error, setError] = useState('');
  const [transferError, setTransferError] = useState('');
  const [busy, setBusy] = useState(false);
  const request = useRef(null);
  const summary = etcdSummary(status?.members);
  const allowTransfer = canManage && !busy && !transferring && !error && summary.canTransfer &&
    status?.controlAvailable && !status.operationLocked && !status.lockRecoveryRequired;
  const memberNode = member => nodes.filter(item => member.name === item.id || member.name?.startsWith(`${item.id}-`))
    .sort((a, b) => b.id.length - a.id.length)[0]?.id || member.name || member.id;
  const target = confirm && summary.leader && summary.leader.id === confirm.leaderId &&
    status?.members?.find(member => member.id === confirm.id && member.healthy && !member.learner && !member.leader);

  const memberError = value => ({ 'member unavailable': 'Нет ответа', 'member endpoint is unavailable': 'Адрес ещё не опубликован', 'invalid member endpoint': 'Некорректный адрес участника', 'member status is inconsistent or unhealthy': 'Проверка участника не пройдена' }[value] || value);

  const refresh = useCallback(async () => {
    if (!node || request.current || transferring) return;
    const controller = new AbortController();
    request.current = controller;
    setBusy(true);
    try {
      const result = await getEtcdStatus(node, { signal: controller.signal });
      if (controller.signal.aborted) return;
      setStatus(result);
      setError('');
    } catch (e) {
      if (!controller.signal.aborted) { setStatus(null); setError(e?.response?.data?.message || 'Не удалось получить состояние etcd.'); }
    } finally {
      if (request.current === controller) { request.current = null; setBusy(false); }
    }
  }, [node, transferring]);

  useEffect(() => { setConfirm(null); setStatus(null); setError(''); setBusy(false); }, [node]);

  useEffect(() => {
    refresh();
    const update = () => { if (!document.hidden) refresh(); };
    const timer = auto ? setInterval(update, 10000) : null;
    if (auto) document.addEventListener('visibilitychange', update);
    return () => { document.removeEventListener('visibilitychange', update); if (timer) clearInterval(timer); request.current?.abort(); request.current = null; };
  }, [auto, refresh, refreshId]);

  const transfer = async () => {
    if (!allowTransfer || !target || !node || request.current) return;
    setConfirm(null);
    setTransferError('');
    setTransferring(true);
    try {
      const result = await transferEtcdLeader(node, target.name);
      setStatus(result);
      setError('');
    } catch (e) {
      setTransferError(e?.response?.data?.message || 'Результат операции неизвестен. Проверьте текущего лидера.');
    } finally {
      setTransferring(false);
    }
  };

  return <section className="tf-cluster-panel">
    <div className="tf-cluster-panel-head"><h2>Состав etcd</h2>
      <label className="tf-cluster-filter">Подключение через {' '}
        <select value={node} disabled={busy || transferring} onChange={event => setPreferred(event.target.value)}>
          {!node && <option value="">Нет доступных узлов</option>}
          {nodes.map(item => <option key={item.id} value={item.id} disabled={!item.ready}>{item.id}{item.ready ? '' : ' · недоступен'}</option>)}
        </select>
      </label>
    </div>
    <div className="tf-cluster-detail-content grid gap-3">
      {status && <div className="tf-cluster-db-flow-summary tf-cluster-quorum">
        <div><span>Лидер</span><strong>{summary.leader ? memberNode(summary.leader) : 'Не определён'}</strong></div>
        <div><span>Голоса на связи</span><strong>{summary.online}/{summary.voters}</strong></div>
        <div><span>Кворум</span><Tag tone={summary.quorum ? 'good' : 'bad'} dot>{summary.quorum ? 'Есть' : 'Нет'} · нужно {summary.required}</Tag></div>
      </div>}
      {transferring && <p role="status">Передаём лидерство…</p>}
      {target && <div className="tf-cluster-callout is-warn" role="group" aria-label="Подтверждение переноса">
        Передать лидерство с {memberNode(summary.leader)} на {memberNode(target)}?
        <button type="button" className="tf-cluster-button is-primary" disabled={!allowTransfer} onClick={transfer}>Передать</button>
        <button type="button" className="tf-cluster-button" onClick={() => setConfirm(null)}>Отмена</button>
      </div>}
      {transferError && <div role="alert" className="tf-cluster-callout is-warn">
        {transferError}
        <button type="button" className="tf-cluster-button" onClick={() => setTransferError('')}>Закрыть</button>
      </div>}
      {error && <div role="alert" className="tf-cluster-callout is-warn">{error}</div>}
      {status?.lockRecoveryRequired && <div role="alert" className="tf-cluster-callout is-warn">Лидер выбран, но блокировка операции не освободилась. Перед следующей командой проверьте её состояние.</div>}
      {status && !status.controlAvailable && <div role="alert" className="tf-cluster-callout is-warn">Управление временно недоступно: агент не смог прочитать блокировку операции.</div>}
      {status?.operationLocked && !status.lockRecoveryRequired && <div role="alert" className="tf-cluster-callout is-warn">Операция etcd выполняется или требует проверки после сбоя.</div>}
      {!status && !error && <Empty>{busy ? 'Получаем состояние etcd…' : 'Нет доступных узлов.'}</Empty>}
      {status && <div className="tf-cluster-table-scroll"><table className="tf-cluster-table"><thead><tr><th>Участник</th><th>Состояние</th><th>Роль</th><th>Индекс Raft</th><th>Версия</th><th>Действие</th></tr></thead><tbody>
        {(status.members || []).map(member => <tr key={member.id}><td>{memberNode(member)}<small>{member.id}</small></td><td><Tag tone={member.healthy ? 'good' : 'bad'}>{member.healthy ? 'Доступен' : 'Недоступен'}</Tag>{member.error && <small>{memberError(member.error)}</small>}</td><td>{member.leader ? 'Лидер' : member.learner ? 'Присоединяется' : 'Участник'}</td><td>{member.raftAppliedIndex > 0 ? member.raftAppliedIndex.toLocaleString('ru-RU') : '—'}</td><td>{member.version || '—'}</td><td>{!member.leader && !member.learner && member.healthy && <button className="tf-cluster-button" type="button" disabled={!allowTransfer || !!target} onClick={() => setConfirm({ id: member.id, leaderId: summary.leader.id })}>Сделать лидером</button>}</td></tr>)}
      </tbody></table></div>}
    </div>
  </section>;
}
