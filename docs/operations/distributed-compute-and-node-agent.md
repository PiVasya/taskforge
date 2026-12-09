# TaskForge: distributed compute and node control (mode A)

## Status of the implementation

The deployment target is ONE K3s cluster with a shared control plane, Pod/Service
network and DNS. `devops/cluster/tf` is the operator entrypoint. Existing RabbitMQ
transports and isolated runtimes are reused across nodes. There is no NATS or
second VPN. Kubernetes/etcd leadership is independent of the manually appointed
application DNS controller. See `SINGLE_CLUSTER_RU.md` for the deployment contract.

Implemented in this patch:

- durable RabbitMQ quorum queues with persistent, confirmed, mandatory AMQP
  publications and manual acknowledgements;
- one shared queue for the existing graded-code pipeline; one queue per exact
  immutable SQL runtime fingerprint, for all three SQL job kinds;
- broker push to competing consumers; no `claim-next` endpoint, idle worker
  HTTP polling, capabilities heartbeat, in-memory SQL worker directory or
  fanout wakeup transport;
- job-specific claims and generation checks remain in Execution, whose database
  owns technical jobs. SQL compatibility, attestation and sandbox security stay;
- local lab deployment configuration and broker integration test updated.

The cluster-control patch adds an opt-in shared node registry, authenticated agent
reports and a manually assigned DNS controller; see `CLUSTER_CONTROL.md`. The
local agent enrollment and DNS writes require explicit configuration and are off
by default. Live multi-node recovery still requires deployment verification. Direct AMQP
adapters for language runners and analyzers are not implemented. Interactive
sessions reserve an isolated Pod from one shared headless runner Service. In the
unified cluster its ready endpoints span all compute nodes. The existing code
orchestrator calls shared isolated runner/analyzer HTTP Services; do not make
those untrusted processes AMQP clients or give them broker/internal/DB secrets.
`RunnerHeartbeats` has no runtime reader/writer, but its EF model and table are
retained in this patch. Remove with a separately generated EF migration, never by
editing applied migration history.

## Compute transport

```text
                  Cloudflare (ordinary proxied A records)
                         |        |        |
                      API A    API B    API C
                         |        |        |
                  shared YugabyteDB (Execution job owner)
                         |        |        |
                   RabbitMQ cluster (private AMQP)
                         |        |        |
                     site A    site B    site C       site D
                     compute   compute   compute      compute only
```

All sites share the same logical queues and vhost, not a federation of independent
per-site work queues. The local lab remains RF1. For a production RF3 broker,
provision three stable RabbitMQ members over WireGuard before declaring queues;
quorum queues do not automatically add every later cluster member to their
replica set. Check queue membership and latency before rollout. Keep compute-only
sites free of broker nodes unless explicitly selected by the operator. RabbitMQ
3.13 is retained in the lab; upgrade/test a supported release before WAN RF3.

Queue names currently deployed by the patch:

- `taskforge.compute.code.v1`
- `taskforge.compute.sql.v1.<64 lowercase hex fingerprint>`
- `taskforge.compute.dead.v1` (diagnostic dead-letter queue, 24-hour retention)

Use the AMQP default exchange with the queue name as the routing key, not an
extra exchange or broadcast per job. Messages contain only `jobId` and
`generation`; no source, hidden tests, database credentials or private artifacts.
The consumer fetches that exact job once, under an atomic DB claim. This is not
job discovery. SQL consumers subscribe only to fingerprints their runtime has
proved compatible with. A missing consumer does not block admission. Queue and
per-user limits and expiration continue to bound waiting work. Status for the
editor is optional RabbitMQ management telemetry, not a scheduler dependency.

