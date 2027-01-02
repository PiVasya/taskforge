#!/usr/bin/env node
// One Kubernetes API, namespace and service network. Reuse the reviewed runtime
// templates so the single-cluster path does not fork sandbox/security settings.
import fs from 'node:fs';
import {configureLocalGateway,publicEdgeResources,validatePublicEdge} from './public-edge.mjs';
import path from 'node:path';
import {createHash} from 'node:crypto';
import {isIP} from 'node:net';
import {fileURLToPath} from 'node:url';
import {DATABASE_SERVICES,toYaml} from './runtime/manifest.mjs';
import {buildLocalManifests,localImageNames,LOCAL_NAMESPACE,LOCAL_IMAGE_PREFIX,
  LOCAL_IMAGE_TAG,EXECUTION_IMAGES,LANGUAGE_RUNNERS,energyRedisName,energyRedisResources,isolateEnergyRedis,gatewayConfig as renderGatewayConfig} from './runtime/runtime.mjs';

const member='taskforge.io/member', owner='taskforge.io/node', workload='taskforge.io/workload';
const apiNames=new Set(DATABASE_SERVICES.map(s=>s.name));
const computeNames=new Set(EXECUTION_IMAGES);
// Disposable SQL sandbox engines are expanded per compute node just like
// sql-worker, but stay outside the application image matrix: their images are
// pinned third-party digests from cluster.json sqlImages.
const sqlEngineNames=new Set(['sql-postgres','sql-mysql']);
const interactive=new Set(LANGUAGE_RUNNERS.filter(name=>name!=='javascript-runner'));
const clone=value=>structuredClone(value);
const dns=value=>typeof value==='string' && /^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$/.test(value);
const assert=(ok,message)=>{if(!ok)throw new Error(message);};
const immutable=image=>typeof image==='string' && /^ghcr\.io\/pivasya\/taskforge-k3s-lab\/[a-z0-9-]+(?::[a-f0-9]{40}|@sha256:[a-f0-9]{64})$/.test(image);
function privateIpv4Cidr(value){
 const match=/^(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})\/(\d{1,2})$/.exec(value||'');
 if(!match)return false;
 const octets=match.slice(1,5).map(Number),prefix=Number(match[5]);
 if(octets.some(n=>n<0||n>255)||prefix<8||prefix>32)return false;
 const [a,b,c,d]=octets,number=((a<<24)|(b<<16)|(c<<8)|d)>>>0;
 const mask=prefix===0?0:(0xffffffff<<(32-prefix))>>>0;
 const privateRange=a===10 || a===172&&b>=16&&b<=31 || a===192&&b===168;
 return privateRange && ((number&mask)>>>0)===number;
}

export function workloadName(name,node){
 const full=`${name}--${node}`;
 return full.length<=63?full:`${name}--${createHash('sha256').update(node).digest('hex').slice(0,12)}`;
}
export function validateClusterOptions(c,images){
 assert(c && c.schemaVersion===2 && !('sites' in c),'Expected single-cluster schemaVersion 2 (file-driven single cluster)');
 if(c.k3sVersion!==undefined){
  const version=/^v(\d+)\.(\d+)\.\d+\+k3s\d+$/.exec(c.k3sVersion);
  assert(version && (Number(version[1])>1 || Number(version[1])===1 && Number(version[2])>=35),
   'Same-node Service preference requires K3s v1.35 or later');
 }
 assert(c.minecraftEnabled===undefined||typeof c.minecraftEnabled==='boolean','minecraftEnabled must be a boolean');
 assert(dns(c.clusterName),'clusterName must be a DNS label');
 assert(typeof c.clusterId==='string' && /^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/.test(c.clusterId),'clusterId must be a UUID');
 for(const field of ['namespace','dbNamespace'])assert(dns(c[field])&&c[field].length<=47,`${field} must be a DNS label up to 47 characters`);
 assert(c.namespace!==c.dbNamespace,'Application and database namespaces must differ');
 assert(c.namespace!=='taskforge-k3s-lab' && c.dbNamespace!=='taskforge-k3s-lab-db','The unified cluster must not overwrite the old lab namespaces');
 assert(dns(c.releaseId)&&c.releaseId.length<=24,'releaseId must be a DNS label up to 24 characters');
 assert(c.imagePullSecret===undefined||c.imagePullSecret===''||dns(c.imagePullSecret),'imagePullSecret must be an existing Secret DNS label');
 if(c.gatewayVpnPort!==undefined){
  assert(Number.isInteger(c.gatewayVpnPort)&&c.gatewayVpnPort>=1024&&c.gatewayVpnPort<=65535,'Invalid gatewayVpnPort');
  assert(c.gatewayNodePort===undefined,'Choose VPN hostPort or external NodePort, not both');
 }
 assert(typeof c.clusterDomain==='string' && /^(?:[a-z0-9](?:[a-z0-9-]*[a-z0-9])?\.)+[a-z0-9-]+$/.test(c.clusterDomain),'Invalid clusterDomain');
 assert(Array.isArray(c.nodes)&&c.nodes.length>=1,'Expected a non-empty node inventory');
 const names=new Set();
 for(const n of c.nodes){
  assert(dns(n.name)&&!names.has(n.name),'Node names must be distinct DNS labels');names.add(n.name);
  if(c.gatewayVpnPort!==undefined)assert(isIP(n.vpnAddress)===4 && /^(?:10\.|172\.(?:1[6-9]|2[0-9]|3[01])\.|192\.168\.)/.test(n.vpnAddress),'VPN access needs a private IPv4 address on every node');
  assert(n.roles && ['fullApi','compute','database'].every(k=>typeof n.roles[k]==='boolean'),'Each node needs explicit boolean roles');
  const configuredFullApi=n.configuredFullApi??n.roles.fullApi;
  assert(n.roles.database===configuredFullApi,'PostgreSQL must be enabled exactly on configured Full API nodes');
  if(n.computeReplicas!==undefined){
   assert(n.computeReplicas && !Array.isArray(n.computeReplicas),'computeReplicas must be an object');
   for(const [name,count] of Object.entries(n.computeReplicas))assert((computeNames.has(name)||sqlEngineNames.has(name))&&Number.isInteger(count)&&count>=0&&count<=2147483647,'Invalid per-node compute replicas');
  }
 }
 if(c.gatewayVpnPort!==undefined)assert(new Set(c.nodes.map(n=>n.vpnAddress)).size===c.nodes.length,'VPN IPs must be unique');
 assert(names.has(c.storageNode),'storageNode must exist in the inventory');
 assert(c.nodeScopedFileStores===undefined||typeof c.nodeScopedFileStores==='boolean','nodeScopedFileStores must be boolean');
 assert(c.rabbitmqClaim===undefined||(dns(c.rabbitmqClaim)&&/^rabbitmq-data(?:-[a-z0-9][a-z0-9-]{0,47})?$/.test(c.rabbitmqClaim)),'Invalid RabbitMQ claim name');
 const fileStoreNodes=c.fileStoreNodes??c.nodes.filter(n=>n.roles.fullApi||n.name===c.storageNode).map(n=>n.name);
 assert(Array.isArray(fileStoreNodes)&&new Set(fileStoreNodes).size===fileStoreNodes.length&&fileStoreNodes.every(n=>names.has(n)),
  'fileStoreNodes must be a unique list of configured nodes');
 assert(fileStoreNodes.includes(c.storageNode)&&c.nodes.filter(n=>n.roles.fullApi).every(n=>fileStoreNodes.includes(n.name)),
  'fileStoreNodes must include storageNode and every full-API node');
 assert(c.nodes.find(n=>n.name===c.storageNode).roles.database,'storageNode must be a Full API node with a local PostgreSQL primary for rating-worker');
 const fullApiNodes=c.nodes.filter(n=>n.roles.fullApi);
 const supportBotPrimary=c.supportBotPrimaryNode??(fullApiNodes.find(n=>n.name==='taskforge-176')?.name??fullApiNodes[0]?.name);
 assert(fullApiNodes.some(n=>n.name===supportBotPrimary),'supportBotPrimaryNode must be a configured full-API node');
 const databaseEngine=c.database?.engine;
 assert(databaseEngine==='pgedge','Only the scalable pgEdge/Spock topology is supported');
 if(databaseEngine==='pgedge'){
  const databaseNodeCount=c.nodes.filter(n=>n.roles.database).length;
  assert(databaseNodeCount>=2,'pgEdge requires at least two PostgreSQL primary nodes');
  assert(fullApiNodes.every(n=>n.roles.database),'Every Full API node must own a local PostgreSQL primary');
  assert(c.nodes.filter(n=>n.roles.database).every(n=>n.roles.fullApi||n.configuredFullApi===true),
   'A compute-only or storage-only node cannot own a PostgreSQL primary');
  assert(dns(c.database.appName)&&c.database.appName.length<=26,'database.appName must be a DNS name up to 26 characters');
  assert(c.nodes.filter(n=>n.roles.database).every(n=>c.database.appName.length+n.name.length+4<=63),
   'pgEdge appName and node name exceed the PostgreSQL Service DNS label limit');
 }
 assert(Array.isArray(c.apiAccess)&&c.apiAccess.length>0,'Exact API service and endpoint addresses are required');
 for(const a of c.apiAccess)assert(isIP(a.ip)!==0 && !['0.0.0.0','::'].includes(a.ip)&&Number.isInteger(a.port)&&a.port>0&&a.port<=65535,'Invalid API address');
 let url;try{url=new URL(c.publicUrl);}catch{throw new Error('publicUrl must be an origin');}
 assert(!url.username&&!url.password&&!url.search&&!url.hash&&url.pathname==='/'&&
  (url.protocol==='https:' || (url.protocol==='http:'&&['127.0.0.1','localhost','[::1]'].includes(url.hostname))),'publicUrl must be HTTPS (HTTP only for loopback)');
 if(c.gatewayVpnPort!==undefined)assert(url.protocol==='http:'&&['127.0.0.1','localhost'].includes(url.hostname),'VPN HTTP access is for an isolated loopback-configured lab only');
 validatePublicEdge(c);
 const proxyCidrs=c.gatewayProxyCidrs??[];
 assert(Array.isArray(proxyCidrs)&&proxyCidrs.every(privateIpv4Cidr)&&new Set(proxyCidrs).size===proxyCidrs.length,
  'gatewayProxyCidrs must contain unique private IPv4 CIDRs');
 if(c.gatewayNodePort!==undefined){
  assert(Number.isInteger(c.gatewayNodePort)&&c.gatewayNodePort>=30000&&c.gatewayNodePort<=32767,'Invalid gatewayNodePort');
  assert(proxyCidrs.length>0,'gatewayNodePort requires explicit gatewayProxyCidrs');
 }
 for(const name of ['postgres','mysql'])assert(new RegExp(`^(?:docker.io/library/)?${name}@sha256:[a-f0-9]{64}$`).test(c.sqlImages?.[name]||''),'Student SQL images must be immutable digests');
 const expected=localImageNames('all-api');
 assert(images&&typeof images==='object'&&!Array.isArray(images)&&JSON.stringify(Object.keys(images).sort())===JSON.stringify(expected),'Release image inventory must contain the complete application set');
 for(const name of expected)assert(immutable(images[name])&&[`${LOCAL_IMAGE_PREFIX}/${name}:`,`${LOCAL_IMAGE_PREFIX}/${name}@`].some(prefix=>images[name].startsWith(prefix)),'Invalid immutable application image: '+name);
}

