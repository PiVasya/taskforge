# SQL runtime on local K3s

All-api includes SQLite, PostgreSQL and MySQL. SQLite runs inside sql-worker;
PostgreSQL and MySQL are independent educational sandbox Deployments and internal
ClusterIP Services, never the application's YugabyteDB. Core is the minimal DB
and infrastructure profile, not a complete site. The full runtime refuses to
be ready until all three SQL providers register working engine profiles.

`infrastructure/k8s/taskforge-yugabyte/local/prepare-sql-runtime.py` selects
immutable provider image pins and generates separate credentials and namespace
marker in `~/.config/taskforge-k3s-lab/sql-runtime.json` (0600). It refuses to
rotate an existing Kubernetes secret or overwrite mismatched local credentials.
Do not share this file or use any business database credentials. PostgreSQL uses
18-bookworm; MySQL selects the certified 8.4.11 OL9 or 8.4.0 OL8/cpuv1 image
according to CPU support. The exact runtime digests are part of profile identity.
Do not change existing pins without controlled profile and dataset validation.

The local setup uses private networking and bounded, disposable engine data
storage. The student engines are not persistent business storage; the application
DB, assignment definitions, attempts, and datasets are not reset when a provider
restarts. Engine pools materialize from the stored definitions. The normal
`run-local.sh "$PWD" all-api` reconciles resources without deleting existing
business data. The SQL integration gate uses independent disposable Docker
containers and RabbitMQ 3.13, matching the local K3s broker generation.

Worker limits are configured in `tools/k3s/local/generate.mjs`. Application SQL
runtime options are validated by the Go worker; default execution timeout is
5 seconds (hard maximum 10), with at most 1000 result rows, 200 preview rows,
1 MiB result payload (hard maximum 2 MiB), and 20 statements (hard maximum 50).
The worker exposes internal /health, /ready and /metrics on port 8081. Do not
publish database or metrics ports to the host. See the local K3s instructions and
SQL integration tests for verification. The local all-api profile is not a
production capacity or security certification.