`queued` is the persisted publication intent, `dispatched` is the broker-confirmed
state (both are externally represented as `queued`). A publisher locks the job
row, confirms durable delivery, and commits the dispatch state. A crash or
ambiguous confirm can cause duplicate messages; the same generation can be
claimed only once. There is no cross-system exactly-once transaction. Publisher
wakeups are local in-process signals after commit, with a 15-second recovery
scan for missed signals/crashes. The five-second maintenance loops remain solely
for DB expiry, orphaned leases, and result delivery, not for fetching worker jobs.

If a consumer crashes before ACK, RabbitMQ requeues the message. An existing DB
claim may cause that old generation to be ignored; the lease watchdog then
publishes a new generation. SQL and new code jobs use a 45-second lease by
default; the five-second recovery loop checks expiration independently of result
delivery. Code lease renewal and completion require the current worker, attempt
and token, with the expiration checked against database time under the row lock.
The worker cancels execution before its last confirmed lease expires. Old code
rows without a lease retain the legacy timeout until recovered. Actual recovery
latency still depends on database/broker availability; these durations are not a
measured multi-server failover guarantee. Repeated unsuccessful broker deliveries are limited and dead-lettered;
undelivered DB jobs eventually expire under the existing timeout policy. A
student's compile/runtime error is a terminal result, not a transport retry.

The SQL process enforces a global execution semaphore; RabbitMQ prefetch is per
profile, so pending deliveries can be buffered for several profiles even while
all slots are busy. A later per-capability adapter split should align prefetch
with physical execution slots. Keep trusted adapter and untrusted sandbox in
separate security boundaries. Use a broker-delivered request/reply contract for
one-shot compilers/analyzers in the next patch; interactive streams require owner
routing, not a competing-consumer queue for individual keystrokes.

## Interactive sandbox pool

