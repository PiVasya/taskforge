#!/usr/bin/env node
// Real single-node K3s starter. Local-only defaults. This is NOT the RF3 profile.
import fs from 'node:fs';
import { createHash } from 'node:crypto';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import {
  DATABASE_SERVICES,
  render,
  toYaml,
} from '../manifest.mjs';

export const CORE_NAMES = Object.freeze([
  'identity-api','education-api','content-api','tasks-api','solutions-api','execution-api'
]);
export const OPTIONAL_NAMES = Object.freeze(DATABASE_SERVICES.map(x=>x.name).filter(x=>!CORE_NAMES.includes(x)));
export const LOCAL_IMAGE_PREFIX='ghcr.io/pivasya/taskforge-k3s-lab';
export const LOCAL_IMAGE_TAG='lab-local-v1';
export const LOCAL_RELEASE='lab1';
export const LOCAL_NAMESPACE='taskforge-k3s-lab';
// Fixed stable version with the 2026-11 HTTP/2 security fixes.
export const GATEWAY_VERSION='1.30.8';
export const GATEWAY_IMAGE=`docker.io/library/nginx:${GATEWAY_VERSION}-alpine`;
export const STORAGE_IMAGE='docker.io/chrislusf/seaweedfs:4.56';
export const STORAGE_PROBE_IMAGE='docker.io/curlimages/curl:8.20.0';
export const STORAGE_BUCKET='taskforge-k3s-lab-files';
const resource=(kind,name,spec,extra={})=>({apiVersion:kind==='Namespace'?'v1':kind==='Deployment'?'apps/v1':'v1',kind,metadata:{name,...(kind==='Namespace'?{}:{namespace:LOCAL_NAMESPACE})},...extra,...(spec?{spec}:{})});
const envSecret=(name,key,secret='taskforge-app-secrets')=>({name,valueFrom:{secretKeyRef:{name:secret,key}}});
const dep=(name,image,port,opts={})=>{
 const c={name,image,imagePullPolicy:opts.local?'Never':'IfNotPresent',ports:[{containerPort:port,name:'http'}],resources:{requests:{cpu:'50m',memory:'96Mi'},limits:{memory:opts.memory||'512Mi'}}};
 if(opts.command)c.command=opts.command;
 if(opts.args)c.args=opts.args;
 if(opts.env)c.env=opts.env;
 if(opts.mount){c.volumeMounts=[{name:'data',mountPath:opts.mount}];}
 if(opts.config){c.volumeMounts=[{name:'gateway-config',mountPath:'/etc/nginx/taskforge-lab',readOnly:true}];}
 if(opts.ready)c.readinessProbe={httpGet:{path:opts.ready,port:'http'},periodSeconds:5,initialDelaySeconds:3};
 if(opts.tcpReady){
  c.startupProbe={tcpSocket:{port},periodSeconds:5,failureThreshold:60};
  c.readinessProbe={tcpSocket:{port},periodSeconds:5,timeoutSeconds:2};
 }
 const pod={automountServiceAccountToken:false,containers:[c],...(opts.mount?{volumes:[{name:'data',persistentVolumeClaim:{claimName:`${name}-data`}}]}:{}),...(opts.config?{volumes:[{name:'gateway-config',configMap:{name:'local-gateway-config'}}]}:{})};
 return {apiVersion:'apps/v1',kind:'Deployment',metadata:{namespace:LOCAL_NAMESPACE,name},spec:{replicas:1,selector:{matchLabels:{app:name}},strategy:{type:'Recreate'},template:{metadata:{labels:{app:name}},spec:pod}}};
};
const svc=(name,port,target=port,more=[])=>({apiVersion:'v1',kind:'Service',metadata:{namespace:LOCAL_NAMESPACE,name},spec:{selector:{app:name},ports:[{name:'main',port,targetPort:target},...more]}});
const pvc=(name,size)=>({apiVersion:'v1',kind:'PersistentVolumeClaim',metadata:{namespace:LOCAL_NAMESPACE,name:`${name}-data`},spec:{accessModes:['ReadWriteOnce'],storageClassName:'local-path',resources:{requests:{storage:size}}}});
const configMap=(name,data)=>({apiVersion:'v1',kind:'ConfigMap',metadata:{namespace:LOCAL_NAMESPACE,name},data});
const configEnv={
  ASPNETCORE_ENVIRONMENT:'Development',
  ASPNETCORE_URLS:'http://+:8080',
  TASKFORGE_DEBUG_LOGS:'1',
  Cluster__MultiNode:'true',
  Cluster__Namespace:LOCAL_NAMESPACE,
  Database__RequireYugabyte:'true',
  Database__MigrateOnStartup:'false',
  Database__EnsureCreated:'false',
  Database__MigrationJobOnly:'false',
  Cache__Enabled:'true',
  Redis__Host:'redis',
  RabbitMq__Host:'rabbitmq',
  RabbitMq__UserName:'taskforge',
  S3__Endpoint:'http://seaweedfs:8333',
  S3__PublicEndpoint:'http://127.0.0.1:18080',
  S3__Bucket:STORAGE_BUCKET,
  ClusterTelemetry__AgentUrls:'',
  ClusterTelemetry__LocalTelemetryPath:'',
  ClusterTelemetry__NotificationsEnabled:'false',
  S3__UsePathStyle:'true',
  S3__Region:'us-east-1',
  CodeAnalyzer__Enabled:'false',
  Browser__Enabled:'false',
  AiRemoteBrowser__Enabled:'false',
  Seed__InitialCatalog:'false',
  Jwt__Issuer:'TaskForgeK3sLab',
  Jwt__Audience:'TaskForgeK3sLab',
  Bootstrap__FirstUserIsAdmin:'false',
};
for(const s of DATABASE_SERVICES){const key=s.name.replaceAll('-api','');const proper=key==='ai'?'Ai':key[0].toUpperCase()+key.slice(1);configEnv[`Services__${proper}Api`]=`http://${s.name}:8080`;}
// Also the service aliases used by legacy cross-service HTTP calls.
Object.assign(configEnv,{Services__TasksApi:'http://tasks-api:8080',Services__SolutionsApi:'http://solutions-api:8080',Services__IdentityApi:'http://identity-api:8080',Services__EducationApi:'http://education-api:8080',Services__ExecutionApi:'http://execution-api:8080',Services__FilesApi:'http://files-api:8080'});

