import React from 'react';
import { Link } from 'react-router-dom';
import { Ban, Bot, History, Link2, Merge, Pickaxe, RefreshCcw, Shield, ShieldCheck, Trash2, Users } from 'lucide-react';
import { Badge, Button, Field, Input, Textarea } from '../../components/ui';
import { formatCount, formatDate } from './directoryModel.mjs';
import { ACTIVITY_KINDS } from './profileModel.mjs';
import { ProfilePanel, ProfileDisclosure, QueryContent } from './AdminUserProfileView';

const telegramHandle = value => {
  const raw = String(value || '').trim();
  return raw ? (raw.startsWith('@') ? raw : `@${raw}`) : '—';
};
const operationLabel = type => ({ block: 'Блокировка', unblock: 'Разблокировка', merge: 'Объединение', delete: 'Удаление' }[type] || type || 'Операция');
const operationIntent = status => status === 'completed' ? 'success' : status === 'failed' ? 'danger' : status === 'cancelled' ? 'outline' : 'secondary';
const Empty = ({ children }) => <p className="tf-profile-muted">{children}</p>;
const Metric = ({ label, value }) => <div><dt>{label}</dt><dd>{formatCount(value)}</dd></div>;

export function AccessSection({ user, rolesQuery, groupsQuery, operationsQuery, locked, activeOperation, onGroup, onRole }) {
  const roleSet = new Set((user.assignedFeatureRoles || []).map(role => String(role).toLowerCase()));
  const baseRole = String(user.baseRole || user.role || '').toLowerCase();
  return <>
    {operationsQuery.isError ? <QueryContent query={operationsQuery} label="Состояние операций недоступно">{() => null}</QueryContent> : operationsQuery.isPending || operationsQuery.isFetching ? <p className="tf-profile-muted" role="status">Проверяем состояние операций…</p> : null}
    {activeOperation ? <p className="tf-profile-muted" role="status">{operationLabel(activeOperation.type)} выполняется · {activeOperation.progressPercent || 0}%</p> : null}
    <div className="tf-profile-columns">
      <ProfilePanel title="Группы" icon={Users} action={groupsQuery.isSuccess && !groupsQuery.isError ? <span className="tf-profile-muted">Выбрано: {groupsQuery.data.ids.length}</span> : null}>
        <QueryContent query={groupsQuery} label="Группы недоступны">{({ items, ids }) => {
          const memberIds = new Set(ids.map(id => String(id).toLowerCase()));
          return items.length ? <div className="tf-profile-check-list">{items.map(group => <label key={group.id} className="tf-profile-row tf-profile-check-row">
            <span className="tf-profile-row-text"><strong>{group.name || group.id}</strong>{group.description ? <small>{group.description}</small> : null}</span>
            <input type="checkbox" disabled={locked || groupsQuery.isFetching} checked={memberIds.has(String(group.id).toLowerCase())} onChange={() => onGroup(group, memberIds.has(String(group.id).toLowerCase()))} />
          </label>)}</div> : <Empty>Групп нет.</Empty>;
        }}</QueryContent>
      </ProfilePanel>
      <ProfilePanel title="Дополнительные роли" icon={Shield}>
        <QueryContent query={rolesQuery} label="Роли недоступны">{roles => roles.length ? <div className="tf-profile-check-list">{roles.map(role => {
          const code = role.code || role.Code || role.title || role.name;
          const isBase = baseRole === String(code || '').toLowerCase();
          const enabled = isBase || roleSet.has(String(code || '').toLowerCase());
          return <label key={role.id || code} className="tf-profile-row tf-profile-check-row">
            <span className="tf-profile-row-text"><strong>{role.title || role.name || code}</strong><small>{code}{isBase ? ' · базовая роль' : !role.canAssign ? ' · выше или равна вашей роли' : ''}</small></span>
            <input type="checkbox" disabled={locked || rolesQuery.isFetching || !role.canAssign || isBase} checked={enabled} onChange={() => onRole(role, enabled)} />
          </label>;
        })}</div> : <Empty>Дополнительных ролей нет.</Empty>}</QueryContent>
      </ProfilePanel>
    </div>
  </>;
}

