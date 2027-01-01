import React, { useMemo } from 'react';
import ReactFlow, { Background, BaseEdge, Controls, Handle, MarkerType, MiniMap, Position } from 'reactflow';
import 'reactflow/dist/style.css';
import { ArrowRight, Database, Share2 } from 'lucide-react';
import { Empty, Tag } from './ClusterShared';
import { bytes, dateTime } from './clusterModel';

const NODE_WIDTH = 250;
const NODE_HEIGHT = 150;

function ReplicationEdge({ id, sourceX, sourceY, targetX, targetY, markerEnd, style, data, animated }) {
  const dx = targetX - sourceX;
  const dy = targetY - sourceY;
  const distance = Math.max(1, Math.hypot(dx, dy));
  const offset = Number(data?.curveOffset) || 30;
  const controlX = (sourceX + targetX) / 2 - dy / distance * offset;
  const controlY = (sourceY + targetY) / 2 + dx / distance * offset;
  const path = `M ${sourceX},${sourceY} Q ${controlX},${controlY} ${targetX},${targetY}`;
  return <BaseEdge id={id} path={path} markerEnd={markerEnd} style={style} className={`tf-cluster-db-edge${animated ? ' is-animated' : ''}`} />;
}

function DbNode({ data }) {
  const databaseName = data.database || '';
  const databaseLabel = databaseName === 'taskforge_k3s_observability' ? 'Мониторинг' : databaseName || 'PostgreSQL / pgEdge';
  return <article className={`tf-cluster-db-node is-${data.tone}`}>
    {['left', 'right', 'top', 'bottom'].flatMap(side => [
      <Handle key={`target-${side}`} id={`target-${side}`} type="target" position={Position[side[0].toUpperCase() + side.slice(1)]} />,
      <Handle key={`source-${side}`} id={`source-${side}`} type="source" position={Position[side[0].toUpperCase() + side.slice(1)]} />,
    ])}
    <header className="tf-cluster-db-node-head">
      <span className="tf-cluster-db-node-icon"><Database size={17} /></span>
      <span><strong>{data.name}</strong><small>{data.role}</small></span>
      <Tag tone={data.tone} dot>{displayHealth(data.health)}</Tag>
    </header>
    <div className="tf-cluster-db-node-meta"><span title={databaseName || undefined}>{databaseLabel}</span><span>{data.version ? `PostgreSQL ${data.version}` : 'Версия не получена'}</span></div>
    <div className="tf-cluster-db-node-foot"><span>Каналов Spock</span><strong>{data.channelCount}</strong></div>
    <small className="tf-cluster-db-node-time">Снимок · {data.observedAt ? dateTime(data.observedAt) : 'нет данных'}</small>
    {data.error && <small className="tf-cluster-db-node-error" title={data.error}>{data.error}</small>}
  </article>;
}

const nodeTypes = { database: DbNode };
const edgeTypes = { replication: ReplicationEdge };

function sideFor(source, target) {
  const dx = target.x - source.x;
  const dy = target.y - source.y;
  if (Math.abs(dx) >= Math.abs(dy)) return dx >= 0 ? 'right' : 'left';
  return dy >= 0 ? 'bottom' : 'top';
}

function displayStatus(status) {
  switch (String(status || '').toLowerCase()) {
    case 'replicating': return 'Реплицирует';
    case 'initializing': return 'Запускается';
    case 'disabled': return 'Отключён';
    case 'unknown': return 'Нет данных';
    default: return status || 'Нет данных';
  }
}

function displayHealth(health) {
  switch (health) {
    case 'Healthy': return 'Здорова';
    case 'Unhealthy': return 'Проблема';
    default: return 'Нет свежего отчёта';
  }
}

