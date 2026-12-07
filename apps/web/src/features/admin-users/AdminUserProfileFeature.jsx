import React, { useState } from 'react';
import { useNavigate, useParams } from 'react-router-dom';
import { unlinkAdminTelegram, updateAdminUser } from '../../api/adminUsers';
import { blockAccount, createAccountOperation, unblockAccount } from '../../api/accountIntelligence';
import { restoreAdminMinecraftUserRating, unlinkAdminMinecraftLink, unlinkAllAdminMinecraftLinks } from '../../api/adminMinecraftLinks';
import { deleteUserSolutions } from '../../api/admin';
import { assignFeatureRole, removeFeatureRole } from '../../api/featureRoles';
import { addGroupMember, removeGroupMember } from '../../api/groups';
import { useAuth } from '../../auth/AuthContext';
import { useNotify } from '../../components/notify/NotifyProvider';
import { useQueryClient } from '../../data/QueryClientProvider';
import { handleApiError } from '../../utils/handleApiError';
import AppErrorPanel from '../../components/AppErrorPanel';
import useSaveShortcut from '../../hooks/useSaveShortcut';
import { ProfileHeader, ProfileForm, QueryContent } from './AdminUserProfileView';
import { AccessSection, ActivitySection, IntegrationsSection, ManagementSection } from './AdminUserSections';
import useAdminUserProfileData, { userProfileKey } from './useAdminUserProfileData';
import { profileForm, profilePayload, updateProfileDraft } from './profileModel.mjs';
import './admin-profile.css';

const activeOperationStatuses = new Set(['queued', 'starting', 'running']);

