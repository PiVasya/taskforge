#!/usr/bin/env python3
"""Local-only persistent RSA key, split Kubernetes secrets, never rotate implicitly."""
import base64
import json
import os
from pathlib import Path
import stat
import subprocess
import tempfile

NS = 'taskforge-k3s-lab'
PRIVATE = 'taskforge-code-analyzer-private'
PUBLIC = 'taskforge-code-analyzer-public'


def run(*args, **kw):
    return subprocess.run(args, check=True, **kw)


def secret(name):
    out = run('kubectl', '-n', NS, 'get', 'secret', name, '--ignore-not-found', '-o', 'json', stdout=subprocess.PIPE).stdout
    return json.loads(out) if out.strip() else None


def compare(existing, field, expected):
    if existing is None:
        return
    data = existing.get('data', {})
    if set(data) != {field} or base64.b64decode(data[field], validate=True) != expected:
        raise ValueError('Existing execution secret does not match local key; refusing automatic rotation')


def check_private(path):
    st = path.lstat()
    if not stat.S_ISREG(st.st_mode) or st.st_uid != os.getuid() or st.st_mode & 0o077:
        raise ValueError('Signing key must be a private regular file owned by the current user')
    if st.st_size == 0 or st.st_size > 65536:
        raise ValueError('Invalid signing key size')
    run('openssl', 'pkey', '-in', str(path), '-check', '-noout', stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL)
    pub = run('openssl', 'pkey', '-in', str(path), '-pubout', stdin=subprocess.DEVNULL, stdout=subprocess.PIPE).stdout
    description = run('openssl', 'pkey', '-pubin', '-text', '-noout', input=pub, stdout=subprocess.PIPE).stdout
    import re
    match = re.search(rb'Public-Key: \((\d+) bit\)', description)
    if not match or int(match[1]) < 3072 or b'Modulus:' not in description:
        raise ValueError('Signing key must be RSA >=3072 bits')
    return pub


def reconcile(base):
    # Distinguish Kubernetes transport/permission failures from absence.
    old_private, old_public = secret(PRIVATE), secret(PUBLIC)
    if base.is_symlink():
        raise ValueError('Refusing symlinked lab config directory')
    base.mkdir(mode=0o700, parents=True, exist_ok=True)
    if base.stat().st_uid != os.getuid() or base.stat().st_mode & 0o022:
        raise ValueError('Lab config directory must not be writable by other users')
    path = base / 'code-analyzer-private.pem'
    with tempfile.TemporaryDirectory(prefix='.execution-key-', dir=base) as temp:
        temp = Path(temp)
        if not path.exists() and not path.is_symlink():
            if old_private is not None or old_public is not None:
                raise ValueError('Existing cluster key requires the original local signing key')
            candidate = temp / 'new.pem'
            run('openssl', 'genpkey', '-algorithm', 'RSA', '-pkeyopt', 'rsa_keygen_bits:3072', '-out', str(candidate), stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            candidate.chmod(0o600)
            check_private(candidate)
            # Never overwrite a key created by a concurrent install.
            os.link(candidate, path)
        pub = check_private(path)
        compare(old_private, 'private.pem', path.read_bytes())
        compare(old_public, 'public.pem', pub)
        public_file = temp / 'public.pem'
        public_file.write_bytes(pub)
        for name, old, field, source in ((PRIVATE, old_private, 'private.pem', path), (PUBLIC, old_public, 'public.pem', public_file)):
            if old is None:
                run('kubectl', '-n', NS, 'create', 'secret', 'generic', name, f'--from-file={field}={source}', stdout=subprocess.DEVNULL)
    print('PASS: persistent RSA signing key and separate verification key (no rotation)')


if __name__ == '__main__':
    os.umask(0o077)
    try:
        run(str(Path(__file__).with_name('guard-local-context.sh')))
        reconcile(Path.home() / '.config/taskforge-k3s-lab')
    except (OSError, ValueError, subprocess.CalledProcessError) as exc:
        # Never print secret values or the response body.
        raise SystemExit(f'BLOCKED: execution key initialization failed: {exc}')