const routes=[
 ['^/api/sql(?:/|$)','tasks-api',{body:'4m'}],
 ['^/api/courses/[^/]+/(?:code-assignments|image-assignments|test-assignments|math-assignments|sql-assignments)(?:/|$)','tasks-api'],
 ['^/api/(?:code-assignments|image-assignments|test-assignments|math-assignments|sql-assignments)(?:/|$)','tasks-api',{body:'16m'}],
 ['^/api/(?:code-solutions|image-solutions|sql-solutions)(?:/|$)','solutions-api',{body:'16m'}],
 ['^/api/courses/[^/]+/learning-map(?:/|$)','tasks-api',{stream:true}],
 ['^/api/courses/[^/]+/assignments/transfers/[^/]+/result$','tasks-api',{stream:true,timeout:'60s'}],
 ['^/api/courses/[^/]+/assignments(?:/|$)','tasks-api'],
 ['^/api/admin/users/[^/]+/groups(?:/|$)','education-api'],
 ['^/api/admin/users/[^/]+/(?:test-attempts|math-attempts)(?:/|$)','tasks-api'],
 ['^/api/admin/users/[^/]+/(?:solutions|image-solutions)(?:/|$)','solutions-api'],
 ['^/api/me/ui-settings(?:/|$)','identity-api'],
 ['^/api/admin/solution-events$','solutions-api',{stream:true,timeout:'1h'}],
 ['^/api/admin/task-solution-events$','solutions-api',{stream:true,timeout:'1h'}],
 ['^/api/admin/solution-users(?:/|$)','solutions-api'],
 ['^/api/(?:auth|users|profile)(?:/|$)','identity-api'],
 ['^/api/admin/(?:users|feature-roles)(?:/|$)','identity-api'],
 ['^/api/integrations/(?:telegram|discord|messengers)(?:/|$)','identity-api'],
 ['^/api/(?:courses|groups)(?:/|$)','education-api'],
 ['^/api/admin/groups(?:/|$)','education-api'],
 ['^/api/learning(?:/|$)','content-api'],
 ['^/api/admin/learning(?:/|$)','content-api'],
 ['^/api/(?:assignments|tests)(?:/|$)','tasks-api'],
 ['^/api/admin/(?:assignments|test-attempts|math-attempts)(?:/|$)','tasks-api'],
 ['^/api/me/(?:test-attempts|math-attempts)(?:/|$)','tasks-api'],
 ['^/api/solutions/sql(?:/|$)',null],
 ['^/api/(?:solutions|judge|judge2|leaderboard|badges|quotas)(?:/|$)','solutions-api'],
 ['^/api/me/(?:solutions|image-solutions|quotas)(?:/|$)','solutions-api'],
 ['^/api/admin/(?:solutions|image-solutions|leaderboard|rating)(?:/|$)','solutions-api'],
 ['^/api/compiler/sessions/[^/]+/socket$','execution-api',{socket:true,timeout:'300s'}],
 ['^/api/(?:compiler|image-runners|execution)(?:/|$)','execution-api'],
 ['^/api/admin/ai/(?:account-manager|investigation)(?:/|$)','ai-api'],
 ['^/api/support(?:/|$)','support-api'],
 ['^/api/telegram(?:/|$)','support-api'],
 ['^/api/minecraft(?:/|$)','minecraft-api'],
 ['^/api/integrations/minecraft(?:/|$)','minecraft-api'],
 ['^/api/admin/minecraft-links(?:/|$)','minecraft-api'],
 ['^/api/(?:files|private-files)(?:/|$)','files-api'],
 ['^/api/notifications(?:/|$)','notifications-api'],
 ['^/api/(?:activity|system-status)(?:/|$)','observability-api'],
 ['^/api/admin/cluster/diagnostics/[^/]+/[^/]+/download$','observability-api',{stream:true,unbufferedRequest:true,timeout:'30m'}],
 ['^/api/admin/(?:activity|system-status|cluster|analytics)(?:/|$)','observability-api'],
];

