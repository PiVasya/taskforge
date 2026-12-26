# Minecraft integration credentials

The Minecraft API and the Folia plugin use two independent 256-bit credentials:

- `MINECRAFT_PLUGIN_KEY` / `taskforge.pluginKey` authenticates plugin requests to the API.
- `MINECRAFT_WEBHOOK_KEY` / `security.taskforgeKey` authenticates API requests to the plugin's link-code endpoint.

`deploy/secrets.py` stores the pair in `/var/lib/taskforge/minecraft-credentials.json` with mode `0600` and creates the dedicated `taskforge-minecraft-secrets` Kubernetes Secret. The Minecraft API alone imports that Secret. Do not copy credentials into Git, ConfigMaps, command-line arguments, logs, or chat.

The cluster config names the host with `minecraftServerNode`. The renderer uses that node's WireGuard address for the API-to-plugin webhook on TCP 25566 and emits an egress rule for only that address and port. The plugin binds its HTTP listener on that host at TCP 25566.

When rotating credentials on a running server, generate a fresh pair, atomically update the private state file and Kubernetes Secret, update the plugin's `taskforge.pluginKey` and `security.taskforgeKey`, roll only `minecraft-api`, then run `/tflink reload` from the Folia console. Verify plugin-to-API requests stop returning 401 and the API's authenticated health probe reaches the plugin. A full Minecraft server restart is not required for a config-only key rotation.
