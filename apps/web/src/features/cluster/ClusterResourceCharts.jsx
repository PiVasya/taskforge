import React, { useMemo, useState } from 'react';
import { Activity, Cpu, MemoryStick } from 'lucide-react';
import { CartesianGrid, Line, LineChart, ResponsiveContainer, Tooltip, XAxis, YAxis } from 'recharts';
import { Link } from 'react-router-dom';
import { bytes, historySeries, nodeShortCode } from './clusterModel';
import { Tag } from './ClusterShared';

const clock = (value, seconds = true) => new Date(value).toLocaleTimeString('ru-RU', {
  hour: '2-digit', minute: '2-digit', ...(seconds ? { second: '2-digit' } : {}),
});

function Chart({ node, field, title, icon: Icon, color, series }) {
  const { points, start, end } = series;
  const samples = points.filter(point => point[field] !== null);
  const latest = points[points.length - 1];
  const currentLabel = latest?.[field] == null ? '—' : field === 'cpu'
    ? `${latest.cpu.toFixed(1)}% · steal ${latest.steal.toFixed(2)}%`
    : `${bytes(latest.used)} / ${bytes(latest.total)}`;
  const timeLabel = value => clock(value, end - start < 300000);

  return <div className="tf-cluster-resource-chart">
    <div className="tf-cluster-chart-label"><span><Icon size={14} />{title}</span><strong>{currentLabel}</strong></div>
    {samples.length ? <div className="tf-cluster-chart" role="img" aria-label={`${title} сервера ${node.id} с ${clock(start)} до ${clock(end)}`}>
      <ResponsiveContainer width="100%" height="100%">
        <LineChart data={points} margin={{ top: 8, right: 16, left: 0, bottom: 2 }}>
          <CartesianGrid stroke="var(--cl-grid)" strokeDasharray="3 3" vertical={false} />
          <XAxis dataKey="time" type="number" domain={[start, end]} tickFormatter={timeLabel} tick={{ fontSize: 9, fill: 'var(--cl-muted)' }} minTickGap={20} tickLine={false} allowDataOverflow />
          <YAxis domain={[0, 100]} unit="%" tick={{ fontSize: 9, fill: 'var(--cl-muted)' }} width={38} ticks={[0, 25, 50, 75, 100]} tickLine={false} axisLine={false} />
          <Tooltip trigger="hover" labelFormatter={value => clock(value)} formatter={(value, name) => [`${Number(value).toFixed(name === 'CPU steal' ? 2 : 1)}%`, name]} contentStyle={{ background: 'var(--cl-surface)', borderColor: 'var(--cl-line)', fontSize: 11, borderRadius: 6 }} />
          <Line type="linear" dataKey={field} name={title} stroke={color} strokeWidth={2} dot={samples.length === 1 ? { r: 3 } : false} connectNulls={false} isAnimationActive={false} />
          {field === 'cpu' && <Line type="linear" dataKey="steal" name="CPU steal" stroke="var(--cl-warn)" strokeWidth={1.5} strokeDasharray="4 3" dot={samples.length === 1 ? { r: 2 } : false} connectNulls={false} isAnimationActive={false} />}
        </LineChart>
      </ResponsiveContainer>
    </div> : <div className="tf-cluster-chart-empty">{node.metricsError || 'Собираем первые измерения…'}</div>}
  </div>;
}

function NodeCharts({ node, now, minutes }) {
  const series = useMemo(() => historySeries(node.history, now, minutes), [node.history, now, minutes]);
  const measured = node.hostMetricsAt || node.metricsAt;
  const stale = !measured || !Number.isFinite(Date.parse(measured)) || now - Date.parse(measured) > 90000;
  return <article className="tf-cluster-resource-node">
    <header>
      <Link to={`/admin/cluster/nodes?node=${encodeURIComponent(node.id)}`}>{node.id}</Link>
      <Tag>{nodeShortCode(node.id)}</Tag>
      {!node.ready ? <Tag tone="bad">Недоступен</Tag> : stale && <Tag tone="warn">Нет свежих данных</Tag>}
      <span>{measured ? clock(measured) : '—'}</span>
    </header>
    <div className="tf-cluster-resource-grid">
      <Chart node={node} field="cpu" title="CPU" icon={Cpu} color="var(--cl-accent)" series={series} />
      <Chart node={node} field="memory" title="Память" icon={MemoryStick} color="var(--cl-good)" series={series} />
    </div>
    <footer><span>{node.cpuCapacity || '—'} vCPU</span><span>Диск {bytes(node.diskUsedBytes)} / {bytes(node.diskTotalBytes)}</span>{node.temperatureC != null && <span>{Number(node.temperatureC).toFixed(1)} °C</span>}</footer>
  </article>;
}

export default function ClusterResourceCharts({ nodes, now = Date.now() }) {
  const [minutes, setMinutes] = useState(15);
  return <section className="tf-cluster-panel" aria-label="Графики нагрузки серверов">
    <div className="tf-cluster-panel-head">
      <div className="tf-cluster-heading"><Activity size={18} /><h2>Нагрузка</h2></div>
      <div className="tf-cluster-header-actions">{[5, 15, 60].map(value =>
        <button key={value} type="button" className="tf-cluster-button" aria-pressed={value === minutes} onClick={() => setMinutes(value)}>{value} мин</button>)}</div>
    </div>
    <div className="tf-cluster-resource-cards">{nodes.map(node => <NodeCharts key={node.id} node={node} now={now} minutes={minutes} />)}</div>
  </section>;
}