export function IntegrationsSection({ user, minecraftQuery, busy, canEdit, onRemoveTelegram, onRemoveLink, onRemoveAll, restore }) {
  return <div className="tf-profile-columns">
    <ProfilePanel title="Telegram" icon={Bot} action={<Badge intent={user.telegramLinked ? 'success' : 'outline'}>{user.telegramLinked ? 'Привязан' : 'Не привязан'}</Badge>}>
      {user.telegramLinked ? <>
        <dl className="tf-profile-facts">
          <div><dt>Username</dt><dd>{telegramHandle(user.telegramUsername)}</dd></div>
          <div><dt>Chat ID</dt><dd>{user.telegramChatId || '—'}</dd></div>
          <div><dt>Привязан</dt><dd>{formatDate(user.telegramLinkedAtUtc)}</dd></div>
          <div><dt>Успешных привязок</dt><dd>{formatCount(user.telegramLinkCount)}</dd></div>
        </dl>
        <div className="tf-profile-actions"><Button variant="outline" className="tf-profile-danger" disabled={busy || !canEdit} onClick={onRemoveTelegram}><Link2 size={16} /> Отвязать Telegram</Button></div>
      </> : <Empty>Telegram не привязан.</Empty>}
    </ProfilePanel>
    <ProfilePanel title="Minecraft" icon={Pickaxe}>
      <QueryContent query={minecraftQuery} label="Minecraft недоступен">{rating => {
        const links = Array.isArray(rating.activeLinks) ? rating.activeLinks : [];
        return <>
          <dl className="tf-profile-facts tf-profile-mc-facts">
            <Metric label="Основной рейтинг" value={rating.baseRating} /><Metric label="Баланс MC" value={rating.minecraftBalance ?? rating.balance} />
            <Metric label="Потрачено" value={rating.minecraftSpent} /><Metric label="Восстановлено" value={rating.minecraftRestored} />
          </dl>
          <p className="tf-profile-muted">Координаты / сундук / возврат: {rating.deathCoordinatesCost ?? 10} / {rating.deathChestCost ?? 50} / {rating.deathTeleportCost ?? 100}</p>
          <div className="tf-profile-subhead"><strong>Активные профили · {links.length}</strong>{links.length > 1 ? <Button variant="outline" className="tf-profile-danger" disabled={busy || !canEdit || minecraftQuery.isFetching} onClick={() => onRemoveAll(links.length)}>Отвязать все</Button> : null}</div>
          {links.length ? <div className="tf-profile-list">{links.map(link => <div key={link.id} className="tf-profile-row">
            <div className="tf-profile-row-text"><strong>{link.nick || 'Без ника'}</strong><small>UUID: {link.uuid || 'ещё не закреплён'}</small><small>{formatDate(link.linkedAtUtc)}</small></div>
            <Button variant="outline" className="tf-profile-danger" disabled={busy || !canEdit || minecraftQuery.isFetching} onClick={() => onRemoveLink(link)}>Отвязать</Button>
          </div>)}</div> : <Empty>Активных Minecraft-профилей нет.</Empty>}
          <ProfileDisclosure title="Восстановить баланс">
            <div className="tf-profile-fields tf-profile-fields-short">
              <Field label="Сумма"><Input value={restore.amount} onChange={e => restore.setAmount(e.target.value)} inputMode="numeric" disabled={busy || !canEdit} /></Field>
              <Field label="Причина"><Input value={restore.reason} onChange={e => restore.setReason(e.target.value)} disabled={busy || !canEdit} /></Field>
            </div>
            <Button disabled={busy || !canEdit || minecraftQuery.isFetching} onClick={restore.submit}>Восстановить</Button>
          </ProfileDisclosure>
          <ProfileDisclosure title={`Последние операции · ${(rating.transactions || []).length}`}>
            <div className="tf-profile-list">{(rating.transactions || []).length ? rating.transactions.map(tx => <div className="tf-profile-row" key={tx.id}>
              <div className="tf-profile-row-text"><strong>{tx.reason || tx.kind}</strong><small>{formatDate(tx.createdAtUtc)} · {tx.kind}</small></div>
              <Badge intent={Number(tx.delta || 0) >= 0 ? 'success' : 'danger'}>{Number(tx.delta || 0) >= 0 ? '+' : ''}{tx.delta}</Badge>
            </div>) : <Empty>Операций Minecraft-баланса пока нет.</Empty>}</div>
          </ProfileDisclosure>
        </>;
      }}</QueryContent>
    </ProfilePanel>
  </div>;
}

