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

    private static async Task<IResult> ReadTopologyAsync(HttpContext http, ObservabilityDbContext db, IConfiguration cfg, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!IsSuperAdmin(http, cfg)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        var state = await db.ClusterControlStates.AsNoTracking().SingleOrDefaultAsync(x => x.Id == 1, ct);
        var nodes = ClusterControlModel.Nodes(state);
        var observations = await db.ClusterNodeObservations.AsNoTracking().ToDictionaryAsync(x => x.NodeId, ct);
        var databases = await db.ClusterDatabaseObservations.AsNoTracking().ToDictionaryAsync(x => x.NodeId, ct);
        var audits = await db.ClusterControlAudits.AsNoTracking().OrderByDescending(x => x.Revision).Take(50).ToArrayAsync(ct);
        var now = DateTimeOffset.UtcNow;
        return Results.Ok(new
        {
            revision = state?.Revision ?? 0, controllerNodeId = state?.ControllerNodeId, dnsMode = state?.DnsMode ?? "Off",
            hostname = cfg["ClusterControl:ManagedHostname"], allowDnsWrites = cfg.GetValue("ClusterControl:AllowDnsWrites", false),
            canManage = IsSuperAdmin(http, cfg),
            nodes = nodes.OrderBy(x => x.Priority).ThenBy(x => x.Id).Select(x =>
            {
                observations.TryGetValue(x.Id, out var observation);
                databases.TryGetValue(x.Id, out var database);
                return new
                {
                    x.Id, x.FullApi, x.Compute, x.Database, x.Enabled, x.Draining, x.Priority, x.OriginIp,
                    x.Generation, computeReplicas = x.ComputeReplicas ?? new(),
                    health = ClusterControlModel.Health(observation, x.Generation, now), reportedAt = observation?.ReportedAt,
                    appliedGeneration = observation?.ConfigGeneration ?? 0,
                    report = observation is null ? null : JsonSerializer.Deserialize<AgentReport>(observation.ReportJson, ClusterControlModel.Json),
                    databaseHealth = ClusterControlModel.DatabaseHealth(database, now),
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

    private static async Task<IResult> UpdateNodeAsync(string nodeId, ClusterNodeUpdate request, HttpContext http,
        ObservabilityDbContext db, IConfiguration cfg, CancellationToken ct)
    {
        string? token = null;
        var observations = await db.ClusterNodeObservations.AsNoTracking().ToDictionaryAsync(x => x.NodeId, ct);
        var now = DateTimeOffset.UtcNow;
        return await ChangeTopologyAsync(request.ExpectedRevision, "node-update", nodeId, http, db, cfg, ct, (state, nodes) =>
        {
            if (!ClusterControlModel.ValidNode(nodeId, request, nodes) || request.FullApi && !request.Database)
                return "INVALID_NODE_CONFIGURATION";
            var old = nodes.SingleOrDefault(x => x.Id == nodeId);
            if (old is null && nodes.Count >= 128) return "NODE_LIMIT";
            if (state.ControllerNodeId == nodeId && (!request.FullApi || !request.Enabled || request.Draining)) return "TRANSFER_CONTROLLER_FIRST";
            var wasServing = old is not null && old.FullApi && old.Enabled && !old.Draining;
            var willServe = request.FullApi && request.Enabled && !request.Draining;
            if (wasServing && !willServe)
            {
                var replacements = nodes.Where(x => x.Id != nodeId && x.FullApi && x.Enabled && !x.Draining).ToArray();
                if (replacements.Length == 0) return "LAST_FULL_API_FENCE";
                if (!replacements.Any(x => ClusterControlModel.Health(observations.GetValueOrDefault(x.Id), x.Generation, now) == "Healthy"))
                    return "NO_HEALTHY_FULL_API_REPLACEMENT";
            }
            if (old?.Compute == true && old.Enabled && !old.Draining && (!request.Compute || !request.Enabled || request.Draining)
                && !nodes.Any(x => x.Id != nodeId && x.Compute && x.Enabled && !x.Draining)) return "LAST_COMPUTE_NODE_FENCE";
            if (old?.Database == true && old.Enabled && (!request.Database || !request.Enabled)
                && nodes.Count(x => x.Id != nodeId && x.Database && x.Enabled) < 3) return "DATABASE_PRIMARY_FENCE";
            if (old is null || request.RotateToken) token = ClusterControlModel.NewToken();
            var digest = token is null ? old!.AgentTokenHash : ClusterControlModel.HashToken(token);
            if (old is not null) nodes.Remove(old);
            nodes.Add(new(nodeId, request.FullApi, request.Compute, request.Database, request.Enabled, request.Draining,
                request.Priority, request.OriginIp, digest, request.ExpectedRevision + 1,
                request.ComputeReplicas ?? old?.ComputeReplicas, old?.ComputeRestarts));
            return null;
        }, () => token, new { request.FullApi, request.Compute, request.Database, request.Enabled, request.Draining, request.Priority, request.OriginIp, request.ComputeReplicas });
    }

    private static Task<IResult> UpdateComputeAsync(string nodeId, string workload, ClusterComputeUpdate request, HttpContext http,
        ObservabilityDbContext db, IConfiguration cfg, CancellationToken ct)
    {
        if (!ClusterControlModel.ComputeNames.Contains(workload) || request.Replicas is < 1 or > 16)
            return Task.FromResult<IResult>(Results.BadRequest(new { code = "INVALID_COMPUTE_REPLICAS", message = "Разрешены только известные compute workloads и 1–16 реплик." }));
        return ChangeTopologyAsync(request.ExpectedRevision, "compute-scale", nodeId, http, db, cfg, ct, (state, nodes) =>
        {
            var old = nodes.SingleOrDefault(x => x.Id == nodeId);
            if (old is null || !old.Compute) return "COMPUTE_ROLE_REQUIRED";
            var replicas = old.ComputeReplicas is null ? new Dictionary<string, int>() : new(old.ComputeReplicas, StringComparer.Ordinal);
            replicas[workload] = request.Replicas;
            ReplaceNode(nodes, old with { ComputeReplicas = replicas, Generation = request.ExpectedRevision + 1 });
            return null;
        }, null, new { workload, request.Replicas });
    }

    private static Task<IResult> RestartComputeAsync(string nodeId, string workload, ClusterComputeRestart request, HttpContext http,
        ObservabilityDbContext db, IConfiguration cfg, CancellationToken ct)
    {
        if (!ClusterControlModel.ComputeNames.Contains(workload))
            return Task.FromResult<IResult>(Results.BadRequest(new { code = "INVALID_COMPUTE_WORKLOAD" }));
        var marker = ClusterControlModel.NewRestartMarker();
        return ChangeTopologyAsync(request.ExpectedRevision, "compute-restart", nodeId, http, db, cfg, ct, (state, nodes) =>
        {
            var old = nodes.SingleOrDefault(x => x.Id == nodeId);
            if (old is null || !old.Compute) return "COMPUTE_ROLE_REQUIRED";
            var restarts = old.ComputeRestarts is null ? new Dictionary<string, string>() : new(old.ComputeRestarts, StringComparer.Ordinal);
            restarts[workload] = marker;
            ReplaceNode(nodes, old with { ComputeRestarts = restarts, Generation = request.ExpectedRevision + 1 });
            return null;
        }, null, new { workload, marker });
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
        http, db, cfg, ct, (state, _) =>
        {
            if (request.Mode is not ("Off" or "DryRun" or "Auto")) return "INVALID_DNS_MODE";
            if (request.Mode != "Off" && (state.ControllerNodeId is null || string.IsNullOrWhiteSpace(cfg["ClusterControl:ManagedHostname"]) || string.IsNullOrWhiteSpace(cfg["ClusterControl:OwnerTag"]))) return "DNS_NOT_CONFIGURED";
            if (request.Mode == "Auto" && !cfg.GetValue("ClusterControl:AllowDnsWrites", false)) return "DNS_WRITES_DISABLED";
            state.DnsMode = request.Mode;
            return null;
        }, null, new { request.Mode });

    private static async Task<IResult> ChangeTopologyAsync(long expected, string action, string? nodeId, HttpContext http,
        ObservabilityDbContext db, IConfiguration cfg, CancellationToken ct,
        Func<ClusterControlState, List<ClusterNodeConfig>, string?> change, Func<string?>? newToken = null, object? details = null)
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
