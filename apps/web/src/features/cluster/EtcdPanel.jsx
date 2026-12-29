import React, { useCallback, useEffect, useRef, useState } from 'react';
import { getEtcdStatus, transferEtcdLeader } from '../../api/systemStatus';
import { Empty, Tag } from './ClusterShared';

export default function EtcdPanel({ nodes, auto, canManage }) {
  const [node, setNode] = useState(() => nodes.find(item => item.ready)?.id || '');
  const [status, setStatus] = useState(null);
  const [error, setError] = useState('');
  const [busy, setBusy] = useState(false);
  const request = useRef(null);
  const memberNode = member => nodes.find(item => member.name === item.id || member.name?.startsWith(`${item.id}-`))?.id || member.name || member.id;
  const memberError = value => ({ 'member unavailable': 'Нет ответа', 'member endpoint is unavailable': 'Адрес ещё не опубликован', 'invalid member endpoint': 'Некорректный адрес участника', 'member status is inconsistent or unhealthy': 'Проверка участника не пройдена' }[value] || value);

  const refresh = useCallback(async () => {
    if (!node || request.current) return;
    const controller = new AbortController();
    request.current = controller;
    setBusy(true);
    try {
      setStatus(await getEtcdStatus(node, { signal: controller.signal }));
      setError('');
    } catch (e) {
      if (!controller.signal.aborted) { setStatus(null); setError(e?.response?.data?.message || 'Не удалось получить состояние etcd.'); }
    } finally {
      if (request.current === controller) { request.current = null; setBusy(false); }
    }
  }, [node]);

  useEffect(() => {
    refresh();
    const timer = auto ? setInterval(refresh, 15000) : null;
    return () => { if (timer) clearInterval(timer); request.current?.abort(); request.current = null; };
  }, [auto, refresh]);

  const transfer = async (target, displayName) => {
    if (!canManage || busy || !node || !window.confirm(`Перенести лидерство etcd на ${displayName}?`)) return;
    const controller = new AbortController();
    request.current = controller;
    setBusy(true);
    try {
      setStatus(await transferEtcdLeader(node, target, { signal: controller.signal }));
      setError('');
    } catch (e) {
      if (!controller.signal.aborted) { setStatus(null); setError(e?.response?.data?.message || 'Результат операции неизвестен. Обновите состояние перед повтором.'); }
    } finally {
      if (request.current === controller) { request.current = null; setBusy(false); }
    }
  };

  return <section className="tf-cluster-panel">
    <div className="tf-cluster-panel-head"><h2>etcd</h2><button className="tf-cluster-button" type="button" disabled={busy || !node} onClick={refresh}>Обновить</button></div>
    <div className="tf-cluster-detail-content grid gap-3">
      <label>Узел для подключения {' '}
        <select value={node} disabled={busy} onChange={event => { setNode(event.target.value); setStatus(null); }}>
          {!node && <option value="">Выберите узел</option>}
          {nodes.map(item => <option key={item.id} value={item.id}>{item.id}{item.ready ? '' : ' · NotReady'}</option>)}
        </select>
      </label>
      {error && <div role="alert" className="tf-cluster-callout is-warn">{error}</div>}
      {status?.lockRecoveryRequired && <div role="alert" className="tf-cluster-callout is-warn">Лидер выбран, но блокировка операции не освободилась. Перед следующей командой проверьте её состояние.</div>}
      {status && !status.controlAvailable && <div role="alert" className="tf-cluster-callout is-warn">Управление временно недоступно: агент не смог прочитать блокировку операции.</div>}
      {status?.operationLocked && !status.lockRecoveryRequired && <div role="alert" className="tf-cluster-callout is-warn">Операция etcd выполняется или требует проверки после сбоя.</div>}
      {!status && !error && <Empty>{busy ? 'Получаем состояние etcd…' : 'Выберите узел.'}</Empty>}
      {status && <div className="tf-cluster-table-scroll"><table className="tf-cluster-table"><thead><tr><th>Участник</th><th>Состояние</th><th>Роль</th><th>Версия</th><th>Действие</th></tr></thead><tbody>
        {(status.members || []).map(member => <tr key={member.id}><td>{memberNode(member)}<small>{member.id}</small></td><td><Tag tone={member.healthy ? 'good' : 'bad'}>{member.healthy ? 'Доступен' : 'Недоступен'}</Tag>{member.error && <small>{memberError(member.error)}</small>}</td><td>{member.leader ? 'Лидер' : member.learner ? 'Присоединяется' : 'Участник'}</td><td>{member.version || '—'}</td><td>{!member.leader && !member.learner && member.healthy && <button className="tf-cluster-button" type="button" disabled={!canManage || busy || !status.controlAvailable || status.operationLocked || !(status.members || []).every(item => item.healthy && !item.learner)} onClick={() => transfer(member.name, memberNode(member))}>Сделать лидером</button>}</td></tr>)}
      </tbody></table></div>}
    </div>
  </section>;
}
