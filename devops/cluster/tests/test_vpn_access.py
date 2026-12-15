"""Exercise the direct-ingress operator and actual routing diagnostics on fixtures."""
from contextlib import redirect_stdout
import io
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

from test_deploy import example, tf, config
from test_schema_rollout import FenceKube


class VpnAccessTests(unittest.TestCase):
    def fixture(self, path):
        c = example()
        c['publicUrl'] = 'http://127.0.0.1:38180'
        cfg = path / 'cluster.json'
        tf.json_new(cfg, c)
        kube = FenceKube(c)
        # Use the actual image inventory required by the generator.
        import subprocess
        names = json.loads(subprocess.check_output(['node', '--input-type=module', '-e',
            "import {localImageNames} from './tools/k3s/local/generate.mjs'; console.log(JSON.stringify(localImageNames('all-api')))"],
            cwd=tf.ROOT, text=True))
        images = {n: 'ghcr.io/pivasya/taskforge-k3s-lab/'+n+':'+('a'*40) for n in names}
        image_path = path/'images.json'
        tf.json_new(image_path, images)
        tf.render_application(c, image_path, path/'old')
        for stage in tf.STAGES:
            for v in tf.resources(path/'old'/stage):
                kube.remember(v)
        tf.save_release(c, kube, images, {'solutions'})
        kube.events.clear()
        return c, cfg, kube

    def test_only_edges_and_service_policies_change_no_database_or_api_rollout(self):
        with tempfile.TemporaryDirectory() as d:
            path = Path(d)
            c, cfg, kube = self.fixture(path)
            before = kube.get('daemonset', 'solutions-api', c['namespace'])
            with patch.object(tf, 'Kube', return_value=kube), patch.object(tf, 'guard'), patch.object(tf, 'check_vpn_gateway') as check:
                desired = tf.vpn_access(c, cfg, path, 38180)
            self.assertEqual(config.load(cfg)['gatewayVpnPort'], 38180)
            self.assertEqual(check.call_count, 3)
            self.assertEqual(kube.get('daemonset','solutions-api',c['namespace']), before)
            self.assertIsNone(kube.get('daemonset','local-gateway',c['namespace']))
            self.assertEqual(set(e[1] for e in kube.events if e[0] == 'apply'), {'DaemonSet','NetworkPolicy','ConfigMap','Service'})
            self.assertTrue(all(e[2].startswith('local-gateway--') for e in kube.events if e[:2] == ('apply','DaemonSet')))
            with patch.object(tf.subprocess, 'run') as command, redirect_stdout(io.StringIO()) as out:
                tf.open_site(desired)
            command.assert_not_called()
            self.assertIn('http://10.80.0.4:38180', out.getvalue())

    def test_failed_direct_probe_retains_old_gateway_and_can_retry(self):
        with tempfile.TemporaryDirectory() as d:
            path = Path(d)
            c, cfg, kube = self.fixture(path)
            with patch.object(tf, 'Kube', return_value=kube), patch.object(tf, 'guard'), patch.object(tf, 'check_vpn_gateway', side_effect=ValueError('unreachable')):
                with self.assertRaisesRegex(ValueError, 'unreachable'):
                    tf.vpn_access(c, cfg, path, 38180)
            self.assertIsNotNone(kube.get('daemonset','local-gateway',c['namespace']))
            self.assertEqual(config.load(cfg)['gatewayVpnPort'],38180)
            with patch.object(tf, 'Kube', return_value=kube), patch.object(tf, 'guard'), patch.object(tf, 'check_vpn_gateway'):
                tf.vpn_access(config.load(cfg), cfg, path, 38180)
            self.assertIsNone(kube.get('daemonset','local-gateway',c['namespace']))

    def test_routes_detect_missing_hints_and_remote_fallback_when_local_is_down(self):
        c=example();k=FenceKube(c);ns=c['namespace']
        names={s+'-api' for s in tf.SERVICES if s!='minecraft'} | {'front','local-gateway'}
        k.objects[('services',None,ns)]={'items':[{'metadata':{'name':name},'spec':{'trafficDistribution':'PreferSameNode','internalTrafficPolicy':'Cluster'}} for name in names]}
        endpoints=[{'nodeName':n['name'],'conditions':{'ready':True},'hints':{'forNodes':[{'name':n['name']}]}} for n in c['nodes']]
        slices=[{'metadata':{'labels':{'kubernetes.io/service-name':name}},'endpoints':json.loads(json.dumps(endpoints))} for name in sorted(names)]
        identity=next(v for v in slices if v['metadata']['labels']['kubernetes.io/service-name']=='identity-api')
        identity['endpoints'][0]['conditions']['ready']=False
        k.objects[('endpointslices',None,ns)]={'items':slices}
        with redirect_stdout(io.StringIO()) as out:
            tf.route_status(c,k)
        self.assertIn('fallback=taskforge-91 policy=OK hints=OK',out.getvalue())
        identity['endpoints'][1].pop('hints')
        with redirect_stdout(io.StringIO()), self.assertRaisesRegex(ValueError,'not verified'):
            tf.route_status(c,k)

    def test_trace_marks_actual_cross_node_child(self):
        c=example();k=FenceKube(c);ns=c['namespace'];root='a'*32;child='b'*32
        for pod,node in [('edge','taskforge-91'),('education','taskforge-91'),('identity','taskforge-176')]:
            k.remember({'kind':'Pod','metadata':{'name':pod,'namespace':ns},'spec':{'nodeName':node}})
        logs='\n'.join([
            f'[pod/edge/local-gateway] TFDBG GATEWAY trace={root} request_time=1.2',
            f'[pod/education/education-api] TFPERF OP trace={root} kind=http.headers peer=identity-api child={child}',
            f'[pod/education/education-api] TFPERF SUMMARY trace={root} service=education-api method=GET route=/api/courses status=200 durationMs=1200',
            f'[pod/identity/identity-api] TFPERF SUMMARY trace={child} service=identity-api method=POST route=/api/internal/users/access-levels status=200 durationMs=300'])
        with patch.object(k,'run',return_value=logs), redirect_stdout(io.StringIO()) as out:
            tf.trace_route(c,k,root)
        self.assertIn('node=taskforge-91 pod=edge',out.getvalue())
        self.assertIn('node=taskforge-176 pod=identity status=200 durationMs=300 [CROSS-NODE]',out.getvalue())


if __name__ == '__main__':
    unittest.main()
