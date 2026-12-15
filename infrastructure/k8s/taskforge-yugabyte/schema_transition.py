"""Reviewed schema compatibility contracts for the single-cluster operator.

The target ownership map remains exact. A legacy table is admitted only during
one named, unapplied EF migration with the exact preceding schema/history.
Unknown or later pending migrations require a new reviewed transition.
"""
import json
from pathlib import Path
import re

from ysql_security import SERVICES, require, role_name, ownership_plan

ROOT = Path(__file__).resolve().parents[3]
CATALOG = 'tools/database-splitter/migration-catalog.json'
QUOTA_MIGRATION = '20261215052531_RemoveUserQuotaBuckets'
QUOTA_TABLE = 'UserQuotaBuckets'
CONTRACTS = {'solutions': {'migration': QUOTA_MIGRATION, 'retiredTables': [QUOTA_TABLE]}}
# Only these additive tables may be introduced during the drained Redis cutover.
REDIS_MIGRATION_SUFFIX = '_MoveGlobalRedisState'
REDIS_ADDITIONS = {'identity': {'IdentityRateWindows', 'IdentityRecoveryRecords'},
                   'execution': {'ExecutionInteractiveReservations', 'ExecutionVerdictLeases'}}
HISTORY = '__EFMigrationsHistory'
MIGRATION_NAME = re.compile(r'\d{14}_[A-Za-z0-9_]+\Z')
HISTORY_SQL = 'SELECT coalesce(json_agg("MigrationId" ORDER BY "MigrationId"),\'[]\'::json) FROM public."__EFMigrationsHistory";'

# Verify the precise old table before allowing it outside the target inventory.
QUOTA_COLUMNS_SQL = """SELECT coalesce(json_agg(x ORDER BY x.name),'[]'::json) FROM (
 SELECT column_name AS name, data_type AS type, is_nullable AS nullable,
 character_maximum_length AS length FROM information_schema.columns
 WHERE table_schema='public' AND table_name='UserQuotaBuckets'
) x;"""


def verify_retired_shape(query):
    expected = {'Id': ('uuid', None), 'UserId': ('uuid', None), 'BucketType': ('character varying', 40),
                'Tokens': ('integer', None), 'CreatedAtUtc': ('timestamp with time zone', None),
                'UpdatedAtUtc': ('timestamp with time zone', None), 'LastRefillAtUtc': ('timestamp with time zone', None)}
    rows = json.loads(query(QUOTA_COLUMNS_SQL))
    require(isinstance(rows, list) and len(rows) == len(expected)
            and {r['name']: (r['type'], r['length']) for r in rows} == expected
            and all(r['nullable'] == 'NO' for r in rows), 'Unexpected retired energy table columns; review before migration')


def catalog(root=ROOT):
    root = Path(root)
    if (root / 'services').exists():
        result = {}
        for service in SERVICES:
            path = root / 'services' / service / ('assignment-api' if service == 'tasks' else 'api') / 'Migrations'
            require(path.is_dir(), 'Missing migration directory for '+service)
            result[service] = sorted(p.stem for p in path.glob('*.cs') if MIGRATION_NAME.fullmatch(p.stem))
    else:
        result = json.loads((root / CATALOG).read_text())
    require(isinstance(result, dict) and set(result) == set(SERVICES), 'Invalid release migration catalog')
    for service, ids in result.items():
        require(isinstance(ids, list) and bool(ids) and all(isinstance(i, str) and MIGRATION_NAME.fullmatch(i) for i in ids)
                and ids == sorted(set(ids)), 'Invalid migration catalog for '+service)
    return result


def target_tables(root=ROOT):
    result = json.loads((Path(root) / 'tools/database-splitter/table-ownership-map.json').read_text())
    require(set(result) == set(SERVICES), 'Invalid target ownership inventory')
    return result