export {energyRedisName};

function addNodeEnergy(files,config){
 // Energy remains isolated from ordinary node-local caches.
 const namespace=config.namespace;
 const secret=(name,key)=>({name,valueFrom:{secretKeyRef:{name:'taskforge-energy-redis',key}}});
 // Pre-render the lightweight node-local energy store on every DB-capable
 // node. The pod itself still requires the live full-api label, so the website
 // can enable a prepared node without a second manifest deployment.
 for(const n of config.nodes.filter(n=>n.roles.database)){
  const resources=energyRedisResources(namespace,n.name,'taskforge-energy-redis','password');
  const pod=podOf(resources[0]);
  pin(pod,n.name);
  pod.nodeSelector['taskforge.io/full-api']='true';
  files.infra.push(...resources);
 }
 isolateEnergyRedis(files.infra,namespace);
 const solutions=files.apps.find(o=>o.kind==='DaemonSet'&&o.metadata.name==='solutions-api');
 podOf(solutions).containers[0].env.push({name:'Quotas__Top__Storage',value:'NodeRedis'},
  {name:'Quotas__Tasks__Storage',value:'NodeRedis'},
  {name:'EnergyRedis__Node',valueFrom:{fieldRef:{fieldPath:'spec.nodeName'}}},secret('EnergyRedis__Password','password'));
 // Only the energy-bearing call paths require hard locality. Ordinary result
 // delivery, internal service discovery and compute-only callers retain their
 // existing healthy endpoint routing.
 for(const name of ['solutions-api','tasks-api','execution-api']){
  const api=files.apps.find(o=>o.kind==='DaemonSet'&&o.metadata.name===name);
  api.spec.template.metadata.labels['taskforge.io/node-energy']='true';
  const service=clone(files.apps.find(o=>o.kind==='Service'&&o.metadata.name===name));
  service.metadata.name=name+'-energy';
  service.spec.selector['taskforge.io/node-energy']='true';
  delete service.spec.trafficDistribution;
  service.spec.internalTrafficPolicy='Local';
  files.apps.push(service);
 }
 const appConfig=files.infra.find(o=>o.kind==='ConfigMap'&&o.metadata.name==='taskforge-app-config');
 Object.assign(appConfig.data,{Cluster__NodeLocalEnergy:'true',Services__SolutionsEnergyApi:'http://solutions-api-energy:8080',Services__TasksEnergyApi:'http://tasks-api-energy:8080'});
}

function rebase(value,c,key=''){
 if(Array.isArray(value))return value.map(v=>rebase(v,c,key));
 if(value&&typeof value==='object')return Object.fromEntries(Object.entries(value).map(([k,v])=>[k,rebase(v,c,k)]));
 if(typeof value!=='string'||key==='image')return value;
 return value.replaceAll('taskforge-k3s-lab-db',c.dbNamespace).replaceAll(LOCAL_NAMESPACE,c.namespace)
  .replaceAll('.svc.cluster.local',`.svc.${c.clusterDomain}`)
  .replaceAll('taskforge-lab-observability',`${c.namespace}-observability`);
}
function pin(pod,node){
 pod.nodeSelector={...(pod.nodeSelector||{}),[member]:'true'};
 pod.affinity={...(pod.affinity||{}),nodeAffinity:{requiredDuringSchedulingIgnoredDuringExecution:{nodeSelectorTerms:[{
  matchFields:[{key:'metadata.name',operator:'In',values:[node]}]
 }]}}};
}
function podOf(object){return object.spec?.template?.spec;}
function asDaemonSet(deployment){
 const result=clone(deployment);
 result.kind='DaemonSet';
 delete result.spec.replicas;delete result.spec.strategy;
 result.spec.updateStrategy={type:'RollingUpdate',rollingUpdate:{maxUnavailable:1,maxSurge:0}};
 result.spec.template.spec.nodeSelector={...(result.spec.template.spec.nodeSelector||{}),[member]:'true','taskforge.io/full-api':'true'};
 return result;
}
function namedCompute(deployment,node){
 const d=clone(deployment),base=d.metadata.name;
 d.metadata.name=workloadName(base,node.name);
 d.metadata.labels={...(d.metadata.labels||{}),[owner]:node.name,'taskforge.io/component':base};
 delete d.metadata.labels['taskforge.io/local-runtime'];
 d.spec.selector.matchLabels={...d.spec.selector.matchLabels,[owner]:node.name};
 d.spec.template.metadata.labels={...d.spec.template.metadata.labels,[owner]:node.name};
 d.spec.replicas=node.roles.compute?(node.computeReplicas?.[base]??(base==='image-analyzer'?0:(interactive.has(base)?2:1))):0;
 pin(d.spec.template.spec,node.name);
 d.spec.template.spec.nodeSelector['taskforge.io/compute']='true';
 return d;
}

