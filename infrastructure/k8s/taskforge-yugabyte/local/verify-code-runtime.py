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
               'exec 3<>/dev/tcp/$1/9090; IFS= read -r msg; printf "%s\\n" "$msg" >&3; timeout 65 cat <&3',
               '_', service, input=(json.dumps(message) + '\n').encode(), stdout=subprocess.PIPE).stdout
    return [json.loads(line) for line in raw.splitlines() if line.strip()]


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
    verify_sql_engines()


if __name__ == '__main__':
    try:
        subprocess.run([str(Path(__file__).with_name('guard-local-context.sh'))], check=True)
        verify()
    except (RuntimeError, ValueError, OSError, subprocess.SubprocessError) as exc:
        sys.exit(f'BLOCKED: live code runtime verification failed: {exc}')
