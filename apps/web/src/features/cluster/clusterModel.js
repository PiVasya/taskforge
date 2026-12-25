export const DASH = '\u2014';
export const number = (value) => ((typeof value === 'number' || (typeof value === 'string' && value.trim() !== '')) && Number.isFinite(Number(value))) ? Number(value) : null;

export function cpuStealPercent(value) {
  return number(value) ?? 0;
}

export function nodeShortCode(value) {
  const node = String(value || '').trim().toLowerCase();
  if (node === 'taskforge-176') return 'TF';
  if (node === 'taskforge-91') return 'TN';
  if (node === 'taskforge-244') return 'ET';
  if (node === 'fedora') return 'FD';
  const letters = node.replace(/[^a-z]/g, '').slice(0, 2).toUpperCase();
  return letters.length === 2 ? letters : 'XX';
}

export function bytes(value) {
  const n = number(value);
  if (n === null || n < 0) return DASH;
  const units = ['\u0411', '\u041a\u0411', '\u041c\u0411', '\u0413\u0411', '\u0422\u0411'];
  const i = n > 0 ? Math.max(0, Math.min(4, Math.floor(Math.log(n) / Math.log(1024)))) : 0;
  return `${new Intl.NumberFormat('ru-RU', { maximumFractionDigits: i ? 1 : 0 }).format(n / (1024 ** i))} ${units[i]}`;
}

export function dateTime(value) {
  const time = value ? new Date(value) : null;
  return time && Number.isFinite(time.getTime()) ? time.toLocaleString('ru-RU', { day: '2-digit', month: '2-digit', hour: '2-digit', minute: '2-digit', second: '2-digit' }) : DASH;
}
export function duration(value) {
  const seconds = number(value);
  if (seconds === null || seconds < 0) return DASH;
  const days = Math.floor(seconds / 86400);
  const hours = Math.floor(seconds % 86400 / 3600);
  const minutes = Math.floor(seconds % 3600 / 60);
  return `${days ? `${days} д ` : ''}${hours} ч ${minutes} мин`;
}

export function percent(used, total) {
  const u = number(used), t = number(total);
  return u !== null && u >= 0 && t !== null && t > 0 ? Math.max(0, Math.min(100, u / t * 100)) : null;
}
