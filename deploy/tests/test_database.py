import json
import sys
import unittest
from pathlib import Path
from unittest.mock import patch

REPO = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(REPO / "deploy" / "database"))
import manage
import schema_transition
import security


class DatabaseSourceTests(unittest.TestCase):
    def test_pgedge_allows_large_transactions_to_finish(self):
        config = manage.load_config(REPO / 'deploy' / 'cluster.example.json')
        parameters = manage.values(config)['pgEdge']['clusterSpec']['postgresql']['parameters']
        self.assertEqual(parameters['wal_receiver_timeout'], '30min')
        self.assertEqual(parameters['wal_sender_timeout'], '30min')
        self.assertEqual(parameters['spock.save_resolutions'], 'off')

    def test_replication_settings_reconcile_existing_spock_logging(self):
        config = {
            'dbNamespace': 'taskforge-v2-db',
            'database': {'appName': 'taskforge-pg'},
            'databaseNodes': [{'name': 'taskforge-91'}],
        }
        existing = {'spec': {'postgresql': {'parameters': {
            'wal_receiver_timeout': '30min',
            'wal_sender_timeout': '30min',
            'spock.save_resolutions': 'on',
        }}}}
        with patch.object(manage, 'kubectl', side_effect=[json.dumps(existing), 'patched']) as kubectl, \
             patch.object(manage, 'psql', return_value='1800000|1800000|off'):
            manage.ensure_replication_settings_config(config)
        patch_args = kubectl.call_args_list[1].args
        self.assertEqual(json.loads(patch_args[8]), {
            'spec': {'postgresql': {'parameters': {'spock.save_resolutions': 'off'}}}
        })

    def test_replication_verification_rejects_large_wal_backlog(self):
        config = {'databaseNodes': [{'name': 'taskforge-91'}]}
        with patch.object(manage, 'psql', return_value='3|2|2|0|15315597808'), \
             patch.object(manage.time, 'monotonic',
                          side_effect=[0, manage.REPLICATION_CATCHUP_TIMEOUT_SECONDS + 1]), \
             patch.object(manage.time, 'sleep'):
            with self.assertRaisesRegex(ValueError, 'catch up within 64 MiB.*lagBytes=15315597808'):
                manage.wait_for_replication(config)

    def test_database_tools_use_the_actual_repository_and_source_contracts(self):
        self.assertEqual(manage.ROOT, REPO)
        self.assertEqual(schema_transition.ROOT, REPO)
        self.assertEqual(security.ROOT, REPO)
        migrations = schema_transition.catalog()
        owners = schema_transition.target_tables()
        self.assertEqual(set(migrations), set(schema_transition.SERVICES))
        self.assertEqual(set(owners), set(schema_transition.SERVICES))
        self.assertEqual(len(migrations), 11)
        schema_transition.validate_contract_source()
        schema_transition.validate_redis_migrations()


if __name__ == "__main__":
    unittest.main()
