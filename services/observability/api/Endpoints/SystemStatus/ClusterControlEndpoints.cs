using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TaskForge.Observability.Api.Data;
using TaskForge.Observability.Api.Domain;
using TaskForge.Observability.Api.Services.Cluster;

namespace TaskForge.Observability.Api.Endpoints;

internal static partial class ObservabilityApiEndpoints
{
    private static WebApplication MapClusterControlEndpoints(WebApplication app)
    {
        if (!app.Configuration.GetValue("ClusterControl:Enabled", false)) return app;
        app.MapPost("/api/internal/cluster/worker-access", async (WorkerAccess request, ObservabilityDbContext db,
            KubernetesClusterService kubernetes, CancellationToken ct) =>
        {
            var state = await db.ClusterControlStates.AsNoTracking().SingleOrDefaultAsync(x => x.Id == 1, ct);
            var registry = ClusterControlModel.Nodes(state);
            if (state is { Revision: > 0 } && registry.Count == 0) return Results.StatusCode(409);
            return await kubernetes.CanAcceptWorkAsync(request, registry, ct)
                ? Results.NoContent() : Results.StatusCode(409);
        });
        app.MapGet("/api/admin/cluster/topology", ReadTopologyAsync);
        app.MapPut("/api/admin/cluster/topology/nodes/{nodeId}", UpdateNodeAsync);
        app.MapPut("/api/admin/cluster/topology/nodes/{nodeId}/compute/{workload}", UpdateComputeAsync);
        app.MapPost("/api/admin/cluster/topology/nodes/{nodeId}/compute/{workload}/restart", RestartComputeAsync);
        app.MapPost("/api/admin/cluster/topology/controller", SetControllerAsync);
        app.MapPost("/api/admin/cluster/topology/dns-mode", SetDnsModeAsync);
        app.MapPost("/api/internal/cluster-agent/{nodeId}/report", ReportAgentAsync);
        app.MapGet("/api/internal/cluster-agent/{nodeId}/control", ReadAgentControlAsync);
        return app;
    }