function buildGraph(topologyNodes) {
  const configured = (topologyNodes || []).filter(node => node.database || node.appliedRoles?.database);
  const byId = new Map(configured.map(node => [node.id, node]));
  const dbReports = configured.map(node => ({ node, report: node.databaseReport || null }));
  const providers = dbReports.flatMap(({ report }) => (report?.channels || []).map(channel => channel.providerNode).filter(Boolean));

  providers.forEach(id => {
    if (!byId.has(id)) byId.set(id, { id, database: true, databaseHealth: 'Unknown', databaseReport: null, databaseReportedAt: null, missingTelemetry: true });
  });

  const entries = [...byId.values()];
  const radiusX = Math.max(370, entries.length * 72);
  const radiusY = 110 + entries.length * 22;
  const positions = new Map(entries.map((node, index) => {
    if (entries.length <= 2) return [node.id, { x: index * 480, y: 0 }];
    const angle = -Math.PI / 2 + (Math.PI * 2 * index / entries.length);
    return [node.id, { x: radiusX * Math.cos(angle) - NODE_WIDTH / 2, y: radiusY * Math.sin(angle) - NODE_HEIGHT / 2 }];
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
        role: report?.primary ? 'Основная БД' : report ? 'Реплика' : node.missingTelemetry ? 'Источник канала · отчёт недоступен' : 'База · отчёт недоступен',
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

  const connections = dbReports.flatMap(({ node: receiver, report }) => (report?.channels || []).map(channel => {
    const providerId = channel.providerNode;
    const replicating = channel.status?.toLowerCase() === 'replicating';
    const healthy = receiver.databaseHealth === 'Healthy' && replicating && providerId !== receiver.id &&
      configured.some(node => node.id === providerId);
    const tone = healthy ? 'good' : replicating || !channel.status || channel.status === 'unknown' ? 'warn' : 'bad';
    return {
      id: `${providerId || 'unknown'}->${receiver.id}/${channel.name || 'spock'}`,
      providerId,
      receiverId: receiver.id,
      name: channel.name || 'Spock',
      status: channel.status || 'unknown',
      statusLabel: displayStatus(channel.status),
      tone,
      receiverHealth: receiver.databaseHealth || 'Unknown',
      lagSeconds: channel.lagSeconds,
      lagBytes: channel.lagBytes,
      observedAt: receiver.databaseReportedAt || report?.observedAt,
    };
  }));

  const expected = configured.length * (configured.length - 1);
  const reported = new Set(connections.map(c => JSON.stringify([c.providerId, c.receiverId])));
  for (const receiver of configured) {
    for (const provider of configured) {
      if (provider.id === receiver.id || reported.has(JSON.stringify([provider.id, receiver.id]))) continue;
      connections.push({ id: `${provider.id}->${receiver.id}/missing`, providerId: provider.id, receiverId: receiver.id,
        name: '—', status: 'unknown', statusLabel: 'Нет отчёта', tone: 'warn', receiverHealth: receiver.databaseHealth });
    }
  }
  const edges = connections.map(connection => {
    const { providerId, receiverId, status, tone } = connection;
    if (!providerId || !positions.has(providerId) || !positions.has(receiverId)) return null;
    const healthy = tone === 'good';
    const color = tone === 'good' ? 'var(--cl-good)' : tone === 'bad' ? 'var(--cl-bad)' : 'var(--cl-warn)';
    const sourceSide = sideFor(positions.get(providerId), positions.get(receiverId));
    const targetSide = sideFor(positions.get(receiverId), positions.get(providerId));
    return {
      id: connection.id,
      source: providerId,
      target: receiverId,
      sourceHandle: `source-${sourceSide}`,
      targetHandle: `target-${targetSide}`,
      type: 'replication',
      data: { curveOffset: 32 },
      animated: healthy,
      ariaLabel: `${status} · ${connection.name}`,
      markerEnd: { type: MarkerType.ArrowClosed, color },
      style: { stroke: color, strokeWidth: healthy ? 2 : 1.5 },
    };
  }).filter(Boolean);

  return { nodes, edges, connections, expected, configuredCount: configured.length };
}

export default function DatabaseReplicationFlow({ topology }) {
  const graph = useMemo(() => buildGraph(topology?.nodes), [topology?.nodes]);
  const nodeNames = useMemo(() => new Map(graph.nodes.map(node => [node.id, node.data.name])), [graph.nodes]);
  const freshNodeCount = graph.nodes.filter(node => node.data.health === 'Healthy').length;
  const healthyConnectionCount = new Set(graph.connections.filter(c => c.tone === 'good').map(c => JSON.stringify([c.providerId, c.receiverId]))).size;
  return <section className="tf-cluster-panel tf-cluster-db-flow-panel">
    <div className="tf-cluster-panel-head">
      <div className="tf-cluster-heading"><Share2 size={17} /><h2>Репликация Spock</h2></div>
      <Tag>База мониторинга</Tag>
    </div>
    {topology === null
      ? <div className="tf-cluster-db-flow-empty"><Empty>Получаю состояние репликации…</Empty></div>
      : topology.error && !topology.nodes.length
        ? <div className="tf-cluster-db-flow-empty"><div className="tf-cluster-callout is-warn" role="alert">{topology.error}</div></div>
      : graph.configuredCount === 0
      ? <div className="tf-cluster-db-flow-empty"><Empty>В конфигурации нет серверов PostgreSQL.</Empty></div>
      : !graph.nodes.some(node => node.data.observedAt)
        ? <div className="tf-cluster-db-flow-empty"><Empty>Ожидаю отчёты pgEdge/Spock от баз данных.</Empty></div>
        : <>
          {topology.error && <div className="tf-cluster-db-flow-warning" role="status">Показан последний полученный снимок. Обновить данные сейчас не удалось: {topology.error}</div>}
          <div className="tf-cluster-db-flow-summary" aria-label="Сводка репликации">
            <div><span>Исправные узлы</span><strong>{freshNodeCount}/{graph.nodes.length}</strong></div>
            <div><span>Активные каналы</span><strong>{healthyConnectionCount}/{graph.expected}</strong></div>
            <div><span>Требуют внимания</span><strong>{graph.connections.length - healthyConnectionCount}</strong></div>
          </div>
          <div className={`tf-cluster-db-flow-canvas${graph.nodes.length <= 2 ? ' is-pair' : ''}`} aria-label="Направления репликации между базами данных">
            <ReactFlow key={graph.nodes.map(node => node.id).join('/')} nodes={graph.nodes} edges={graph.edges} nodeTypes={nodeTypes} edgeTypes={edgeTypes} fitView fitViewOptions={{ padding: 0.15, maxZoom: 1.15 }} minZoom={0.12} maxZoom={1.35}
              nodesDraggable={false} nodesConnectable={false} elementsSelectable={false} nodesFocusable={false} edgesFocusable={false}
              zoomOnScroll={false} preventScrolling={false} zoomOnDoubleClick={false} proOptions={{ hideAttribution: true }}>
              <Background gap={24} size={1} color="var(--cl-grid)" />
              <Controls showInteractive={false} />
              {graph.nodes.length > 5 && <MiniMap className="tf-cluster-minimap" nodeColor={node => node.data.tone === 'good' ? 'var(--cl-good)' : node.data.tone === 'bad' ? 'var(--cl-bad)' : 'var(--cl-warn)'} />}
            </ReactFlow>
          </div>
          {graph.connections.length > 0 && <div className="tf-cluster-db-connections">
            <div className="tf-cluster-db-connections-head"><h3>Каналы репликации</h3><span>Всего · {graph.connections.length}</span></div>
            <div className="tf-cluster-table-scroll"><table className="tf-cluster-table"><thead><tr><th>Направление</th><th>Канал Spock</th><th>Состояние</th><th>Задержка</th><th>Отставание</th><th>Снимок</th></tr></thead><tbody>
              {graph.connections.map(connection => <tr key={connection.id}>
                <td><span className="tf-cluster-db-direction"><strong>{nodeNames.get(connection.providerId) || connection.providerId || 'Источник неизвестен'}</strong><ArrowRight size={13} /><strong>{nodeNames.get(connection.receiverId) || connection.receiverId}</strong></span></td>
                <td><code>{connection.name}</code></td>
                <td><Tag tone={connection.tone} dot title={connection.status}>{connection.statusLabel}</Tag><small>БД получателя: {displayHealth(connection.receiverHealth)}</small></td>
                <td>{connection.lagSeconds === null || connection.lagSeconds === undefined ? '—' : `${Number(connection.lagSeconds).toFixed(3)} с`}</td>
                <td>{connection.lagBytes === null || connection.lagBytes === undefined ? '—' : bytes(connection.lagBytes)}</td>
                <td>{connection.observedAt ? dateTime(connection.observedAt) : 'нет данных'}</td>
              </tr>)}
            </tbody></table></div>
          </div>}
        </>}
  </section>;
}
