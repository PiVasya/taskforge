# Development logging policy

Keep `TASKFORGE_DEBUG_LOGS=1` by default in image builds, the local lab and the unified K3s cluster, including Production. Do not silently disable diagnostics during deployment. Frontend metadata diagnostics default to enabled; an explicit browser opt-out is retained. Detailed diagnostics must be **metadata-only**, not a copy of user traffic. Debug mode is not permission to log private data. No raw request/response body, query values, resolved user paths, credentials, submitted source/answers, filename, client-provided trace ID or exception message/stack in diagnostics. Use fixed event names, server-generated trace IDs, status, duration, byte/count metadata and exception type.

The gateway uses metadata access logging even in quiet mode. HTTP clients and middleware must not use the framework's default raw URL logging. Runners/analyzers retain result counts and timings without source/output. Do not turn off useful metadata logs to hide failures.

Minecraft is temporarily disabled by default in the unified cluster (`minecraftEnabled: false`); its database and integration code are retained. The local lab and an explicitly re-enabled Minecraft deployment keep its legacy payload-based debug logger off until it is safely replaced. Keep framework raw HTTP/SQL logging filters, source-map policy and student sandbox isolation intact. Historical logs are not automatically deleted or rewritten. Treat any older exported logs as sensitive.

For investigations use `TFDBG IN START`, `TFDBG OUT START`, `TFDBG IN END`, `TFDBG GATEWAY` and the runtime/queue event categories. Inspect authorized user data via the authenticated application, not by dumping HTTP payloads into logs.

## Latency investigation in the unified cluster

`TFPERF SUMMARY` is emitted for each completed request in the ten active .NET
APIs when debug logging is on. `TFPERF OP` contains individual operation
intervals, and `TFPERF POOL` reports sampled process-wide Npgsql pool occupancy.
The existing `TFDBG` events remain enabled. The Gateway logs validated response
trace IDs, the configured backend, upstream address, connection and header times.
Outbound HTTP records link to the independently generated child request ID only
for known internal API hosts. Client-supplied trace IDs are never accepted as
trusted IDs. Failed calls without a response may have no child link.

- `dbOpenMs` includes pool acquisition, physical connection setup and driver work;
  `dbPhysicalMs` is a nested physical-open measurement from Npgsql 10.
  Subtracting these totals is not an exact measurement of pool wait. Use pool
  occupancy and slow-open observations together.
- `sqlMs` measures EF relational command execution from the client side; it
  includes the network and server response. `readerMs` measures reader lifetime
  after execution, including result transfer, materialization and any pauses in
  consumption. `txMs` measures EF begin/commit/rollback. Direct ADO.NET commands
  that bypass EF are not covered by the EF observer.
- `redisMs` includes measured session, account-block, recovery, rate-limit and
  lazy multiplexer connection calls. `cacheMs` covers measured distributed-cache
  calls (the configured provider may be memory). `httpMs` covers handler time
  through response headers; `httpSendMs` and `httpReadMs` cover the instrumented
  call sites, including buffering/decoding where applicable. These are not
  mutually exclusive categories.
- Category totals are cumulative, not additive wall-clock time. `coveredMs` uses
  the union of measured intervals. `unmeasuredMs` is the remainder, not CPU time;
  it can include serialization, uninstrumented calls and logging/scheduling.
  `intervalsComplete=false` marks interval storage overflow. Streaming and
  WebSocket lifetimes are not ordinary request latency. The diagnostics add
  measurable overhead; compare all nodes with the same diagnostics enabled.

From the Fedora checkout, with the established cluster kubeconfig:

```bash
python3 scripts/diagnostics/latency.py mark 176
# Reproduce slow requests via the selected Gateway.
python3 scripts/diagnostics/latency.py collect 176
```

This produces a private ZIP in the home directory with current/available previous
container logs from both namespaces since the mark, before/after Pod placement,
image IDs, routing policy, optional read-only PostgreSQL statistics and cgroup counters,
and a ranked `slowest.txt`. It bypasses the website's per-file 2 MiB limit, but
cannot recover already rotated/deleted Pod logs. Treat the archive as sensitive.
No database reset, migration, configuration change or installation is performed by
this collector. It verifies the configured cluster membership before collecting.
