import React, { useMemo, useState } from 'react';
import { Activity, Cpu, MemoryStick } from 'lucide-react';
import { CartesianGrid, Line, LineChart, ResponsiveContainer, Tooltip, XAxis, YAxis } from 'recharts';
import { bytes } from './clusterModel';
import { Tag } from './ClusterShared';

const timeLabel = value => new Date(value).toLocaleTimeString('ru-RU', { hour: '2-digit', minute: '2-digit' });
const finite = value => value !== null && value !== undefined && Number.isFinite(Number(value)) ? Number(value) : null;

function Chart({ node, field, title, icon: Icon, color, now, minutes }) {
  const points = useMemo(() => (Array.isArray(node.history) ? node.history : []).flatMap(sample => {
    const time = Date.parse(sample.at || '');
    const cpu = finite(sample.cpuPercent);
    const used = finite(sample.memoryUsedBytes);
    const total = finite(sample.memoryTotalBytes);
    const steal = finite(sample.cpuStealPercent);
    const value = field === 'cpu' ? cpu : used !== null && total > 0 ? used / total * 100 : null;
    return Number.isFinite(time) && time >= now - minutes * 60_000 && time <= now + 15_000 && value !== null
      ? [{ time, value, steal, used, total }]
      : [];
  }), [node.history, field, now, minutes]);
  const latest = points[points.length - 1];
  const currentLabel = !latest ? '—' : field === 'cpu'
    ? `${latest.value.toFixed(1)}% · steal ${latest.steal === null ? '—' : `${latest.steal.toFixed(2)}%`}`
    : `${bytes(latest.used)} / ${bytes(latest.total)}`;

  return <div className="tf-cluster-resource-chart">
    <div className="tf-cluster-chart-label"><span><Icon size={14} />{title}</span><strong>{currentLabel}</strong></div>
    {points.length ? <div className="tf-cluster-chart" role="img" aria-label={`${title} сервера ${node.id} за ${minutes} минут`}>
      <ResponsiveContainer width="100%" height="100%">
        <LineChart data={points} margin={{ top: 8, right: 8, left: -20, bottom: 2 }} accessibilityLayer>
          <CartesianGrid stroke="var(--cl-grid)" strokeDasharray="3 3" vertical={false} />
          <XAxis dataKey="time" type="number" domain={[now - minutes * 60_000, now]} tickFormatter={timeLabel} tick={{ fontSize: 9, fill: 'var(--cl-muted)' }} minTickGap={55} allowDataOverflow />
          <YAxis domain={[0, 100]} unit="%" tick={{ fontSize: 9, fill: 'var(--cl-muted)' }} width={42} />
          <Tooltip labelFormatter={timeLabel} formatter={(value, name) => [`${Number(value).toFixed(name === 'CPU steal' ? 2 : 1)}%`, name]} contentStyle={{ background: 'var(--cl-surface)', borderColor: 'var(--cl-line)', fontSize: 11, borderRadius: 6 }} />
          <Line type="linear" dataKey="value" name={title} stroke={color} strokeWidth={2} dot={points.length === 1} connectNulls={false} isAnimationActive={false} />
          {field === 'cpu' && <Line type="linear" dataKey="steal" name="CPU steal" stroke="var(--cl-warn)" strokeWidth={1.5} strokeDasharray="4 3" dot={false} connectNulls={false} isAnimationActive={false} />}
        </LineChart>
      </ResponsiveContainer>
    </div> : <div className="tf-cluster-chart-empty">{node.metricsError || 'Собираем первые измерения…'}</div>}
  </div>;
}

export default function ClusterResourceCharts({ nodes, now = Date.now() }) {
  const [minutes, setMinutes] = useState(15);
  return <section className="tf-cluster-panel" aria-label="Графики нагрузки серверов">
    <div className="tf-cluster-panel-head"><div className="tf-cluster-heading"><Activity size={18} /><h2>CPU и оперативная память</h2></div><div className="tf-cluster-header-actions">{[15, 60].map(value => <button key={value} type="button" className="tf-cluster-button" aria-pressed={value === minutes} onClick={() => setMinutes(value)}>{value} мин</button>)}</div></div>
    <p className="tf-cluster-metrics-note">Наблюдатель хранит до часа истории. После перезапуска observability-api график начнёт накапливать точки заново.</p>
    {nodes.map(node => <article className="tf-cluster-resource-node" key={node.id}>
      <header><h3>{node.id}</h3><Tag tone={node.hostMetricsAt || node.metricsAt ? 'good' : 'warn'}>{node.metricsAt && !node.metricsError ? 'Метрики узла' : node.hostMetricsAt ? 'Host metrics' : 'Нет свежей метрики'}</Tag><span>{node.hostMetricsAt || node.metricsAt ? new Date(node.hostMetricsAt || node.metricsAt).toLocaleTimeString('ru-RU') : '—'}</span></header>
      <div className="tf-cluster-resource-grid"><Chart node={node} field="cpu" title="CPU" icon={Cpu} color="var(--cl-accent)" now={now} minutes={minutes} /><Chart node={node} field="memory" title="Оперативная память" icon={MemoryStick} color="var(--cl-good)" now={now} minutes={minutes} /></div>
      <footer><span>{node.cpuCapacity || '—'} vCPU</span><span>RAM: {node.memoryTotalBytes ? bytes(node.memoryTotalBytes) : node.memoryCapacity || '—'}</span></footer>
    </article>)}
  </section>;
}
