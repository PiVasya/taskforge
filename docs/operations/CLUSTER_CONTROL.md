# Cluster control — один K3s

Все физические ноды входят в один Kubernetes-кластер. Общий Kubernetes API
хранит Nodes, Services и workloads. `devops/cluster/tf` управляет этим кластером
через один kubeconfig. Ноды fullApi получают полный набор API, front и gateway;
compute-only ноды обслуживают те же очереди и пулы без публичного API.

На каждой физической ноде ровно один доверенный Node Agent. Генератор создаёт
для неё отдельный DaemonSet, ServiceAccount и Role с правом изменения только
compute Deployments этой ноды. Так агент не получает права управления соседними
исполнителями. Общий обзор в админке читает все Nodes и workloads одного
Kubernetes API, включая DaemonSets API и агентов. Namespace приложения и БД
передаются конфигурацией, без привязки интерфейса к `taskforge-k3s-lab`.

Kubernetes scheduler/etcd и ручное назначение DNS-контроллера — разные механизмы.
Назначенная пользователем «главная» нода не становится единственной API-нодой
или лидером БД. Все fullApi ноды остаются рабочими. Автообновления из GHCR нет.

## Schema prerequisite

Миграция `ClusterControlTopology` уже находится в Observability. Текущий перенос
топологии не меняет модель EF и не генерирует новую миграцию. CLI выполняет
существующие migration Jobs один раз на релиз в общем кластере. Самостоятельно
запускать миграции по очереди на каждой физической ноде не нужно.

Registry/DNS-интеграция остаётся opt-in (`ClusterControl__Enabled=true`). Изменение
ролей в её UI пока сохраняет конфигурацию реестра, а размещение workloads задаётся
операторским inventory. Автоматическую синхронизацию этих двух интерфейсов этот
переход не заявляет. Проверка Kubernetes не зависит от регистрации Node Agent.

## Enrollment

The Kubernetes admin page exposes physical-node topology. SuperAdmin creates a
node with a stable ID, roles, origin IPv4 (full API only), priority and enabled /
draining settings. The response includes a random 256-bit node credential once;
only its digest is stored in the database. Provision it as a Kubernetes Secret
on that node. Do not copy the shared internal API key onto a compute-only node.
Rotation invalidates the previous credential. A disabled node can still report
health but cannot be the DNS controller. Roles are configuration metadata, not
an automatic deployment command. Configuration changes use compare-and-swap
and are durably audited with the actor and revision.

Node Agent environment:

| Variable | Meaning |
| --- | --- |
| `NODE_ID` | Stable physical Kubernetes node name matching registry |
| `CLUSTER_CONTROL_URLS` | Comma-separated private Observability origins, e.g. local `http://observability-api:8080` or operator-provisioned VPN endpoints. No public hostname. |
| `CLUSTER_AGENT_TOKEN_FILE` | Path to projected `agent-token` Secret |
| `CLUSTER_TRAFFIC_PROBES` | `true` enables the fixed local full-API readiness probe set |

For the unified cluster each node has its own optional `taskforge-node-agent--<node>`
ConfigMap/Secret. Never copy one enrollment token onto every agent. Use the same
cluster kubeconfig and the application namespace. Without enrollment local
Kubernetes inventory/control continues to work. The separate RF1 lab retains
its original optional `taskforge-node-agent-cluster` configuration.
Local K3s health is distinct from public traffic readiness. Unregistered nodes
are never automatically published. A report that disappears is Unknown, not
proof of failure. Full API workload status plus direct local service health
checks are required. Stable health is 60 s, stable unhealthy 15 s, stale reports
become Unknown after 45 s. These are conservative initial defaults.

## DNS — staging first

Observability settings (identical on all API nodes):

- `ClusterControl__ManagedHostname`: exact staging hostname first.
- `ClusterControl__OwnerTag`: unique `taskforge-cluster:<cluster-id>` tag.
- `ClusterControl__AllowDnsWrites`: false by default.

Only an explicitly provisioned controller agent may have Cloudflare credentials:
`CLOUDFLARE_ZONE_ID`, `CLOUDFLARE_HOSTNAME`, `CLOUDFLARE_OWNER_TAG`,
`CLOUDFLARE_API_TOKEN_FILE` and `CLOUDFLARE_ALLOW_WRITES=true` (default false).
Restrict the token to the one zone and DNS Edit; do not use a global key.
The hostname and ownership tag must match the registry configuration exactly.
Use `Off` initially, then `DryRun` for an actual read-only DNS comparison. Auto
requires both the server-side and agent-side write permissions. A separate
production network policy must allow the controller's HTTPS access to Cloudflare;
the lab does not support this egress or provision a Cloudflare token.

The controller manages only proxied A records bearing both the cluster owner tag
and `taskforge-node:<node-id>` tag. Existing records must be adopted explicitly
by an operator; untagged records are not automatically adopted or deleted. Adds
are confirmed before removals; the last managed origin is protected. A timeout
is reconciled by reading actual state again, not blindly repeating mutations.
Controller and revision are reread before each mutation. This is eventual
reconciliation, not atomic fencing of HTTP requests already sent to Cloudflare.
Manual handover changes the registry, not the physical location of credentials;
provision the new controller credential, revoke access on the old one as needed.
No Cloudflare LB weights, session affinity or automatic leader election. Priority
is displayed configuration, not a Cloudflare routing weight.

## Still required before production acceptance

- Validate the existing EF migration and full API/auth against a real shared
  Redis and YugabyteDB, and run end-to-end Cloudflare staging failure scenarios.
- Rehearse the transition of existing data and verify the shared CNI/DNS/VPN,
  host-loss recovery, actual API journeys and independent evidence for removal
  of an unreachable origin. Unknown currently preserves the record.
- Connect authenticated UI role changes with the deployment inventory under an
  explicit drain/change contract. The CLI currently owns workload placement.
- Durable DNS mutation audit (agent logs record confirmed mutations; DB audit
  records operator configuration changes).
- Validate interactive runner reservations across physical nodes. Language and
  analyzer processes remain isolated HTTP runtimes without broker credentials;
  the trusted execution worker consumes the common RabbitMQ queue.
