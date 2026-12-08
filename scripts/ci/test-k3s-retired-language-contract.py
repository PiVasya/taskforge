#!/usr/bin/env python3
"""Check every DB/build inventory agrees after retiring the separate language project."""
import json
from pathlib import Path
import re
import subprocess
import sys
import unittest
from unittest.mock import patch
from local_gateway_contract import assert_admin_feed_gateway

ROOT = Path(__file__).resolve().parents[2]
LAB = 'infrastructure/k8s/taskforge-yugabyte/'


def read(name):
    return (ROOT / name).read_text(encoding='utf-8-sig')


def node(source):
    return subprocess.check_output(['node','--input-type=module','-e',source], cwd=ROOT, text=True)


class Inventory(unittest.TestCase):
    def test_db_inventory_and_all_migrators_agree(self):
        data = json.loads(node("import {DATABASE_SERVICES} from './tools/k3s/manifest.mjs'; console.log(JSON.stringify(DATABASE_SERVICES));"))
        expected = {r['database'].removeprefix('taskforge_') for r in data}
        self.assertEqual(len(expected),11)
        self.assertEqual({r['connection'] for r in data},{'DefaultConnection'})
        for path,prefix in [('db/create-databases.sql','taskforge_'),('db/create-k3s-lab-databases.sql','taskforge_k3s_')]:
            names=re.findall(r"\('"+prefix+r"([a-z_]+)'\)", read(LAB+path))
            self.assertCountEqual(names,expected,path)
        self.assertCountEqual(re.search(r'^DBS=\((.*?)\)$',read(LAB+'local/init-secrets.sh'),re.M).group(1).split(),expected)
        loops = re.findall(r'^for db in (.*?); do$', read(LAB+'local/run-local.sh'),re.M)
        self.assertEqual(len(loops),2)
        for value in loops:
            self.assertCountEqual(value.split(),expected)
        smoke=read('scripts/ci/yugabyte-smoke.sh')
        self.assertCountEqual(re.findall(r"^\s*'([a-z_]+) services/[^']+ DefaultConnection'$",smoke,re.M),expected)
        self.assertCountEqual(re.search(r'^\s*for db in (.*?)\; do$',smoke,re.M).group(1).split(),expected)
        self.assertEqual(set(json.loads(read('tools/database-splitter/table-ownership-map.json'))),expected)
        migration_targets=re.findall(r'^\s*"([a-z-]+)\|services/',read('scripts/generate-migrations.sh'),re.M)
        self.assertCountEqual([('tasks' if name=='assignment' else name) for name in migration_targets],expected)

    def test_images_and_sources(self):
        p=subprocess.run([sys.executable,'scripts/ci/k3s-image-impact.py','--all'],input='',cwd=ROOT,text=True,check=True,capture_output=True)
        images={r['name'] for r in json.loads(p.stdout)['include']}
        self.assertEqual(len(images),27)
        self.assertTrue({'tasks-api','solutions-api','education-api','support-bot','rating-worker','code-analyzer','cpp-runner','node-agent','front'} <= images)
        self.assertFalse({'content-api','telegram-quiz-bot'} & images)
        for path in ('apps/web-ct','services/tasks/quiz-api','services/content/api','services/bots/telegram-quiz-bot'):
            self.assertFalse((ROOT/path).exists(),path)
        # No retired upstream in either the generated gateway or retained image.
        self.assertNotIn('content-api',read('apps/gateway/snippets/api-routes.conf'))

    def test_sse_guard_rejects_wrong_owner_and_earlier_override(self):
        config=node("import {gatewayConfig} from './tools/k3s/local/generate.mjs'; console.log(gatewayConfig());")
        with patch('local_gateway_contract.subprocess.check_output',return_value=config):
            assert_admin_feed_gateway()
        for selector in ('solution-events','task-solution-events'):
            pattern=r'(location ~\* \^/api/admin/'+selector+r'\$ \{[^}]*?)solutions-api'
            broken,n=re.subn(pattern,r'\1tasks-api',config)
            self.assertEqual(n,1)
            with patch('local_gateway_contract.subprocess.check_output',return_value=broken), self.assertRaises(AssertionError):
                assert_admin_feed_gateway()
        for override in ('  location ~* ^/api/admin/ { return 403; }\n','  location = /api/admin/task-solution-events { return 404; }\n'):
            broken=config.replace('  location = /health/gateway',override+'  location = /health/gateway',1)
            with patch('local_gateway_contract.subprocess.check_output',return_value=broken), self.assertRaises(AssertionError):
                assert_admin_feed_gateway()


if __name__ == '__main__':
    unittest.main(verbosity=2)
