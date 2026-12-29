#!/usr/bin/env python3
"""Create/reuse private credentials without printing or rotating them implicitly."""
from __future__ import annotations

import base64
import json
import os
import re
import stat
import subprocess
import tempfile
from pathlib import Path

from config import require

OWNER = "taskforge.io/cluster-id"


def token_hex(length):
    return os.urandom(length).hex()


def private(path):
    path = Path(path)
    require(path.is_file() and not path.is_symlink(), "Missing private credential file: " + path.name)
    info = path.stat()
    require(info.st_uid == os.getuid() and stat.S_IMODE(info.st_mode) == 0o600,
            "Credential files must be owner-only mode 0600: " + path.name)


def write_private(path, value):
    path = Path(path)
    require(not path.exists() and not path.is_symlink(), "Refusing to overwrite credentials: " + path.name)
    require(not path.resolve().is_relative_to(Path(__file__).resolve().parents[1]),
            "Credentials must remain outside the source repository")
    path.parent.mkdir(mode=0o700, parents=True, exist_ok=True)
    fd = os.open(path, os.O_CREAT | os.O_EXCL | os.O_WRONLY | os.O_NOFOLLOW, 0o600)
    with os.fdopen(fd, "w", encoding="utf-8") as stream:
        if isinstance(value, (dict, list)):
            json.dump(value, stream, indent=2)
            stream.write("\n")
        else:
            stream.write(value)


