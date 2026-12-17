#!/usr/bin/env python3
"""Check pgEdge startup guards and isolated one-off schema migration Jobs."""
from pathlib import Path
import sys

root = Path(__file__).resolve().parents[2]
services = [
    'services/identity/api',
    'services/education/api',
    'services/tasks/assignment-api',
    'services/solutions/api',
    'services/execution/api',
    'services/ai/api',
    'services/support/api',
    'services/minecraft/api',
    'services/files/api',
    'services/notifications/api',
    'services/observability/api',
]

try:
    for service in services:
        source = (root / service / 'Program.cs').read_text(encoding='utf-8')
        assert 'Database:RequirePgEdge' in source, service
        assert "extname = 'spock'" in source, service
        assert 'TaskForge requires PostgreSQL with the pgEdge Spock extension.' in source, service
        assert source.count('await db.Database.MigrateAsync();') == 1, service
        assert 'Database:MigrateOnStartup' in source, service
        assert 'Database:MigrationJobOnly' in source, service
        assert 'MigrationJobOnly requires MigrateOnStartup=true and EnsureCreated=false.' in source, service
        assert 'Database:RequireYugabyte' not in source, service
        print('OK: pgEdge startup guard and one-off migration mode:', service)

    workflow = (root / '.github/workflows/k3s-sandbox-ci.yml').read_text(encoding='utf-8')
    assert 'python3 scripts/ci/check-ef-migrations.py --targets all' in workflow, \
        'CI must block unscaffolded EF model changes before migration'
    preflight = workflow.index('Reject pending schema changes before touching pgEdge')
    mesh = workflow.index('Verify bidirectional replication across three pgEdge primaries')
    startup = workflow.index('Start disposable pgEdge PostgreSQL 18 with Spock')
    assert preflight < mesh < startup, 'EF preflight and replication verification must precede schema changes'
    assert "Database__RequirePgEdge: 'true'" in workflow
    assert "Database__MigrationJobOnly: 'true'" in workflow

    manifest = (root / 'tools/k3s/manifest.mjs').read_text(encoding='utf-8')
    assert "boolEnv('Database__MigrationJobOnly',migration)" in manifest
    assert "boolEnv('Database__MigrateOnStartup',migration)" in manifest
    assert "boolEnv('Database__EnsureCreated',false)" in manifest
    assert 'env:configEnv(service,migration,options)' in manifest

    signalr = (root / 'services/shared/Cluster/DistributedSignalR.cs').read_text(encoding='utf-8')
    migration_guard = 'if (configuration.GetValue("Database:MigrationJobOnly", false)) return builder;'
    runtime_guard = 'if (!configuration.GetValue("Cluster:MultiNode", false)) return builder;'
    namespace_guard = 'var ns = configuration["Cluster:Namespace"]?.Trim();'
    redis_guard = 'var redis = configuration.GetConnectionString("Redis")'
    assert signalr.index(migration_guard) < signalr.index(runtime_guard) < signalr.index(namespace_guard) < signalr.index(redis_guard), \
        'Migration-only SignalR bypass must precede runtime validation'
    assert 'builder.AddStackExchangeRedis(redis' in signalr
    assert 'Multi-node SignalR requires Cluster__Namespace' in signalr
    assert 'Multi-node SignalR requires a shared Redis connection' in signalr
    assert "{name:'Cluster__Namespace',value:options.namespace}" in manifest, \
        'Every multi-node pod requires a namespace'
    assert 'Cluster__Namespace:LOCAL_NAMESPACE' in (root / 'tools/k3s/local/generate.mjs').read_text(encoding='utf-8'), \
        'Local K3s ConfigMap requires a namespace'

    print('OK: migration Jobs bypass SignalR/Redis; runtime APIs retain isolated Redis channel namespaces')
    print('OK: all service migrations require pgEdge Spock and run through isolated Jobs')
except Exception as exc:
    print('FAIL:', exc, file=sys.stderr)
    sys.exit(1)