    private static async Task<IResult> ReadTopologyAsync(HttpContext http, ObservabilityDbContext db,
        KubernetesClusterService kubernetes, IConfiguration cfg, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!IsSuperAdmin(http, cfg)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        var state = await EnsureTopologyStateAsync(db, kubernetes, ct);
        var nodes = ClusterControlModel.Nodes(state);
        var actual = (await kubernetes.ReadClusterNodeRolesAsync(ct)).ToDictionary(x => x.Id, StringComparer.Ordinal);
        var priority = nodes.Count == 0 ? 100 : nodes.Max(x => x.Priority) + 1;
        foreach (var physical in actual.Values.OrderBy(x => x.Id, StringComparer.Ordinal))
        {
            if (nodes.Any(node => node.Id == physical.Id)) continue;
            nodes.Add(new(physical.Id, physical.FullApi, physical.Compute, physical.FullApi, true, false,
                priority++, physical.OriginIp, "", state?.Revision ?? 0,
                new Dictionary<string, int>(), new Dictionary<string, string>()));
        }
        var observations = await db.ClusterNodeObservations.AsNoTracking().ToDictionaryAsync(x => x.NodeId, ct);
        var expectedDatabases = actual.Values.Where(n => n.Database).Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        var databases = await db.ClusterDatabaseObservations.AsNoTracking().ToDictionaryAsync(x => x.NodeId, ct);
        var audits = await db.ClusterControlAudits.AsNoTracking().OrderByDescending(x => x.Revision).Take(50).ToArrayAsync(ct);
        var now = DateTimeOffset.UtcNow;
        // A database-only node has no local API to write observations. Probe it
        // directly, without writing another node's replicated observation row.
        var probes = await Task.WhenAll(actual.Values.Where(n => n.DatabaseReady &&
                (!databases.TryGetValue(n.Id, out var observation) || ClusterControlModel.DatabaseHealth(observation, now, expectedDatabases) == "Unknown"))
            .Select(async n => (n.Id, Report: await ProbeDatabaseAsync(cfg, n.Id, ct))));
        var freshProbes = probes.Where(x => x.Report is not null).ToDictionary(x => x.Id, x => x.Report!, StringComparer.Ordinal);
        now = DateTimeOffset.UtcNow;
        return Results.Ok(new
        {
            revision = state?.Revision ?? 0, controllerNodeId = state?.ControllerNodeId, dnsMode = state?.DnsMode ?? "Off",
            hostname = cfg["ClusterControl:ManagedHostname"], allowDnsWrites = cfg.GetValue("ClusterControl:AllowDnsWrites", false),
            canManage = IsSuperAdmin(http, cfg),
            nodes = nodes.OrderBy(x => x.Priority).ThenBy(x => x.Id).Select(x =>
            {
                observations.TryGetValue(x.Id, out var observation);
                databases.TryGetValue(x.Id, out var database);
                if (freshProbes.TryGetValue(x.Id, out var probe)) database = ObservationFromProbe(x.Id, probe);
                var databaseHealth = ClusterControlModel.DatabaseHealth(database, now, expectedDatabases);
                var databaseReady = actual.TryGetValue(x.Id, out var physical) && physical.DatabaseReady && databaseHealth == "Healthy";
                return new
                {
                    x.Id, x.FullApi, x.Compute, database = x.FullApi, x.Enabled, x.Draining, x.Priority, x.OriginIp,
                    x.Generation, computeReplicas = x.ComputeReplicas ?? new(), databaseReady,
                    databasePodReady = actual.TryGetValue(x.Id, out var databaseNode) && databaseNode.DatabaseReady,
                    appliedRoles = actual.TryGetValue(x.Id, out var actualNode) ? new
                    {
                        fullApi = actualNode.FullApi, compute = actualNode.Compute,
                        database = actualNode.Database, ready = actualNode.Ready,
                        schedulable = actualNode.Schedulable
                    } : null,
                    health = ClusterControlModel.Health(observation, x.Generation, now), reportedAt = observation?.ReportedAt,
                    appliedGeneration = observation?.ConfigGeneration ?? 0,
                    report = observation is null ? null : JsonSerializer.Deserialize<AgentReport>(observation.ReportJson, ClusterControlModel.Json),
                    databaseHealth,
                    databaseReportedAt = database?.ReportedAt,
                    databaseReport = database is null ? null : JsonSerializer.Deserialize<DatabaseReport>(database.ReportJson, ClusterControlModel.Json)
                };
            }).ToArray(),
            audits = audits.OrderBy(x => x.Revision).Select(x => new
            {
                x.Revision, x.Action, x.NodeId, x.ActorId, x.CreatedAt,
                details = string.IsNullOrWhiteSpace(x.DetailsJson) ? (JsonElement?)null : JsonSerializer.Deserialize<JsonElement>(x.DetailsJson)
            }).ToArray()
        });
    }

    private static bool IsSuperAdmin(HttpContext http, IConfiguration cfg) =>
        TaskForgeRequestSecurity.ValidateUser(http, cfg) is { } principal && TaskForgeRequestSecurity.HasAnyRole(principal, "SuperAdmin");

    private static ClusterDatabaseObservation ObservationFromProbe(string nodeId, DatabaseReport report) => new()
    {
        NodeId = nodeId, ReportedAt = report.ObservedAt,
        ReportJson = JsonSerializer.Serialize(report, ClusterControlModel.Json)
    };

    private static async Task<DatabaseReport?> ProbeDatabaseAsync(IConfiguration cfg, string nodeId, CancellationToken ct)
    {
        try { return await ClusterDatabaseTelemetryWorker.SampleRemoteAsync(cfg, nodeId, ct); }
        catch (Exception) when (!ct.IsCancellationRequested) { return null; }
    }

