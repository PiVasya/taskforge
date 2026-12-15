#!/usr/bin/env python3
"""Bounded read-only latency evidence for the owned unified cluster."""
from __future__ import annotations

import argparse
import concurrent.futures
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import time
from datetime import datetime, timezone


# Do not collect command lines, environment, raw SQL, JWTs, request bodies,
# Kubernetes Secrets, journal messages or arbitrary application log lines.
HOST = r'''set -u
printf '\n=== cpu ===\n'
getconf _NPROCESSORS_ONLN; awk -F: '/^model name/ {print $2; exit}' /proc/cpuinfo
printf '\n=== memory ===\n'; free -m
printf '\n=== cpu/memory/io pressure ===\n'; for p in cpu memory io; do echo "$p"; cat "/proc/pressure/$p" 2>/dev/null || true; done
printf '\n=== block devices ===\n'; lsblk -d -o NAME,ROTA,TYPE,SIZE,MODEL
printf '\n=== filesystems ===\n'; df -h -t ext4 -t xfs -t btrfs -t zfs
printf '\n=== VM samples (first row since boot) ===\n'; vmstat -w 1 6
if command -v iostat >/dev/null 2>&1; then iostat -dxz 1 5; else echo 'iostat unavailable'; fi
printf '\n=== TCP counters ===\n'; cat /proc/net/snmp /proc/net/netstat
printf '\n=== PCIe error counters ===\n'; for p in /sys/bus/pci/devices/*/aer_dev_correctable /sys/bus/pci/devices/*/aer_dev_nonfatal /sys/bus/pci/devices/*/aer_dev_fatal; do [ ! -r "$p" ] || { echo "$p"; cat "$p"; }; done
printf '\n=== VPN interface counters ===\n'; ip -s link show dev "$1"; shift
printf '\n=== VPN round trips ===\n'; for ip in "$@"; do echo "$ip"; ping -n -q -c 10 -i 0.2 -W 1 "$ip" || true; done
printf '\n=== cgroup CPU and IO ===\n'; for p in /sys/fs/cgroup/cpu.stat /sys/fs/cgroup/io.stat; do [ ! -r "$p" ] || cat "$p"; done
'''

# psql/ysqlsh is launched in the owned TServer container. The password is
# provided via stdin, never argv, stdout, logs or the collected report.
SOCKET = r'''set -eu
set -- /tmp/.yb.*
[ "$#" -eq 1 ] && [ -d "$1" ]
export PGCONNECT_TIMEOUT=8 PGOPTIONS='-c statement_timeout=8000 -c default_transaction_read_only=on'
exec ysqlsh -X -w -h "$1" -p 5433 -U yugabyte -d yugabyte -v ON_ERROR_STOP=1 -Atq
'''
TCP = r'''set -eu
IFS= read -r PGPASSWORD
export PGPASSWORD PGSSLMODE=disable PGCONNECT_TIMEOUT=8 PGOPTIONS='-c statement_timeout=8000 -c default_transaction_read_only=on'
start=$(date +%s%N)
ysqlsh -X -w -h "$1" -p 5433 -U "$2" -d "$3" -v ON_ERROR_STOP=1 -Atq
end=$(date +%s%N)
printf 'client_elapsed_ns=%s\n' "$((end-start))"
'''
METRICS = r'''set -eu
url="http://127.0.0.1:$1/prometheus-metrics"
if command -v curl >/dev/null 2>&1; then exec curl -fsS --max-time 8 "$url"; fi
exec wget -q -T 8 -O - "$url"
'''
PING = r'''set -u
command -v ping >/dev/null 2>&1 || exit 127
for ip in "$@"; do echo "$ip"; ping -n -q -c 5 -i 0.2 -W 1 "$ip" || true; done
'''

