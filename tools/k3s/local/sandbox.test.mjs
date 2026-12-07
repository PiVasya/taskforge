import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {buildLocalManifests,LOCAL_NAMESPACE,LOCAL_IMAGE_PREFIX,LOCAL_IMAGE_TAG} from './generate.mjs';
const here=path.dirname(fileURLToPath(import.meta.url));
const patch=path.resolve(here,'../../../payload/infrastructure/k8s/taskforge-yugabyte');
const installed=path.resolve(here,'../../../infrastructure/k8s/taskforge-yugabyte');
const lab=fs.existsSync(patch)?patch:installed;
const local=path.join(lab,'local');
const read=name=>fs.readFileSync(path.join(local,name),'utf8');

test('dedicated namespace, credentials, images and loopback-only web port',()=>{
 assert.equal(LOCAL_NAMESPACE,'taskforge-k3s-lab');
 assert.equal(LOCAL_IMAGE_PREFIX,'ghcr.io/pivasya/taskforge-k3s-lab');
 assert.equal(LOCAL_IMAGE_TAG,'lab-local-v1');
 assert.match(read('init-secrets.sh'),/taskforge-k3s-lab\/credentials\.env/);
 assert.match(read('init-secrets.sh'),/Database=taskforge_k3s_%s/);
 assert.match(read('init-secrets.sh'),/taskforge-k3s-lab-db\.svc\.cluster\.local/);
 assert.match(read('port-forward.sh'),/--address 127\.0\.0\.1/);
 assert.match(read('port-forward.sh'),/TF_LOCAL_PORT:-18080/);
 assert.doesNotMatch(read('port-forward.sh'),/--address 0\.0\.0\.0/);
});

test('each workload has no cluster-public Service or remote address in its configuration',()=>{
 for(const profile of ['core','all-api']){
  const m=buildLocalManifests(profile);
  const resources=[...m.infra,...m.apps,...m.jobs,...m.web];
  assert.ok(m.apps.some(x=>x.kind==='Deployment'&&x.metadata.name==='rating-worker'), 'Rating projection must be deployed in both profiles');
  const namespaces=new Set(resources.filter(x=>x.kind==='Namespace').map(x=>x.metadata.name));
  assert.deepEqual([...namespaces],['taskforge-k3s-lab']);
  for(const r of resources){
   if(r.kind==='Namespace')continue;
   if(['ClusterRole','ClusterRoleBinding'].includes(r.kind)){
    assert.equal(r.metadata.name,'taskforge-k3s-lab-observability-nodes');
    assert.equal(r.metadata.namespace,undefined);
   }else if(['Role','RoleBinding'].includes(r.kind)&&r.metadata.name==='taskforge-k3s-lab-db-observability-read'){
    assert.equal(r.metadata.namespace,'taskforge-k3s-lab-db');
   }else assert.equal(r.metadata.namespace,LOCAL_NAMESPACE);
   if(r.kind==='Service')assert.equal(r.spec.type??'ClusterIP','ClusterIP');
  }
  const config=m.infra.find(x=>x.kind==='ConfigMap'&&x.metadata.name==='taskforge-app-config').data;
  for(const [key,val] of Object.entries(config)){
   if(key.startsWith('Services__'))assert.match(val,/^http:\/\/[a-z-]+-api:8080$/);
  }
  assert.equal(config.Jwt__Issuer,'TaskForgeK3sLab');
  assert.equal(config.Cluster__MultiNode,'true');
  assert.equal(config.Cluster__Namespace,LOCAL_NAMESPACE);
  assert.equal(config.TASKFORGE_DEBUG_LOGS,'1','Local K3s must preserve development-mode container logs');
  for(const workload of [...m.jobs,...m.apps].filter(x=>x.kind==='Job'||x.kind==='Deployment')){
   const container=workload.spec.template.spec.containers[0];
   const entries=container.env.filter(v=>v.name==='Cluster__Namespace');
   if(workload.spec.template.metadata.labels['taskforge.io/execution-isolated']){
    assert.deepEqual(entries,[]);
    assert.equal(container.envFrom,undefined,'Untrusted runtime must not receive application secrets');
   }else assert.deepEqual(entries,[{name:'Cluster__Namespace',value:LOCAL_NAMESPACE}],workload.metadata.name);
  }
  assert.equal(config.S3__Bucket,'taskforge-k3s-lab-files');
  assert.equal(config.Bootstrap__FirstUserIsAdmin,'false');
 }
});

