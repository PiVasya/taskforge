# Cluster control — mode A

Each physical site runs an independent K3s and one trusted Node Agent. API sites
have the complete API set. Compute-only sites do not receive public DNS records.
All inter-site service connectivity uses the existing private VPN. No global
Kubernetes control plane, additional broker, automatic leader election or update
mechanism is introduced. The DNS controller is only the manually appointed agent;
it does not forward user traffic or distribute compute jobs.

## Schema prerequisite

Before rebuilding Observability, generate the migration on a machine with the
.NET 10 SDK and the repository EF tool. The new tables belong to Observability.
Generated migrations and snapshots are intentionally not hand-authored.

```bash
bash scripts/generate-migrations.sh ClusterControl observability
python3 scripts/ci/refresh-database-table-ownership.py observability
python3 scripts/ci/check-database-table-ownership.py
python3 scripts/ci/check-ef-migrations.py --targets observability
```

Review the generated migration: it must add only the three cluster control tables
and their constraints/indexes, not drop existing data. The registry feature is
opt-in with `ClusterControl__Enabled=true`. No database reset is required.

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
| `NODE_ID` | Explicit stable physical site identity matching registry |
| `CLUSTER_CONTROL_URLS` | Comma-separated private Observability origins, e.g. local `http://observability-api:8080` or operator-provisioned VPN endpoints. No public hostname. |
| `CLUSTER_AGENT_TOKEN_FILE` | Path to projected `agent-token` Secret |
| `CLUSTER_TRAFFIC_PROBES` | `true` enables the fixed local full-API readiness probe set |

For the isolated lab, `taskforge-node-agent-cluster` is an optional ConfigMap
and Secret in the lab namespace. Provision them using the existing explicit lab
KUBECONFIG; the generated manifests do not create credentials or grant public
network access. Without enrollment the local agent continues to work normally.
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

## Still required before distributed production

- Generate and test the EF migration, validate full API/auth against a real shared
  Redis and YugabyteDB, and run end-to-end Cloudflare staging failure scenarios.
- Distributed site deployment / VPN provisioning, remote workload commands via
  authenticated topology control, and independent cross-site evidence for
  removal of an unreachable origin. Unknown currently preserves the record.
- Durable DNS mutation audit (agent logs record confirmed mutations; DB audit
  records operator configuration changes).
- Finish the RabbitMQ migration for all language/image/analyzer pools; existing
  isolated HTTP runtimes remain and interactive sessions need owner routing.