export function ActivitySection({ kind, onKind, activityQuery, auditQuery }) {
  return <ProfilePanel title={kind === 'audit' ? 'Источники рейтинга' : 'Последние решения и попытки'} icon={History}
    action={kind === 'audit' ? <Button variant="outline" disabled={auditQuery.isFetching} onClick={() => auditQuery.refetch().catch(() => {})}><RefreshCcw size={15} /> Проверить начисления</Button> : null}>
    <nav className="tf-profile-subtabs" aria-label="Тип активности">
      {ACTIVITY_KINDS.map(item => <button key={item.key} type="button" className="tf-profile-subtab" aria-pressed={kind === item.key} onClick={() => onKind(item.key)}>{item.label}</button>)}
    </nav>
    {kind === 'audit' ? <QueryContent query={auditQuery} label="Начисления недоступны">{audit => <>
      <p className="tf-profile-muted">Подтверждённый рейтинг: {formatCount(audit.totalScore)} · заданий: {formatCount(audit.solvedCount)}{audit.ignoredDeletedAssignmentCount > 0 ? ` · исключено удалённых: ${audit.ignoredDeletedAssignmentCount}` : ''}</p>
      <div className="tf-profile-list">{(audit.topAssignments || []).map(item => <div key={item.assignmentId} className="tf-profile-row"><div className="tf-profile-row-text"><strong>{item.title}</strong><small>{item.assignmentId}</small></div><Badge intent="outline">+{item.rating}</Badge></div>)}</div>
      {audit.totalAssignments > 50 ? <Empty>Показаны 50 заданий с наибольшим вкладом.</Empty> : null}
    </>}</QueryContent> : <QueryContent query={activityQuery} label="История недоступна">{rows => rows.length ? <div className="tf-profile-list">
      {rows.map((row, index) => <div className="tf-profile-row tf-profile-activity-row" key={row.id || row.attemptId || `${kind}-${index}`}>
        <div className="tf-profile-row-text"><strong>{row.assignmentTitle || row.title || row.assignmentName || row.assignmentId || 'Без названия'}</strong><small>{row.assignmentId || row.id || row.attemptId || ''}</small></div>
        <time>{formatDate(row.createdAt || row.submittedAt || row.finishedAt || row.startedAt)}</time>
        <Badge intent={row.status === 'Accepted' || row.passed === true || row.isPassed === true ? 'success' : 'outline'}>{row.status || (row.passed === true || row.isPassed === true ? 'Пройдено' : 'Не пройдено')}</Badge>
      </div>)}
    </div> : <Empty>Записей нет.</Empty>}</QueryContent>}
  </ProfilePanel>;
}

