"""Dependency and concurrency regressions for the real operator functions."""
import json
from pathlib import Path
import subprocess
import tempfile
import threading
import unittest
from unittest.mock import patch

from test_deploy import example, tf, config
from test_schema_rollout import FenceKube
import maintenance


class DependencyTests(unittest.TestCase):
    def test_real_rendered_inventory_vpn_and_optional_minecraft(self):
        c = example()
        c['gatewayVpnPort'] = 38180
        c['nodes'][1]['roles']['compute'] = False
        names = json.loads(subprocess.check_output(['node', '--input-type=module', '-e',
            "import {localImageNames} from './tools/k3s/local/generate.mjs';console.log(JSON.stringify(localImageNames('all-api')));"],
            cwd=tf.ROOT, text=True))
        with tempfile.TemporaryDirectory() as temporary:
            path = Path(temporary)
            images = path/'images.json'
            images.write_text(json.dumps({n: f'ghcr.io/pivasya/taskforge-k3s-lab/{n}:'+'a'*40 for n in names}))
            for enabled in (False, True):
                c['minecraftEnabled'] = enabled
                out = path/str(enabled)
                tf.render_application(c, images, out)
                values = [v for stage in tf.STAGES[2:] for v in tf.resources(out/stage)]
                batches = [[v['metadata']['name'] for v in wave] for wave in tf.application_startup_plan(values)]
                self.assertEqual(len(batches), 4)
                first, workers, agents, edges = map(set, batches)
                self.assertTrue({'tasks-api','execution-api','solutions-api','front', 'identity-api',
                                 'code-analyzer--fedora','cpp-runner--taskforge-91'} <= first)
                self.assertEqual('minecraft-api' in first, enabled)
                self.assertEqual(workers, {'rating-worker','sql-worker--fedora','sql-worker--taskforge-91',
                                           'execution-worker--fedora','execution-worker--taskforge-91'})
                self.assertEqual(agents, {'taskforge-node-agent--'+n['name'] for n in c['nodes']})
                self.assertEqual(edges, {'local-gateway--'+n['name'] for n in c['nodes']})
                self.assertEqual(set().union(first, workers, agents, edges),
                                 {v['metadata']['name'] for v in values if v['kind'] in maintenance.CONTROLLERS})

    def test_missing_and_unknown_dependencies_fail_before_start(self):
        for names, message in (({'sql-worker--fedora','execution-api'}, 'Missing startup dependencies'),
                               ({'rating-worker','solutions-api'}, 'Missing startup dependencies'),
                               ({'new-worker'}, 'Unreviewed startup component')):
            with self.subTest(names=names), self.assertRaisesRegex(ValueError, message):
                maintenance.startup_batches(names)

    def test_disabled_language_does_not_block_other_enabled_runners(self):
        batches = maintenance.startup_batches({'execution-api','code-analyzer--fedora','cpp-runner--fedora','execution-worker--fedora'})
        self.assertEqual(set(batches[0]), {'execution-api','code-analyzer--fedora','cpp-runner--fedora'})
        self.assertEqual(batches[1], ['execution-worker--fedora'])


