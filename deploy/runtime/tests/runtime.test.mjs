import test from 'node:test';
import assert from 'node:assert/strict';
import {buildLocalManifests,localImageNames,gatewayConfig,STORAGE_IMAGE,GATEWAY_IMAGE,NODE_EXPORTER_IMAGE} from '../runtime.mjs';
import {DATABASE_SERVICES} from '../manifest.mjs';

const all=f=>[...f.infra,...f.jobs,...f.apps,...f.web];
const pod=o=>o.spec?.template?.spec;

test('runtime inventory keeps all eleven database owners and migration Jobs',()=>{
 const files=buildLocalManifests('all-api');
 assert.equal(files.jobs.length,11);
 assert.equal(new Set(DATABASE_SERVICES.map(s=>s.name)).size,11);
 assert.ok(files.jobs.every(j=>j.spec.template.spec.automountServiceAccountToken===false));
});

test('no public Service or host namespace is rendered',()=>{
 const files=buildLocalManifests('all-api'),objects=all(files);
 assert.ok(objects.some(o=>o.kind==='ServiceAccount'&&o.metadata.name==='taskforge-node-agent'));
 assert.ok(!objects.some(o=>o.kind==='Service'&&['NodePort','LoadBalancer'].includes(o.spec.type)));
 for(const item of objects.filter(pod)){
  assert.equal(pod(item).hostNetwork,undefined);
  assert.equal(pod(item).hostPID,undefined);
  assert.equal(pod(item).hostIPC,undefined);
 }
});

test('student runtimes remain isolated and receive neither API nor application credentials',()=>{
 const files=buildLocalManifests('all-api');
 for(const d of files.apps.filter(o=>o.kind==='Deployment'&&o.spec.template.metadata.labels['taskforge.io/execution-isolated']==='true')){
  const p=pod(d);
  assert.equal(p.automountServiceAccountToken,false);
  assert.ok(!JSON.stringify(p).includes('taskforge-app-secrets'));
  assert.ok(!JSON.stringify(p).includes('taskforge-db-connections'));
  for(const c of p.containers){
   assert.equal(c.securityContext.allowPrivilegeEscalation,false);
   assert.deepEqual(c.securityContext.capabilities.drop,['ALL']);
  }
 }
 const policy=files.infra.find(o=>o.kind==='NetworkPolicy'&&o.metadata.name==='execution-runtime-isolation');
 assert.deepEqual(policy.spec.egress,[]);
});

test('application image inventory includes the node agent',()=>{
 const names=localImageNames('all-api');
 assert.equal(names.length,25);
 assert.ok(names.includes('node-agent'));
 assert.ok(names.includes('front')&&names.includes('identity-api')&&names.includes('sql-worker'));
});

test('pinned storage and gateway versions cannot silently float',()=>{
 assert.equal(STORAGE_IMAGE,'docker.io/chrislusf/seaweedfs:4.56');
 assert.match(GATEWAY_IMAGE,/nginx:1\.30\.8-alpine$/);
 assert.equal(NODE_EXPORTER_IMAGE,'docker.io/prom/node-exporter:v1.13.1@sha256:7296504d4ada44b7d7ab4431e27e9f9900d8488f8d55842f4b12ae2704e16dfe');
});
test('host metrics only read cpu and temperature files and are restricted to observability',()=>{
 const files=buildLocalManifests('all-api'),exporter=files.apps.find(o=>o.kind==='DaemonSet'&&o.metadata.name==='node-exporter');
 assert.ok(exporter);
 const p=pod(exporter),container=p.containers[0];
 assert.equal(p.automountServiceAccountToken,false);
 assert.equal(p.hostNetwork,undefined);
 assert.equal(p.hostPID,undefined);
 assert.deepEqual(p.tolerations.map(t=>t.key),['node-role.kubernetes.io/control-plane','node-role.kubernetes.io/master']);
 assert.equal(container.securityContext.readOnlyRootFilesystem,true);
 assert.deepEqual(container.args,['host-metrics']);
 assert.match(container.image,/\/node-agent:/);
 assert.deepEqual(container.volumeMounts.map(v=>[v.mountPath,v.readOnly]),[['/host/proc',true],['/host/sys',true],['/host/root',true],['/run/taskforge-etcd',true],['/run/taskforge-node-control',true],['/var/run/secrets/taskforge-kube-api',true]]);
 assert.deepEqual(p.initContainers.map(c=>c.args),[['etcd-stage']]);
 const policy=files.infra.find(o=>o.kind==='NetworkPolicy'&&o.metadata.name==='node-exporter-isolation');
 assert.deepEqual(policy.spec.egress,[]);
 assert.deepEqual(policy.spec.ingress[0].from,[{podSelector:{matchLabels:{app:'observability-api'}}}]);
});

test('gateway does not expose internal API or accept forwarded host',()=>{
 const config=gatewayConfig(false);
 assert.ok(config.includes('location /api/ { return 404; }'));
 assert.ok(!config.includes('/api/internal/'));
 assert.ok(!config.includes('$http_x_forwarded_proto'));
});
