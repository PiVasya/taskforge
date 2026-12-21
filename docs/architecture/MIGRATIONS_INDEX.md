# EF Core migrations — K3s local branch

The service migrations are stored under `services/*/api/Migrations/` (Tasks:
`services/tasks/assignment-api/Migrations/`). The pinned CLI is invoked via
`scripts/generate-migrations.sh`. Do not hand-edit generated migrations or
model snapshots.

The ownership migrations `ConsolidateAttempts` are committed in Tasks and Solutions.
Check actual model drift before deploying; generate new migrations only for
new model changes. Existing local databases are retained.

Tasks must **not** own attempts; Solutions must own test/math `TaskAttempts`
alongside code/SQL/image submissions. Education owns course structure; Tasks
owns task definitions.

Check model-vs-snapshot drift before deployment with:

```bash
python3 scripts/ci/check-database-table-ownership.py
python3 scripts/ci/check-ef-migrations.py --targets assignment,solutions,education
```

These are source checks, not PostgreSQL DDL execution. CI runs EF migrations
on isolated disposable pgEdge/PostgreSQL databases separately.