// Nginx inherits proxy_set_header only when NONE is set at the child level.
// Emit the complete origin/identity contract in every proxy location (including
// WebSocket and S3), never rely on inheritance. This is the direct HTTP lab
// edge: do not trust forwarding or Cloudflare headers provided by clients.
function proxyLocation(location,service,port,opts={}){
 const lines=[
  `  location ${location} {`,
  `    set $tf_backend '${service}.${LOCAL_NAMESPACE}.svc.cluster.local:${port}';`,
  '    proxy_pass http://$tf_backend;',
  '    proxy_http_version 1.1;',
  '    proxy_set_header Host $tf_public_host;',
  '    proxy_set_header X-Forwarded-Host $tf_public_host;',
  '    proxy_set_header X-Forwarded-Proto $scheme;',
  '    proxy_set_header X-Forwarded-Port $tf_public_port;',
  '    proxy_set_header X-Forwarded-Ssl $tf_forwarded_ssl;',
  '    proxy_set_header X-Real-IP $remote_addr;',
  '    proxy_set_header X-TaskForge-Client-IP $remote_addr;',
  '    proxy_set_header X-Forwarded-For $remote_addr;',
  '    proxy_set_header Forwarded "";',
  '    proxy_set_header CF-Connecting-IP "";',
  '    proxy_set_header X-Request-ID $request_id;',
  '    proxy_set_header X-TaskForge-Gateway-Request-Id $request_id;',
  '    proxy_set_header X-TaskForge-Gateway-Host $tf_public_host;',
  opts.socket?'    proxy_set_header Upgrade $http_upgrade;':'    proxy_set_header Upgrade "";',
  opts.socket?'    proxy_set_header Connection $tf_connection_upgrade;':'    proxy_set_header Connection "";',
  // Variable upstreams require an explicit redirect policy. Do not rewrite
  // arbitrary external URLs (e.g. identity providers) to this lab's origin.
  '    proxy_redirect off;',
  `    proxy_read_timeout ${opts.timeout||'180s'};`,
  `    proxy_send_timeout ${opts.timeout||'180s'};`,
 ];
 if(opts.body)lines.push(`    client_max_body_size ${opts.body};`);
 if(opts.stream)lines.push('    proxy_buffering off;','    proxy_cache off;');
 if(opts.unbufferedRequest)lines.push('    proxy_request_buffering off;');
 lines.push('  }');
 return lines.join('\n');
}

