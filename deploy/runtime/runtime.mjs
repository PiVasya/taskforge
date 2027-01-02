#!/usr/bin/env node
// Reviewed runtime templates. deploy/render.mjs rebases them into taskforge-v2.
import fs from 'node:fs';
import { createHash } from 'node:crypto';
import path from 'node:path';
import { isIP } from 'node:net';
import { fileURLToPath } from 'node:url';
import {
  DATABASE_SERVICES,
  render,
  toYaml,
} from './manifest.mjs';

export const CORE_NAMES = Object.freeze([
  'identity-api','education-api','tasks-api','solutions-api','execution-api'
]);
export const OPTIONAL_NAMES = Object.freeze(DATABASE_SERVICES.map(x=>x.name).filter(x=>!CORE_NAMES.includes(x)));
export const LOCAL_IMAGE_PREFIX='ghcr.io/pivasya/taskforge-k3s-lab';
export const LOCAL_IMAGE_TAG='lab-local-v1';
export const LOCAL_RELEASE='lab1';
export const LOCAL_NAMESPACE='taskforge-k3s-lab';
// Fixed stable version with the 2026-11 HTTP/2 security fixes.
export const GATEWAY_VERSION='1.30.8';
export const GATEWAY_IMAGE=`docker.io/library/nginx:${GATEWAY_VERSION}-alpine`;
export const RABBIT_IMAGE='docker.io/library/rabbitmq:3.13-management-alpine';
export const RABBIT_NODE='rabbit@taskforge-rabbitmq';
export const SQL_IMAGE_DEFAULTS=Object.freeze({postgres:'postgres:18-bookworm',mysql:'mysql@sha256:3466ba4a4828aa8d46fb7c3bc16b67b781c98413cf4ea0fac6feaa6e881faa26'});
export const STORAGE_IMAGE='docker.io/chrislusf/seaweedfs:4.56';
export const STORAGE_PROBE_IMAGE='docker.io/curlimages/curl:8.20.0';
export const NODE_EXPORTER_IMAGE='docker.io/prom/node-exporter:v1.13.1@sha256:7296504d4ada44b7d7ab4431e27e9f9900d8488f8d55842f4b12ae2704e16dfe';
export const STORAGE_BUCKET='taskforge-k3s-lab-files';
export const LANGUAGE_RUNNERS=Object.freeze(['cpp','csharp','java','python','pascal','javascript'].map(x=>`${x}-runner`));
export const EXECUTION_IMAGES=Object.freeze(['code-analyzer','execution-worker','image-analyzer','sql-worker',...LANGUAGE_RUNNERS]);
const RESTRICTED='taskforge.io/execution-isolated';
const isolated={matchLabels:{[RESTRICTED]:'true'}};
const CONTROL='taskforge.io/node-control';
const trusted={matchExpressions:[{key:RESTRICTED,operator:'DoesNotExist'},{key:CONTROL,operator:'DoesNotExist'}]};
const executionCallers={matchExpressions:[{key:'app',operator:'In',values:['execution-api','execution-worker','tasks-api']},{key:RESTRICTED,operator:'DoesNotExist'}]};
const security=(uid)=>({runAsNonRoot:true,runAsUser:uid,runAsGroup:uid,allowPrivilegeEscalation:false,readOnlyRootFilesystem:true,capabilities:{drop:['ALL']},seccompProfile:{type:'RuntimeDefault'}});
const execImage=name=>`${LOCAL_IMAGE_PREFIX}/${name}:${LOCAL_IMAGE_TAG}`;
const tmpVolume={name:'tmp',emptyDir:{sizeLimit:'1Gi'}};
function isolatedRuntime(name,{uid=65534,memory='1Gi',ready='/ready',signed=false,interactive=false,analyzer=false}={}){
 const d=dep(name,execImage(name),8080,{local:true,memory,ready});
 const pod=d.spec.template.spec,c=pod.containers[0];
 d.spec.template.metadata.labels[RESTRICTED]='true';
 pod.enableServiceLinks=false;
 pod.securityContext={runAsNonRoot:true,runAsUser:uid,runAsGroup:uid,fsGroup:uid,seccompProfile:{type:'RuntimeDefault'}};
 c.securityContext=security(uid);
 c.resources={requests:{cpu:'50m',memory:'128Mi','ephemeral-storage':'64Mi'},limits:{cpu:'2',memory,'ephemeral-storage':'2Gi'}};
 c.startupProbe={httpGet:{path:ready,port:'http'},periodSeconds:5,timeoutSeconds:4,failureThreshold:100};
 c.readinessProbe={httpGet:{path:ready,port:'http'},periodSeconds:5,timeoutSeconds:4};
 c.livenessProbe={httpGet:{path:'/health',port:'http'},periodSeconds:15,timeoutSeconds:3,failureThreshold:4};
 c.env=[{name:'HOME',value:'/tmp'},{name:'TMPDIR',value:'/tmp'},{name:'TASKFORGE_DEBUG_LOGS',value:'1'}];
 pod.volumes=[tmpVolume]; c.volumeMounts=[{name:'tmp',mountPath:'/tmp'}];
 if(interactive){
  // One untrusted session per Pod. Parallel users get separate process,
  // filesystem and network namespaces instead of a larger shared semaphore.
  d.spec.replicas=2;
  c.ports.push({name:'interactive',containerPort:9090});
 }
 if(signed){
  pod.volumes.push({name:'public-key',secret:{secretName:'taskforge-code-analyzer-public',defaultMode:292}});
  c.volumeMounts.push({name:'public-key',mountPath:'/run/taskforge-public',readOnly:true});
  c.env.push({name:'CODE_ANALYZER_PUBLIC_KEY_PATH',value:'/run/taskforge-public/public.pem'});
  if(name==='pascal-runner'){
   // The writable /tmp volume hides the directory created by the image. Recreate it as the unprivileged user.
   pod.initContainers=[{name:'prepare-mono-tmp',image:execImage(name),imagePullPolicy:'Never',securityContext:security(uid),command:['/bin/sh','-ec'],args:['mkdir -p /tmp/mono-registry/LocalMachine'],volumeMounts:[{name:'tmp',mountPath:'/tmp'}],resources:{requests:{cpu:'10m',memory:'16Mi'},limits:{cpu:'100m',memory:'64Mi'}}}];
  }
 }
 if(name==='image-analyzer')c.env.push({name:'HF_HUB_OFFLINE',value:'1'},{name:'TRANSFORMERS_OFFLINE',value:'1'});
 if(analyzer){
  // K8s Secret projections are symlinks with root ownership. Analyzer explicitly rejects
  // symlinks and group-readable keys, so copy to an in-memory volume as its own UID.
  pod.volumes.push({name:'private-input',secret:{secretName:'taskforge-code-analyzer-private',defaultMode:288}}, {name:'private-key',emptyDir:{medium:'Memory',sizeLimit:'1Mi'}});
  pod.initContainers=[{name:'prepare-signing-key',image:execImage(name),imagePullPolicy:'Never',securityContext:security(uid),command:['/bin/sh','-ec'],args:['umask 077; cp /input/private.pem /key/private.pem; chmod 0400 /key/private.pem'],volumeMounts:[{name:'private-input',mountPath:'/input',readOnly:true},{name:'private-key',mountPath:'/key'}],resources:{requests:{cpu:'10m',memory:'16Mi'},limits:{cpu:'100m',memory:'64Mi'}}}];
  c.volumeMounts.push({name:'private-key',mountPath:'/run/taskforge-private',readOnly:true});
  c.env.push({name:'CODE_ANALYZER_SIGNING_KEY_PATH',value:'/run/taskforge-private/private.pem'});
 }
 const service=svc(name,8080,8080,interactive?[{name:'interactive',port:9090,targetPort:9090}]:[]);
 if(!interactive)return [d,service];
 // DNS supplies ready Pod addresses; the runner atomically reserves its own
 // slot. No capability registry, worker heartbeat or availability polling.
 const pool=svc(`${name}-pool`,9090);
 pool.spec.selector={app:name};
 pool.spec.clusterIP='None';
 return [d,service,pool];
}
function executionWorker(){
 const d=dep('execution-worker',execImage('execution-worker'),8080,{local:true,memory:'512Mi'});
 const pod=d.spec.template.spec,c=pod.containers[0];delete c.ports;
 pod.enableServiceLinks=false;
 c.securityContext=security(1654);
 pod.securityContext={runAsNonRoot:true,runAsUser:1654,runAsGroup:1654,fsGroup:1654};
 pod.volumes=[tmpVolume];c.volumeMounts=[{name:'tmp',mountPath:'/tmp'}];
 c.env=[{name:'Cluster__Namespace',value:LOCAL_NAMESPACE},{name:'HOME',value:'/tmp'},{name:'DOTNET_EnableDiagnostics',value:'0'},{name:'TASKFORGE_DEBUG_LOGS',value:'1'},
  {name:'TASKFORGE_NODE_LABEL',valueFrom:{fieldRef:{fieldPath:'spec.nodeName'}}},
  {name:'CodeAnalyzer__Enabled',value:'true'},{name:'CodeAnalyzer__FailClosed',value:'true'},
  {name:'CodeAnalyzer__Url',value:'http://code-analyzer:8080'},
  {name:'Services__ExecutionApi',value:'http://execution-api:8080'},
  {name:'RabbitMq__Host',value:'rabbitmq'},{name:'RabbitMq__UserName',value:'taskforge'},envSecret('RabbitMq__Password','RABBITMQ_PASSWORD'),
  envSecret('InternalApi__Key','InternalApi__Key'),envSecret('Redis__ConnectionString','Redis__ConnectionString')];
 return d;
}
function supportBotWorkload(){
 const d=dep('support-bot',execImage('support-bot'),8080,{local:true,memory:'512Mi',ready:'/health/ready'});
 const pod=d.spec.template.spec,c=pod.containers[0];
 d.spec.replicas=1;
 // Telegram long-poll and the support delivery loops must never overlap during an update.
 d.spec.strategy={type:'Recreate'};
 pod.enableServiceLinks=false;
 pod.automountServiceAccountToken=false;
 pod.terminationGracePeriodSeconds=20;
 pod.tolerations=[
  {key:'node.kubernetes.io/not-ready',operator:'Exists',effect:'NoExecute',tolerationSeconds:45},
  {key:'node.kubernetes.io/unreachable',operator:'Exists',effect:'NoExecute',tolerationSeconds:45}
 ];
 pod.securityContext={runAsNonRoot:true,runAsUser:1654,runAsGroup:1654,fsGroup:1654,seccompProfile:{type:'RuntimeDefault'}};
 c.securityContext=security(1654);
 c.resources={requests:{cpu:'50m',memory:'128Mi','ephemeral-storage':'64Mi'},limits:{cpu:'500m',memory:'512Mi','ephemeral-storage':'512Mi'}};
 c.startupProbe={httpGet:{path:'/health/ready',port:'http'},periodSeconds:5,timeoutSeconds:4,failureThreshold:60};
 c.readinessProbe={httpGet:{path:'/health/ready',port:'http'},periodSeconds:10,timeoutSeconds:4,failureThreshold:2};
 c.livenessProbe={tcpSocket:{port:'http'},periodSeconds:15,timeoutSeconds:3,failureThreshold:4};
 c.envFrom=[{configMapRef:{name:'taskforge-app-config'}}];
 c.env=[
  {name:'ASPNETCORE_URLS',value:'http://+:8080'},
  {name:'HOME',value:'/tmp'},{name:'TMPDIR',value:'/tmp'},{name:'TASKFORGE_DEBUG_LOGS',value:'0'},
  {name:'Services__SupportApi',value:'http://support-api:8080'},
  {name:'Services__IdentityApi',value:'http://identity-api:8080'},
  envSecret('InternalApi__Key','InternalApi__Key'),
  envSecret('Redis__ConnectionString','Redis__ConnectionString','taskforge-node-cache-redis'),
  envSecret('ConnectionStrings__Redis','ConnectionStrings__Redis','taskforge-node-cache-redis'),
  envSecret('Telegram__BotToken','SUPPORT_BOT_TOKEN','taskforge-support-bot-secrets'),
  envSecret('SUPPORT_BOT_TOKEN','SUPPORT_BOT_TOKEN','taskforge-support-bot-secrets'),
  envSecret('SUPPORT_BOT_GROUP_ID','SUPPORT_BOT_GROUP_ID','taskforge-support-bot-secrets'),
  {name:'AiAccessTelemetry__GatewayLogTailEnabled',value:'false'}
 ];
 pod.volumes=[tmpVolume];
 c.volumeMounts=[{name:'tmp',mountPath:'/tmp'}];
 return [d,svc('support-bot',8080)];
}
function sqlProvider(engine,image){
 const pg=engine==='postgres', name=pg?'sql-postgres':'sql-mysql', port=pg?5432:3306;
 const args=pg?['-c','shared_buffers=64MB','-c','max_connections=32','-c','fsync=off','-c','full_page_writes=off','-c','log_min_error_statement=panic','-c','log_error_verbosity=terse']:
  // These are disposable sandbox engines, not durable databases. Keep the
  // disposable-runtime tuning from the compose stack: no per-commit fsync and
  // no binlog, so dataset materialization does not turn into a disk stall.
  ['--innodb-buffer-pool-size=134217728','--innodb-redo-log-capacity=67108864','--innodb-flush-log-at-trx-commit=0','--performance-schema=OFF','--skip-log-bin','--mysqlx=OFF','--local-infile=OFF','--secure-file-priv=NULL','--max-connections=32'];
 const env=[envSecret('SQL_SANDBOX_MARKER','SQL_SANDBOX_MARKER','taskforge-sql-secrets'),
  ...(pg?[{name:'POSTGRES_USER',value:'postgres'},envSecret('POSTGRES_PASSWORD','SQL_POSTGRES_PASSWORD','taskforge-sql-secrets')]:
   [{name:'MYSQL_ROOT_HOST',value:'%'},envSecret('MYSQL_ROOT_PASSWORD','SQL_MYSQL_PASSWORD','taskforge-sql-secrets')])];
 const d=dep(name,image,port,{memory:pg?'768Mi':'1Gi',args,env});
 const pod=d.spec.template.spec,c=pod.containers[0];
 d.spec.template.metadata.labels[RESTRICTED]='sql-engine';
 pod.enableServiceLinks=false;
 pod.securityContext={seccompProfile:{type:'RuntimeDefault'}};
 // Official entrypoints initialize as root, then exec the non-root database
 // daemon. Grant only the initialization capabilities; no network/admin caps.
 c.securityContext={runAsUser:0,runAsGroup:0,allowPrivilegeEscalation:false,readOnlyRootFilesystem:true,
  capabilities:{drop:['ALL'],add:['CHOWN','DAC_OVERRIDE','FOWNER','SETGID','SETUID']},seccompProfile:{type:'RuntimeDefault'}};
 c.resources={requests:{cpu:'50m',memory:'128Mi','ephemeral-storage':'64Mi'},limits:{cpu:'1',memory:pg?'768Mi':'1Gi','ephemeral-storage':'1Gi'}};
 // Sandbox data is rebuilt from immutable datasets and must never be persisted
 // or fsynced to node storage. A memory-backed emptyDir matches the old tmpfs
 // runtime and removes the disk I/O cost of constant CREATE/DROP DATABASE churn.
 pod.volumes=[{name:'data',emptyDir:{medium:'Memory',sizeLimit:pg?'384Mi':'512Mi'}},{name:'socket',emptyDir:{sizeLimit:'8Mi'}},
  {name:'tmp',emptyDir:{sizeLimit:'32Mi'}},{name:'init',configMap:{name:`${name}-init`,defaultMode:365}}];
 c.volumeMounts=[{name:'data',mountPath:pg?'/var/lib/postgresql':'/var/lib/mysql'},
  {name:'socket',mountPath:pg?'/var/run/postgresql':'/var/run/mysqld'},
  {name:'tmp',mountPath:'/tmp'},{name:'init',mountPath:'/docker-entrypoint-initdb.d',readOnly:true}];
 const probe=pg?`test "$(cat /proc/1/comm)" = postgres && test "$(awk '/^Uid:/{print $2}' /proc/1/status)" != 0 && test "$(PGPASSWORD="$POSTGRES_PASSWORD" psql -h 127.0.0.1 -U postgres -d postgres -Atqc 'SELECT token FROM taskforge_sql_guard.runtime WHERE singleton=1')" = "$SQL_SANDBOX_MARKER"`:
  `test "$(cat /proc/1/comm)" = mysqld && test "$(awk '/^Uid:/{print $2}' /proc/1/status)" != 0 && test "$(MYSQL_PWD="$MYSQL_ROOT_PASSWORD" mysql --protocol=tcp -h 127.0.0.1 -u root -Nse 'SELECT token FROM taskforge_sql_guard.runtime WHERE singleton=1')" = "$SQL_SANDBOX_MARKER"`;
 c.startupProbe={exec:{command:['sh','-ec',probe]},periodSeconds:5,timeoutSeconds:4,failureThreshold:100};
 c.readinessProbe={exec:{command:['sh','-ec',probe]},periodSeconds:10,timeoutSeconds:4};
 const source=fs.readFileSync(new URL(`../../infrastructure/sql/${engine}-init/10-sandbox-guard.sh`,import.meta.url),'utf8');
 const service=svc(name,port);
 // One disposable engine per compute node. Local is a hard routing boundary,
 // not a preference: a sql-worker must never be sent to a sandbox engine on
 // another node through the shared ClusterIP.
 service.spec.internalTrafficPolicy='Local';
 return [configMap(`${name}-init`,{'10-sandbox-guard.sh':source}),d,service];
}
function sqlWorker(){
 const d=dep('sql-worker',execImage('sql-worker'),8081,{local:true,memory:'768Mi',ready:'/ready'});
 const pod=d.spec.template.spec,c=pod.containers[0];
 d.spec.template.metadata.labels[RESTRICTED]='sql';
 pod.enableServiceLinks=false;
 pod.securityContext={runAsNonRoot:true,runAsUser:10001,runAsGroup:10001,fsGroup:10001,seccompProfile:{type:'RuntimeDefault'}};
 c.securityContext=security(10001);
 c.resources={requests:{cpu:'50m',memory:'128Mi','ephemeral-storage':'64Mi'},limits:{cpu:'1',memory:'768Mi','ephemeral-storage':'512Mi'}};
 pod.terminationGracePeriodSeconds=45;
 pod.volumes=[tmpVolume,{name:'sql-cache',emptyDir:{sizeLimit:'256Mi'}}];
 c.volumeMounts=[{name:'tmp',mountPath:'/tmp'},{name:'sql-cache',mountPath:'/var/cache/taskforge-sql'}];
 c.startupProbe={httpGet:{path:'/ready',port:'http'},periodSeconds:5,timeoutSeconds:4,failureThreshold:100};
 c.readinessProbe={httpGet:{path:'/ready',port:'http'},periodSeconds:5,timeoutSeconds:4};
 c.livenessProbe={httpGet:{path:'/health',port:'http'},periodSeconds:15,timeoutSeconds:3,failureThreshold:4};
 c.env=[{name:'TASKFORGE_DEBUG_LOGS',value:'1'},{name:'TASKFORGE_NODE_ID',valueFrom:{fieldRef:{fieldPath:'metadata.uid'}}},{name:'SQL_CONCURRENCY',value:'1'},{name:'SQL_POOL_MAX_READY',value:'4'},{name:'SQL_POOL_IDLE_READY_SECONDS',value:'300'},{name:'SQL_REQUIRE_ALL_ENGINES',value:'1'},
  {name:'TASKS_API_URL',value:'http://tasks-api:8080'},{name:'EXECUTION_API_URL',value:'http://execution-api:8080'},
  {name:'RABBITMQ_HOST',value:'rabbitmq'},{name:'RABBITMQ_USER',value:'taskforge'},
  envSecret('TASKFORGE_INTERNAL_KEY','InternalApi__Key'),envSecret('RABBITMQ_PASSWORD','RABBITMQ_PASSWORD')];
 // All engines are mandatory in the full profile and use separate sandbox endpoints.
 c.env.push({name:'SQL_POSTGRES_HOST',value:'sql-postgres'},{name:'SQL_MYSQL_HOST',value:'sql-mysql'},
  ...['SQL_POSTGRES_PASSWORD','SQL_MYSQL_PASSWORD','SQL_SANDBOX_MARKER','SQL_POSTGRES_RUNTIME_DIGEST','SQL_MYSQL_RUNTIME_DIGEST'].map(key=>envSecret(key,key,'taskforge-sql-secrets')));
 return d;
}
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
  Database__RequirePgEdge:'false',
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
  S3__UsePathStyle:'true',
  S3__Region:'us-east-1',
  CodeAnalyzer__Enabled:'false',
  CodeAnalyzer__FailClosed:'true',
  CodeAnalyzer__Url:'http://code-analyzer:8080',
  Browser__Enabled:'false',
  AiRemoteBrowser__Enabled:'false',
  Seed__InitialCatalog:'false',
  Jwt__Issuer:'TaskForgeK3sLab',
  Jwt__Audience:'TaskForgeK3sLab',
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
 ['^/api/admin/cluster/kubernetes/logs/download$','observability-api',{stream:true,unbufferedRequest:true,timeout:'30m'}],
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
  '    proxy_set_header X-TaskForge-Site "";',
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

