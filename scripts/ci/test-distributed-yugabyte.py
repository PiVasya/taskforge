#!/usr/bin/env python3
"""Offline behavior checks for existing RF3 adoption; never contact a cluster."""
import copy
import csv
import importlib.util
import json
import os
from pathlib import Path
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
DIR = ROOT/'infrastructure/k8s/taskforge-yugabyte/distributed'
spec = importlib.util.spec_from_file_location('manage', DIR/'manage.py')
m = importlib.util.module_from_spec(spec)
spec.loader.exec_module(m)


class DistributedTest(unittest.TestCase):
    def setUp(self):
        self.t = m.load_topology(DIR/'topology.example.json')
        self.t['universeUuid'] = '8e367ce1-5580-4b13-892c-a3a734d5e12f'
        self.s = self.t['sites'][0]
        self.creds = {x:{'password':format(i+1,'064x'),'salt':format(i+1,'032x')}
                      for i,x in enumerate(m.SERVICES)}

    def test_k3s_bundled_kubectl_is_used_when_no_standalone_client_exists(self):
        result = SimpleNamespace(returncode=0, stdout='ready\n', stderr='')
        with patch.object(m.shutil, 'which', side_effect=lambda name: '/usr/local/bin/k3s' if name == 'k3s' else None), \
             patch.object(m.subprocess, 'run', return_value=result) as run:
            self.assertEqual(m.kubectl('get', 'nodes'), 'ready')
            self.assertEqual(run.call_args.args[0],
                             ['/usr/local/bin/k3s', 'kubectl', '--request-timeout=60s', 'get', 'nodes'])

    def test_inventory_matches_source_and_worker_shares_only_solutions_role(self):
        tables = json.loads((ROOT/'tools/database-splitter/table-ownership-map.json').read_text())
        self.assertEqual(set(tables),set(m.SERVICES))
        for site in self.t['sites']:
            cs = m.connection_strings(site,self.creds)
            self.assertEqual(len(cs),12)
            self.assertEqual(cs['rating-worker'],cs['solutions-api'])
            for svc in m.SERVICES:
                self.assertIn('Host='+m.service_host(site)+';',cs[svc+'-api'])
                self.assertIn('Database='+m.db_name(svc)+';',cs[svc+'-api'])
                self.assertIn('Username='+m.role_name(svc)+';',cs[svc+'-api'])
                self.assertNotIn('Username=yugabyte;',cs[svc+'-api'])

    def test_render_preserves_three_master_addresses_and_uses_local_dns(self):
        with tempfile.TemporaryDirectory() as d:
            m.render(self.t,d)
            for s in self.t['sites']:
                p = Path(d)/s['id']
                values = json.loads((p/'helm-topology.overlay.json').read_text())
                self.assertEqual(values['replicas'],dict(master=1,tserver=1,totalMasters=3))
                self.assertEqual(set(values['masterAddresses'].split(',')),{m.address(x,'master') for x in self.t['sites']})
                self.assertNotIn('storage',values)
                self.assertNotIn('tls',values)
                auth = json.loads((p/'helm-auth.overlay.json').read_text())
                self.assertEqual(auth['gflags']['tserver']['ysql_enable_auth'],'true')
                hba = auth['gflags']['tserver']['ysql_hba_conf_csv']
                # The Helm chart inserts this value directly into a flagfile.
                # CSV quotes around the whole list collapse it into one record.
                self.assertEqual(hba, ','.join(m.hba_rules()))
                self.assertEqual(list(csv.reader([hba], strict=True)), [m.hba_rules()])
                self.assertNotIn('authCredentials',auth)
                dns = json.loads((p/'coredns-merge.json').read_text())['data']
                self.assertEqual(len(dns),2)
                for peer in self.t['sites']:
                    if peer != s:
                        self.assertTrue(any(peer['namespace']+'.svc.cluster.local' in v and peer['dnsIp'] in v for v in dns.values()))
                rules = json.loads((p/'networkpolicy.review.json').read_text())['spec']['ingress']
                sql = [r for r in rules if {'protocol':'TCP','port':5433} in r['ports']]
                self.assertEqual(len(sql),1)
                source = sql[0]['from'][0]
                self.assertEqual(source['namespaceSelector']['matchLabels']['kubernetes.io/metadata.name'],s['appNamespace'])
                self.assertIn({'key':'taskforge.io/execution-isolated','operator':'DoesNotExist'},source['podSelector']['matchExpressions'])
                self.assertNotIn('ipBlock',source)
            with self.assertRaises(ValueError): m.render(self.t,d)

    def test_topology_rejects_overlapping_networks(self):
        t=copy.deepcopy(self.t);t['sites'][1]['podCidr']=t['sites'][0]['podCidr']
        with tempfile.TemporaryDirectory() as d:
            p=Path(d)/'topology.json';p.write_text(json.dumps(t))
            with self.assertRaisesRegex(ValueError,'overlap'): m.load_topology(p)

    def test_credentials_once_private_and_scram_stable(self):
        with tempfile.TemporaryDirectory() as d:
            p=Path(d)/'credentials.json';m.init_credentials(p)
            first=m.read_credentials(p)
            original=p.read_bytes()
            self.assertEqual(p.stat().st_mode & 0o777,0o600)
            with self.assertRaises(ValueError): m.init_credentials(p)
            self.assertEqual(original,p.read_bytes())
            self.assertEqual(m.scram_verifier(first['identity']),m.scram_verifier(m.read_credentials(p)['identity']))
            self.assertNotIn(first['identity']['password'],m.scram_verifier(first['identity']))
            p.chmod(0o644)
            with self.assertRaises(ValueError): m.read_credentials(p)

    def test_ownership_plan_blocks_unexpected_objects_and_never_reassigns_global_owners(self):
        row={'name':'Users','kind':'r','owner':'yugabyte','attached':None}
        seq={'name':'Users_seq','kind':'S','owner':'yugabyte','attached':'Users'}
        sql=m.ownership_plan('identity',[row,seq],['Users'])
        self.assertIn('ALTER TABLE public."Users" OWNER TO tf_identity;',sql)
        self.assertFalse(any('ALTER SEQUENCE' in x or 'REASSIGN OWNED' in x or 'ALTER DATABASE' in x for x in sql))
        for bad in (dict(row,name='unexpected'),dict(row,owner='other'),dict(seq,attached='other')):
            with self.assertRaises(ValueError): m.ownership_plan('identity',[row,bad],['Users'])
        self.assertEqual(len(m.ownership_plan('identity',[dict(row,owner='tf_identity')],['Users'])),4)

    def test_hba_requires_password_and_rejects_other_database_pairs(self):
        rules=m.hba_rules()
        self.assertEqual(rules[-1],'host all all all reject')
        self.assertEqual([x for x in rules if 'trust' in x],['local all yugabyte trust'])
        for svc in m.SERVICES:
            self.assertIn(f'host {m.db_name(svc)} {m.role_name(svc)} all scram-sha-256',rules)

    def test_cluster_identity_uses_actual_rf_placement_and_membership(self):
        config={'universeUuid':self.t['universeUuid'],'replicationInfo':{'liveReplicas':{'numReplicas':3,'placementBlocks':[
            {'minNumReplicas':1,'cloudInfo':{'placementCloud':self.t['cloud'],'placementRegion':self.t['region'],'placementZone':x['zone']}} for x in self.t['sites']]}}}
        nodes={'items':[{'metadata':{'name':self.s['nodeName']},'status':{'conditions':[{'type':'Ready','status':'True'}]}}]}
        masters='header\n'+'\n'.join(f'm{i} {m.address(x,"master")} ALIVE {"LEADER" if i==0 else "FOLLOWER"}' for i,x in enumerate(self.t['sites']))
        tservers='header\n'+'\n'.join(f't{i} {m.address(x,"tserver")} 0.1s ALIVE' for i,x in enumerate(self.t['sites']))
        responses={'get_universe_config':json.dumps(config),'list_all_masters':masters,'list_all_tablet_servers':tservers,'get_is_load_balancer_idle':'Idle = 1'}
        with tempfile.TemporaryDirectory() as d:
            p=Path(d)/'kubeconfig';p.touch()
            with patch.dict(os.environ,{'KUBECONFIG':str(p)}), patch.object(m,'kubectl',return_value=json.dumps(nodes)),patch.object(m,'admin',side_effect=lambda t,s,c: responses[c]):
                m.verify_cluster(self.t,self.s)
                config['replicationInfo']['liveReplicas']['numReplicas']=1
                responses['get_universe_config']=json.dumps(config)
                with self.assertRaisesRegex(ValueError,'UUID or RF'):m.verify_cluster(self.t,self.s)
                config['replicationInfo']['liveReplicas']['numReplicas']=3
                responses['get_universe_config']=json.dumps(config)
                responses['list_all_masters']=masters.replace('FOLLOWER','LEADER')
                with self.assertRaisesRegex(ValueError,'quorum'):m.verify_cluster(self.t,self.s)

    def test_publish_refuses_unknown_credentials_and_never_writes_before_auth_checks(self):
        namespace=json.dumps({'metadata':{'labels':{'taskforge.io/use':'k3s-isolated-lab'}}})
        with patch.object(m,'verify_cluster'),patch.object(m,'verify_service_endpoint'),patch.object(m,'kubectl',return_value=namespace) as k,patch.object(m,'verify_login',side_effect=ValueError('auth failed')):
            with self.assertRaisesRegex(ValueError,'auth failed'):m.publish(self.t,self.s,self.creds)
            self.assertEqual(k.call_count,1)
        old={'metadata':{'annotations':{}},'data':{'identity-api':'eA=='}}
        with patch.object(m,'verify_cluster'),patch.object(m,'verify_service_endpoint'),patch.object(m,'kubectl',return_value=namespace) as k,patch.object(m,'verify_login'),patch.object(m,'get_secret',return_value=old):
            with self.assertRaisesRegex(ValueError,'Refusing'):m.publish(self.t,self.s,self.creds)
            self.assertEqual(k.call_count,1)


if __name__=='__main__':
    unittest.main(verbosity=2)
