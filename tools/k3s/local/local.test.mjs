import test from 'node:test';
import { createHash } from 'node:crypto';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import {fileURLToPath} from 'node:url';
import path from 'node:path';
import {render, DATABASE_SERVICES, BACKGROUND_DB_CONSUMERS, EXTRA_DATABASES} from '../manifest.mjs';
import {CORE_NAMES,OPTIONAL_NAMES,energyRedisName,buildLocalManifests,localImageNames,gatewayConfig,writeLocalFiles,LOCAL_IMAGE_PREFIX,LOCAL_IMAGE_TAG,GATEWAY_IMAGE,GATEWAY_VERSION} from './generate.mjs';

const root=path.dirname(fileURLToPath(import.meta.url));
const patchLab=path.resolve(root,'../../../payload/infrastructure/k8s/taskforge-yugabyte/local');
const installedLab=path.resolve(root,'../../../infrastructure/k8s/taskforge-yugabyte/local');
const lab=fs.existsSync(patchLab)?patchLab:installedLab;

test('One-node Helm values use RF1 and persistent local-path disks; never pretend RF3',()=>{
 const values=fs.readFileSync(path.join(lab,'helm-values-single.yaml'),'utf8');
 assert.match(values,/replicas:\s*\n\s*master: 1\s*\n\s*tserver: 1/);
 assert.match(values,/enableLoadBalancer: false/);
 assert.match(values,/ephemeral: false/);
 assert.match(values,/storageClass: local-path/);
 assert.doesNotMatch(values,/taskforge.io\/db-node:.*true/);
 const install=fs.readFileSync(path.join(lab,'install-db.sh'),'utf8');
 assert.match(install,/len\(items\)!=1/);
 assert.match(install,/local-development-only/);
});

test('Core deploys five DB-owning APIs plus rating worker, front, gateway and local stores',()=>{
 const m=buildLocalManifests('core');
 assert.equal(CORE_NAMES.length,5);
 assert.equal(OPTIONAL_NAMES.length,6);
 assert.equal(m.jobs.length,5);
 assert.equal(m.apps.filter(x=>x.kind==='Deployment').length,6);
 assert.equal(m.apps.filter(x=>x.metadata.name==='rating-worker'&&x.kind==='Deployment').length,1);
 assert.ok(!m.apps.some(x=>x.metadata.name==='rating-worker'&&x.kind==='Service'), 'Worker must not expose an HTTP service');
 assert.deepEqual(new Set(m.dbNames),new Set(CORE_NAMES.map(s=>`taskforge_${s.replace('-api','')}`)));
 assert.equal(m.web.filter(x=>x.kind==='Deployment').length,2);
 assert.deepEqual(new Set(m.infra.filter(x=>x.kind==='Deployment').map(x=>x.metadata.name)),new Set(['redis','rabbitmq','seaweedfs',energyRedisName('rf1-lab')]));
 assert.equal(m.infra.filter(x=>x.kind==='PersistentVolumeClaim').length,3);
 assert.equal(m.infra.filter(x=>x.kind==='Namespace').length,1);
 assert.equal(m.infra.filter(x=>x.kind==='NetworkPolicy').length,9);
 assert.ok(m.infra.some(x=>x.kind==='ConfigMap'&&x.metadata.name==='taskforge-app-config'));
 for(const obj of m.apps.filter(x=>x.kind==='Deployment')){
  assert.equal(obj.spec.replicas,1);
  assert.equal(obj.spec.template.spec.containers[0].imagePullPolicy,'Never');
  if(obj.metadata.name.endsWith('-api')){
   const c=obj.spec.template.spec.containers[0];
   assert.equal(c.readinessProbe.httpGet.path,'/health/ready');
   assert.equal(c.readinessProbe.periodSeconds,15);
   assert.equal(c.readinessProbe.failureThreshold,2);
   assert.equal(c.startupProbe.periodSeconds,5);
   assert.equal(c.startupProbe.httpGet.path,'/health/live');
  }
 }
 assert.deepEqual(m.web.find(x=>x.metadata.name==='front').spec.template.spec.containers[0].image,`${LOCAL_IMAGE_PREFIX}/front:${LOCAL_IMAGE_TAG}`);
});

