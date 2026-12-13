# TaskForge — one K3s cluster

This branch targets **one Kubernetes cluster** with one API, one scheduler and
one application namespace across the physical nodes. `devops/cluster/` is the
operator entrypoint and exports the deployment package for `taskforge-deploy`.
Full-API nodes receive the entire API/frontend/gateway set; compute nodes share
the same service discovery and RabbitMQ queues. Three independent K3s clusters
are NOT the target architecture. The RF1 local lab remains a development fixture.
This does not migrate the old production environment or its PostgreSQL data.
Do not reintroduce retired production/dev Compose deployment scripts or depend on
old `develop` workflows. Keep runtime source, docs and security controls for the
K3s application and its explicit local lab. No automatic deployment from CI.

## Independent installation boundary

Treat this as a new project, not an upgrade of a running TaskForge. Install
only the new isolated namespaces and newly generated credentials. Never read
legacy configuration/secrets, contact the old application, use old DB/queue/
S3 endpoints, stop old containers, copy old volumes, or perform automatic
imports or cutover. The only possible future connection is an explicitly
requested, separately reviewed offline data transfer. The installed system
must be usable without that transfer. Binary objects are stored outside SQL;
any future import of their metadata must also have a deliberate object policy.

The Fedora lab uses SeaweedFS 4.56 (mini, a single local PVC, authenticated S3),
with independent `s3-credentials.env`, S3-only service and data-plane checks.
The legacy storage service is not a dependency, and no existing host resources
are cleaned up. `infrastructure/k8s/taskforge-yugabyte/cluster/` owns the
single-cluster RF3 configuration and database transition tools.
`distributed/` is retained ONLY to inspect/maintain the already running
three-cluster Yugabyte universe during transition. Never use it to create the
target topology and never run the RF1 installer against that universe.
Existing independent K3s installations cannot be joined by overwriting their
configuration. Bootstrap must refuse existing state, PVCs and unknown cluster
identity. A reviewed backup/restore and host transition precede live conversion.

## Data ownership

- **Education** owns course maps, groups, access and education structure.
- **Tasks** owns all five assignment definitions, typed grading specifications,
  SQL datasets and test/math grading. It **must not store user attempts**.
- **Solutions** owns user attempts for code, SQL, image, test and math; reviews,
  quotas, leaderboard, rating and one durable admin solution event feed.
- **Execution** owns technical execution jobs, not submission history.

The separate Russian-language exam catalog and its training bots are retired.
Do not restore their services, seed content, routes, databases or images. Keep
all five ordinary assignment types, course maps, course notes, support and
account integrations.

There is no Ownership V2 relay, backfill, shadow attempt table or duplicate
owner. The K3s namespace, databases and credentials are isolated.

## Required migration checks before deployment

The Tasks and Solutions `ConsolidateAttempts` migrations are already committed.
On a machine with .NET 10 SDK verify actual EF model drift:

```bash
python3 scripts/ci/check-database-table-ownership.py
python3 scripts/ci/check-ef-migrations.py --targets assignment,solutions,education
```

Generate new migrations only for new model changes. Keep existing databases;
never reset the populated local lab. Dedicated migration Jobs apply pending migrations.

Never hand-edit generated active EF migrations or ModelSnapshot files as a
substitute for EF generation. The canceled, unapplied sandbox staging migration
pairs may be removed together with their snapshots; applied migration history
must never be rewritten. The pinned dotnet-ef CLI is in `.config/dotnet-tools.json`.

## Security and compatibility rules

- Do not restore the retired LLM/agent/assistant UI, worker or providers.
  Keep deterministic account analysis independent of browser automation.
- Keep SQL student execution in the Go/CGO sandbox and never run submitted SQL
  against TaskForge service databases. Immutable SQL runtime profiles must not
  change identity on rebuild.
- User-submitted code must pass code-analyzer and exact-source RSA attestation
  before any runner execution; fail closed. Preserve per-runner resource isolation,
  process cleanup, security policy and public/private key separation.
- Browser API must reject arbitrary URLs, protect writable sessions with a
  user access token, enforce same-origin restrictions and use controlled routes.
