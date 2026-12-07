export const BATCH_SIZE = 50;

export const DEFAULT_FILTERS = Object.freeze({
  query: '', role: '', accountType: '', status: 'active', linkedOnly: false,
  sortBy: 'createdAt', sortDir: 'desc',
});

export const SORT_OPTIONS = [
  { value: 'createdAt', label: 'Регистрация', direction: 'desc' },
  { value: 'lastLoginAt', label: 'Последний вход', direction: 'desc' },
  { value: 'fullName', label: 'Имя и фамилия', direction: 'asc' },
  { value: 'login', label: 'Логин', direction: 'asc' },
  { value: 'email', label: 'Email', direction: 'asc' },
  { value: 'role', label: 'Роль', direction: 'asc' },
  { value: 'accountType', label: 'Тип аккаунта', direction: 'asc' },
  { value: 'minecraftNick', label: 'Minecraft nick', direction: 'asc' },
  { value: 'telegramUsername', label: 'Telegram username', direction: 'asc' },
  { value: 'minecraftLinkedAt', label: 'Привязка Minecraft', direction: 'desc' },
  { value: 'telegramLinkedAt', label: 'Привязка Telegram', direction: 'desc' },
  { value: 'totalSolved', label: 'Решено заданий', direction: 'desc' },
  { value: 'rating', label: 'Рейтинг', direction: 'desc' },
  { value: 'linked', label: 'Наличие привязок', direction: 'desc' },
  { value: 'blocked', label: 'Блокировка', direction: 'desc' },
];

export const STATUS_OPTIONS = [
  { value: '', label: 'Все', stat: 'total' },
  { value: 'active', label: 'Активные', stat: 'active' },
  { value: 'blocked', label: 'Заблокированные', stat: 'blocked' },
  { value: 'merged', label: 'Объединённые' },
  { value: 'deleted', label: 'Удалённые' },
];

export function directoryRequest(filters, offset = 0) {
  return { ...filters, query: filters.query.trim(), status: filters.status || 'all',
    skip: offset, take: BATCH_SIZE };
}

export function selectSort(filters, field) {
  if (filters.sortBy === field) return filters;
  const option = SORT_OPTIONS.find(item => item.value === field);
  return option ? { ...filters, sortBy: field, sortDir: option.direction } : filters;
}

export function activeFilters(filters) {
  return [
    filters.role && { key: 'role', label: filters.role, clear: '' },
    filters.accountType && { key: 'accountType', label: filters.accountType === 'ai' ? 'AI' : 'Человек', clear: '' },
    filters.linkedOnly && { key: 'linkedOnly', label: 'С привязками', clear: false },
  ].filter(Boolean);
}

export function accountStatus(user) {
  if (user.blocked) return { label: 'Заблокирован', tone: 'blocked' };
  if (user.accountStatus === 'merged') return { label: 'Объединён', tone: 'muted' };
  if (user.accountStatus === 'deleted') return { label: 'Удалён', tone: 'muted' };
  return { label: 'Активен', tone: 'active' };
}

export function displayName(user) {
  return user.fullName || user.displayName || user.login || user.email || user.id || 'Без имени';
}

export const formatCount = value => value == null ? '—' : Number(value).toLocaleString('ru-RU');

const dateFormatter = new Intl.DateTimeFormat('ru-RU', { day: '2-digit', month: '2-digit', year: 'numeric' });
const timeFormatter = new Intl.DateTimeFormat('ru-RU', { hour: '2-digit', minute: '2-digit' });
export function formatDate(value) {
  if (!value) return '—';
  const date = new Date(value);
  if (!Number.isFinite(date.getTime())) return '—';
  return `${dateFormatter.format(date)} · ${timeFormatter.format(date)}`;
}

export const emptyDirectory = () => ({
  items: [], total: null, nextOffset: 0, stats: null, roles: null, warnings: [],
  loading: true, error: null, hasMore: false,
});

// One cancellable directory generation. Offsets refer to server rows, not
// client-side deduplicated IDs. The server owns every filter and ordering.
export function createDirectorySession({ filters, fetchPage, publish, onError = error => error }) {
  const controller = new AbortController();
  let snapshot = emptyDirectory();
  let inFlight = false;
  const seen = new Set();
  const update = changes => {
    if (controller.signal.aborted) return;
    snapshot = { ...snapshot, ...changes };
    publish(snapshot);
  };
  async function next() {
    if (controller.signal.aborted || inFlight || (snapshot.total !== null && !snapshot.hasMore)) return;
    inFlight = true;
    update({ loading: true, error: null });
    const offset = snapshot.nextOffset;
    try {
      const result = await fetchPage(directoryRequest(filters, offset), { signal: controller.signal });
      if (controller.signal.aborted) return;
      if (!Array.isArray(result?.items) || !Number.isInteger(result?.total) || result.total < 0 ||
          result.items.length > BATCH_SIZE || result.items.some(item => !item?.id) ||
          (result.skip != null && result.skip !== offset)) {
        throw new Error('Некорректный ответ списка пользователей');
      }
      const items = snapshot.items.slice();
      for (const item of result.items) {
        if (!seen.has(item.id)) { seen.add(item.id); items.push(item); }
      }
      const nextOffset = offset + result.items.length;
      update({ items, nextOffset, total: result.total, stats: result.stats || null,
        roles: Array.isArray(result.roles) ? result.roles : snapshot.roles,
        warnings: Array.isArray(result.warnings) ? result.warnings : [],
        hasMore: result.items.length > 0 && nextOffset < result.total });
    } catch (error) {
      if (!controller.signal.aborted) update({ error: onError(error) });
    } finally {
      inFlight = false;
      update({ loading: false });
    }
  }
  return { next, cancel: () => controller.abort() };
}
