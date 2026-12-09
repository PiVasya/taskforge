#!/usr/bin/env python3
"""Adopt an EXISTING three-site YugabyteDB universe. No installation or Helm writes.

Only provision/publish perform writes, after explicit operator acknowledgment.
Secrets never appear in command arguments, output, or rendered topology files.
"""
import argparse
import base64
import getpass
import hashlib
import hmac
import ipaddress
import json
import os
from pathlib import Path
import re
import secrets
import shutil
import stat
import subprocess
import sys
import uuid

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[3]
SERVICES = ('identity', 'education', 'tasks', 'solutions', 'execution', 'ai',
            'support', 'minecraft', 'files', 'notifications', 'observability')
ANNOTATION = 'taskforge.io/yugabyte-universe'
SITE_ANNOTATION = 'taskforge.io/yugabyte-site'
SECRET = 'taskforge-db-connections'
NAME = re.compile(r'[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\Z')
HEX = re.compile(r'[a-f0-9]{64}\Z')


def require(ok, message):
    if not ok:
        raise ValueError(message)


def db_name(service):
    return 'taskforge_k3s_' + service


def role_name(service):
    return 'tf_' + service


def load_topology(path):
    t = json.loads(Path(path).read_text())
    require(isinstance(t, dict) and t.get('chartVersion') == '2026.1.2',
            'Only the audited Helm chart 2026.1.2 is supported')
    require(t.get('clusterDomain') == 'cluster.local', 'Unexpected cluster DNS domain')
    for key in ('cloud', 'region'):
        require(isinstance(t.get(key), str) and NAME.fullmatch(t[key]), 'Invalid ' + key)
    sites = t.get('sites')
    require(isinstance(sites, list) and len(sites) == 3, 'Exactly three independent sites required')
    networks, vpn_ips = [], []
    for s in sites:
        require(isinstance(s, dict), 'Invalid site')
        for key in ('id', 'nodeName', 'namespace', 'release', 'prefix', 'appNamespace', 'zone'):
            require(isinstance(s.get(key), str) and NAME.fullmatch(s[key]), 'Invalid site ' + key)
        require(len(s['prefix']) <= 45 and s['namespace'] != s['appNamespace'], 'Invalid DB workload names')
        pod, service = (ipaddress.IPv4Network(s[k]) for k in ('podCidr', 'serviceCidr'))
        vpn = ipaddress.IPv4Address(s['vpnIp'])
        dns = ipaddress.IPv4Address(s['dnsIp'])
        require(all(x.is_private for x in (pod, service, vpn)) and dns in service,
                'Private networks and local DNS IP required')
        networks.extend((pod, service))
        vpn_ips.append(vpn)
    for key in ('id', 'namespace', 'nodeName', 'zone', 'vpnIp'):
        require(len({s[key] for s in sites}) == 3, 'Duplicate site ' + key)
    require(not any(a.overlaps(b) for i, a in enumerate(networks) for b in networks[i+1:]),
            'Pod and Service CIDRs must not overlap')
    require(not any(ip in n for ip in vpn_ips for n in networks), 'VPN IP overlaps cluster network')
    return t


def select_site(t, site_id):
    matches = [s for s in t['sites'] if s['id'] == site_id]
    require(len(matches) == 1, 'Select an explicit site from topology')
    return matches[0]


def service_host(s):
    return f"{s['prefix']}-yb-tservers.{s['namespace']}.svc.cluster.local"


def pod(s, component):
    return f"{s['prefix']}-yb-{component}-0"


def address(s, component):
    port = 7100 if component == 'master' else 9100
    return f"{pod(s, component)}.{s['prefix']}-yb-{component}s.{s['namespace']}.svc.cluster.local:{port}"


def master_addresses(t):
    return ','.join(address(s, 'master') for s in t['sites'])


def hba_rules():
    # Unix socket trust is ONLY for the chart's local yugabyte readiness probe.
    # All TCP clients must authenticate; no fallback to auto-generated broad HBA.
    return ['local all yugabyte trust', 'local all all reject',
            'host all yugabyte 127.0.0.1/32 scram-sha-256',
            'host all yugabyte ::1/128 scram-sha-256',
            *[f'host {db_name(s)} {role_name(s)} all scram-sha-256' for s in SERVICES],
            'host all all all reject']


