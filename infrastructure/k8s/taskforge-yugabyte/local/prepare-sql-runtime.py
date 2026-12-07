#!/usr/bin/env python3
"""Pin dedicated student SQL images and reconcile independent lab credentials.

Never read legacy Compose, service DB credentials or other namespaces. Only the
selected local K3s CRI and explicitly owned namespace are used.
"""
import argparse
import base64
import json
import os
from pathlib import Path
import re
import secrets
import subprocess
import sys
import tempfile

NS = 'taskforge-k3s-lab'
SECRET = 'taskforge-sql-secrets'
FIELDS = ('SQL_POSTGRES_PASSWORD', 'SQL_MYSQL_PASSWORD', 'SQL_SANDBOX_MARKER')
PIN = re.compile(r'(?:docker.io/library/)?(postgres|mysql)@sha256:[0-9a-f]{64}')
MYSQL_MODERN = 'mysql@sha256:3466ba4a4828aa8d46fb7c3bc16b67b781c98413cf4ea0fac6feaa6e881faa26'
MYSQL_BASELINE = 'mysql@sha256:f7a8e140a7d6d1e6e0c99eeb0489c50a186ee4ac44ff55323a176529b9a43d33'


def run(*args, **kwargs):
    return subprocess.run(args, check=True, timeout=360, **kwargs)


def mysql_image():
    if os.uname().machine == 'x86_64':
        flags = next((set(line.split(':', 1)[1].split()) for line in Path('/proc/cpuinfo').read_text().splitlines() if line.startswith('flags') and ':' in line), set())
        if not {'cx16', 'lahf_lm', 'popcnt', 'pni', 'ssse3', 'sse4_1', 'sse4_2'} <= flags:
            return MYSQL_BASELINE
    return MYSQL_MODERN


def pin(image):
    # Use the same CRI as Kubernetes, never an ambient Docker context.
    prefix = ('sudo', 'k3s', 'crictl')
    run_inspect = subprocess.run((*prefix, 'inspecti', image), capture_output=True, timeout=30)
    if run_inspect.returncode:
        run(*prefix, 'pull', image, stdout=sys.stderr)
        run_inspect = run(*prefix, 'inspecti', image, capture_output=True)
    digests = json.loads(run_inspect.stdout)['status'].get('repoDigests', [])
    name = image.split('@')[0].split(':')[0]
    valid = [x for x in digests if PIN.fullmatch(x) and PIN.fullmatch(x).group(1) == name and ('@' not in image or x.split('@')[1] == image.split('@')[1])]
    if not valid:
        raise ValueError('SQL image has no matching immutable registry digest')
    return valid[0]


def cluster_secret():
    ns = run('kubectl', 'get', 'namespace', NS, '--ignore-not-found', '-o', 'name', capture_output=True, text=True).stdout.strip()
    if not ns:
        return None
    raw = run('kubectl', '-n', NS, 'get', 'secret', SECRET, '--ignore-not-found', '-o', 'json', capture_output=True, text=True).stdout
    return json.loads(raw) if raw.strip() else None


def validate(values):
    if not isinstance(values, dict) or set(values) != set(FIELDS) | {'postgres', 'mysql'}:
        raise ValueError('Invalid SQL runtime file')
    for key in FIELDS:
        if not re.fullmatch('[0-9a-f]{64}', values[key]):
            raise ValueError('Invalid SQL credential format')
    for key in ('postgres', 'mysql'):
        match = PIN.fullmatch(values[key])
        if not match or match.group(1) != key:
            raise ValueError('Invalid SQL image pin')


def secret_values(values):
    return {key: values[key] for key in FIELDS} | {
        'SQL_POSTGRES_RUNTIME_DIGEST': values['postgres'].split('@')[1],
        'SQL_MYSQL_RUNTIME_DIGEST': values['mysql'].split('@')[1],
    }


def prepare(path, existing, resolve=pin):
    if path.is_symlink() or path.parent.is_symlink():
        raise ValueError('Refusing symlinked SQL runtime configuration')
    if path.exists():
        if not path.is_file() or path.stat().st_mode & 0o077:
            raise ValueError('SQL runtime file must be private (0600)')
        values = json.loads(path.read_text())
        validate(values)
    else:
        if existing is not None:
            raise ValueError('Existing SQL secret requires original runtime file; no rotation')
        values = {key: secrets.token_hex(32) for key in FIELDS}
        values.update(postgres=resolve('postgres:18-bookworm'), mysql=resolve(mysql_image()))
        validate(values)
        path.parent.mkdir(mode=0o700, parents=True, exist_ok=True)
        fd, tmp = tempfile.mkstemp(prefix='.sql-runtime-', dir=path.parent)
        try:
            with os.fdopen(fd, 'w') as stream:
                json.dump(values, stream)
                stream.flush()
                os.fsync(stream.fileno())
            os.link(tmp, path)  # Atomic, never overwrite a concurrent configuration.
        finally:
            os.unlink(tmp)
    if existing is not None:
        data = existing.get('data', {})
        if set(data) != set(secret_values(values)) or any(base64.b64decode(data[key], validate=True).decode() != value for key, value in secret_values(values).items()):
            raise ValueError('Local SQL runtime and cluster secret differ; no rotation')
    return values


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--apply', action='store_true')
    args = parser.parse_args()
    # Guard prints cluster identity to stderr; stdout contains only image pins.
    run(str(Path(__file__).with_name('guard-local-context.sh')), stdout=sys.stderr)
    path = Path.home() / '.config/taskforge-k3s-lab/sql-runtime.json'
    existing = cluster_secret()
    values = prepare(path, existing)
    if args.apply:
        if existing is None:
            manifest = {'apiVersion': 'v1', 'kind': 'Secret', 'metadata': {'name': SECRET, 'namespace': NS}, 'type': 'Opaque', 'stringData': secret_values(values)}
            # Never include secret material in command arguments or logs.
            run('kubectl', 'create', '-f', '-', input=json.dumps(manifest), text=True, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE)
    else:
        print(json.dumps({key: values[key] for key in ('postgres', 'mysql')}))


if __name__ == '__main__':
    try:
        main()
    except (ValueError, KeyError, TypeError, OSError, subprocess.SubprocessError):
        # Do not echo subprocess output or raw JSON; it may contain secrets.
        print('BLOCKED: unable to verify or prepare isolated SQL runtime (check private sql-runtime.json and local K3s image/secret availability).', file=sys.stderr)
        sys.exit(2)
