# SQL runtime in the clean K3s cluster

All-api includes SQLite, PostgreSQL and MySQL. SQLite runs inside sql-worker;
PostgreSQL and MySQL are independent educational sandbox Deployments and internal
ClusterIP Services, never the application's pgEdge/Spock databases. Database
primary count follows the configured database nodes.
The full runtime refuses to be ready until all three SQL providers register
working engine profiles.

`deploy/cluster.example.json` contains the immutable `sqlImages` identity.
PostgreSQL and MySQL must use reviewed SHA-256 digests. Do not change existing
pins without controlled profile and dataset validation. `deploy/secrets.py`
creates separate educational SQL credentials on the explicit master run; it does
not print values or rotate an existing different Secret implicitly.

The student engines use private networking and bounded disposable engine data.
They are not persistent business storage: application databases, assignment
definitions, attempts and datasets are not reset when a provider restarts. Engine
pools materialize from stored definitions. The normal master reconcile applies
the reviewed desired resources without deleting business PVCs or Secrets.

Worker limits are configured in `deploy/runtime/runtime.mjs`. Application SQL
runtime options are validated by the Go worker; default execution timeout is
5 seconds (hard maximum 10), with at most 1000 result rows, 200 preview rows,
1 MiB result payload (hard maximum 2 MiB), and 20 statements (hard maximum 50).
The worker exposes internal `/health`, `/ready` and `/metrics` on port 8081. Do
not publish database or metrics ports to the host. SQL integration tests and
runtime sandbox gates remain mandatory; static manifest rendering is not a
production capacity or security certification.