- Role ranks: SuperAdmin > Admin > Editor/LearningEditor > Minecraft > User.
  Only strictly lower roles may be granted or revoked; SuperAdmin cannot be
  assigned via the public administrative API.
- Public JSON graph exports use schema v5. Keep typed definition fields
  (`code-test`, `sql-test`, `image-test`, `test`, `math`) and SQL datasets;
  private verification data must be emitted only in the checks scope.
- Keep Minecraft item/death recovery fail-closed on unknown or unlinked
  accounts; preserve idempotent charges, exact UUID ownership, single-choice
  offers and user-level shared balances. Keep only the supported plugins.
- Keep all existing safe diagnostic logging enabled by default in build and
  deployment, including Production. Do not force `TASKFORGE_DEBUG_LOGS=0`
  unless the operator explicitly requests quiet logging. Minecraft is temporarily
  paused in the unified cluster; its legacy raw logger stays off if explicitly
  re-enabled. Preserve its database and integration code.
- Do not log tokens, raw link codes, passwords, user-submitted private answers
  or full item payloads. Diagnostics must be metadata-only: no raw paths, query values, headers, request/response bodies, source text or exception messages. Retain bounded counts, status, duration and server-generated trace IDs.

## Tests and scope

- Behavior tests must exercise production implementation, not grep specific
  method names. Structural checks are allowed for ownership, Docker, workflow
  and migration boundaries; they are not evidence of runtime correctness.
- `scripts/tests/repository.sh` checks source/CI architecture and generated manifests;
  `--tooling` adds regression tests for deployment and migration utilities.
  `scripts/tests/fast.sh` adds actual EF model drift, all .NET services, frontend models and Go;
  `scripts/tests/all.sh` adds React interactions/build, runner/analyzer tests and
  disposable Redis, YugabyteDB, SQL-provider, Nginx and S3 integrations. The S3
  smoke retains its disposable GitHub Actions runner restriction; a local full
  run reports that gate as blocked. Missing
  infrastructure is not a successful test; optional integrations explicitly skip,
  and required integration gates reject empty/skipped runs. A successful mock test
  does **not** prove real YSQL or K3s end-to-end behavior. Coverage is diagnostic,
  not a substitute for assertions or an arbitrary global release percentage.
- Keep source security checks and real integration tests where applicable.
  The `core` K3s profile does not deploy language runner containers; their
  sandbox security must be verified separately before enabling them. The `all-api`
  local profile deploys the analyzer, six language runners, execution worker,
  image analyzer and SQL worker with SQLite, dedicated PostgreSQL and MySQL sandbox providers with split RSA secrets and scoped network
  policies. It runs live signed/unsigned execution and selected network
  isolation checks; it is not evidence of full sandbox safety or production
  readiness. All three SQL profiles must be ready in `all-api`. 1C is retired; never restore its runner or dispatch routes.
- Do not add release notes, historical stage summaries or extra installation
  wrappers to this root. User-authored `Планы.txt` is not a generated artifact.

For the unified cluster use `devops/cluster/tf`; see
`docs/operations/SINGLE_CLUSTER_RU.md`. Keep a single persisted cluster config
and kubeconfig; do not loop through independent contexts to deploy the same app.
The deploy package must not require application source or build images on nodes.

For an explicitly requested single-node Fedora development lab, use
`infrastructure/k8s/taskforge-yugabyte/local/install-fedora.sh`.
`--images local` builds the current
checkout (default); `--images ghcr` uses only source-compatible SHA tags from
successful branch CI publishing jobs, reusing unchanged image releases. Never
silently deploy mutable branch tags, stale source images, or bypass a missing
release by building in GHCR mode. Both modes use the same local lab and checks.
It retains existing Docker and K3s state,
checks live Pod/Service/DNS traffic before YugabyteDB, and only reconciles the
validated cni0 binding. Do not remove unrelated host firewall or VPN rules.

See `docs/README.md`, `docs/architecture/TASK_DATA_OWNERSHIP.md`,
`docs/operations/README_K3S_BRANCH.md` and `docs/testing/README.md`.
