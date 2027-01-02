import { createHash } from 'node:crypto';
import { readFileSync } from 'node:fs';

const nginx = 'docker.io/library/nginx@sha256:8eb04fe3b385090e9aa02961f77398ad09b6bf33ab07f6669a5bb7acce22c0d3';
const name = 'public-https';
const tls = 'taskforge-public-tls';

export function validatePublicEdge(c) {
  if (c.publicEdge === undefined || c.publicEdge === false) return;
  const url = new URL(c.publicUrl);
  if (c.publicEdge !== true || c.gatewayNodePort !== undefined || c.gatewayVpnPort !== undefined ||
      (c.gatewayProxyCidrs ?? []).length || url.protocol !== 'https:' || url.port ||
      !/^(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,63}$/.test(url.hostname)) {
    throw new Error('publicEdge requires an HTTPS hostname without manual gateway ports or proxy ranges');
  }
}

// The gateway sees either the originating host or its CNI bridge after SNAT.
// Resolve both locally so a node joining later needs no cluster-wide whitelist.
export function configureLocalGateway(files, container) {
  const local = files.web.find(o => o.kind === 'Service' && o.metadata.name === 'local-gateway');
  local.spec.internalTrafficPolicy = 'Local';
  delete local.spec.trafficDistribution;
  container.env.push({ name: 'TF_HOST_IP', valueFrom: { fieldRef: { fieldPath: 'status.hostIP' } } });
  container.args[0] = `TF_BRIDGE=$(ip -4 route show default | awk '$1=="default" && $2=="via" {print $3; exit}')
for ip in "$TF_BRIDGE" "$TF_HOST_IP"; do
  echo "$ip" | grep -Eq '^([0-9]{1,3}\\.){3}[0-9]{1,3}$' || exit 1
done
` + container.args[0].replace('sed "s/__DNS__/$DNS/g', 'sed "s/__EDGE_HOST__/$TF_HOST_IP/g; s/__EDGE_BRIDGE__/$TF_BRIDGE/g; s/__DNS__/$DNS/g');
}

function site(c) {
  const domain = new URL(c.publicUrl).hostname;
  const cf = readFileSync(new URL('./runtime/cloudflare-real-ip.conf', import.meta.url), 'utf8');
  const networks = [...cf.matchAll(/^set_real_ip_from ([a-f0-9.:/]+);/gm)].map(m => m[1]);
  if (!networks.length) throw new Error('Cloudflare origin ranges are missing');
  const upstream = 'local-gateway.' + c.namespace + '.svc.' + c.clusterDomain;
  const solver = name + '-acme.' + c.namespace + '.svc.' + c.clusterDomain;
  const challenge = `location ^~ /.well-known/acme-challenge/ {
      set $solver ${solver}:8089;
      proxy_set_header Host ${domain};
      proxy_pass http://$solver;
    }`;
  const guards = `server_name ${domain};
    if ($allowed = 0) { return 403; }
    if ($host != ${domain}) { return 410; }`;
  return `user nginx;
worker_processes 2;
pid /tmp/nginx.pid;
error_log /dev/stderr warn;
events { worker_connections 2048; }
http {
  access_log off;
  client_body_temp_path /tmp/body;
  proxy_temp_path /tmp/proxy;
  fastcgi_temp_path /tmp/fastcgi;
  scgi_temp_path /tmp/scgi;
  uwsgi_temp_path /tmp/uwsgi;
  resolver __DNS__ ipv6=off valid=15s;
  resolver_timeout 4s;
  map $http_upgrade $connection_upgrade { default upgrade; '' close; }
  ${cf}
  geo $realip_remote_addr $cloudflare {
    default 0;
    ${networks.map(net => net + ' 1;').join('\n    ')}
  }
  map "$server_addr:$cloudflare" $allowed {
    default 0;
    "__HOST__:0" 1;
    ~:1$ 1;
  }
  server {
    include /tmp/http-ports;
    ${guards}
    ${challenge}
    location = /health/gateway {
      set $gateway ${upstream}:8080;
      proxy_pass http://$gateway;
    }
    location / { return 308 https://${domain}$request_uri; }
  }
  #TLS_START
  server {
    include /tmp/https-ports;
    http2 on;
    ${guards}
    if ($ssl_server_name != ${domain}) { return 410; }
    ssl_certificate /tls/tls.crt;
    ssl_certificate_key /tls/tls.key;
    ssl_protocols TLSv1.2 TLSv1.3;
    ssl_session_cache shared:TLS:10m;
    client_max_body_size 80m;
    add_header Strict-Transport-Security "max-age=31536000; includeSubDomains" always;
    add_header X-Content-Type-Options "nosniff" always;
    add_header Referrer-Policy "strict-origin-when-cross-origin" always;
    add_header X-Frame-Options "DENY" always;
    add_header Content-Security-Policy "frame-ancestors 'none'; base-uri 'self'; object-src 'none'" always;
    ${challenge}
    location / {
      set $gateway ${upstream}:8080;
      proxy_pass http://$gateway;
      proxy_bind __HOST__;
      proxy_http_version 1.1;
      proxy_set_header Host ${domain};
      proxy_set_header X-Forwarded-Host ${domain};
      proxy_set_header X-Forwarded-Proto https;
      proxy_set_header X-Forwarded-Port 443;
      proxy_set_header X-Forwarded-For $remote_addr;
      proxy_set_header X-Real-IP $remote_addr;
      proxy_set_header CF-Connecting-IP "";
      proxy_set_header Forwarded "";
      proxy_set_header Upgrade $http_upgrade;
      proxy_set_header Connection $connection_upgrade;
      proxy_buffering off;
      proxy_connect_timeout 10s;
      proxy_read_timeout 3600s;
      proxy_send_timeout 3600s;
    }
  }
  #TLS_END
}
`;
}

