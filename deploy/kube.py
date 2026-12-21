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
            raise ValueError("Kubernetes command failed to complete: " + " ".join(args[:2])) from error
        if result.returncode:
            raise ValueError("Kubernetes command failed with exit " + str(result.returncode) + ": " +
                             " ".join(args[:2]))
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

    def list_metadata(self, api_version, resource, namespace):
        if "/" in api_version:
            group, version = api_version.split("/", 1)
            prefix = "/apis/" + group + "/" + version
        else:
            prefix = "/api/" + api_version
        items = []
        continuation = None
        for _ in range(20):
            query = {"limit": "200"}
            if continuation:
                query["continue"] = continuation
            path = prefix + "/namespaces/" + quote(namespace, safe="") + "/" + resource + "?" + urlencode(query)
            status, raw = self.api_request("GET", path, accept="application/json;as=PartialObjectMetadataList;v=v1;g=meta.k8s.io")
            require(status == 200, "Metadata inventory failed with HTTP " + str(status) + " for " + resource)
            result = json.loads(raw)
            require(result.get("kind") == "PartialObjectMetadataList", "API did not honor metadata-only inventory for " + resource)
            for item in result.get("items", []):
                item["apiVersion"] = api_version
                item["resource"] = resource
                item["namespace"] = namespace
                item["name"] = item.get("metadata", {}).get("name")
                item["uid"] = item.get("metadata", {}).get("uid")
            items.extend(result.get("items", []))
            continuation = result.get("metadata", {}).get("continue")
            if not continuation:
                return items
        raise ValueError("Metadata inventory exceeded 20 bounded pages for " + resource)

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
