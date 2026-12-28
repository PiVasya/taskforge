# TaskForge — clean file-driven K3s

This branch targets **one horizontally expandable K3s cluster** with a
configuration-defined number of control-plane servers, embedded-etcd voters,
compute agents and service endpoints. `controlPlaneNode` identifies only the
initial bootstrap server; it is not a permanent leader. Compute-only nodes join
as agents and never join etcd. Application and database namespaces are exactly
`taskforge-v2` and `taskforge-v2-db`. The etcd quorum is derived from the
configured voter count (`floor(N / 2) + 1`). HA configuration requires at least
three voters; there is no configured upper node-count cap. Add one voter at a
time with a healthy quorum and a saved pre-change snapshot. The local
`promote-agent.sh --preflight` does not verify remote quorum or snapshot state.

The old `devops/cluster`, `tools/k3s` and legacy K8s deployment managers were
intentionally removed. Do not restore their reconcilers, strict
control ConfigMaps, Node Agent writers, remote enrollment orchestration or legacy
production workflows. CI/CD still builds, tests and publishes immutable images;
CI never deploys onto hosts.

## Only two K3s entrypoints

- `deploy/init-master.sh` runs only on `controlPlaneNode`, the bootstrap server.
  It installs the pinned minimal K3s server with `cluster-init:true`, creates the
  two namespaces, reconciles node labels, installs the pgEdge topology rendered
  from configured database nodes,
  renders/applies desired and then performs explicit closed-world enforcement.
  For a fresh bootstrap, `--host-only` prepares only K3s/namespaces so the other
  nodes can join; full reconcile follows after all configured control-plane
  nodes are Ready.
- `deploy/join-node.sh` runs on every other node. For `roles.controlPlane:true`
  it starts another pinned K3s server with `server:<bootstrap API>` and joins the
  same embedded etcd cluster. For `controlPlane:false` it starts `k3s-agent`.

The join script never applies TaskForge workloads. There is no node-local
Kubernetes application writer or background reconciliation service. The
SuperAdmin cluster page consumes the complete immutable image map published by
the last successful `cluster-v2` CI run. It starts a dedicated in-cluster
updater Job, runs changed application migration Jobs, then updates managed
TaskForge Deployments, DaemonSets and StatefulSets in sequence, including
`observability-api`. The updater ServiceAccount is scoped to the application
namespace and named workloads. It does not update K3s, database Pods/PVCs, or
third-party storage images. Closed-world reconciliation and host/K3s changes
still require an explicit master-script run. The configured API endpoint
remains the bootstrap server address: etcd membership is highly available, but
transparent client API failover requires a separately reviewed VIP/load
balancer and is not claimed here.

`deploy/cluster.example.json` and `deploy/images.example.json` are non-secret
examples. Copy them outside the source tree or to ignored `deploy/cluster.json`
and `deploy/images.json`, replace every placeholder and use immutable image refs.
The K3s installer download must match `k3sInstallScriptSha256`.

Host CPU steal and temperature are read by a read-only node-exporter DaemonSet on
every cluster member. Only observability can reach its metrics port; it has no
Service, Kubernetes token, host network, host PID or writable host mount.

The installer refuses an existing K3s installation without a matching local
TaskForge identity. It does not adopt, merge, reset or uninstall a live cluster.
A fresh installation is the default; conversion of an existing installation is a
separate reviewed operation.

## Closed-world boundary

The desired bundle and `inventory.json` define root resources. In
`taskforge-v2`, an unapproved stateless root is physically deleted during an
explicit master run with a server-enforced UID precondition. ReplicaSets, Pods,
Endpoints and EndpointSlices survive only through the expected owner/controller
relationship. Unknown kinds block mutation. Secrets, PVC/PV, StatefulSets and
other stateful/sensitive objects are never automatically deleted.

`taskforge-v2-db` is never pruned by this generic enforcer. Only
`deploy/database/manage.py` owns its pgEdge installation, rendered from the
configured database nodes.
`kube-system` is checked against `deploy/system/allowlist.json`; system resources
are not automatically deleted. K3s system resources are expected and are not
TaskForge garbage. Traefik, ServiceLB and metrics-server are disabled; CoreDNS,
CNI and required storage components remain explicit.

This is enforce-on-explicit-run, not a claim that a root/cluster-admin can never
write between runs. Do not add a background pruner or a new control-plane database.

## WireGuard full mesh

`deploy/mesh/mesh.py` manages a full mesh for N nodes:

1. The first node runs `init`.
2. A new node runs `join`; it generates its own key pair and sends only a public
   join request over authenticated SSH.
