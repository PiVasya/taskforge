# YSQL read and write consistency

Scope: unified K3s / YugabyteDB RF3. Reviewed display operations now use transaction-local follower reads in unified K3s.
Default for every unclassified operation: STRONG. This is not a strict replica-locality guarantee.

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

| Owner | Operation / source | Target policy | Current policy / reason |
|---|---|---|---|
| Education | `CoursesEndpoints`: GET `/api/courses`, GET `/api/courses/{id}`; `CourseMapEndpoints`: display course map | STALE-30 for public/display data | STALE-30 for catalog and course detail; other map paths remain STRONG |
| Education | `InternalEndpoints`: course `/metadata`, `/tree`, `/map`, `/map/meta`, `/access/{userId}`, batch `/access`, `/submission-context/{userId}` | STALE-30 for course/access snapshot only; STRONG for security-critical account/role or write decisions | STALE-30 only on explicit internal displayOnly requests; default STRONG |
| Education | Course/group ownership changes, visibility changes, import-ensure and lifecycle operations | STRONG | STRONG; writes, validation and constraints |
| Tasks | `AssignmentsEndpoints`: course assignments/tree, learning-map display and course-progress | STALE-30 for display and progress | STALE-30 for reviewed progress and learning-map evaluation SQL; live stream and recovery cursor remain STRONG |
| Tasks | Published code, SQL, image, test and math definitions; internal assignment `/summaries`, `/judge-spec` and code/SQL `/solution-contract/{userId}` | STALE-30 for published immutable specification and permitted access; STRONG for publication/authoring and version binding used by durable execution | STRONG; do not expose hidden checks or stale unpublished authoring state |
| Tasks | `/api/internal/assignments/{assignmentId}/access/{userId}` | STALE-30 for course/task permission only | STRONG; account security remains separate |
| Tasks | Grading test/math, graph import/transfer/operation journals, assignment edits, SQL publication | STRONG | STRONG; durable attempt and version consistency |
| Solutions | `LeaderboardEndpoints`: GET `/api/leaderboard` | STALE-30 for rating display SQL, LOCAL-ATOMIC for energy, STRONG for auth | STALE-30 rating/badge display; LOCAL-ATOMIC top on unified nodes |
| Solutions | `QuotasEndpoints`: GET `/api/me/quotas`, `/api/quotas`; internal consume/refund | LOCAL-ATOMIC | NodeRedis for both buckets in unified and RF1 manifests; no database fallback |
| Solutions | `SubmissionsEndpoints`: GET `/api/me/solutions`, history details; internal `/solved-assignments`, `/public-statistics`, `/activity-summary`, analytics | STALE-30 for display-only history/progress/stats | STALE-30 history list/metadata and explicit display-only solved lookup; other reads STRONG |
| Solutions | Code/SQL check and result paths, compiler launch, image result persistence, test/math attempt start/finish; `TaskAttemptOwnershipEndpoints` active/start, attempt-limit reads | STRONG for DB admission, attempts, receipts, results and outbox; LOCAL-ATOMIC energy where applicable | STRONG DB and local Redis quota; no stale attempt count |
| Solutions | Worker verdict callbacks, result waiting, admin solution feed, replay/Last-Event-ID and rating worker claim/dirty writes | STRONG | STRONG; result must be committed before notification; no stale replay |
| Identity | `ProfileEndpoints`: public profile, activity-summary, display-only settings `/api/me/ui-settings`; internal summaries for display | STALE-30 for display fields only | STALE-30 UI settings row after STRONG user validation; other profile reads STRONG |
| Identity | `/api/auth/session`, register/login/refresh/remember/logout, password reset, account blocks, roles, `/api/internal/users/access-levels`, account lifecycle | STRONG | STRONG; revoked security authority must not be accepted |
| Execution | Job creation/dedup/lease/status and worker callback, SQL preview, compiler session authority | STRONG | STRONG; no changes to runner authentication or sandbox |
| All owners | Files authorization, integrations, support, notifications, admin mutations, durable events, migrations and unreviewed queries | STRONG | STRONG default; review display subsets before enabling stale |

No new news API is introduced. If a news display path exists or is later added,
its public read-only payload is a STALE-30 candidate, not an exception for writes.
No cross-owner SQL is introduced. The runtime EF model and SQL energy paths
no longer contain `UserQuotaBuckets`; RF1 uses an ephemeral energy Redis too.
Generate the drop through pinned EF tooling; do not edit migration history.
Apply the destructive migration only after the Redis-only code replaces all
old consumers, including the RF1 lab. Keep the shared Redis for unrelated consumers.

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
