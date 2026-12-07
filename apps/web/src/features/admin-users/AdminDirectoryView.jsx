import React, { useEffect, useId, useRef } from 'react';
import { Link } from 'react-router-dom';
import { Card } from '../../components/ui';
import { ArrowDown, ArrowUp, ChevronDown, ChevronRight, RefreshCcw, Search, SlidersHorizontal, X } from 'lucide-react';
import { SORT_OPTIONS, STATUS_OPTIONS, activeFilters, accountStatus, displayName, formatCount, formatDate } from './directoryModel.mjs';
import './admin-directory.css';

export function DirectoryToolbar({ filters, stats, roles, filtersOpen, onToggleFilters, onFilter, onSort, onDirection, onReset, resultLabel }) {
  const filterId = useId();
  const chips = activeFilters(filters);
  const DirectionIcon = filters.sortDir === 'asc' ? ArrowUp : ArrowDown;
  const directionLabel = filters.sortDir === 'asc' ? 'По возрастанию' : 'По убыванию';
  return (
    <Card className="tf-directory-toolbar">
      <div className="tf-directory-toolbar-heading">
        <nav className="tf-directory-statuses" aria-label="Состояние аккаунтов">
          {STATUS_OPTIONS.map(({ value, label, stat }) => (
            <button key={value} type="button" className="tf-directory-tab" aria-pressed={filters.status === value}
              onClick={() => onFilter('status', value)}>
              {label}{stat ? <span className="tf-directory-count" title="Количество по всей базе">{formatCount(stats?.[stat])}</span> : null}
            </button>
          ))}
        </nav>
        <span className="tf-directory-results" aria-live="polite">{resultLabel}</span>
      </div>
      <div className="tf-directory-tools">
        <div className="tf-directory-search">
          <Search size={17} aria-hidden="true" />
          <input type="search" aria-label="Поиск пользователей" value={filters.query} maxLength={256}
            placeholder="Имя, логин, email, ник или UUID" onChange={event => onFilter('query', event.target.value)} />
          {filters.query ? <button className="tf-directory-icon" type="button" aria-label="Очистить поиск"
            onClick={() => onFilter('query', '')}><X size={15} /></button> : null}
        </div>
        <button type="button" className="tf-directory-control" aria-expanded={filtersOpen} aria-controls={filterId}
          onClick={onToggleFilters}>
          <SlidersHorizontal size={16} aria-hidden="true" /> Фильтры
          {chips.length ? <span className="tf-directory-count">{chips.length}</span> : null}
          <ChevronDown size={14} aria-hidden="true" />
        </button>
        <div className="tf-directory-sort">
          <select aria-label="Сортировка пользователей" value={filters.sortBy} onChange={event => onSort(event.target.value)}>
            {SORT_OPTIONS.map(option => <option value={option.value} key={option.value}>{option.label}</option>)}
          </select>
          <button type="button" className="tf-directory-icon" title={directionLabel} aria-label={`${directionLabel}, изменить порядок`}
            onClick={onDirection}><DirectionIcon size={16} /></button>
        </div>
      </div>
      <div id={filterId} hidden={!filtersOpen} className="tf-directory-filters">
        <label>Роль<select value={filters.role} onChange={event => onFilter('role', event.target.value)}>
          <option value="">Все роли</option>{roles.map(role => <option key={role} value={role}>{role}</option>)}
        </select></label>
        <label>Тип аккаунта<select value={filters.accountType} onChange={event => onFilter('accountType', event.target.value)}>
          <option value="">Все типы</option><option value="human">Человек</option>
          <option value="ai">AI ({formatCount(stats?.ai)})</option>
        </select></label>
        <label className="tf-directory-check"><input type="checkbox" checked={filters.linkedOnly}
          onChange={event => onFilter('linkedOnly', event.target.checked)} /> С привязками ({formatCount(stats?.linked)})</label>
        <button className="tf-directory-text-button" type="button" onClick={onReset}>Сбросить</button>
      </div>
      {!filtersOpen && chips.length > 0 ? <div className="tf-directory-chips" aria-label="Применённые фильтры">
        {chips.map(chip => <button key={chip.key} type="button" className="tf-directory-chip"
          aria-label={`Убрать фильтр: ${chip.label}`} onClick={() => onFilter(chip.key, chip.clear)}>{chip.label}<X size={13} /></button>)}
      </div> : null}
    </Card>
  );
}

function DateValue({ value, label }) {
  const valid = value && Number.isFinite(new Date(value).getTime());
  return <div className="tf-directory-date"><dt>{label}</dt><dd>
    {valid ? <time dateTime={new Date(value).toISOString()}>{formatDate(value)}</time> : '—'}
  </dd></div>;
}

export const DirectoryUserCard = React.memo(function DirectoryUserCard({ user, onContextMenu }) {
  const state = accountStatus(user);
  const name = displayName(user);
  const details = [user.login, user.email && user.email !== user.login ? user.email : null].filter(Boolean).join(' · ');
  return (
    <Link className="tf-directory-user" to={`/admin/users/${user.id}`}
      aria-label={`Открыть профиль: ${name}${user.login ? ` (${user.login})` : ''}`}
      onContextMenuCapture={event => onContextMenu(event, user)}>
      <div className="tf-directory-user-top">
        <div className="tf-directory-identity">
          <div className="tf-directory-user-link" title={name}>
            <span>{name}</span><ChevronRight size={17} aria-hidden="true" />
          </div>
          {details ? <div className="tf-directory-login" title={details}>{details}</div> : null}
          {user.id && name !== user.id ? <code className="tf-directory-uuid" title={user.id}>{user.id}</code> : null}
        </div>
        <div className="tf-directory-tags">
          <span className={`tf-directory-user-status is-${state.tone}`}><span aria-hidden="true" />{state.label}</span>
          <span className="tf-directory-role">{user.role || 'User'}</span>
          {user.accountType === 'ai' || user.isAi ? <span className="tf-directory-role">AI</span> : null}
        </div>
      </div>
      <div className="tf-directory-details">
        <dl className="tf-directory-metrics">
          <div><dt>Рейтинг</dt><dd>{formatCount(user.score)}</dd></div>
          <div><dt>Решено</dt><dd>{formatCount(user.solvedCount)}</dd></div>
        </dl>
        <dl className="tf-directory-dates">
          <DateValue label="Регистрация" value={user.createdAt} />
          <DateValue label="Последний вход" value={user.lastLoginAt} />
        </dl>
      </div>
    </Link>
  );
});

export function DirectoryMore({ loading, hasMore, error, count, onLoad }) {
  const sentinel = useRef(null);
  useEffect(() => {
    if (!hasMore || loading || error || !sentinel.current || typeof IntersectionObserver === 'undefined') return undefined;
    const observer = new IntersectionObserver(entries => {
      if (entries.some(entry => entry.isIntersecting)) onLoad();
    }, { rootMargin: '160px 0px' });
    observer.observe(sentinel.current);
    return () => observer.disconnect();
  }, [hasMore, loading, error, count, onLoad]);
  if (!hasMore && !loading && !error) return null;
  return <div ref={sentinel} className="tf-directory-more" aria-live="polite">
    {loading ? <span role="status" className="tf-directory-loading"><RefreshCcw size={15} aria-hidden="true" /> Загрузка…</span>
      : <button className="tf-directory-text-button" type="button" onClick={onLoad}>{error ? 'Повторить' : 'Загрузить ещё'}</button>}
  </div>;
}