export function gatewayConfig(){
 const base=`# One-node K3s direct HTTP edge. Never trust client-supplied forwarding headers.
# Retain the exact browser authority (including non-default ports) for CSRF
# origin validation and S3 signatures. Default port follows the public scheme.
map $http_host $tf_public_host {
  default $http_host;
  '' $host;
}
map $scheme $tf_default_port {
  default 80;
  https 443;
}
map $http_host $tf_public_port {
  default $tf_default_port;
  ~:(?<tf_explicit_port>[0-9]+)$ $tf_explicit_port;
}
map $scheme $tf_forwarded_ssl {
  default off;
  https on;
}
map $http_upgrade $tf_connection_upgrade {
  default upgrade;
  '' close;
}
server {
  listen 8080;
  http2 on;
  server_name _;
  resolver __DNS__ valid=10s ipv6=off;
  resolver_timeout 5s;
  client_max_body_size 80m;
  absolute_redirect off;
  server_name_in_redirect off;
  port_in_redirect off;
  # Normalize API trailing slashes internally, not the signed S3 path.
  rewrite ^(/api/.+)/+$ $1 last;
  location = /health/gateway { default_type text/plain; return 200 'ok'; }
`;
 const config=routes.map(([pattern,service,opts])=>service
  ?proxyLocation(`~* ${pattern}`,service,8080,opts)
  :`  location ~* ${pattern} { return 404; }`).join('\n');
 // The four currently implemented SignalR hubs belong to distinct APIs.
 const hubs=[['course-map','education-api'],['support','support-api'],['minecraft-chat','minecraft-api'],['assignment-analytics','tasks-api']]
  .map(([hub,service])=>proxyLocation(`~* ^/hubs/${hub}(?:/|$)`,service,8080,{socket:true,timeout:'3600s'})).join('\n');
 const bucket=proxyLocation(`^~ /${STORAGE_BUCKET}/`,'seaweedfs',8333,{unbufferedRequest:true,timeout:'300s'});
 const front=proxyLocation('/','front',80);
 const fallback=`  location /api/ { return 404; }
  location /hubs/ { return 404; }
`;
 return [base,config,hubs,bucket,fallback,front,'}\n'].join('\n');
}

