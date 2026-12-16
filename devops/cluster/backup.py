"""Private logical backups of the owned single-cluster YSQL databases.

A database dump is not a backup of RabbitMQ, S3, or credentials. Restore
rehearsal uses a new local, network-isolated Docker Yugabyte instance only.
No code here restores into the source universe or deletes existing data.
"""
from datetime import datetime, timezone
import importlib.util
import json
import os
from pathlib import Path
import secrets
import shutil
import subprocess
import stat
import time

from config import require
import maintenance
from ysql_security import SERVICES, db_name, role_name, lit, read_credentials

ROOT = Path(__file__).resolve().parents[2]
_transfer = importlib.util.spec_from_file_location('taskforge_owned_transfer', ROOT/'infrastructure/k8s/taskforge-yugabyte/cluster/migrate.py')
transfer = importlib.util.module_from_spec(_transfer)
_transfer.loader.exec_module(transfer)
target = transfer.target
REHEARSAL_IMAGE = 'yugabytedb/yugabyte:2026.1.2.0-b137'
PROOF = 'restore-proof.json'


def no_database_sessions(c):
    roles = ','.join(lit(role_name(s)) for s in SERVICES)
    query = f'SELECT count(*) FROM pg_stat_activity WHERE usename IN ({roles}) AND pid <> pg_backend_pid();'
    for i in range(len(target.db_nodes(c))):
        require(target.sql(c, 'yugabyte', query, ordinal=i) == '0',
                'An application DB session is still connected; no consistent maintenance backup')



def require_empty_broker(c, kube):
    # Inspect the existing, owned broker, never purge queues. The explicit drain
    # acknowledgement additionally covers application work persisted in YSQL.
    pod = kube.get('deployment', 'rabbitmq', c['namespace'])
    require(pod and maintenance.owned(c, pod), 'Missing owned RabbitMQ deployment')
    shell = 'if [ "$(id -u)" = 0 ]; then exec su-exec rabbitmq "$@"; else exec "$@"; fi'
    def query(*args):
        raw = kube.run('-n', c['namespace'], 'exec', 'deployment/rabbitmq', '-c',
                       pod['spec']['template']['spec']['containers'][0]['name'], '--',
                       'sh', '-ec', shell, 'rabbitmq-inspect', 'rabbitmqctl', '-q', *args,
                       '--formatter=json', timeout=60)
        rows = json.loads(raw)
        require(isinstance(rows, list), 'Cannot inspect RabbitMQ queue inventory')
        return rows
    vhosts = query('list_vhosts', 'name')
    require(vhosts and all(isinstance(v.get('name'), str) for v in vhosts), 'Cannot inspect RabbitMQ vhosts')
    for vhost in vhosts:
        queues = query('list_queues', '-p', vhost['name'], 'name', 'messages', 'messages_ready', 'messages_unacknowledged')
        require(all(all(type(q.get(k)) is int and q[k] == 0 for k in ('messages', 'messages_ready', 'messages_unacknowledged'))
                    for q in queues), 'RabbitMQ has undrained or unclassified messages; resume and drain before backup/migration')


def check_fence(c, kube, record):
    _, current = maintenance.read(c, kube)
    require(current == record and record['phase'] == 'paused', 'Maintenance fence changed')
    maintenance.assert_fenced(c, kube, record)
    no_database_sessions(c)
    require_empty_broker(c, kube)


