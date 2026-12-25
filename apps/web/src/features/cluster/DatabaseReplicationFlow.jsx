import React, { useMemo } from 'react';
import ReactFlow, { Background, BaseEdge, Controls, EdgeLabelRenderer, Handle, MarkerType, MiniMap, Position } from 'reactflow';
import 'reactflow/dist/style.css';
import { Database, Share2 } from 'lucide-react';
import { Empty, Tag } from './ClusterShared';
import { bytes, dateTime } from './clusterModel';

const NODE_WIDTH = 250;
const NODE_HEIGHT = 150;

function ReplicationEdge({ id, sourceX, sourceY, targetX, targetY, markerEnd, style, data, animated, label }) {
  const dx = targetX - sourceX;
  const dy = targetY - sourceY;
  const distance = Math.max(1, Math.hypot(dx, dy));
  const offset = Number(data?.curveOffset) || 30;
  const controlX = (sourceX + targetX) / 2 - dy / distance * offset;
  const controlY = (sourceY + targetY) / 2 + dx / distance * offset;
  const path = `M ${sourceX},${sourceY} Q ${controlX},${controlY} ${targetX},${targetY}`;
  const labelX = sourceX / 4 + controlX / 2 + targetX / 4;
  const labelY = sourceY / 4 + controlY / 2 + targetY / 4;
  return <>
    <BaseEdge id={id} path={path} markerEnd={markerEnd} style={style} className={`tf-cluster-db-edge${animated ? ' is-animated' : ''}`} />
    <EdgeLabelRenderer><span className="tf-cluster-db-edge-label nodrag nopan" style={{ transform: `translate(-50%, -50%) translate(${labelX}px, ${labelY}px)` }}>{label}</span></EdgeLabelRenderer>
  </>;
}

function DbNode({ data }) {
  return <article className={`tf-cluster-db-node is-${data.tone}`}>
    {['left', 'right', 'top', 'bottom'].flatMap(side => [
      <Handle key={`target-${side}`} id={`target-${side}`} type="target" position={Position[side[0].toUpperCase() + side.slice(1)]} />,
      <Handle key={`source-${side}`} id={`source-${side}`} type="source" position={Position[side[0].toUpperCase() + side.slice(1)]} />,
    ])}
    <header className="tf-cluster-db-node-head">
      <span className="tf-cluster-db-node-icon"><Database size={17} /></span>
      <span><strong>{data.name}</strong><small>{data.role}</small></span>
      <Tag tone={data.tone} dot>{data.health}</Tag>
    </header>
    <div className="tf-cluster-db-node-meta"><span>{data.database || 'PostgreSQL / pgEdge'}</span><span>{data.version ? `PostgreSQL ${data.version}` : 'Версия не получена'}</span></div>
    <div className="tf-cluster-db-node-foot"><span>Каналов Spock</span><strong>{data.channelCount}</strong></div>
    <small className="tf-cluster-db-node-time">Снимок · {data.observedAt ? dateTime(data.observedAt) : 'нет данных'}</small>
    {data.error && <small className="tf-cluster-db-node-error" title={data.error}>{data.error}</small>}
  </article>;
}

const nodeTypes = { database: DbNode };
const edgeTypes = { replication: ReplicationEdge };

function lagLabel(channel) {
  const lag = channel.lagSeconds === null || channel.lagSeconds === undefined
    ? 'lag —'
    : `lag ${Number(channel.lagSeconds).toFixed(3)} с`;
  const size = channel.lagBytes === null || channel.lagBytes === undefined ? '' : ` · ${bytes(channel.lagBytes)}`;
  return `${channel.name || 'Spock'} · ${lag}${size}`;
}

function sideFor(source, target) {
  const dx = target.x - source.x;
  const dy = target.y - source.y;
  if (Math.abs(dx) >= Math.abs(dy)) return dx >= 0 ? 'right' : 'left';
  return dy >= 0 ? 'bottom' : 'top';
}

