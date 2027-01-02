import test from 'node:test';
import assert from 'node:assert/strict';
import {mkdtempSync,readFileSync,rmSync} from 'node:fs';
import {tmpdir} from 'node:os';
import path from 'node:path';
import {buildClusterManifests,writeClusterFiles,workloadName,energyRedisName,fileStoreName,filePeerName,fileSyncName,fileStoreLabel,fileControlLabel} from '../render.mjs';
import {DATABASE_SERVICES} from '../runtime/manifest.mjs';
import {localImageNames,EXECUTION_IMAGES,LOCAL_IMAGE_PREFIX,kubernetesTelemetryResources} from '../runtime/runtime.mjs';

const images=Object.fromEntries(localImageNames('all-api').map(name=>[name,`${LOCAL_IMAGE_PREFIX}/${name}:${'a'.repeat(40)}`]));
function config(){return {schemaVersion:2,clusterId:'11111111-2222-3333-4444-555555555555',clusterName:'taskforge',namespace:'taskforge-v2',dbNamespace:'taskforge-v2-db',releaseId:'r-test',clusterDomain:'cluster.local',k3sVersion:'v1.37.2+k3s1',
 publicUrl:'https://stage.taskforge.example',minecraftEnabled:true,minecraftServerNode:'node-a',storageNode:'node-a',database:{engine:'pgedge',appName:'taskforge-pg'},apiAccess:[{ip:'10.43.0.1',port:443},{ip:'10.80.0.1',port:6443}],
 sqlImages:{postgres:`postgres@sha256:${'b'.repeat(64)}`,mysql:`mysql@sha256:${'c'.repeat(64)}`},
 nodes:[{name:'node-a',vpnAddress:'10.80.0.1',roles:{fullApi:true,compute:true,database:true}},
 {name:'node-b',roles:{fullApi:true,compute:true,database:true},computeReplicas:{'cpp-runner':4}},
 {name:'node-c',roles:{fullApi:true,compute:true,database:true}}]};}
const all=f=>[...f.infra,...f.jobs,...f.apps,...f.web];
const pod=o=>o.spec?.template?.spec;
const onlyNode=o=>pod(o).affinity.nodeAffinity.requiredDuringSchedulingIgnoredDuringExecution.nodeSelectorTerms[0].matchFields[0].values;

test('all APIs and public site run as a full group on every full-api node',()=>{
 const m=buildClusterManifests(config(),images);
 const api=m.apps.filter(o=>o.kind==='DaemonSet'&&DATABASE_SERVICES.some(s=>s.name===o.metadata.name));
 assert.deepEqual(new Set(api.map(o=>o.metadata.name)),new Set(DATABASE_SERVICES.map(s=>s.name)));
 for(const o of [...api,...m.web.filter(o=>o.kind==='DaemonSet')]){
  assert.deepEqual(pod(o).nodeSelector,{'taskforge.io/member':'true','taskforge.io/full-api':'true','taskforge.io/cluster-id':config().clusterId});
  assert.equal(o.spec.updateStrategy.rollingUpdate.maxSurge,0);
  assert.equal(o.spec.replicas,undefined);
 }
 assert.equal(m.web.filter(o=>o.kind==='DaemonSet').length,2);
 assert.equal(m.jobs.length,11);
 assert.ok(m.jobs.every(o=>o.metadata.name.endsWith('-r-test')));
});
test('host metrics run on every member with read-only mounts and observability-only access',()=>{
 const m=buildClusterManifests(config(),images),exporter=m.apps.find(o=>o.kind==='DaemonSet'&&o.metadata.name==='node-exporter');
 assert.ok(exporter);
 assert.equal(pod(exporter).nodeSelector,null);
 assert.deepEqual(pod(exporter).affinity.nodeAffinity.requiredDuringSchedulingIgnoredDuringExecution.nodeSelectorTerms[0].matchExpressions,[{key:'node-role.kubernetes.io/etcd',operator:'Exists'}]);
 assert.deepEqual(pod(exporter).volumes.filter(v=>v.hostPath).map(v=>[v.hostPath.path,v.hostPath.type]),[['/proc','Directory'],['/sys','Directory'],['/','Directory'],['/var/lib/rancher/k3s/server/tls/etcd/server-ca.crt','File'],['/var/lib/rancher/k3s/server/tls/etcd/client.crt','File'],['/var/lib/rancher/k3s/server/tls/etcd/client.key','File']]);
 assert.ok(pod(exporter).containers[0].volumeMounts.every(v=>v.readOnly));
 assert.equal(pod(exporter).containers[0].securityContext.readOnlyRootFilesystem,true);
 const policy=m.infra.find(o=>o.kind==='NetworkPolicy'&&o.metadata.name==='node-exporter-isolation');
 assert.ok(policy.spec.egress.some(rule=>rule.ports?.some(port=>port.port===443)));
 assert.deepEqual(policy.spec.ingress,[{from:[{podSelector:{matchLabels:{app:'observability-api'}}}],ports:[{protocol:'TCP',port:9100}]}]);
});
test('draining removes effective workloads without rejecting preserved computeReplicas',()=>{
 const c=config();
 c.nodes[1].configuredFullApi=true;
 c.nodes[1].roles.fullApi=false;c.nodes[1].roles.compute=false;
 const m=buildClusterManifests(c,images);
 const disabled=m.apps.find(o=>o.metadata.name==='cpp-runner--node-b');
 assert.ok(disabled);assert.equal(disabled.spec.replicas,0);
 assert.ok(m.apps.some(o=>o.metadata.name==='cpp-runner--node-a'));
 assert.equal(c.nodes[1].computeReplicas['cpp-runner'],4);
 const preparedEnergyRedis=m.infra.find(o=>o.kind==='Deployment'&&o.metadata.name===energyRedisName('node-b'));
 assert.ok(preparedEnergyRedis);
 assert.deepEqual(onlyNode(preparedEnergyRedis),['node-b']);
 assert.equal(pod(preparedEnergyRedis).nodeSelector['taskforge.io/full-api'],'true');
});

