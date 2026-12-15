#!/usr/bin/env python3
"""Explicit logical transfer from the existing RF3 universe into one cluster.

Export is read-only. Restore only accepts an owned, empty target universe and
never resets a partially restored database. No K3s/PVC/Helm removal exists here.
Writers must remain stopped across export, restore verification and cutover.
Binary object storage, RabbitMQ messages and non-database application secrets
are NOT contained in this database export.
"""
import argparse
from datetime import datetime, timezone
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import shutil
import stat
import subprocess
import sys

HERE = Path(__file__).resolve().parent
_spec = importlib.util.spec_from_file_location('taskforge_single_cluster_ysql', HERE/'manage.py')
target = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(target)
from ysql_security import SERVICES, RELATIONS, require, db_name, role_name, ident, ownership_plan, read_credentials


def load_legacy():
    spec = importlib.util.spec_from_file_location('taskforge_legacy_ysql', HERE.parent/'distributed/manage.py')
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def private_file(path, mode='rb'):
    fd = os.open(path, os.O_RDONLY | os.O_NOFOLLOW)
    st = os.fstat(fd)
    if not (stat.S_ISREG(st.st_mode) and st.st_uid == os.getuid() and stat.S_IMODE(st.st_mode) == 0o600):
        os.close(fd)
        raise ValueError('Backup files must be owned regular files with mode 0600')
    return os.fdopen(fd, mode)


def hash_file(path):
    digest = hashlib.sha256()
    with private_file(path) as stream:
        for data in iter(lambda: stream.read(1024*1024), b''): digest.update(data)
    return digest.hexdigest()


def save_private(path, data):
    fd = os.open(path, os.O_CREAT | os.O_EXCL | os.O_WRONLY | os.O_NOFOLLOW, 0o600)
    with os.fdopen(fd, 'w') as stream:
        json.dump(data, stream, indent=2)
        stream.write('\n')


def inventory(service, query, *, allow_transition=False):
    ownership = json.loads((target.ROOT/'tools/database-splitter/table-ownership-map.json').read_text())
    rows = json.loads(query(RELATIONS))
    allowed = ownership[service]
    history = None
    if allow_transition:
        from schema_transition import catalog, classify, effective_tables, verify_retired_shape
        history = target.relation_history(None, service, rows, query=query)
        expected = catalog(target.ROOT)[service]
        if classify(service, rows, history, expected, allowed) == 'deferred':
            verify_retired_shape(query)
        allowed = effective_tables(service, rows, history, expected, allowed)
    ownership_plan(service, rows, allowed)
    # Each table count is verified before and after the dump, and after restore.
    # This is useful validation, not a proof of cross-database snapshot isolation.
    counts = {}
    for row in rows:
        if row['kind'] in ('r', 'p'):
            value = query(f'SELECT count(*) FROM public.{ident(row["name"])};')
            require(value.isdigit(), 'Invalid row count for '+service)
            counts[row['name']] = int(value)
    result = {'relations': sorted((r['name'], r['kind'], r.get('attached')) for r in rows), 'rowCounts': counts}
    if allow_transition: result['migrationHistory'] = history
    return result


def source_command(kubeconfig, site, *args):
    client = shutil.which('kubectl')
    if client: prefix = [client]
    else:
        client = shutil.which('k3s')
        require(client is not None, 'kubectl or k3s is required')
        prefix = [client, 'kubectl']
    return [*prefix, '--kubeconfig', str(kubeconfig), '--request-timeout=60s', '-n', site['namespace'],
            'exec', '-i', site['prefix']+'-yb-tserver-0', '-c', 'yb-tserver', '--', *args]


