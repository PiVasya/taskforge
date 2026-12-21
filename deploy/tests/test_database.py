import sys
import unittest
from pathlib import Path

REPO = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(REPO / "deploy" / "database"))
import manage
import schema_transition
import security


class DatabaseSourceTests(unittest.TestCase):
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
