# SQL task runtime implementation (Go, r59)

Base: user-provided develop(212), not an older intermediate SQL patch. The user
created Tasks, Execution and Solutions `AddSqlDomain` migrations. The repository also
contains the user-generated 2026-09-23 `RemoveAssignmentDifficulty`,
`RemoveQuizDifficulty` and `AddRoleHierarchy` migrations and their EF snapshot updates.
Existing migration history remains user-owned and must not be rewritten. Active CI no
longer freezes Domain/Data/migration files by checksum: `scripts/ci/check-ef-migrations.py`
asks EF Core whether each DbContext has pending model changes and fails when a model
change is not represented by a committed migration. `scripts/ci/check-sql-runtime.py`
keeps SQL-specific runtime, isolation, worker and CI invariants. The authoritative limitations
and verification requirements are in `docs/operations/K3S_CI_RUNBOOK.md`.

## End-to-end paths implemented

Tasks owns datasets, immutable dataset versions, engine profiles, versioned SQL
assignment specifications, dataset validation and expected-artifact receipts. SQL
catalog/edit APIs enforce the existing editor/admin policy and dataset ownership.
The learner DTO contains schema/seed/starter and supported profiles, not reference
SQL or expected artifacts. The private judge binding identifies the exact published
specification and profile. Existing Assignment.TestsJson is not used by SQL.

Publication schedules durable `sql-materialize` jobs. Each enabled target must have
a successful validation receipt and an expected artifact before publish is allowed.
The reference runs on clean disposable sandboxes twice to reject detected
nondeterminism; this is a useful check, not a mathematical determinism proof.
Dataset materialization keys and assignment-specific expected keys are distinct.
A shared dataset does not make two assignments share expected answers.

Execution owns durable jobs, capability-aware SQL claims, exact-profile routing,
worker leases, requeue and completion delivery. The existing code claim/reaper and
completion paths explicitly exclude SQL jobs. RabbitMQ delivers durable job IDs
to competing consumers subscribed to the exact runtime fingerprint. No worker
registration or idle claim polling is used. See `docs/operations/distributed-compute-and-node-agent.md`. Completion ACK retry does
not rerun successful student SQL. Terminal graded delivery is retried durably.

Solutions uses the existing SolutionSubmission, access, quota, rating-dirty and
progression path. Check pins the specification and runtime profile, uses a stable
request id, and a Preparing submission acts as a recoverable enqueue outbox. Run
has no submission, grade or task-energy charge. Technical failure refunds a charged
check under the existing quota policy. A preview never receives expected/reference
content. Existing source text storage is reused; SQL is a distinct task/job kind.

The frontend contains a dataset picker and version editor, tables/columns, portable
types, primary/foreign keys, unique indexes, defaults and seed grid. Assignment
editing supports modes, engines, reference/starter overrides, validation and publish.
The solve page has Monaco SQL, engine choice, Run/Check, result/schema/data snapshots
and standard submission history. Every Run starts from the initial dataset; this is
not a persistent SQL console. Check emits normal submit analytics, Run is separate.
Fresh graph export is version 5 with shared datasets[]. Legacy 3/4 remain accepted.
Private checks are exported only when checks are selected. The first revision of a SQL
assignment is published automatically only after every enabled engine has validated the
dataset and expected artifact. Later imported/editor revisions stay as drafts and still
require explicit publication, so an existing published task is never replaced silently.

## Runtime and execution boundary

One Go sql-worker registers PostgreSQL, MySQL and SQLite adapters. The coordinator
and isolated helper are one executable with native client libraries via CGO.
Read GO_RUNTIME.md for the concrete security, build and lifecycle contract. PostgreSQL/MySQL
are long-lived separate sandbox servers. They are NOT the TaskForge/Patroni database.
Each attempt leases a disposable database and narrowly scoped account. SQLite uses
a disposable file and a restricted child process. There is no new server/container
per attempt and no rollback-based reuse of dirty state.

PostgreSQL uses an immutable template database. SQLite uses an immutable small file.
MySQL uses validated logical DDL/seed materialization replay; it does not claim to
have PostgreSQL-style template cloning. READY acquisition can make at most one cold
sandbox; pool refill runs separately. Idle READY/golden caches are bounded/evicted;
cleanup failures quarantine a sandbox rather than returning it to READY. Namespace
and marker checks restrict startup cleanup to the dedicated runtime.

