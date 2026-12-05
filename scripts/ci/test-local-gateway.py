#!/usr/bin/env python3
"""Exercise the generated lab config in real Nginx with disposable loopback upstreams.
Only listen addresses, upstream TCP ports and DNS are substituted. No cluster,
remote service, actual account or credential is touched. CI uses the pinned
Docker image with host networking, isolated loopback ports and disposable containers.
"""
import base64
import hashlib
import http.client
import importlib.util
import os
import json
from pathlib import Path
import re
import shutil
import socket
import socketserver
import struct
import subprocess
import tempfile
import threading
import time
import unittest
import uuid
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

ROOT = Path(__file__).resolve().parents[2]
SUFFIX = '.taskforge-k3s-lab.svc.cluster.local'
NAMES = ['identity-api','education-api','tasks-api','solutions-api',
         'execution-api','ai-api','support-api','minecraft-api','files-api',
         'notifications-api','observability-api','front','seaweedfs']
BUCKET = '/taskforge-k3s-lab-files/'
# Reuse the independent protocol verifier, not the implementation under test.
S3_SPEC = importlib.util.spec_from_file_location('tf_s3_fixture', ROOT/'scripts/ci/test-s3-storage.py')
S3 = importlib.util.module_from_spec(S3_SPEC)
S3_SPEC.loader.exec_module(S3)


def start(server):
    threading.Thread(target=server.serve_forever, daemon=True).start()
    return server


class DNS(socketserver.BaseRequestHandler):
    def handle(self):
        data, sock = self.request
        pos = 12
        parts = []
        while data[pos]:
            size = data[pos]
            parts.append(data[pos+1:pos+1+size].decode())
            pos += 1+size
        pos += 1
        qtype, qclass = struct.unpack('!HH', data[pos:pos+4])
        question = data[12:pos+4]
        addr = self.server.addresses.get('.'.join(parts).lower())
        answer = b''
        if addr and qtype == 1 and qclass == 1:
            answer = b'\xc0\x0c' + struct.pack('!HHIH', 1, 1, 10, 4) + socket.inet_aton(addr)
        flags = 0x8180 if addr else 0x8183
        reply = data[:2] + struct.pack('!HHHHH',flags,1,int(bool(answer)),0,0) + question + answer
        sock.sendto(reply,self.client_address)


class Upstream(BaseHTTPRequestHandler):
    protocol_version = 'HTTP/1.1'
    def log_message(self, *_): pass

    authorized = S3.Handler.authorized

    def reply(self):
        if self.server.service == 'seaweedfs' and self.path.startswith(BUCKET+'_taskforge_probe/'):
            return S3.Handler.handle_s3(self)
        body = self.rfile.read(int(self.headers.get('Content-Length', 0)))
        details = {'service':self.server.service,'path':self.path,'method':self.command,
                   'headers':{k.lower():v for k,v in self.headers.items()},'body':body.decode()}
        self.server.last = details
        if self.headers.get('Upgrade','').lower() == 'websocket':
            key = self.headers['Sec-WebSocket-Key']
            accept = base64.b64encode(hashlib.sha1((key+'258EAFA5-E914-47DA-95CA-C5AB0DC85B11').encode()).digest()).decode()
            self.send_response(101); self.send_header('Upgrade','websocket'); self.send_header('Connection','Upgrade')
            self.send_header('Sec-WebSocket-Accept',accept); self.end_headers()
            self.wfile.write(b'\x81\x02ok'); self.wfile.flush(); self.close_connection = True
            return
        if self.path.split('?')[0] in ('/api/admin/solution-events','/api/admin/task-solution-events'):
            a,b=b'data: first\n\n',b'data: second\n\n'
            self.send_response(200); self.send_header('Content-Type','text/event-stream')
            self.send_header('Content-Length',str(len(a+b))); self.end_headers()
            self.wfile.write(a); self.wfile.flush()
            self.server.stream_gate.wait(4)
            self.wfile.write(b); self.wfile.flush(); return
        out=json.dumps(details).encode()
        self.send_response(200); self.send_header('Content-Type','application/json')
        self.send_header('Content-Length',str(len(out))); self.end_headers(); self.wfile.write(out)

    do_GET = do_POST = do_PUT = do_DELETE = reply


class GatewayTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        docker = os.environ.get('TF_GATEWAY_TEST_DOCKER') == '1'
        if docker and not shutil.which('docker'):
            raise RuntimeError('Docker is required for pinned gateway integration tests')
        if not docker and not shutil.which('nginx'):
            raise RuntimeError('Real Nginx is required for this integration test')
        cls.tmp=tempfile.TemporaryDirectory(prefix='tf-gateway-')
        cls.addClassCleanup(cls.tmp.cleanup)
        p=Path(cls.tmp.name)
        cls.backends={}
        cls.dns=socketserver.ThreadingUDPServer(('127.0.0.1',0),DNS)
        cls.addClassCleanup(cls.dns.server_close)
        cls.dns.addresses={}
        for i,name in enumerate(NAMES,2):
            ip=f'127.0.0.{i}'
            backend=ThreadingHTTPServer((ip,0),Upstream)
            backend.service=name; backend.last=None; backend.stream_gate=threading.Event()
            backend.objects={}; backend.failures=[]; backend.public=False; backend.corrupt=False; backend.calls=[]
            cls.backends[name]=start(backend)
            cls.addClassCleanup(backend.server_close)
            cls.addClassCleanup(backend.shutdown)
            cls.dns.addresses[name+SUFFIX]=ip
        start(cls.dns); cls.addClassCleanup(cls.dns.shutdown)
        with socket.socket() as sock:
            sock.bind(('127.0.0.1',0)); cls.port=sock.getsockname()[1]
        site=subprocess.check_output(['node','--input-type=module','-e',
             "import {gatewayConfig} from './tools/k3s/local/generate.mjs'; process.stdout.write(gatewayConfig())"],cwd=ROOT,text=True)
        site=site.replace('listen 8080;',f'listen 127.0.0.1:{cls.port};').replace('__DNS__',f'127.0.0.1:{cls.dns.server_address[1]}')
        for name,backend in cls.backends.items():
            site,n=re.subn(re.escape(name+SUFFIX)+r':\d+',name+SUFFIX+':'+str(backend.server_address[1]),site)
            if not n: raise AssertionError('missing upstream '+name)
        config=p/'nginx.conf'
        temp_paths=''.join(f'{kind}_temp_path {p}/{kind};\n' for kind in ('client_body','proxy','fastcgi','uwsgi','scgi'))
        config.write_text('pid nginx.pid;\nerror_log error.log notice;\nevents {}\nhttp {\naccess_log off;\n'+temp_paths+site+'\n}\n')
        args=['-p',str(p)+'/', '-c',str(config)]
        if docker:
            image,version=subprocess.check_output(['node','--input-type=module','-e',
                 "import {GATEWAY_IMAGE,GATEWAY_VERSION} from './tools/k3s/local/generate.mjs'; console.log(GATEWAY_IMAGE); console.log(GATEWAY_VERSION)"],cwd=ROOT,text=True).splitlines()
            subprocess.run(['docker','pull',image],check=True,timeout=300)
            actual=subprocess.run(['docker','run','--rm','--entrypoint','nginx',image,'-v'],check=True,capture_output=True,text=True,timeout=30)
            if (actual.stdout+actual.stderr).strip()!=f'nginx version: nginx/{version}':
                raise RuntimeError('Unexpected Nginx binary version: '+actual.stdout+actual.stderr)
            name='tf-gateway-test-'+uuid.uuid4().hex
            base=['docker','run','--rm','--network','host','--user',f'{os.getuid()}:{os.getgid()}',
                  '--mount',f'type=bind,src={p},dst={p}','--entrypoint','nginx']
            subprocess.run(base+[image]+args+['-t'],check=True,capture_output=True,text=True,timeout=30)
            cls.proc=subprocess.Popen(base+['--name',name,image]+args+['-g','daemon off;'],stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
            def remove_container():
                subprocess.run(['docker','rm','-f',name],stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL,timeout=20)
        else:
            args=['nginx']+args
            subprocess.run(args+['-t'],check=True,capture_output=True,text=True)
            cls.proc=subprocess.Popen(args+['-g','daemon off;'],stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
        def stop():
            if docker:
                remove_container()
            if cls.proc.poll() is None: cls.proc.terminate()
            try: cls.proc.wait(timeout=5)
            except subprocess.TimeoutExpired: cls.proc.kill(); cls.proc.wait()
        cls.addClassCleanup(stop)
        for _ in range(400 if docker else 50):
            try:
                c=socket.create_connection(('127.0.0.1',cls.port),timeout=.2); c.close(); break
            except OSError:
                if cls.proc.poll() is not None: raise RuntimeError((p/'error.log').read_text() if (p/'error.log').exists() else 'Nginx exited before startup')
                time.sleep(.05)
        else: raise RuntimeError('Nginx did not listen')
        cls.host=f'127.0.0.1:{cls.port}'

    def headers(self):
        return {'Host':self.host,'Origin':'http://'+self.host,'X-TaskForge-CSRF':'1',
                'Sec-Fetch-Site':'same-origin','Cookie':'tf_at=fixture',
                'X-Forwarded-Proto':'https','X-Forwarded-Host':'forged.invalid',
                'X-Forwarded-Port':'443','X-Forwarded-For':'203.0.113.8',
                'CF-Connecting-IP':'203.0.113.8','Forwarded':'proto=https;host=forged.invalid',
                'X-TaskForge-Client-IP':'203.0.113.8','X-Real-IP':'203.0.113.8'}

    def request(self,path,method='GET',body=None,headers=None):
        conn=http.client.HTTPConnection('127.0.0.1',self.port,timeout=4)
        try:
            conn.request(method,path,body=body,headers=self.headers() if headers is None else headers)
            resp=conn.getresponse(); return resp.status,resp.read()
        finally: conn.close()

    def assert_contract(self,detail,host=None,port=None):
        h=detail['headers']; host=host or self.host; port=port or str(self.port)
        for k,v in {'host':host,'x-forwarded-host':host,'x-forwarded-proto':'http',
                    'x-forwarded-port':port,'x-forwarded-ssl':'off','x-real-ip':'127.0.0.1',
                    'x-forwarded-for':'127.0.0.1','x-taskforge-client-ip':'127.0.0.1',
                    'x-taskforge-gateway-host':host,'origin':'http://'+host,
                    'x-taskforge-csrf':'1','sec-fetch-site':'same-origin','cookie':'tf_at=fixture'}.items():
            self.assertEqual(h.get(k),v,k)
        self.assertNotIn('cf-connecting-ip',h); self.assertNotIn('forwarded',h)
        self.assertRegex(h['x-request-id'],r'^[0-9a-f]{32}$')
        self.assertEqual(h['x-request-id'],h['x-taskforge-gateway-request-id'])

    def test_http1_and_http2_protocols_are_negotiated(self):
        helper=ROOT/'infrastructure/k8s/taskforge-yugabyte/local/check-gateway-protocol.sh'
        p=subprocess.run(['bash',str(helper),'http://'+self.host],capture_output=True,text=True,timeout=25)
        self.assertEqual(p.returncode,0,p.stdout+p.stderr)
        self.assertIn('PASS: HTTP/1.1 negotiated',p.stdout)
        self.assertIn('PASS: HTTP/2 negotiated',p.stdout)

    def test_http2_keeps_authority_and_routes_to_identity(self):
        # Curl must actually negotiate h2, not fall back to HTTP/1.1.
        args=['curl','-q','--noproxy','*','--http2-prior-knowledge','-fsS','--max-time','10',
              '-w','\n%{http_version}', '--data','{}']
        for k,v in self.headers().items(): args+=['-H',f'{k}: {v}']
        p=subprocess.run(args+['http://'+self.host+'/api/auth/register'],capture_output=True,text=True,timeout=15)
        self.assertEqual(p.returncode,0,p.stderr)
        payload,protocol=p.stdout.rsplit('\n',1)
        self.assertEqual(protocol,'2')
        detail=json.loads(payload)
        self.assertEqual(detail['service'],'identity-api')
        self.assertEqual(detail['body'],'{}')
        self.assert_contract(detail)

    def test_auth_registration_and_login_keep_public_authority(self):
        for path in ('/api/auth/register','/api/auth/login','/api/auth/refresh'):
            with self.subTest(path=path):
                status,body=self.request(path,'POST','{}')
                self.assertEqual(status,200); detail=json.loads(body)
                self.assertEqual(detail['service'],'identity-api'); self.assertEqual(detail['path'],path)
                self.assertEqual(detail['body'],'{}'); self.assert_contract(detail)
                self.assertNotIn('upgrade',detail['headers']); self.assertNotIn('connection',detail['headers'])

    def test_default_and_ipv6_host_port(self):
        for host,port in [('localhost','80'),('[::1]','80'),('[::1]:18080','18080')]:
            with self.subTest(host=host):
                h=self.headers(); h.update({'Host':host,'Origin':'http://'+host})
                status,body=self.request('/api/auth/register','POST','{}',h)
                self.assertEqual(status,200); self.assert_contract(json.loads(body),host,port)

    def test_api_owners_and_frontend(self):
        for path,owner in [('/api/courses','education-api'),('/api/courses/abc/code-assignments','tasks-api'),
                           ('/api/sql/datasets','tasks-api'),('/api/sql-solutions/check','solutions-api'),
                           ('/api/code-solutions/submit','solutions-api'),('/api/admin/solution-users','solutions-api'),
                           ('/api/admin/users/abc/groups','education-api'),('/api/admin/users/abc','identity-api'),
                           ('/api/compiler/run','execution-api'),
                           ('/api/admin/ai/account-manager','ai-api'),('/api/support/tickets','support-api'),
                           ('/api/minecraft','minecraft-api'),('/api/files/images','files-api'),
                           ('/api/notifications','notifications-api'),('/api/activity/page-view','observability-api'),
                           ('/api/admin/cluster/diagnostics/a/b/download','observability-api'),('/register','front')]:
            with self.subTest(path=path):
                status,body=self.request(path); self.assertEqual(status,200)
                detail=json.loads(body); self.assertEqual(detail['service'],owner); self.assert_contract(detail)

    def test_unknown_routes_and_legacy_sql_fail_closed(self):
        for path in ('/api/unknown','/api/solutions/sql/run','/hubs/unknown',
                     '/api/learning', '/api/learning/courses', '/api/admin/learning/courses',
                     '/api/conspects', '/api/quiz', '/api/admin/quiz'):
            with self.subTest(path=path): self.assertEqual(self.request(path)[0],404)

    def test_s3_preserves_signed_host_and_raw_uri(self):
        uri=BUCKET+'nested%2Fobject//a?X-Amz-Signature=fixture&X-Amz-Credential=a%2Fb'
        status,body=self.request(uri,'PUT','sample-object')
        self.assertEqual(status,200); detail=json.loads(body)
        self.assertEqual(detail['service'],'seaweedfs'); self.assertEqual(detail['path'],uri)
        self.assertEqual(detail['body'],'sample-object'); self.assert_contract(detail)

    def test_real_signed_s3_probe_through_nginx(self):
        p=subprocess.run(['sh',str(S3.PROBE)],env=dict(os.environ,AWS_ACCESS_KEY_ID=S3.ACCESS,AWS_SECRET_ACCESS_KEY=S3.SECRET,S3_ENDPOINT='http://'+self.host,S3_BUCKET=BUCKET.strip('/'),S3_PROBE_MODE='gateway'),capture_output=True,text=True,timeout=30)
        self.assertEqual(p.returncode,0,p.stdout+p.stderr)
        server=self.backends['seaweedfs']
        self.assertIn(('PUT',True,200),server.calls)
        self.assertIn(('GET',False,403),server.calls)
        self.assertIn(('DELETE',True,204),server.calls)
        self.assertFalse(server.objects)

    def test_signalr_negotiate_routes_and_headers(self):
        for hub,owner in [('course-map','education-api'),('support','support-api'),('minecraft-chat','minecraft-api'),('assignment-analytics','tasks-api')]:
            with self.subTest(hub=hub):
                status,body=self.request('/hubs/'+hub+'/negotiate?negotiateVersion=1','POST','')
                self.assertEqual(status,200); detail=json.loads(body)
                self.assertEqual(detail['service'],owner); self.assert_contract(detail)
                self.assertNotIn('upgrade',detail['headers']); self.assertEqual(detail['headers']['connection'],'close')

    def test_websocket_upgrade_and_frame(self):
        for route,owner in [('/hubs/support','support-api'),('/hubs/course-map','education-api'),('/hubs/minecraft-chat','minecraft-api'),('/hubs/assignment-analytics','tasks-api'),('/api/compiler/sessions/123/socket','execution-api')]:
            with self.subTest(route=route):
                headers=self.headers()|{'Upgrade':'websocket','Connection':'Upgrade','Sec-WebSocket-Version':'13','Sec-WebSocket-Key':'dGhlIHNhbXBsZSBub25jZQ=='}
                request='GET '+route+' HTTP/1.1\r\n'+''.join(f'{k}: {v}\r\n' for k,v in headers.items())+'\r\n'
                with socket.create_connection(('127.0.0.1',self.port),timeout=4) as sock:
                    sock.sendall(request.encode()); reader=sock.makefile('rb')
                    try:
                        self.assertIn(b'101',reader.readline())
                        while reader.readline() not in (b'\r\n',b''): pass
                        self.assertEqual(reader.read(4),b'\x81\x02ok')
                    finally: reader.close()
                detail=self.backends[owner].last
                self.assertEqual(detail['path'],route); self.assert_contract(detail)
                self.assertEqual(detail['headers']['upgrade'],'websocket'); self.assertEqual(detail['headers']['connection'],'upgrade')

    def test_sse_first_event_is_not_buffered(self):
        backend=self.backends['solutions-api']
        for path in ('/api/admin/solution-events','/api/admin/task-solution-events'):
            with self.subTest(path=path):
                backend.stream_gate.clear()
                conn=http.client.HTTPConnection('127.0.0.1',self.port,timeout=2)
                try:
                    conn.request('GET',path,headers=self.headers())
                    resp=conn.getresponse(); self.assertEqual(resp.status,200)
                    self.assertEqual(resp.read(len(b'data: first\n\n')),b'data: first\n\n')
                    self.assert_contract(backend.last)
                    self.assertNotIn('connection',backend.last['headers'])
                    backend.stream_gate.set(); self.assertEqual(resp.read(),b'data: second\n\n')
                finally: backend.stream_gate.set(); conn.close()


class TargetedUpdateTests(unittest.TestCase):
    def test_only_owned_gateway_is_applied_and_verification_is_mandatory(self):
        local='infrastructure/k8s/taskforge-yugabyte/local'
        with tempfile.TemporaryDirectory(prefix='tf-gateway-update-') as tmp:
            root=Path(tmp); lab=root/local; lab.mkdir(parents=True)
            (root/'tools').symlink_to(ROOT/'tools',target_is_directory=True)
            shutil.copy2(ROOT/local/'update-gateway.sh',lab/'update-gateway.sh')
            mock=root/'bin'; mock.mkdir(); calls=root/'calls'; manifest=root/'manifest'
            for name in ('guard-local-context','verify-storage','verify-gateway-http'):
                path=lab/(name+'.sh')
                path.write_text('#!/bin/sh\nprintf "%s %s\\n" "'+name+'" "$*" >> "$CALLS"\n'+('exit "${MOCK_HTTP_FAIL:-0}"\n' if name=='verify-gateway-http' else 'exit 0\n'))
                path.chmod(0o755)
            kubectl=mock/'kubectl'
            kubectl.write_text('#!/bin/sh\nprintf "kubectl %s\\n" "$*" >> "$CALLS"\ncase "$*" in *"apply -f -") cat > "$MANIFEST";; esac\n')
            kubectl.chmod(0o755)
            k3s=mock/'k3s'; k3s.write_text('#!/bin/sh\nexit 0\n'); k3s.chmod(0o755)
            sudo=mock/'sudo'
            sudo.write_text('#!/bin/sh\ncase "$*" in *"crictl inspecti"*) echo "image inspect" >> "$CALLS"; exit "${MOCK_IMAGE_MISSING:-0}";; *"crictl pull"*) echo "image pull" >> "$CALLS"; exit "${MOCK_PULL_FAIL:-0}";; *) exit 9;; esac\n')
            sudo.chmod(0o755)
            env=dict(os.environ,PATH=str(mock)+os.pathsep+os.environ['PATH'],CALLS=str(calls),MANIFEST=str(manifest))
            for fail,missing in ((False,False),(True,False),(False,True)):
                with self.subTest(fail=fail,missing=missing):
                    calls.write_text('')
                    p=subprocess.run(['bash',str(lab/'update-gateway.sh')],env=dict(env,MOCK_HTTP_FAIL='1' if fail else '0',MOCK_IMAGE_MISSING='1' if missing else '0'),text=True,capture_output=True,timeout=10)
                    self.assertEqual(p.returncode,1 if fail else 0,p.stdout+p.stderr)
                    resources=[json.loads(x) for x in manifest.read_text().strip().split('\n---\n')]
                    self.assertEqual({(r['kind'],r['metadata']['name'],r['metadata']['namespace']) for r in resources},{('ConfigMap','local-gateway-config','taskforge-k3s-lab'),('Deployment','local-gateway','taskforge-k3s-lab')})
                    log=calls.read_text().splitlines()
                    self.assertEqual(log,['guard-local-context ','kubectl -n taskforge-k3s-lab get configmap/local-gateway-config deployment/local-gateway service/local-gateway','image inspect',*(['image pull'] if missing else []),'kubectl -n taskforge-k3s-lab apply -f -','kubectl -n taskforge-k3s-lab rollout status deployment/local-gateway --timeout=300s','verify-storage gateway','verify-gateway-http '])
                    self.assertEqual('SUCCESS:' in p.stdout,not fail)
            calls.write_text('')
            p=subprocess.run(['bash',str(lab/'update-gateway.sh')],env=dict(env,MOCK_IMAGE_MISSING='1',MOCK_PULL_FAIL='1'),text=True,capture_output=True,timeout=10)
            self.assertEqual(p.returncode,1,p.stdout+p.stderr)
            self.assertNotIn('apply -f -',calls.read_text())
            self.assertIn('existing Gateway was not changed',p.stderr)


class HttpProbeTests(unittest.TestCase):
    def test_http1_only_server_cannot_pass_http2_probe(self):
        class Handler(BaseHTTPRequestHandler):
            protocol_version='HTTP/1.1'
            def log_message(self,*_): pass
            def do_GET(self):
                self.send_response(200); self.send_header('Content-Length','2'); self.end_headers(); self.wfile.write(b'ok')
        server=start(ThreadingHTTPServer(('127.0.0.1',0),Handler))
        try:
            helper=ROOT/'infrastructure/k8s/taskforge-yugabyte/local/check-gateway-protocol.sh'
            p=subprocess.run(['bash',str(helper),f'http://127.0.0.1:{server.server_address[1]}'],capture_output=True,text=True,timeout=20)
            self.assertNotEqual(p.returncode,0,p.stdout+p.stderr)
            self.assertIn('PASS: HTTP/1.1 negotiated',p.stdout)
            self.assertNotIn('PASS: HTTP/2 negotiated',p.stdout)
            p=subprocess.run(['bash',str(helper),'http://example.invalid:8080'],capture_output=True,text=True,timeout=5)
            self.assertEqual(p.returncode,2)
        finally: server.shutdown(); server.server_close()

    def test_real_probe_checks_positive_and_negative_responses(self):
        class Handler(BaseHTTPRequestHandler):
            def log_message(self,*_): pass
            def do_GET(self):
                self.send_response(200); self.end_headers(); self.wfile.write(b'ok')
            def do_POST(self):
                self.rfile.read(int(self.headers.get('Content-Length',0)))
                self.server.calls.append((self.path,self.headers.get('Cookie')))
                csrf = self.headers.get('X-TaskForge-CSRF') == '1'
                same = self.headers.get('Origin') == 'http://'+self.headers.get('Host','')
                valid = csrf and same and self.headers.get('Sec-Fetch-Site') == 'same-origin'
                if self.path=='/api/auth/logout' and valid and self.server.mode!='positive_rejected':
                    code,out=200,{'message':'ok'}
                elif not valid:
                    code,out=403,{'code':'CSRF_VALIDATION_FAILED'}
                    if self.server.mode=='wrong_csrf_code': out={'code':'FORBIDDEN'}
                    if self.server.mode=='missing_csrf_accepted': code,out=200,{'message':'ok'}
                elif self.path=='/api/auth/logout':
                    code,out=403,{'code':'CSRF_VALIDATION_FAILED'}
                else:
                    code,out=400,{'code':'INVALID_INPUT'}
                self.send_response(code)
                if self.server.trace is not None:
                    self.send_header('X-TaskForge-Trace-Id',self.server.trace)
                if self.path=='/api/auth/logout' and code==200:
                    for cookie in ('tf_at','tf_rt'):
                        if self.server.mode=='missing_cookie' and cookie=='tf_rt': continue
                        attrs='; expires=Thu, 01 Jan 1970 00:00:00 GMT; path=/; samesite=lax; httponly'
                        if self.server.mode=='secure_cookie': attrs+='; secure'
                        if self.server.mode=='live_cookie': attrs='; max-age=3600; path=/; samesite=lax; httponly'
                        self.send_header('Set-Cookie',cookie+'='+attrs)
                self.send_header('Content-Type','application/json');self.end_headers()
                self.wfile.write(json.dumps(out).encode())
        server=start(ThreadingHTTPServer(('127.0.0.1',0),Handler));server.calls=[]
        try:
            with tempfile.TemporaryDirectory(prefix='tf-http-probe-') as tmp:
                root=Path(tmp); lab=root/'local';lab.mkdir()
                source=ROOT/'infrastructure/k8s/taskforge-yugabyte/local/verify-gateway-http.sh'
                shutil.copy2(source,lab/source.name)
                # This fixture is deliberately HTTP/1.1-only; the protocol
                # helper is exercised against real Nginx in GatewayTests.
                helper=lab/'check-gateway-protocol.sh'; helper.write_text('#!/bin/sh\n[ "$1" = "http://127.0.0.1:$PORT" ]\n')
                guard=lab/'guard-local-context.sh';guard.write_text('#!/bin/sh\nexit 0\n');guard.chmod(0o755)
                mock=root/'kubectl';mock.write_text('#!/bin/sh\n[ "$*" = "-n taskforge-k3s-lab port-forward --address 127.0.0.1 svc/local-gateway :8080" ] || exit 9\nprintf "Forwarding from 127.0.0.1:%s -> 8080\\n" "$PORT"\nexec sleep 60\n');mock.chmod(0o755)
                env=dict(os.environ,PATH=str(root)+os.pathsep+os.environ['PATH'],PORT=str(server.server_address[1]))
                # Reproduce the real gateway's propagated 32-hex request ID,
                # legacy locally generated IDs and debug-disabled responses.
                cases=[('ok','0123456789abcdef0123456789abcdef',True,3),
                       ('ok','identity-api-fixture',True,3),
                       ('ok',None,True,3),
                       ('positive_rejected','0123456789abcdef0123456789abcdef',False,3),
                       ('wrong_csrf_code',None,False,1),
                       ('missing_csrf_accepted',None,False,1),
                       ('missing_cookie',None,False,3),
                       ('secure_cookie',None,False,3),
                       ('live_cookie',None,False,3)]
                for mode,trace,success,count in cases:
                    with self.subTest(mode=mode,trace=trace):
                        server.mode=mode;server.trace=trace;server.calls=[]
                        p=subprocess.run(['bash',str(lab/source.name)],env=env,text=True,capture_output=True,timeout=10)
                        self.assertEqual(p.returncode,0 if success else 1,p.stdout+p.stderr)
                        self.assertEqual(server.calls,[('/api/auth/register',None),('/api/auth/register',None),('/api/auth/logout',None)][:count])
                        self.assertEqual('PASS: frontend, Identity and browser-origin contract' in p.stdout,success)
        finally: server.shutdown(); server.server_close()


if __name__=='__main__': unittest.main(verbosity=2)