test('zero replicas survive rendering on an active compute node without stopping other workers',()=>{
 const c=config();
 c.nodes[1].computeReplicas['execution-worker']=0;
 c.nodes[1].computeReplicas['image-analyzer']=0;
 const {apps}=buildClusterManifests(c,images);
 const replicas=name=>apps.find(o=>o.kind==='Deployment'&&o.metadata.name===name).spec.replicas;
 assert.equal(replicas('execution-worker--node-b'),0);
 assert.equal(replicas('image-analyzer--node-b'),0);
 assert.equal(replicas('cpp-runner--node-b'),4);
 assert.equal(replicas('execution-worker--node-a'),1);
 c.nodes[1].computeReplicas['execution-worker']=-1;
 assert.throws(()=>buildClusterManifests(c,images),/Invalid per-node compute replicas/);
});

test('pgEdge release enables the local primary read policy',()=>{
 const c=config(),m=buildClusterManifests(c,images);
 const env=m.infra.find(o=>o.kind==='ConfigMap'&&o.metadata.name==='taskforge-app-config').data;
 assert.equal(env.Database__RequirePgEdge,'true');
 assert.equal(env.Database__LocalIdentityReadEnabled,'true');
 assert.equal(env.KubernetesTelemetry__DatabaseEngine,'pgedge');
 const roles=m.infra.filter(o=>o.kind==='Role'&&o.metadata.name.endsWith('observability-read'));
 assert.ok(roles.filter(r=>r.metadata.namespace===c.dbNamespace).every(r=>r.rules.some(rule=>rule.apiGroups.includes('postgresql.cnpg.io')&&rule.resources.includes('clusters'))));
 assert.ok(!roles.filter(r=>r.metadata.namespace===c.namespace).some(r=>r.rules.some(rule=>rule.apiGroups.includes('postgresql.cnpg.io'))));
 assert.ok(roles.every(r=>r.rules.some(rule=>rule.resources.includes('persistentvolumeclaims'))));
 assert.throws(()=>buildClusterManifests({...config(),database:{engine:'unknown'}},images),/pgEdge/);
});
test('observability can read kubelet summaries with only GET access to the node proxy',()=>{
 const resources=kubernetesTelemetryResources();
 const role=resources.find(o=>o.kind==='ClusterRole'&&o.metadata.name==='taskforge-k3s-lab-observability-nodes');
 assert.deepEqual(role.rules,[
  {apiGroups:[''],resources:['nodes'],verbs:['get','list']},
  {apiGroups:[''],resources:['nodes/proxy'],verbs:['get']}
 ]);
 assert.ok(role.rules.every(rule=>!rule.verbs.includes('*')&&!rule.resources.includes('*')));
 const binding=resources.find(o=>o.kind==='ClusterRoleBinding'&&o.metadata.name===role.metadata.name);
 assert.deepEqual(binding.subjects,[{kind:'ServiceAccount',name:'taskforge-lab-observability',namespace:'taskforge-k3s-lab'}]);
});
test('node tasks and top energy has one standalone endpoint per full API node and no shared-secret or remote fallback',()=>{
 const c=config();c.nodes[2].roles.fullApi=true;
 const m=buildClusterManifests(c,images);
 const redis=m.infra.filter(o=>o.kind==='Deployment'&&o.metadata.name.startsWith('energy-redis-'));
 assert.equal(redis.length,3);
 for(const n of c.nodes){
  const name=energyRedisName(n.name),d=redis.find(o=>o.metadata.name===name),p=pod(d);
  assert.deepEqual(onlyNode(d),[n.name]);
  assert.equal(d.spec.replicas,1);assert.equal(d.spec.strategy.type,'Recreate');
  assert.equal(p.volumes[0].emptyDir.sizeLimit,'16Mi');
  assert.ok(!p.volumes.some(v=>v.persistentVolumeClaim));
  assert.equal(p.containers[0].env[0].valueFrom.secretKeyRef.name,'taskforge-energy-redis');
  assert.equal(p.containers[0].securityContext.readOnlyRootFilesystem,true);
  const service=m.infra.find(o=>o.kind==='Service'&&o.metadata.name===name);
  assert.equal(service.spec.internalTrafficPolicy,'Local');
  assert.deepEqual(service.spec.selector,{app:name});
  assert.equal(redis.filter(x=>x.spec.template.metadata.labels.app===service.spec.selector.app).length,1);
 }
 const api=m.apps.find(o=>o.kind==='DaemonSet'&&o.metadata.name==='solutions-api');
 assert.ok(pod(api).containers[0].env.some(e=>e.name==='Quotas__Top__Storage'&&e.value==='NodeRedis'));
 assert.ok(pod(api).containers[0].env.some(e=>e.name==='EnergyRedis__Node'&&e.valueFrom.fieldRef.fieldPath==='spec.nodeName'));
 assert.ok(pod(api).containers[0].env.some(e=>e.name==='Quotas__Tasks__Storage'&&e.value==='NodeRedis'));
 for(const name of ['solutions-api','tasks-api','execution-api']){
  const service=m.apps.find(o=>o.kind==='Service'&&o.metadata.name===name+'-energy');
  assert.equal(service.spec.internalTrafficPolicy,'Local');
  assert.equal(service.spec.trafficDistribution,undefined);
  assert.equal(service.spec.selector['taskforge.io/node-energy'],'true');
  assert.equal(m.apps.find(o=>o.kind==='DaemonSet'&&o.metadata.name===name).spec.template.metadata.labels['taskforge.io/node-energy'],'true');
 }
 const env=m.infra.find(o=>o.kind==='ConfigMap'&&o.metadata.name==='taskforge-app-config').data;
 assert.equal(env.Cluster__NodeLocalEnergy,'true');
 assert.equal(env.Services__SolutionsEnergyApi,'http://solutions-api-energy:8080');
 assert.equal(env.Services__TasksEnergyApi,'http://tasks-api-energy:8080');
 const configText=m.web.find(o=>o.kind==='ConfigMap'&&o.metadata.name==='local-gateway-config').data['site.conf'];
 assert.match(configText,/resolver __DNS__ valid=60s ipv6=off;/);
 assert.ok(configText.indexOf('solutions-api-energy.') < configText.indexOf('location ~* ^/api/(?:solutions|judge|judge2|leaderboard|badges|quotas)'));
 assert.match(configText,/location ~\* \^\/api\/image-assignments[^\n]*\n\s+set \$tf_backend 'tasks-api-energy\./);
 assert.match(configText,/location ~\* \^\/api\/compiler\/sessions[^\n]*\n\s+set \$tf_backend 'execution-api-energy\./);
 assert.match(configText,/location ~\* \^\/api\/\(\?:code-solutions\|image-solutions\|sql-solutions\)[^\n]*\n\s+set \$tf_backend 'solutions-api-energy\./);
 for(const name of ['lab-same-namespace-ingress','sandbox-no-external-egress']){
  const policy=m.infra.find(o=>o.kind==='NetworkPolicy'&&o.metadata.name===name);
  assert.ok(policy.spec.podSelector.matchExpressions.some(e=>e.key==='taskforge.io/energy-redis'&&e.operator==='DoesNotExist'));
 }
 assert.deepEqual(m.infra.find(o=>o.metadata.name==='energy-redis-isolation').spec.egress,[]);
 assert.ok(!m.infra.some(o=>o.metadata.name==='redis'||o.metadata.name==='redis-data'));
});
test('ordinary Redis cache has one isolated local endpoint on every eligible node and no shared server',()=>{
 const c=config(),m=buildClusterManifests(c,images);
 const caches=m.infra.filter(o=>o.kind==='Deployment'&&o.metadata.name.startsWith('cache-redis-'));
 assert.equal(caches.length,c.nodes.length);
 const svc=m.infra.find(o=>o.kind==='Service'&&o.metadata.name==='node-cache-redis');
 assert.equal(svc.spec.internalTrafficPolicy,'Local');
 for(const n of c.nodes){
  const cache=caches.find(d=>onlyNode(d)[0]===n.name);
  assert.ok(cache);assert.equal(cache.spec.replicas,1);
  assert.ok(pod(cache).volumes.every(v=>!v.persistentVolumeClaim));
  assert.equal(pod(cache).containers[0].env[0].valueFrom.secretKeyRef.name,'taskforge-node-cache-redis');
  assert.match(pod(cache).containers[0].args[0],/appendonly no/);
  assert.match(pod(cache).containers[0].args[0],/maxmemory-policy noeviction/);
  assert.ok(Object.entries(svc.spec.selector).every(([k,v])=>cache.spec.template.metadata.labels[k]===v));
 }
 const cfg=m.infra.find(o=>o.metadata.name==='taskforge-app-config').data;
 assert.equal(cfg.Cluster__NodeLocalRedis,'true');assert.equal(cfg.Redis__Host,'node-cache-redis');
 const api=m.apps.find(o=>o.metadata.name==='identity-api');
 assert.equal(pod(api).containers[0].envFrom.at(-1).secretRef.name,'taskforge-node-cache-redis');
 assert.ok(!m.infra.some(o=>['redis','redis-data'].includes(o.metadata.name)));
 assert.deepEqual(m.infra.find(o=>o.metadata.name==='node-cache-redis-isolation').spec.egress,[]);
});
test('site identity is supplied by the actual node and the gateway overwrites all client site headers',()=>{
 const c=config(),m=buildClusterManifests(c,images);
 const cfg=m.infra.find(o=>o.metadata.name==='taskforge-app-config').data;
 assert.equal(cfg.Cluster__SessionSites,config().nodes.filter(n=>n.roles.database).map(n=>n.name).join(','));
 assert.equal(cfg.Cluster__SessionIdentityPeers,'identity-api-nodes.taskforge-v2.svc.cluster.local');
 const peers=m.infra.find(o=>o.metadata.name==='identity-api-nodes');
 assert.equal(peers.spec.clusterIP,'None');assert.equal(peers.spec.publishNotReadyAddresses,false);
 assert.deepEqual(peers.spec.selector,{app:'identity-api'});
 for(const a of m.apps.filter(o=>o.kind==='DaemonSet'&&o.metadata.name.endsWith('-api')))
  assert.ok(pod(a).containers[0].env.some(e=>e.name==='Cluster__SessionSite'&&e.valueFrom.fieldRef.fieldPath==='spec.nodeName'));
 const gateway=m.web.find(o=>o.kind==='DaemonSet'&&o.metadata.name==='local-gateway');
 assert.ok(pod(gateway).containers[0].env.some(e=>e.name==='TASKFORGE_SESSION_SITE'&&e.valueFrom.fieldRef.fieldPath==='spec.nodeName'));
 const conf=m.web.find(o=>o.metadata.name==='local-gateway-config').data['site.conf'];
 assert.equal([...conf.matchAll(/proxy_pass /g)].length,[...conf.matchAll(/proxy_set_header X-TaskForge-Site "__TF_SESSION_SITE__";/g)].length);
 c.publicUrl='http://127.0.0.1:38180';c.gatewayVpnPort=38180;c.nodes.forEach((n,i)=>n.vpnAddress='10.80.0.'+(i+1));
 const vpn=buildClusterManifests(c,images);
 for(const n of c.nodes.filter(n=>n.roles.fullApi)){
  const text=vpn.web.find(o=>o.metadata.name===workloadName('local-gateway-config',n.name)).data['site.conf'];
  assert.equal([...text.matchAll(/proxy_pass /g)].length,text.split('proxy_set_header X-TaskForge-Site "'+n.name+'";').length-1);
  assert.ok(!text.includes('__TF_SESSION_SITE__'));
 }
});
test('API readiness retains DB check with 15-second steady-state period',()=>{
 const m=buildClusterManifests(config(),images);
 for(const d of m.apps.filter(o=>o.kind==='DaemonSet'&&o.metadata.name.endsWith('-api'))){
  const c=pod(d).containers[0];
  assert.equal(c.readinessProbe.httpGet.path,'/health/ready');
  assert.equal(c.readinessProbe.periodSeconds,15);
  assert.equal(c.readinessProbe.failureThreshold,2);
  assert.equal(c.startupProbe.periodSeconds,5);
 }
});
test('storage migration keeps existing per-node file claims and a separate broker claim',()=>{
 const c=config();
 Object.assign(c.nodes[0].roles,{fullApi:false,database:false,compute:false});
 Object.assign(c,{storageNode:'node-b',nodeScopedFileStores:true,rabbitmqClaim:'rabbitmq-data-b'});
 const m=buildClusterManifests(c,images);
 const claims=m.infra.filter(o=>o.kind==='PersistentVolumeClaim').map(o=>o.metadata.name);
 const get=name=>m.infra.find(o=>o.kind==='Deployment'&&o.metadata.name===name);
 assert.ok(!get('seaweedfs'));
 assert.deepEqual(new Set(claims),new Set(['rabbitmq-data-b',...['node-b','node-c'].map(n=>fileStoreName(c,n)+'-data')]));
 assert.equal(pod(get('rabbitmq')).volumes[0].persistentVolumeClaim.claimName,'rabbitmq-data-b');
 assert.deepEqual(onlyNode(get('rabbitmq')),['node-b']);
 assert.equal(m.infra.filter(o=>o.kind==='Deployment'&&o.metadata.name.startsWith('seaweedfs-sync-')).length,1);
 c.rabbitmqClaim='seaweedfs-data';
 assert.throws(()=>buildClusterManifests(c,images),/Invalid RabbitMQ/);
});
test('database role is coupled to Full API and storage requires a local primary',()=>{
 const c=config();c.nodes[1].roles.database=false;
 assert.throws(()=>buildClusterManifests(c,images),/exactly on configured Full API nodes/);
 const s=config();s.nodes[2].roles.fullApi=false;s.nodes[2].roles.database=false;s.storageNode='node-c';
 assert.throws(()=>buildClusterManifests(s,images),/storageNode must be a Full API node/);
});
test('compute-only nodes join the same queues and headless pool; slot ownership is per physical node',()=>{
 const m=buildClusterManifests(config(),images);
 const computes=m.apps.filter(o=>o.kind==='Deployment'&&o.metadata.labels?.['taskforge.io/component']);
 // EXECUTION_IMAGES plus the two disposable SQL sandbox engines per node.
 assert.equal(computes.length,3*(EXECUTION_IMAGES.length+2));
 for(const n of config().nodes)for(const base of EXECUTION_IMAGES){
  const d=computes.find(o=>o.metadata.name===workloadName(base,n.name));
  assert.ok(d);assert.deepEqual(onlyNode(d),[n.name]);
  assert.equal(d.spec.template.metadata.labels.app,base);
  assert.equal(d.spec.selector.matchLabels['taskforge.io/node'],n.name);
 }
 const cpp=computes.find(o=>o.metadata.name==='cpp-runner--node-b');assert.equal(cpp.spec.replicas,4);
 for(const n of config().nodes)for(const base of ['sql-postgres','sql-mysql']){
  const d=computes.find(o=>o.metadata.name===workloadName(base,n.name));
  assert.ok(d);assert.deepEqual(onlyNode(d),[n.name]);assert.equal(d.spec.replicas,1);
 }
 for(const name of ['sql-postgres','sql-mysql']){
  const service=all(m).find(o=>o.kind==='Service'&&o.metadata.name===name);
  assert.equal(service.spec.internalTrafficPolicy,'Local',name);
  assert.equal(service.spec.trafficDistribution,undefined,name);
 }
 const tuned=config();
 tuned.nodes[1].computeReplicas['sql-mysql']=3;
 tuned.nodes[1].computeReplicas['sql-postgres']=0;
 const tunedM=buildClusterManifests(tuned,images);
 assert.equal(tunedM.apps.find(o=>o.metadata.name==='sql-mysql--node-b').spec.replicas,3);
 assert.equal(tunedM.apps.find(o=>o.metadata.name==='sql-postgres--node-b').spec.replicas,0);
 tuned.nodes[1].computeReplicas['sql-mysql']=-1;
 assert.throws(()=>buildClusterManifests(tuned,images),/Invalid per-node compute replicas/);
 const pool=m.apps.find(o=>o.kind==='Service'&&o.metadata.name==='cpp-runner-pool');
 assert.equal(pool.spec.clusterIP,'None');assert.deepEqual(pool.spec.selector,{app:'cpp-runner'});
 for(const o of computes.filter(o=>o.metadata.name.startsWith('execution-worker--'))){
  assert.equal(pod(o).containers[0].env.find(e=>e.name==='RabbitMq__Host').value,'rabbitmq');
  assert.equal(pod(o).containers[0].env.find(e=>e.name==='Services__ExecutionApi').value,'http://execution-api:8080');
 }
 assert.equal(all(m).filter(o=>o.kind==='Namespace').length,1);
 assert.ok(all(m).every(o=>!o.metadata.namespace||['taskforge-v2','taskforge-v2-db'].includes(o.metadata.namespace)));
});
test('replicated APIs and runtimes prefer the same node while retaining remote failover',()=>{
 const m=buildClusterManifests(config(),images);
 const services=all(m).filter(o=>o.kind==='Service');
 for(const name of [...DATABASE_SERVICES.map(s=>s.name),'front','local-gateway','code-analyzer','cpp-runner']){
  const service=services.find(s=>s.metadata.name===name);
  assert.ok(service,name);
  assert.equal(service.spec.trafficDistribution,'PreferSameNode',name);
  assert.notEqual(service.spec.internalTrafficPolicy,'Local',name);
  assert.ok(!service.spec.selector['taskforge.io/node'],name);
 }
 for(const service of services.filter(s=>s.spec.clusterIP==='None' || ['redis','rabbitmq','sql-mysql','sql-postgres'].includes(s.metadata.name)))
  assert.equal(service.spec.trafficDistribution,undefined,service.metadata.name);
 assert.throws(()=>buildClusterManifests({...config(),k3sVersion:'v1.34.0+k3s1'},images),/K3s v1.35/);
});
test('node agent is rendered and only the dedicated app updater gets rollout patch access',()=>{
 const m=buildClusterManifests(config(),images);
 assert.ok(all(m).some(o=>o.kind==='ServiceAccount'&&o.metadata.name==='taskforge-node-agent'));
 const roles=all(m).filter(o=>o.kind==='Role'&&o.metadata.name.endsWith('observability-read'));
 const appRole=roles.find(o=>o.metadata.namespace===config().namespace);
 const dbRole=roles.find(o=>o.metadata.namespace===config().dbNamespace);
 const updaterRole=all(m).find(o=>o.kind==='Role'&&o.metadata.name===`${config().namespace}-cluster-updater`&&o.metadata.namespace===config().namespace);
 const updaterBinding=all(m).find(o=>o.kind==='RoleBinding'&&o.metadata.name===`${config().namespace}-cluster-updater`&&o.metadata.namespace===config().namespace);
 const updaterAccount=all(m).find(o=>o.kind==='ServiceAccount'&&o.metadata.name==='taskforge-cluster-updater'&&o.metadata.namespace===config().namespace);
 const rolloutNames=all(m).filter(o=>o.metadata.namespace===config().namespace&&['Deployment','DaemonSet','StatefulSet'].includes(o.kind)).map(o=>o.metadata.name).sort();
 assert.deepEqual(updaterRole.rules.filter(r=>r.apiGroups.includes('apps')&&r.verbs.includes('patch')),[
  {apiGroups:['apps'],resources:['deployments','statefulsets','daemonsets'],resourceNames:rolloutNames,verbs:['patch']}
 ]);
 assert.equal(updaterBinding.roleRef.name,updaterRole.metadata.name);
 assert.deepEqual(updaterBinding.subjects,[{kind:'ServiceAccount',name:updaterAccount.metadata.name,namespace:config().namespace}]);
 assert.equal(updaterAccount.automountServiceAccountToken,false);
 const updaterEgress=all(m).find(o=>o.kind==='NetworkPolicy'&&o.metadata.name==='cluster-updater-local-kube-api');
 const observabilityEgress=all(m).find(o=>o.kind==='NetworkPolicy'&&o.metadata.name==='observability-local-kube-api');
 assert.deepEqual(updaterEgress.spec.podSelector.matchLabels,{'taskforge.io/cluster-update':'true'});
 assert.deepEqual(updaterEgress.spec.egress,observabilityEgress.spec.egress);
 const computeWorkloadNames=config().nodes.flatMap(n=>EXECUTION_IMAGES.map(base=>workloadName(base,n.name))).sort();
 assert.deepEqual(appRole.rules.filter(r=>r.apiGroups.includes('apps')&&r.verbs.includes('patch')),[
  {apiGroups:['apps'],resources:['deployments'],resourceNames:computeWorkloadNames,verbs:['patch']}
 ]);
 assert.ok(roles.every(o=>o.rules.every(r=>!r.verbs.includes('delete'))));
 assert.ok(dbRole.rules.every(r=>!r.verbs.includes('patch')));
});
test('single cluster retains isolated runner security and does not give runtimes broker or Kubernetes credentials',()=>{
 const m=buildClusterManifests(config(),images);
 for(const d of m.apps.filter(o=>o.kind==='Deployment'&&o.spec.template.metadata.labels['taskforge.io/execution-isolated']==='true')){
  const p=pod(d),c=p.containers[0];
  assert.equal(p.automountServiceAccountToken,false);assert.equal(c.securityContext.readOnlyRootFilesystem,true);
  assert.equal(c.securityContext.allowPrivilegeEscalation,false);assert.deepEqual(c.securityContext.capabilities.drop,['ALL']);
  assert.ok(!JSON.stringify(p).includes('taskforge-app-secrets'));
  assert.ok(!JSON.stringify(p).includes('taskforge-db-connections'));
  assert.ok(!JSON.stringify(p).includes('kube-api-access'));
  if(d.metadata.name.includes('runner'))assert.ok(p.volumes.some(v=>v.secret?.secretName==='taskforge-code-analyzer-public'));
 }
 const deny=m.infra.find(o=>o.kind==='NetworkPolicy'&&o.metadata.name==='execution-runtime-isolation');
 assert.deepEqual(deny.spec.egress,[]);
 assert.equal(deny.spec.ingress[1].ports[0].port,9090);
 assert.equal(deny.spec.ingress[1].from[0].podSelector.matchLabels.app,'execution-api');
});
test('all nodes pull exact release images, including init containers; gateway DNS and checksum are rebased',()=>{
 const c=config();c.clusterDomain='internal.example';
 const m=buildClusterManifests(c,images);
 for(const o of all(m).filter(pod))for(const image of [...pod(o).containers,...(pod(o).initContainers||[])]){
  assert.equal(image.imagePullPolicy,'IfNotPresent');
  if(image.image.startsWith('ghcr.io/'))assert.ok(Object.values(images).includes(image.image));
 }
 const gateway=m.web.find(o=>o.kind==='ConfigMap').data['site.conf'];
 assert.ok(gateway.includes('identity-api.taskforge-v2.svc.internal.example'));
 assert.ok(!gateway.includes('taskforge-k3s-lab'));
 const app=m.infra.find(o=>o.kind==='ConfigMap'&&o.metadata.name==='taskforge-app-config');
 assert.equal(app.data.S3__PublicEndpoint,c.publicUrl);assert.equal(app.data.Cluster__Namespace,c.namespace);
 for(const d of m.infra.filter(o=>['redis','rabbitmq','seaweedfs'].includes(o.metadata.name)&&o.kind==='Deployment')){
  assert.deepEqual(onlyNode(d),['node-a']);assert.ok(pod(d).volumes.some(v=>v.persistentVolumeClaim));
 }
});
test('optional ingress accepts traffic only through a local full-api gateway; default stays private',()=>{
 const c=config();assert.ok(!all(buildClusterManifests(c,images)).some(o=>o.kind==='Service'&&o.spec.type==='NodePort'));
 c.nodes.forEach((n,i)=>n.vpnAddress=`10.80.0.${i+1}`);
 c.gatewayNodePort=30080;c.gatewayProxyCidrs=['172.27.0.0/16'];const m=buildClusterManifests(c,images);
 const s=m.web.find(o=>o.kind==='Service'&&o.metadata.name==='local-gateway');
 assert.equal(s.spec.externalTrafficPolicy,'Local');assert.equal(s.spec.ports[0].nodePort,30080);
 const policy=m.infra.find(o=>o.kind==='NetworkPolicy'&&o.metadata.name==='gateway-http-ingress');
 const allowedHosts=c.nodes.filter(n=>n.roles.fullApi).map(n=>n.vpnAddress+'/32');
 assert.deepEqual(policy.spec.ingress[0].from,[...allowedHosts,...c.gatewayProxyCidrs].map(cidr=>({ipBlock:{cidr}})));
 const configMap=m.web.find(o=>o.kind==='ConfigMap'&&o.metadata.name==='local-gateway-config');
 assert.ok(configMap.data['site.conf'].includes('set_real_ip_from 172.27.0.0/16;'));
 assert.ok(configMap.data['site.conf'].includes('default "stage.taskforge.example";'));
 const bad={...c,gatewayProxyCidrs:['0.0.0.0/0']};assert.throws(()=>buildClusterManifests(bad,images),/private IPv4 CIDRs/);
});
test('public origin changes roll app pods so proxy-aware S3 URLs take effect',()=>{
 const before=config(),after={...before,publicUrl:'https://taskforge.by'};
 const pick=c=>buildClusterManifests(c,images).apps.find(o=>o.kind==='DaemonSet'&&o.metadata.name==='identity-api').spec.template.metadata.annotations['taskforge.io/app-config-sha256'];
 assert.match(pick(before),/^[a-f0-9]{64}$/);assert.notEqual(pick(before),pick(after));
});
test('rejects partial releases, mutable refs and unsafe namespaces',()=>{
 const c=config();
 const missing={...images};delete missing['cpp-runner'];assert.throws(()=>buildClusterManifests(c,missing),/inventory/);
 assert.throws(()=>buildClusterManifests(c,{...images,'cpp-runner':`${LOCAL_IMAGE_PREFIX}/cpp-runner:latest`}),/immutable/);
 assert.throws(()=>buildClusterManifests(c,{...images,'cpp-runner':`${LOCAL_IMAGE_PREFIX}/cpp-runner-evil:${'a'.repeat(40)}`}),/immutable/);
 assert.throws(()=>buildClusterManifests({...c,namespace:'taskforge-k3s-lab'},images),/overwrite/);
 assert.throws(()=>buildClusterManifests({...c,publicUrl:'http://example.com'},images),/HTTPS/);
 assert.throws(()=>buildClusterManifests({...c,sqlImages:{postgres:'postgres:latest'}},images),/digests/);
});
test('rendered resources are deterministic and cannot silently overwrite a reviewed bundle',()=>{
 const dir=mkdtempSync(path.join(tmpdir(),'tf-cluster-'));
 try{
  writeClusterFiles(config(),images,path.join(dir,'one'));writeClusterFiles(config(),images,path.join(dir,'two'));
  for(const name of ['01-infra.json.yaml','02-migrations.json.yaml','03-apis.json.yaml','04-web.json.yaml','inventory.json'])
   assert.equal(readFileSync(path.join(dir,'one',name),'utf8'),readFileSync(path.join(dir,'two',name),'utf8'));
  assert.throws(()=>writeClusterFiles(config(),images,path.join(dir,'one')),/nonempty/);
  const inv=JSON.parse(readFileSync(path.join(dir,'one','inventory.json'),'utf8'));
  assert.equal(inv.profile,'single-cluster');assert.ok(inv.limitations[0].includes('not highly available'));
 }finally{rmSync(dir,{recursive:true,force:true});}
});

test('public HTTPS and loopback HTTP preserve the configured origin for cookies, CSRF and signed S3 paths',()=>{
 for(const publicUrl of ['https://stage.taskforge.example','http://127.0.0.1:18080']){
  const c={...config(),publicUrl};const m=buildClusterManifests(c,images);
  const source=m.web.find(o=>o.kind==='ConfigMap').data['site.conf'];
  const expected=new URL(publicUrl),scheme=expected.protocol.slice(0,-1);
  assert.ok(source.includes(`default "${expected.host}";`));
  assert.ok(source.includes(`proxy_set_header X-Forwarded-Proto ${scheme};`));
  assert.ok(!source.includes('proxy_set_header X-Forwarded-Proto $scheme;'));
  assert.ok(!source.includes('$http_x_forwarded_proto'));
  assert.ok(source.includes('proxy_set_header CF-Connecting-IP "";'));
  assert.ok(source.includes('proxy_set_header Forwarded "";'));
  assert.ok(source.includes('location ^~ /taskforge-v2-files/'));
 }
});

test('optional registry credentials are kubelet imagePullSecrets, never sandbox environment or mounted tokens',()=>{
 const m=buildClusterManifests({...config(),imagePullSecret:'taskforge-ghcr-pull'},images);
 for(const o of all(m).filter(pod)){
  assert.deepEqual(pod(o).imagePullSecrets,[{name:'taskforge-ghcr-pull'}]);
  assert.ok(!(pod(o).volumes||[]).some(v=>v.secret?.secretName==='taskforge-ghcr-pull'));
  for(const c of [...pod(o).containers,...(pod(o).initContainers||[])]){
   assert.ok(!(c.env||[]).some(e=>e.valueFrom?.secretKeyRef?.name==='taskforge-ghcr-pull'));
   assert.ok(!(c.envFrom||[]).some(e=>e.secretRef?.name==='taskforge-ghcr-pull'));
  }
 }
 assert.throws(()=>buildClusterManifests({...config(),imagePullSecret:'foreign/secret'},images),/imagePullSecret/);
});

// The production generator must not undo the operator's diagnostics policy.
test('safe diagnostics remain enabled in Production while Minecraft can be paused without dropping its data',()=>{
 const c=config();delete c.minecraftEnabled;
 for(const enabled of [undefined,false,true]){
  if(enabled===undefined)delete c.minecraftEnabled;else c.minecraftEnabled=enabled;
  const m=buildClusterManifests(c,images), active=enabled===true;
  const env=m.infra.find(o=>o.kind==='ConfigMap'&&o.metadata.name==='taskforge-app-config').data;
  assert.equal(env.ASPNETCORE_ENVIRONMENT,'Production');
  assert.equal(env.TASKFORGE_DEBUG_LOGS,'1');
  assert.equal(env.AdminDirectory__MinecraftEnabled,String(active));
  assert.ok(m.dbNames.includes('taskforge_k3s_minecraft'));
  assert.ok(m.apps.some(o=>o.kind==='Service'&&o.metadata.name==='minecraft-api'));
  assert.equal(m.apps.some(o=>o.kind==='DaemonSet'&&o.metadata.name==='minecraft-api'),active);
  assert.equal(m.jobs.some(o=>o.metadata.name==='migrate-minecraft-api-r-test'),active);
  const gateway=m.web.find(o=>o.kind==='ConfigMap'&&o.metadata.name==='local-gateway-config').data['site.conf'];
  for(const route of ['^/api/minecraft','^/api/integrations/minecraft','^/api/admin/minecraft-links','^/hubs/minecraft-chat'])
   assert.equal(gateway.includes(`location ~* ${route}(?:/|$) { return 503; }`),!active);
  for(const o of all(m).filter(pod))for(const container of pod(o).containers){
   const logs=container.env?.find(e=>e.name==='TASKFORGE_DEBUG_LOGS');
   if(container.name==='minecraft-api'||container.name==='support-bot')assert.equal(logs?.value,'0');
   else if(logs)assert.equal(logs.value,'1',o.metadata.name);
   if(EXECUTION_IMAGES.some(n=>o.metadata.name.startsWith(n+'--')))assert.equal(logs?.value,'1',o.metadata.name);
  }
 }
});


test('PostgreSQL pool policy changes only the corresponding API Pod templates',()=>{
 const m=buildClusterManifests(config(),images);
 const core=new Set(['identity-api','education-api','tasks-api','solutions-api','execution-api']);
 const marked=all(m).filter(o=>o.spec?.template?.metadata?.annotations?.['taskforge.io/db-pool-profile']);
 assert.deepEqual(new Set(marked.map(o=>o.metadata.name)),core);
 assert.ok(marked.every(o=>o.kind==='DaemonSet'&&o.spec.template.metadata.annotations['taskforge.io/db-pool-profile']==='core-8-v1-local-pg-v2'));
 assert.equal(marked.length,core.size);
});

test('VPN edge has an exact host binding and fixed origin for each full API node without changing API or runner templates',()=>{
 const c=config();c.publicUrl='http://127.0.0.1:38180';
 c.nodes.forEach((n,i)=>n.vpnAddress=`10.80.0.${i+1}`);
 const original=buildClusterManifests(c,images);
 c.gatewayVpnPort=38180;
 const m=buildClusterManifests(c,images), edges=m.web.filter(o=>o.kind==='DaemonSet'&&o.metadata.name.startsWith('local-gateway--'));
 assert.equal(edges.length,c.nodes.filter(n=>n.roles.fullApi).length);
 assert.deepEqual(m.apps,original.apps);
 assert.deepEqual(m.jobs,original.jobs);
 for(const n of c.nodes.filter(n=>n.roles.fullApi)){
  const d=edges.find(o=>o.metadata.name===workloadName('local-gateway',n.name));
  assert.deepEqual(onlyNode(d),[n.name]);
  assert.equal(d.spec.selector.matchLabels['taskforge.io/node'],n.name);
  assert.equal(pod(d).containers[0].ports[0].hostIP,n.vpnAddress);
  assert.equal(pod(d).containers[0].ports[0].hostPort,38180);
  assert.equal(pod(d).hostNetwork,undefined);
  const cm=m.web.find(o=>o.kind==='ConfigMap'&&o.metadata.name===pod(d).volumes[0].configMap.name);
  assert.ok(cm);assert.notEqual(cm.metadata.name,'local-gateway-config');
 }
 assert.ok(!m.web.some(o=>o.kind==='DaemonSet'&&o.metadata.name==='local-gateway'));
 assert.equal(m.web.find(o=>o.kind==='Service'&&o.metadata.name==='local-gateway').spec.type,undefined);
 const ingress=m.infra.find(o=>o.metadata.name==='gateway-vpn-ingress');
 assert.deepEqual(ingress.spec.ingress[0].from,c.nodes.map(n=>({ipBlock:{cidr:n.vpnAddress+'/32'}})));
 assert.throws(()=>buildClusterManifests({...c,gatewayNodePort:30080},images),/not both/);
 assert.throws(()=>buildClusterManifests({...c,publicUrl:'https://stage.taskforge.example'},images),/isolated/);
 assert.throws(()=>buildClusterManifests({...c,nodes:c.nodes.map((n,i)=>i===0?{...n,vpnAddress:'8.8.8.8'}:n)},images),/private IPv4/);
});

test('three independent file stores retain source disk, isolate filer and use a complete native replication mesh',()=>{
 const c=config();c.nodes[2].roles.fullApi=true;
 const {infra}=buildClusterManifests(c,images);
 const get=(kind,name)=>infra.find(o=>o.kind===kind&&o.metadata.name===name);
 const service=get('Service','seaweedfs');
 assert.equal(service.spec.internalTrafficPolicy,'Local');
 assert.deepEqual(service.spec.selector,{[fileStoreLabel]:'true'});
 const names=c.nodes.map(n=>n.name);
 const claims=new Set();
 for(const n of names){
  const name=fileStoreName(c,n),d=get('Deployment',name);
  assert.deepEqual(onlyNode(d),[n]);
  assert.equal(d.spec.strategy.type,'Recreate');
  const claim=pod(d).volumes.find(v=>v.persistentVolumeClaim).persistentVolumeClaim.claimName;
  assert.equal(claim,name+'-data');assert.ok(get('PersistentVolumeClaim',claim));
  claims.add(claim);
  const peer=get('Service',filePeerName(n));
  const selected=infra.filter(o=>o.kind==='Deployment'&&Object.entries(peer.spec.selector).every(([k,v])=>o.spec.template.metadata.labels[k]===v));
  assert.deepEqual(selected.map(o=>o.metadata.name),[name]);
 }
 assert.equal(claims.size,3);assert.ok(claims.has('seaweedfs-data'));
 const pairs=infra.filter(o=>o.kind==='Deployment'&&o.metadata.labels?.[fileControlLabel]==='sync');
 assert.equal(pairs.length,3);
 for(let i=0;i<names.length;i++)for(let j=i+1;j<names.length;j++){
  const p=get('Deployment',fileSyncName(names[i],names[j]));
  assert.ok(p);
  assert.equal(pod(p).automountServiceAccountToken,false);
  const args=pod(p).containers[0].args;
  assert.ok(args.some(a=>a.startsWith('-a='+filePeerName(names[i])+'.')));
  assert.ok(args.some(a=>a.startsWith('-b='+filePeerName(names[j])+'.')));
  assert.ok(!args.some(a=>a.includes('.fromTsMs=')));
 }
 const policy=get('NetworkPolicy','file-store-isolation');
 const native=policy.spec.ingress.find(x=>x.ports.some(p=>p.port===18888));
 assert.deepEqual(native.from,[{podSelector:{matchLabels:{[fileControlLabel]:'sync'}}}]);
 for(const name of ['lab-same-namespace-ingress','sandbox-no-external-egress']){
  const selector=get('NetworkPolicy',name).spec.podSelector;
  assert.ok(selector.matchExpressions.some(x=>x.key===fileStoreLabel&&x.operator==='DoesNotExist'));
 }
});

test('only changed image or effective startup configuration rolls API pods',()=>{
 const first=buildClusterManifests(config(),images);
 const next=buildClusterManifests({...config(),releaseId:'r-next'},
  {...images,'tasks-api':images['tasks-api'].replace('a'.repeat(40),'b'.repeat(40))});
 const item=(m,name)=>m.apps.find(o=>o.metadata.name===name&&o.spec.template);
 const revision=o=>o.spec.template.metadata.labels['taskforge.io/release'];
 assert.notEqual(revision(item(first,'tasks-api')),revision(item(next,'tasks-api')));
 for(const name of ['identity-api','education-api','rating-worker']){
  assert.deepEqual(item(first,name).spec.template,item(next,name).spec.template);
  assert.equal(item(next,name).metadata.labels['taskforge.io/release'],'r-next');
 }
 const configChange=buildClusterManifests({...config(),minecraftEnabled:false},images);
 assert.notEqual(revision(item(first,'identity-api')),revision(item(configChange,'identity-api')));
});

test('host node metrics egress is limited to configured private node addresses',()=>{
 const c=config();c.nodes[1].vpnAddress='10.80.0.2';c.nodes[2].vpnAddress='10.80.0.4';
 const m=buildClusterManifests(c,images);
 const policy=m.infra.find(o=>o.kind==='NetworkPolicy'&&o.metadata.name==='observability-host-node-metrics');
 assert.ok(policy);
 assert.deepEqual(policy.spec.egress.map(r=>r.to[0].ipBlock.cidr),['10.80.0.1/32','10.80.0.2/32','10.80.0.4/32']);
 assert.ok(policy.spec.egress.every(r=>r.ports.length===1&&r.ports[0].port===9100));
 const api=m.apps.find(o=>o.kind==='DaemonSet'&&o.metadata.name==='observability-api');
 const pod=api.spec.template.spec;
 const token=pod.volumes.find(v=>v.name==='host-node-metrics-token');
 assert.deepEqual(token.secret,{secretName:'taskforge-host-node-metrics',optional:true,items:[{key:'token',path:'token'}]});
 assert.ok(pod.containers[0].volumeMounts.some(v=>v.name==='host-node-metrics-token'&&v.mountPath==='/var/run/secrets/taskforge-host-node'&&v.readOnly));
 assert.ok(!pod.containers[0].env.some(e=>e.name==='KubernetesTelemetry__HostNodeMetricsToken'));
});


test('Full API schedules an HTTPS endpoint without pinning a node, host certificate or a NodePort',()=>{
 const c=config();
 assert.ok(!all(buildClusterManifests(c,images)).some(o=>o.metadata.name==='public-https'));
 Object.assign(c,{publicEdge:true,vpnInterface:'wg-taskforge',podCIDR:'10.52.0.0/16'});
 const files=buildClusterManifests(c,images);
 const pick=(kind,name)=>files.web.find(o=>o.kind===kind&&o.metadata.name===name);
 const spec=pod(pick('DaemonSet','public-https'));
 assert.deepEqual(spec.nodeSelector,{'taskforge.io/cluster-id':c.clusterId,'taskforge.io/member':'true','taskforge.io/full-api':'true'});
 assert.equal(spec.automountServiceAccountToken,false);
 assert.equal(spec.hostNetwork,true);
 assert.ok(spec.volumes.every(v=>!v.hostPath));
 assert.deepEqual(spec.containers[0].ports.map(p=>p.hostPort),[80,443]);
 assert.equal(spec.containers[0].securityContext.allowPrivilegeEscalation,false);
 assert.equal(spec.containers[0].securityContext.readOnlyRootFilesystem,true);
 assert.ok(spec.containers[0].image.includes('@sha256:'));
 assert.ok(!spec.containers[0].securityContext.capabilities.add.includes('NET_ADMIN'));
 const secret=spec.volumes.find(v=>v.name==='tls').secret;
 assert.equal(secret.secretName,pick('Certificate','public-https').spec.secretName);
 assert.equal(secret.optional,true);
 assert.deepEqual(pick('Certificate','public-https').spec.dnsNames,['stage.taskforge.example']);
 const solver=pick('Issuer','public-https').spec.acme.solvers[0].http01.ingress;
 assert.deepEqual(solver.podTemplate.metadata.labels,pick('Service','public-https-acme').spec.selector);
 assert.equal(solver.serviceType,'ClusterIP');
 const policy=pick('NetworkPolicy','public-https-acme').spec;
 assert.deepEqual(policy.podSelector.matchLabels,solver.podTemplate.metadata.labels);
 assert.deepEqual(policy.ingress,[{from:[{ipBlock:{cidr:c.podCIDR}}],ports:[{protocol:'TCP',port:8089}]}]);
 assert.equal(pick('Service','local-gateway').spec.internalTrafficPolicy,'Local');
 assert.ok(!all(files).some(o=>o.kind==='Service'&&o.spec.ports.some(p=>p.nodePort)));
 const conf=pick('ConfigMap','public-https').data['nginx.conf'];
 assert.match(conf,/proxy_set_header X-Forwarded-For \$remote_addr;/);
 assert.match(conf,/if \(\$host != stage\.taskforge\.example\) \{ return 410;/);
 assert.ok(!conf.includes('10.80.0.1'));
 const args=pod(pick('DaemonSet','local-gateway')).containers[0].args[0];
 assert.match(args,/ip -4 route show default/);
 assert.match(args,/s\/__EDGE_BRIDGE__\/\$TF_BRIDGE/);
 const scaled=structuredClone(c);
 scaled.nodes.push({name:'node-new',vpnAddress:'10.80.0.9',roles:{fullApi:true,compute:false,database:true}});
 const next=buildClusterManifests(scaled,images);
 assert.deepEqual(next.web.find(o=>o.kind==='DaemonSet'&&o.metadata.name==='public-https'),pick('DaemonSet','public-https'));
 for(const change of [{gatewayProxyCidrs:['10.80.0.2/32']},{publicUrl:'http://localhost'},{publicEdge:{node:'old'}},{gatewayNodePort:30080}]){
  assert.throws(()=>buildClusterManifests({...c,...change},images),/publicEdge/);
 }
});