test('RF1 energy has its own ephemeral Redis and no database fallback',()=>{
 for(const profile of ['core','all-api']){
  const m=buildLocalManifests(profile), name=energyRedisName('rf1-lab');
  const redis=m.infra.find(x=>x.kind==='Deployment'&&x.metadata.name===name);
  assert.equal(redis.spec.replicas,1);
  assert.ok(redis.spec.template.spec.volumes.every(x=>x.emptyDir));
  assert.equal(m.infra.find(x=>x.kind==='Service'&&x.metadata.name===name).spec.internalTrafficPolicy,'Local');
  const env=m.apps.find(x=>x.kind==='Deployment'&&x.metadata.name==='solutions-api').spec.template.spec.containers[0].env;
  assert.ok(env.some(x=>x.name==='Quotas__Top__Storage'&&x.value==='NodeRedis'));
  assert.ok(env.some(x=>x.name==='Quotas__Tasks__Storage'&&x.value==='NodeRedis'));
  assert.ok(env.some(x=>x.name==='EnergyRedis__Node'&&x.value==='rf1-lab'));
  assert.ok(env.some(x=>x.name==='EnergyRedis__Password'&&x.valueFrom.secretKeyRef.key==='REDIS_PASSWORD'));
  assert.ok(m.infra.some(x=>x.kind==='NetworkPolicy'&&x.metadata.name==='energy-redis-isolation'));
 }
});

test('No stale CT/LLM worker, real Yugabyte mandatory, no external port exposed',()=>{
 for(const profile of ['core','all-api']){
  const m=buildLocalManifests(profile);
  const appConfig=m.infra.find(x=>x.kind==='ConfigMap'&&x.metadata.name==='taskforge-app-config').data;
  assert.equal(appConfig.Database__RequireYugabyte,'true');
  assert.ok(m.jobs.every(x=>x.spec.template.spec.containers[0].envFrom.some(v=>v.configMapRef?.name==='taskforge-app-config')));
  const all=[...m.infra,...m.jobs,...m.apps,...m.web];
  assert.ok(!all.some(x=>/(quiz-api|web-ct|front-ct|ai-worker|content-api|telegram-quiz-bot)/.test(x.metadata.name)));
  assert.ok(!all.some(x=>x.kind==='Service'&&['NodePort','LoadBalancer'].includes(x.spec.type)));
  assert.ok(!JSON.stringify(all).includes('Password=real-password'));
 }
});

test('RabbitMQ pins its quorum identity and persistent path through Pod replacement',()=>{
 for(const node of ['rabbit@taskforge-rabbitmq','rabbit@rabbitmq-59bf4b94cf-existing']){
  const m=buildLocalManifests('core',null,undefined,null,node);
  const d=m.infra.find(x=>x.kind==='Deployment'&&x.metadata.name==='rabbitmq');
  const pod=d.spec.template.spec,c=pod.containers[0];
  const env=Object.fromEntries(c.env.map(item=>[item.name,item.value]));
  assert.equal(d.spec.replicas,1);
  assert.equal(d.spec.strategy.type,'Recreate');
  assert.equal(pod.hostname,node.split('@')[1]);
  assert.equal(env.RABBITMQ_NODENAME,node);
  assert.equal(env.RABBITMQ_MNESIA_DIR,'/var/lib/rabbitmq/mnesia/'+node);
  assert.equal(env.RABBITMQ_USE_LONGNAME,'false');
  assert.equal(pod.volumes.find(x=>x.name==='data').persistentVolumeClaim.claimName,'rabbitmq-data');
  assert.equal(pod.automountServiceAccountToken,false);
  assert.deepEqual(c.startupProbe.exec.command,['rabbitmq-diagnostics','-q','check_running']);
  assert.ok(c.readinessProbe.exec.command.at(-1).includes('check_local_alarms'));
  assert.equal(pod.terminationGracePeriodSeconds,120);
  const guard=m.infra.find(x=>x.kind==='ConfigMap'&&x.metadata.name==='rabbitmq-startup').data['volume-guard.sh'];
  assert.equal(guard,fs.readFileSync(path.join(lab,'rabbitmq-volume-guard.sh'),'utf8'));
  assert.equal(d.spec.template.metadata.annotations['taskforge.io/rabbitmq-guard-sha256'],createHash('sha256').update(guard).digest('hex'));
 }
 for(const invalid of ['rabbit@../other','rabbit@host.example','rabbit@host;command','rabbit@'+ 'x'.repeat(64)])
  assert.throws(()=>buildLocalManifests('core',null,undefined,null,invalid),/Invalid local RabbitMQ node name/);
});

