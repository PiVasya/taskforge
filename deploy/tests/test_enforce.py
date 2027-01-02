import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from enforce import execute, plan


def obj(kind, name, uid, namespace="taskforge-v2", api="apps/v1", resource="deployments", owners=None, labels=None):
    metadata = {"name": name, "namespace": namespace, "uid": uid}
    if owners is not None:
        metadata["ownerReferences"] = owners
    if labels:
        metadata["labels"] = labels
    return {"apiVersion": api, "kind": kind, "namespace": namespace, "name": name, "uid": uid,
            "resource": resource, "metadata": metadata}


class EnforceTests(unittest.TestCase):
    def test_http01_ownership_chain_is_anchored_to_the_desired_certificate(self):
        root = obj("Certificate", "public-https", "cert", api="cert-manager.io/v1")
        children = [obj("CertificateRequest", "request", "req", owners=[{"uid": "cert"}], api="cert-manager.io/v1"),
                    obj("Order", "order", "ord", owners=[{"uid": "req"}], api="acme.cert-manager.io/v1"),
                    obj("Challenge", "challenge", "acme", owners=[{"uid": "ord"}], api="acme.cert-manager.io/v1"),
                    obj("Service", "solver", "serv", owners=[{"uid": "acme"}], api="v1", resource="services"),
                    obj("Endpoints", "solver", "ends", api="v1", resource="endpoints"),
                    obj("Pod", "solver", "pod", owners=[{"uid": "acme"}], api="v1", resource="pods")]
        orphan = obj("Pod", "stale", "old", owners=[{"uid": "missing"}], api="v1", resource="pods")
        result = plan([root], [root, *children, orphan], "taskforge-v2", "taskforge-v2-db")
        self.assertTrue(result["executable"])
        self.assertEqual(len(result["generated"]), len(children))
        self.assertEqual([x["name"] for x in result["delete"]], ["stale"])

    def test_two_extra_redis_roots_are_physically_deleted(self):
        desired = [obj("Deployment", "cache-redis-expected", "want", resource="deployments")]
        observed = [obj("Deployment", "cache-redis-expected", "want", resource="deployments"),
                    obj("Deployment", "cache-redis-extra-a", "extra-a", resource="deployments"),
                    obj("Deployment", "cache-redis-extra-b", "extra-b", resource="deployments")]
        result = plan(desired, observed, "taskforge-v2", "taskforge-v2-db")
        self.assertEqual([x["name"] for x in result["delete"]], ["cache-redis-extra-a", "cache-redis-extra-b"])
        self.assertTrue(result["executable"])

    def test_generated_children_survive_only_through_desired_uid_chain(self):
        deployment = obj("Deployment", "python-runner", "d1")
        rs = obj("ReplicaSet", "python-runner-abc", "r1", api="apps/v1", resource="replicasets",
                 owners=[{"uid": "d1", "controller": True}])
        pod = obj("Pod", "python-runner-abc-xyz", "p1", api="v1", resource="pods",
                  owners=[{"uid": "r1", "controller": True}])
        result = plan([deployment], [deployment, rs, pod], "taskforge-v2", "taskforge-v2-db")
        self.assertEqual(result["delete"], [])
        self.assertEqual(len(result["generated"]), 2)
        orphan = obj("Pod", "lost-pod", "p2", api="v1", resource="pods")
        result = plan([deployment], [deployment, rs, pod, orphan], "taskforge-v2", "taskforge-v2-db")
        self.assertEqual([x["name"] for x in result["delete"]], ["lost-pod"])

    def test_daemonset_controller_revision_is_generated_only_with_desired_owner(self):
        daemonset = obj("DaemonSet", "front", "ds1", resource="daemonsets")
        revision = obj("ControllerRevision", "front-abc", "cr1", api="apps/v1", resource="controllerrevisions",
                       owners=[{"uid": "ds1", "controller": True}])
        result = plan([daemonset], [daemonset, revision], "taskforge-v2", "taskforge-v2-db")
        self.assertEqual(result["delete"], [])
        self.assertEqual([x["name"] for x in result["generated"]], ["front-abc"])

        stale = obj("DaemonSet", "stale", "ds2", resource="daemonsets")
        stale_revision = obj("ControllerRevision", "stale-abc", "cr2", api="apps/v1",
                             resource="controllerrevisions", owners=[{"uid": "ds2", "controller": True}])
        result = plan([], [stale, stale_revision], "taskforge-v2", "taskforge-v2-db")
        self.assertEqual([x["name"] for x in result["delete"]], ["stale", "stale-abc"])

    def test_database_and_secret_data_are_never_auto_deleted(self):
        pvc = obj("PersistentVolumeClaim", "data", "v1", api="v1", resource="persistentvolumeclaims")
        db = obj("Deployment", "postgres", "d1", namespace="taskforge-v2-db")
        secret = obj("Secret", "unreviewed-secret", "s1", api="v1", resource="secrets")
        result = plan([], [pvc, db, secret], "taskforge-v2", "taskforge-v2-db")
        self.assertEqual(result["delete"], [])
        self.assertEqual(len(result["protected"]), 3)

    def test_unknown_resource_blocks_the_entire_mutation(self):
        custom = obj("Cluster", "foreign", "c1", namespace="taskforge-v2", api="postgresql.cnpg.io/v1", resource="clusters")
        stale = obj("Deployment", "stale", "s1")
        result = plan([], [custom, stale], "taskforge-v2", "taskforge-v2-db")
        self.assertFalse(result["executable"])
        self.assertEqual(result["conflict"][0]["name"], "foreign")

        class Fake:
            def delete_exact(self, item):
                raise AssertionError("No mutation is allowed while conflict exists")
        # execute() discovery is intentionally not mocked here; planner is the pure safety contract.
        self.assertEqual(result["delete"][0]["uid"], "s1")

    def test_controller_endpointslice_is_scoped_to_desired_service(self):
        service = obj("Service", "front", "svc", api="v1", resource="services")
        labels = {"kubernetes.io/service-name": "front",
                  "endpointslice.kubernetes.io/managed-by": "endpointslice-controller.k8s.io"}
        slice_obj = obj("EndpointSlice", "front-abc", "e1", api="discovery.k8s.io/v1",
                        resource="endpointslices", labels=labels)
        result = plan([service], [service, slice_obj], "taskforge-v2", "taskforge-v2-db")
        self.assertEqual(len(result["generated"]), 1)
        slice_obj["metadata"]["labels"]["kubernetes.io/service-name"] = "other"
        result = plan([service], [service, slice_obj], "taskforge-v2", "taskforge-v2-db")
        self.assertFalse(result["executable"])


if __name__ == "__main__":
    unittest.main()