def export(c, kube, credential_file, out, record):
    require(record and not record.get('isolationUniverse') and record['phase'] == 'paused', 'Enter maintenance and finish stopping writers before backup')
    universe = target.verify_cluster(c)
    check_fence(c, kube, record)
    require(target.schema_status(c) == record['schema'], 'Schema changed since maintenance started')
    creds = read_credentials(credential_file)
    out = Path(out).expanduser()
    require(not out.exists() and not out.is_symlink() and not out.resolve().is_relative_to(ROOT),
            'Choose a new private backup directory outside the repository')
    out.mkdir(mode=0o700, parents=True)
    transfer.save_private(out/'INCOMPLETE.json', {'state': 'exporting'})
    manifest = {'format': 'taskforge-ysql-transfer-v1', 'sourceKind': 'single-cluster',
                'sourceClusterId': c['clusterId'], 'sourceUniverseUuid': universe,
                'sourceVersion': target.sql(c, 'yugabyte', 'SELECT version();'),
                'createdAt': datetime.now(timezone.utc).isoformat(), 'writersStoppedByOperator': True,
                'maintenanceId': record['nonce'], 'release': record['release'], 'schemaStatus': record['schema'], 'services': {}}
    # Record topology without credentials. A source backup never replaces the
    # private persisted config, DB/app secrets, PVCs or binary-object backup.
    transfer.save_private(out/'cluster-config.json', c)
    manifest['configSha256'] = transfer.hash_file(out/'cluster-config.json')
    for service in SERVICES:
        check_fence(c, kube, record)
        password = creds[service]['password']
        query = lambda sql: target.sql(c, db_name(service), sql, service=service, password=password)
        before = transfer.inventory(service, query, allow_transition=True)
        shell = 'IFS= read -r PGPASSWORD; export PGPASSWORD; export PGSSLMODE=disable PGCONNECT_TIMEOUT=10; exec /home/yugabyte/postgres/bin/ysql_dump -h 127.0.0.1 -p 5433 -U "$1" -d "$2" --format=plain --no-owner --no-acl --no-comments --no-tablespaces'
        command = [*target.kubectl_args(c), '--request-timeout=0', '-n', c['dbNamespace'], 'exec', '-i', target.pod(c, 'tserver'), '-c', 'yb-tserver', '--',
                   'sh', '-ec', shell, 'ysql-dump', role_name(service), db_name(service)]
        file = out/(service+'.sql')
        fd = os.open(file, os.O_CREAT | os.O_EXCL | os.O_WRONLY | os.O_NOFOLLOW, 0o600)
        with os.fdopen(fd, 'wb') as stream:
            proc = subprocess.run(command, input=(password+'\n').encode(), stdout=stream, stderr=subprocess.PIPE, timeout=3600)
            stream.flush(); os.fsync(stream.fileno())
        require(proc.returncode == 0 and file.stat().st_size > 0, 'YSQL export failed for '+service+'; incomplete backup must not be used')
        require(transfer.inventory(service, query, allow_transition=True) == before, 'Schema or row counts changed during export: '+service)
        check_fence(c, kube, record)
        manifest['services'][service] = {'database': db_name(service), 'role': role_name(service), 'file': file.name,
                                         'sha256': transfer.hash_file(file), 'bytes': file.stat().st_size, **before}
        print('Exported and checked: '+service, flush=True)
    require(target.verify_cluster(c) == universe and target.schema_status(c) == record['schema'], 'Source universe/schema changed')
    check_fence(c, kube, record)
    transfer.save_private(out/'manifest.json', manifest)
    (out/'INCOMPLETE.json').unlink()
    print('SQL backup complete; run database-rehearse before using it as a migration prerequisite.')


def load_current(directory):
    folder = Path(directory).expanduser()
    info = folder.lstat()
    require(stat.S_ISDIR(info.st_mode) and info.st_uid == os.getuid() and stat.S_IMODE(info.st_mode) == 0o700,
            'Backup directory must be owned and private (0700)')
    folder, manifest = transfer.load_backup(folder)
    require(manifest.get('sourceKind') == 'single-cluster' and manifest.get('sourceClusterId')
            and manifest.get('maintenanceId') and set(manifest.get('schemaStatus', {})) == set(SERVICES)
            and manifest.get('configSha256') == transfer.hash_file(folder/'cluster-config.json')
            and all(isinstance(manifest['services'][s].get('migrationHistory'), list) for s in SERVICES),
            'Not a verified current-cluster backup manifest')
    return folder, manifest


def verified(c, directory, record, universe):
    folder, manifest = load_current(directory)
    require(manifest['sourceClusterId'] == c['clusterId'] and manifest['sourceUniverseUuid'] == universe
            and manifest['maintenanceId'] == record['nonce'] and manifest['release'] == record['release']
            and manifest['schemaStatus'] == record['schema'], 'Backup belongs to a different maintenance window, release or universe')
    with transfer.private_file(folder/PROOF, 'r') as stream:
        proof = json.load(stream)
    require(proof.get('format') == 'taskforge-ysql-rehearsal-v1' and proof.get('manifestSha256') == transfer.hash_file(folder/'manifest.json')
            and proof.get('sourceVersion') == manifest['sourceVersion'] and proof.get('services') == sorted(SERVICES)
            and isinstance(proof.get('rehearsalContainerId'), str) and len(proof['rehearsalContainerId']) == 64,
            'Backup restore rehearsal missing or does not match all 11 dumps')
    return manifest