The all-api profile runs two independent Pods for each interactive language
(C++, C#, Java, Python and Pascal). Each Pod still admits one active job across
HTTP, batch, image and terminal execution. Do not increase the in-process gate
while users share a UID, process namespace and writable temporary directory.
Node Agent can scale the existing language Deployment when more slots are needed.

For each new WebSocket session, Execution API resolves the fixed private
`<language>-runner-pool` headless Service once and tries its ready Pod addresses
in shuffled order. The API sends `{"type":"reserve"}` over TCP 9090; the runner
atomically takes its existing job gate and responds `reserved` or `busy`. Busy
Pods are skipped immediately. The reserved connection then receives the normal
`start` message with exact-source analyzer attestation and remains pinned for the
whole session. A reservation is not permission to execute unsigned or changed
source. Direct legacy `start` messages use the same gate and signature check.

There is no worker registration, capabilities heartbeat, free-slot registry or
background polling. The runner releases a reservation on disconnect, invalid
start or expiry of the 15-second handshake deadline. The slot is released after
normal execution cleanup as before. API lookup/connect work is bounded by an
8-second total deadline, a 1.5-second per-Pod deadline and 64 candidates per new
session. Full capacity produces `RUNNER_POOL_BUSY`; unavailable discovery or
connections produce `RUNNER_POOL_UNAVAILABLE`. An executing terminal is not
replayed on another Pod after its connection fails.

`InteractiveSessions__PoolServiceSuffix=-pool` selects the headless Services;
only the empty suffix (a single configured Service) is also supported. The
browser cannot choose a host. DNS answers must be private IPv4 or IPv6 ULA
addresses, and only the five fixed language Services are accepted. TCP 9090 is
reachable from Execution API Pods only. Existing Redis session tickets remain
single-use and user-bound across API replicas. Ordinary HTTP Services remain
available for the existing signed compile/batch/image paths.

The unified generator exposes one headless pool across all compute nodes.
Offline renderer tests do not prove WAN routing or cross-node session recovery.
The real TCP tests exercise reservation, busy-to-free selection, independent
release and signature enforcement; live simultaneous users in K3s remain a
required deployment verification.

## Private networking and configuration

One existing WireGuard network carries the cluster's CNI traffic. K3s uses one
Pod CIDR, one Service CIDR and one CoreDNS domain. There are no independent site
DNS forwarders or per-site queues in the target. Node ports and firewall rules
must be checked over the existing VPN. Bootstrap does not replace host VPN or
firewall configuration. Shared Redis/RabbitMQ/SeaweedFS currently have persistent
single members pinned to the configured storage node; this is not infrastructure HA.

.NET clients: `RabbitMq__Host`, `RabbitMq__Hosts` (comma-separated private DNS
names, optional), `RabbitMq__Port`, `RabbitMq__VirtualHost`,
`RabbitMq__UserName`, `RabbitMq__Password`. Go SQL: `RABBITMQ_HOST` or
`RABBITMQ_HOSTS`, `RABBITMQ_PORT`, `RABBITMQ_VHOST`, `RABBITMQ_USER`,
`RABBITMQ_PASSWORD`. The local generator supplies existing lab credentials.
`RabbitMq__ManagementUrl` is optional and used only to display subscriptions.
Production must scope broker credentials to their required queues and vhost,
and expose neither AMQP nor management ports to the Internet.

## Node Agent: one `taskforge-node-agent` container per physical node

The agent is the identity and control point of the **whole physical node**, not
an API replica, worker, or scheduler. Deploy exactly one instance per physical Kubernetes node with a stable node name
(not a Pod UID). The unified renderer gives each node its own pinned DaemonSet
and ServiceAccount, keeping its write permissions limited to its own compute
Deployments in the shared cluster.
The local all-api lab deploys the agent. The intentionally incomplete core lab
profile is not a production full-API node and does not deploy the agent. No
Cloudflare credential is installed.

```text
Node A / B / C / D
  taskforge-node-agent (1)
    - node identity, desired configuration revision
    - local host/pod resource health, workload inventory and capacity
    - local deploy/restart/scale/drain actions with audit
    - private readiness endpoint and periodic node-level status
    - DNS reconciliation ONLY when manually designated controller
  K3s
    - optional API/front/gateway (fullApi)
    - selected compute deployments and slots
    - optional broker/database/storage infrastructure membership
```

The control plane stores singleton `ClusterControlStates`, node observations,
and audit entries in the Observability-owned database; nodes are represented in
the singleton configuration. The EF migration must be applied before enabling
cluster control. No extra DB or service is required. The agent reports health/status using the existing private
network and a scoped agent credential; it never receives a business database
connection string. Any full API can accept authenticated SuperAdmin requests.
Use revision-based CAS and an audit row for every desired-state change. Agent
credentials identify one node; they cannot change the controller designation or
write status for a different node. Kubernetes inventory and the shared node
topology are the supported observability paths. The old Compose/Patroni
controllers, agent polling and Primary/Standby interface are removed. Disabling
`KubernetesTelemetry:Enabled` returns an explicit 503 for inventory/log requests;
it never selects a legacy controller. Node registration and manual DNS-controller
assignment remain independent of that inventory setting.

Proposed node desired-state example (not an installer input yet):

```json
{
  "nodeId": "node-01",
  "revision": 1,
  "enabled": true,
  "draining": false,
  "priority": 10,
  "privateAddress": "10.77.0.11",
  "publicOriginIp": "192.0.2.11",
  "roles": { "fullApi": true, "compute": true, "rabbitmq": true, "database": true, "storage": false },
  "compute": { "cpp": 4, "python": 4, "sql": 2, "imageAnalyzer": 1 }
}
```

Roles and capacity are desired configuration, not liveness. `priority` is an
operator preference for selecting a replacement controller; ordinary Cloudflare
A records have no weights and priority never elects a new controller. Report
observed state separately with node ID, applied revision, last-seen timestamp,
traffic readiness, compute readiness, local release and capacity. API and compute
readiness are independent. Health checks target the actual private origin, not
the shared public hostname. Agent actions are typed and allowlisted: no generic
shell, arbitrary URL, host Docker socket, cluster-admin token or unrestricted
mounts. Namespace-scoped K3s RBAC and explicit host read-only mounts are separate
from the tightly scoped lifecycle actions. Student sandboxes have no route to
this agent. Drain disables public publication and stops new compute consumption
before waiting for in-flight work; it does not stop DB/broker members casually.

### Cloudflare publication

`ClusterControlState = { controllerNodeId, revision, dnsMode }` is authoritative.
`dnsMode` is Off, DryRun or Auto. Initial rollout defaults to Off. Exactly one
manually appointed Node Agent is the DNS controller. Every agent can report health
but only the designated agent can start a Cloudflare mutation. DNS is not routing
through that agent and does not participate in job dispatch or DB leadership.

1. Load desired node roles and readiness. Exclude compute-only, disabled and
   draining nodes. Require stable recovery; do not remove `Unknown` on one failed
   private probe. Confirm loss with node status and an independent signal.
2. Fetch actual DNS records. Only manage exact configured hostname, type A,
   proxied=true, and explicitly owned records (record IDs/ownership metadata).
   Never mutate unrelated records. A changed node IP is an add-before-remove.
3. Recheck controller identity/revision before each mutation. Never delete the
   last managed origin automatically; reject last-origin drain/disable unless a
   separate explicit maintenance procedure exists.
4. Apply only the diff, read back and audit. Timeouts mean unknown outcome: read
   before retry. Use scoped Zone DNS Edit token, bounded retries and rate limits.
5. If the controller dies, remaining origins keep serving. The administrator
   appoints another node via any healthy API; no automatic election. Revoke the
   old token and provision a new scoped token for the new controller. CAS alone
   cannot fence an already sent external HTTP call; the new agent reads actual
   state and reconciles until convergence.

No production DNS mutation is included. The local agent has an offline
`dns-plan` subcommand, covering the pure desired/actual diff and last-origin
fence; its input is supplied by the operator and is NOT authoritative shared
state. It accepts `Off` and `DryRun` only, excludes compute-only/disabled/draining
nodes, preserves unknown/degraded origins, never adopts a record by matching IP,
and orders additions before removals. Healthy/Unhealthy inputs assume already
confirmed, hysteresis-filtered evidence. The planner makes no network calls.
Future integration must persist ownership IDs, CAS and audit, perform private
origin probes and Cloudflare GET/read-back, then enable staging writes with
fresh controller checks. Test real controller loss, compute-only sites, WAN
partitions, wrong-origin probes, foreign records, stale revision, last-origin
protection and manual handover.

### Local Agent implementation and operator contract

`services/node-agent` is a small standalone Go module (standard library only),
with its own image in the existing selective CI inventory. The unified generator
adds one pinned DaemonSet per physical node with separate RBAC and `maxSurge: 0`.
The deployment command uses published images and waits for those DaemonSets.
The RF1 development fixture retains its single DaemonSet. The agent reads the shared Kubernetes API
using an explicitly projected, rotating ServiceAccount token and the cluster CA.
It is not cluster-admin, has no DB credentials or host mounts, and cannot read
Secrets through Kubernetes. Its scoped Deployment patch permission is trusted
control-plane authority: a compromised agent with this permission could modify
those Pod templates. Do not mount that token into a sandbox or treat the agent
as an untrusted workload.

The current operator interface is local only: no Service, public route, new VPN
or remote listener. `NODE_ID` is optional in the lab (the stable Kubernetes node
name is the fallback). `GET /status` returns node identity, capacity/allocatable
resources, node readiness and Deployment/StatefulSet desired/ready counts from
the application and optional database namespaces (`DB_NAMESPACE` may be empty
on a compute-only site). `fullApiWorkloadsReady` checks the
entire API group plus front/gateway, not just one microservice. This is NOT a
traffic readiness signal or proof of DB/auth/storage availability. Actual CPU/RAM usage needs a metrics integration. Node reports remain opt-in;
central Kubernetes inventory and CLI deployment use the one cluster immediately.

Use the existing dedicated local kubeconfig and guard. After `all-api` rollout:

```bash
kubectl -n taskforge-k3s-lab rollout status daemonset/taskforge-node-agent
kubectl -n taskforge-k3s-lab exec daemonset/taskforge-node-agent -- /node-agent status
kubectl -n taskforge-k3s-lab port-forward --address 127.0.0.1 daemonset/taskforge-node-agent 18081:8081
```

In another terminal, `curl -fsS http://127.0.0.1:18081/status` shows the exact
`resourceVersion` for each workload. An explicit local operator may POST a typed
`scale` (1..16 replicas) or `restart` action for allowlisted compute Deployments.
For example, after draining/accepting interruption manually, take the CURRENT
resourceVersion from status, not the illustrative value below:

```bash
curl -fsS -X POST http://127.0.0.1:18081/control \
  -H 'Content-Type: application/json' \
  -d '{"operation":"scale","workload":"sql-worker","replicas":2,"expectedResourceVersion":"12345"}'
```

HTTP 202 means the Kubernetes API accepted the mutation, not that rollout
completed. A conflicting revision returns 409. Verify rollout and capacity before
issuing another action. No DB, RabbitMQ, API group, systemd or host lifecycle
mutations are exposed in this version. No automatic updates, no arbitrary shell,
no generic patch input. With `SINGLE_CLUSTER=true` the agent reads its own Node
and node-filtered Pods, and requires compute workloads to match its node identity
and required placement. The old lab mode keeps its single-node guard; changing
the flag alone cannot authorize control of unpinned legacy Deployments.
The agent is a container inside K3s; systemd/bootstrap still owns recovery if K3s
itself is down. Full-API enable/disable, infrastructure changes and host upgrades
need separate explicit lifecycle and drain contracts, not individual API toggles.

For an offline DNS plan, run `kubectl -n taskforge-k3s-lab exec -i daemonset/taskforge-node-agent -- /node-agent dns-plan < input.json`, or locally `go run . dns-plan < input.json` in `services/node-agent`. Example input (documentation IPs
and fake IDs only):

```json
{
  "localNodeId": "node-a", "controllerNodeId": "node-a", "revision": 1,
  "mode": "DryRun", "hostname": "stage.example.com",
  "nodes": [
    {"id":"node-a","originIp":"192.0.2.11","fullApi":true,"enabled":true,"draining":false,"health":"Healthy"},
    {"id":"node-b","originIp":"192.0.2.12","fullApi":true,"enabled":true,"draining":false,"health":"Healthy"}
  ],
  "records": [{"id":"record-a","name":"stage.example.com","type":"A","content":"192.0.2.11","proxied":true}],
  "ownedRecordIds": {"record-a":"node-a"}
}
```

The output is a revision-tagged `add` and `removeAfterReadback` plan, or a
blocked reason. Only the future controller may use these results to write DNS;
this command has no write implementation.

## Cutover and verification

Do not stagger old and new compute protocol versions. Stop intake or drain the
old code/SQL consumers, replace Execution API and consumers together with Tasks,
Solutions and frontend, then resume intake. Existing queued jobs are picked up by
the new publisher. No EF schema changes are made here. Do not purge queues or DBs
on upgrade. Rollback must first stop new consumers/publishers and explicitly
reconcile `dispatched` rows to `queued` after checking active jobs; do not blindly
run old and new code against the same DB/broker.

Required gates: .NET build and behavior tests, EF model drift, Go test/build,
real disposable RabbitMQ redelivery and SQL provider tests, then actual shared
YSQL+RabbitMQ with two API replicas and consumers on separate logical nodes.
Simulate broker failure, duplicate publication, DB commit ambiguity, consumer
kill, no compatible profile and queue saturation. Passing the local manifest
checks does not establish those runtime guarantees.
