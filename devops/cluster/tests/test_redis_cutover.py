import sys
import unittest
from pathlib import Path
from unittest.mock import patch

HERE = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(HERE))
import tf
import schema_transition as schema
from ysql_security import role_name


class RedisCutoverTests(unittest.TestCase):
    def test_only_exact_additive_history_and_relation_set_are_accepted(self):
        service = 'identity'
        additions = schema.REDIS_ADDITIONS[service]
        tables = {'Users'} | additions
        first = '20260101000000_Initial'
        next_id = '20261215000000_MoveGlobalRedisState'
        def rows(names):
            return [{'name': name, 'kind': 'r', 'owner': role_name(service), 'attached': None} for name in names]
        self.assertEqual(schema.classify(service, rows({'Users',schema.HISTORY}), [first], [first,next_id], tables), 'additive')
        self.assertEqual(schema.classify(service, rows(tables|{schema.HISTORY}), [first,next_id], [first,next_id], tables), 'current')
        for names in ({schema.HISTORY}, {'Users',schema.HISTORY,'Unexpected'}, {'Users',schema.HISTORY,next(iter(additions))}):
            with self.assertRaises(ValueError):
                schema.classify(service, rows(names), [first], [first,next_id], tables)
        with self.assertRaises(ValueError):
            schema.classify(service, rows({'Users',schema.HISTORY}), [first], [first,'20261215000000_Unknown'], tables)

    def test_absent_native_migrations_block_cutover(self):
        with patch.object(schema, 'catalog', return_value={s:['20260101000000_Initial'] for s in schema.REDIS_ADDITIONS}), \
             patch.object(schema, 'target_tables', return_value={s:list(v) for s,v in schema.REDIS_ADDITIONS.items()}):
            with self.assertRaisesRegex(ValueError, 'Generate and review'):
                schema.validate_redis_migrations()

    def test_new_app_secret_has_no_shared_redis_connection(self):
        raw = {k:'a'*64 for k in ('jwt','internal','redis','rabbit','s3Access','s3Secret','s3Admin','sqlPostgres','sqlMysql','sqlMarker')}
        c = {'sqlImages': {k:k+'@sha256:'+'b'*64 for k in ('postgres','mysql')}}
        result = tf.secret_values(c, raw)['taskforge-app-secrets']
        self.assertEqual(result['Jwt__Key'], raw['jwt'])
        self.assertEqual(result['InternalApi__Key'], raw['internal'])
        self.assertFalse(any('redis' in k.lower() for k in result))
        del raw['redis']
        self.assertEqual(result, tf.secret_values(c, raw)['taskforge-app-secrets'])