// Each eligible node owns a disposable cache. The single Service is only
// a DNS/routing abstraction: Local forbids any remote Redis endpoint.
function nodeLocalCache(files,c){
 const namespace=c.namespace, label='taskforge.io/node-cache-redis', app='node-cache-redis';
 files.infra=files.infra.filter(o=>!((o.kind==='Deployment'||o.kind==='Service')&&o.metadata.name==='redis')&&!(o.kind==='PersistentVolumeClaim'&&o.metadata.name==='redis-data'));
 const config=files.infra.find(o=>o.kind==='ConfigMap'&&o.metadata.name==='taskforge-app-config');
 Object.assign(config.data,{Cluster__NodeLocalRedis:'true',Redis__Host:app,
  Cluster__SessionSites:c.nodes.filter(n=>n.roles.database).map(n=>n.name).join(','),
  Cluster__SessionIdentityPeers:`identity-api-nodes.${namespace}.svc.${c.clusterDomain}`});
 // DNS discovery of ready Identity peers. This is used only by rare
 // revocations and remote API fallback, not by normal authentication.
 files.infra.push({apiVersion:'v1',kind:'Service',metadata:{name:'identity-api-nodes',namespace},spec:{
  clusterIP:'None',publishNotReadyAddresses:false,selector:{app:'identity-api'},ports:[{name:'http',port:8080,targetPort:8080}]}});
 for(const api of files.apps.filter(o=>o.kind==='DaemonSet'&&apiNames.has(o.metadata.name)))
  podOf(api).containers[0].env.push({name:'Cluster__SessionSite',valueFrom:{fieldRef:{fieldPath:'spec.nodeName'}}});
 for(const n of c.nodes.filter(n=>n.roles.fullApi||n.roles.compute||n.name===c.storageNode)){
  const [d]=energyRedisResources(namespace,n.name,'taskforge-node-cache-redis','password');
  const name='cache-redis-'+createHash('sha256').update(n.name).digest('hex').slice(0,16);
  d.metadata.name=name;d.spec.selector.matchLabels={app,[owner]:n.name};
  d.spec.template.metadata.labels={app,[owner]:n.name,[label]:'true'};
  // Session generation is security state. Never evict it to make room for cache entries.
  // Ordinary cache writes may fail and fall back to their source.
  pin(podOf(d),n.name);files.infra.push(d);
 }
 files.infra.push({apiVersion:'v1',kind:'Service',metadata:{name:app,namespace},spec:{type:'ClusterIP',internalTrafficPolicy:'Local',selector:{app,[label]:'true'},ports:[{name:'redis',port:6379,targetPort:'redis'}]}});
 for(const name of ['lab-same-namespace-ingress','sandbox-no-external-egress']){
  const p=files.infra.find(o=>o.kind==='NetworkPolicy'&&o.metadata.name===name);
  p.spec.podSelector.matchExpressions.push({key:label,operator:'DoesNotExist'});
 }
 const trusted=files.infra.find(o=>o.kind==='NetworkPolicy'&&o.metadata.name==='sandbox-no-external-egress').spec.podSelector;
 files.infra.push({apiVersion:'networking.k8s.io/v1',kind:'NetworkPolicy',metadata:{name:'node-cache-redis-isolation',namespace},spec:{podSelector:{matchLabels:{[label]:'true'}},policyTypes:['Ingress','Egress'],egress:[],ingress:[{from:[{podSelector:{matchExpressions:[...trusted.matchExpressions,{key:'app',operator:'In',values:[...apiNames,'rating-worker','execution-worker']}]}}],ports:[{protocol:'TCP',port:6379}]}]}});
 // Replace only Redis credentials. Keep broker/storage/JWT keys unchanged;
 // their controllers must not roll because of a cache replacement.
 for(const obj of [...files.infra,...files.jobs,...files.apps,...files.web]){
  const pod=podOf(obj);if(!pod)continue;
  for(const container of [...pod.containers,...(pod.initContainers||[])]){
   if(container.envFrom?.some(e=>e.secretRef?.name==='taskforge-app-secrets'))
    container.envFrom.push({secretRef:{name:'taskforge-node-cache-redis'}});
   for(const e of container.env||[]){
    const ref=e.valueFrom?.secretKeyRef;
    if(ref?.name==='taskforge-app-secrets'&&['ConnectionStrings__Redis','Redis__ConnectionString','REDIS_PASSWORD'].includes(ref.key))ref.name='taskforge-node-cache-redis';
   }
  }
 }
}