    private static async Task<ClusterControlState> EnsureTopologyStateAsync(ObservabilityDbContext db,
        KubernetesClusterService kubernetes, CancellationToken ct)
    {
        var state = await db.ClusterControlStates.SingleOrDefaultAsync(x => x.Id == 1, ct);
        if (state is not null && ClusterControlModel.Nodes(state).Count > 0) return state;
        var inventory = await kubernetes.ReadClusterNodeRolesAsync(ct);
        if (inventory.Length == 0) throw new InvalidOperationException("В Kubernetes не найдены ноды этого кластера.");
        var rows = inventory.Select((node, index) => new ClusterNodeConfig(node.Id, node.FullApi, node.Compute,
            node.FullApi, true, false, 100 + index, node.OriginIp, "", state?.Revision ?? 0,
            new Dictionary<string, int>(), new Dictionary<string, string>())).ToArray();
        if (state is null)
        {
            state = new ClusterControlState { Id = 1, NodesJson = JsonSerializer.Serialize(rows, ClusterControlModel.Json), ChangedAt = DateTimeOffset.UtcNow };
            db.ClusterControlStates.Add(state);
        }
        else state.NodesJson = JsonSerializer.Serialize(rows, ClusterControlModel.Json);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return await db.ClusterControlStates.AsNoTracking().SingleAsync(x => x.Id == 1, ct);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: "23505" or "40001" })
        {
            db.ChangeTracker.Clear();
            return await db.ClusterControlStates.AsNoTracking().SingleAsync(x => x.Id == 1, ct);
        }
        return state;
    }

    private static async Task<IResult> UpdateNodeAsync(string nodeId, ClusterNodeUpdate request, HttpContext http,
        ObservabilityDbContext db, KubernetesClusterService kubernetes, IConfiguration cfg, CancellationToken ct)
    {
        if (!IsSuperAdmin(http, cfg)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        var current = await EnsureTopologyStateAsync(db, kubernetes, ct);
        var physicalInventory = await kubernetes.ReadClusterNodeRolesAsync(ct);
        var physical = physicalInventory.SingleOrDefault(x => x.Id == nodeId);
        if (physical is null) return Results.NotFound(new { code = "KUBERNETES_NODE_NOT_FOUND" });
        if (request.FullApi)
        {
            var expectedDatabases = physicalInventory.Where(n => n.Database).Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
            var databaseObservation = await db.ClusterDatabaseObservations.AsNoTracking()
                .SingleOrDefaultAsync(x => x.NodeId == nodeId, ct);
            var databaseHealth = ClusterControlModel.DatabaseHealth(databaseObservation, DateTimeOffset.UtcNow, expectedDatabases);
            if (physical.DatabaseReady && databaseHealth == "Unknown")
            {
                var report = await ProbeDatabaseAsync(cfg, nodeId, ct);
                if (report is not null) databaseHealth = ClusterControlModel.DatabaseHealth(ObservationFromProbe(nodeId, report), DateTimeOffset.UtcNow, expectedDatabases);
            }
            if (!physical.DatabaseReady || databaseHealth != "Healthy")
                return Results.Conflict(new { code = "LOCAL_DATABASE_NOT_READY", nodeId, databaseHealth });
        }
        var oldConfig = ClusterControlModel.Nodes(current).SingleOrDefault(x => x.Id == nodeId);
        var applyComputeConfiguration = request.ComputeReplicas is not null ||
            oldConfig?.Compute != request.Compute || oldConfig?.Enabled != request.Enabled ||
            oldConfig?.Draining != request.Draining || !request.Compute || !request.Enabled || request.Draining;
        request = request with
        {
            Database = request.FullApi,
            OriginIp = request.OriginIp ?? oldConfig?.OriginIp,
            ComputeReplicas = request.ComputeReplicas ?? oldConfig?.ComputeReplicas
        };
        return await ChangeTopologyAsync(request.ExpectedRevision, "node-update", nodeId, http, db, cfg, ct, (state, nodes) =>
        {
            if (!ClusterControlModel.ValidNode(nodeId, request, nodes))
                return "INVALID_NODE_CONFIGURATION";
            var old = nodes.SingleOrDefault(x => x.Id == nodeId);
            if (state.ControllerNodeId == nodeId && (!request.FullApi || !request.Enabled || request.Draining)) return "TRANSFER_CONTROLLER_FIRST";
            var wasServing = old is not null && old.FullApi && old.Enabled && !old.Draining;
            var willServe = request.FullApi && request.Enabled && !request.Draining;
            if (wasServing && !willServe)
            {
                var replacements = nodes.Where(x => x.Id != nodeId && x.FullApi && x.Enabled && !x.Draining).ToArray();
                if (replacements.Length == 0) return "LAST_FULL_API_FENCE";
                if (!replacements.Any(x => physicalInventory.Any(actualNode => actualNode.Id == x.Id &&
                        actualNode.FullApi && actualNode.Ready && actualNode.DatabaseReady)))
                    return "NO_HEALTHY_FULL_API_REPLACEMENT";
            }
            if (old?.Compute == true && old.Enabled && !old.Draining && (!request.Compute || !request.Enabled || request.Draining)
                && !nodes.Any(x => x.Id != nodeId && x.Compute && x.Enabled && !x.Draining)) return "LAST_COMPUTE_NODE_FENCE";
            if (physical.Database && !request.Database) return "DATABASE_REQUIRES_TOPOLOGY_OPERATION";
            var digest = old?.AgentTokenHash ?? "";
            if (old is not null) nodes.Remove(old);
            nodes.Add(new(nodeId, request.FullApi, request.Compute, request.Database, request.Enabled, request.Draining,
                request.Priority, request.OriginIp, digest, request.ExpectedRevision + 1,
                request.ComputeReplicas ?? old?.ComputeReplicas, old?.ComputeRestarts));
            return null;
        }, null, new { request.FullApi, request.Compute, request.Database, request.Enabled, request.Draining, request.Priority, request.ComputeReplicas },
            () => kubernetes.ApplyClusterNodeRolesAsync(nodeId, request.FullApi, request.Compute, request.Enabled,
                request.Draining, request.ComputeReplicas, ct, applyComputeConfiguration));
    }

    private static Task<IResult> UpdateComputeAsync(string nodeId, string workload, ClusterComputeUpdate request, HttpContext http,
        ObservabilityDbContext db, KubernetesClusterService kubernetes, IConfiguration cfg, CancellationToken ct)
    {
        if (!IsSuperAdmin(http, cfg)) return Task.FromResult<IResult>(Results.StatusCode(StatusCodes.Status403Forbidden));
        if (!ClusterControlModel.ComputeNames.Contains(workload) || request.Replicas < 0)
            return Task.FromResult<IResult>(Results.BadRequest(new { code = "INVALID_COMPUTE_REPLICAS", message = "Укажите неотрицательное число реплик для известного compute workload." }));
        var effectiveReplicas = request.Replicas;
        return ChangeTopologyAsync(request.ExpectedRevision, "compute-scale", nodeId, http, db, cfg, ct, (state, nodes) =>
        {
            var old = nodes.SingleOrDefault(x => x.Id == nodeId);
            if (old is null || !old.Compute) return "COMPUTE_ROLE_REQUIRED";
            if (!old.Enabled || old.Draining) effectiveReplicas = 0;
            var replicas = old.ComputeReplicas is null ? new Dictionary<string, int>() : new(old.ComputeReplicas, StringComparer.Ordinal);
            replicas[workload] = request.Replicas;
            ReplaceNode(nodes, old with { ComputeReplicas = replicas, Generation = request.ExpectedRevision + 1 });
            return null;
        }, null, new { workload, request.Replicas },
            () => kubernetes.ApplyComputeReplicasAsync(nodeId, workload, effectiveReplicas, ct));
    }

    private static Task<IResult> RestartComputeAsync(string nodeId, string workload, ClusterComputeRestart request, HttpContext http,
        ObservabilityDbContext db, KubernetesClusterService kubernetes, IConfiguration cfg, CancellationToken ct)
    {
        if (!IsSuperAdmin(http, cfg)) return Task.FromResult<IResult>(Results.StatusCode(StatusCodes.Status403Forbidden));
        if (!ClusterControlModel.ComputeNames.Contains(workload))
            return Task.FromResult<IResult>(Results.BadRequest(new { code = "INVALID_COMPUTE_WORKLOAD" }));
        var marker = ClusterControlModel.NewRestartMarker();
        return ChangeTopologyAsync(request.ExpectedRevision, "compute-restart", nodeId, http, db, cfg, ct, (state, nodes) =>
        {
            var old = nodes.SingleOrDefault(x => x.Id == nodeId);
            if (old is null || !old.Compute || !old.Enabled || old.Draining) return "COMPUTE_ROLE_REQUIRED";
            var restarts = old.ComputeRestarts is null ? new Dictionary<string, string>() : new(old.ComputeRestarts, StringComparer.Ordinal);
            restarts[workload] = marker;
            ReplaceNode(nodes, old with { ComputeRestarts = restarts, Generation = request.ExpectedRevision + 1 });
            return null;
        }, null, new { workload, marker }, () => kubernetes.RestartComputeWorkloadAsync(nodeId, workload, marker, ct));
    }

    private static void ReplaceNode(List<ClusterNodeConfig> nodes, ClusterNodeConfig value)
    {
        nodes.RemoveAll(x => x.Id == value.Id);
        nodes.Add(value);
    }

    private static Task<IResult> SetControllerAsync(ClusterControllerUpdate request, HttpContext http, ObservabilityDbContext db,
        IConfiguration cfg, CancellationToken ct) => ChangeTopologyAsync(request.ExpectedRevision, "controller-handover", request.ControllerNodeId,
        http, db, cfg, ct, (state, nodes) =>
        {
            if (!nodes.Any(n => n.Id == request.ControllerNodeId && n.FullApi && n.Enabled && !n.Draining)) return "CONTROLLER_NOT_ELIGIBLE";
            state.ControllerNodeId = request.ControllerNodeId;
            return null;
        }, null, new { request.ControllerNodeId });

    private static Task<IResult> SetDnsModeAsync(ClusterDnsModeUpdate request, HttpContext http, ObservabilityDbContext db,
        IConfiguration cfg, CancellationToken ct) => ChangeTopologyAsync(request.ExpectedRevision, "dns-mode", null,
        http, db, cfg, ct, (state, nodes) =>
        {
            if (request.Mode is not ("Off" or "DryRun" or "Auto")) return "INVALID_DNS_MODE";
            if (request.Mode != "Off" && (state.ControllerNodeId is null || string.IsNullOrWhiteSpace(cfg["ClusterControl:ManagedHostname"]) || string.IsNullOrWhiteSpace(cfg["ClusterControl:OwnerTag"]))) return "DNS_NOT_CONFIGURED";
            if (request.Mode != "Off")
            {
                var dnsNode = nodes.SingleOrDefault(n => n.Id == state.ControllerNodeId);
                if (dnsNode is null || !ClusterControlModel.ValidOrigin(dnsNode.OriginIp)) return "DNS_ORIGIN_NOT_CONFIGURED";
            }
            if (request.Mode == "Auto" && !cfg.GetValue("ClusterControl:AllowDnsWrites", false)) return "DNS_WRITES_DISABLED";
            state.DnsMode = request.Mode;
            return null;
        }, null, new { request.Mode });

    private static async Task<IResult> ChangeTopologyAsync(long expected, string action, string? nodeId, HttpContext http,
        ObservabilityDbContext db, IConfiguration cfg, CancellationToken ct,
        Func<ClusterControlState, List<ClusterNodeConfig>, string?> change, Func<string?>? newToken = null, object? details = null,
        Func<Task>? apply = null)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!IsSuperAdmin(http, cfg) || TaskForgeRequestSecurity.UserId(http, cfg) is not Guid actor) return Results.StatusCode(403);
        var state = await db.ClusterControlStates.SingleOrDefaultAsync(x => x.Id == 1, ct);
        if ((state?.Revision ?? 0) != expected || expected < 0 || expected == long.MaxValue) return Results.Conflict(new { code = "CLUSTER_REVISION_CONFLICT" });
        var nodes = ClusterControlModel.Nodes(state);
        if (state is null) { state = new(); db.ClusterControlStates.Add(state); }
        if (change(state, nodes) is { } error) return Results.BadRequest(new { code = error });
        state.NodesJson = JsonSerializer.Serialize(nodes.OrderBy(n => n.Id), ClusterControlModel.Json);
        state.Revision = expected + 1;
        state.ChangedAt = DateTimeOffset.UtcNow;
        state.ChangedBy = actor;
        db.ClusterControlAudits.Add(new() { Revision = state.Revision, Action = action, NodeId = nodeId, ActorId = actor, CreatedAt = state.ChangedAt,
            DetailsJson = JsonSerializer.Serialize(details ?? new { }, ClusterControlModel.Json) });
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { return Results.Conflict(new { code = "CLUSTER_REVISION_CONFLICT" }); }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: "23505" or "40001" })
        { return Results.Conflict(new { code = "CLUSTER_REVISION_CONFLICT" }); }
        if (apply is not null)
        {
            try { await apply(); }
            catch (Exception applyError) when (!ct.IsCancellationRequested)
            {
                return Results.Json(new { code = "CLUSTER_ROLE_APPLY_FAILED", revision = state.Revision, message = applyError.Message }, statusCode: 502);
            }
        }
        return Results.Accepted(null, new { revision = state.Revision, state.ControllerNodeId, state.DnsMode, agentToken = newToken?.Invoke() });
    }

    private static async Task<(ClusterControlState? State, ClusterNodeConfig? Node)> AuthenticateAgentAsync(string nodeId,
        HttpContext http, ObservabilityDbContext db, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!ClusterControlModel.ValidId(nodeId)) return (null, null);
        var token = http.Request.Headers["X-TaskForge-Node-Token"];
        if (token.Count != 1 || token[0]?.Length != 64) return (null, null);
        var state = await db.ClusterControlStates.AsNoTracking().SingleOrDefaultAsync(x => x.Id == 1, ct);
        var node = ClusterControlModel.Nodes(state).SingleOrDefault(x => x.Id == nodeId);
        return ClusterControlModel.Authenticated(node, token[0]) ? (state, node) : (null, null);
    }

    private static async Task<IResult> ReportAgentAsync(string nodeId, HttpContext http, ObservabilityDbContext db, CancellationToken ct)
    {
        var (_, node) = await AuthenticateAgentAsync(nodeId, http, db, ct);
        if (node is null) return Results.NotFound();
        if (http.Request.ContentLength is not (> 0 and <= 131072)) return Results.StatusCode(413);
        AgentReport? report;
        try { report = await http.Request.ReadFromJsonAsync<AgentReport>(ClusterControlModel.Json, ct); }
        catch (JsonException) { return Results.BadRequest(); }
        if (report is null || !ClusterControlModel.ValidReport(report)) return Results.BadRequest();
        var observation = await db.ClusterNodeObservations.SingleOrDefaultAsync(x => x.NodeId == nodeId, ct);
        if (observation is null) { observation = new() { NodeId = nodeId }; db.ClusterNodeObservations.Add(observation); }
        ClusterControlModel.Record(observation, report, DateTimeOffset.UtcNow);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { return Results.Conflict(); }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: "23505" or "40001" }) { return Results.Conflict(); }
        return Results.NoContent();
    }

    private static async Task<IResult> ReadAgentControlAsync(string nodeId, HttpContext http, ObservabilityDbContext db,
        IConfiguration cfg, CancellationToken ct)
    {
        var (state, node) = await AuthenticateAgentAsync(nodeId, http, db, ct);
        if (state is null || node is null) return Results.NotFound();
        var isController = state.ControllerNodeId == nodeId && node.FullApi && node.Enabled && !node.Draining;
        var mode = isController ? state.DnsMode : "Off";
        if (mode == "Auto" && !cfg.GetValue("ClusterControl:AllowDnsWrites", false)) mode = "Off";
        var observations = isController ? await db.ClusterNodeObservations.AsNoTracking().ToDictionaryAsync(x => x.NodeId, ct) : new Dictionary<string, ClusterNodeObservation>();
        var now = DateTimeOffset.UtcNow;
        var nodes = isController ? ClusterControlModel.Nodes(state) : new List<ClusterNodeConfig>();
        return Results.Ok(new
        {
            localNodeId = nodeId, state.ControllerNodeId, state.Revision, mode,
            generation = node.Generation, localFullApi = node.FullApi, localCompute = node.Compute,
            localEnabled = node.Enabled, localDraining = node.Draining,
            computeReplicas = node.ComputeReplicas ?? new(), computeRestarts = node.ComputeRestarts ?? new(),
            hostname = cfg["ClusterControl:ManagedHostname"], ownerTag = cfg["ClusterControl:OwnerTag"],
            nodes = nodes.Select(n => new { n.Id, originIp = n.OriginIp ?? "", n.FullApi, n.Enabled, n.Draining,
                health = ClusterControlModel.Health(observations.GetValueOrDefault(n.Id), n.Generation, now) }).ToArray()
        });
    }
}
