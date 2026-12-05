#!/usr/bin/env python3
"""Exercise the local retirement plan and exact mutation boundary without a cluster."""
import importlib.util
import json
from pathlib import Path
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location('retire_language', ROOT / 'infrastructure/k8s/taskforge-yugabyte/local/retire-language-workloads.py')
m = importlib.util.module_from_spec(spec)
spec.loader.exec_module(m)


def fixture(name, kind):
    labels = {'app':name,'taskforge.io/release':'lab1'}
    metadata = {'name': f'migrate-{name}-lab1' if kind == 'job' else name, 'namespace':m.NS,'labels':labels}
    spec = {'selector': {'matchLabels': {'app':name}}, 'template': {'metadata':{'labels':labels}, 'spec':{'containers':[{'name':name,'image':f'{m.PREFIX}/{name}:lab-local-v1'}]}}}
    if kind == 'service':
        spec = {'selector': {'app':name}, 'type':'ClusterIP'}
    return {'metadata':metadata,'spec':spec}


class Retirement(unittest.TestCase):
    def setUp(self):
        self.objects = {f'namespace/{m.NS}': {'metadata':{'labels':{'taskforge.io/use':'k3s-isolated-lab'}}},
                        'configmap/taskforge-app-config':{}, 'secret/taskforge-db-connections':{}}
        for name in m.RETIRED:
            for kind in ('deployment','service','job'):
                resource = fixture(name,kind)
                self.objects[f'{kind}/{resource["metadata"]["name"]}'] = resource
        self.mutations = []
        self.mock = patch.object(m,'kube', side_effect=self.kube)
        self.mock.start()
        self.addCleanup(self.mock.stop)

    def kube(self, action, ref, *args):
        if action == 'get':
            if ref not in self.objects:
                return ''
            return ref if args[-1] == 'name' else json.dumps(self.objects[ref])
        self.mutations.append((action,ref,args))
        if action == 'delete':
            self.objects.pop(ref)
        elif action != 'patch':
            self.fail(f'unexpected action {action}')
        return 'ok'

    def test_only_exact_retired_workloads_and_connection_keys(self):
        m.retire()
        deleted = {ref for action,ref,args in self.mutations if action=='delete'}
        self.assertEqual(deleted,{f'{kind}/{"migrate-"+name+"-lab1" if kind=="job" else name}' for kind in ('deployment','service','job') for name in m.RETIRED})
        patches={ref:json.loads(args[-1]) for action,ref,args in self.mutations if action=='patch'}
        self.assertEqual(patches,{'configmap/taskforge-app-config': {'data':{'Services__ContentApi':None}},'secret/taskforge-db-connections':{'data':{'content-api':None,'telegram-quiz-bot':None}}})
        self.mutations.clear(); m.retire()
        self.assertFalse(any(action=='delete' for action,_,_ in self.mutations))

    def test_wrong_namespace_no_changes(self):
        self.objects[f'namespace/{m.NS}']['metadata']['labels']={}
        with self.assertRaises(ValueError): m.retire()
        self.assertFalse(self.mutations)

    def test_missing_namespace_no_changes(self):
        self.objects.clear(); m.retire(); self.assertFalse(self.mutations)

    def test_active_job_blocks_before_any_mutations(self):
        self.objects['job/migrate-telegram-quiz-bot-lab1']['status']={'active':1}
        with self.assertRaisesRegex(ValueError,'active migration'): m.retire()
        self.assertFalse(self.mutations)

    def test_foreign_image_blocks_before_any_mutations(self):
        self.objects['deployment/content-api']['spec']['template']['spec']['containers'][0]['image']='unrelated:latest'
        with self.assertRaisesRegex(ValueError,'unexpected image'): m.retire()
        self.assertFalse(self.mutations)

    def test_foreign_service_selector_blocks_before_any_mutations(self):
        self.objects['service/content-api']['spec']['selector']={'app':'identity-api'}
        with self.assertRaisesRegex(ValueError,'unexpected Service'): m.retire()
        self.assertFalse(self.mutations)


if __name__ == '__main__':
    unittest.main(verbosity=2)