test('Gateway prioritizes assignment/solution types, routes auth, course, live WS and SPA',()=>{
 const s=gatewayConfig();
 assert.match(s,/resolver __DNS__/);
 assert.doesNotMatch(s,/127\.0\.0\.11/);
 assert.match(s,/tasks-api\.taskforge-k3s-lab\.svc\.cluster\.local/);
 assert.match(s,/solutions-api\.taskforge-k3s-lab\.svc\.cluster\.local/);
 assert.match(s,/identity-api\.taskforge-k3s-lab\.svc\.cluster\.local/);
 assert.match(s,/proxy_set_header Upgrade/);
 assert.ok(s.indexOf('code-assignments')<s.indexOf('location ~* ^/api/(?:courses|groups)'));
 assert.ok(s.indexOf('code-solutions')<s.indexOf('location ~* ^/api/(?:solutions|judge'));
 assert.match(s,/location \/ \{/);
 // Both compatibility routes resolve to the single Solutions feed owner.
 assert.match(s,/location ~\* \^\/api\/admin\/solution-events\$[\s\S]*?solutions-api/);
 assert.match(s,/location ~\* \^\/api\/admin\/task-solution-events\$[\s\S]*?solutions-api/);
 for(const endpoint of ['solution-events','task-solution-events']){
  const block=s.match(new RegExp(`location ~\\* \\^/api/admin/${endpoint}\\$ \\{([^}]*)\\}`));
  assert.ok(block,`missing SSE route: ${endpoint}`);
  assert.match(block[1],/proxy_buffering off;/);
  assert.match(block[1],/proxy_cache off;/);
  assert.match(block[1],/proxy_set_header Connection "";/);
 }
 const download=s.match(/location ~\* \^\/api\/admin\/cluster\/kubernetes\/logs\/download\$ \{([^}]*)\}/);
 assert.ok(download,'Missing Kubernetes archive route');
 assert.match(download[1],/observability-api/);
 assert.match(download[1],/proxy_buffering off;/);
 assert.match(download[1],/proxy_read_timeout 30m;/);
 assert.match(s,/location \^~ \/taskforge-k3s-lab-files\//);
 assert.match(s,/seaweedfs\.taskforge-k3s-lab\.svc\.cluster\.local:8333/);
 assert.match(s,/proxy_set_header Host \$tf_public_host/);
});

test('Local generator is deterministic and refuses overwriting existing output',()=>{
 const dir=fs.mkdtempSync(path.join((process.env.TMPDIR||'/tmp'),'tf-k3s-test-'));
 try{
  writeLocalFiles(dir+'/generated','core');
  const inventory=JSON.parse(fs.readFileSync(dir+'/generated/inventory.json','utf8'));
  assert.ok(inventory.thirdPartyImages.includes(GATEWAY_IMAGE));
  const a=fs.readFileSync(dir+'/generated/03-apis.json.yaml','utf8');
  assert.throws(()=>writeLocalFiles(dir+'/generated','core'),/Refusing to overwrite/);
  writeLocalFiles(dir+'/again','core');
  const b=fs.readFileSync(dir+'/again/03-apis.json.yaml','utf8');
  assert.equal(a,b);
  assert.throws(()=>buildLocalManifests('invalid'),/Unknown profile/);
 }finally{fs.rmSync(dir,{recursive:true,force:true})}
});

test('gateway ConfigMap mounts as read-only directory, not fragile file subPath',()=>{
 const m=buildLocalManifests('core');
 const gateway=m.web.find(x=>x.kind==='Deployment'&&x.metadata.name==='local-gateway');
 const c=gateway.spec.template.spec.containers[0];
 assert.equal(c.image,'docker.io/library/nginx:1.30.8-alpine');
 assert.equal(c.image,GATEWAY_IMAGE);
 assert.ok(c.args.join(' ').includes('nginx version: nginx/'+GATEWAY_VERSION));
 assert.match(c.args.join(' '),/nginx -t;/);
 assert.deepEqual(c.volumeMounts,[{name:'gateway-config',mountPath:'/etc/nginx/taskforge-lab',readOnly:true}]);
 assert.match(c.args.join(' '),/\/etc\/nginx\/taskforge-lab\/site\.conf/);
 const site=m.web.find(x=>x.kind==='ConfigMap'&&x.metadata.name==='local-gateway-config').data['site.conf'];
 assert.match(site,/http2 on;/);
 assert.equal(gateway.spec.template.metadata.annotations['taskforge.io/gateway-config-sha256'],createHash('sha256').update(site).digest('hex'));
});

test('K3s runtime scripts use local-only acknowledgement and no app-level multi-write',()=>{
 for(const name of ['install-db.sh','create-databases.sh','init-secrets.sh','run-local.sh']){
  assert.match(fs.readFileSync(path.join(lab,name),'utf8'),/local-development-only/);
 }
 const s=fs.readFileSync(path.join(lab,'init-secrets.sh'),'utf8');
 assert.match(s,/taskforge-db-connections/);
 assert.match(s,/taskforge-app-secrets/);
 assert.match(s,/--from-file=/);
 assert.doesNotMatch(s,/postgres:5432/);
 assert.match(s,/Port=5433/);
});

test('SeaweedFS uses dedicated volume, scoped credentials, private S3 and independent endpoints',()=>{
 for(const profile of ['core','all-api']){
  const m=buildLocalManifests(profile);
  const all=[...m.infra,...m.jobs,...m.apps,...m.web];
  assert.doesNotMatch(JSON.stringify(all),/minio|taskforge-prod|https?:\/\/(?:[a-z0-9-]+\.)?taskforge\.by/i);
  const store=m.infra.find(x=>x.kind==='Deployment'&&x.metadata.name==='seaweedfs');
  const pod=store.spec.template.spec;
  const c=pod.containers[0];
  assert.equal(c.image,'docker.io/chrislusf/seaweedfs:4.56');
  assert.equal(pod.volumes[0].persistentVolumeClaim.claimName,'seaweedfs-data');
  assert.equal(pod.automountServiceAccountToken,false);
  assert.equal(c.startupProbe.tcpSocket.port,8333);
  assert.equal(c.readinessProbe.tcpSocket.port,8333);
  assert.equal(c.env.find(x=>x.name==='AWS_ACCESS_KEY_ID').valueFrom.secretKeyRef.name,'taskforge-s3-secrets');
  assert.equal(c.env.find(x=>x.name==='AWS_SECRET_ACCESS_KEY').valueFrom.secretKeyRef.key,'S3_SECRET_KEY');
  assert.equal(c.env.find(x=>x.name==='S3_BUCKET').value,'taskforge-k3s-lab-files');
  assert.ok(c.args.includes('-admin.allowInsecureBind=false'));
  assert.ok(c.args.includes('-webdav.allowInsecureBind=false'));
  const svc=m.infra.find(x=>x.kind==='Service'&&x.metadata.name==='seaweedfs');
  assert.deepEqual(svc.spec.ports.map(x=>x.port),[8333]);
  const ingress=m.infra.find(x=>x.metadata.name==='seaweedfs-s3-only');
  assert.deepEqual(ingress.spec.ingress,[{from:[{podSelector:{matchExpressions:[{key:'taskforge.io/execution-isolated',operator:'DoesNotExist'},{key:'taskforge.io/node-control',operator:'DoesNotExist'}]}}],ports:[{protocol:'TCP',port:8333}]}]);
  const config=m.infra.find(x=>x.metadata.name==='taskforge-app-config').data;
  assert.equal(config.S3__Endpoint,'http://seaweedfs:8333');
  assert.equal(config.S3__PublicEndpoint,'http://127.0.0.1:18080');
  assert.ok(!Object.keys(config).some(key=>key.startsWith('ClusterTelemetry__')));
 }
});


test('Retired language project absent from local and distributed service inventories',()=>{
 const expected=['identity-api','education-api','tasks-api','solutions-api','execution-api','ai-api','support-api','minecraft-api','files-api','notifications-api','observability-api'];
 assert.deepEqual(DATABASE_SERVICES.map(x=>x.name),expected);
 assert.deepEqual(BACKGROUND_DB_CONSUMERS.map(x=>x.name),['rating-worker']);
 assert.deepEqual(EXTRA_DATABASES,[]);
 const local=buildLocalManifests('all-api');
 assert.equal(local.jobs.length,11);
 assert.equal(local.apps.filter(x=>x.kind==='Deployment').length,22);
 const remote=render({namespace:'taskforge-v2',release:'test1',imagePrefix:'ghcr.io/pivasya/taskforge-k3s-lab',imageTag:'sha-abc123',replicas:2});
 assert.equal(remote.jobs.length,11);
 assert.equal(remote.apps.filter(x=>x.kind==='Deployment').length,12);
 for(const source of [local,remote]){
  assert.doesNotMatch(JSON.stringify(source),/content-api|telegram-quiz-bot|taskforge_(?:k3s_)?(?:content|telegram_quiz)|Services__ContentApi/);
 }
 assert.match(gatewayConfig(),/test-assignments/);
 assert.match(gatewayConfig(),/math-assignments/);
 assert.match(gatewayConfig(),/support-api/);
});

test('Published-image mode pins every application and migration/init container without changing security or storage',()=>{
 for(const profile of ['core','all-api']){
  const local=buildLocalManifests(profile);
  const names=localImageNames(profile);
  assert.equal(names.length,profile==='core'?7:24);
  const map=Object.fromEntries(names.map((name,i)=>[name,i.toString(16).padStart(40,'0')]));
  const published=buildLocalManifests(profile,null,undefined,map);
  assert.deepEqual(published.infra,local.infra);
  for(const key of ['jobs','apps','web']){
   const expected=structuredClone(local[key]);
   for(const resource of expected.filter(x=>['Job','Deployment','DaemonSet'].includes(x.kind))){
    const pod=resource.spec.template.spec;
    for(const c of [...pod.containers,...(pod.initContainers||[])]){
     if(!c.image.startsWith(LOCAL_IMAGE_PREFIX+'/'))continue;
     const name=c.image.split('/').at(-1).split(':')[0];
     c.image=`${LOCAL_IMAGE_PREFIX}/${name}:${map[name]}`;
     assert.equal(c.imagePullPolicy,'Never');
    }
   }
   assert.deepEqual(published[key],expected);
  }
  assert.throws(()=>buildLocalManifests(profile,null,undefined,{}),/inventory/);
  assert.throws(()=>buildLocalManifests(profile,null,undefined,{...map,extra:'a'.repeat(40)}),/inventory/);
  assert.throws(()=>buildLocalManifests(profile,null,undefined,{...map,front:'cluster-v2'}),/Invalid published image SHA/);
  assert.deepEqual(buildLocalManifests(profile),local,'switching back must not retain GHCR references');
 }
});