def export(topology, site_id, kubeconfig, credential_file, output, ack):
    require(ack == 'writers-stopped', 'Export requires --ack writers-stopped; stop all writers before the snapshot')
    kubeconfig = Path(kubeconfig).expanduser().resolve()
    require(kubeconfig.is_file(), 'One explicit source kubeconfig is required')
    legacy = load_legacy()
    t = legacy.load_topology(topology); s = legacy.select_site(t, site_id)
    # Legacy verifier insists on exactly this source Kubernetes site and exact
    # universe UUID/membership. Its environment is local to this process.
    os.environ['KUBECONFIG'] = str(kubeconfig)
    legacy.verify_cluster(t, s)
    credentials = read_credentials(credential_file)
    for service in SERVICES: legacy.verify_login(s, service, credentials[service]['password'])
    out = Path(output).expanduser()
    require(not out.exists() and not out.is_symlink(), 'Choose a new backup directory; existing exports are never overwritten')
    require(not out.resolve().is_relative_to(target.ROOT), 'Keep database backups outside the source/deploy repository')
    out.mkdir(mode=0o700, parents=True)
    save_private(out/'INCOMPLETE.json', {'state': 'exporting'})
    version = legacy.ysql(s, db_name('identity'), role_name('identity'), credentials['identity']['password'], 'SELECT version();')
    manifest = {'format': 'taskforge-ysql-transfer-v1', 'createdAt': datetime.now(timezone.utc).isoformat(),
                'sourceUniverseUuid': t['universeUuid'], 'sourceVersion': version,
                'writersStoppedByOperator': True, 'services': {}}
    for service in SERVICES:
        password = credentials[service]['password']
        query = lambda sql: legacy.ysql(s, db_name(service), role_name(service), password, sql)
        before = inventory(service, query)
        file = out/(service+'.sql')
        # Dump under the restricted owner role, not the global administrator.
        # No globals/ACL/physical tablespace placement is transplanted.
        shell = 'IFS= read -r PGPASSWORD; export PGPASSWORD; export PGSSLMODE=disable PGCONNECT_TIMEOUT=10; exec /home/yugabyte/postgres/bin/ysql_dump -h 127.0.0.1 -p 5433 -U "$1" -d "$2" --format=plain --no-owner --no-acl --no-comments --no-tablespaces'
        cmd = source_command(kubeconfig, s, 'sh', '-ec', shell, 'ysql-dump', role_name(service), db_name(service))
        fd = os.open(file, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW, 0o600)
        with os.fdopen(fd, 'wb') as stream:
            result = subprocess.run(cmd, input=(password+'\n').encode(), stdout=stream, stderr=subprocess.PIPE, timeout=3600)
            stream.flush(); os.fsync(stream.fileno())
        require(result.returncode == 0 and file.stat().st_size > 0, 'Database export failed for '+service+'; incomplete backup must not be used')
        require(inventory(service, query) == before, 'Source changed during export: '+service+'; keep writers stopped and start a new export')
        manifest['services'][service] = {'database': db_name(service), 'role': role_name(service), 'file': file.name,
                                         'sha256': hash_file(file), 'bytes': file.stat().st_size, **before}
        print('Exported and checked:', service, flush=True)
    legacy.verify_cluster(t, s)
    save_private(out/'manifest.json', manifest)
    (out/'INCOMPLETE.json').unlink()
    print('Database export complete. Retain the source universe and private credential file until restore and application validation succeed.')


def load_backup(directory):
    folder = Path(directory).expanduser()
    require(folder.is_dir() and not folder.is_symlink() and not (folder/'INCOMPLETE.json').exists(), 'Backup is incomplete or not a directory')
    with private_file(folder/'manifest.json', 'r') as stream: manifest = json.load(stream)
    require(manifest.get('format') == 'taskforge-ysql-transfer-v1' and manifest.get('writersStoppedByOperator') is True, 'Unsupported backup format')
    require(set(manifest.get('services', {})) == set(SERVICES), 'Backup must contain all 11 service databases')
    for service in SERVICES:
        entry = manifest['services'][service]
        require(entry['database'] == db_name(service) and entry['role'] == role_name(service)
                and entry['file'] == service+'.sql', 'Backup database inventory differs from the application contract')
        file = folder/entry['file']
        require(hash_file(file) == entry['sha256'] and file.stat().st_size == entry['bytes'], 'Backup checksum mismatch for '+service)
        require(isinstance(entry.get('relations'), list) and isinstance(entry.get('rowCounts'), dict), 'Missing backup inventory')
    return folder, manifest