def topology_values(t, s):
    # Overlay only. Existing release's storage, resource, TLS and image settings
    # must be preserved; never use this as a fresh chart values file.
    placement = dict(placement_cloud=t['cloud'], placement_region=t['region'], placement_zone=s['zone'])
    return dict(fullnameOverride=s['prefix'], oldNamingStyle=False, enableLoadBalancer=False,
                isMultiAz=True, masterAddresses=master_addresses(t),
                replicas=dict(master=1, tserver=1, totalMasters=3),
                gflags=dict(master=placement, tserver=placement))


def auth_values():
    # Chart 2026.1.2 reads a STRING "true" for its socket-based readiness path.
    # Avoid authCredentials hooks which bootstrap/change passwords on upgrades.
    # The chart writes gflags verbatim into server.conf, not a shell command.
    # The outer CSV value must not be quoted: that would make all HBA rules
    # one field. These individual rules contain no commas or double quotes.
    return {'gflags': {'tserver': {'ysql_enable_auth': 'true',
                                  'ysql_hba_conf_csv': ','.join(hba_rules())}},
            'tserver': {'readinessProbe': {'enabled': True}}}


def network_policy(t, s):
    peers = [x for x in t['sites'] if x != s]
    def ports(*numbers):
        return [{'protocol': 'TCP', 'port': n} for n in numbers]
    def ip(cidr):
        return {'ipBlock': {'cidr': cidr}}
    def db_pods():
        return {'matchExpressions': [{'key': 'app.kubernetes.io/name', 'operator': 'In',
                                      'values': ['yb-master', 'yb-tserver']}],
                'matchLabels': {'release': s['release']}}
    # NetworkPolicy is additive. This is the intended replacement for the
    # historical yugabyte-internode-only policy, not proof of effective policy.
    return {'apiVersion': 'networking.k8s.io/v1', 'kind': 'NetworkPolicy',
            'metadata': {'namespace': s['namespace'], 'name': 'yugabyte-internode-only'},
            'spec': {'podSelector': db_pods(), 'policyTypes': ['Ingress', 'Egress'],
                     'ingress': [
                         {'from': [{'podSelector': db_pods()}], 'ports': ports(7100, 9100)},
                         {'from': [ip(cidr) for x in peers for cidr in (x['podCidr'], x['vpnIp']+'/32')],
                          'ports': ports(7100, 9100)},
                         {'from': [{'namespaceSelector': {'matchLabels': {'kubernetes.io/metadata.name': s['appNamespace']}},
                                    'podSelector': {'matchExpressions': [
                                        {'key': 'app', 'operator': 'In', 'values': [x+'-api' for x in SERVICES]+['rating-worker']},
                                        {'key': 'taskforge.io/execution-isolated', 'operator': 'DoesNotExist'},
                                        {'key': 'taskforge.io/node-control', 'operator': 'DoesNotExist'}]}}], 'ports': ports(5433)}],
                     'egress': [
                         {'to': [{'podSelector': db_pods()}], 'ports': ports(7100, 9100)},
                         {'to': [{'namespaceSelector': {'matchLabels': {'kubernetes.io/metadata.name': 'kube-system'}},
                                  'podSelector': {'matchLabels': {'k8s-app': 'kube-dns'}}}],
                          'ports': [{'protocol': p, 'port': 53} for p in ('TCP', 'UDP')]},
                         {'to': [ip(x['podCidr']) for x in peers], 'ports': ports(7100, 9100)}]}}


