#!/usr/bin/env python3
"""Fail closed before replacing secrets on a reused local lab; never print values."""
import base64
import json
from pathlib import Path
import subprocess
import sys

FIELDS = {'JWT_KEY': 'Jwt__Key', 'INTERNAL_KEY': 'InternalApi__Key',
          'REDIS_PASSWORD': 'REDIS_PASSWORD', 'RABBITMQ_PASSWORD': 'RABBITMQ_PASSWORD'}
S3_FIELDS = {key: key for key in ('S3_ACCESS_KEY', 'S3_SECRET_KEY', 'S3_ADMIN_PASSWORD')}


def check(path, namespace, secret, pvcs, fields=FIELDS):
    p = Path(path)
    local = None
    if p.is_symlink():
        raise ValueError('Refusing symlinked credentials.env')
    if p.exists():
        if not p.is_file() or p.stat().st_mode & 0o077:
            raise ValueError('credentials.env must be a private regular file (0600)')
        local = {}
        for line in p.read_text().splitlines():
            if '=' not in line:
                raise ValueError('Invalid credentials.env format')
            key, value = line.split('=', 1)
            if key in local:
                raise ValueError('Duplicate key in credentials.env')
            local[key] = value
        if not all(local.get(key) for key in fields):
            raise ValueError('Incomplete credentials.env; refusing to rotate keys')
    if namespace and (secret is not None or pvcs) and local is None:
        raise ValueError('Existing lab secrets/storage require the original credentials.env; no credentials changed')
    if secret is not None:
        data = secret.get('data', {})
        for src, dst in fields.items():
            if local[src] != base64.b64decode(data.get(dst, ''), validate=True).decode():
                raise ValueError('Existing lab credentials do not match Kubernetes; no secrets changed')


def kube(*args):
    p = subprocess.run(['kubectl', '--request-timeout=20s', *args], check=True,
                       text=True, capture_output=True, timeout=30)
    return p.stdout.strip()


def main():
    if len(sys.argv) != 2:
        raise ValueError('Expected credentials file path')
    ns = bool(kube('get', 'namespace', 'taskforge-k3s-lab', '--ignore-not-found', '-o', 'name'))
    secret = None
    pvcs = False
    if ns:
        s = kube('-n', 'taskforge-k3s-lab', 'get', 'secret', 'taskforge-app-secrets', '--ignore-not-found', '-o', 'json')
        secret = json.loads(s) if s else None
        pvcs = bool(kube('-n', 'taskforge-k3s-lab', 'get', 'pvc', '-o', 'name'))
    check(sys.argv[1], ns, secret, pvcs)
    # The new object store has its own credential file and its own PVC. Never
    # source another application's credentials or look at another bucket.
    storage_secret = None
    storage_pvc = False
    if ns:
        raw = kube('-n', 'taskforge-k3s-lab', 'get', 'secret', 'taskforge-s3-secrets', '--ignore-not-found', '-o', 'json')
        storage_secret = json.loads(raw) if raw else None
        storage_pvc = bool(kube('-n', 'taskforge-k3s-lab', 'get', 'pvc', 'seaweedfs-data', '--ignore-not-found', '-o', 'name'))
    check(Path(sys.argv[1]).with_name('s3-credentials.env'), ns, storage_secret, storage_pvc, S3_FIELDS)
    print('PASS: isolated lab and S3 credentials checked (no rotation)')


if __name__ == '__main__':
    try:
        main()
    except (ValueError, KeyError, OSError, subprocess.SubprocessError) as exc:
        # Do not log arbitrary secret JSON / subprocess stdout / decoded values.
        message = str(exc) if type(exc) is ValueError else 'Unable to verify existing credentials safely'
        print('BLOCKED: ' + message, file=sys.stderr)
        sys.exit(2)
