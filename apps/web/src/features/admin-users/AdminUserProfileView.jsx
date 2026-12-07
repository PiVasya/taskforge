import React from 'react';
import { Link } from 'react-router-dom';
import { ArrowLeft, Bot, ChevronDown, ExternalLink, History, Link2, RefreshCcw, Save, Shield, UserCog, UserRound } from 'lucide-react';
import { Badge, Button, Card, Field, Input, Select, Textarea } from '../../components/ui';
import AppErrorPanel from '../../components/AppErrorPanel';
import { extractApiErrorMessages } from '../../utils/handleApiError';
import { accountStatus, displayName, formatCount, formatDate } from './directoryModel.mjs';
import { PROFILE_SECTIONS } from './profileModel.mjs';

const baseRoles = ['User', 'Editor', 'Admin', 'SuperAdmin'];
const sectionIcons = { profile: UserRound, access: Shield, integrations: Link2, activity: History, management: UserCog };

export function ProfilePanel({ title, icon: Icon, action, children, className = '' }) {
  return <Card className={`tf-profile-panel ${className}`}>
    <div className="tf-profile-panel-head"><h2>{Icon ? <Icon size={18} aria-hidden="true" /> : null}{title}</h2>{action}</div>
    {children}
  </Card>;
}

export function QueryContent({ query, children, label = 'Не удалось загрузить данные' }) {
  if (query.isError) return <div className="tf-profile-query-error">
    <AppErrorPanel error={extractApiErrorMessages(query.error, label)} title={label} compact />
    <Button type="button" variant="outline" onClick={() => query.refetch().catch(() => {})}><RefreshCcw size={15} /> Повторить</Button>
  </div>;
  if (query.isPending || query.data == null) return <div className="tf-profile-query-error"><p className="tf-profile-muted" role="status">Загрузка…</p>
    {query.fetchStatus === 'idle' ? <Button type="button" variant="outline" onClick={() => query.refetch().catch(() => {})}>Повторить</Button> : null}</div>;
  return children(query.data);
}

export function ProfileHeader({ user, userId, rating, section, onSection, onRefresh, onSave, canSave, saving, dirty, busy }) {
  const state = user ? accountStatus(user) : null;
  const score = rating?.ready ? formatCount(rating.score) : '—';
  const solved = rating?.ready ? formatCount(rating.solvedCount) : '—';
  const attempts = rating?.ready ? formatCount(rating.totalAttempts) : '—';
  return <>
    <header className="tf-profile-header">
      <Link to="/admin/users" className="tf-profile-back"><ArrowLeft size={16} aria-hidden="true" /> Пользователи</Link>
      <div className="tf-profile-heading">
        <div className="tf-profile-identity">
          <h1><UserCog size={23} aria-hidden="true" /> {user ? displayName(user) : 'Пользователь'}</h1>
          {user ? <div className="tf-profile-identity-meta">
            {user.login ? <span>{user.login}</span> : null}
            <Badge intent={state.tone === 'active' ? 'success' : state.tone === 'blocked' || user.accountStatus === 'deleted' ? 'danger' : 'outline'}>{state.label}</Badge>
            <Badge intent="outline">{user.role || 'User'}</Badge>
            {user.accountType === 'ai' || user.isAi ? <Badge intent="outline"><Bot size={13} aria-hidden="true" /> AI</Badge> : null}
          </div> : null}
          <code className="tf-profile-id">{userId}</code>
        </div>
        <div className="tf-profile-actions">
          {dirty ? <span className="tf-profile-unsaved" role="status">Не сохранено</span> : null}
          {user ? <Link className="btn-outline tf-profile-button" to={`/users/${userId}`}><ExternalLink size={16} aria-hidden="true" /> Публичный профиль</Link> : null}
          <Button type="button" variant="outline" disabled={busy} onClick={onRefresh} title="Обновить" aria-label="Обновить профиль" className="tf-profile-icon-button"><RefreshCcw size={17} aria-hidden="true" /></Button>
          <Button type="button" onClick={onSave} disabled={!canSave} title="Сохранить (Ctrl+S)"><Save size={16} aria-hidden="true" /> {saving ? 'Сохранение…' : 'Сохранить'}</Button>
        </div>
      </div>
    </header>
    {user ? <>
      <Card className="tf-profile-overview">
        <dl className="tf-profile-summary">
          <div><dt>Рейтинг</dt><dd className="tf-profile-rating">{score}</dd></div>
          <div><dt>Решено</dt><dd>{solved}</dd></div>
          <div><dt>Попыток</dt><dd>{attempts}</dd></div>
          <div className="tf-profile-summary-date"><dt>Регистрация</dt><dd>{formatDate(user.createdAt)}</dd></div>
          <div className="tf-profile-summary-date"><dt>Последний вход</dt><dd>{formatDate(user.lastLoginAt)}</dd></div>
        </dl>
      </Card>
      <nav className="tf-profile-tabs" aria-label="Разделы профиля">
        {PROFILE_SECTIONS.map(({ key, label }) => {
          const Icon = sectionIcons[key];
          return <Button key={key} type="button" variant={section === key ? 'primary' : 'outline'} aria-pressed={section === key}
            onClick={() => onSection(key)}><Icon size={16} aria-hidden="true" /> {label}</Button>;
        })}
      </nav>
    </> : null}
  </>;
}