3. The coordinator explicitly runs `approve NAME`.
4. The coordinator increments the registry generation and distributes it to every
   approved node. Each node renders every other node as a WireGuard peer.
5. An offline node is reported as a failed distribution; rerun `distribute` there
   or run `sync` on that node. Never claim complete distribution after a failure.

Private keys never enter requests, registries, logs or other hosts. AllowedIPs are
only peer VPN `/32` addresses, never a default route. The coordinator distributes
configuration but does not relay traffic. NAT keepalive is opt-in. Two isolated
NAT-only nodes without reachable endpoints cannot magically form a direct link;
provide a reachable endpoint or a separately reviewed relay.

## Database and object storage

The target is one separate pgEdge/PostgreSQL primary per configured database
node, `instances=1`, connected by Spock full mesh. Each full-API node uses its
matching local primary Service. Do not simplify this to one PostgreSQL or a
Patroni failover cluster. PostgreSQL/Spock is separate from the K3s embedded etcd
control plane and does not store application data in etcd.

SeaweedFS is pinned to 4.56. There are three independent persistent stores and
three native filer.sync pairs. RabbitMQ remains one persistent member on the
storage node. PVC identity and data are protected from ordinary stateless prune.
Any backup/restore/import or topology change is a separate reviewed operation.

## Effective node roles

Configuration preserves the operator's roles and `computeReplicas`. Rendering
uses effective roles:

- full API = `fullApi && enabled && !draining`;
- compute = `compute && enabled && !draining`.

Disabling/draining removes rendered node workloads instead of leaving permanent
zero-replica garbage. Database topology is not automatically drained or deleted.

## Data ownership

- Education owns course maps, groups, access and education structure.
- Tasks owns all five assignment definitions, typed grading specifications, SQL
  datasets and test/math grading; it must not store user attempts.
- Solutions owns user attempts, reviews, quotas, leaderboard, rating and the
  durable admin solution event feed.
- Execution owns technical execution jobs, not submission history.

The Russian-language exam catalog and training bots are retired. Keep all five
ordinary assignment types, course maps/notes, support and account integrations.
There is no Ownership V2 relay/backfill/shadow attempt table.

The committed `ConsolidateAttempts` migrations are already present. Verify real
EF model drift with the pinned .NET 10 SDK and generate new migrations only for
new model changes. Never hand-edit generated active migrations or snapshots as a
substitute for `dotnet-ef`. Dedicated migration Jobs apply pending migrations.

## Security and compatibility rules

- Do not restore the retired LLM/agent/assistant UI, worker or providers.
- Keep deterministic account analysis independent of browser automation.
- SQL student execution stays in the Go/CGO sandbox and never runs against
  TaskForge service databases. Immutable SQL runtime profiles must not change
  identity on rebuild.
- User code must pass code-analyzer and exact-source RSA attestation before
  runner execution; fail closed. Preserve per-runner isolation, process cleanup,
  security policy and public/private key separation.
- Browser API rejects arbitrary URLs, protects writable sessions and enforces
  same-origin restrictions and controlled routes.
- Role ranks: SuperAdmin > Admin > Editor/LearningEditor > Minecraft > User.
  Only strictly lower roles may be granted/revoked; SuperAdmin cannot be assigned
  through the public administrative API.
- Public JSON graph exports use schema v5; private verification data stays in the
  checks scope.
- Minecraft recovery remains fail-closed on unknown/unlinked accounts. Preserve
  idempotent charges, exact UUID ownership, single-choice offers and user-level
  shared balances. Minecraft workload is paused unless explicitly enabled.
- Keep safe diagnostics enabled by default. Do not log tokens, passwords, raw
  link codes, private answers or full item payloads. Diagnostics are metadata-only:
  no raw paths, query values, headers, bodies, source text or exception messages.
- 1C is retired; never restore its runner or dispatch routes.

## Tests and handoff

`scripts/tests/repository-k3s.sh` validates source/CI boundaries and executes real
renderer/mesh/enforce/pgEdge unit contracts. `--tooling` adds retained disposable
fixture tests. Existing .NET, React, Go, SQL, Redis, gateway, SeaweedFS and pgEdge
CI jobs remain release gates. Missing infrastructure is not a successful test;
mocks do not prove live K3s behavior. No test command authorizes live mutation.

Supply a downloadable patch/archive and concise commands. Do not commit or push
without an explicit user request. Do not modify `Планы.txt`; it is user-authored.
See `deploy/README.md` for the actual operator workflow.