test('sandbox network policy allows only same namespace, lab YSQL and kube-system DNS',()=>{
 const m=buildLocalManifests('core');
 const p=m.infra.find(x=>x.kind==='NetworkPolicy');
 assert.ok(p);
 assert.deepEqual(p.spec.policyTypes,['Egress']);
 const v=JSON.stringify(p.spec);
 assert.match(v,/taskforge-k3s-lab-db/);
 assert.match(v,/kube-system/);
 assert.match(v,/5433/);
 assert.doesNotMatch(v,/0\.0\.0\.0\/0/);
 assert.doesNotMatch(v,/port":443/);
 assert.doesNotMatch(v,/port":80/);
});

test('every mutating script uses fail-closed local KUBECONFIG guard',()=>{
 for(const name of ['run-local.sh','install-db.sh','create-databases.sh','smoke-write.sh','init-secrets.sh','verify-db.sh','port-forward.sh','build-images.sh','update-gateway.sh','verify-gateway-http.sh']){
  assert.match(read(name),/guard-local-context\.sh/,name);
 }
 const guard=read('guard-local-context.sh');
 assert.match(guard,/KUBECONFIG/);
 assert.match(guard,/127\.0\.0\.1/);
 assert.match(guard,/len\(items\)!=1/);
 assert.match(guard,/k3s-isolated-lab/);
 assert.match(guard,/k3s-isolated-db/);
});

test('YSQL lab database list has no production schema names, RF1 is explicit',()=>{
 const s=fs.readFileSync(path.join(lab,'db/create-k3s-lab-databases.sql'),'utf8');
 assert.match(s,/taskforge_k3s_identity/);
 assert.doesNotMatch(s,/taskforge_k3s_(?:content|telegram_quiz)/);
 assert.doesNotMatch(s,/\('taskforge_identity'\)/);
 assert.match(read('helm-values-single.yaml'),/replicas:\s*\n\s*master: 1\s*\n\s*tserver: 1/);
});

test('all-api runtime has signed execution, scoped secrets and separate additive network policies',()=>{
 const m=buildLocalManifests('all-api');
 const core=buildLocalManifests('core');
 const key='taskforge.io/execution-isolated';
 const get=(name,kind='Deployment')=>m.apps.find(x=>x.kind===kind&&x.metadata.name===name);
 const pol=name=>m.infra.find(x=>x.kind==='NetworkPolicy'&&x.metadata.name===name).spec;
 const conf=x=>x.infra.find(r=>r.kind==='ConfigMap'&&r.metadata.name==='taskforge-app-config').data;
 assert.equal(conf(m).CodeAnalyzer__Enabled,'true');
 assert.equal(conf(m).CodeAnalyzer__FailClosed,'true');
 assert.equal(conf(core).CodeAnalyzer__Enabled,'false');
 const policy=pol('execution-runtime-isolation');
 assert.deepEqual(policy.egress,[]);
 assert.deepEqual(policy.podSelector,{matchLabels:{[key]:'true'}});
 for(const name of ['sandbox-no-external-egress','lab-same-namespace-ingress'])
  assert.ok(pol(name).podSelector.matchExpressions.some(x=>x.key===key&&x.operator==='DoesNotExist'));
 assert.deepEqual([...policy.ingress[0].from[0].podSelector.matchExpressions[0].values].sort(),['execution-api','execution-worker','tasks-api']);
 for(const name of ['cpp','csharp','java','python','pascal','javascript'].map(x=>x+'-runner').concat(['code-analyzer','image-analyzer'])){
  const d=get(name),pod=d.spec.template.spec,c=pod.containers[0];
  assert.equal(d.spec.template.metadata.labels[key],'true');
  assert.equal(d.metadata.labels['taskforge.io/local-runtime'],'true');
  assert.equal(pod.automountServiceAccountToken,false);
  assert.equal(c.envFrom,undefined);
  assert.equal(c.securityContext.readOnlyRootFilesystem,true);
  assert.equal(c.securityContext.runAsNonRoot,true);
  assert.equal(c.securityContext.allowPrivilegeEscalation,false);
  assert.deepEqual(c.securityContext.capabilities.drop,['ALL']);
  assert.equal(c.securityContext.seccompProfile.type,'RuntimeDefault');
  const names=pod.volumes.filter(x=>x.secret).map(x=>x.secret.secretName);
  assert.deepEqual(names,name==='code-analyzer'?['taskforge-code-analyzer-private']:name.endsWith('-runner')?['taskforge-code-analyzer-public']:[]);
  assert.equal(get(name,'Service').spec.ports.some(x=>x.port===9090),name.endsWith('-runner')&&name!=='javascript-runner');
  assert.ok(!core.apps.some(x=>x.metadata.name===name));
 }
 const sql=get('sql-worker').spec.template.spec.containers[0];
 assert.equal(sql.envFrom,undefined);
 assert.equal(sql.env.find(x=>x.name==='SQL_REQUIRE_ALL_ENGINES').value,'1');
 for(const [engine,prefix,port] of [['postgres','POSTGRES',5432],['mysql','MYSQL',3306]]){
  const name=`sql-${engine}`;
  const provider=m.infra.find(x=>x.kind==='Deployment'&&x.metadata.name===name);
  const pod=provider.spec.template.spec,c=pod.containers[0];
  assert.equal(pod.automountServiceAccountToken,false);
  assert.equal(provider.spec.template.metadata.labels[key],'sql-engine');
  assert.equal(c.securityContext.readOnlyRootFilesystem,true);
  assert.equal(c.securityContext.allowPrivilegeEscalation,false);
  assert.deepEqual(c.securityContext.capabilities.drop,['ALL']);
  assert.equal(c.envFrom,undefined);
  assert.ok(c.env.filter(x=>x.valueFrom).every(x=>x.valueFrom.secretKeyRef.name==='taskforge-sql-secrets'));
  assert.ok(pod.volumes.find(x=>x.name==='data').emptyDir.sizeLimit);
  assert.equal(sql.env.find(x=>x.name===`SQL_${prefix}_HOST`).value,name);
  assert.equal(sql.env.find(x=>x.name===`SQL_${prefix}_PASSWORD`).valueFrom.secretKeyRef.name,'taskforge-sql-secrets');
  assert.deepEqual(m.infra.find(x=>x.kind==='Service'&&x.metadata.name===name).spec.ports.map(x=>x.port),[port]);
  assert.ok(!core.infra.some(x=>x.metadata.name===name));
 }
 assert.deepEqual(pol('sql-provider-isolation').egress,[]);
 assert.deepEqual(pol('sql-provider-isolation').ingress[0].from,[{podSelector:{matchLabels:{[key]:'sql',app:'sql-worker'}}}]);
 assert.deepEqual(pol('sqlite-worker-isolation').egress.flatMap(x=>x.ports.map(y=>y.port)),[8080,5672,5432,3306,53,53]);
 assert.ok(get('execution-worker'));
 assert.ok(!core.apps.some(x=>x.metadata.name==='execution-worker'));
});

test('Only observability has a projected API token and exact read-only RBAC for the lab',()=>{
 const m=buildLocalManifests('all-api',[{ip:'10.43.0.1',port:443},{ip:'192.168.10.2',port:6443}]);
 const resources=[...m.infra,...m.apps,...m.jobs,...m.web];
 const subjects=[{kind:'ServiceAccount',name:'taskforge-lab-observability',namespace:LOCAL_NAMESPACE}];
 const roles=resources.filter(x=>x.kind==='Role'||x.kind==='ClusterRole');
 assert.equal(roles.length,3);
 for(const role of roles){
  if(role.kind==='ClusterRole') assert.deepEqual(role.rules,[{apiGroups:[''],resources:['nodes'],verbs:['get','list']}]);
  else assert.deepEqual(role.rules,[{apiGroups:[''],resources:['pods','events'],verbs:['get','list']},{apiGroups:[''],resources:['pods/log'],verbs:['get']},{apiGroups:['apps'],resources:['deployments','statefulsets'],verbs:['get','list']}]);
 }
 for(const r of resources.filter(x=>x.kind.endsWith('RoleBinding'))) assert.deepEqual(r.subjects,subjects);
 for(const w of resources.filter(x=>['Job','Deployment'].includes(x.kind))){
  const pod=w.spec.template.spec;
  assert.equal(pod.automountServiceAccountToken,false);
  const tokens=(pod.volumes||[]).flatMap(v=>v.projected?.sources||[]).filter(s=>s.serviceAccountToken);
  if(w.kind==='Deployment'&&w.metadata.name==='observability-api'){
   assert.equal(pod.serviceAccountName,'taskforge-lab-observability');
   assert.equal(tokens.length,1);
   assert.equal(pod.containers[0].volumeMounts.find(x=>x.name==='kube-api-access').readOnly,true);
   assert.ok(pod.containers[0].env.some(x=>x.name==='KubernetesTelemetry__Enabled'&&x.value==='true'));
  }else assert.equal(tokens.length,0,w.metadata.name);
 }
 const policy=resources.find(x=>x.metadata.name==='observability-local-kube-api');
 assert.deepEqual(policy.spec.podSelector,{matchLabels:{app:'observability-api'}});
 assert.deepEqual(policy.spec.egress,[{to:[{ipBlock:{cidr:'10.43.0.1/32'}}],ports:[{protocol:'TCP',port:443}]},{to:[{ipBlock:{cidr:'192.168.10.2/32'}}],ports:[{protocol:'TCP',port:6443}]}]);
 assert.throws(()=>buildLocalManifests('all-api',[{ip:'0.0.0.0',port:443}]));
 assert.throws(()=>buildLocalManifests('all-api',[{ip:'10.43.0.0/16',port:443}]));
 assert.ok(!buildLocalManifests('core').infra.some(x=>x.kind.endsWith('Role')||x.kind.endsWith('RoleBinding')));
});
