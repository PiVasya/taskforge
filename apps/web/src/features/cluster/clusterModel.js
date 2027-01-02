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

const computeNames = ['execution-worker', 'sql-worker', 'code-analyzer', 'image-analyzer', 'cpp-runner', 'csharp-runner', 'java-runner', 'python-runner', 'pascal-runner', 'javascript-runner', 'sql-postgres', 'sql-mysql'];

export function nodeComputeStatus(node, snapshot) {
  const active = node.compute && node.enabled && !node.draining;
  const connected = node.appliedRoles?.ready === true;
  const eligible = connected && node.appliedRoles.schedulable && node.appliedRoles.compute;
  const rows = [];
  for (const w of snapshot?.workloads || []) {
    if (w.kind !== 'Deployment' || w.namespace !== snapshot.appNamespace) continue;
    const base = w.nodeId === node.id ? w.computeBase : !w.nodeId && computeNames.find(name => w.name === name + '--' + node.id);
    if (!computeNames.includes(base)) continue;
    const pods = (snapshot.pods || []).filter(p => p.namespace === w.namespace && p.nodeName === node.id &&
      !['Failed', 'Succeeded'].includes(p.phase) && (p.workloadName ? p.workloadName === w.name : p.ownerKind === 'ReplicaSet' && p.ownerName?.startsWith(w.name + '-')));
    const configured = node.computeReplicas?.[base] ?? (w.desired > 0 ? w.desired : base === 'image-analyzer' ? 0 : ['execution-worker', 'sql-worker', 'code-analyzer', 'javascript-runner', 'sql-postgres', 'sql-mysql'].includes(base) ? 1 : 2);
    const target = active ? configured : 0;
    const ready = eligible && target > 0 ? pods.filter(p => !p.deletionTimestamp && p.ready && p.phase === 'Running').length : 0;
    const settled = !!w.current && w.desired === target && w.ready === target && ready === target && pods.length === target;
    let status = 'Применяется';
    if (!connected) status = target ? 'Нет связи' : 'Остановка не подтверждена';
    else if (!target && pods.length) status = 'Останавливается';
    else if (target && !eligible) status = 'Вычисления недоступны';
    else if (settled) status = target ? 'Готово' : 'Отключено';
    rows.push({ ...w, base, configured, target, ready, pods: pods.length, status, settled: connected && settled });
  }
  return rows;
}

export function computeSummary(node, snapshot) {
  if (!node.appliedRoles?.ready) return 'Нет связи с узлом';
  const rows = nodeComputeStatus(node, snapshot);
  if (!rows.length) return node.compute || node.appliedRoles.compute ? 'Нет данных о воркерах' : 'Вычисления отключены';
  const ready = rows.reduce((sum, w) => sum + w.ready, 0);
  const target = rows.reduce((sum, w) => sum + w.target, 0);
  if (!target) return rows.every(w => w.settled) ? 'Вычисления отключены' : 'Остановка не подтверждена';
  return 'Вычисления ' + ready + '/' + target + (rows.every(w => w.settled) ? '' : ' · есть расхождения');
}

export function etcdSummary(members = []) {
  const voters = members.filter(member => !member.learner);
  const online = voters.filter(member => member.healthy);
  const leaders = online.filter(member => member.leader);
  const required = Math.floor(voters.length / 2) + 1;
  return {
    voters: voters.length, online: online.length, required,
    leader: leaders.length === 1 ? leaders[0] : null,
    quorum: online.length >= required,
    canTransfer: voters.length > 1 && leaders.length === 1 && members.length === online.length,
  };
}

export function containerState(pod, container) {
  if (pod.deletionTimestamp) return ['Удаляется', 'muted'];
  if (container?.state === 'terminated') {
    if (container.reason === 'Completed' && !container.exitCode) return ['Завершён', 'muted'];
    return [container.reason || 'Ошибка', 'bad'];
  }
  if (pod.phase === 'Failed') return ['Ошибка пода', 'bad'];
  if (container?.state === 'running') {
    if (!container.ready) return ['Не готов', 'warn'];
    return pod.ready ? ['Работает', 'good'] : ['Под не готов', 'warn'];
  }
  if (pod.phase === 'Succeeded') return ['Завершён', 'muted'];
  const reason = container?.reason;
  return !reason || ['ContainerCreating', 'PodInitializing'].includes(reason)
    ? ['Запускается', 'warn'] : [reason, 'bad'];
}

export function historySeries(history, now, minutes) {
  const cutoff = now - minutes * 60000;
  const samples = new Map();
  for (const sample of history || []) {
    const time = Date.parse(sample.at);
    if (!Number.isFinite(time) || time < cutoff || time > now + 15000) continue;
    const cpu = number(sample.cpuPercent);
    const used = number(sample.memoryUsedBytes);
    const total = number(sample.memoryTotalBytes);
    samples.set(time, { time, cpu, used, total, memory: percent(used, total),
      steal: cpu === null ? null : cpuStealPercent(sample.cpuStealPercent) });
  }
  const points = [];
  for (const time of [...samples.keys()].sort((a, b) => a - b)) {
    const previous = points[points.length - 1];
    if (previous && time - previous.time > 45000) {
      points.push({ time: (time + previous.time) / 2, cpu: null, memory: null, steal: null });
    }
    points.push(samples.get(time));
  }
  const end = Math.max(now, points[points.length - 1]?.time ?? now);
  const start = Math.min(points[0]?.time ?? now, end - 60000);
  return { points, start, end };
}
