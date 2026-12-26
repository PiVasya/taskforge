import React, { useLayoutEffect, useMemo, useRef, useState } from 'react';
import { ArrowDown, List, LogIn, MessageSquare, RefreshCw, Search, Send, Skull, Trophy, Users, X } from 'lucide-react';
import { useAuth } from '../../auth/AuthContext';
import { MinecraftEvent, ServerMark } from './MinecraftEvents';
import useMinecraftChat, { searchable } from './useMinecraftChat';
import './minecraftChat.css';

const filters = [
  ['all', 'Все', List],
  ['messages', 'Сообщения', MessageSquare],
  ['awards', 'Достижения', Trophy],
  ['deaths', 'Смерти', Skull],
  ['visits', 'Входы и выходы', LogIn],
];
const connection = { connecting: 'Подключение…', live: 'В эфире', offline: 'Восстанавливаем связь…' };

function Timeline({ items, loading, filtered, reset, view }) {
  const panel = useRef(null);
  const pinned = useRef(true);
  const [unread, setUnread] = useState(false);
  const [away, setAway] = useState(false);
  const lastId = items.at(-1)?.id;
  const previousView = useRef(view);

  function toBottom() {
    pinned.current = true;
    setAway(false);
    setUnread(false);
    panel.current.scrollTop = panel.current.scrollHeight;
  }

  useLayoutEffect(() => {
    if (pinned.current || previousView.current !== view) toBottom();
    else if (lastId) setUnread(true);
    previousView.current = view;
  }, [lastId, view]);

  function onScroll({ currentTarget }) {
    pinned.current = currentTarget.scrollHeight - currentTarget.scrollTop - currentTarget.clientHeight < 36;
    setAway(!pinned.current);
    if (pinned.current) setUnread(false);
  }

  return (
    <div className="mc-timeline">
      <div className="mc-scroll" ref={panel} onScroll={onScroll} tabIndex={0} role="log" aria-label="История Minecraft" aria-relevant="additions">
        {items.length ? (
          <ol>{items.map((event, i) => <MinecraftEvent key={event.id} event={event} newDay={event.day !== items[i - 1]?.day} />)}</ol>
        ) : (
          <div className="mc-empty">
            {filtered ? <Search size={28} /> : <MessageSquare size={28} />}
            <strong>{loading ? 'Загружаем чат…' : filtered ? 'Ничего не найдено' : 'Здесь пока тихо'}</strong>
            {filtered && !loading && <button type="button" onClick={reset}>Показать всё</button>}
          </div>
        )}
      </div>
      {away && (
        <button type="button" className="mc-latest" onClick={toBottom} aria-label="К последним сообщениям">
          <ArrowDown size={16} />{unread && 'Новые события'}
        </button>
      )}
    </div>
  );
}

function Chat() {
  const { events, status, online, loading, error, sendError, sending, refresh, send } = useMinecraftChat();
  const [filter, setFilter] = useState('all');
  const [query, setQuery] = useState('');
  const [text, setText] = useState('');
  const [sent, setSent] = useState(0);
  const input = useRef(null);
  const search = searchable(query.trim());
  const filtered = filter !== 'all' || Boolean(search);
  const items = useMemo(() => events.filter(event =>
    (filter === 'all' || event.kind === filter) && event.search.includes(search)
  ), [events, filter, search]);

  function reset() {
    setQuery('');
    setFilter('all');
  }

  async function submit(event) {
    event.preventDefault();
    if (!(await send(text))) return;
    setText(current => current === text ? '' : current);
    reset();
    setSent(current => current + 1);
    input.current?.focus({ preventScroll: true });
  }

  return (
    <section className="mc-chat" aria-label="Чат Minecraft">
      <header className="mc-header">
        <ServerMark />
        <div className="mc-heading">
          <h1>Чат Minecraft</h1>
          <div className="mc-summary">
            <span className={'mc-connection mc-' + status} role="status">{connection[status]}</span>
            <span><Users size={13} />Онлайн <b>{online ?? '—'}</b></span>
          </div>
        </div>
        <button className="mc-refresh" type="button" aria-label="Обновить чат" title="Обновить чат" disabled={loading} onClick={() => refresh()}>
          <RefreshCw size={17} className={loading ? 'animate-spin' : ''} />
        </button>
      </header>
      <div className="mc-board">
        <div className="mc-tools">
          <div className="mc-filters" role="group" aria-label="Тип событий">
            {filters.map(([id, label, Icon]) => (
              <button type="button" key={id} aria-label={label} title={label} aria-pressed={filter === id} onClick={() => setFilter(id)}>
                <Icon size={15} /><span>{label}</span>
              </button>
            ))}
          </div>
          <div className="mc-search">
            <Search size={16} />
            <input aria-label="Поиск по истории чата" value={query} onChange={e => setQuery(e.target.value)}
              placeholder="Поиск по чату" onKeyDown={e => { if (e.key === 'Escape') setQuery(''); }} />
            {query && <button type="button" aria-label="Очистить поиск" onClick={() => setQuery('')}><X size={15} /></button>}
          </div>
        </div>
        {error && <div role="alert" className="mc-error">{error}<button type="button" onClick={() => refresh()}>Повторить</button></div>}
        <Timeline view={JSON.stringify([filter, search, sent])} items={items} loading={loading} filtered={filtered} reset={reset} />
        {sendError && <div role="alert" className="mc-error">{sendError}</div>}
        <form className="mc-compose" onSubmit={submit}>
          <div className="mc-editor">
            <input type="text" autoComplete="off" ref={input} value={text} maxLength={2000}
              onChange={event => setText(event.target.value)} aria-label="Сообщение в Minecraft" placeholder="Написать в Minecraft…"
              onKeyDown={event => { if (event.key === 'Enter' && event.nativeEvent.isComposing) event.preventDefault(); }} />
            {text.length >= 1800 && <span>{text.length} / 2000</span>}
          </div>
          <button type="submit" className="mc-send" disabled={sending || !text.trim()} aria-label="Отправить сообщение">
            <Send size={17} /><span>{sending ? 'Отправляем…' : 'Отправить'}</span>
          </button>
        </form>
      </div>
    </section>
  );
}

export default function MinecraftChatPage() {
  const { user, isAuthenticated } = useAuth();
  return isAuthenticated ? <Chat key={user?.id} /> : null;
}