class Secrets:
    def __init__(self, c, kube, state):
        self.c = c
        self.kube = kube
        self.state = Path(state)

    def get(self, name):
        return self.kube.get("secret", name, self.c["namespace"])

    def ensure(self, name, values):
        encoded = {key: base64.b64encode(value.encode()).decode() for key, value in values.items()}
        old = self.get(name)
        if old:
            require(old["metadata"].get("annotations", {}).get(OWNER) == self.c["clusterId"] and
                    old.get("data", {}) == encoded, "Existing Secret differs; no implicit rotation: " + name)
            return
        self.kube.create({"apiVersion": "v1", "kind": "Secret", "type": "Opaque",
                          "metadata": {"name": name, "namespace": self.c["namespace"],
                                       "annotations": {OWNER: self.c["clusterId"],
                                                       "taskforge.io/reviewed": "true"}}, "data": encoded})

    def one_password(self, file_name, secret_name):
        path = self.state / file_name
        if not path.exists():
            require(self.get(secret_name) is None, "Restore the original credential for " + secret_name)
            write_private(path, {"password": token_hex(32)})
        private(path)
        value = json.loads(path.read_text())
        require(set(value) == {"password"} and re.fullmatch(r"[a-f0-9]{64}", value["password"]),
                "Invalid credential: " + file_name)
        return value["password"]

    def minecraft_credentials(self):
        path = self.state / "minecraft-credentials.json"
        secret_name = "taskforge-minecraft-secrets"
        if not path.exists():
            require(self.get(secret_name) is None,
                    "Restore the original private credentials for " + secret_name)
            write_private(path, {"plugin": token_hex(32), "webhook": token_hex(32)})
        private(path)
        value = json.loads(path.read_text())
        require(set(value) == {"plugin", "webhook"} and
                all(re.fullmatch(r"[a-f0-9]{64}", value[key]) for key in value),
                "Invalid Minecraft credential inventory")
        return value

    def support_bot_credentials(self):
        path = self.state / "support-bot-credentials.json"
        private(path)
        value = json.loads(path.read_text())
        require(isinstance(value, dict) and set(value) in ({"token"}, {"token", "supportGroupId"}),
                "Invalid support-bot credential inventory")
        token = value.get("token")
        require(isinstance(token, str) and re.fullmatch(r"[0-9]{5,15}:[A-Za-z0-9_-]{20,128}", token),
                "Invalid Telegram bot token in support-bot-credentials.json")
        group_id = value.get("supportGroupId", "")
        require(isinstance(group_id, str) and (not group_id or re.fullmatch(r"-?[0-9]{1,20}", group_id)),
                "Invalid Telegram support group id in support-bot-credentials.json")
        return {"SUPPORT_BOT_TOKEN": token, "SUPPORT_BOT_GROUP_ID": group_id}

    def ensure_support_bot(self):
        self.ensure("taskforge-support-bot-secrets", self.support_bot_credentials())

    def ensure_all(self):
        # Keep the Telegram token in a dedicated Secret mounted only by support-bot.
        self.ensure_support_bot()
        path = self.state / "application-credentials.json"
        fields = ("jwt", "internal", "rabbit", "s3Access", "s3Secret", "s3Admin",
                  "sqlPostgres", "sqlMysql", "sqlMarker")
        if not path.exists():
            for name in ("taskforge-app-secrets", "taskforge-s3-secrets", "taskforge-sql-secrets"):
                require(self.get(name) is None, "Existing Secret requires its original private credentials: " + name)
            write_private(path, {key: token_hex(48 if key == "jwt" else 32) for key in fields})
        private(path)
        raw = json.loads(path.read_text())
        require(set(raw) == set(fields) and all(re.fullmatch(r"[a-f0-9]+", v) and len(v) >= 48 for v in raw.values()),
                "Invalid application credential inventory")
        self.ensure("taskforge-app-secrets", {
            "Jwt__Key": raw["jwt"], "Jwt__SigningKey": raw["jwt"], "InternalApi__Key": raw["internal"],
            "TaskForgeInternalApi__ApiKey": raw["internal"], "TaskForge__InternalKey": raw["internal"],
            "RabbitMq__Password": raw["rabbit"], "RABBITMQ_PASSWORD": raw["rabbit"],
            "S3__AccessKey": raw["s3Access"], "S3__SecretKey": raw["s3Secret"]})
        if self.c.get("minecraftEnabled"):
            minecraft = self.minecraft_credentials()
            self.ensure("taskforge-minecraft-secrets", {
                "MINECRAFT_PLUGIN_KEY": minecraft["plugin"],
                "MINECRAFT_WEBHOOK_KEY": minecraft["webhook"],
            })
        self.ensure("taskforge-s3-secrets", {"S3_ACCESS_KEY": raw["s3Access"], "S3_SECRET_KEY": raw["s3Secret"],
                                               "S3_ADMIN_PASSWORD": raw["s3Admin"]})
        self.ensure("taskforge-sql-secrets", {
            "SQL_POSTGRES_PASSWORD": raw["sqlPostgres"], "SQL_MYSQL_PASSWORD": raw["sqlMysql"],
            "SQL_SANDBOX_MARKER": raw["sqlMarker"],
            "SQL_POSTGRES_RUNTIME_DIGEST": self.c["sqlImages"]["postgres"].split("@")[1],
            "SQL_MYSQL_RUNTIME_DIGEST": self.c["sqlImages"]["mysql"].split("@")[1]})
        host_node_metrics = self.one_password("host-node-metrics-credentials.json", "taskforge-host-node-metrics")
        self.ensure("taskforge-host-node-metrics", {"token": host_node_metrics})
        energy = self.one_password("energy-redis-credentials.json", "taskforge-energy-redis")
        self.ensure("taskforge-energy-redis", {"password": energy})
        cache = self.one_password("node-cache-redis-credentials.json", "taskforge-node-cache-redis")
        connection = "node-cache-redis:6379,password=" + cache + ",abortConnect=false"
        self.ensure("taskforge-node-cache-redis", {"password": cache, "REDIS_PASSWORD": cache,
                                                     "ConnectionStrings__Redis": connection,
                                                     "Redis__ConnectionString": connection})
        key = self.state / "code-analyzer-private.pem"
        if not key.exists():
            require(self.get("taskforge-code-analyzer-private") is None and
                    self.get("taskforge-code-analyzer-public") is None,
                    "Restore the original execution signing key; no automatic rotation")
            with tempfile.TemporaryDirectory(dir=self.state) as temporary:
                candidate = Path(temporary) / "key.pem"
                subprocess.run(["openssl", "genpkey", "-algorithm", "RSA", "-pkeyopt", "rsa_keygen_bits:3072",
                                "-out", str(candidate)], check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
                candidate.chmod(0o600)
                os.link(candidate, key)
        private(key)
        subprocess.run(["openssl", "pkey", "-in", str(key), "-check", "-noout"], check=True,
                       stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        public = subprocess.check_output(["openssl", "pkey", "-in", str(key), "-pubout"],
                                         stderr=subprocess.DEVNULL).decode()
        description = subprocess.check_output(["openssl", "pkey", "-pubin", "-text", "-noout"], input=public.encode(),
                                              stderr=subprocess.DEVNULL)
        bits = re.search(rb"Public-Key: \((\d+) bit\)", description)
        require(bits and int(bits[1]) >= 3072 and b"Modulus:" in description, "Execution key must be RSA >=3072 bits")
        self.ensure("taskforge-code-analyzer-private", {"private.pem": key.read_text()})
        self.ensure("taskforge-code-analyzer-public", {"public.pem": public})
