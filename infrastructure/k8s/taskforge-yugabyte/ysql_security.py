#!/usr/bin/env python3
"""Shared YSQL role/credential rules; independent of Kubernetes topology.

The legacy three-cluster maintenance tool and the single-cluster deployment use
exactly the same service ownership and credential validation contract.
"""
import base64
import hashlib
import hmac
import json
import os
from pathlib import Path
import re
import secrets
import stat

ROOT = Path(__file__).resolve().parents[3]

SERVICES = ('identity', 'education', 'tasks', 'solutions', 'execution', 'ai',
            'support', 'minecraft', 'files', 'notifications', 'observability')

NAME = re.compile(r'[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\Z')

HEX = re.compile(r'[a-f0-9]{64}\Z')

def require(ok, message):
    if not ok:
        raise ValueError(message)

def db_name(service):
    return 'taskforge_k3s_' + service

def role_name(service):
    return 'tf_' + service

def hba_rules():
    # Unix socket trust is ONLY for the chart's local yugabyte readiness probe.
    # All TCP clients must authenticate; no fallback to auto-generated broad HBA.
    return ['local all yugabyte trust', 'local all all reject',
            'host all yugabyte 127.0.0.1/32 scram-sha-256',
            'host all yugabyte ::1/128 scram-sha-256',
            *[f'host {db_name(s)} {role_name(s)} all scram-sha-256' for s in SERVICES],
            'host all all all reject']

def init_credentials(path):
    path = Path(path).expanduser()
    require(not path.exists() and not path.is_symlink(), 'Credential file already exists; never rotate implicitly')
    require(not path.resolve().is_relative_to(ROOT), 'Keep credentials outside the repository')
    path.parent.mkdir(mode=0o700, parents=True, exist_ok=True)
    data = {s: {'password': secrets.token_hex(32), 'salt': secrets.token_hex(16)} for s in SERVICES}
    fd = os.open(path, os.O_CREAT | os.O_EXCL | os.O_WRONLY | os.O_NOFOLLOW, 0o600)
    with os.fdopen(fd, 'w') as f:
        json.dump(data, f, indent=2)
        f.write('\n')
    print('Created one private service credential file. Retain it for future deployments; no implicit rotation.')

def read_credentials(path):
    path = Path(path).expanduser()
    require(not path.resolve().is_relative_to(ROOT), 'Keep credentials outside the repository')
    fd = os.open(path, os.O_RDONLY | os.O_NOFOLLOW)
    with os.fdopen(fd) as f:
        st = os.fstat(f.fileno())
        require(stat.S_ISREG(st.st_mode) and st.st_uid == os.getuid() and stat.S_IMODE(st.st_mode) == 0o600,
                'Credentials must be a regular owner-only file (mode 0600)')
        data = json.load(f)
    require(isinstance(data, dict) and set(data) == set(SERVICES), 'Invalid credential inventory')
    for c in data.values():
        require(isinstance(c, dict) and isinstance(c.get('password'), str) and HEX.fullmatch(c['password'])
                and isinstance(c.get('salt'), str) and re.fullmatch(r'[a-f0-9]{32}', c['salt']), 'Invalid credential format')
    require(len({c['password'] for c in data.values()}) == len(SERVICES), 'Service passwords must be distinct')
    return data

def scram_verifier(c):
    # PostgreSQL/YSQL SCRAM stored verifier (ASCII generated passwords require no SASLprep).
    salt = bytes.fromhex(c['salt'])
    salted = hashlib.pbkdf2_hmac('sha256', c['password'].encode(), salt, 4096)
    stored = hashlib.sha256(hmac.digest(salted, b'Client Key', 'sha256')).digest()
    server = hmac.digest(salted, b'Server Key', 'sha256')
    b64 = lambda x: base64.b64encode(x).decode('ascii')
    return f'SCRAM-SHA-256$4096:{b64(salt)}${b64(stored)}:{b64(server)}'

def ident(name):
    return '"'+name.replace('"','""')+'"'

def lit(value):
    return "'"+value.replace("'", "''")+"'"

RELATIONS = """
SELECT coalesce(json_agg(x),'[]'::json) FROM (
 SELECT c.relname AS name, c.relkind AS kind, pg_get_userbyid(c.relowner) AS owner,
        (SELECT tc.relname FROM pg_depend d JOIN pg_class tc ON tc.oid=d.refobjid
          WHERE d.classid='pg_class'::regclass AND d.objid=c.oid
            AND d.refclassid='pg_class'::regclass AND d.deptype IN ('a','i')
            AND d.refobjsubid>0 LIMIT 1) AS attached
 FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
 WHERE n.nspname='public' AND c.relkind IN ('r','p','S','v','m','f')
 AND NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.classid='pg_class'::regclass
                 AND d.objid=c.oid AND d.deptype='e')
 ORDER BY c.relname
) x;
"""

def ownership_plan(service, rows, tables):
    role = role_name(service)
    allowed = set(tables) | {'__EFMigrationsHistory'}
    require(isinstance(rows, list), 'Invalid ownership inventory')
    for r in rows:
        require(r['owner'] in ('yugabyte','postgres',role), 'Unexpected owner in '+service)
        require((r['kind'] in ('r','p') and r['name'] in allowed)
                or (r['kind']=='S' and r['attached'] in allowed),
                'Uninventoried relation in '+service+': '+str(r['name']))
    statements = [f'GRANT CONNECT, TEMPORARY ON DATABASE {db_name(service)} TO {role};',
                  f'REVOKE CONNECT, TEMPORARY ON DATABASE {db_name(service)} FROM PUBLIC;',
                  'REVOKE CREATE ON SCHEMA public FROM PUBLIC;',
                  f'GRANT USAGE, CREATE ON SCHEMA public TO {role};']
    # PostgreSQL changes ownership of a table's owned serial/identity sequences
    # with ALTER TABLE. An independent ALTER SEQUENCE OWNER on a linked sequence
    # is not portable. Refuse inconsistent existing ownership instead.
    table_owners = {r['name']: r['owner'] for r in rows if r['kind'] in ('r','p')}
    for r in rows:
        if r['kind']=='S':
            require(table_owners.get(r['attached']) == r['owner'],
                    'Sequence owner differs from its application table: '+str(r['name']))
        elif r['owner'] != role:
            statements.append(f'ALTER TABLE public.{ident(r["name"])} OWNER TO {role};')
    return statements