def render(t, output):
    output = Path(output)
    output.mkdir(parents=True, exist_ok=True)
    require(not any(output.iterdir()), 'Refusing to overwrite render directory')
    def save(path, data):
        path.write_text(json.dumps(data, indent=2)+'\n')
    for s in t['sites']:
        site_dir = output / s['id']
        site_dir.mkdir()
        save(site_dir/'helm-topology.overlay.json', topology_values(t, s))
        save(site_dir/'helm-auth.overlay.json', auth_values())
        # Merge patch, not a full replacement of coredns-custom. Preserve other keys.
        peers = [x for x in t['sites'] if x != s]
        save(site_dir/'coredns-merge.json', {'data': {
            f'site{i}.server': f"{x['namespace']}.svc.cluster.local:53 {{\n  errors\n  cache 5\n  forward . {x['dnsIp']}\n}}\n"
            for i, x in enumerate(peers, 1)}})
        save(site_dir/'networkpolicy.review.json', network_policy(t, s))
        save(site_dir/'wireguard-routes.review.json', {'localVpnIp': s['vpnIp'], 'peers': [
            {'vpnIp': x['vpnIp'], 'allowedIPs': [x['vpnIp']+'/32', x['podCidr'], x['serviceCidr']]}
            for x in peers]})
    print('Rendered review-only overlays for three sites; no cluster changes.')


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
    print('Created one private service credential file. Reuse it for all three sites.')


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


def kubectl(*args, data=None, label='Kubernetes request', allow_failure=False):
    # No subprocess stdout/stderr is included in exceptions: SQL diagnostics may
    # contain verifier/credential text; Kubernetes Secret values are sensitive.
    client = shutil.which('kubectl')
    if client:
        command = [client]
    else:
        client = shutil.which('k3s')
        require(client is not None, 'Neither kubectl nor k3s is available')
        command = [client, 'kubectl']
    result = subprocess.run([*command, '--request-timeout=60s', *args], input=data, text=True,
                            stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=120)
    if allow_failure:
        return result
    require(result.returncode == 0, label+' failed (inspect locally without exposing secrets)')
    return result.stdout.strip()


def admin(t, s, command):
    return kubectl('-n', s['namespace'], 'exec', pod(s, 'master'), '-c', 'yb-master', '--',
                   '/home/yugabyte/bin/yb-admin', '--master_addresses', master_addresses(t), command,
                   label='yb-admin '+command)


def verify_cluster(t, s):
    require(os.environ.get('KUBECONFIG') and Path(os.environ['KUBECONFIG']).is_file(),
            'Set explicit KUBECONFIG for this site')
    expected_uuid = str(uuid.UUID(t['universeUuid']))
    nodes = json.loads(kubectl('get', 'nodes', '-o', 'json'))['items']
    require(len(nodes) == 1 and nodes[0]['metadata']['name'] == s['nodeName']
            and any(c['type']=='Ready' and c['status']=='True' for c in nodes[0]['status']['conditions']),
            'Wrong Kubernetes site or node not Ready')
    config = json.loads(admin(t, s, 'get_universe_config'))
    live = config['replicationInfo']['liveReplicas']
    require(config.get('universeUuid') == expected_uuid and live.get('numReplicas') == 3
            and not config['replicationInfo'].get('readReplicas'), 'Wrong universe UUID or RF')
    expected = {(t['cloud'], t['region'], x['zone']) for x in t['sites']}
    blocks = live['placementBlocks']
    require(len(blocks) == 3 and all(b['minNumReplicas'] == 1 for b in blocks)
            and {(b['cloudInfo']['placementCloud'], b['cloudInfo']['placementRegion'], b['cloudInfo']['placementZone']) for b in blocks} == expected,
            'Unexpected RF3 placement')
    for component, cmd, status_index in (('master','list_all_masters',2), ('tserver','list_all_tablet_servers',3)):
        rows = [line.split() for line in admin(t, s, cmd).splitlines()[1:] if line.strip()]
        require(len(rows) == 3 and all(len(r) > status_index and r[status_index]=='ALIVE' for r in rows)
                and len({r[0] for r in rows}) == 3
                and {r[1] for r in rows} == {address(x, component) for x in t['sites']},
                'Unexpected or unavailable '+component+' membership')
        if component == 'master':
            require(sorted(r[3] for r in rows) == ['FOLLOWER','FOLLOWER','LEADER'], 'No healthy master quorum')
    require(re.fullmatch(r'Idle\s*[:=]?\s*1', admin(t, s, 'get_is_load_balancer_idle')),
            'Load balancer not idle')
    print('Verified existing RF3 universe and selected Kubernetes site:', s['id'])


