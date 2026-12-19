"""File cutover behavior; external Kubernetes/S3 calls are substituted at the boundary."""
import copy
import json
import subprocess
import unittest
from unittest.mock import patch

from test_deploy import RolloutKube, example, tf, config
import storage


class FileCutoverTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.c = example()
        cls.c['releaseId'] = 'r-file-fixture'
        cls.c['apiAccess'] = [{'ip':'10.53.0.1','port':443},{'ip':'10.80.0.1','port':6443}]
        cls.c['nodes'] = copy.deepcopy(cls.c['nodes'])
        for n in cls.c['nodes']:
            n['roles']['fullApi'] = True
        cls.c['sqlImages'] = {name: name+'@sha256:'+'b'*64 for name in ('postgres','mysql')}
        js = """
import {buildClusterManifests} from './tools/k3s/cluster/generate.mjs';
import {localImageNames,LOCAL_IMAGE_PREFIX} from './tools/k3s/local/generate.mjs';
const c=JSON.parse(process.argv[1]);
const images=Object.fromEntries(localImageNames('all-api').map(n=>[n,LOCAL_IMAGE_PREFIX+'/'+n+':'+ 'a'.repeat(40)]));
console.log(JSON.stringify(buildClusterManifests(c,images).infra));
"""
        cls.values = json.loads(subprocess.check_output(['node','--input-type=module','-e',js,json.dumps(cls.c)],cwd=tf.ROOT))
        for v in cls.values:
            v['metadata'].setdefault('annotations',{})[config.CLUSTER_LABEL] = cls.c['clusterId']

    def setUp(self):
        self.kube = RolloutKube(self.c)
        self.first,self.sync,self.client = storage.split(self.values)
        self.ns = self.c['namespace']
        # Existing singleton source PVC and service remain throughout seeding.
        for value in self.first:
            if value['metadata']['name'] in ('seaweedfs','seaweedfs-data'):
                self.kube.remember(value)
        old = copy.deepcopy(self.client[0])
        old['spec']['selector'] = {'app':'seaweedfs'}
        old['spec'].pop('internalTrafficPolicy')
        self.kube.remember(old)
        self.audits = []

    def apply(self, values):
        self.kube.apply({'items':values})

    def audit(self, c,kube,bucket,mode,order=None,source_index=None):
        if kube.get('configmap',storage.MARKER,self.ns) is None:
            self.assertEqual(kube.get('service','seaweedfs',self.ns)['spec']['selector'],{'app':'seaweedfs'})
        self.audits.append((mode, tuple(order) if order else None))
        if mode=='probe' and kube.get('configmap',storage.MARKER,self.ns) is None:
            for v in self.sync:
                live=kube.get('deployment',v['metadata']['name'],self.ns)
                args=live['spec']['template']['spec']['containers'][0]['args']
                self.assertEqual(any('.fromTsMs=' in x for x in args), self.audits.count(('probe',None))==1)

    def remember_pvc(self, node, uid=None, legacy=False):
        name = ('seaweedfs-' + node + '-data') if legacy else (storage.store_name(self.c, node) + '-data')
        claim = {'kind': 'PersistentVolumeClaim', 'metadata': {'name': name, 'namespace': self.ns,
                 'annotations': {config.CLUSTER_LABEL: self.c['clusterId']}}}
        if uid:
            claim['metadata']['uid'] = uid
        self.kube.remember(claim)
        return name

    def set_marker(self, uids):
        marker = {'version': 1, 'bucket': storage.bucket_name(self.values),
                  'stores': {n: {'claim': storage.store_name(self.c, n) + '-data', 'uid': uids[n]}
                             for n in storage.nodes(self.c)}}
        self.kube.remember({'kind': 'ConfigMap',
                            'metadata': {'name': storage.MARKER, 'namespace': self.ns,
                                         'annotations': {config.CLUSTER_LABEL: self.c['clusterId']}},
                            'data': {'layout.json': json.dumps(marker, sort_keys=True)}})
        return marker

    def test_existing_install_requires_explicit_fenced_cutover(self):
        with self.assertRaisesRegex(ValueError,'drained maintenance'):
            storage.preflight(self.c,self.kube,self.values,{'images':{}},None,True)
        self.assertIsNone(storage.preflight(self.c,self.kube,self.values,{'images':{}},{'phase':'paused'},True))

    def test_success_switches_only_after_copy_probe_resume_and_byte_check(self):
        source_before=self.kube.get('persistentvolumeclaim','seaweedfs-data',self.ns)['metadata']['uid']
        with patch.object(storage,'audit',side_effect=self.audit):
            storage.bootstrap(self.c,self.kube,self.values,self.apply)
        self.assertEqual(self.audits,[('seed',None),('probe',None),('probe',None),('check',None)])
        self.assertEqual(self.kube.get('persistentvolumeclaim','seaweedfs-data',self.ns)['metadata']['uid'],source_before)
        self.assertEqual(self.kube.get('service','seaweedfs',self.ns)['spec']['internalTrafficPolicy'],'Local')
        self.assertIsNotNone(storage.marker(self.c,self.kube,storage.bucket_name(self.values)))
        self.assertLess(self.kube.events.index(('create','ConfigMap',storage.MARKER)),self.kube.events.index(('apply','Service','seaweedfs')))
        for v in self.sync:
            live=self.kube.get('deployment',v['metadata']['name'],self.ns)
            self.assertEqual(live['spec']['template']['spec']['containers'][0]['args'],v['spec']['template']['spec']['containers'][0]['args'])

    def test_failed_byte_verification_keeps_legacy_route_and_source(self):
        def fail(c,kube,bucket,mode):
            self.audit(c,kube,bucket,mode)
            if mode=='check':
                raise ValueError('object mismatch')
        with patch.object(storage,'audit',side_effect=fail), self.assertRaisesRegex(ValueError,'object mismatch'):
            storage.bootstrap(self.c,self.kube,self.values,self.apply)
        self.assertIsNone(self.kube.get('configmap',storage.MARKER,self.ns))
        self.assertEqual(self.kube.get('service','seaweedfs',self.ns)['spec']['selector'],{'app':'seaweedfs'})
        self.assertIsNotNone(self.kube.get('persistentvolumeclaim','seaweedfs-data',self.ns))

    def test_replaced_disk_invalidates_completed_layout(self):
        with patch.object(storage,'audit',side_effect=self.audit):
            storage.bootstrap(self.c,self.kube,self.values,self.apply)
        self.kube.objects[('persistentvolumeclaim','seaweedfs-data',self.ns)]['metadata']['uid']='replacement'
        with self.assertRaisesRegex(ValueError,'PVC identity changed'):
            storage.marker(self.c,self.kube,storage.bucket_name(self.values))


if __name__=='__main__':
    unittest.main()
