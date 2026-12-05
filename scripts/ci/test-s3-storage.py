#!/usr/bin/env python3
"""Exercise the actual S3 probe using curl and an independent SigV4 verifier.
This is a protocol test, not a substitute for the real SeaweedFS CI smoke.
"""
import hashlib
import hmac
import os
from pathlib import Path
import subprocess
import threading
import tempfile
import time
import unittest
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qsl, quote, urlsplit

ROOT = Path(__file__).resolve().parents[2]
PROBE = ROOT / 'infrastructure/k8s/taskforge-yugabyte/local/s3-smoke.sh'
ACCESS = 'tfprobe12345'
SECRET = '1234567890abcdef0123456789abcdef'


def sha(data):
    return hashlib.sha256(data).hexdigest()


def mac(key, value):
    return hmac.digest(key, value.encode(), 'sha256')


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def authorized(self, body):
        try:
            scheme, fields = self.headers['Authorization'].split(' ', 1)
            if scheme != 'AWS4-HMAC-SHA256':
                return False
            fields = dict(x.strip().split('=', 1) for x in fields.split(','))
            access, date, region, service, suffix = fields['Credential'].split('/')
            if (access, region, service, suffix) != (ACCESS, 'us-east-1', 's3', 'aws4_request'):
                return False
            parsed = urlsplit(self.path)
            query = '&'.join(f'{quote(k, safe="-_.~")}={quote(v, safe="-_.~")}' for k,v in sorted(parse_qsl(parsed.query, keep_blank_values=True)))
            signed = fields['SignedHeaders']
            headers = ''.join(f'{key}:{" ".join(self.headers[key].split())}\n' for key in signed.split(';'))
            payload = self.headers.get('x-amz-content-sha256', sha(body))
            if payload not in (sha(body), 'UNSIGNED-PAYLOAD'):
                return False
            req = '\n'.join((self.command, parsed.path, query, headers, signed, payload))
            scope = '/'.join((date, region, service, suffix))
            to_sign = '\n'.join((scheme, self.headers['x-amz-date'], scope, sha(req.encode())))
            key = mac(mac(mac(mac(('AWS4'+SECRET).encode(), date), region), service), suffix)
            return hmac.compare_digest(fields['Signature'], mac(key, to_sign).hex())
        except (ValueError, KeyError, TypeError, AttributeError):
            return False

    def handle_s3(self):
        body = self.rfile.read(int(self.headers.get('Content-Length', 0)))
        path = urlsplit(self.path).path
        valid = self.authorized(body)
        status, response = 403, b''
        if self.server.failures:
            status, response = self.server.failures.pop(0)
        elif valid or (self.server.public and self.command == 'GET' and path in self.server.objects):
            if self.command == 'PUT':
                self.server.objects[path] = body
                status = 200
            elif self.command == 'DELETE':
                self.server.objects.pop(path, None)
                status = 204
            elif path == '/taskforge-k3s-lab-files':
                status = 200
            elif path in self.server.objects:
                status, response = 200, self.server.objects[path]
                if self.server.corrupt:
                    response += b'corrupt'
            else:
                status, response = 404, b'<Error><Code>NoSuchKey</Code></Error>'
        self.server.calls.append((self.command, valid, status))
        self.send_response(status)
        self.send_header('Content-Length', str(len(response)))
        self.end_headers()
        self.wfile.write(response)

    do_GET = do_PUT = do_DELETE = handle_s3