# Numeric metric lines only. Strip labels (some metric variants include
# statement names, addresses or other data). Keep peer/tablet IDs separately
# from the official read-only yb-admin inventory; never collect /rpcz.
METRIC = re.compile(r'^([a-zA-Z_:][a-zA-Z0-9_:]*)(?:\{.*\})?\s+([-+]?(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][-+]?\d+)?)\s*(?:\d+)?$')
INTEREST = re.compile(r'latency|handler_latency|rpc|raft|consensus|rocksdb|wal|log_sync|disk|compaction|cache|memory|cpu|queue|retry|retrans|read|write|connection|catalog|clock|safe_time|heartbeat', re.I)
TABLES = {'education': ('Courses',), 'tasks': ('Assignments',),
          'solutions': ('SolutionSubmissions', 'TaskAttempts', 'UserImageTaskSolutions'),
          'identity': ('Users', 'BlockedAccounts')}
TRACE = re.compile(r'\bTFPERF (?:SUMMARY|OP|POOL)\b')
# Allowlist fields, rather than archive whole raw lines from arbitrary code.
TRACE_KEYS = frozenset('trace service kind detail peer child outcome endMs durationMs method route status dbOpenCount dbOpenMs dbPhysicalCount dbPhysicalMs dbCloseCount dbCloseMs dbErrorCount dbErrorMs sqlCount sqlMs readerCount readerMs txCount txMs redisCount redisMs cacheCount cacheMs httpCount httpMs httpSendCount httpSendMs httpReadCount httpReadMs waitCount waitMs coveredMs unmeasuredMs intervalsComplete'.split())
TRACE_VALUE = re.compile(r'^[A-Za-z0-9_./{}:,+?=\-]+$')


def metric_totals(raw):
    out = {}
    for line in raw.splitlines():
        match = METRIC.fullmatch(line)
        if match and INTEREST.search(match[1]):
            value = float(match[2])
            out[match[1]] = out.get(match[1], 0.0) + value
    return out


def trace_rows(raw, pod, node):
    for line in raw.splitlines():
        match = TRACE.search(line)
        if not match:
            continue
        # All trace metadata comes from the existing diagnostics allowlist.
        fields = {}
        for word in line[match.end():].split():
            key, sep, value = word.partition('=')
            if sep and key in TRACE_KEYS and TRACE_VALUE.fullmatch(value):
                fields[key] = value
        if re.fullmatch(r'[a-f0-9]{32}', fields.get('trace', '')):
            yield dict(pod=pod, node=node, record=match[0], **fields)