def restore(c, credential_file, directory, ack):
    require(ack == 'empty-target-writers-stopped', 'Restore requires --ack empty-target-writers-stopped')
    folder, manifest = load_backup(directory)
    credentials = read_credentials(credential_file)
    universe = target.verify_cluster(c)
    target.ensure_namespace(c, c['namespace'])
    require(universe != manifest['sourceUniverseUuid'], 'Source and target universe must be different')
    target.verify_auth(c, credentials)
    # No app pods, migration Jobs or other clients may race with restore.
    objects = json.loads(target.kubectl(c, '-n', c['namespace'], 'get', 'pods', '-o', 'json'))['items']
    require(not objects, 'Restore target application namespace must contain no pods, including migration Jobs')
    state = target.get_state(c)
    require(not state['data'].get('restoreState'), 'A restore has already started or completed; never replay into a partially restored database')
    before = {}
    for service in SERVICES:
        query = lambda sql: target.sql(c, db_name(service), sql, service=service, password=credentials[service]['password'])
        before[service] = inventory(service, query)
        require(not before[service]['relations'], 'Target database is not empty: '+service)
    current_version = target.sql(c, 'yugabyte', 'SELECT version();')
    require(current_version == manifest['sourceVersion'], 'Use the same Yugabyte/server version for this transfer; upgrades are separate')
    data = dict(state['data'], restoreState='in-progress', restoreSource=manifest['sourceUniverseUuid'],
                restoreManifestSha256=hash_file(folder/'manifest.json'))
    target.save_state(c, data, state)
    for service in SERVICES:
        password = credentials[service]['password']
        shell = 'IFS= read -r PGPASSWORD; export PGPASSWORD; export PGSSLMODE=disable PGCONNECT_TIMEOUT=10; exec ysqlsh -X -w -h 127.0.0.1 -p 5433 -U "$1" -d "$2" -v ON_ERROR_STOP=1 -q'
        command = [*target.kubectl_args(c), '-n', c['dbNamespace'], 'exec', '-i', target.pod(c, 'tserver'), '-c', 'yb-tserver', '--',
                   'sh', '-ec', shell, 'ysql-restore', role_name(service), db_name(service)]
        # Stream to stdin; neither passwords nor SQL data appear in command
        # arguments/logs. stderr is deliberately discarded as SQL errors can
        # contain user data. In-progress marker remains on every failure.
        with private_file(folder/(service+'.sql')) as stream:
            with subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL) as process:
                try:
                    process.stdin.write((password+'\n').encode())
                    shutil.copyfileobj(stream, process.stdin, length=1024*1024)
                    process.stdin.close()
                    result = process.wait(timeout=3600)
                except BaseException:
                    process.kill(); process.wait()
                    raise
        require(result == 0, 'Restore failed for '+service+'; target stays marked in-progress and must be inspected without deleting data')
        query = lambda sql: target.sql(c, db_name(service), sql, service=service, password=password)
        after = inventory(service, query, allow_transition=manifest.get('sourceKind') == 'single-cluster')
        expected = manifest['services'][service]
        require(after['rowCounts'] == expected['rowCounts']
                and [list(row) for row in after['relations']] == expected['relations']
                and (manifest.get('sourceKind') != 'single-cluster' or after['migrationHistory'] == expected['migrationHistory']),
                'Restored inventory, history or row counts differ: '+service)
        print('Restored and checked:', service, flush=True)
    target.verify_auth(c, credentials)
    target.verify_cluster(c, allow_restore=True)
    state = target.get_state(c)
    target.save_state(c, dict(state['data'], restoreState='complete'), state)
    print('All 11 databases restored and checked. Source removal and application traffic cutover remain separate operator actions.')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest='command', required=True)
    p = sub.add_parser('export')
    p.add_argument('topology'); p.add_argument('site'); p.add_argument('kubeconfig'); p.add_argument('credentials'); p.add_argument('output')
    p.add_argument('--ack', required=True)
    p = sub.add_parser('restore')
    p.add_argument('config'); p.add_argument('credentials'); p.add_argument('backup'); p.add_argument('--ack', required=True)
    p = sub.add_parser('inspect'); p.add_argument('backup')
    args = parser.parse_args()
    try:
        if args.command == 'export': export(args.topology, args.site, args.kubeconfig, args.credentials, args.output, args.ack)
        elif args.command == 'restore': restore(target.load_config(args.config), args.credentials, args.backup, args.ack)
        else:
            _, manifest = load_backup(args.backup)
            print('PASS: 11 private database dumps; checksums and manifest match. Source universe:', manifest['sourceUniverseUuid'])
        return 0
    except (ValueError, KeyError, TypeError, OSError, subprocess.SubprocessError) as exc:
        print('BLOCKED: '+(str(exc) if type(exc) is ValueError else type(exc).__name__), file=sys.stderr)
        return 2


if __name__ == '__main__':
    sys.exit(main())
