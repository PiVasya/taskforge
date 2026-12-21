# Password changes and session revocation

Identity maintains an authoritative Redis session registry. Every session belongs
to a random account generation. Access validation, refresh rotation and changes
to remember-me state atomically check the session and the current generation.
Logout deletes one session. Password recovery and profile password changes replace
the account generation, invalidating all earlier sessions without a Redis scan.

Session keys use `tf:auth:session:v2:{userId}:sessionId`; the generation key is
`tf:auth:generation:v2:{userId}`. The braces keep each account's Lua operations in
one Redis Cluster slot. Session values contain the generation and a refresh-token
digest, never the raw token. Generations do not expire. If a generation disappears,
existing sessions fail closed and the next login creates a fresh random value.

## Concurrency and failure handling

Login holds the account's SQL row lock from fresh password verification through
session creation and commit. Both password-changing paths take the same lock.
They revoke the account's sessions **before** updating the password in SQL. A
delayed login that read the old hash before recovery cannot issue a usable new
session after recovery. Updating a legacy hash format at login preserves other
sessions because the password itself has not changed.

If Redis cannot confirm revocation, the password is not changed. If SQL fails
after successful revocation, existing sessions stay revoked while the old password
remains in the database; a new login is still possible. Recovery grants remain
single-use, so interrupted recovery requires a fresh challenge. No distributed
SQL/Redis transaction or expiring application lock is assumed.

Revocation applies to subsequent authorization checks on every API and Browser
API. It does not roll back an already authorized request or force-close another
client's established stream/terminal process. The initiating browser clears its
local session and announces logout to its other tabs after a successful profile
password change. The server remains the authority for other devices.

## Deployment and validation

Deploy Identity, every API containing request-security middleware, Browser API
and the matching frontend together. Existing v1 sessions require a new login once;
mixed old/new API security implementations are not a supported rollout state.
No EF schema migration, signing-key rotation, database reset or Redis flush is
required. Old session keys expire naturally. Do not roll back to the old security
implementation while its old session keys can still be accepted.

`scripts/tests/stateful-api.sh` runs real HTTP password recovery/change, login
races, failed SQL writes and failed revocation against disposable PostgreSQL and
Redis. It rejects skipped integration tests. `scripts/tests/redis.sh` additionally
checks atomic refresh/remember races, revocation across requests and the loss of
a generation key. Per-API tests exercise the production request middleware.
These gates do not prove live multi-server Redis/pgEdge replication or failover behavior.
