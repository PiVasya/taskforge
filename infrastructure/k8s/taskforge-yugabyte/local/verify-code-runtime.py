#!/usr/bin/env python3
"""Exercise live local analyzer, signed execution and network isolation; no user/DB writes."""
import json
from pathlib import Path
import subprocess
import sys

NS = 'taskforge-k3s-lab'
SOURCES = {
    'cpp': '#include <iostream>\nint main(){ std::cout << "TF_RUNTIME_OK" << std::endl; }\n',
    'csharp': 'using System;\nConsole.WriteLine("TF_RUNTIME_OK");\n',
    'java': 'public class Main { public static void main(String[] args) { String suffix = "OK"; System.out.println("TF_RUNTIME_" + suffix); } }\n',
    'python': 'print("TF_RUNTIME_OK")\n',
    'pascal': 'program Main; begin writeln(\'TF_RUNTIME_OK\'); end.\n',
    'javascript': 'console.log("TF_RUNTIME_OK");\n',
}


def kube(*args, **kwargs):
    return subprocess.run(['kubectl', *args], check=True, timeout=100, **kwargs)


def post(service, path, body):
    # The real Execution API pod is an authorized caller; no port-forward or exposed runner.
    result = kube('-n', NS, 'exec', '-i', 'deployment/execution-api', '--', 'curl', '--silent', '--show-error',
                  '--max-time', '65', '-H', 'Content-Type: application/json', '--data-binary', '@-',
                  '-w', '\n%{http_code}', f'http://{service}:8080{path}', input=json.dumps(body).encode(), stdout=subprocess.PIPE)
    raw, status = result.stdout.rsplit(b'\n', 1)
    return int(status), json.loads(raw)


def require(condition, reason):
    if not condition:
        raise RuntimeError(reason)


def verify_network():
    # Use live Pod IPs (not DNS or a potentially headless Service). Check
    # reachability from the legitimate caller first; a broken cluster is not proof of isolation.
    for namespace, deployment, port in ((NS, 'identity-api', 8080), (NS, 'redis', 6379),
                                       (NS, 'code-analyzer', 8080),
                                       ('taskforge-k3s-lab-db', None, 5433)):
        if deployment:
            raw = kube('-n', namespace, 'get', 'pods', '-l', f'app={deployment}', '-o', 'json', stdout=subprocess.PIPE).stdout
            pods = [p for p in json.loads(raw)['items'] if p.get('status', {}).get('phase') == 'Running' and not p['metadata'].get('deletionTimestamp')]
            require(len(pods) == 1, f'expected one running {deployment} pod')
            ip = pods[0]['status']['podIP']
        else:
            ip = kube('-n', namespace, 'get', 'pod', 'taskforge-k3s-lab-yb-yb-tserver-0', '-o', 'jsonpath={.status.podIP}', stdout=subprocess.PIPE).stdout.decode().strip()
        import ipaddress
        ipaddress.ip_address(ip)
        kube('-n', NS, 'exec', 'deployment/execution-api', '--', 'bash', '-ec',
             "timeout 5 bash -c 'exec 3<>/dev/tcp/$1/$2' _ \"$1\" \"$2\"", '_', ip, str(port))
        kube('-n', NS, 'exec', 'deployment/cpp-runner', '--', 'bash', '-ec',
             "set +e; timeout 3 bash -c 'exec 3<>/dev/tcp/$1/$2' _ \"$1\" \"$2\"; rc=$?; test \"$rc\" = 124 || test \"$rc\" = 1", '_', ip, str(port))
        print(f'PASS: cpp-runner cannot connect to {deployment or "YSQL"}:{port}', flush=True)


def interactive(service, message):
    # The same newline-delimited protocol used by the real Execution API.
    raw = kube('-n', NS, 'exec', '-i', 'deployment/execution-api', '--', 'bash', '-ec',
               'exec 3<>/dev/tcp/$1/9090; printf \'{"type":"reserve"}\\n\' >&3; '
               'IFS= read -r -t 5 reserved <&3; test "$reserved" = \'{"type":"reserved"}\'; '
               'IFS= read -r msg; printf "%s\\n" "$msg" >&3; timeout 65 cat <&3',
               '_', service, input=(json.dumps(message) + '\n').encode(), stdout=subprocess.PIPE).stdout
    return [json.loads(line) for line in raw.splitlines() if line.strip()]