def ysql(s, database, user, password, sql, *, host='127.0.0.1', label='YSQL request', allow_failure=False):
    require('\n' not in password and '\r' not in password, 'Invalid password input')
    # Read the password on stdin, then pass the remaining stdin as SQL. No
    # password in kubectl exec args, shell history, or command-line process list.
    return kubectl('-n', s['namespace'], 'exec', '-i', pod(s, 'tserver'), '-c', 'yb-tserver', '--',
                   'sh', '-ec', 'IFS= read -r PGPASSWORD; export PGPASSWORD; export PGSSLMODE=disable PGCONNECT_TIMEOUT=10; exec ysqlsh -X -w -h "$1" -p 5433 -U "$2" -d "$3" -v ON_ERROR_STOP=1 -Atq',
                   'ysql', host, user, database, data=password+'\n'+sql+'\n', label=label, allow_failure=allow_failure)


def ident(name):
    return '"'+name.replace('"','""')+'"'


def lit(value):
    return "'"+value.replace("'", "''")+"'"


# Restrict ownership changes to inventoried application tables and sequences
# attached to those tables. No REASSIGN OWNED, no touching system/retired DBs.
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


def role_matches(s, service, verifier, admin_password):
    role = role_name(service)
    sql = f"""SELECT CASE WHEN NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname={lit(role)}) THEN 'absent'
    WHEN EXISTS (SELECT 1 FROM pg_authid a WHERE rolname={lit(role)} AND rolcanlogin AND rolinherit
      AND NOT (rolsuper OR rolcreaterole OR rolcreatedb OR rolreplication OR rolbypassrls)
      AND rolpassword={lit(verifier)} AND rolconnlimit=-1 AND rolvaliduntil IS NULL
      AND NOT EXISTS (SELECT 1 FROM pg_auth_members WHERE member=a.oid OR roleid=a.oid))
    THEN 'matches' ELSE 'conflict' END;"""
    return ysql(s, 'yugabyte','yugabyte',admin_password,sql,label='role compatibility '+service)


def provision(t, s, credentials, admin_password, apply):
    verify_cluster(t, s)
    tables = json.loads((ROOT/'tools/database-splitter/table-ownership-map.json').read_text())
    require(set(tables) == set(SERVICES), 'Service ownership map has changed; review role inventory')
    plans, states = {}, {}
    for service in SERVICES:
        states[service] = role_matches(s, service, scram_verifier(credentials[service]), admin_password)
        require(states[service] in ('absent','matches'), 'Existing role conflicts: '+role_name(service))
        # All active DBs must already exist. Never create replacements for a typo.
        extra = ysql(s,db_name(service),'yugabyte',admin_password,'''SELECT count(*) FROM pg_namespace n
WHERE n.nspname NOT IN ('public','information_schema') AND n.nspname NOT LIKE 'pg_%'
AND NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.classid='pg_namespace'::regclass AND d.objid=n.oid AND d.deptype='e');''',label='schema inventory '+service)
        require(extra=='0', 'Unexpected user schema in '+service+'; review ownership manually')
        rows = json.loads(ysql(s, db_name(service),'yugabyte',admin_password,RELATIONS,label='ownership inventory '+service))
        plans[service] = ownership_plan(service, rows, tables[service])
    for service in SERVICES:
        print(f'{service}: role {states[service]}, {len(plans[service])-4} ownership changes')
    if not apply:
        print('Read-only preflight. Run with --apply after stopping all test-universe writers and reviewing ownership.')
        return
    # Each DDL command is deliberate and restartable. YSQL DDL is not assumed to
    # be transactionally atomic across databases; do not roll back by deleting roles.
    for service in SERVICES:
        if states[service]=='absent':
            role = role_name(service)
            verifier = scram_verifier(credentials[service])
            ysql(s,'yugabyte','yugabyte',admin_password,
                 f'CREATE ROLE {role} LOGIN INHERIT NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS PASSWORD {lit(verifier)};',
                 label='create role '+service)
        require(role_matches(s,service,scram_verifier(credentials[service]),admin_password)=='matches',
                'Role verification failed: '+service)
        for i, statement in enumerate(plans[service]):
            ysql(s,db_name(service),'yugabyte',admin_password,statement,label=f'{service} DDL step {i+1}')
        print('Prepared:', db_name(service))
    print('Service roles prepared once for the universe. TCP auth still needs the reviewed Helm rollout.')