class ProbeTests(unittest.TestCase):
    def run_probe(self, mode='direct', public=False, corrupt=False, *,
                  failures=(), delayed_listen=False, fast_sleep=False):
        # Bind before listening so the client sees a real ECONNREFUSED.
        server = ThreadingHTTPServer(('127.0.0.1', 0), Handler, bind_and_activate=False)
        server.server_bind()
        server.objects = {}
        server.calls = []
        server.public = public
        server.corrupt = corrupt
        server.failures = list(failures)
        def serve():
            if delayed_listen:
                time.sleep(1)
            server.server_activate()
            server.serve_forever()
        thread = threading.Thread(target=serve, daemon=True)
        thread.start()
        try:
            with tempfile.TemporaryDirectory() as tmp:
                env=dict(os.environ, AWS_ACCESS_KEY_ID=ACCESS,AWS_SECRET_ACCESS_KEY=SECRET,
                    S3_ENDPOINT=f'http://127.0.0.1:{server.server_port}',
                    S3_BUCKET='taskforge-k3s-lab-files',S3_PROBE_MODE=mode)
                if fast_sleep:
                    sleep=Path(tmp)/'sleep'
                    sleep.write_text('#!/bin/sh\nexit 0\n')
                    sleep.chmod(0o755)
                    env['PATH']=tmp+os.pathsep+env['PATH']
                p = subprocess.run(['sh', str(PROBE)], env=env,
                    capture_output=True,text=True,timeout=18)
            self.assertNotIn(SECRET,p.stdout+p.stderr)
            self.assertFalse(server.objects, 'probe leaked its test object')
            return p, server.calls
        finally:
            server.shutdown()
            server.server_close()
            thread.join()

    def test_gateway_waits_for_real_tcp_listener(self):
        p,calls=self.run_probe('gateway',delayed_listen=True)
        self.assertEqual(p.returncode,0,p.stdout+p.stderr)
        self.assertIn('curl=7 HTTP=000',p.stderr)
        self.assertEqual(calls[0],('GET',True,404))
        self.assertIn(('PUT',True,200),calls)

    def test_read_only_retry_on_transient_http_errors(self):
        for mode in ('direct','gateway'):
            with self.subTest(mode=mode):
                p,calls=self.run_probe(mode,failures=[(502,b''),(503,b'')],fast_sleep=True)
                self.assertEqual(p.returncode,0,p.stdout+p.stderr)
                self.assertEqual(calls[:2],[('GET',True,502),('GET',True,503)])
                self.assertEqual(calls[2],('GET',True,200 if mode=='direct' else 404))

    def test_permanent_failure_never_writes_or_deletes(self):
        p,calls=self.run_probe('gateway',failures=[(503,b'')]*12,fast_sleep=True)
        self.assertNotEqual(p.returncode,0)
        self.assertIn('S3 data plane not ready (gateway)',p.stderr)
        self.assertEqual(calls,[('GET',True,503)]*12)

    def test_wrong_route_and_denied_auth_are_not_retried(self):
        for status,body,message in ((404,b'<html>not found</html>','without S3 NoSuchKey'),
                                    (403,b'<Error><Code>AccessDenied</Code></Error>','HTTP 403')):
            with self.subTest(status=status):
                p,calls=self.run_probe('gateway',failures=[(status,body)],fast_sleep=True)
                self.assertNotEqual(p.returncode,0)
                self.assertIn(message,p.stderr)
                self.assertEqual(calls,[('GET',True,status)])

    def test_signed_write_read_delete_and_auth(self):
        for mode in ('direct','gateway'):
            with self.subTest(mode=mode):
                p,calls=self.run_probe(mode)
                self.assertEqual(p.returncode,0,p.stdout+p.stderr+repr(calls))
                self.assertIn(('PUT',True,200),calls)
                self.assertIn(('GET',False,403),calls)
                self.assertIn(('DELETE',True,204),calls)
                self.assertIn(('GET',True,404),calls)

    def test_anonymous_access_is_a_failure_and_cleans_up(self):
        p,calls=self.run_probe(public=True)
        self.assertNotEqual(p.returncode,0)
        self.assertIn('Anonymous S3 read was not rejected',p.stderr)
        self.assertIn(('DELETE',True,204),calls)

    def test_corrupt_read_is_a_failure_and_cleans_up(self):
        p,calls=self.run_probe(corrupt=True)
        self.assertNotEqual(p.returncode,0)
        self.assertIn(('DELETE',True,204),calls)


if __name__ == '__main__':
    unittest.main(verbosity=2)