// Independent complete object stores. The original controller and claim keep
// their names: the existing data is not moved, deleted, or replaced.
export const fileStoreLabel='taskforge.io/file-store';
export const fileControlLabel='taskforge.io/file-control';
export const fileStoreName=(c,node)=>!c.nodeScopedFileStores&&node===c.storageNode?'seaweedfs':`seaweedfs-${createHash('sha256').update(node).digest('hex').slice(0,16)}`;
export const filePeerName=node=>`seaweedfs-peer-${createHash('sha256').update(node).digest('hex').slice(0,16)}`;
export const fileSyncName=(a,b)=>`seaweedfs-sync-${createHash('sha256').update([a,b].sort().join('\n')).digest('hex').slice(0,16)}`;
export const fileNodes=c=>(c.fileStoreNodes??c.nodes.filter(n=>n.roles.fullApi||n.name===c.storageNode).map(n=>n.name)).slice().sort();
export function fileSyncArgs(a,b,bucket){
 return ['-logtostderr=true','filer.sync',`-a=${a}:8888.18888`,`-b=${b}:8888.18888`,
  `-a.path=/buckets/${bucket}`,`-b.path=/buckets/${bucket}`,'-a.filerProxy','-b.filerProxy',
  '-a.replication=000','-b.replication=000','-concurrency=1','-chunkConcurrency=2','-metricsPort=9327'];
}
// Native filer.sync logs can contain object names and even metadata payloads.
// Retain progress/error categories, but never send those payloads to Pod logs.
// A FIFO avoids losing the native process exit status in a shell pipeline.
export const fileSyncCommand=`set -eu
fifo=/tmp/taskforge-sync-log
rm -f "$fifo"
mkfifo "$fifo"
awk '
 /start sync / { print "TFSTORE sync_subscription"; fflush(); next }
 /setOffset from timestamp/ { print "TFSTORE sync_bootstrap_offset"; fflush(); next }
 /(^E[0-9]|^F[0-9]|sync from .*:|error)/ { if (++errors == 1 || errors % 100 == 0) { print "TFSTORE sync_errors=" errors; fflush() } }
' < "$fifo" &
logger=$!
weed "$@" > "$fifo" 2>&1 &
worker=$!
trap 'kill -TERM "$worker" 2>/dev/null || true; wait "$worker" || true; wait "$logger" || true; exit 0' TERM INT
echo "TFSTORE sync_started"
rc=0
wait "$worker" || rc=$?
wait "$logger" || true
echo "TFSTORE sync_exit=$rc"
exit "$rc"`;
function nodeLocalFiles(files,c){
 const ns=c.namespace, nodes=fileNodes(c);
 const base=files.infra.find(o=>o.kind==='Deployment'&&o.metadata.name==='seaweedfs');
 const claim=files.infra.find(o=>o.kind==='PersistentVolumeClaim'&&o.metadata.name==='seaweedfs-data');
 const client=files.infra.find(o=>o.kind==='Service'&&o.metadata.name==='seaweedfs');
 const cfg=files.infra.find(o=>o.kind==='ConfigMap'&&o.metadata.name==='taskforge-app-config');
 const bucket=cfg.data.S3__Bucket;
 assert(base&&claim&&client&&bucket,'Expected original object store inventory');
 const original=clone(base);
 const scope={matchLabels:{[fileStoreLabel]:'true'}};
 const control=value=>({matchLabels:{[fileControlLabel]:value}});
 const tcp=(...ports)=>ports.map(port=>({protocol:'TCP',port}));
 const dnsEgress={to:[{namespaceSelector:{matchLabels:{'kubernetes.io/metadata.name':'kube-system'}}}],ports:[{protocol:'UDP',port:53},{protocol:'TCP',port:53}]};
 for(const n of nodes){
  const name=fileStoreName(c,n), store=name==='seaweedfs'?base:clone(original);
  if(store!==base){
   store.metadata.name=name;store.spec.selector.matchLabels={app:name};
   store.spec.template.metadata.labels={app:name};
   podOf(store).volumes[0].persistentVolumeClaim.claimName=name+'-data';
   const pvc=clone(claim);pvc.metadata.name=name+'-data';files.infra.push(pvc,store);
  }
  store.metadata.labels={...(store.metadata.labels||{}),[owner]:n,[fileStoreLabel]:'true'};
  Object.assign(store.spec.template.metadata.labels,{[owner]:n,[fileStoreLabel]:'true'});
  pin(podOf(store),n);
  const container=podOf(store).containers[0];
  container.name='seaweedfs';
  container.args.push('-filer.port=8888','-filer.port.grpc=18888','-s3.port=8333','-master.telemetry=false');
  container.ports.push({name:'filer-http',containerPort:8888},{name:'filer-grpc',containerPort:18888});
  files.infra.push({apiVersion:'v1',kind:'Service',metadata:{name:filePeerName(n),namespace:ns,labels:{[fileStoreLabel]:'true',[owner]:n}},
   spec:{type:'ClusterIP',selector:{[fileStoreLabel]:'true',[owner]:n},ports:[{name:'s3',port:8333,targetPort:8333},{name:'filer-http',port:8888,targetPort:8888},{name:'filer-grpc',port:18888,targetPort:18888}]}});
 }
 // This is the ordinary application entry point. Peer endpoints are explicit
 // and are used only for replication, verification and read-on-miss.
 if(c.nodeScopedFileStores)files.infra=files.infra.filter(o=>o!==base&&o!==claim);
 client.spec.selector=scope.matchLabels;
 client.spec.internalTrafficPolicy='Local';
 delete client.spec.trafficDistribution;
 cfg.data.S3__NodeLocal='true';
 nodes.forEach((n,i)=>{
  cfg.data[`S3__ReplicaEndpoints__${i}__Site`]=n;
  cfg.data[`S3__ReplicaEndpoints__${i}__Url`]=`http://${filePeerName(n)}.${ns}.svc.${c.clusterDomain}:8333`;
 });
 for(let i=0;i<nodes.length;i++)for(let j=i+1;j<nodes.length;j++){
  const a=nodes[i],b=nodes[j],name=fileSyncName(a,b);
  const pod={automountServiceAccountToken:false,terminationGracePeriodSeconds:60,
   containers:[{name:'sync',image:podOf(base).containers[0].image,
    command:['/bin/sh','-ec'],args:[fileSyncCommand,'sync',...fileSyncArgs(`${filePeerName(a)}.${ns}.svc.${c.clusterDomain}`,`${filePeerName(b)}.${ns}.svc.${c.clusterDomain}`,bucket)],
    ports:[{name:'metrics',containerPort:9327}],resources:{requests:{cpu:'25m',memory:'32Mi'},limits:{memory:'256Mi'}},
    securityContext:{runAsNonRoot:true,runAsUser:65534,runAsGroup:65534,allowPrivilegeEscalation:false,readOnlyRootFilesystem:true,capabilities:{drop:['ALL']},seccompProfile:{type:'RuntimeDefault'}},
    volumeMounts:[{name:'tmp',mountPath:'/tmp'}]}],volumes:[{name:'tmp',emptyDir:{sizeLimit:'32Mi'}}]};
  pin(pod,a);
  files.infra.push({apiVersion:'apps/v1',kind:'Deployment',metadata:{name,namespace:ns,labels:{[fileControlLabel]:'sync'}},
   spec:{replicas:1,strategy:{type:'Recreate'},selector:{matchLabels:{app:name}},template:{metadata:{labels:{app:name,[fileControlLabel]:'sync'}},spec:pod}}});
 }
 // Broad application rules must never grant access to native, unauthenticated
 // filer or volume protocols. Only dedicated replication Pods can use filer.
 const trusted=clone(files.infra.find(o=>o.kind==='NetworkPolicy'&&o.metadata.name==='seaweedfs-s3-only').spec.ingress[0].from[0].podSelector);
 for(const name of ['lab-same-namespace-ingress','sandbox-no-external-egress']){
  const p=files.infra.find(o=>o.kind==='NetworkPolicy'&&o.metadata.name===name);
  p.spec.podSelector.matchExpressions.push({key:fileStoreLabel,operator:'DoesNotExist'},{key:fileControlLabel,operator:'DoesNotExist'});
 }
 const policy=(name,selector,spec)=>({apiVersion:'networking.k8s.io/v1',kind:'NetworkPolicy',metadata:{name,namespace:ns,labels:{[fileControlLabel]:'policy'}},spec:{podSelector:selector,policyTypes:['Ingress','Egress'],...spec}});
 files.infra.push(
  policy('file-store-isolation',scope,{ingress:[{from:[{podSelector:trusted},{podSelector:control('audit')}],ports:tcp(8333)},
   {from:[{podSelector:control('sync')}],ports:tcp(8888,18888)}],egress:[dnsEgress]}),
  policy('file-sync-isolation',control('sync'),{ingress:[],egress:[{to:[{podSelector:scope}],ports:tcp(8888,18888)},dnsEgress]}),
  policy('file-audit-isolation',control('audit'),{ingress:[],egress:[{to:[{podSelector:scope}],ports:tcp(8333)},dnsEgress]}));
}

function configuredGateway(source, publicUrl, trustedProxyCidrs=[]){
 const origin=new URL(publicUrl),https=origin.protocol==='https:',port=origin.port||(https?'443':'80');
 // The public origin is operator configuration, never a request-supplied
 // forwarding header. This works behind TLS termination and over loopback HTTP.
 if(trustedProxyCidrs.length){
  const trusted=trustedProxyCidrs.map(cidr=>`  set_real_ip_from ${cidr};`).join('\n');
  source=source.replace('  server_name _;',`  server_name _;\n${trusted}\n  real_ip_header X-Forwarded-For;\n  real_ip_recursive off;`);
 }
 const map=(name,value)=>`map $host ${name} {\n  default "${value}";\n}`;
 return source.replace('# One-node K3s direct HTTP edge. Never trust client-supplied forwarding headers.',
   '# Single-cluster edge. Public origin comes from cluster.json, never forwarding headers.')
  .replace(/map \$http_host \$tf_public_host \{[\s\S]*?\n\}/,map('$tf_public_host',origin.host))
  .replace(/map \$scheme \$tf_default_port \{[\s\S]*?\n\}/,map('$tf_default_port',port))
  .replace(/map \$http_host \$tf_public_port \{[\s\S]*?\n\}/,map('$tf_public_port',port))
  .replace(/map \$scheme \$tf_forwarded_ssl \{[\s\S]*?\n\}/,map('$tf_forwarded_ssl',https?'on':'off'))
  .replaceAll('proxy_set_header X-Forwarded-Proto $scheme;',`proxy_set_header X-Forwarded-Proto ${https?'https':'http'};`)
  .replaceAll('proxy_set_header X-TaskForge-Site "";', 'proxy_set_header X-TaskForge-Site "__TF_SESSION_SITE__";');
}