export function gatewayConfig(minecraftEnabled=true,nodeEnergy=false){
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
map $upstream_http_x_taskforge_trace_id $tf_response_trace {
  default -;
  "~^[0-9a-f]{32}$" $upstream_http_x_taskforge_trace_id;
}
log_format tf_metadata 'TFDBG GATEWAY request_id=$request_id status=$status bytes=$body_bytes_sent request_time=$request_time upstream_status=$upstream_status upstream_time=$upstream_response_time trace=$tf_response_trace backend=$tf_backend upstream_addr=$upstream_addr connect_time=$upstream_connect_time header_time=$upstream_header_time';
server {
  access_log /dev/stdout tf_metadata;
  error_log /dev/stderr crit;
  listen 8080;
  http2 on;
  server_name _;
  # Kubernetes Service ClusterIPs are stable; cache longer to tolerate brief DNS packet loss.
  resolver __DNS__ valid=60s ipv6=off;
  resolver_timeout 5s;
  client_max_body_size 80m;
  absolute_redirect off;
  server_name_in_redirect off;
  port_in_redirect off;
  # Normalize API trailing slashes internally, not the signed S3 path.
  rewrite ^(/api/.+)/+$ $1 last;
  location = /health/gateway { default_type text/plain; return 200 'ok'; }
`;
 const effectiveRoutes=nodeEnergy?[
  ['^/api/(?:leaderboard|quotas)(?:/|$)','solutions-api-energy'],
  ['^/api/me/quotas(?:/|$)','solutions-api-energy'],
  ['^/api/image-assignments(?:/|$)','tasks-api-energy',{body:'16m'}],
  ['^/api/compiler/sessions/[^/]+/socket$','execution-api-energy',{socket:true,timeout:'300s'}],
  ['^/api/compiler(?:/|$)','execution-api-energy'],
  ...routes.filter(([pattern])=>pattern!=='^/api/compiler/sessions/[^/]+/socket$').map(([pattern,service,opts])=>[pattern,
   pattern==='^/api/(?:code-solutions|image-solutions|sql-solutions)(?:/|$)'?'solutions-api-energy':service,opts])
 ]:routes;
 const config=effectiveRoutes.map(([pattern,service,opts])=>!minecraftEnabled&&service==='minecraft-api'
  ?`  location ~* ${pattern} { return 503; }`
  :service?proxyLocation(`~* ${pattern}`,service,8080,opts)
  :`  location ~* ${pattern} { return 404; }`).join('\n');
 // The four currently implemented SignalR hubs belong to distinct APIs.
 const hubs=[['course-map','education-api'],['support','support-api'],['minecraft-chat','minecraft-api'],['assignment-analytics','tasks-api']]
  .map(([hub,service])=>!minecraftEnabled&&service==='minecraft-api'
   ?`  location ~* ^/hubs/${hub}(?:/|$) { return 503; }`
   :proxyLocation(`~* ^/hubs/${hub}(?:/|$)`,service,8080,{socket:true,timeout:'3600s'})).join('\n');
 const bucket=proxyLocation(`^~ /${STORAGE_BUCKET}/`,'seaweedfs',8333,{unbufferedRequest:true,timeout:'300s'});
 const front=proxyLocation('/','front',80);
 const fallback=`  location /api/ { return 404; }
  location /hubs/ { return 404; }
`;
 return [base,config,hubs,bucket,fallback,front,'}\n'].join('\n');
}

// Only observability may talk to the API server, and only at the exact
// verified service/endpoint addresses supplied by the explicit cluster configuration.
export function kubernetesTelemetryResources(apiAccess=null){
 const account='taskforge-lab-observability';
 const rbac='rbac.authorization.k8s.io/v1';
 const subject={kind:'ServiceAccount',name:account,namespace:LOCAL_NAMESPACE};
 const resources=[{apiVersion:'v1',kind:'ServiceAccount',metadata:{name:account,namespace:LOCAL_NAMESPACE},automountServiceAccountToken:false}];
 const nodeRole='taskforge-k3s-lab-observability-nodes';
 resources.push({apiVersion:rbac,kind:'ClusterRole',metadata:{name:nodeRole},rules:[
  {apiGroups:[''],resources:['nodes'],verbs:['get','list']},
  // Kubelet resource summaries are read through the API server's node proxy.
  // Keep this to GET on the proxy subresource; no node mutation or exec access.
  {apiGroups:[''],resources:['nodes/proxy'],verbs:['get']}
 ]},
  {apiVersion:rbac,kind:'ClusterRoleBinding',metadata:{name:nodeRole},roleRef:{apiGroup:'rbac.authorization.k8s.io',kind:'ClusterRole',name:nodeRole},subjects:[subject]});
 const podRole='taskforge-k3s-lab-observability-pods';
 resources.push({apiVersion:rbac,kind:'ClusterRole',metadata:{name:podRole},rules:[
  // The cluster page lists containers on every K3s node, including system Pods.
  // This grants only Pod metadata reads and bounded log reads; no exec, secrets or writes.
  {apiGroups:[''],resources:['pods'],verbs:['get','list']},
  {apiGroups:[''],resources:['pods/log'],verbs:['get']}
 ]},
  {apiVersion:rbac,kind:'ClusterRoleBinding',metadata:{name:podRole},roleRef:{apiGroup:'rbac.authorization.k8s.io',kind:'ClusterRole',name:podRole},subjects:[subject]});
 for(const namespace of [LOCAL_NAMESPACE,'taskforge-k3s-lab-db']){
  const name=`${namespace}-observability-read`;
  resources.push({apiVersion:rbac,kind:'Role',metadata:{name,namespace},rules:[
   {apiGroups:[''],resources:['events'],verbs:['get','list']},
   {apiGroups:[''],resources:['persistentvolumeclaims'],verbs:['get','list']},
   {apiGroups:['apps'],resources:['deployments','statefulsets','daemonsets'],verbs:['get','list']}
  ]},{apiVersion:rbac,kind:'RoleBinding',metadata:{name,namespace},roleRef:{apiGroup:'rbac.authorization.k8s.io',kind:'Role',name},subjects:[subject]});
 }
 if(apiAccess!==null){
  if(!Array.isArray(apiAccess)||apiAccess.length<1)throw new Error('Invalid local API access inventory');
  const rules=apiAccess.map(({ip,port})=>{
   const version=isIP(ip);if(!version||!Number.isInteger(port)||port<1||port>65535||ip==='0.0.0.0'||ip==='::')throw new Error('Invalid exact local API address');
   return {to:[{ipBlock:{cidr:`${ip}/${version===4?32:128}`}}],ports:[{protocol:'TCP',port}]};
  });
  resources.push({apiVersion:'networking.k8s.io/v1',kind:'NetworkPolicy',metadata:{name:'observability-local-kube-api',namespace:LOCAL_NAMESPACE},
   spec:{podSelector:{matchLabels:{app:'observability-api'}},policyTypes:['Egress'],egress:rules}});
 }
 return resources;
}

function nodeExporterDaemonSet(){
 return {apiVersion:'apps/v1',kind:'DaemonSet',metadata:{name:'node-exporter',namespace:LOCAL_NAMESPACE},
  spec:{selector:{matchLabels:{app:'node-exporter'}},updateStrategy:{type:'RollingUpdate',rollingUpdate:{maxUnavailable:1}},
   template:{metadata:{labels:{app:'node-exporter','taskforge.io/node-control':'true'}},spec:{
    nodeSelector:null,affinity:{nodeAffinity:{requiredDuringSchedulingIgnoredDuringExecution:{nodeSelectorTerms:[{
     matchExpressions:[{key:'node-role.kubernetes.io/etcd',operator:'Exists'}]}]}}},
    automountServiceAccountToken:false,serviceAccountName:'taskforge-node-agent',terminationGracePeriodSeconds:10,
    tolerations:[{key:'node-role.kubernetes.io/control-plane',operator:'Exists',effect:'NoSchedule'},{key:'node-role.kubernetes.io/master',operator:'Exists',effect:'NoSchedule'}],
    securityContext:{runAsNonRoot:true,runAsUser:65534,runAsGroup:65534,fsGroup:65534,seccompProfile:{type:'RuntimeDefault'}},
    initContainers:[{name:'prepare-etcd-credentials',image:execImage('node-agent'),imagePullPolicy:'IfNotPresent',args:['etcd-stage'],
     securityContext:{runAsNonRoot:false,runAsUser:0,runAsGroup:65534,allowPrivilegeEscalation:false,readOnlyRootFilesystem:true,capabilities:{drop:['ALL']},seccompProfile:{type:'RuntimeDefault'}},
     resources:{requests:{cpu:'10m',memory:'32Mi'},limits:{cpu:'200m',memory:'128Mi'}},
     volumeMounts:[{name:'etcd-ca',mountPath:'/run/taskforge-etcd-source/server-ca.crt',readOnly:true},
      {name:'etcd-client-cert',mountPath:'/run/taskforge-etcd-source/client.crt',readOnly:true},
      {name:'etcd-client-key',mountPath:'/run/taskforge-etcd-source/client.key',readOnly:true},
      {name:'etcd-credentials',mountPath:'/run/taskforge-etcd'}]}],
    containers:[{name:'node-exporter',image:execImage('node-agent'),imagePullPolicy:'IfNotPresent',args:['host-metrics'],ports:[{name:'metrics',containerPort:9100,protocol:'TCP'}],
     env:[{name:'TASKFORGE_NODE_IP',valueFrom:{fieldRef:{fieldPath:'status.hostIP'}}},
      {name:'TASKFORGE_ETCD_ENDPOINT',value:'https://$(TASKFORGE_NODE_IP):2379'},
      {name:'TASKFORGE_ETCD_CA',value:'/run/taskforge-etcd/server-ca.crt'},
      {name:'TASKFORGE_ETCD_CERT',value:'/run/taskforge-etcd/client.crt'},
      {name:'TASKFORGE_ETCD_KEY',value:'/run/taskforge-etcd/client.key'},
      {name:'TASKFORGE_ETCD_CONTROL_TOKEN_FILE',value:'/run/taskforge-node-control/token'},
      {name:'TASKFORGE_CONTROL_NAMESPACE',valueFrom:{fieldRef:{fieldPath:'metadata.namespace'}}}],
     readinessProbe:{tcpSocket:{port:'metrics'},periodSeconds:15,timeoutSeconds:4,failureThreshold:2},
     livenessProbe:{tcpSocket:{port:'metrics'},periodSeconds:30,timeoutSeconds:5,failureThreshold:3},
     resources:{requests:{cpu:'10m',memory:'32Mi'},limits:{cpu:'200m',memory:'128Mi'}},
     securityContext:{runAsNonRoot:true,runAsUser:65534,runAsGroup:65534,allowPrivilegeEscalation:false,readOnlyRootFilesystem:true,
      capabilities:{drop:['ALL']},seccompProfile:{type:'RuntimeDefault'}},
     volumeMounts:[{name:'host-proc',mountPath:'/host/proc',readOnly:true},{name:'host-sys',mountPath:'/host/sys',readOnly:true},
      {name:'host-root',mountPath:'/host/root',readOnly:true,recursiveReadOnly:'Enabled',mountPropagation:'None'},{name:'etcd-credentials',mountPath:'/run/taskforge-etcd',readOnly:true},{name:'node-control-token',mountPath:'/run/taskforge-node-control',readOnly:true},
      {name:'node-kube-api',mountPath:'/var/run/secrets/taskforge-kube-api',readOnly:true}]}],
    volumes:[{name:'host-proc',hostPath:{path:'/proc',type:'Directory'}},{name:'host-sys',hostPath:{path:'/sys',type:'Directory'}},{name:'host-root',hostPath:{path:'/',type:'Directory'}},
     {name:'etcd-ca',hostPath:{path:'/var/lib/rancher/k3s/server/tls/etcd/server-ca.crt',type:'File'}},
     {name:'etcd-client-cert',hostPath:{path:'/var/lib/rancher/k3s/server/tls/etcd/client.crt',type:'File'}},
     {name:'etcd-client-key',hostPath:{path:'/var/lib/rancher/k3s/server/tls/etcd/client.key',type:'File'}},
     {name:'etcd-credentials',emptyDir:{medium:'Memory',sizeLimit:'1Mi'}},
     {name:'node-control-token',secret:{secretName:'taskforge-host-node-metrics',optional:true,defaultMode:288,items:[{key:'token',path:'token'}]}},
     {name:'node-kube-api',projected:{sources:[{serviceAccountToken:{path:'token',expirationSeconds:3600}},
      {configMap:{name:'kube-root-ca.crt',items:[{key:'ca.crt',path:'ca.crt'}]}}]}}]}}}};
}

// The release selection applies to every pod using a TaskForge image, including
// migration Jobs and the signing-key/Mono init containers. Infra stays unchanged.
function applicationContainers(files){
 return [...files.jobs,...files.apps,...files.web].filter(x=>['Job','Deployment','DaemonSet'].includes(x.kind))
  .flatMap(x=>[...x.spec.template.spec.containers,...(x.spec.template.spec.initContainers||[])])
  .filter(c=>c.image.startsWith(`${LOCAL_IMAGE_PREFIX}/`));
}
function localImageName(image){
 const suffix=`:${LOCAL_IMAGE_TAG}`;
 const name=image.slice(LOCAL_IMAGE_PREFIX.length+1,-suffix.length);
 if(!image.startsWith(`${LOCAL_IMAGE_PREFIX}/`)||!image.endsWith(suffix)||!/^([a-z0-9-]+)$/.test(name))throw new Error('Unexpected local application image: '+image);
 return name;
}
export function localImageNames(profile){
 return [...new Set(applicationContainers(buildLocalManifests(profile)).map(c=>localImageName(c.image)))].sort();
}
function applyReleaseImages(files,releaseImages){
 const containers=applicationContainers(files);
 const names=[...new Set(containers.map(c=>localImageName(c.image)))].sort();
 if(!releaseImages||Array.isArray(releaseImages)||typeof releaseImages!=='object'||
    JSON.stringify(Object.keys(releaseImages).sort())!==JSON.stringify(names))throw new Error('Published image inventory does not match local profile');
 for(const name of names){
  if(typeof releaseImages[name]!=='string'||!/^([a-f0-9]{40})$/.test(releaseImages[name]))throw new Error('Invalid published image SHA for '+name);
 }
 for(const c of containers){
  const name=localImageName(c.image);
  c.image=`${LOCAL_IMAGE_PREFIX}/${name}:${releaseImages[name]}`;
  c.imagePullPolicy='Never';
 }
}

function rabbitResources(node){
 if(typeof node!=='string'||node.trim()!==node||!/^rabbit@[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$/.test(node))throw new Error('Invalid local RabbitMQ node name');
 const guard=fs.readFileSync(path.resolve(path.dirname(fileURLToPath(import.meta.url)),
  'rabbitmq-volume-guard.sh'),'utf8');
 const d=dep('rabbitmq',RABBIT_IMAGE,5672,{mount:'/var/lib/rabbitmq',memory:'512Mi',
  command:['sh','/etc/taskforge-rabbitmq/volume-guard.sh'],args:['/var/lib/rabbitmq',node,'run','docker-entrypoint.sh','rabbitmq-server'],
  env:[{name:'RABBITMQ_DEFAULT_USER',value:'taskforge'},envSecret('RABBITMQ_DEFAULT_PASS','RABBITMQ_PASSWORD'),
   {name:'RABBITMQ_NODENAME',value:node},{name:'RABBITMQ_USE_LONGNAME',value:'false'},
   {name:'RABBITMQ_MNESIA_BASE',value:'/var/lib/rabbitmq/mnesia'},
   {name:'RABBITMQ_MNESIA_DIR',value:'/var/lib/rabbitmq/mnesia/'+node}]});
 const pod=d.spec.template.spec,c=pod.containers[0];
 // This is a single-node Recreate deployment. Preserve an adopted node's
 // hostname and data path, since renaming quorum queue members loses state.
 pod.hostname=node.split('@')[1];
 pod.terminationGracePeriodSeconds=120;
 pod.volumes.push({name:'startup',configMap:{name:'rabbitmq-startup'}});
 c.volumeMounts.push({name:'startup',mountPath:'/etc/taskforge-rabbitmq',readOnly:true});
 c.startupProbe={exec:{command:['rabbitmq-diagnostics','-q','check_running']},periodSeconds:10,timeoutSeconds:15,failureThreshold:36};
 c.readinessProbe={exec:{command:['sh','-ec','rabbitmq-diagnostics -q check_running && rabbitmq-diagnostics -q check_local_alarms']},periodSeconds:20,timeoutSeconds:20,failureThreshold:3};
 d.spec.template.metadata.annotations={'taskforge.io/rabbitmq-guard-sha256':createHash('sha256').update(guard).digest('hex')};
 return [configMap('rabbitmq-startup',{'volume-guard.sh':guard}),d,
  svc('rabbitmq',5672,5672,[{name:'management',port:15672,targetPort:15672}])];
}

export function energyRedisName(node){
 return 'energy-redis-'+createHash('sha256').update(node).digest('hex').slice(0,16);
}

// Standalone ephemeral Redis with the same memory, security and fail-local policy
// in the reusable runtime template and the unified cluster.
export function energyRedisResources(namespace,node,secretName,passwordKey){
 const label='taskforge.io/energy-redis';
 const meta=name=>({name,namespace});
 const secret=(name,key)=>({name,valueFrom:{secretKeyRef:{name:secretName,key}}});
  const name=energyRedisName(node), labels={app:name,[label]:'true'};
  const selector={app:name};
  const probe={exec:{command:['sh','-ec','test "$(redis-cli ping)" = PONG']},periodSeconds:5,timeoutSeconds:2};
  const pod={automountServiceAccountToken:false,enableServiceLinks:false,
   securityContext:{runAsNonRoot:true,runAsUser:10001,runAsGroup:10001,fsGroup:10001,seccompProfile:{type:'RuntimeDefault'}},
   containers:[{name:'redis',image:'redis:7.4-alpine',ports:[{name:'redis',containerPort:6379}],
    command:['sh','-ec'],args:[`umask 077
printf 'save ""\\nappendonly no\\nmaxmemory 128mb\\nmaxmemory-policy noeviction\\nrequirepass %s\\n' "$REDISCLI_AUTH" > /data/redis.conf
exec redis-server /data/redis.conf`],
    env:[secret('REDISCLI_AUTH',passwordKey)],workingDir:'/data',
    securityContext:{allowPrivilegeEscalation:false,readOnlyRootFilesystem:true,capabilities:{drop:['ALL']}},
    resources:{requests:{cpu:'50m',memory:'64Mi'},limits:{cpu:'1',memory:'256Mi'}},
    readinessProbe:probe,startupProbe:{...probe,failureThreshold:24},
    volumeMounts:[{name:'data',mountPath:'/data'}]}],volumes:[{name:'data',emptyDir:{sizeLimit:'16Mi'}}]};
  return [{apiVersion:'apps/v1',kind:'Deployment',metadata:meta(name),spec:{replicas:1,strategy:{type:'Recreate'},selector:{matchLabels:selector},template:{metadata:{labels},spec:pod}}},
   {apiVersion:'v1',kind:'Service',metadata:meta(name),spec:{type:'ClusterIP',internalTrafficPolicy:'Local',selector,ports:[{name:'redis',port:6379,targetPort:'redis'}]}}];
}

export function isolateEnergyRedis(infra,namespace){
 const label='taskforge.io/energy-redis';
 const meta=name=>({name,namespace});
 // NetworkPolicies are additive. Exclude these pods from the existing broad
 // trusted ingress, otherwise a narrow extra policy would not restrict them.
 const broad=infra.find(o=>o.kind==='NetworkPolicy'&&o.metadata.name==='lab-same-namespace-ingress');
 broad.spec.podSelector={...broad.spec.podSelector,matchExpressions:[...broad.spec.podSelector.matchExpressions,{key:label,operator:'DoesNotExist'}]};
 const broadEgress=infra.find(o=>o.kind==='NetworkPolicy'&&o.metadata.name==='sandbox-no-external-egress');
 broadEgress.spec.podSelector={...broadEgress.spec.podSelector,matchExpressions:[...broadEgress.spec.podSelector.matchExpressions,{key:label,operator:'DoesNotExist'}]};
 infra.push({apiVersion:'networking.k8s.io/v1',kind:'NetworkPolicy',metadata:meta('energy-redis-isolation'),spec:{podSelector:{matchLabels:{[label]:'true'}},policyTypes:['Ingress','Egress'],egress:[],ingress:[{from:[{podSelector:{matchLabels:{app:'solutions-api'},matchExpressions:[{key:'taskforge.io/role',operator:'NotIn',values:['migration']},{key:'taskforge.io/execution-isolated',operator:'DoesNotExist'},{key:'taskforge.io/node-control',operator:'DoesNotExist'}]}}],ports:[{protocol:'TCP',port:6379}]}]}});
}

export function buildLocalManifests(profile='core',apiAccess=null,sqlImages=SQL_IMAGE_DEFAULTS,releaseImages=null,rabbitNode=RABBIT_NODE,includeLabEnergy=true){
 if(sqlImages!==SQL_IMAGE_DEFAULTS){
  for(const name of ['postgres','mysql'])if(!new RegExp(`^(?:docker.io/library/)?${name}@sha256:[a-f0-9]{64}$`).test(sqlImages?.[name]||''))throw new Error('Invalid pinned student SQL image');
 }
 if(!['core','all-api'].includes(profile))throw new Error(`Unknown profile ${profile}`);
 const services=profile==='core'?DATABASE_SERVICES.filter(s=>CORE_NAMES.includes(s.name)):DATABASE_SERVICES;
 const opts={namespace:LOCAL_NAMESPACE,replicas:1,release:LOCAL_RELEASE,imagePrefix:LOCAL_IMAGE_PREFIX,imageTag:LOCAL_IMAGE_TAG,imagePullSecret:''};
 const all=render(opts);
 const jobs=all.jobs.filter(j=>services.some(s=>j.metadata.name===`migrate-${s.name}-${LOCAL_RELEASE}`));
 const apps=all.apps.filter(x=>services.some(s=>x.metadata.name===s.name)||x.metadata.name==='rating-worker');
 for(const obj of [...jobs,...apps]){
  if(['Job','Deployment'].includes(obj.kind))obj.spec.template.spec.automountServiceAccountToken=false;
  if(obj.kind==='Job')obj.spec.template.spec.containers[0].imagePullPolicy='Never';
  // Minecraft still has legacy payload logging. Do not enable it.
  if((obj.kind==='Deployment'&&obj.metadata.name==='minecraft-api')||(obj.kind==='Job'&&obj.metadata.name===`migrate-minecraft-api-${LOCAL_RELEASE}`))
   obj.spec.template.spec.containers[0].env.push({name:'TASKFORGE_DEBUG_LOGS',value:'0'});
  if(obj.kind==='Deployment'){
    const c=obj.spec.template.spec.containers[0];c.imagePullPolicy='Never';
    c.resources={requests:{cpu:'50m',memory:'128Mi'},limits:{memory:'768Mi'}};
  }
 }
 const observability=apps.find(x=>x.kind==='Deployment'&&x.metadata.name==='observability-api');
 if(observability){
  const pod=observability.spec.template.spec;
  pod.serviceAccountName='taskforge-lab-observability';
  // Explicit projected token only in this container; keep auto-mount disabled
  // for every workload, including migration Jobs and untrusted execution.
  pod.volumes=[...(pod.volumes||[]),{name:'kube-api-access',projected:{sources:[
   {serviceAccountToken:{path:'token',expirationSeconds:3600}},
   {configMap:{name:'kube-root-ca.crt',items:[{key:'ca.crt',path:'ca.crt'}]}}
  ]}},{name:'host-node-metrics-token',secret:{secretName:'taskforge-host-node-metrics',optional:true,items:[{key:'token',path:'token'}]}}];
  pod.containers[0].volumeMounts=[...(pod.containers[0].volumeMounts||[]),{name:'kube-api-access',mountPath:'/var/run/secrets/taskforge-kube-api',readOnly:true},{name:'host-node-metrics-token',mountPath:'/var/run/secrets/taskforge-host-node',readOnly:true}];
  pod.containers[0].env.push({name:'KubernetesTelemetry__Enabled',value:'true'},{name:'ClusterControl__Enabled',value:'true'});
 }
 apps.push(nodeExporterDaemonSet());
 const ns={apiVersion:'v1',kind:'Namespace',metadata:{name:LOCAL_NAMESPACE,labels:{'taskforge.io/use':'k3s-isolated-lab'}}};
 const isolation={apiVersion:'networking.k8s.io/v1',kind:'NetworkPolicy',
  metadata:{namespace:LOCAL_NAMESPACE,name:'sandbox-no-external-egress'},
  spec:{podSelector:trusted,policyTypes:['Egress'],egress:[
    {to:[{podSelector:{}}]},
    {to:[{namespaceSelector:{matchLabels:{'kubernetes.io/metadata.name':'taskforge-k3s-lab-db'}}}],ports:[{protocol:'TCP',port:5433}]},
    {to:[{namespaceSelector:{matchLabels:{'kubernetes.io/metadata.name':'kube-system'}}}],ports:[{protocol:'UDP',port:53},{protocol:'TCP',port:53}]}
  ]}
 };
 const nodeExporterPolicy={apiVersion:'networking.k8s.io/v1',kind:'NetworkPolicy',metadata:{namespace:LOCAL_NAMESPACE,name:'node-exporter-isolation'},
  spec:{podSelector:{matchLabels:{app:'node-exporter'}},policyTypes:['Ingress','Egress'],egress:[],
   ingress:[{from:[{podSelector:{matchLabels:{app:'observability-api'}}}],ports:[{protocol:'TCP',port:9100}]}]}};
 // Only S3 is reachable from other pods; mini's filer/master/admin ports are
 // internal implementation details, not an alternative unauthenticated API.
 const storageIngress={apiVersion:'networking.k8s.io/v1',kind:'NetworkPolicy',
  metadata:{namespace:LOCAL_NAMESPACE,name:'seaweedfs-s3-only'},
  spec:{podSelector:{matchLabels:{app:'seaweedfs'}},policyTypes:['Ingress'],
        ingress:[{from:[{podSelector:trusted}],ports:[{protocol:'TCP',port:8333}]}]}
 };
 const appIngress={apiVersion:'networking.k8s.io/v1',kind:'NetworkPolicy',
  metadata:{namespace:LOCAL_NAMESPACE,name:'lab-same-namespace-ingress'},
  spec:{podSelector:{matchExpressions:[{key:'app',operator:'NotIn',values:['seaweedfs']},...trusted.matchExpressions]},
        policyTypes:['Ingress'],ingress:[{from:[{podSelector:trusted}]}]}
 };
 // NetworkPolicies are additive. Exclude isolated workloads from BOTH broad
 // policies, and never grant them DB, DNS or other pod egress.
 const runtimePolicy={apiVersion:'networking.k8s.io/v1',kind:'NetworkPolicy',metadata:{namespace:LOCAL_NAMESPACE,name:'execution-runtime-isolation'},spec:{podSelector:isolated,policyTypes:['Ingress','Egress'],egress:[],ingress:[
  {from:[{podSelector:executionCallers}],ports:[{protocol:'TCP',port:8080}]},
  {from:[{podSelector:{matchLabels:{app:'execution-api'},matchExpressions:trusted.matchExpressions}}],ports:[{protocol:'TCP',port:9090}]}
 ]}};
 const sqlSelector={matchLabels:{[RESTRICTED]:'sql',app:'sql-worker'}};
 const sqlApiSelector={matchExpressions:[{key:'app',operator:'In',values:['tasks-api','execution-api']},...trusted.matchExpressions]};
 const sqlRabbitSelector={matchLabels:{app:'rabbitmq'},matchExpressions:trusted.matchExpressions};
 const pgSelector={matchLabels:{app:'sql-postgres',[RESTRICTED]:'sql-engine'}};
 const mySelector={matchLabels:{app:'sql-mysql',[RESTRICTED]:'sql-engine'}};
 const providerPolicy={apiVersion:'networking.k8s.io/v1',kind:'NetworkPolicy',metadata:{namespace:LOCAL_NAMESPACE,name:'sql-provider-isolation'},spec:{podSelector:{matchLabels:{[RESTRICTED]:'sql-engine'}},policyTypes:['Ingress','Egress'],egress:[],ingress:[{from:[{podSelector:sqlSelector}],ports:[{protocol:'TCP',port:5432},{protocol:'TCP',port:3306}]}]}};
 const sqlPolicy={apiVersion:'networking.k8s.io/v1',kind:'NetworkPolicy',metadata:{namespace:LOCAL_NAMESPACE,name:'sqlite-worker-isolation'},spec:{podSelector:sqlSelector,policyTypes:['Ingress','Egress'],ingress:[],egress:[{to:[{podSelector:sqlApiSelector}],ports:[{protocol:'TCP',port:8080}]},{to:[{podSelector:sqlRabbitSelector}],ports:[{protocol:'TCP',port:5672}]},{to:[{podSelector:pgSelector}],ports:[{protocol:'TCP',port:5432}]},{to:[{podSelector:mySelector}],ports:[{protocol:'TCP',port:3306}]},isolation.spec.egress[2]]}};
 const sqlApiIngress={apiVersion:'networking.k8s.io/v1',kind:'NetworkPolicy',metadata:{namespace:LOCAL_NAMESPACE,name:'sqlite-worker-api-ingress'},spec:{podSelector:sqlApiSelector,policyTypes:['Ingress'],ingress:[{from:[{podSelector:sqlSelector}],ports:[{protocol:'TCP',port:8080}]}]}};
 const sqlRabbitIngress={apiVersion:'networking.k8s.io/v1',kind:'NetworkPolicy',metadata:{namespace:LOCAL_NAMESPACE,name:'sqlite-worker-rabbit-ingress'},spec:{podSelector:sqlRabbitSelector,policyTypes:['Ingress'],ingress:[{from:[{podSelector:sqlSelector}],ports:[{protocol:'TCP',port:5672}]}]}};
 const nodeAgentRBAC=[
  {apiVersion:'v1',kind:'ServiceAccount',metadata:{name:'taskforge-node-agent',namespace:LOCAL_NAMESPACE},automountServiceAccountToken:false},
  {apiVersion:'rbac.authorization.k8s.io/v1',kind:'Role',metadata:{name:'taskforge-node-agent-etcd',namespace:LOCAL_NAMESPACE},
   rules:[{apiGroups:['coordination.k8s.io'],resources:['leases'],resourceNames:['taskforge-etcd-operation'],verbs:['get','patch']},
    {apiGroups:['networking.k8s.io'],resources:['networkpolicies'],resourceNames:['node-exporter-isolation'],verbs:['get','patch']}]},
  {apiVersion:'rbac.authorization.k8s.io/v1',kind:'RoleBinding',metadata:{name:'taskforge-node-agent-etcd',namespace:LOCAL_NAMESPACE},
   roleRef:{apiGroup:'rbac.authorization.k8s.io',kind:'Role',name:'taskforge-node-agent-etcd'},
   subjects:[{kind:'ServiceAccount',name:'taskforge-node-agent',namespace:LOCAL_NAMESPACE}]},
  {apiVersion:'coordination.k8s.io/v1',kind:'Lease',metadata:{name:'taskforge-etcd-operation',namespace:LOCAL_NAMESPACE}},
  {apiVersion:'rbac.authorization.k8s.io/v1',kind:'ClusterRole',metadata:{name:'taskforge-node-agent-nodes'},
   rules:[{apiGroups:[''],resources:['nodes'],verbs:['get','list']}]},
  {apiVersion:'rbac.authorization.k8s.io/v1',kind:'ClusterRoleBinding',metadata:{name:'taskforge-node-agent-nodes'},
   roleRef:{apiGroup:'rbac.authorization.k8s.io',kind:'ClusterRole',name:'taskforge-node-agent-nodes'},
   subjects:[{kind:'ServiceAccount',name:'taskforge-node-agent',namespace:LOCAL_NAMESPACE}]}
 ];
 const infra=[ns,isolation,nodeExporterPolicy,...nodeAgentRBAC,storageIngress,appIngress,runtimePolicy,sqlPolicy,sqlApiIngress,sqlRabbitIngress,providerPolicy,configMap('taskforge-app-config',{...configEnv,CodeAnalyzer__Enabled:String(profile==='all-api'),AdminDirectory__MinecraftEnabled:String(profile==='all-api')}),
  ...(observability?kubernetesTelemetryResources(apiAccess):[]),
  pvc('redis','2Gi'),pvc('rabbitmq','2Gi'),pvc('seaweedfs','5Gi'),
  dep('redis','redis:7.4-alpine',6379,{mount:'/data',memory:'256Mi',command:['sh','-ec'],args:['exec redis-server --appendonly yes --appendfsync always --requirepass "$REDIS_PASSWORD"'],env:[envSecret('REDIS_PASSWORD','REDIS_PASSWORD')]}),
  svc('redis',6379),
  ...rabbitResources(rabbitNode),
  dep('seaweedfs',STORAGE_IMAGE,8333,{mount:'/data',memory:'1Gi',
    // Use the official image entrypoint; mini bootstraps the authenticated S3 bucket.
    args:['mini','-dir=/data','-ip.bind=0.0.0.0','-admin.allowInsecureBind=false','-webdav.allowInsecureBind=false'],
    env:[envSecret('AWS_ACCESS_KEY_ID','S3_ACCESS_KEY','taskforge-s3-secrets'),envSecret('AWS_SECRET_ACCESS_KEY','S3_SECRET_KEY','taskforge-s3-secrets'),envSecret('WEED_ADMIN_PASSWORD','S3_ADMIN_PASSWORD','taskforge-s3-secrets'),{name:'S3_BUCKET',value:STORAGE_BUCKET}],tcpReady:true}),
  svc('seaweedfs',8333),
 ];
 // The reusable single-node template uses its own ephemeral Redis
 // instance too, and never enables the retired SQL quota backend.
 if(includeLabEnergy){
  const node='single-node-lab';
  infra.push(...energyRedisResources(LOCAL_NAMESPACE,node,'taskforge-app-secrets','REDIS_PASSWORD'));
  isolateEnergyRedis(infra,LOCAL_NAMESPACE);
  const solutions=apps.find(x=>x.kind==='Deployment'&&x.metadata.name==='solutions-api').spec.template.spec.containers[0];
  solutions.env.push({name:'Quotas__Top__Storage',value:'NodeRedis'},
   {name:'Quotas__Tasks__Storage',value:'NodeRedis'},
   {name:'EnergyRedis__Node',value:node},envSecret('EnergyRedis__Password','REDIS_PASSWORD'));
 }
 if(profile==='all-api'){
  // SQL sandbox engines are per-node compute workloads next to sql-worker,
  // not singleton infra pinned to storageNode: the chatty sandbox protocol
  // (materialization, execution, schema inspection) stays on the same node.
  apps.push(...sqlProvider('postgres',sqlImages.postgres),...sqlProvider('mysql',sqlImages.mysql));
  apps.push(...supportBotWorkload());
  apps.push(...isolatedRuntime('code-analyzer',{uid:1000,analyzer:true}),
   ...LANGUAGE_RUNNERS.flatMap(name=>isolatedRuntime(name,{signed:true,interactive:name!=='javascript-runner',memory:name==='pascal-runner'?'1536Mi':'1Gi'})),
   ...isolatedRuntime('image-analyzer',{memory:'4Gi',ready:'/health'}),executionWorker(),sqlWorker());
  const api=apps.find(x=>x.kind==='Deployment'&&x.metadata.name==='execution-api').spec.template.spec.containers[0];
  api.env.push({name:'RabbitMq__ManagementUrl',value:'http://rabbitmq:15672'},
   {name:'InteractiveSessions__PoolServiceSuffix',value:'-pool'});
  for(const d of apps.filter(x=>x.kind==='Deployment'&&EXECUTION_IMAGES.includes(x.metadata.name)))d.metadata.labels={...(d.metadata.labels||{}),'taskforge.io/local-runtime':'true'};
 }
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
 const files={profile,infra,jobs,apps,web,dbNames:services.map(s=>s.database)};
 if(releaseImages!==null)applyReleaseImages(files,releaseImages);
 return files;
}

export function writeLocalFiles(dir,profile='core',apiAccess=null,sqlImages=SQL_IMAGE_DEFAULTS,releaseImages=null,rabbitNode=RABBIT_NODE){
 const files=buildLocalManifests(profile,apiAccess,sqlImages,releaseImages,rabbitNode);
 if(fs.existsSync(dir)&&fs.readdirSync(dir).length)throw new Error('Refusing to overwrite nonempty output directory: '+dir);
 fs.mkdirSync(dir,{recursive:true});
 for(const [name,value] of Object.entries({'01-infra.json.yaml':files.infra,'02-migrations.json.yaml':files.jobs,'03-apis.json.yaml':files.apps,'04-web.json.yaml':files.web}))
  fs.writeFileSync(path.join(dir,name),toYaml(value));
 fs.writeFileSync(path.join(dir,'inventory.json'),JSON.stringify({profile,databases:files.dbNames,thirdPartyImages:[...new Set([...files.infra,...files.apps,...files.web].filter(x=>['Deployment','DaemonSet'].includes(x.kind)).flatMap(x=>x.spec.template.spec.containers).filter(c=>c.imagePullPolicy!=='Never').map(c=>c.image).concat(STORAGE_PROBE_IMAGE))],images:[...new Set(applicationContainers(files).map(c=>c.image))]},null,2)+'\n');
 return files;
}
if(process.argv[1]&&path.resolve(process.argv[1])===fileURLToPath(import.meta.url)){
 try{
  const args=process.argv.slice(2);if(![2,3].includes(args.length)||!['core','all-api'].includes(args[0])||(args.length===3&&args[0]!=='all-api'))throw new Error('Usage: node generate.mjs core|all-api OUTPUT_EMPTY_DIR [VERIFIED_LOCAL_API_JSON]');
  const sqlImages=process.env.TASKFORGE_SQL_IMAGES?JSON.parse(process.env.TASKFORGE_SQL_IMAGES):SQL_IMAGE_DEFAULTS;
  const releaseImages=process.env.TASKFORGE_LOCAL_RELEASE_IMAGES?JSON.parse(process.env.TASKFORGE_LOCAL_RELEASE_IMAGES):null;
  const rabbitNode=process.env.TASKFORGE_RABBITMQ_NODENAME||RABBIT_NODE;
  const f=writeLocalFiles(path.resolve(args[1]),args[0],args[2]?JSON.parse(args[2]):null,sqlImages,releaseImages,rabbitNode);
  console.log(`LOCAL K3S: ${f.profile}; ${f.jobs.length} DB migration Jobs, ${f.apps.filter(x=>x.kind==='Deployment').length} application/worker/runtime Deployments, real front + gateway, Redis/RabbitMQ/SeaweedFS.`);
 }catch(e){console.error('ERROR:',e.message);process.exitCode=2;}
}