class Collector:
    def __init__(self, c, out, kube, creds):
        self.c, self.out, self.kube, self.creds = c, out, kube, creds
        self.errors = []

    def write(self, name, value):
        path = self.out / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(value if isinstance(value, str) else json.dumps(value, indent=2, ensure_ascii=False)+'\n')

    def run(self, args, data=None, timeout=30):
        start = time.monotonic()
        try:
            result = subprocess.run(args, input=data, text=True, capture_output=True, timeout=timeout)
            if result.returncode:
                return None, {'ok': False, 'returncode': result.returncode, 'elapsedMs': round((time.monotonic()-start)*1000, 3)}
            return result.stdout, {'ok': True, 'elapsedMs': round((time.monotonic()-start)*1000, 3)}
        except (OSError, subprocess.TimeoutExpired) as error:
            return None, {'ok': False, 'error': type(error).__name__, 'elapsedMs': round((time.monotonic()-start)*1000, 3)}

    def k(self, *args, data=None, timeout=30):
        return self.run(['kubectl','--kubeconfig',self.c['kubeconfig'],f'--request-timeout={timeout}s',*args], data, timeout)

    def record(self, name, pair):
        raw, state = pair
        self.write(name+'.status.json', state)
        if raw is not None:
            self.write(name, raw)
        else:
            self.errors.append(name)
        return raw

    def exec(self, pod, container, script, *args, data=None, timeout=35):
        return self.k('-n', self.c['dbNamespace'], 'exec', '-i', pod, '-c', container, '--', 'sh','-ec',script,'diagnostic',*args, data=data, timeout=timeout)

    def host(self, node):
        # Do not use sudo, edit SSH config, install software, or run interactive commands.
        command = ['sh', '-s', '--']
        if not node.get('local', False):
            command = ['ssh','-o','BatchMode=yes','-o','ConnectTimeout=5','-o','StrictHostKeyChecking=yes',
                       *(['-p',str(node['sshPort'])] if 'sshPort' in node else []), node['sshHost'], 'sh','-s','--']
        arguments = [node.get('vpnInterface',self.c['vpnInterface']), *[n['vpnAddress'] for n in self.c['nodes'] if n != node]]
        self.record(f"hosts/{node['name']}.txt", self.run(command+arguments, HOST, 45))

    def snapshot(self, dbpods, tag):
        for item in dbpods:
            pod, node, ip, component = item
            ports = [('9000','tserver'),('13000','ysql')] if component == 'tserver' else [('7000','master')]
            for port,label in ports:
                raw, state = self.exec(pod,'yb-'+component,METRICS,port,timeout=20)
                name = f'metrics/{tag}-{node}-{label}'
                self.write(name+'.status.json', state)
                if raw is None:
                    self.errors.append(name)
                else:
                    self.write(name+'.json', {'utc':datetime.now(timezone.utc).isoformat(),'metrics':metric_totals(raw)})

    def ysql(self, item, peers):
        pod,node,ip,component=item
        name=f'ysql/{node}'
        # Socket session startup + individual statements. SELECT 1 is not a
        # substitute for distributed table reads. Compare both.
        session_sql = r'''\timing on
SELECT 1;
SELECT 1;
SELECT 1;
SELECT wait_event_type, wait_event, state, count(*) FROM pg_stat_activity WHERE pid <> pg_backend_pid() GROUP BY 1,2,3 ORDER BY 1,2,3;
SELECT client_addr,datname,count(*) FROM pg_stat_activity WHERE client_addr IS NOT NULL GROUP BY 1,2 ORDER BY 1,2;
SELECT name,setting,unit FROM pg_settings WHERE name IN ('max_connections','statement_timeout','yb_read_from_followers','yb_follower_read_staleness_ms','yb_enable_read_committed_isolation','yb_enable_pg_locking','shared_buffers','work_mem') ORDER BY 1;
'''
        self.record(name+'/socket.txt',self.exec(pod,'yb-tserver',SOCKET,data=session_sql,timeout=35))
        # DB pods are not application clients in the private Service policy.
        # Do not bypass that policy to probe the Service from a DB container.
        # Record the endpoint topology separately and compare loopback reads.
        for service,tables in TABLES.items():
            password=self.creds[service]['password']
            if service == 'education':
                for i in range(3):
                    self.record(name+f'/fresh-connect-{i+1}.txt', self.exec(pod,'yb-tserver',TCP,'127.0.0.1','tf_'+service,'taskforge_k3s_'+service,data=password+'\n\\timing on\nSELECT 1;\n',timeout=25))
            sql = '\\timing on\nSELECT 1;\nSELECT 1;\n'
            for table in tables:
                sql+=f'SELECT count(*) FROM (SELECT 1 FROM public."{table}" LIMIT 100) q;\n'
            self.record(name+f'/{service}-loopback.txt',self.exec(pod,'yb-tserver',TCP,'127.0.0.1','tf_'+service,'taskforge_k3s_'+service,data=password+'\n'+sql,timeout=50))
            # Same physical connection, warm both modes, check scope after COMMIT.
            compare = '\\timing on\nSHOW yb_read_from_followers;\n'
            for mode in ('false','true','false','true'):
                compare+=f'\\echo follower={mode}\nBEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY;\nSET LOCAL yb_follower_read_staleness_ms=30000;\nSET LOCAL yb_read_from_followers={mode};\nSHOW transaction_read_only;\n'
                for table in tables:
                    compare+=f'SELECT count(*) FROM (SELECT 1 FROM public."{table}" LIMIT 100) q;\n'
                compare+='COMMIT;\nSHOW yb_read_from_followers;\n'
            self.record(name+f'/{service}-warm-comparison.txt',self.exec(pod,'yb-tserver',TCP,'127.0.0.1','tf_'+service,'taskforge_k3s_'+service,data=password+'\n'+compare,timeout=90))
        # Independent pod-network RTT samples; absence of ping is recorded.
        self.record(name+'/pod-rtt.txt',self.exec(pod,'yb-tserver',PING,*[p[2] for p in peers if p!=item],timeout=25))
        # Query-level totals: no query text, no reset, no query parameters.
        for service in TABLES:
            password=self.creds[service]['password']
            sql='SELECT queryid,calls,round(total_exec_time::numeric,3),round(mean_exec_time::numeric,3),rows FROM pg_stat_statements ORDER BY total_exec_time DESC LIMIT 40;\n'
            self.record(name+f'/{service}-statements.txt',self.exec(pod,'yb-tserver',TCP,'127.0.0.1','tf_'+service,'taskforge_k3s_'+service,data=password+'\n'+sql,timeout=20))

    def admin(self, dbpods):
        master=next(p for p in dbpods if p[3]=='master')
        addresses=','.join(p[2]+':7100' for p in dbpods if p[3]=='master')
        def admin(name,*args):
            self.record('tablets/'+name,self.k('-n',self.c['dbNamespace'],'exec',master[0],'-c','yb-master','--','/home/yugabyte/bin/yb-admin','--master_addresses',addresses,*args,timeout=35))
        admin('masters.txt','list_all_masters')
        admin('tservers.txt','list_all_tablet_servers')
        for service,tables in TABLES.items():
            for table in tables:
                admin(service+'-'+table+'.txt','list_tablets','ysql.taskforge_k3s_'+service,table,'0','JSON','include_followers')

    def collect(self, since, seconds):
        apppods=self.kube.get('pods',namespace=self.c['namespace'])['items']
        dbobjects=self.kube.get('pods',namespace=self.c['dbNamespace'])['items']
        allpods=apppods+dbobjects
        self.write('pods.json',[{'pod':p['metadata']['name'],'namespace':p['metadata']['namespace'],'node':p['spec'].get('nodeName'),'ip':p['status'].get('podIP'),'phase':p['status'].get('phase'),'containers':[{'name':x['name'],'ready':x.get('ready'),'restartCount':x.get('restartCount')} for x in p['status'].get('containerStatuses',[])]} for p in allpods])
        dbpods=[]
        for p in dbobjects:
            name=p['metadata']['name']
            for component in ('master','tserver'):
                if re.fullmatch(re.escape(self.c['database']['prefix'])+'-yb-'+component+r'-\d+',name) and p['status'].get('phase')=='Running' and p['status'].get('podIP'):
                    dbpods.append((name,p['spec']['nodeName'],p['status']['podIP'],component))
        tservers=[p for p in dbpods if p[3]=='tserver']
        expected={n['name'] for n in self.c['nodes'] if n['roles']['database']}
        if {p[1] for p in tservers}!=expected or len(tservers)!=len(expected) or sum(p[3]=='master' for p in dbpods)!=3:
            raise ValueError('Database pod inventory is not the expected running RF3 cluster')
        # Current Redis endpoints and actual storage topology; no Secret objects.
        services=self.kube.get('services',namespace=self.c['namespace'])['items']
        self.write('redis-services.json',[{'name':s['metadata']['name'],'clusterIP':s['spec'].get('clusterIP'),'policy':s['spec'].get('internalTrafficPolicy'),'selector':s['spec'].get('selector')} for s in services if 'redis' in s['metadata']['name']])
        sql_service=self.kube.get('service','taskforge-ysql',namespace=self.c['dbNamespace'])
        slices=self.kube.get('endpointslices',namespace=self.c['dbNamespace'])['items']
        self.write('ysql-service.json', {'policy':sql_service['spec'].get('internalTrafficPolicy'),
            'endpoints':[{'node':e.get('nodeName'),'addresses':e.get('addresses'),'conditions':e.get('conditions')}
                for s in slices if s['metadata'].get('labels',{}).get('kubernetes.io/service-name')=='taskforge-ysql'
                for e in s.get('endpoints',[])]})
        self.record('nodes-top.txt',self.k('top','nodes',timeout=15))
        self.record('pods-top.txt',self.k('-n',self.c['dbNamespace'],'top','pods','--containers',timeout=15))
        self.snapshot(dbpods,'before')
        # Host samples run concurrently; YSQL benchmark runs sequentially to
        # avoid artificially stressing the same RF3 tablets from three nodes.
        with concurrent.futures.ThreadPoolExecutor(max_workers=min(8,len(self.c['nodes']))) as pool:
            futures=[pool.submit(self.host,n) for n in self.c['nodes']]
            for p in tservers:
                print('Measuring '+p[1],flush=True)
                self.ysql(p,tservers)
            for future in futures: future.result()
        self.admin(dbpods)
        if seconds: time.sleep(seconds)
        self.snapshot(dbpods,'after')
        for p in apppods:
            app=p['metadata'].get('labels',{}).get('app','')
            if not app.endswith('-api') or p['status'].get('phase')!='Running': continue
            name=p['metadata']['name']
            raw,state=self.k('-n',self.c['namespace'],'logs',name,'--since='+since,'--tail=15000',timeout=30)
            target='traces/'+name+'.jsonl'
            self.write(target+'.status.json',state)
            if raw is None: self.errors.append(target)
            else: self.write(target,''.join(json.dumps(row)+'\n' for row in trace_rows(raw,name,p['spec'].get('nodeName'))))
        self.write('summary.json',{'createdUtc':datetime.now(timezone.utc).isoformat(),'failedOrUnavailable':sorted(self.errors),'notes':['Read-only SQL; no stat reset.','TCP wall clock includes Kubernetes exec overhead.','Prometheus metric labels are aggregated; counters can reset if a pod restarts.','Host SSH requires an existing trusted key; failures are not hidden.','Not a live user-journey or load test.']})