Result, state and canonical-schema comparison are implemented, including nulls,
ordering/duplicates/numeric tolerance settings, selected state tables, per-engine
overrides and multi-statement scripts. Preview snapshots describe post-script state,
including safe partial-error snapshots where inspection remains possible.

The normal database profile deliberately rejects account administration, explicit
transaction control, temporary-table administration, extension loading and unsupported
advanced schema objects. CREATE/ALTER/DROP TABLE and normal DML/index/view operations
are supported within the restricted profile. PostgreSQL/MySQL exercises also accept a
bounded CREATE DATABASE / DROP DATABASE lifecycle. Those commands are virtualized in
the per-attempt TaskForge namespace and graded as logical database state/operations;
the learner connection never receives server-wide CREATEDB/CREATE/DROP privileges.
SQLite continues to reject CREATE/DROP DATABASE. The schema inspector fails closed for
features it cannot represent safely; it does not silently certify an arbitrary
vendor-specific schema. This is not a full DBA, stored-procedure, trigger, plugin or
transaction-course environment.

The query child opens only its sandbox connection/file before applying seccomp,
resource limits and engine authorization. It has no TaskForge credential or Docker
socket. Network creation and new filesystem opens are then denied. SQLite authorizer
blocks ATTACH and unsafe PRAGMA/extension/file operations. Wall-clock cancellation,
statement/result/byte/connection/concurrency limits and container memory/CPU limits
bound work. Whole-engine limits do not provide per-database cgroup isolation;
co-located untrusted attempts still share an engine failure domain. This residual
risk requires the real security/load gate and capacity planning before public use.

## Profiles, failover and cache

Profiles are immutable runtime records. They include the exact engine version,
server image digest (or an embedded-engine component digest), adapter version,
engine-specific native client identity, execution-semantics version and settings.
The sql-worker executable/build fingerprint is retained only for health/log
diagnostics and MUST NOT enter a profile fingerprint.

Published jobs still carry the exact historical profile fingerprint; that fingerprint is never
rewritten. Tasks API computes a separate deterministic compatibility relation over immutable
profiles. Workers advertise compatible historical fingerprints as aliases, and Registry.Acquire
returns the exact historical profile to the verifier. The actual runtime is logged when an alias
is used. The legacy go-native-v1 bridge recognizes the known old shape; SQLite verifies its
former executor-derived RuntimeDigest against `sha256(executorFingerprint)`. Python profiles
are never aliased as Go profiles.

Compatibility is release-family based: MySQL 8.4.x, PostgreSQL releases within the same major
(10 or newer; the current adapter supports 18), and SQLite 3.x releases within the same minor.
Exact engine/image/client digests and client library versions are provenance, not compatibility
boundaries. PostgreSQL's redundant server version number and build banner are normalized only
when consistent with the reported release. Adapter, settings schema, execution semantics and
all remaining SQL settings (including collation, SQL mode, timezone, Unicode version and SQLite
compile options) still have to match, subject to the existing directional v2-to-v1 and legacy
Unicode bridges. This avoids stranding published jobs after patch/build updates. It is an
operational compatibility policy, not proof of bit-for-bit execution equivalence: patch releases
can change SQL behavior, so exercise actual published tasks when upgrading. Sandbox isolation,
resource limits, immutable artifacts and result verification are unchanged.

Logical datasets/specs/expected receipts are business data. GOLDEN/READY/sandbox
state is local disposable cache in separate tmpfs mounts. Deleting all runtime
caches does not delete datasets or grading history; caches are reconstructed.
No SQL sandbox data is copied during Patroni/Cloudflare switching.

r59 runs SQL on the current full Primary. A/B support that role. C remains lite and
has no SQL engines; when C is Primary the ordinary site can work but SQL execution
is unavailable. Active-active A+B execution and engine sharding are future work.
SQL health is optional/degraded, not a condition for changing Primary or proving
public HTTPS. SQL startup/stop runs outside the HA/edge reconciliation thread.

## Explicitly not certified or included

For runtime checks see `docs/operations/K3S_CI_RUNBOOK.md`. Do not turn
source inspection, SQLite checks or mocked HA tests into a claim that PostgreSQL,
MySQL, browser E2E, production .NET or live failover passed.

Full-instance/COW providers, SQL Server/MariaDB adapters, persistent editor sessions,
active-active execution, a SQL metrics dashboard and full 100-concurrent HTTP end-to-
end load certification are not part of this candidate. Normal database sandboxes
use the provider-neutral adapter contract; they do not implement those future
physical snapshot providers. The original handoff remains the acceptance checklist,
not evidence that every item has already passed.