// HostPort is bound to the exact VPN address on each physical node, not to
// a public interface or a cluster-wide Service. Keep the existing gateway
// routing/security template and give each edge its own fixed browser origin.
export function vpnGateway(source, node, port){
 const authority=`${node.vpnAddress}:${port}`;
 const guard=`map $http_host $tf_vpn_host {
  default 0;
  "${authority}" 1;
}
map "$tf_vpn_host:$uri" $tf_vpn_reject {
  default 1;
  "~^1:" 0;
  "0:/health/gateway" 0;
}
`;
 return guard+configuredGateway(source,`http://${authority}`).replaceAll('__TF_SESSION_SITE__',node.name)
  .replace('server {',`server {
  if ($tf_vpn_reject) { return 403; }
  add_header X-TaskForge-Gateway-Node "${node.name}" always;`)
  .replace('TFDBG GATEWAY request_id=', `TFDBG GATEWAY gateway_node=${node.name} request_id=`);
}

export function buildClusterManifests(config,imageMap){
 validateClusterOptions(config,imageMap);
 const fullApiNodes=config.nodes.filter(n=>n.roles.fullApi);
 const supportBotPrimary=config.supportBotPrimaryNode??(fullApiNodes.find(n=>n.name==='taskforge-176')?.name??fullApiNodes[0].name);
 // The same builder supplies split RSA secrets, deny-egress student runtimes,
 // immutable SQL profiles, fixed HTTP endpoints and normal Kubernetes Services.
 const files=rebase(buildLocalManifests('all-api',config.apiAccess,config.sqlImages,null,undefined,false),config);
 files.profile='single-cluster';
 const minecraftEnabled=config.minecraftEnabled===true;
 // Keep service and DB inventory intact; only pause the Minecraft workload.
 // Pruning removes the retired DaemonSet, not its database or credentials.
 if(!minecraftEnabled){
  files.apps=files.apps.filter(o=>!(o.kind==='Deployment'&&o.metadata.name==='minecraft-api'));
  files.jobs=files.jobs.filter(o=>o.metadata.name!=='migrate-minecraft-api-lab1');
 }
 files.dbNames=DATABASE_SERVICES.map(service=>'taskforge_k3s_'+service.name.replace(/-api$/,''));
 const ns=files.infra.find(x=>x.kind==='Namespace');ns.metadata.labels={'taskforge.io/use':'k3s-v2','taskforge.io/cluster':config.clusterName};
 ns.metadata.annotations={'taskforge.io/cluster-id':config.clusterId};
 const appConfig=files.infra.find(x=>x.kind==='ConfigMap'&&x.metadata.name==='taskforge-app-config');
 const pgEdgeDatabase=config.database?.engine==='pgedge';
 Object.assign(appConfig.data,{ASPNETCORE_ENVIRONMENT:'Production',TASKFORGE_DEBUG_LOGS:'1',Database__RequirePgEdge:String(pgEdgeDatabase),Database__LocalIdentityReadEnabled:String(pgEdgeDatabase),AdminDirectory__MinecraftEnabled:String(minecraftEnabled),Cluster__Namespace:config.namespace,
  KubernetesTelemetry__Namespace:config.namespace,KubernetesTelemetry__DatabaseNamespace:config.dbNamespace,KubernetesTelemetry__ClusterName:config.clusterName,
  KubernetesTelemetry__ClusterId:config.clusterId,KubernetesTelemetry__DatabaseClusterPrefix:config.database.appName,
  KubernetesTelemetry__DatabaseEngine:config.database.engine,
  S3__PublicEndpoint:config.publicUrl.replace(/\/$/,''),Jwt__Issuer:`TaskForge/${config.clusterName}`,Jwt__Audience:`TaskForge/${config.clusterName}`});
 if(pgEdgeDatabase){
  const appEgress=files.infra.find(x=>x.kind==='NetworkPolicy'&&x.metadata.name==='sandbox-no-external-egress');
  assert(appEgress,'Missing application egress policy');
  // The shared runtime template has no pgEdge database egress by default.
  // Permit only
  // application database consumers to reach the isolated DB namespace on 5432.
  appEgress.spec.egress=appEgress.spec.egress.filter(rule=>
   !(rule.ports||[]).some(port=>port.protocol==='TCP'&&port.port===5433));
  files.infra.push({apiVersion:'networking.k8s.io/v1',kind:'NetworkPolicy',
   metadata:{name:'pgedge-application-egress',namespace:config.namespace},
   spec:{podSelector:{matchExpressions:[{key:'app',operator:'In',values:[...apiNames,'rating-worker']}]},
    policyTypes:['Egress'],egress:[{to:[{namespaceSelector:{matchLabels:{'kubernetes.io/metadata.name':config.dbNamespace}}}],
     ports:[{protocol:'TCP',port:5432}]}]}});
 }
 files.apps=files.apps.flatMap(obj=>{
  if(obj.kind!=='Deployment')return [obj];
  if(apiNames.has(obj.metadata.name))return [asDaemonSet(obj)];
  if(computeNames.has(obj.metadata.name)||sqlEngineNames.has(obj.metadata.name))return config.nodes.map(n=>namedCompute(obj,n));
  if(obj.metadata.name==='support-bot'){
   const item=clone(obj),pod=podOf(item);
   pod.nodeSelector={...(pod.nodeSelector||{}),[member]:'true','taskforge.io/full-api':'true'};
   pod.affinity={...(pod.affinity||{}),nodeAffinity:{...(pod.affinity?.nodeAffinity||{}),preferredDuringSchedulingIgnoredDuringExecution:[
    ...((pod.affinity?.nodeAffinity?.preferredDuringSchedulingIgnoredDuringExecution)||[]),
    {weight:100,preference:{matchFields:[{key:'metadata.name',operator:'In',values:[supportBotPrimary]}]}}
   ]}};
   return [item];
  }
  // Rating projects one durable stream; its existing singleton semantics stay.
  const item=clone(obj);pin(podOf(item),config.storageNode);return [item];
 });
 // Keep the bot's token isolated from every application pod. Telegram uses
 // dynamic public addresses, so outbound HTTPS is limited to public IP space.
 const broadIngress=files.infra.find(o=>o.kind==='NetworkPolicy'&&o.metadata.name==='lab-same-namespace-ingress');
 assert(broadIngress,'Missing same-namespace ingress policy');
 broadIngress.spec.podSelector.matchExpressions=[...(broadIngress.spec.podSelector.matchExpressions||[]),
  {key:'app',operator:'NotIn',values:['support-bot']}];
 const broadEgress=files.infra.find(o=>o.kind==='NetworkPolicy'&&o.metadata.name==='sandbox-no-external-egress');
 assert(broadEgress,'Missing same-namespace egress policy');
 broadEgress.spec.podSelector.matchExpressions=[...(broadEgress.spec.podSelector.matchExpressions||[]),
  {key:'app',operator:'NotIn',values:['support-bot']}];
 const supportBotEgress={apiVersion:'networking.k8s.io/v1',kind:'NetworkPolicy',metadata:{name:'support-bot-egress',namespace:config.namespace},
  spec:{podSelector:{matchLabels:{app:'support-bot'}},policyTypes:['Egress'],egress:[
   {to:[{podSelector:{matchExpressions:[{key:'app',operator:'In',values:['identity-api','support-api']}]}}],ports:[{protocol:'TCP',port:8080}]},
   {to:[{podSelector:{matchLabels:{app:'node-cache-redis','taskforge.io/node-cache-redis':'true'}}}],ports:[{protocol:'TCP',port:6379}]},
   {to:[{namespaceSelector:{matchLabels:{'kubernetes.io/metadata.name':'kube-system'}}}],ports:[{protocol:'UDP',port:53},{protocol:'TCP',port:53}]},
   {to:[{ipBlock:{cidr:'0.0.0.0/0',except:['10.0.0.0/8','172.16.0.0/12','192.168.0.0/16']}}],ports:[{protocol:'TCP',port:443}]}
  ]}};
 files.infra.push(supportBotEgress,{apiVersion:'networking.k8s.io/v1',kind:'NetworkPolicy',metadata:{name:'support-bot-ingress',namespace:config.namespace},
  spec:{podSelector:{matchLabels:{app:'support-bot'}},policyTypes:['Ingress'],ingress:[{from:[{podSelector:{matchExpressions:[
   {key:'app',operator:'In',values:['identity-api','browser-api','observability-api']}
  ]}}],ports:[{protocol:'TCP',port:8080}]}]}});
 if(minecraftEnabled){
  const minecraftNode=config.nodes.find(item=>item.name===config.minecraftServerNode);
  assert(minecraftNode,'Minecraft is enabled but minecraftServerNode is missing');
  assert(isIP(minecraftNode.vpnAddress)===4 && privateIpv4Cidr(minecraftNode.vpnAddress+'/32'),
   'Minecraft needs a private IPv4 address on minecraftServerNode');
  const minecraftApi=files.apps.find(item=>item.kind==='DaemonSet'&&item.metadata.name==='minecraft-api');
  assert(minecraftApi,'Minecraft API DaemonSet is missing');
  const container=podOf(minecraftApi).containers[0];
  container.envFrom.push({secretRef:{name:'taskforge-minecraft-secrets'}});
  const webhookBase=`http://${minecraftNode.vpnAddress}:25566`;
  container.env.push({name:'MINECRAFT_WEBHOOK_BASE_URL',value:webhookBase},
   {name:'MINECRAFT_HEALTH_URL',value:`${webhookBase}/health`});
  files.infra.push({apiVersion:'networking.k8s.io/v1',kind:'NetworkPolicy',
   metadata:{name:'minecraft-api-to-server',namespace:config.namespace},
   spec:{podSelector:{matchLabels:{app:'minecraft-api'}},policyTypes:['Egress'],egress:[{
    to:[{ipBlock:{cidr:`${minecraftNode.vpnAddress}/32`}}],ports:[{protocol:'TCP',port:25566}]}]}});
 }
 // Host-node metrics are reachable only at configured VPN addresses.
 const hostMetricsRules=config.nodes.filter(n=>isIP(n.vpnAddress)===4 && /^(?:10\.|172\.(?:1[6-9]|2[0-9]|3[01])\.|192\.168\.)/.test(n.vpnAddress)).map(n=>
  ({to:[{ipBlock:{cidr:`${n.vpnAddress}/32`}}],ports:[{protocol:'TCP',port:9100}]}));
 files.infra.push({apiVersion:'networking.k8s.io/v1',kind:'NetworkPolicy',metadata:{name:'observability-host-node-metrics',namespace:config.namespace},spec:{podSelector:{matchLabels:{app:'observability-api'}},policyTypes:['Egress'],egress:hostMetricsRules}});
 const nodeExporter=files.apps.find(o=>o.kind==='DaemonSet'&&o.metadata.name==='node-exporter');
 if(nodeExporter){
  const templatePath=path.resolve(path.dirname(fileURLToPath(import.meta.url)),'runtime/node-agent-pod.json');
  const raw=fs.readFileSync(templatePath,'utf8'), expected=JSON.parse(raw), pod=podOf(nodeExporter);
  const actual=Object.fromEntries(Object.keys(expected).map(key=>[key,pod[key]]));
  assert(JSON.stringify(actual)===JSON.stringify(expected),'Node agent updater template differs from rendered Pod');
  nodeExporter.spec.template.metadata.annotations={...(nodeExporter.spec.template.metadata.annotations||{}),
   'taskforge.io/node-agent-template':createHash('sha256').update(raw).digest('hex')};
 }
 const nodeAgentPolicy=files.infra.find(o=>o.kind==='NetworkPolicy'&&o.metadata.name==='node-exporter-isolation');
 if(nodeAgentPolicy){
  const apiPolicy=files.infra.find(o=>o.kind==='NetworkPolicy'&&o.metadata.name==='observability-local-kube-api');
  nodeAgentPolicy.spec.egress=[
   ...config.nodes.filter(n=>n.enabled!==false&&n.roles.controlPlane&&isIP(n.vpnAddress)===4)
    .map(n=>({to:[{ipBlock:{cidr:`${n.vpnAddress}/32`}}],ports:[{protocol:'TCP',port:2379}]})),
   ...(apiPolicy?clone(apiPolicy.spec.egress):[]),
   {to:[{namespaceSelector:{matchLabels:{'kubernetes.io/metadata.name':'kube-system'}}}],ports:[{protocol:'UDP',port:53},{protocol:'TCP',port:53}]}
  ];
 }
 const appConfigHash=createHash('sha256').update(JSON.stringify(appConfig.data)).digest('hex');
 for(const obj of files.apps.filter(item=>['Deployment','DaemonSet'].includes(item.kind))){
  obj.spec.template.metadata.annotations={...(obj.spec.template.metadata.annotations||{}),
   'taskforge.io/app-config-sha256':appConfigHash};
 }
 files.web=files.web.map(obj=>obj.kind==='Deployment'?asDaemonSet(obj):obj);
 // APIs exist on every full-API node. Avoid routing a local hop through another
 // country, but retain healthy remote endpoints on rollout/node loss and for
 // compute-only nodes. Headless runner pools keep explicit reservation routing.
 for(const service of [...files.apps,...files.web]){
  if(service.kind==='Service' && service.spec.clusterIP!=='None' &&
    (apiNames.has(service.metadata.name) || computeNames.has(service.metadata.name) || service.metadata.name==='support-bot' ||
     ['front','local-gateway'].includes(service.metadata.name)))
   {
    service.spec.trafficDistribution='PreferSameNode';
    // Explicit Cluster policy enables native same-node hints with failover.
    // Energy Services are created separately with hard Local and no fallback.
    service.spec.internalTrafficPolicy='Cluster';
   }
 }
 for(const obj of files.infra)if(podOf(obj))pin(podOf(obj),config.storageNode);
 if(pgEdgeDatabase){
  const localHost=`${config.database.appName}-$(TASKFORGE_NODE_NAME)-rw.${config.dbNamespace}.svc.${config.clusterDomain}`;
  const writerHost=`${config.database.appName}-${config.storageNode}-rw.${config.dbNamespace}.svc.${config.clusterDomain}`;
  for(const object of [...files.jobs,...files.apps]){
   const pod=podOf(object);if(!pod)continue;
   for(const container of [...(pod.initContainers||[]),...(pod.containers||[])]){
    const usesTaskForgeDatabase=(container.env||[]).some(e=>e.name==='ConnectionStrings__DefaultConnection');
    if(!usesTaskForgeDatabase)continue;
    container.env=[...(container.env||[]),
     {name:'TASKFORGE_NODE_NAME',valueFrom:{fieldRef:{fieldPath:'spec.nodeName'}}},
     {name:'Database__LocalHost',value:localHost}];
    if(object.kind==='DaemonSet'&&object.metadata.name==='execution-api')
     container.env.push({name:'Database__WriterHost',value:writerHost});
   }
  }
 }
 addNodeEnergy(files,config);
 nodeLocalCache(files,config);
 const cachePolicy=files.infra.find(o=>o.kind==='NetworkPolicy'&&o.metadata.name==='node-cache-redis-isolation');
 assert(cachePolicy,'Missing node-local Redis isolation policy');
 cachePolicy.spec.ingress[0].from.push({podSelector:{matchLabels:{app:'support-bot'}}});
 if(config.rabbitmqClaim){
  const broker=files.infra.find(o=>o.kind==='Deployment'&&o.metadata.name==='rabbitmq');
  const pvc=files.infra.find(o=>o.kind==='PersistentVolumeClaim'&&o.metadata.name==='rabbitmq-data');
  const data=podOf(broker).volumes.find(v=>v.persistentVolumeClaim?.claimName==='rabbitmq-data');
  assert(pvc&&data,'Missing RabbitMQ storage');
  pvc.metadata.name=config.rabbitmqClaim;
  data.persistentVolumeClaim.claimName=config.rabbitmqClaim;
 }
 nodeLocalFiles(files,config);
 const gateway=files.web.find(x=>x.kind==='DaemonSet'&&x.metadata.name==='local-gateway');
 const gatewayConfig=files.web.find(x=>x.kind==='ConfigMap'&&x.metadata.name==='local-gateway-config');
 const rawSite=rebase(renderGatewayConfig(minecraftEnabled,true),config);
 const site=configuredGateway(rawSite,config.publicUrl,config.publicEdge?
  ['__EDGE_HOST__/32','__EDGE_BRIDGE__/32']:(config.gatewayProxyCidrs||[]));
 // The ordinary gateway DaemonSet uses its own node identity from the
 // Downward API. VPN gateways render the same header as a fixed literal.
 const gatewayContainer=podOf(gateway).containers[0];
 gatewayContainer.env=[...(gatewayContainer.env||[]),{name:'TASKFORGE_SESSION_SITE',valueFrom:{fieldRef:{fieldPath:'spec.nodeName'}}}];
 gatewayContainer.args[0]=gatewayContainer.args[0].replace('sed "s/__DNS__/$DNS/g"',
  'case "$TASKFORGE_SESSION_SITE" in \'\'|*[!a-z0-9-]*) exit 1 ;; esac; sed "s/__DNS__/$DNS/g; s/__TF_SESSION_SITE__/$TASKFORGE_SESSION_SITE/g"');
 if(config.publicEdge){
  configureLocalGateway(files,gatewayContainer);
  gatewayConfig.metadata.name='local-gateway-config-auto';
  podOf(gateway).volumes.find(v=>v.name==='gateway-config').configMap.name=gatewayConfig.metadata.name;
 }
 gatewayConfig.data['site.conf']=site;
 gateway.spec.template.metadata.annotations['taskforge.io/gateway-config-sha256']=createHash('sha256').update(site).digest('hex');
 if(config.gatewayVpnPort!==undefined){
  // Distinct ConfigMaps leave existing gateways valid until the new ones are
  // ready. Each new controller has its own node pin and selector.
  files.web=files.web.filter(o=>o!==gateway&&o!==gatewayConfig);
  for(const node of config.nodes.filter(n=>n.roles.fullApi)){
   const edge=clone(gateway),cm=clone(gatewayConfig);
   edge.metadata.name=workloadName('local-gateway',node.name);
   edge.metadata.labels={...(edge.metadata.labels||{}),[owner]:node.name,'taskforge.io/component':'local-gateway'};
   edge.spec.selector.matchLabels[owner]=node.name;
   edge.spec.template.metadata.labels[owner]=node.name;
   pin(podOf(edge),node.name);
   const port=podOf(edge).containers[0].ports.find(p=>p.name==='http');
   port.hostIP=node.vpnAddress;port.hostPort=config.gatewayVpnPort;
   cm.metadata.name=workloadName('local-gateway-config',node.name);
   cm.data['site.conf']=vpnGateway(rawSite,node,config.gatewayVpnPort);
   podOf(edge).volumes.find(v=>v.name==='gateway-config').configMap.name=cm.metadata.name;
   edge.spec.template.metadata.annotations['taskforge.io/gateway-config-sha256']=createHash('sha256').update(cm.data['site.conf']).digest('hex');
   files.web.push(cm,edge);
  }
  files.infra.push({apiVersion:'networking.k8s.io/v1',kind:'NetworkPolicy',metadata:{name:'gateway-vpn-ingress',namespace:config.namespace},
   spec:{podSelector:{matchLabels:{app:'local-gateway'}},policyTypes:['Ingress'],ingress:[{from:config.nodes.map(n=>({ipBlock:{cidr:n.vpnAddress+'/32'}})),ports:[{protocol:'TCP',port:8080}]}]}});
 }
 // Explicit public ingress is opt-in. The default is reachable by port-forward only.
 // If enabled, NodePort sends users only to the local full-API node's gateway.
 if(config.gatewayNodePort!==undefined){
  assert(Number.isInteger(config.gatewayNodePort)&&config.gatewayNodePort>=30000&&config.gatewayNodePort<=32767,'Invalid gatewayNodePort');
  const service=files.web.find(x=>x.kind==='Service'&&x.metadata.name==='local-gateway');
  service.spec.type='NodePort';service.spec.externalTrafficPolicy='Local';service.spec.ports[0].nodePort=config.gatewayNodePort;
  const allowed=[...new Set([...config.nodes.filter(n=>n.roles.fullApi).map(n=>n.vpnAddress+'/32'),...(config.gatewayProxyCidrs||[])])];
  files.infra.push({apiVersion:'networking.k8s.io/v1',kind:'NetworkPolicy',metadata:{name:'gateway-http-ingress',namespace:config.namespace},
   spec:{podSelector:{matchLabels:{app:'local-gateway'}},policyTypes:['Ingress'],ingress:[{from:allowed.map(cidr=>({ipBlock:{cidr}})),ports:[{protocol:'TCP',port:8080}]}]}});
 }
 // Observability sees local Pods, storage claims and (only for pgEdge) CNPG
 // Cluster resources. Only the pgEdge profile queries the CNPG CRD.
 const rolloutWorkloadNames=[...files.infra,...files.apps,...files.web]
  .filter(o=>o.metadata.namespace===config.namespace&&['Deployment','DaemonSet','StatefulSet'].includes(o.kind))
  .map(o=>o.metadata.name).sort();
 const computeWorkloadNames=config.nodes.flatMap(n=>EXECUTION_IMAGES.map(base=>workloadName(base,n.name))).sort();
 for(const r of files.infra.filter(r=>r.kind==='Role'&&r.metadata.name.endsWith('observability-read'))){
  for(const rule of r.rules){
   if(rule.apiGroups.includes('apps')&&!rule.resources.includes('daemonsets'))rule.resources.push('daemonsets');
   if(rule.apiGroups.includes('')&&rule.resources.includes('pods')&&!rule.resources.includes('persistentvolumeclaims'))rule.resources.push('persistentvolumeclaims');
  }
  // The SuperAdmin API may enqueue and inspect a short-lived updater Job. Its
  // dedicated ServiceAccount owns the actual application rollout permissions.
  if(r.metadata.namespace===config.namespace){
   r.rules.push({apiGroups:['batch'],resources:['jobs'],verbs:['get','list','create']});
   r.rules.push({apiGroups:['apps'],resources:['deployments'],resourceNames:computeWorkloadNames,verbs:['patch']});
  }
  if(pgEdgeDatabase&&r.metadata.namespace===config.dbNamespace)r.rules.push({apiGroups:['postgresql.cnpg.io'],resources:['clusters'],verbs:['get','list']});
 }
 const observabilityAccount=`${config.namespace}-observability`;
 const nodeRole=`${config.namespace}-cluster-node-roles`;
 files.infra.push(
  {apiVersion:'rbac.authorization.k8s.io/v1',kind:'ClusterRole',metadata:{name:nodeRole},rules:[
   {apiGroups:[''],resources:['nodes'],resourceNames:config.nodes.map(n=>n.name).sort(),verbs:['get','patch']}
  ]},
  {apiVersion:'rbac.authorization.k8s.io/v1',kind:'ClusterRoleBinding',metadata:{name:nodeRole},roleRef:{apiGroup:'rbac.authorization.k8s.io',kind:'ClusterRole',name:nodeRole},subjects:[{kind:'ServiceAccount',name:observabilityAccount,namespace:config.namespace}]}
 );
 const updaterAccount='taskforge-cluster-updater';
 const updaterRole=`${config.namespace}-cluster-updater`;
 const observabilityApiPolicy=files.infra.find(o=>o.kind==='NetworkPolicy'&&o.metadata.name==='observability-local-kube-api');
 assert(observabilityApiPolicy,'Missing exact local Kubernetes API egress policy');
 files.infra.push(
  {apiVersion:'v1',kind:'ServiceAccount',metadata:{name:updaterAccount,namespace:config.namespace},automountServiceAccountToken:false},
  {apiVersion:'rbac.authorization.k8s.io/v1',kind:'Role',metadata:{name:updaterRole,namespace:config.namespace},rules:[
   {apiGroups:['apps'],resources:['deployments','statefulsets','daemonsets'],verbs:['get','list']},
   ...(rolloutWorkloadNames.length?[{apiGroups:['apps'],resources:['deployments','statefulsets','daemonsets'],resourceNames:rolloutWorkloadNames,verbs:['patch']}]:[]),
   {apiGroups:['batch'],resources:['jobs'],verbs:['get','list','create','patch']},
   {apiGroups:[''],resources:['serviceaccounts'],resourceNames:['taskforge-node-agent'],verbs:['get']},
   {apiGroups:[''],resources:['secrets'],resourceNames:['taskforge-host-node-metrics'],verbs:['get']},
   {apiGroups:['rbac.authorization.k8s.io'],resources:['roles','rolebindings'],resourceNames:['taskforge-node-agent-etcd'],verbs:['get']},
   {apiGroups:['coordination.k8s.io'],resources:['leases'],resourceNames:['taskforge-etcd-operation'],verbs:['get']},
   {apiGroups:['networking.k8s.io'],resources:['networkpolicies'],resourceNames:['node-exporter-isolation'],verbs:['get']},
   {apiGroups:['networking.k8s.io'],resources:['networkpolicies'],resourceNames:['node-exporter-isolation'],verbs:['patch']}
  ]},
  {apiVersion:'rbac.authorization.k8s.io/v1',kind:'RoleBinding',metadata:{name:updaterRole,namespace:config.namespace},roleRef:{apiGroup:'rbac.authorization.k8s.io',kind:'Role',name:updaterRole},subjects:[{kind:'ServiceAccount',name:updaterAccount,namespace:config.namespace}]},
  {apiVersion:'rbac.authorization.k8s.io/v1',kind:'ClusterRole',metadata:{name:`${config.namespace}-updater-nodes`},
   rules:[{apiGroups:[''],resources:['nodes'],verbs:['get','list']},
    {apiGroups:['rbac.authorization.k8s.io'],resources:['clusterroles','clusterrolebindings'],resourceNames:['taskforge-node-agent-nodes'],verbs:['get']}]},
  {apiVersion:'rbac.authorization.k8s.io/v1',kind:'ClusterRoleBinding',metadata:{name:`${config.namespace}-updater-nodes`},
   roleRef:{apiGroup:'rbac.authorization.k8s.io',kind:'ClusterRole',name:`${config.namespace}-updater-nodes`},
   subjects:[{kind:'ServiceAccount',name:updaterAccount,namespace:config.namespace}]},
  {apiVersion:'networking.k8s.io/v1',kind:'NetworkPolicy',metadata:{name:'cluster-updater-local-kube-api',namespace:config.namespace},
   spec:{podSelector:{matchLabels:{'taskforge.io/cluster-update':'true'}},policyTypes:['Egress'],egress:clone(observabilityApiPolicy.spec.egress)}}
 );
 for(const job of files.jobs){
  job.metadata.name=job.metadata.name.replace(/-lab1$/,`-${config.releaseId}`);
  job.spec.template.spec.nodeSelector={[member]:'true','taskforge.io/full-api':'true'};
 }
 files.web.push(...publicEdgeResources(config));
 for(const object of [...files.infra,...files.jobs,...files.apps,...files.web]){
  object.metadata.labels={...(object.metadata.labels||{}),'taskforge.io/cluster':config.clusterName};
  if(object.metadata.labels['taskforge.io/release'])object.metadata.labels['taskforge.io/release']=config.releaseId;
  const pod=podOf(object);if(!pod)continue;
  if(!(object.kind==='DaemonSet'&&object.metadata.name==='node-exporter'))
   pod.nodeSelector={...(pod.nodeSelector||{}),'taskforge.io/cluster-id':config.clusterId};
  if(config.imagePullSecret)pod.imagePullSecrets=[{name:config.imagePullSecret}];
  object.spec.template.metadata.labels[workload]=object.metadata.name;
  // Secret-backed environment variables are read only at Pod startup. Roll
  // the affected APIs even when only the pool configuration changed, without
  // restarting the database or unrelated workloads. Bump this marker on any
  // future change to the pool policy in cluster/manage.py.
  if(object.kind==='DaemonSet'&&['identity-api','education-api','tasks-api','solutions-api','execution-api'].includes(object.metadata.name)){
   object.spec.template.metadata.annotations={...(object.spec.template.metadata.annotations||{}),'taskforge.io/db-pool-profile':'core-8-v1-local-pg-v2'};
  }
  for(const container of [...pod.containers,...(pod.initContainers||[])]){
   if(container.image.startsWith(`${LOCAL_IMAGE_PREFIX}/`)){
    const name=container.image.slice(LOCAL_IMAGE_PREFIX.length+1,-(`:${LOCAL_IMAGE_TAG}`).length);
    assert(imageMap[name],'Application image not in release map: '+name);container.image=imageMap[name];
   }
   container.imagePullPolicy='IfNotPresent';
  }
  // An unrelated image must not change this Pod template. Preserve release
  // identity on Jobs and controller metadata. Include config read at startup.
  const template=object.spec.template, labels=template.metadata.labels;
  if(labels['taskforge.io/release']){
   delete labels['taskforge.io/release'];
   labels['taskforge.io/release']=object.kind==='Job'?config.releaseId:
    'p'+createHash('sha256').update(JSON.stringify([template,appConfig.data])).digest('hex').slice(0,16);
  }
 }
 return files;
}

