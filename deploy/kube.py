#!/usr/bin/env python3
"""Small kubectl/API adapter. Credentials are never logged or placed in argv."""
from __future__ import annotations

import base64
import http.client
import json
import ssl
import subprocess
import tempfile
from pathlib import Path
from urllib.parse import quote, urlencode, urlsplit

from config import require


def command_summary(args):
    parts = ["kubectl"]
    for value in args[:6]:
        part = str(value)
        if len(part) > 120:
            part = part[:117] + "..."
        parts.append(part)
    return " ".join(parts)


class Kube:
    def __init__(self, c, kubeconfig):
        self.c = c
        self.kubeconfig = str(Path(kubeconfig).expanduser().resolve())

    def run(self, *args, data=None, timeout=120):
        command = ["kubectl", "--kubeconfig", self.kubeconfig, "--request-timeout=60s", *map(str, args)]
        try:
            result = subprocess.run(command, input=data, text=True, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                                    timeout=timeout)
        except (OSError, subprocess.TimeoutExpired) as error:
            raise ValueError("Kubernetes command failed to complete: " + command_summary(args)) from error
        if result.returncode:
            message = "Kubernetes command failed with exit " + str(result.returncode) + ": " + command_summary(args)
            # kubectl's stderr contains the useful API reason (for example an
            # ImagePullBackOff rollout), while stdin-backed create/apply may
            # contain secret-bearing manifests and must stay out of errors.
            if data is None and result.stderr:
                detail = " ".join(result.stderr.split())
                if len(detail) > 400:
                    detail = detail[:397] + "..."
                message += ": " + detail
            raise ValueError(message)
        return result.stdout

    def get(self, kind, name, namespace=None):
        args = [] if namespace is None else ["-n", namespace]
        raw = self.run(*args, "get", kind, name, "--ignore-not-found", "-o", "json")
        return json.loads(raw) if raw.strip() else None

    def create(self, obj):
        self.run("create", "-f", "-", data=json.dumps(obj))

    def apply(self, path):
        self.run("apply", "-f", str(path), timeout=300)

    def raw(self, path):
        return json.loads(self.run("get", "--raw=" + path))

    def api_request(self, method, path, *, body=None, accept="application/json"):
        config = json.loads(self.run("config", "view", "--minify", "--raw", "-o", "json"))
        cluster = config["clusters"][0]["cluster"]
        user = config["users"][0]["user"]
        server = urlsplit(cluster["server"])
        require(server.scheme == "https" and server.hostname == urlsplit(self.c["apiEndpoint"]).hostname and
                server.port == 6443, "Refusing API request through an unexpected Kubernetes endpoint")
        require(user.get("client-certificate-data") and user.get("client-key-data"), "Expected local K3s client certificate")
        with tempfile.TemporaryDirectory(prefix="taskforge-kube-tls-") as temporary:
            directory = Path(temporary)
            ca, cert, key = directory / "ca.crt", directory / "client.crt", directory / "client.key"
            ca.write_bytes(base64.b64decode(cluster["certificate-authority-data"]))
            cert.write_bytes(base64.b64decode(user["client-certificate-data"]))
            key.write_bytes(base64.b64decode(user["client-key-data"]))
            key.chmod(0o600)
            context = ssl.create_default_context(cafile=str(ca))
            context.load_cert_chain(str(cert), str(key))
            connection = http.client.HTTPSConnection(server.hostname, server.port, context=context, timeout=60)
            payload = json.dumps(body) if body is not None else None
            connection.request(method, path, body=payload,
                               headers={"Content-Type": "application/json", "Accept": accept})
            response = connection.getresponse()
            raw = response.read()
            status = response.status
            connection.close()
        return status, raw

    def list_metadata(self, api_version, resource, namespace, resource_kind):
        if "/" in api_version:
            group, version = api_version.split("/", 1)
            prefix = "/apis/" + group + "/" + version
        else:
            prefix = "/api/" + api_version
        items = []
        continuation = None
        seen_continuations = set()
        while True:
            query = {"limit": "200"}
            if continuation:
                query["continue"] = continuation
            path = prefix + "/namespaces/" + quote(namespace, safe="") + "/" + resource + "?" + urlencode(query)
            status, raw = self.api_request("GET", path, accept="application/json;as=PartialObjectMetadataList;v=v1;g=meta.k8s.io")
            require(status == 200, "Metadata inventory failed with HTTP " + str(status) + " for " + resource)
            result = json.loads(raw)
            require(result.get("kind") == "PartialObjectMetadataList", "API did not honor metadata-only inventory for " + resource)
            page_items = result.get("items")
            require(page_items is None or isinstance(page_items, list),
                    "Metadata inventory returned invalid items for " + resource)
            page_items = page_items or []
            for item in page_items:
                item["apiVersion"] = api_version
                item["resource"] = resource
                item["namespace"] = namespace
                # PartialObjectMetadata deliberately omits the concrete kind.
                # Restore it from API discovery so closed-world audits compare
                # resources against their real Kinds (Deployment, Service, etc.).
                item["kind"] = resource_kind
                item["name"] = item.get("metadata", {}).get("name")
                item["uid"] = item.get("metadata", {}).get("uid")
            items.extend(page_items)
            continuation = (result.get("metadata") or {}).get("continue")
            if not continuation:
                return items
            require(continuation not in seen_continuations,
                    "Metadata inventory repeated a continuation token for " + resource)
            seen_continuations.add(continuation)

    def delete_exact(self, item):
        """DELETE with a server-enforced UID precondition, not name-only kubectl delete."""
        api_version = item["apiVersion"]
        if "/" in api_version:
            group, version = api_version.split("/", 1)
            prefix = "/apis/" + group + "/" + version
        else:
            prefix = "/api/" + api_version
        path = prefix + "/namespaces/" + quote(item["namespace"], safe="") + "/" + item["resource"] + "/" + quote(item["name"], safe="")
        body = {"apiVersion": "v1", "kind": "DeleteOptions", "preconditions": {"uid": item["uid"]}}
        status, _ = self.api_request("DELETE", path, body=body)
        require(status in (200, 202, 404), "Exact-UID delete rejected with HTTP " + str(status) +
                " for " + item["kind"] + "/" + item["name"])