export function ProfileDisclosure({ title, children, className = '' }) {
  return <details className={`tf-profile-disclosure ${className}`}>
    <summary>{title}<ChevronDown size={16} aria-hidden="true" /></summary>
    <div className="tf-profile-disclosure-body">{children}</div>
  </details>;
}

export function ProfileForm({ form, user, rolesQuery, canEdit, onChange }) {
  const roles = Array.isArray(rolesQuery.data) ? rolesQuery.data : [];
  const findRole = name => roles.find(item => String(item.code || item.Code || '').toLowerCase() === String(name || '').toLowerCase());
  const canChangeBaseRole = !!findRole(user.role)?.canUseAsPrimary && !rolesQuery.isError && !rolesQuery.isFetching;
  const roleOptions = baseRoles.includes(form.role) ? baseRoles : [...baseRoles, form.role];
  const edit = key => event => onChange({ [key]: event.target.value });
  return <ProfilePanel title="Данные аккаунта" icon={UserRound}>
    <div className="tf-profile-fields">
      <Field label="Имя"><Input disabled={!canEdit} value={form.firstName} onChange={edit('firstName')} /></Field>
      <Field label="Фамилия"><Input disabled={!canEdit} value={form.lastName} onChange={edit('lastName')} /></Field>
      <Field label="Логин"><Input disabled={!canEdit} value={form.login} onChange={edit('login')} /></Field>
      <Field label="Email"><Input disabled={!canEdit} value={form.email} onChange={edit('email')} /></Field>
      <Field label="Телефон"><Input disabled={!canEdit} value={form.phoneNumber} onChange={edit('phoneNumber')} /></Field>
      <Field label="Базовая роль"><Select disabled={!canEdit || !canChangeBaseRole} value={form.role} onChange={edit('role')}>
        {roleOptions.map(role => <option key={role} value={role} disabled={role !== user.role && !findRole(role)?.canUseAsPrimary}>{role}</option>)}
      </Select></Field>
      <Field label="Тип аккаунта"><Select disabled={!canEdit} value={form.accountType} onChange={edit('accountType')}><option value="human">Человек</option><option value="ai">AI</option></Select></Field>
    </div>
    {rolesQuery.isError ? <QueryContent query={rolesQuery} label="Роли недоступны">{() => null}</QueryContent> : null}
    <ProfileDisclosure title="Аватар и описание">
      <div className="tf-profile-form-stack">
        <Field label="Аватар / URL картинки"><Input disabled={!canEdit} value={form.profilePictureUrl} onChange={edit('profilePictureUrl')} /></Field>
        <Field label="Описание профиля"><Textarea disabled={!canEdit} rows={3} maxLength={4000} value={form.bio} onChange={edit('bio')} /></Field>
      </div>
    </ProfileDisclosure>
  </ProfilePanel>;
}