def verify_interactive_pool():
    # Two real sandbox Pods, both executing and waiting for independent input.
    # Kubernetes discovery and TCP probes run in the permitted Execution API Pod.
    import ipaddress
    raw = kube('-n', NS, 'exec', 'deployment/execution-api', '--',
               'getent', 'ahostsv4', 'python-runner-pool', stdout=subprocess.PIPE).stdout.decode()
    addresses = sorted({str(ipaddress.IPv4Address(line.split()[0]))
                        for line in raw.splitlines() if line.strip()})
    require(len(addresses) >= 2, 'Python interactive pool needs at least two ready sandbox Pods')
    code = ('print("TF_POOL_READY", flush=True)\n'
            'value = input()\nprint("TF_POOL_VALUE:" + value, flush=True)\n'
            'input()\nprint("TF_POOL_DONE", flush=True)\n')
    status, analysis = post('code-analyzer', '/analyze',
                            {'language': 'python', 'profile': 'standard', 'source': code})
    require(status == 200 and analysis.get('ok') is True and isinstance(analysis.get('attestation'), dict),
            'Python pool fixture did not receive analyzer approval')
    start = {'type': 'start', 'language': 'python', 'code': code, 'columns': 80, 'rows': 24,
             'timeLimitMs': 30000, 'memoryLimitMb': 256, 'attestation': analysis['attestation']}
    script = r'''
trap 'exec 3>&- 4>&- 5>&- 6>&-' EXIT
read_until() {
  local fd=$1 label=$2 marker=$3 line
  while IFS= read -r -t 10 -u "$fd" line; do
    printf '%s\t%s\n' "$label" "$line"
    if [[ "$line" == *"$marker"* ]]; then return 0; fi
  done
  return 1
}
IFS= read -r start
exec 3<>/dev/tcp/$1/9090
printf '{"type":"reserve"}\n' >&3
read_until 3 A '"type":"reserved"'
exec 4<>/dev/tcp/$2/9090
printf '{"type":"reserve"}\n' >&4
read_until 4 B '"type":"reserved"'
exec 5<>/dev/tcp/$1/9090
printf '{"type":"reserve"}\n' >&5
read_until 5 BUSY '"type":"busy"'
exec 5>&-
printf '%s\n' "$start" >&3
printf '%s\n' "$start" >&4
read_until 3 A TF_POOL_READY
read_until 4 B TF_POOL_READY
printf '%s\n' '{"type":"input","data":"one\n"}' >&3
printf '%s\n' '{"type":"input","data":"two\n"}' >&4
read_until 3 A TF_POOL_VALUE:one
read_until 4 B TF_POOL_VALUE:two
exec 3>&-
# This bounded retry is a test assertion waiting for cleanup, not a production
# worker poll. The second terminal stays running while the first disconnects.
reserved=''
for attempt in {1..50}; do
  exec 6<>/dev/tcp/$1/9090
  printf '{"type":"reserve"}\n' >&6
  IFS= read -r -t 2 reserved <&6
  if [[ "$reserved" == *'"type":"reserved"'* ]]; then break; fi
  [[ "$reserved" == *'"type":"busy"'* ]]
  exec 6>&-
  sleep 0.2
done
[[ "$reserved" == *'"type":"reserved"'* ]]
printf 'C\t%s\n' "$reserved"
printf '%s\n' "$start" >&6
printf '%s\n' '{"type":"input","data":"done\n"}' >&4
read_until 4 B '"type":"exit"'
read_until 6 C TF_POOL_READY
printf '%s\n' '{"type":"input","data":"fresh\n"}' >&6
read_until 6 C TF_POOL_VALUE:fresh
printf '%s\n' '{"type":"input","data":"done\n"}' >&6
read_until 6 C '"type":"exit"'
'''
    raw = kube('-n', NS, 'exec', '-i', 'deployment/execution-api', '--', 'timeout', '75',
               'bash', '-ec', script, '_', *addresses[:2], input=(json.dumps(start) + '\n').encode(),
               stdout=subprocess.PIPE).stdout.decode()
    messages = {'A': [], 'B': [], 'C': [], 'BUSY': []}
    for line in raw.splitlines():
        label, payload = line.split('\t', 1)
        messages[label].append(json.loads(payload))
    for label, expected in (('A', 'one'), ('B', 'two'), ('C', 'fresh')):
        output = ''.join(message.get('data', '') for message in messages[label] if message.get('type') == 'output')
        require('TF_POOL_VALUE:' + expected in output, f'Python pool {label}: independent input/output failed')
        for other in {'one', 'two', 'fresh'} - {expected}:
            require('TF_POOL_VALUE:' + other not in output, f'Python pool {label}: mixed terminal output')
        require(not any(message.get('type') == 'error' for message in messages[label]),
                f'Python pool {label}: runner error')
    require(any(message.get('type') == 'busy' for message in messages['BUSY']),
            'Python pool admitted two jobs into one sandbox')
    for label in ('B', 'C'):
        require(any(message.get('type') == 'exit' and message.get('exitCode') == 0 for message in messages[label]),
                f'Python pool {label}: terminal did not finish cleanly')
    print('PASS: two Python sandbox terminals run concurrently; input/output isolated; disconnect frees only its slot', flush=True)