def classify(service, rows, history, expected, tables):
    """Return current/empty/deferred, or fail closed before an existing rollout."""
    require(isinstance(history, list) and all(isinstance(i, str) for i in history)
            and history == sorted(set(history)), 'Invalid applied migration history for '+service)
    names = {r['name'] for r in rows if r['kind'] in ('r', 'p')}
    target = set(tables)
    if not history and not (names - {HISTORY}):
        ownership_plan(service, rows, [])
        return 'empty'
    if history == expected:
        ownership_plan(service, rows, target)
        require(names == target | {HISTORY}, 'Target schema missing relations in '+service)
        return 'current'
    additions = REDIS_ADDITIONS.get(service)
    if additions and expected[-1].endswith(REDIS_MIGRATION_SUFFIX) and history == expected[:-1]:
        require(additions <= target and names == (target - additions) | {HISTORY},
                'Unexpected pre-Redis-replacement schema in '+service)
        ownership_plan(service, rows, target - additions)
        return 'additive'
    contract = CONTRACTS.get(service)
    if contract and expected[-1] == contract['migration'] and history == expected[:-1]:
        retired = set(contract['retiredTables'])
        require(not retired & target and names == target | retired | {HISTORY},
                'Unexpected transitional schema in '+service)
        for row in rows:
            if row['name'] in retired:
                require(row['kind'] == 'r' and row['owner'] == role_name(service),
                        'Retired table must remain owned by '+role_name(service))
            require(row.get('attached') not in retired, 'Unexpected sequence attached to retired table')
        ownership_plan(service, rows, target | retired)
        return 'deferred'
    raise ValueError('Unreviewed pending, divergent or incomplete migrations in '+service+
                     '; review a schema transition before updating an existing database')


def effective_tables(service, rows, history, expected, tables):
    """Only permit the named old table, never arbitrary unowned relations."""
    contract = CONTRACTS.get(service)
    if contract and any(r['name'] in contract['retiredTables'] for r in rows):
        require(classify(service, rows, history, expected, tables) == 'deferred',
                'Retired relation is not covered by a pending contract')
        return set(tables) | set(contract['retiredTables'])
    return set(tables)


def validate_contract_source(root=ROOT):
    """Structural review guard: the explicitly approved contract drops only energy."""
    root = Path(root)
    for service, contract in CONTRACTS.items():
        path = root / 'services' / service / 'api' / 'Migrations' / (contract['migration']+'.cs')
        text = path.read_text(encoding='utf-8-sig')
        match = re.search(r'protected override void Up\(MigrationBuilder migrationBuilder\)\s*\{(.*?)\}\s*///', text, re.S)
        require(match is not None, 'Cannot inspect approved contract Up')
        expected = ''.join('migrationBuilder.DropTable(name:"'+t+'");' for t in contract['retiredTables'])
        require(re.sub(r'\s+', '', match.group(1)) == expected, 'Approved contract Up changed; review before deployment')


def validate_redis_migrations(root=ROOT):
    """Never fabricate EF history or accept an arbitrary pending migration."""
    root = Path(root)
    expected, tables = catalog(root), target_tables(root)
    for service, additions in REDIS_ADDITIONS.items():
        matches = [i for i in expected[service] if i.endswith(REDIS_MIGRATION_SUFFIX)]
        require(len(matches)==1 and additions <= set(tables[service]),
                'Generate and review MoveGlobalRedisState EF migrations for identity/execution and refresh ownership inventory before up')
        if not (root/'services').exists():
            continue  # source already reviewed during bundle export
        path = root/'services'/service/'api'/'Migrations'/(matches[0]+'.cs')
        text = path.read_text(encoding='utf-8-sig')
        match = re.search(r'protected override void Up\(MigrationBuilder migrationBuilder\)\s*\{(.*?)\}\s*///', text, re.S)
        require(match is not None, 'Cannot inspect Redis migration Up for '+service)
        body = match.group(1)
        operations = re.findall(r'migrationBuilder\.(\w+)\(', body)
        created = re.findall(r'migrationBuilder\.CreateTable\(\s*name:\s*"([^"]+)"', body)
        indexed = re.findall(r'migrationBuilder\.CreateIndex\(.*?table:\s*"([^"]+)"', body, re.S)
        require(len(created)==len(additions) and set(created)==additions and set(operations)<={'CreateTable','CreateIndex'}
                and len(indexed)==operations.count('CreateIndex') and set(indexed)<=additions,
                'Unexpected operations in reviewed additive Redis migration for '+service)