class Docker:
    def __init__(self):
        binary = shutil.which('docker')
        require(binary is not None, 'Local Docker required for isolated restore rehearsal')
        if os.environ.get('DOCKER_CONTEXT') or not os.environ.get('DOCKER_HOST'):
            result = subprocess.check_output([binary, 'context', 'inspect'], text=True, timeout=15)
            contexts = json.loads(result)
            require(len(contexts) == 1, 'Expected one local Docker context')
            endpoint = contexts[0]['Endpoints']['docker']['Host']
        else:
            endpoint = os.environ['DOCKER_HOST']
        require(endpoint.startswith('unix:///') and Path(endpoint[7:]).is_socket(), 'Restore rehearsal requires a local Unix Docker socket')
        self.command = [binary, '--host', endpoint]
        self.env = {k: v for k, v in os.environ.items() if not k.startswith('DOCKER_')}

    def run(self, *args, data=None, stream=None, timeout=120, allow_failure=False):
        result = subprocess.run([*self.command, *args], input=data, stdin=stream, stdout=subprocess.PIPE,
                                stderr=subprocess.PIPE, timeout=timeout, env=self.env)
        if allow_failure:
            return result
        require(result.returncode == 0, 'Disposable Docker '+args[0]+' failed (exit '+str(result.returncode)+')')
        return result.stdout.decode().strip()


def same_inventory(restored, expected):
    return (restored['rowCounts'] == expected['rowCounts']
            and [list(row) for row in restored['relations']] == expected['relations']
            and restored['migrationHistory'] == expected['migrationHistory'])


def rehearse(directory, docker=None):
    folder, manifest = load_current(directory)
    require(not (folder/PROOF).exists(), 'Restore proof already exists; use a new backup for another maintenance window')
    docker = docker or Docker()
    nonce = secrets.token_hex(16)
    name = 'taskforge-restore-rehearsal-'+nonce[:12]
    label = 'taskforge.io/restore-rehearsal'
    docker.run('pull', REHEARSAL_IMAGE, timeout=600)
    # Do not publish a port, mount source data/volumes or use the K3s network.
    # Use the image's pinned server version and a new private container FS.
    container = docker.run('run', '-d', '--name', name, '--hostname', name, '--network', 'none',
                           '--label', label+'='+nonce, REHEARSAL_IMAGE, 'bin/yugabyted', 'start',
                           '--advertise_address=127.0.0.1', '--base_dir=/home/yugabyte/yb_data', '--background=false', timeout=120)
    require(len(container) == 64 and all(ch in '0123456789abcdef' for ch in container), 'Unexpected disposable container identity')
    try:
        def command(database, role='yugabyte'):
            return ('exec', '-i', container, 'bin/ysqlsh', '-X', '-w', '-h', '127.0.0.1', '-p', '5433',
                    '-U', role, '-d', database, '-v', 'ON_ERROR_STOP=1', '-Atq')
        def query(database, sql, role='yugabyte'):
            return docker.run(*command(database, role), data=(sql+'\n').encode(), timeout=120)
        deadline = time.monotonic() + 420
        while True:
            result = docker.run(*command('yugabyte'), data=b'SELECT 1;\n', timeout=15, allow_failure=True)
            if result.returncode == 0 and result.stdout.strip() == b'1': break
            require(docker.run('inspect', '--format', '{{.State.Running}}', container) == 'true'
                    and time.monotonic() < deadline, 'Disposable YugabyteDB did not become ready; no restore proof')
            time.sleep(3)
        require(query('yugabyte', 'SELECT version();') == manifest['sourceVersion'], 'Restore rehearsal requires identical YugabyteDB build')
        for service in SERVICES:
            database, role = db_name(service), role_name(service)
            query('yugabyte', f'CREATE ROLE {role} LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;')
            query('yugabyte', f'CREATE DATABASE {database} OWNER {role};')
            query(database, f'GRANT USAGE, CREATE ON SCHEMA public TO {role};')
            with transfer.private_file(folder/(service+'.sql')) as dump:
                docker.run(*command(database, role), stream=dump, timeout=3600)
            actual = transfer.inventory(service, lambda q: query(database, q, role), allow_transition=True)
            require(same_inventory(actual, manifest['services'][service]), 'Restore mismatch: '+service)
            print('Restored and checked in disposable YugabyteDB: '+service, flush=True)
        # Do not create a success marker until the whole restored inventory was
        # compared, and the original files were re-verified after reading them.
        load_current(folder)
        proof = {'format': 'taskforge-ysql-rehearsal-v1', 'manifestSha256': transfer.hash_file(folder/'manifest.json'),
                 'sourceVersion': manifest['sourceVersion'], 'services': sorted(SERVICES), 'rehearsalContainerId': container,
                 'verifiedAt': datetime.now(timezone.utc).isoformat()}
    finally:
        # Delete only the newly created, precisely identified disposable instance.
        require(docker.run('inspect', '--format', '{{index .Config.Labels "'+label+'"}}', container) == nonce,
                'Refusing to remove a container whose rehearsal ownership changed')
        docker.run('rm', '-f', '-v', container, timeout=120)
    transfer.save_private(folder/PROOF, proof)
    print('PASS: all 11 SQL dumps restored with ON_ERROR_STOP; relations, row counts and migration history match.')