def connection_strings(s, credentials):
    result = {}
    for service in SERVICES:
        result[service+'-api'] = (f'Host={service_host(s)};Port=5433;Database={db_name(service)};'
                                 f'Username={role_name(service)};Password={credentials[service]["password"]};'
                                 'SSL Mode=Disable;Timeout=60;Command Timeout=90;Maximum Pool Size=4')
    result['rating-worker'] = result['solutions-api']
    return result


def verify_service_endpoint(s):
    name = s['prefix']+'-yb-tservers'
    svc = json.loads(kubectl('-n',s['namespace'],'get','service',name,'-o','json'))
    require(svc['spec'].get('type','ClusterIP')=='ClusterIP' and not svc['spec'].get('externalIPs'),
            'YSQL service must remain private')
    ep = json.loads(kubectl('-n',s['namespace'],'get','endpoints',name,'-o','json'))
    targets = [a.get('targetRef',{}).get('name') for sub in ep.get('subsets',[])
               if any(p['port']==5433 and p.get('protocol','TCP')=='TCP' for p in sub.get('ports',[]))
               for a in sub.get('addresses',[])]
    require(targets == [pod(s,'tserver')], 'YSQL service must target only the Ready local TServer')


def verify_login(s, service, password):
    # Auth is checked over TCP in the local TServer. Service routing is checked
    # separately by endpoints; do not rely on CNI hairpin behavior from DB pods.
    host = '127.0.0.1'
    sql = 'SELECT current_user, current_database();'
    require(ysql(s,db_name(service),role_name(service),password,sql,host=host,label='service login '+service)
            == role_name(service)+'|'+db_name(service), 'Unexpected login identity')
    for bad in ('', secrets.token_hex(32)):
        result = ysql(s,db_name(service),role_name(service),bad,'SELECT 1;',host=host,allow_failure=True)
        # A transport failure is NOT evidence that authorization is active.
        require(result.returncode != 0 and ('password authentication failed' in result.stderr or
                'no password supplied' in result.stderr), 'Password auth not verified: '+service)
    other = SERVICES[(SERVICES.index(service)+1) % len(SERVICES)]
    result = ysql(s,db_name(other),role_name(service),password,'SELECT 1;',host=host,allow_failure=True)
    require(result.returncode != 0 and ('pg_hba.conf' in result.stderr or 'permission denied for database' in result.stderr),
            'Cross-database denial not verified: '+service)


def get_secret(s):
    raw = kubectl('-n',s['appNamespace'],'get','secret',SECRET,'--ignore-not-found','-o','json')
    return json.loads(raw) if raw else None


def decoded(secret):
    return {k:base64.b64decode(v,validate=True).decode('utf-8') for k,v in secret['data'].items()}


def publish(t,s,credentials):
    verify_cluster(t,s)
    verify_service_endpoint(s)
    ns = json.loads(kubectl('get','namespace',s['appNamespace'],'-o','json'))
    require(ns['metadata'].get('labels',{}).get('taskforge.io/use') in ('k3s-isolated-lab','k3s-v2'), 'Unexpected app namespace owner')
    for service in SERVICES:
        verify_login(s,service,credentials[service]['password'])
    values = connection_strings(s, credentials)
    existing = get_secret(s)
    annotations = {ANNOTATION:t['universeUuid'], SITE_ANNOTATION:s['id']}
    if existing:
        old = existing['metadata'].get('annotations',{})
        if all(old.get(k)==v for k,v in annotations.items()):
            require(decoded(existing)==values, 'Existing authenticated secret differs; rotation requires a separate procedure')
            print('Authenticated secret already matches; no write.')
            return
        require(not old.get(ANNOTATION) and not old.get(SITE_ANNOTATION), 'Existing secret belongs to another universe/site')
        legacy = decoded(existing)
        require(set(legacy) <= set(values) | {'content-api','telegram-quiz-bot'}
                and all('Username=yugabyte;Password=local-only-not-authenticated;' in v for v in legacy.values()),
                'Refusing to replace non-lab or unknown existing DB credentials')
    obj = {'apiVersion':'v1','kind':'Secret','metadata':{'name':SECRET,'namespace':s['appNamespace'],
           'annotations':annotations},'type':'Opaque',
           'data':{k:base64.b64encode(v.encode()).decode() for k,v in values.items()}}
    if existing:
        obj['metadata']['resourceVersion'] = existing['metadata']['resourceVersion']
    kubectl('-n',s['appNamespace'],'replace' if existing else 'create','-f','-',
            data=json.dumps(obj),label='publish local authenticated DB secret')
    print('Published authenticated local YSQL credentials:', s['id'])


