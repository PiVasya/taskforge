import json
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from cluster import await_system, wait_ready


class ClusterTests(unittest.TestCase):
    def test_system_allowlist_waits_for_initial_k3s_convergence(self):
        with patch("cluster.audit_system", side_effect=[ValueError("not ready"), None]) as audit, \
                patch("cluster.time.sleep") as sleep:
            await_system(object())
        self.assertEqual(audit.call_count, 2)
        sleep.assert_called_once_with(3)

    def test_migration_stage_does_not_wait_for_unapplied_workloads(self):
        with tempfile.TemporaryDirectory() as temporary:
            desired = Path(temporary)
            (desired / "inventory.json").write_text(json.dumps({"resources": [
                {"kind": "Job", "name": "migrate-tasks", "namespace": "taskforge-v2"},
                {"kind": "Deployment", "name": "future-api", "namespace": "taskforge-v2"}
            ]}))

            class FakeKube:
                def __init__(self):
                    self.calls = []

                def run(self, *args, **kwargs):
                    self.calls.append(args)
                    return ""

            kube = FakeKube()
            wait_ready({"namespace": "taskforge-v2"}, kube, desired, workloads=False)
            self.assertEqual(len(kube.calls), 1)
            self.assertIn("job/migrate-tasks", kube.calls[0])
            self.assertFalse(any("rollout" in call for call in kube.calls))

            wait_ready({"namespace": "taskforge-v2"}, kube, desired)
            self.assertTrue(any("rollout" in call and "deployment/future-api" in call
                                for call in kube.calls))


if __name__ == "__main__":
    unittest.main()
