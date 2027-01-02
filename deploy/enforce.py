#!/usr/bin/env python3
"""Explicit closed-world plan for TaskForge namespaces; never deletes database state."""
from __future__ import annotations

import copy

from config import require

ROOT_DELETE_ORDER = ("Deployment", "DaemonSet", "Job", "Service", "NetworkPolicy", "ConfigMap",
                     "ServiceAccount", "Role", "RoleBinding")
ROOT_DELETE = set(ROOT_DELETE_ORDER)
CHILD_DELETE = {"ReplicaSet", "Pod", "ControllerRevision"}
PROTECTED = {"Secret", "PersistentVolumeClaim", "PersistentVolume", "StatefulSet"}
EXTERNAL = {("ConfigMap", "kube-root-ca.crt"), ("ServiceAccount", "default"),
            ("Secret", "taskforge-app-secrets"), ("Secret", "taskforge-s3-secrets"),
            ("Secret", "taskforge-minecraft-secrets"),
            ("Secret", "taskforge-sql-secrets"), ("Secret", "taskforge-energy-redis"),
            ("Secret", "taskforge-node-cache-redis"), ("Secret", "taskforge-code-analyzer-private"),
            ("Secret", "taskforge-code-analyzer-public")}
SYSTEM_CONTROLLERS = ("endpointslice-controller.k8s.io", "endpoint-slice-mirroring-controller.k8s.io")


def key(item):
    return item["apiVersion"], item["kind"], item.get("namespace"), item["name"]


def public(item):
    return {"apiVersion": item["apiVersion"], "kind": item["kind"], "namespace": item.get("namespace"),
            "name": item["name"], "uid": item.get("uid")}


def owned_by_desired(item, by_uid, desired_uids):
    seen = set()
    current = item
    while True:
        references = current.get("metadata", {}).get("ownerReferences", [])
        if not references:
            return False
        reference = next((r for r in references if r.get("controller") is True), references[0])
        uid = reference.get("uid")
        if uid in desired_uids:
            return True
        if not uid or uid in seen or uid not in by_uid:
            return False
        seen.add(uid)
        current = by_uid[uid]


def plan(desired, observed, app_namespace, db_namespace):
    desired = [copy.deepcopy(x) for x in desired]
    desired_keys = {key(x) for x in desired}
    desired_uids = {x["uid"] for x in observed if key(x) in desired_keys and x.get("uid")}
    edge_cert_uids = {x["uid"] for x in observed if key(x) in desired_keys and x.get("uid")
                      and x["apiVersion"] == "cert-manager.io/v1" and x["kind"] == "Certificate"
                      and x["name"] == "public-https" and x.get("namespace") == app_namespace}
    desired_services = {x["name"] for x in desired if x["kind"] == "Service" and x.get("namespace") == app_namespace}
    by_uid = {x.get("uid"): x for x in observed if x.get("uid")}
    if edge_cert_uids:
        desired_services.update(x["name"] for x in observed if x["kind"] == "Service"
                                and x.get("namespace") == app_namespace
                                and owned_by_desired(x, by_uid, edge_cert_uids))
    deletes, conflicts, generated, protected = [], [], [], []
    for item in observed:
        identity = key(item)
        if identity in desired_keys:
            continue
        kind, name, namespace = item["kind"], item["name"], item.get("namespace")
        if namespace == db_namespace:
            protected.append({**public(item), "reason": "database namespace is managed only by the reviewed pgEdge installer"})
            continue
        if namespace != app_namespace:
            continue
        if (kind, name) in EXTERNAL or kind == "Event":
            generated.append({**public(item), "reason": "explicit platform default or event"})
            continue
        # Keep transient HTTP-01 resources only while tied to our actual Certificate UID.
        if (kind in {"CertificateRequest", "Order", "Challenge", "Ingress", "Pod", "Service", "EndpointSlice"}
                and edge_cert_uids and owned_by_desired(item, by_uid, edge_cert_uids)):
            generated.append({**public(item), "reason": "cert-manager child of the public HTTPS certificate"})
            continue
        if kind in CHILD_DELETE and owned_by_desired(item, by_uid, desired_uids):
            generated.append({**public(item), "reason": "controller owner UID chain reaches desired workload"})
            continue
        if kind == "Endpoints" and name in desired_services:
            generated.append({**public(item), "reason": "EndPoints for desired Service"})
            continue
        if kind == "EndpointSlice":
            labels = item.get("metadata", {}).get("labels", {})
            if labels.get("kubernetes.io/service-name") in desired_services and labels.get(
                    "endpointslice.kubernetes.io/managed-by") in SYSTEM_CONTROLLERS:
                generated.append({**public(item), "reason": "controller-managed EndpointSlice for desired Service"})
                continue
        if kind in ROOT_DELETE or kind in CHILD_DELETE:
            deletes.append({**public(item), "resource": item["resource"], "reason": "not present in approved desired"})
        elif kind in PROTECTED:
            protected.append({**public(item), "reason": "stateful or credential material is never auto-deleted"})
        else:
            conflicts.append({**public(item), "reason": "unknown kind or generated-child contract; review explicitly"})
    order = {kind: index for index, kind in enumerate(ROOT_DELETE_ORDER)}
    deletes.sort(key=lambda x: (order.get(x["kind"], 100), x["namespace"], x["name"], x["uid"] or ""))
    conflicts.sort(key=lambda x: (x["kind"], x["namespace"] or "", x["name"]))
    return {"delete": deletes, "conflict": conflicts, "generated": generated, "protected": protected,
            "executable": not conflicts and all(x.get("uid") for x in deletes)}


def discover(kube, namespace):
    core = kube.raw("/api/v1")
    resources = [("v1", r) for r in core.get("resources", [])]
    groups = kube.raw("/apis")
    for group in groups.get("groups", []):
        version = group["preferredVersion"]["groupVersion"]
        listing = kube.raw("/apis/" + version)
        resources.extend((version, r) for r in listing.get("resources", []))
    result = []
    for api_version, resource in sorted(resources, key=lambda x: (x[0], x[1]["name"])):
        if not resource.get("namespaced") or "/" in resource["name"] or "list" not in resource.get("verbs", []):
            continue
        result.extend(kube.list_metadata(api_version, resource["name"], namespace, resource["kind"]))
    return result


def execute(kube, c, desired, *, apply_deletes):
    observed = discover(kube, c["namespace"]) + discover(kube, c["dbNamespace"])
    result = plan(desired, observed, c["namespace"], c["dbNamespace"])
    if apply_deletes:
        require(result["executable"], "Closed-world enforce is blocked by unknown resources or missing UID")
        for item in result["delete"]:
            kube.delete_exact(item)
    return result
