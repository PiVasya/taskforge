# Development logging policy

Keep `TASKFORGE_DEBUG_LOGS=1` by default in image builds, the local lab and the unified K3s cluster, including Production. Do not silently disable diagnostics during deployment. Frontend metadata diagnostics default to enabled; an explicit browser opt-out is retained. Detailed diagnostics must be **metadata-only**, not a copy of user traffic. Debug mode is not permission to log private data. No raw request/response body, query values, resolved user paths, credentials, submitted source/answers, filename, client-provided trace ID or exception message/stack in diagnostics. Use fixed event names, server-generated trace IDs, status, duration, byte/count metadata and exception type.

The gateway uses metadata access logging even in quiet mode. HTTP clients and middleware must not use the framework's default raw URL logging. Runners/analyzers retain result counts and timings without source/output. Do not turn off useful metadata logs to hide failures.

Minecraft is temporarily disabled by default in the unified cluster (`minecraftEnabled: false`); its database and integration code are retained. The local lab and an explicitly re-enabled Minecraft deployment keep its legacy payload-based debug logger off until it is safely replaced. Keep framework raw HTTP/SQL logging filters, source-map policy and student sandbox isolation intact. Historical logs are not automatically deleted or rewritten. Treat any older exported logs as sensitive.

For investigations use `TFDBG IN START`, `TFDBG OUT START`, `TFDBG IN END`, `TFDBG GATEWAY` and the runtime/queue event categories. Inspect authorized user data via the authenticated application, not by dumping HTTP payloads into logs.