// Only the WireGuard address and locally assigned public IPv4 addresses.
// A shared/NAT address is never inferred from an external IP lookup.
const serve = `set -eu
DNS=$(awk '/^nameserver/{print $2;exit}' /etc/resolv.conf)
for ip in "$DNS" "$TF_HOST_IP"; do
  echo "$ip" | grep -Eq '^([0-9]{1,3}\\.){3}[0-9]{1,3}$' || exit 1
done
ip -o -4 addr show dev "$TF_WG" | awk '{print $4}' | cut -d/ -f1 | grep -Fxq "$TF_HOST_IP" || exit 1
ip -o -4 addr show scope global | awk '{print $4}' | cut -d/ -f1 | awk -F. '
  $1==0 || $1==10 || $1==127 || $1>=224 || ($1==100 && $2>=64 && $2<=127) ||
  ($1==169 && $2==254) || ($1==172 && $2>=16 && $2<=31) ||
  ($1==192 && ($2==168 || $2==0)) || ($1==198 && ($2==18 || $2==19 || $2==51)) ||
  ($1==203 && $2==0 && $3==113) { next }
  {print}' > /tmp/addresses
echo "$TF_HOST_IP" >> /tmp/addresses
sort -u /tmp/addresses | awk '{print "listen "$1":80;"}' > /tmp/http-ports
sort -u /tmp/addresses | awk '{print "listen "$1":443 ssl;"}' > /tmp/https-ports
sed "s/__HOST__/$TF_HOST_IP/g; s/__DNS__/$DNS/g" /edge/nginx.conf > /tmp/full
current=""
if test -s /tls/tls.crt && test -s /tls/tls.key; then
  current=$(readlink /tls/..data)
  cp /tmp/full /tmp/nginx.conf
else
  sed '/#TLS_START/,/#TLS_END/d' /tmp/full > /tmp/nginx.conf
fi
nginx -t -c /tmp/nginx.conf
(
  while sleep 10; do
    next=$(readlink /tls/..data) || continue
    test "$current" != "$next" && test -s /tls/tls.crt && test -s /tls/tls.key || continue
    if nginx -t -c /tmp/full; then
      cp /tmp/full /tmp/nginx.next && mv /tmp/nginx.next /tmp/nginx.conf
      if nginx -c /tmp/nginx.conf -s reload; then current=$next; fi
    fi
  done
) &
exec nginx -c /tmp/nginx.conf -g 'daemon off;'`;