export function writeClusterFiles(config,imageMap,outdir){
 const files=buildClusterManifests(config,imageMap);
 assert(!fs.existsSync(outdir)||fs.readdirSync(outdir).length===0,'Refusing to overwrite a nonempty output directory');
 fs.mkdirSync(outdir,{recursive:true});
 const stages={'01-infra.json.yaml':files.infra,'02-migrations.json.yaml':files.jobs,'03-apis.json.yaml':files.apps,'04-web.json.yaml':files.web};
 for(const [name,objects] of Object.entries(stages))fs.writeFileSync(path.join(outdir,name),toYaml(objects));
 const all=Object.values(stages).flat();
 const inventory={schemaVersion:2,profile:files.profile,clusterName:config.clusterName,namespace:config.namespace,dbNamespace:config.dbNamespace,
  releaseId:config.releaseId,databases:files.dbNames,images:[...new Set(all.flatMap(o=>podOf(o)?[...podOf(o).containers,...(podOf(o).initContainers||[])].map(c=>c.image):[]))].sort(),
  resources:all.map(o=>({apiVersion:o.apiVersion,kind:o.kind,name:o.metadata.name,namespace:o.metadata.namespace||null})),
  limitations:['RabbitMQ is a single persistent member on storageNode and is not highly available. File stores are independent, persistent, and asynchronously replicate; initial transfer is gated and long outages require verification.', 'Energy, sessions and caches are independent and strictly node-local. Site-bound credentials are not transferable; a missed revocation lasts until access expiry. Global recovery and execution coordination use service databases; ephemeral notifications use RabbitMQ.'],
  nodes:config.nodes.map(n=>({name:n.name,roles:n.roles}))};
 fs.writeFileSync(path.join(outdir,'inventory.json'),JSON.stringify(inventory,null,2)+'\n');
 return files;
}
if(process.argv[1]&&path.resolve(process.argv[1])===fileURLToPath(import.meta.url)){
 try{
  const args=process.argv.slice(2);assert(args.length===3,'Usage: node deploy/render.mjs CONFIG IMAGE_MAP OUTPUT_EMPTY_DIR');
  const files=writeClusterFiles(JSON.parse(fs.readFileSync(args[0],'utf8')),JSON.parse(fs.readFileSync(args[1],'utf8')),path.resolve(args[2]));
  console.log(`SINGLE K3S CLUSTER: ${files.apps.filter(x=>x.kind==='DaemonSet').length} node-scoped DaemonSets, ${files.apps.filter(x=>x.kind==='Deployment').length} compute/background Deployments, one shared service network.`);
 }catch(error){console.error(`ERROR: ${error.message}`);process.exitCode=2;}
}