def verify_sql_engines():
    kube('-n', NS, 'exec', 'deployment/sql-worker', '--', '/app/sql-worker', 'self-test-isolation')
    raw = kube('-n', NS, 'exec', 'deployment/sql-worker', '--', '/app/sql-worker', 'ready', stdout=subprocess.PIPE).stdout
    data = json.loads(raw)
    ready = {e.get('engine') for e in data.get('engines', []) if e.get('ready') is True and e.get('profile')}
    require(data.get('ready') is True and {'sqlite', 'postgresql', 'mysql'} <= ready,
            'Not all three SQL engines registered ready immutable profiles')
    print('PASS: native SQL worker isolation and all three SQL engine profiles ready', flush=True)


def verify():
    verify_network()
    for language, code in SOURCES.items():
        status, analysis = post('code-analyzer', '/analyze', {'language': language, 'profile': 'standard', 'source': code})
        att = analysis.get('attestation')
        require(status == 200 and analysis.get('ok') is True and isinstance(att, dict), f'{language}: mandatory analyzer/attestation failed ({status})')
        req = {'code': code, 'input': '', 'timeLimitMs': 10000, 'memoryLimitMb': 256}
        service = f'{language}-runner'
        status, response = post(service, '/run', req)
        require(status == 403 and response.get('status') == 'policy_error', f'{language}: missing attestation was not rejected')
        status, response = post(service, '/run', {**req, 'code': code + '\n', 'attestation': att})
        require(status == 403 and response.get('status') == 'policy_error', f'{language}: altered source was not rejected')
        status, response = post(service, '/run', {**req, 'attestation': att})
        require(status == 200 and response.get('exitCode') == 0 and response.get('stdout', '').strip() == 'TF_RUNTIME_OK',
                f'{language}: signed execution failed (HTTP {status}, status={response.get("status")}, exit={response.get("exitCode")})')
        batch = {'code': code, 'timeLimitMs': 10000, 'memoryLimitMb': 256,
                 'tests': [{'input': '', 'expectedOutput': 'TF_RUNTIME_OK\n', 'isHidden': False}]}
        status, response = post(service, '/run-tests', batch)
        require(status == 403 and response.get('status') == 'policy_error', f'{language}: batch without attestation accepted')
        status, response = post(service, '/run-tests', {**batch, 'code': code + '\n', 'attestation': att})
        require(status == 403 and response.get('status') == 'policy_error', f'{language}: batch altered source accepted')
        status, response = post(service, '/run-tests', {**batch, 'attestation': att})
        results = response.get('results', [])
        require(status == 200 and len(results) == 1 and results[0].get('passed') is True,
                f'{language}: signed batch test failed')
        if language != 'javascript':
            status, analysis = post('code-analyzer', '/analyze', {'language': language, 'profile': 'standard', 'source': code})
            require(status == 200 and analysis.get('ok') is True and isinstance(analysis.get('attestation'), dict), f'{language}: interactive analysis failed')
            start = {'type': 'start', 'language': language, 'code': code, 'columns': 80, 'rows': 24,
                     'timeLimitMs': 10000, 'memoryLimitMb': 256}
            rejected = interactive(service, start)
            require(any(x.get('type') == 'error' for x in rejected) and not any(x.get('type') == 'output' for x in rejected), f'{language}: interactive missing attestation accepted')
            altered = interactive(service, {**start, 'code': code + '\n', 'attestation': analysis['attestation']})
            require(any(x.get('type') == 'error' for x in altered) and not any(x.get('type') == 'output' for x in altered), f'{language}: interactive modified source accepted')
            messages = interactive(service, {**start, 'attestation': analysis['attestation']})
            output = ''.join(x.get('data', '') for x in messages if x.get('type') == 'output')
            require('TF_RUNTIME_OK' in output and any(x.get('type') == 'exit' and x.get('exitCode') == 0 for x in messages), f'{language}: interactive signed execution failed')
        print(f'PASS: {language} signed run, batch and supported interactive mode; missing/modified attestation rejected', flush=True)
    verify_interactive_pool()
    verify_sql_engines()


if __name__ == '__main__':
    try:
        subprocess.run([str(Path(__file__).with_name('guard-local-context.sh'))], check=True)
        verify()
    except (RuntimeError, ValueError, OSError, subprocess.SubprocessError) as exc:
        sys.exit(f'BLOCKED: live code runtime verification failed: {exc}')