function UserProfile({ userId }) {
  const navigate = useNavigate();
  const notify = useNotify();
  const auth = useAuth();
  const client = useQueryClient();
  const [section, setSection] = useState('profile');
  const [activityKind, setActivityKind] = useState('code');
  const [draft, setDraft] = useState({});
  const [pageError, setPageError] = useState(null);
  const [saving, setSaving] = useState(false);
  const [actionBusy, setActionBusy] = useState('');
  const [mcRestoreAmount, setMcRestoreAmount] = useState('100');
  const [mcRestoreReason, setMcRestoreReason] = useState('');
  const [blockReason, setBlockReason] = useState('Нарушение правил платформы');
  const [blockNote, setBlockNote] = useState('');
  const [deleteReason, setDeleteReason] = useState('Удаление администратором');
  const [deleteConfirmation, setDeleteConfirmation] = useState('');
  const data = useAdminUserProfileData(userId, section, activityKind);
  const user = data.profile.data;
  const baseline = profileForm(user);
  const form = { ...baseline, ...draft };
  const dirty = Object.keys(draft).some(key => draft[key] !== baseline[key]);
  const isActive = user?.accountStatus === 'active';
  const isSelf = String(auth?.user?.id || '').toLowerCase() === String(userId || '').toLowerCase();
  const activeOperation = data.operations.data?.find(item => activeOperationStatuses.has(item.status));
  const busy = saving || !!actionBusy || data.profile.isFetching || data.profile.isError;
  const canEdit = Boolean(isActive && !busy);
  const canSave = canEdit && dirty;
  const operationsReady = data.operations.isSuccess && !data.operations.isFetching;
  const operationsLocked = !operationsReady || !!activeOperation || busy;
  const refresh = () => client.invalidateQueries({ queryKey: userProfileKey(userId) });
  const changeForm = patch => setDraft(previous => updateProfileDraft(previous, baseline, patch));

  const runAction = async (key, action, successText, errorText, { refreshProfile = true } = {}) => {
    if (busy) return null;
    try {
      setActionBusy(key);
      setPageError(null);
      const result = await action();
      notify.success(successText);
      if (refreshProfile) await refresh();
      return { result };
    } catch (error) {
      setPageError(handleApiError(error, notify, errorText));
      return null;
    } finally { setActionBusy(''); }
  };

  const saveUser = async () => {
    if (!canSave) return;
    try {
      setSaving(true);
      setPageError(null);
      // Identity returns the canonical AdminUser DTO after a successful PUT.
      const saved = await updateAdminUser(userId, profilePayload(form));
      client.setQueryData([...userProfileKey(userId), 'profile'], saved);
      setDraft({});
      notify.success('Пользователь сохранён');
      await refresh();
    } catch (error) { setPageError(handleApiError(error, notify, 'Не удалось сохранить пользователя')); }
    finally { setSaving(false); }
  };
  useSaveShortcut(saveUser, { enabled: canSave, busy: saving });

  const toggleGroup = (group, enabled) => {
    if (!isActive || operationsLocked || data.groups.isFetching || !data.groups.isSuccess) return;
    return runAction('group', () => enabled ? removeGroupMember(group.id, userId) : addGroupMember(group.id, userId),
      enabled ? 'Пользователь удалён из группы' : 'Пользователь добавлен в группу', 'Не удалось изменить группу пользователя');
  };
  const toggleRole = (role, enabled) => {
    if (!isActive || operationsLocked || !role?.canAssign || data.roles.isFetching || !data.roles.isSuccess) return;
    const code = role.code || role.Code || role.title || role.name;
    if (!code || String(code).toLowerCase() === String(user.baseRole || user.role).toLowerCase()) return;
    return runAction('role', () => enabled ? removeFeatureRole(userId, code) : assignFeatureRole(userId, code),
      enabled ? 'Роль снята' : 'Роль выдана', 'Не удалось изменить дополнительную роль');
  };
  const removeTelegram = async () => {
    if (!canEdit) return;
    const ok = await notify.confirm({ title: 'Отвязать Telegram?', message: 'Telegram перестанет использоваться для поддержки и восстановления пароля. История обращений не удаляется.', okText: 'Отвязать', cancelText: 'Отмена' });
    if (ok) await runAction('telegram-unlink', () => unlinkAdminTelegram(userId), 'Telegram отвязан', 'Не удалось отвязать Telegram');
  };
  const removeMinecraftLink = async link => {
    if (!canEdit || data.minecraft.isFetching || !data.minecraft.isSuccess) return;
    const ok = await notify.confirm({ title: 'Отвязать Minecraft-профиль?', message: `${link.nick || link.uuid} будет отвязан. Общий Minecraft-баланс и история операций сохранятся.`, okText: 'Отвязать', cancelText: 'Отмена' });
    if (ok) await runAction('mc-unlink', () => unlinkAdminMinecraftLink(link.id), 'Minecraft-профиль отвязан', 'Не удалось отвязать Minecraft-профиль');
  };
  const removeAllMinecraftLinks = async count => {
    if (!canEdit || data.minecraft.isFetching || !data.minecraft.isSuccess) return;
    const ok = await notify.confirm({ title: 'Отвязать все Minecraft-профили?', message: `Будут отключены все активные профили (${count}). Общий Minecraft-баланс не изменится.`, okText: 'Отвязать все', cancelText: 'Отмена' });
    if (ok) await runAction('mc-all', () => unlinkAllAdminMinecraftLinks(userId), 'Все Minecraft-профили отвязаны', 'Не удалось отвязать Minecraft-профили');
  };
  const restoreMinecraftRating = async () => {
    if (!canEdit || data.minecraft.isFetching || !data.minecraft.isSuccess) return;
    const amount = Math.floor(Number(mcRestoreAmount || 0));
    if (!Number.isFinite(amount) || amount <= 0) return notify.error('Укажи сумму восстановления больше 0');
    const result = await runAction('mc-restore', () => restoreAdminMinecraftUserRating(userId, { amount, reason: mcRestoreReason || null }),
      'Minecraft-баланс восстановлен', 'Не удалось восстановить Minecraft-баланс');
    if (result) setMcRestoreReason('');
  };
  const queueBlock = async () => {
    if (isSelf) return notify.error('Нельзя заблокировать собственный аккаунт');
    if (!isActive || user.blocked || operationsLocked) return;
    const ok = await notify.confirm({ title: 'Заблокировать аккаунт?', message: `Вход пользователя ${user.login || userId} будет заблокирован.`, okText: 'Заблокировать', cancelText: 'Отмена' });
    if (ok) await runAction('block', () => blockAccount(userId, { reason: blockReason || 'manual', note: blockNote || null }), 'Блокировка поставлена в очередь', 'Не удалось поставить блокировку');
  };
  const queueUnblock = () => {
    if (!user?.blocked || operationsLocked) return;
    return runAction('unblock', () => unblockAccount(userId), 'Разблокировка поставлена в очередь', 'Не удалось поставить разблокировку');
  };
  const deleteCodeSolutions = async () => {
    if (operationsLocked) return;
    const ok = await notify.confirm({ title: 'Удалить code-решения?', message: 'Будут удалены все code-сабмиты пользователя. Действие необратимо.', okText: 'Удалить', cancelText: 'Отмена' });
    if (ok) await runAction('delete-code', () => deleteUserSolutions(userId, { kind: 'code' }), 'Code-решения удалены', 'Не удалось удалить code-решения');
  };
  const deleteUserAccount = async () => {
    if (!isActive || isSelf || operationsLocked) return;
    const confirmation = String(deleteConfirmation || '').trim();
    const accepted = [userId, user?.login, user?.displayName, user?.fullName].filter(Boolean).some(value => String(value).trim().toLowerCase() === confirmation.toLowerCase());
    if (!accepted) return notify.error('Введи точный логин, имя или ID удаляемого аккаунта');
    const operation = await runAction('delete-account', () => createAccountOperation({ type: 'delete', sourceUserId: userId, reason: deleteReason || 'Удаление администратором', confirmation, hardDelete: false }),
      'Безопасное удаление поставлено в очередь', 'Не удалось удалить пользователя', { refreshProfile: false });
    if (operation?.result) {
      void client.invalidateQueries({ queryKey: userProfileKey(userId), refetch: false });
      navigate('/admin/ai/account-manager?tab=operations');
    }
  };

  return <div className="tf-user-profile">
    <ProfileHeader user={user} userId={userId} rating={data.rating.isError ? null : data.rating.data} section={section} onSection={setSection}
      onRefresh={() => { setPageError(null); void refresh(); }} onSave={saveUser} canSave={canSave} saving={saving} dirty={dirty}
      busy={saving || !!actionBusy || data.profile.isFetching} />
    {pageError ? <AppErrorPanel error={pageError} compact /> : null}
    {data.rating.isError && user ? <div className="tf-profile-notice" role="status">Статистика рейтинга недоступна. <button type="button" className="tf-profile-link" onClick={() => data.rating.refetch().catch(() => {})}>Повторить</button></div> : null}
    <QueryContent query={data.profile} label="Не удалось загрузить профиль">{() => <div className="tf-profile-content">
      {section === 'profile' ? <ProfileForm form={form} user={user} rolesQuery={data.roles} canEdit={canEdit} onChange={changeForm} /> : null}
      {section === 'access' ? <AccessSection user={user} rolesQuery={data.roles} groupsQuery={data.groups} operationsQuery={data.operations} activeOperation={activeOperation}
        locked={!isActive || operationsLocked} onGroup={toggleGroup} onRole={toggleRole} /> : null}
      {section === 'integrations' ? <IntegrationsSection user={user} minecraftQuery={data.minecraft} busy={busy} canEdit={canEdit}
        onRemoveTelegram={removeTelegram} onRemoveLink={removeMinecraftLink} onRemoveAll={removeAllMinecraftLinks}
        restore={{ amount: mcRestoreAmount, setAmount: setMcRestoreAmount, reason: mcRestoreReason, setReason: setMcRestoreReason, submit: restoreMinecraftRating }} /> : null}
      {section === 'activity' ? <ActivitySection kind={activityKind} onKind={setActivityKind} activityQuery={data.activity} auditQuery={data.audit} /> : null}
      {section === 'management' ? <ManagementSection user={user} userId={userId} isSelf={isSelf} isActive={isActive} busy={busy} operationsQuery={data.operations} activeOperation={activeOperation}
        block={{ reason: blockReason, setReason: setBlockReason, note: blockNote, setNote: setBlockNote, submit: queueBlock, unblock: queueUnblock }}
        deletion={{ reason: deleteReason, setReason: setDeleteReason, confirmation: deleteConfirmation, setConfirmation: setDeleteConfirmation, submit: deleteUserAccount }} onDeleteSolutions={deleteCodeSolutions} /> : null}
    </div>}</QueryContent>
  </div>;
}

export default function AdminUserProfileFeature() {
  const { userId } = useParams();
  // Reset form and local action state even when routing directly from one
  // user's management page to another (e.g. a merged account link).
  return <UserProfile key={userId} userId={userId} />;
}