export function buildLocalManifests(profile='core'){
 if(!['core','all-api'].includes(profile))throw new Error(`Unknown profile ${profile}`);
 const services=profile==='core'?DATABASE_SERVICES.filter(s=>CORE_NAMES.includes(s.name)):DATABASE_SERVICES;
 const opts={namespace:LOCAL_NAMESPACE,replicas:1,release:LOCAL_RELEASE,imagePrefix:LOCAL_IMAGE_PREFIX,imageTag:LOCAL_IMAGE_TAG,imagePullSecret:''};
 const all=render(opts);
 const jobs=all.jobs.filter(j=>services.some(s=>j.metadata.name===`migrate-${s.name}-${LOCAL_RELEASE}`));
 const apps=all.apps.filter(x=>services.some(s=>x.metadata.name===s.name)||x.metadata.name==='rating-worker');
 for(const obj of [...jobs,...apps]){
  if(['Job','Deployment'].includes(obj.kind))obj.spec.template.spec.automountServiceAccountToken=false;
  if(obj.kind==='Job')obj.spec.template.spec.containers[0].imagePullPolicy='Never';
  if(obj.kind==='Deployment'){
    const c=obj.spec.template.spec.containers[0];c.imagePullPolicy='Never';
    c.resources={requests:{cpu:'50m',memory:'128Mi'},limits:{memory:'768Mi'}};
  }
 }
 const ns={apiVersion:'v1',kind:'Namespace',metadata:{name:LOCAL_NAMESPACE,labels:{'taskforge.io/use':'k3s-isolated-lab'}}};
 const isolation={apiVersion:'networking.k8s.io/v1',kind:'NetworkPolicy',
  metadata:{namespace:LOCAL_NAMESPACE,name:'sandbox-no-external-egress'},
  spec:{podSelector:{},policyTypes:['Egress'],egress:[
    {to:[{podSelector:{}}]},
    {to:[{namespaceSelector:{matchLabels:{'kubernetes.io/metadata.name':'taskforge-k3s-lab-db'}}}],ports:[{protocol:'TCP',port:5433}]},
    {to:[{namespaceSelector:{matchLabels:{'kubernetes.io/metadata.name':'kube-system'}}}],ports:[{protocol:'UDP',port:53},{protocol:'TCP',port:53}]}
  ]}
 };
 // Only S3 is reachable from other pods; mini's filer/master/admin ports are
 // internal implementation details, not an alternative unauthenticated API.
 const storageIngress={apiVersion:'networking.k8s.io/v1',kind:'NetworkPolicy',
  metadata:{namespace:LOCAL_NAMESPACE,name:'seaweedfs-s3-only'},
  spec:{podSelector:{matchLabels:{app:'seaweedfs'}},policyTypes:['Ingress'],
        ingress:[{from:[{podSelector:{}}],ports:[{protocol:'TCP',port:8333}]}]}
 };
 const appIngress={apiVersion:'networking.k8s.io/v1',kind:'NetworkPolicy',
  metadata:{namespace:LOCAL_NAMESPACE,name:'lab-same-namespace-ingress'},
  spec:{podSelector:{matchExpressions:[{key:'app',operator:'NotIn',values:['seaweedfs']}]},
        policyTypes:['Ingress'],ingress:[{from:[{podSelector:{}}]}]}
 };
 const infra=[ns,isolation,storageIngress,appIngress,configMap('taskforge-app-config',configEnv),
  pvc('redis','2Gi'),pvc('rabbitmq','2Gi'),pvc('seaweedfs','5Gi'),
  dep('redis','redis:7.4-alpine',6379,{mount:'/data',memory:'256Mi',command:['sh','-ec'],args:['exec redis-server --appendonly yes --requirepass "$REDIS_PASSWORD"'],env:[envSecret('REDIS_PASSWORD','REDIS_PASSWORD')]}),
  svc('redis',6379),
  dep('rabbitmq','rabbitmq:3.13-management-alpine',5672,{mount:'/var/lib/rabbitmq',memory:'512Mi',env:[{name:'RABBITMQ_DEFAULT_USER',value:'taskforge'},envSecret('RABBITMQ_DEFAULT_PASS','RABBITMQ_PASSWORD')]}),
  svc('rabbitmq',5672,5672,[{name:'management',port:15672,targetPort:15672}]),
  dep('seaweedfs',STORAGE_IMAGE,8333,{mount:'/data',memory:'1Gi',
    // Use the official image entrypoint; mini bootstraps the authenticated S3 bucket.
    args:['mini','-dir=/data','-ip.bind=0.0.0.0','-admin.allowInsecureBind=false','-webdav.allowInsecureBind=false'],
    env:[envSecret('AWS_ACCESS_KEY_ID','S3_ACCESS_KEY','taskforge-s3-secrets'),envSecret('AWS_SECRET_ACCESS_KEY','S3_SECRET_KEY','taskforge-s3-secrets'),envSecret('WEED_ADMIN_PASSWORD','S3_ADMIN_PASSWORD','taskforge-s3-secrets'),{name:'S3_BUCKET',value:STORAGE_BUCKET}],tcpReady:true}),
  svc('seaweedfs',8333),
 ];
 const siteConfig=gatewayConfig();
 const web=[
  configMap('local-gateway-config',{'site.conf':siteConfig}),
  dep('front',`${LOCAL_IMAGE_PREFIX}/front:${LOCAL_IMAGE_TAG}`,80,{local:true,ready:'/health',memory:'384Mi'}),
  svc('front',80),
  dep('local-gateway',GATEWAY_IMAGE,8080,{config:true,ready:'/health/gateway',memory:'128Mi',command:['/bin/sh','-ec'],args:[`test "$(nginx -v 2>&1)" = "nginx version: nginx/${GATEWAY_VERSION}" || { echo "BLOCKED: unexpected Nginx version" >&2; exit 1; }; DNS="$(awk '/^nameserver/{print $2;exit}' /etc/resolv.conf)"; test -n "$DNS"; sed "s/__DNS__/$DNS/g" /etc/nginx/taskforge-lab/site.conf >/etc/nginx/conf.d/default.conf; nginx -t; exec nginx -g 'daemon off;'`]}),
  svc('local-gateway',8080),
 ];
 // Nginx reads the rendered config at process startup. A ConfigMap-only
 // update is not enough; changing its digest must roll the gateway Pod.
 web.find(x=>x.kind==='Deployment'&&x.metadata.name==='local-gateway').spec.template.metadata.annotations={
  'taskforge.io/gateway-config-sha256':createHash('sha256').update(siteConfig).digest('hex')
 };
 return{profile,infra,jobs,apps,web,dbNames:services.map(s=>s.database)};
}

