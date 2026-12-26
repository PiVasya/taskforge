import { useState, useRef, useCallback, useEffect } from 'react';
import { getApiErrorMessage } from '../../api/http';
import { getMinecraftChatMessages, getMinecraftChatMeta, sendMinecraftChatMessage } from '../../api/minecraftChat';
import { subscribeMinecraftChat } from '../../realtime/minecraftChatHub';

const categories = {
  MinecraftAdvancement: 'awards',
  MinecraftDeath: 'deaths',
  MinecraftJoin: 'visits',
  MinecraftQuit: 'visits',
};

export function searchable(value) {
  return value.toLowerCase().replace(/[ѣё]/g, 'е').replace(/і/g, 'и').replace(/ъ(?!\p{L})/gu, '');
}

function normalize(row) {
  if (!row) return null;
  const id = row.id ?? row.Id;
  const utc = row.createdAtUtc ?? row.CreatedAtUtc;
  const at = Date.parse(utc);
  const source = row.source ?? row.Source;
  const body = row.message ?? row.Message ?? '';
  const author = row.authorName || row.AuthorName || row.minecraftNick || row.MinecraftNick || 'Игрок';
  if (!id || !Number.isFinite(at) || !body) return null;
  const kind = categories[source] || 'messages';
  if (kind === 'awards' && /recipes\/|\/root\b/i.test(body)) return null;
  const award = row.advancement ?? row.Advancement;
  const search = searchable([author, body, award?.title, award?.description].join(' '));
  const avatarUrl = row.avatarUrl ?? row.AvatarUrl ?? row.profilePictureUrl ?? row.ProfilePictureUrl ?? null;
  return { id, utc, at, day: new Date(at).toDateString(), source, body, author, kind, award, avatarUrl, search };
}

function merge(existing, incoming) {
  const events = new Map(existing.map(event => [event.id, event]));
  for (const row of incoming) {
    const event = normalize(row);
    if (event && !events.has(event.id)) events.set(event.id, event);
  }
  if (events.size === existing.length) return existing;
  return Array.from(events.values()).sort((a, b) => a.at - b.at || a.id.localeCompare(b.id)).slice(-400);
}

export default function useMinecraftChat() {
  const [events, setEvents] = useState([]);
  const [status, setStatus] = useState('connecting');
  const [online, setOnline] = useState(null);
  const [loading, setLoading] = useState(true);
  const [sending, setSending] = useState(false);
  const [error, setError] = useState('');
  const [sendError, setSendError] = useState('');
  const pending = useRef(false);
  const generation = useRef(null);

  const refresh = useCallback((silent = false) => {
    const key = Symbol();
    generation.current = key;
    if (!silent) setLoading(true);
    getMinecraftChatMeta().then(meta => {
      if (key === generation.current) setOnline(meta?.available ? meta.onlinePlayers : null);
    }).catch(() => {
      if (key === generation.current) setOnline(null);
    });
    getMinecraftChatMessages(200).then(rows => {
      if (key !== generation.current) return;
      setEvents(previous => merge(previous, rows));
      setError('');
    }).catch(err => {
      if (key === generation.current) setError(getApiErrorMessage(err, 'Не удалось получить историю чата'));
    }).finally(() => {
      if (key === generation.current) setLoading(false);
    });
  }, []);

  useEffect(() => {
    let live = false;
    let synced = false;
    let timer;
    function schedule() {
      clearTimeout(timer);
      if (!document.hidden) timer = setTimeout(sync, live ? 45000 : 10000);
    }
    function sync() {
      if (!document.hidden) {
        synced = true;
        refresh(true);
      }
      schedule();
    }
    const unsubscribe = subscribeMinecraftChat({
      onMessage: row => setEvents(previous => merge(previous, [row])),
      onSync: sync,
      onStatus: next => {
        live = next === 'live';
        setStatus(next);
        if (!live && !synced) sync();
        else schedule();
      },
    });
    // History stays available if the initial websocket handshake stalls.
    const fallback = setTimeout(() => { if (!synced) sync(); }, 900);
    document.addEventListener('visibilitychange', sync);
    return () => {
      generation.current = null;
      clearTimeout(fallback);
      clearTimeout(timer);
      document.removeEventListener('visibilitychange', sync);
      unsubscribe();
    };
  }, [refresh]);

  async function send(text) {
    if (pending.current || !text.trim()) return false;
    pending.current = true;
    setSending(true);
    setSendError('');
    try {
      const row = await sendMinecraftChatMessage(text.trim());
      setEvents(previous => merge(previous, [row]));
      return true;
    } catch (err) {
      setSendError(getApiErrorMessage(err, 'Не удалось отправить сообщение'));
      return false;
    } finally {
      pending.current = false;
      setSending(false);
    }
  }

  return { events, status, online, loading, sending, error, sendError, refresh, send };
}