export function publicEdgeResources(c) {
  validatePublicEdge(c);
  if (!c.publicEdge) return [];
  const domain = new URL(c.publicUrl).hostname;
  const meta = n => ({ name: n, namespace: c.namespace, labels: { 'taskforge.io/cluster': c.clusterName } });
  const labels = { app: name, 'taskforge.io/workload': name, 'taskforge.io/cluster-id': c.clusterId };
  const full = { 'taskforge.io/member': 'true', 'taskforge.io/cluster-id': c.clusterId, 'taskforge.io/full-api': 'true' };
  const solver = { 'taskforge.io/http01': name };
  const conf = site(c);
  return [
    { apiVersion: 'v1', kind: 'ConfigMap', metadata: meta(name), data: { 'nginx.conf': conf } },
    { apiVersion: 'v1', kind: 'Service', metadata: meta(name + '-acme'),
      spec: { type: 'ClusterIP', selector: solver, ports: [{ name: 'http01', port: 8089, targetPort: 8089 }] } },
    // hostNetwork -> remote solver is SNATed to the Flannel node address.
    { apiVersion: 'networking.k8s.io/v1', kind: 'NetworkPolicy', metadata: meta(name + '-acme'),
      spec: { podSelector: { matchLabels: solver }, policyTypes: ['Ingress'],
        ingress: [{ from: [{ ipBlock: { cidr: c.podCIDR } }], ports: [{ protocol: 'TCP', port: 8089 }] }] } },
    { apiVersion: 'apps/v1', kind: 'DaemonSet', metadata: meta(name), spec: {
      selector: { matchLabels: { app: name } }, updateStrategy: { type: 'RollingUpdate', rollingUpdate: { maxUnavailable: 1 } },
      template: { metadata: { labels, annotations: { 'taskforge.io/edge-config': createHash('sha256').update(conf).digest('hex') } },
        spec: {
          hostNetwork: true, dnsPolicy: 'ClusterFirstWithHostNet', automountServiceAccountToken: false, enableServiceLinks: false,
          nodeSelector: full, terminationGracePeriodSeconds: 12,
          volumes: [{ name: 'tls', secret: { secretName: tls, optional: true, defaultMode: 0o400 } },
            { name: 'config', configMap: { name } }, { name: 'tmp', emptyDir: { sizeLimit: '512Mi' } }],
          containers: [{
            name: 'edge', image: nginx, imagePullPolicy: 'IfNotPresent', command: ['/bin/sh', '-ec'], args: [serve],
            env: [{ name: 'TF_HOST_IP', valueFrom: { fieldRef: { fieldPath: 'status.hostIP' } } },
              { name: 'TF_WG', value: c.vpnInterface }],
            ports: [80, 443].map(port => ({ name: port === 80 ? 'http' : 'https', containerPort: port, hostPort: port })),
            securityContext: { runAsUser: 0, allowPrivilegeEscalation: false, readOnlyRootFilesystem: true,
              capabilities: { drop: ['ALL'], add: ['NET_BIND_SERVICE', 'SETUID', 'SETGID', 'CHOWN'] },
              seccompProfile: { type: 'RuntimeDefault' } },
            volumeMounts: [{ name: 'tls', mountPath: '/tls', readOnly: true },
              { name: 'config', mountPath: '/edge', readOnly: true }, { name: 'tmp', mountPath: '/tmp' }],
            readinessProbe: { exec: { command: ['/bin/sh', '-ec',
              `test -s /tls/tls.crt && nc -z -w 2 "$TF_HOST_IP" 443 && wget -q -T 3 --header="Host: ${domain}" -O - "http://$TF_HOST_IP/health/gateway" | grep -qx ok`] },
              periodSeconds: 5, timeoutSeconds: 5 },
            resources: { requests: { cpu: '20m', memory: '24Mi' }, limits: { memory: '256Mi' } },
          }],
        } },
    } },
    { apiVersion: 'cert-manager.io/v1', kind: 'Issuer', metadata: meta(name),
      spec: { acme: { server: 'https://acme-v02.api.letsencrypt.org/directory',
        privateKeySecretRef: { name: name + '-account' },
        solvers: [{ http01: { ingress: { ingressClassName: name, serviceType: 'ClusterIP',
          podTemplate: { metadata: { labels: solver }, spec: { nodeSelector: full } } } } }] } } },
    { apiVersion: 'cert-manager.io/v1', kind: 'Certificate', metadata: meta(name),
      spec: { secretName: tls, dnsNames: [domain], issuerRef: { kind: 'Issuer', name },
        privateKey: { algorithm: 'ECDSA', size: 256, rotationPolicy: 'Always' }, renewBefore: '720h' } },
  ];
}