export function writeLocalFiles(dir,profile='core'){
 const files=buildLocalManifests(profile);
 if(fs.existsSync(dir)&&fs.readdirSync(dir).length)throw new Error('Refusing to overwrite nonempty output directory: '+dir);
 fs.mkdirSync(dir,{recursive:true});
 for(const [name,value] of Object.entries({'01-infra.json.yaml':files.infra,'02-migrations.json.yaml':files.jobs,'03-apis.json.yaml':files.apps,'04-web.json.yaml':files.web}))
  fs.writeFileSync(path.join(dir,name),toYaml(value));
 fs.writeFileSync(path.join(dir,'inventory.json'),JSON.stringify({profile,databases:files.dbNames,thirdPartyImages:[...new Set([...files.infra,...files.web].filter(x=>x.kind==='Deployment').map(x=>x.spec.template.spec.containers[0]).filter(c=>c.imagePullPolicy!=='Never').map(c=>c.image).concat(STORAGE_PROBE_IMAGE))],images:[...files.apps.filter(x=>x.kind==='Deployment').map(x=>x.spec.template.spec.containers[0].image),`${LOCAL_IMAGE_PREFIX}/front:${LOCAL_IMAGE_TAG}`]},null,2)+'\n');
 return files;
}
if(process.argv[1]&&path.resolve(process.argv[1])===fileURLToPath(import.meta.url)){
 try{
  const args=process.argv.slice(2);if(args.length!==2||!['core','all-api'].includes(args[0]))throw new Error('Usage: node generate.mjs core|all-api OUTPUT_EMPTY_DIR');
  const f=writeLocalFiles(path.resolve(args[1]),args[0]);
  console.log(`LOCAL K3S: ${f.profile}; ${f.jobs.length} DB migration Jobs, ${f.apps.filter(x=>x.kind==='Deployment').length} API Deployments, real front + gateway, Redis/RabbitMQ/SeaweedFS.`);
 }catch(e){console.error('ERROR:',e.message);process.exitCode=2;}
}