export function ManagementSection({ user, userId, isSelf, isActive, busy, operationsQuery, activeOperation, block, deletion, onDeleteSolutions }) {
  const operationsReady = operationsQuery.isSuccess && !operationsQuery.isFetching;
  const locked = !operationsReady || !!activeOperation || busy;
  return <div className="tf-profile-columns">
    <ProfilePanel title="Управление аккаунтом" icon={Shield}>
      <dl className="tf-profile-facts">
        {user.blocked ? <><div><dt>Заблокирован</dt><dd>{formatDate(user.blockedAtUtc)}</dd></div><div><dt>Причина</dt><dd>{user.blockReason || '—'}</dd></div><div><dt>До</dt><dd>{formatDate(user.blockExpiresAtUtc)}</dd></div></> : null}
        {user.mergedIntoUserId ? <div><dt>Объединён в</dt><dd><Link className="tf-profile-link" to={`/admin/users/${user.mergedIntoUserId}`}>{user.mergedIntoUserId}</Link></dd></div> : null}
        {user.deletedAtUtc ? <div><dt>Удалён</dt><dd>{formatDate(user.deletedAtUtc)}</dd></div> : null}
        {user.deletionReason ? <div><dt>Причина удаления</dt><dd>{user.deletionReason}</dd></div> : null}
      </dl>
      {activeOperation ? <p className="tf-profile-muted" role="status">{operationLabel(activeOperation.type)} выполняется · {activeOperation.progressPercent || 0}% · {activeOperation.phase || activeOperation.status}</p> : null}
      {!operationsReady ? <p className="tf-profile-muted" role="status">{operationsQuery.isError ? 'Операции недоступны. Изменения заблокированы.' : 'Проверяем состояние операций…'}</p> : null}
      <div className="tf-profile-actions"><Link className="btn-outline tf-profile-button" to="/admin/ai/account-manager"><Merge size={16} /> Поиск дублей и объединение</Link></div>
      {user.blocked ? <Button variant="outline" disabled={locked} onClick={block.unblock}><ShieldCheck size={16} /> Разблокировать</Button> : <ProfileDisclosure title={<><Ban size={16} /> Заблокировать аккаунт</>}>
        <div className="tf-profile-form-stack">
          <Field label="Причина блокировки"><Input disabled={locked || !isActive || isSelf} value={block.reason} onChange={e => block.setReason(e.target.value)} /></Field>
          <Field label="Комментарий"><Textarea disabled={locked || !isActive || isSelf} rows={2} value={block.note} onChange={e => block.setNote(e.target.value)} /></Field>
          <Button variant="outline" className="tf-profile-danger" disabled={locked || !isActive || isSelf} onClick={block.submit}><Ban size={16} /> Заблокировать</Button>
        </div>
      </ProfileDisclosure>}
      <ProfileDisclosure title={<><Trash2 size={16} /> Удаление данных</>} className="tf-profile-danger-disclosure">
        <div className="tf-profile-form-stack">
          <Button variant="outline" className="tf-profile-danger" disabled={locked} onClick={onDeleteSolutions}>Удалить code-решения</Button>
          <p className="tf-profile-muted">Безопасное удаление аккаунта блокирует его, очищает данные по сервисам и сохраняет аудит. Введи точный логин, имя или ID.</p>
          <Field label="Причина"><Input disabled={locked || !isActive || isSelf} value={deletion.reason} onChange={e => deletion.setReason(e.target.value)} /></Field>
          <Field label="Подтверждение"><Input disabled={locked || !isActive || isSelf} value={deletion.confirmation} onChange={e => deletion.setConfirmation(e.target.value)} placeholder={user.login || userId} /></Field>
          <Button variant="outline" className="tf-profile-danger" disabled={locked || !isActive || isSelf} onClick={deletion.submit}><Trash2 size={16} /> Безопасно удалить</Button>
        </div>
      </ProfileDisclosure>
    </ProfilePanel>
    <ProfilePanel title="Последние операции" icon={History} action={<Link className="tf-profile-link" to="/admin/ai/account-manager?tab=operations">Открыть журнал</Link>}>
      <QueryContent query={operationsQuery} label="Операции недоступны">{operations => operations.length ? <div className="tf-profile-list">{operations.slice(0, 8).map(operation => <div className="tf-profile-row" key={operation.id}>
        <div className="tf-profile-row-text"><strong>{operationLabel(operation.type)}</strong><small>{formatDate(operation.createdAtUtc)} · {operation.phase || operation.status}</small></div>
        <div className="tf-profile-actions"><Badge intent={operationIntent(operation.status)}>{operation.status}</Badge><Badge intent="outline">{operation.progressPercent || 0}%</Badge></div>
      </div>)}</div> : <Empty>Операций жизненного цикла пока нет.</Empty>}</QueryContent>
    </ProfilePanel>
  </div>;
}
