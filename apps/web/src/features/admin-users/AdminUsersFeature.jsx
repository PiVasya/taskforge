import React, { useCallback, useEffect, useState } from 'react';
import { useNavigate } from 'react-router-dom';
import { Copy, ExternalLink, RefreshCcw, UserCog, Calculator } from 'lucide-react';
import { requestAdminRatingRebuild, getAdminRatingRebuildStatus } from '../../api/admin';
import { handleApiError } from '../../utils/handleApiError';
import { useNotify } from '../../components/notify/NotifyProvider';
import AppErrorPanel from '../../components/AppErrorPanel';
import { Button } from '../../components/ui';
import { ContextMenu, ContextMenuItem, ContextMenuLabel, ContextMenuSeparator, claimContextMenuEvent } from '../../components/ui/ContextMenu';
import { DEFAULT_FILTERS, formatCount, selectSort } from './directoryModel.mjs';
import useAdminDirectory from './useAdminDirectory';
import { DirectoryToolbar, DirectoryUserCard, DirectoryMore } from './AdminDirectoryView';

export default function AdminUsersFeature() {
  const notify = useNotify();
  const navigate = useNavigate();
  const [filters, setFilters] = useState(DEFAULT_FILTERS);
  const [filtersOpen, setFiltersOpen] = useState(false);
  const [revision, setRevision] = useState(0);
  const [ratingRebuild, setRatingRebuild] = useState(null);
  const [ratingRebuildBusy, setRatingRebuildBusy] = useState(false);
  const [contextMenu, setContextMenu] = useState({ open: false, x: 0, y: 0, user: null });
  const directory = useAdminDirectory(filters, revision, notify);

  const closeContextMenu = () => setContextMenu(current => current.open ? { ...current, open: false } : current);
  const openContextMenu = useCallback((event, user) => {
    if (!claimContextMenuEvent(event)) return;
    setContextMenu({ open: true, x: event.clientX, y: event.clientY, user });
  }, []);
  const copyUserValue = async (value, label) => {
    if (!value) return;
    try { await navigator.clipboard.writeText(String(value)); notify.success(`${label} скопирован`); }
    catch { notify.warn('Не удалось скопировать'); }
  };
  const changeFilter = (key, value) => {
    closeContextMenu();
    setFilters(current => current[key] === value ? current : { ...current, [key]: value });
  };
  const refresh = () => { closeContextMenu(); setRevision(value => value + 1); };

  // Rating repair is independent of directory loading.
  useEffect(() => {
    let cancelled = false;
    getAdminRatingRebuildStatus().then(result => { if (!cancelled) setRatingRebuild(result); }).catch(() => {});
    return () => { cancelled = true; };
  }, [revision]);

  const recalculateRatings = async () => {
    const accepted = await notify.confirm({
      title: 'Пересчитать рейтинг всех пользователей?',
      message: 'Действие поставит полный пересчёт в очередь rating-worker. История решений и траты Minecraft не удаляются.',
      okText: 'Пересчитать', cancelText: 'Отмена',
    });
    if (!accepted) return;
    setRatingRebuildBusy(true);
    try {
      await requestAdminRatingRebuild();
      setRatingRebuild(await getAdminRatingRebuildStatus());
      notify.success('Полный пересчёт рейтинга поставлен в очередь');
    } catch (error) { handleApiError(error, notify, 'Не удалось поставить пересчёт в очередь'); }
    finally { setRatingRebuildBusy(false); }
  };

  return (
    <div className="tf-directory">
      <header className="tf-directory-header">
        <h1><UserCog size={22} aria-hidden="true" /> Пользователи</h1>
        <div className="tf-directory-actions">
          {ratingRebuild?.pending ? <span role="status" className="tf-directory-pending">Пересчёт в очереди</span> : null}
          <Button type="button" variant="outline" className="tf-directory-action" disabled={ratingRebuildBusy} onClick={recalculateRatings}><Calculator size={16} aria-hidden="true" /> Пересчитать рейтинг</Button>
          <Button type="button" className="tf-directory-action tf-directory-refresh" title="Обновить" aria-label="Обновить список"
            onClick={refresh}><RefreshCcw size={16} aria-hidden="true" /> <span className="tf-directory-refresh-label">Обновить</span></Button>
        </div>
      </header>
      <DirectoryToolbar filters={filters} stats={directory.stats} roles={directory.roles} filtersOpen={filtersOpen}
        onToggleFilters={() => setFiltersOpen(value => !value)} onFilter={changeFilter}
        onSort={field => { closeContextMenu(); setFilters(current => selectSort(current, field)); }}
        onDirection={() => { closeContextMenu(); setFilters(current => ({ ...current, sortDir: current.sortDir === 'asc' ? 'desc' : 'asc' })); }}
        onReset={() => { closeContextMenu(); setFilters(DEFAULT_FILTERS); }}
        resultLabel={directory.total !== null ? `Найдено: ${formatCount(directory.total)}` : directory.error ? 'Список недоступен' : 'Поиск…'} />
      {directory.warnings.map(warning => <div key={warning} className="tf-directory-warning" role="status">{warning}</div>)}
      {!directory.loading && !directory.error && directory.items.length === 0 ? <div className="tf-directory-empty">Пользователи не найдены</div> : null}
      <div className="tf-directory-grid" aria-label="Пользователи" aria-busy={directory.loading}>
        {directory.items.map(user => <DirectoryUserCard key={user.id} user={user} onContextMenu={openContextMenu} />)}
      </div>
      {directory.error ? <AppErrorPanel error={directory.error} title="Не удалось загрузить пользователей" compact /> : null}
      <DirectoryMore loading={directory.loading} hasMore={directory.hasMore} error={directory.error}
        count={directory.nextOffset} onLoad={directory.loadMore} />
      <ContextMenu open={contextMenu.open} x={contextMenu.x} y={contextMenu.y} onClose={closeContextMenu} ariaLabel="Действия пользователя">
        {contextMenu.user ? <>
          <ContextMenuLabel>Пользователь</ContextMenuLabel>
          <ContextMenuItem icon={UserCog} onClick={() => { const user = contextMenu.user; closeContextMenu(); navigate(`/admin/users/${user.id}`); }}>Управление пользователем</ContextMenuItem>
          <ContextMenuItem icon={ExternalLink} onClick={() => { const user = contextMenu.user; closeContextMenu(); navigate(`/users/${user.id}`); }}>Публичный профиль</ContextMenuItem>
          <ContextMenuSeparator />
          <ContextMenuItem icon={Copy} disabled={!contextMenu.user.login} onClick={() => { const user = contextMenu.user; closeContextMenu(); void copyUserValue(user.login, 'Логин'); }}>Скопировать логин</ContextMenuItem>
          <ContextMenuItem icon={Copy} disabled={!contextMenu.user.email} onClick={() => { const user = contextMenu.user; closeContextMenu(); void copyUserValue(user.email, 'Email'); }}>Скопировать email</ContextMenuItem>
          <ContextMenuItem icon={Copy} onClick={() => { const user = contextMenu.user; closeContextMenu(); void copyUserValue(user.id, 'ID'); }}>Скопировать ID</ContextMenuItem>
        </> : null}
      </ContextMenu>
    </div>
  );
}