def check_local():
    t = load_topology(os.environ['TASKFORGE_DISTRIBUTED_TOPOLOGY'])
    s = select_site(t,os.environ['TASKFORGE_DISTRIBUTED_SITE'])
    require((s['namespace'],s['prefix'],s['appNamespace']) == ('taskforge-k3s-lab-db','taskforge-k3s-lab-yb','taskforge-k3s-lab'),
            'run-local is only for the existing PC lab; use separately reviewed site application manifests elsewhere')
    verify_cluster(t,s)
    verify_service_endpoint(s)
    obj = get_secret(s)
    require(obj is not None, 'Publish authenticated DB credentials first')
    annotations = obj['metadata'].get('annotations',{})
    require(annotations.get(ANNOTATION)==t['universeUuid'] and annotations.get(SITE_ANNOTATION)==s['id'],
            'Existing DB secret does not belong to selected RF3 site')
    values = decoded(obj)
    creds = {}
    for service in SERVICES:
        fields = dict(p.split('=',1) for p in values[service+'-api'].split(';') if p)
        password = fields.get('Password','')
        require(HEX.fullmatch(password), 'Invalid authenticated service credential')
        creds[service] = {'password':password}
    require(values == connection_strings(s,creds), 'Unexpected local connection strings')
    verify_login(s,'identity',creds['identity']['password'])
    print('Authenticated local YSQL connection secret verified; RF3 will not be modified.')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    cmds = parser.add_subparsers(dest='command',required=True)
    p = cmds.add_parser('render'); p.add_argument('topology'); p.add_argument('output')
    p = cmds.add_parser('init-credentials'); p.add_argument('file')
    for cmd in ('check','provision','publish'):
        p = cmds.add_parser(cmd); p.add_argument('topology'); p.add_argument('site')
        if cmd in ('provision','publish'):
            p.add_argument('credentials')
        if cmd=='provision':
            p.add_argument('--apply',action='store_true'); p.add_argument('--ack')
        if cmd=='publish':
            p.add_argument('--ack',required=True)
    cmds.add_parser('check-local')
    args = parser.parse_args()
    try:
        if args.command=='init-credentials': init_credentials(args.file); return 0
        if args.command=='check-local': check_local(); return 0
        t = load_topology(args.topology)
        if args.command=='render': render(t,args.output); return 0
        s = select_site(t,args.site)
        if args.command=='check': verify_cluster(t,s); return 0
        creds = read_credentials(args.credentials)
        if args.command=='provision':
            require(not args.apply or args.ack=='quiesced-rf3', 'Explicit --ack quiesced-rf3 required')
            provision(t,s,creds,getpass.getpass('Existing yugabyte admin password (empty only before auth): '),args.apply)
        elif args.command=='publish':
            require(args.ack=='authenticated-local-ysql','Explicit --ack authenticated-local-ysql required')
            publish(t,s,creds)
        return 0
    except (ValueError, KeyError, TypeError, OSError, subprocess.SubprocessError) as e:
        # JSON parsing can include secret fragments; do not print raw parse errors.
        print('BLOCKED: '+(str(e) if type(e) is ValueError else type(e).__name__),file=sys.stderr)
        return 2


if __name__=='__main__':
    sys.exit(main())