class ParallelStartupTests(unittest.TestCase):
    roots = {'identity-api', 'tasks-api', 'solutions-api', 'execution-api', 'front'}
    workers = {'sql-worker--fedora', 'sql-worker--taskforge-91', 'rating-worker'}
    agents = {'taskforge-node-agent--fedora'}
    edges = {'local-gateway--fedora', 'local-gateway--taskforge-91'}

    def setUp(self):
        self.c = example()
        self.k = FenceKube(self.c)
        self.ns = self.c['namespace']
        self.release = {'releaseId': 'fixture', 'images': {}}
        self.schema = {s: 'current' for s in tf.SERVICES}
        for name in sorted(self.roots | self.workers | self.agents | self.edges | {'redis', 'rabbitmq', 'seaweedfs', 'java-runner--fedora'}):
            kind = 'DaemonSet' if name in self.roots | self.agents | self.edges else 'Deployment'
            value = {'kind': kind, 'metadata': {'name': name, 'namespace': self.ns,
                        'annotations': {config.CLUSTER_LABEL: self.c['clusterId']}},
                     'spec': {'template': {'metadata': {}, 'spec': {'containers': [{'name': name, 'image': 'fixture'}]}}}}
            if kind == 'Deployment':
                value['spec']['replicas'] = 0 if name == 'java-runner--fedora' else 1
            self.k.remember(value)

    def pause(self):
        return maintenance.pause(self.c, self.k, self.release, self.schema, ack='drained')

    def active(self, name):
        kind = 'daemonset' if name in self.roots | self.agents | self.edges else 'deployment'
        value = self.k.get(kind, name, self.ns)
        if not value:
            return False
        if kind == 'daemonset':
            return maintenance.SELECTOR not in value['spec']['template']['spec'].get('nodeSelector', {})
        return value['spec']['replicas'] > 0

    def exercise_parallel(self, launch):
        # A barrier inside rollout status proves two waits overlap in time.
        # Separate activation barrier proves resume does not wait before it
        # has restored independent controllers. No sleeps or timing heuristics.
        base_run = self.k.run
        barriers = {name: threading.Barrier(2, timeout=5) for name in ('root','workers','edge')}
        pairs = {'tasks-api':'root','execution-api':'root','sql-worker--fedora':'workers',
                 'sql-worker--taskforge-91':'workers', **{name:'edge' for name in self.edges}}
        ready = set()
        lock = threading.Lock()
        def run(*args, **kw):
            if 'rollout' not in args:
                return base_run(*args, **kw)
            name = args[args.index('status')+1].split('/')[1]
            if name in self.roots | self.workers | self.agents | self.edges:
                wave = next(group for group in (self.roots, self.workers, self.agents, self.edges) if name in group)
                if not all(self.active(n) for n in wave):
                    raise ValueError('not all independent controllers activated before waiting')
                with lock:
                    if name in self.workers and not self.roots <= ready:
                        raise ValueError('worker before API readiness')
                    if name in self.agents and not (self.roots | self.workers) <= ready:
                        raise ValueError('agent before compute readiness')
                    if name in self.edges and not (self.roots | self.workers | self.agents) <= ready:
                        raise ValueError('gateway before application readiness')
                if name in pairs:
                    barriers[pairs[name]].wait()
                with lock:
                    ready.add(name)
            return base_run(*args, **kw)
        with patch.object(self.k, 'run', side_effect=run):
            launch()
        self.assertEqual(ready, self.roots | self.workers | self.agents | self.edges)

    def test_resume_parallel_activation_and_waits_with_dependencies(self):
        self.pause()
        original_patch = maintenance.patch_spec
        activation = threading.Barrier(2, timeout=5)
        def patch_spec(c, kube, obj, spec):
            if obj['metadata']['name'] in ('tasks-api', 'execution-api'):
                activation.wait()
            return original_patch(c, kube, obj, spec)
        with patch.object(maintenance, 'patch_spec', side_effect=patch_spec):
            self.exercise_parallel(lambda: maintenance.resume(self.c, self.k, self.release, self.schema))
        self.assertIsNone(self.k.get('configmap', maintenance.NAME, self.ns))
        self.assertFalse(self.active('java-runner--fedora'))

    def test_normal_up_uses_same_dependencies_and_parallel_waits(self):
        desired = [v for n,v in maintenance.live_controllers(self.c,self.k).items()
                   if n in self.roots | self.workers | self.agents | self.edges]
        # Begin without any application controller to expose accidental starts.
        for v in desired:
            self.k.objects.pop((v['kind'].lower(), v['metadata']['name'], self.ns))
        self.exercise_parallel(lambda: tf.apply_application(self.c, self.k, desired))

    def test_up_does_not_apply_dependent_wave_after_failed_api(self):
        desired = [v for n,v in maintenance.live_controllers(self.c,self.k).items()
                   if n in self.roots | self.workers | self.agents | self.edges]
        for v in desired:
            self.k.objects.pop((v['kind'].lower(), v['metadata']['name'], self.ns))
        original = self.k.run
        def fail(*args, **kw):
            if 'rollout' in args and 'daemonset/tasks-api' in args:
                raise ValueError('fixture tasks API unavailable')
            return original(*args, **kw)
        with patch.object(self.k, 'run', side_effect=fail), self.assertRaisesRegex(ValueError, 'tasks-api'):
            tf.apply_application(self.c, self.k, desired)
        self.assertEqual({e[2] for e in self.k.events if e[0] == 'apply'}, self.roots)
        self.assertFalse(any(self.active(n) for n in self.workers | self.agents | self.edges))

    def test_invalid_plan_does_not_write(self):
        desired = [self.k.get('deployment','sql-worker--fedora',self.ns)]
        with self.assertRaisesRegex(ValueError, 'Missing startup dependencies'):
            tf.apply_application(self.c, self.k, desired)
        self.assertEqual(self.k.events, [])

    def test_failed_wave_keeps_gateways_fenced_and_retry_restores_without_migration(self):
        self.pause()
        original = self.k.run
        def fail(*args, **kw):
            if 'rollout' in args and 'daemonset/tasks-api' in args:
                raise ValueError('fixture tasks API unavailable')
            return original(*args, **kw)
        with patch.object(self.k, 'run', side_effect=fail), self.assertRaisesRegex(ValueError, 'tasks-api'):
            maintenance.resume(self.c, self.k, self.release, self.schema)
        self.assertIsNotNone(self.k.get('configmap', maintenance.NAME, self.ns))
        self.assertTrue(self.active('tasks-api'))
        self.assertFalse(any(self.active(n) for n in self.workers | self.agents | self.edges))
        self.k.events.clear()
        maintenance.resume(self.c, self.k, self.release, self.schema)
        self.assertFalse(any(e[0]=='patch' and e[2] in self.roots for e in self.k.events))
        self.assertFalse(any(e[:2]==('create','Job') for e in self.k.events))
        self.assertIsNone(self.k.get('configmap', maintenance.NAME, self.ns))

    def test_reenter_after_partial_resume_preserves_original_replica_counts(self):
        original = self.pause()
        def interrupted(*args, **kw):
            raise ValueError('interrupted')
        with patch.object(maintenance, 'wait_controller', side_effect=interrupted), self.assertRaises(ValueError):
            maintenance.resume(self.c, self.k, self.release, self.schema)
        self.assertTrue(self.active('tasks-api'))
        saved = self.pause()
        self.assertEqual(original, saved)
        maintenance.assert_fenced(self.c, self.k, saved)
        self.assertFalse(self.active('tasks-api'))
        self.assertEqual(saved['paused']['rating-worker']['replicas'], 1)

    def test_resume_wait_rejects_unscheduled_daemonset(self):
        self.pause()
        self.k.objects[('daemonset','tasks-api',self.ns)]['status']['desiredNumberScheduled'] = 0
        with self.assertRaisesRegex(ValueError, 'tasks-api'):
            maintenance.resume(self.c, self.k, self.release, self.schema)
        self.assertIsNotNone(self.k.get('configmap',maintenance.NAME,self.ns))
        self.assertFalse(any(self.active(n) for n in self.edges))


if __name__ == '__main__':
    unittest.main()
