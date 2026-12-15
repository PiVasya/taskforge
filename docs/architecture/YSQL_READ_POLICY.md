# YSQL read and write consistency

Scope: unified K3s / YugabyteDB RF3. Reviewed display operations now use transaction-local follower reads in unified K3s.
Unclassified operations remain STRONG until classified. This is not a strict replica-locality guarantee.

## Policy

* STRONG: writes and reads that determine a durable write, lock, uniqueness,
  authorization/session validity, idempotency, job claim or a committed result.
  The existing default YSQL transaction semantics remain unchanged.
* STALE-30: only reviewed read-only display/catalog operations, up to 30 seconds
  behind. Course/assignment access is explicitly permitted to use this policy;
  account blocking, role authority, session revocation and sensitive scopes are not.
* LOCAL-ATOMIC: tasks/top quota reads, refills, reservations and refunds are Redis
  Lua operations on the originating node, not YSQL follower reads.

The classification concerns individual operations and their purpose, not HTTP
verbs. In particular, GET /api/leaderboard charges energy; a POST requesting
metadata may only read. Do not mix stale and strong decisions in one read-only
transaction. A request involving both policies must split its SQL work, retain
its security gate and not move its writes or locks into the read-only transaction.

## Reviewed user-path inventory

Ordinary display data should use STALE-30, including *educational* access
and progression decisions. Freshness is required for actual authority, not for
rendering a course, an assignment or a button. Shared helpers which also serve
mutation paths default to STRONG; display callers propagate `displayOnly=true`
explicitly. This is intentionally not a global follower-read GUC or a blanket
GET rule.

| Owner | STALE-30 display paths | STRONG exceptions |
|---|---|---|
| Education | Catalog, detail, learner group list; internal metadata, tree, map, map meta, access single/batch, submission-context (display mode), group membership (display mode) | Course/group mutations; private membership administration; edit-authority and authoring |
| Tasks | Assignment lists/tree for learners, learning-map including stream/delta, runtime-meta, solve and five typed runtime paths, publication pointer for public SQL content, progression, historical attempt lists, analytics and activity statistics | Current editor authority and confidential test/spec material; submission/judge contracts, active attempts, limits, grading, publication, transfers and imports; the changed-assignment verdict check in a map delta |
| Identity | Own profile and UI preferences; course access-level snapshot on display requests (one UNION ALL query) | Login, registration, sessions, bans, revocation, actual role authority, private/public-profile visibility and account lifecycle; user summaries shared with privacy-sensitive consumers |
| Solutions | History lists/metadata including legacy streaming, own image history, rating, badges, public and activity statistics, attempt search with display flag, analytics | Live verdict/detail/ownership checks, quota admission, attempt start/finish, locks, worker and rating mutations, durable event replay |
| Notifications | Own notification list | Other-user administrative reads and mutations |
| Observability / Support | Historical activity and analytics aggregates | Live support conversations, delivery/dispatch and cluster control |
| Execution / Files / AI | No blanket conversion | Runtime lease/claim/status, file authorization, operational account actions; unreviewed read paths remain strong until separately classified |

A stale educational permission is not a grant to read hidden grading checks or
to execute a write. The `/edit-authority` path evaluates current course ownership
and current Identity roles without fetching the entire course graph. Mutation
paths no longer accept a positive cached map projection as authorization.
Historical map reads bypass the additional mutable snapshot TTL in RF3; existing
projection tokens remain diff/replay baselines. Immutable public SQL versions can
still be cached by version ID. Read transactions materialize local database data
before making downstream HTTP requests. Separate services/batches do not share
one global historical timestamp.

Energy remains LOCAL-ATOMIC in independent node Redis instances. The obsolete
`UserQuotaBuckets` migration is not changed by this patch. No new schema or data
migration is required.

## Gate for enabling STALE-30

YSQL's `yb_read_from_followers` and `yb_follower_read_staleness_ms` apply to
read-only transactions. For the pinned 2026.1.2 version verify the actual binary,
GUCs and flags. The RF1 smoke is not evidence that the RF3 tablet served a local
read. `internalTrafficPolicy: Local` controls the first TCP connection only.

YugabyteDB documents that a follower read rejected for insufficient safe time
can retry on a leader. Waiting for safe time with
`ysql_follower_reads_avoid_waiting_for_safe_time=false` can reduce that behavior,
but it does not by itself prove a no-remote-replica guarantee across failures.
Do not enable it globally or on the pool; do not claim remote fallback is forbidden
without fault-injection evidence. References:
https://docs.yugabyte.com/stable/explore/ysql-language-features/going-beyond-sql/follower-reads/

For acceptance on the real RF3 cluster: verify local TServer Service endpoints and every tablet replica
placement; inspect per-TServer RPCs and traffic while reading normally, while
local safe time is behind and while the local tablet replica is unavailable.
Prove local wait/timeout/error rather than a remote leader retry. Compare values
against a strong read, including the permitted course-access change window.
Verify connection reuse (same Npgsql pooled physical connection) after COMMIT,
ROLLBACK and cancellation; transaction-local follower settings must not leak.
The implementation uses bounded read-only transactions; the unified manifest enables
Database__DisplayFollowerReads. Setting it false restores strong reads. Deployment
reconciles the runtime safe-time flag without touching Helm values or data. After
a TServer restart, run `tf database-read-policy` again. Runtime flags are not
persistent across restarts. A local-only failure guarantee and latency targets remain
live acceptance checks, not properties established by the source or RF1 tests.
Browser page-view telemetry is now best-effort, queued in bounded node-local memory;
202 acknowledges enqueue, not durable storage. Shutdown drains within its deadline;
a crash or failed database write may lose telemetry. Durable business events are unchanged.

A minimal GUC scope probe for an isolated YSQL session (not a locality test):

```sql
SHOW yb_read_from_followers;
SHOW yb_follower_read_staleness_ms;
BEGIN TRANSACTION READ ONLY;
SET LOCAL yb_follower_read_staleness_ms = 30000;
SET LOCAL yb_read_from_followers = true;
SHOW transaction_read_only;
SHOW yb_read_from_followers;
SHOW yb_follower_read_staleness_ms;
COMMIT;
SHOW yb_read_from_followers;
SHOW yb_follower_read_staleness_ms;
BEGIN TRANSACTION READ ONLY;
SET LOCAL yb_follower_read_staleness_ms = 30000;
SET LOCAL yb_read_from_followers = true;
ROLLBACK;
SHOW yb_read_from_followers;
SHOW yb_follower_read_staleness_ms;
```

Expected: the initial follower setting is off on the unchanged strong path;
inside the read-only transaction it is on, staleness 30000; after both COMMIT
and ROLLBACK settings return to their initial values. Do not equate this with
proof of local reads or of pooled physical connection reuse.