def main(argv=None):
    os.umask(0o077)
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('output',type=Path)
    parser.add_argument('--config',type=Path,default=Path.home()/'.config/taskforge-cluster/cluster.json')
    parser.add_argument('--repo',type=Path,default=Path.cwd())
    parser.add_argument('--since',default='20m')
    parser.add_argument('--seconds',type=int,default=15)
    args=parser.parse_args(argv)
    if not re.fullmatch(r'[1-9][0-9]?[mh]',args.since) or not 0<=args.seconds<=120: parser.error('Invalid bounded sampling interval')
    root=args.repo.resolve()
    if not (root/'devops/cluster/tf.py').is_file(): parser.error('Run from the TaskForge repository root, or set --repo')
    sys.path.insert(0,str(root/'devops/cluster'))
    import tf
    from ysql_security import read_credentials
    config=args.config.expanduser().resolve()
    c=tf.load(config)
    kube=tf.Kube(c)
    tf.guard(c,config.parent,kube,initialize=False)
    out=args.output.expanduser().resolve()
    if out.exists() or out.is_relative_to(root): parser.error('Choose a new private report directory outside the repository')
    creds=read_credentials(config.parent/'db-credentials.json')
    out.mkdir(mode=0o700,parents=True)
    collector=Collector(c,out,kube,creds)
    try:
        collector.collect(args.since,args.seconds)
    except Exception as error:
        collector.write('incomplete.json',{'errorType':type(error).__name__})
        print('Incomplete diagnostics: '+type(error).__name__,file=sys.stderr)
        return 2
    print('Report: '+str(out))
    print('Unavailable or failed probes: '+str(len(collector.errors))+' (see summary.json)')
    return 0


if __name__=='__main__':
    raise SystemExit(main())