function buildGraph(topologyNodes) {
  const configured = (topologyNodes || []).filter(node => node.database);
  const byId = new Map(configured.map(node => [node.id, node]));
  const dbReports = configured.map(node => ({ node, report: node.databaseReport || null }));
  const providers = dbReports.flatMap(({ report }) => (report?.channels || []).map(channel => channel.providerNode).filter(Boolean));

  providers.forEach(id => {
    if (!byId.has(id)) byId.set(id, { id, database: true, databaseHealth: 'Unknown', databaseReport: null, databaseReportedAt: null, missingTelemetry: true });
  });

  const entries = [...byId.values()];
  const centerX = 440;
  const centerY = 250;
  const radiusX = entries.length <= 1 ? 0 : Math.min(350, 125 + entries.length * 38);
  const radiusY = entries.length <= 1 ? 0 : Math.min(190, 75 + entries.length * 22);
  const positions = new Map(entries.map((node, index) => {
    const angle = -Math.PI / 2 + (Math.PI * 2 * index / entries.length);
    return [node.id, { x: centerX + radiusX * Math.cos(angle) - NODE_WIDTH / 2, y: centerY + radiusY * Math.sin(angle) - NODE_HEIGHT / 2 }];
  }));

  const nodes = entries.map(node => {
    const report = node.databaseReport;
    const tone = node.databaseHealth === 'Healthy' ? 'good' : node.databaseHealth === 'Unhealthy' ? 'bad' : 'warn';
    const channels = report?.channels || [];
    return {
      id: node.id,
      type: 'database',
      position: positions.get(node.id),
      data: {
        name: report?.nodeName || node.id,
        role: report?.primary ? 'pgEdge · primary' : report ? 'pgEdge · replica' : node.missingTelemetry ? 'Источник канала · отчёт недоступен' : 'База · отчёт недоступен',
        database: report?.database,
        version: report?.version,
        health: node.databaseHealth || 'Unknown',
        tone,
        channelCount: channels.length,
        observedAt: node.databaseReportedAt || report?.observedAt,
        error: report?.error || null,
      },
    };
  });

  const edges = dbReports.flatMap(({ node: receiver, report }) => (report?.channels || []).map(channel => {
    const providerId = channel.providerNode;
    if (!providerId || !positions.has(providerId) || !positions.has(receiver.id)) return null;
    const healthy = receiver.databaseHealth === 'Healthy' && channel.status === 'replicating';
    const tone = healthy ? 'good' : channel.status === 'replicating' ? 'warn' : 'bad';
    const color = tone === 'good' ? 'var(--cl-good)' : tone === 'bad' ? 'var(--cl-bad)' : 'var(--cl-warn)';
    const sourceSide = sideFor(positions.get(providerId), positions.get(receiver.id));
    const targetSide = sideFor(positions.get(receiver.id), positions.get(providerId));
    return {
      id: `${providerId}->${receiver.id}/${channel.name}`,
      source: providerId,
      target: receiver.id,
      sourceHandle: `source-${sourceSide}`,
      targetHandle: `target-${targetSide}`,
      type: 'replication',
      data: { curveOffset: 32 },
      animated: healthy,
      label: `${channel.status} · ${lagLabel(channel)}`,
      markerEnd: { type: MarkerType.ArrowClosed, color },
      style: { stroke: color, strokeWidth: healthy ? 2 : 1.5 },
      labelStyle: { fill: 'var(--cl-text)', fontSize: 10, fontWeight: 600 },
      labelBgStyle: { fill: 'var(--cl-surface)', fillOpacity: 0.96 },
      labelBgPadding: [6, 3],
      labelBgBorderRadius: 5,
    };
  }).filter(Boolean));

  return { nodes, edges, configuredCount: configured.length };
}

export default function DatabaseReplicationFlow({ topology }) {
  const graph = useMemo(() => buildGraph(topology?.nodes), [topology?.nodes]);
  return <section className="tf-cluster-panel tf-cluster-db-flow-panel">
    <div className="tf-cluster-panel-head">
      <div className="tf-cluster-heading"><Share2 size={17} /><h2>Связи баз данных</h2></div>
      <div className="tf-cluster-db-flow-legend"><Tag tone="good">Spock реплицирует</Tag><Tag tone="warn">Нет свежего отчёта</Tag><Tag tone="bad">Канал не работает</Tag></div>
    </div>
    {topology === null
      ? <div className="tf-cluster-db-flow-empty"><Empty>Получаю состояние репликации…</Empty></div>
      : topology.error && !topology.nodes.length
        ? <div className="tf-cluster-db-flow-empty"><div className="tf-cluster-callout is-warn" role="alert">{topology.error}</div></div>
      : graph.configuredCount === 0
      ? <div className="tf-cluster-db-flow-empty"><Empty>В topology пока не настроены узлы с ролью Database.</Empty></div>
      : !graph.nodes.some(node => node.data.observedAt)
        ? <div className="tf-cluster-db-flow-empty"><Empty>Ожидаю отчёты pgEdge/Spock от баз данных.</Empty></div>
        : <>
          {topology.error && <div className="tf-cluster-db-flow-warning" role="status">Показан последний полученный снимок. Обновить данные сейчас не удалось: {topology.error}</div>}
          <div className="tf-cluster-db-flow-canvas" aria-label="Направления репликации между базами данных">
            <ReactFlow nodes={graph.nodes} edges={graph.edges} nodeTypes={nodeTypes} edgeTypes={edgeTypes} fitView fitViewOptions={{ padding: 0.2 }} minZoom={0.35} maxZoom={1.35}
              nodesDraggable={false} nodesConnectable={false} elementsSelectable={false} nodesFocusable={false} edgesFocusable={false}
              zoomOnDoubleClick={false} proOptions={{ hideAttribution: true }}>
              <Background gap={24} size={1} color="var(--cl-grid)" />
              <Controls showInteractive={false} />
              <MiniMap className="tf-cluster-minimap" nodeColor={node => node.data.tone === 'good' ? 'var(--cl-good)' : node.data.tone === 'bad' ? 'var(--cl-bad)' : 'var(--cl-warn)'} />
            </ReactFlow>
          </div>
          <div className="tf-cluster-db-flow-caption">Стрелка показывает направление Spock: provider → получатель. Статус и lag взяты из последнего отчёта каждой БД; это состояние каналов, не захват сетевых пакетов.</div>
        </>}
  </section>;
}
