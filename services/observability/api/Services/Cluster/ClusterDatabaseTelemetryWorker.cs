using Microsoft.EntityFrameworkCore;
using Npgsql;
using TaskForge.Observability.Api.Data;
using TaskForge.Observability.Api.Domain;

namespace TaskForge.Observability.Api.Services.Cluster;

// One writer per physical node. Only the local Observability database is used as
// the Spock health canary; no cross-node connection strings or DSNs are returned.
internal sealed class ClusterDatabaseTelemetryWorker(IServiceScopeFactory scopes, IConfiguration configuration,
    ILogger<ClusterDatabaseTelemetryWorker> logger) : BackgroundService
{
    internal static bool Enabled(IConfiguration configuration) =>
        configuration.GetValue("ClusterControl:Enabled", false)
        && configuration.GetValue("Database:RequirePgEdge", false)
        && ClusterControlModel.ValidId(configuration["TASKFORGE_NODE_NAME"]);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var nodeId = configuration["TASKFORGE_NODE_NAME"]!;
        while (!stoppingToken.IsCancellationRequested)
        {
            var now = DateTimeOffset.UtcNow;
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var source = scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>();
                var report = await SampleAsync(source, nodeId, now, stoppingToken);
                await SaveAsync(nodeId, report, now, stoppingToken);
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError("Local pgEdge/Spock telemetry failed for {NodeId}: {ErrorType}", nodeId, error.GetType().Name);
                try
                {
                    var report = new DatabaseReport(nodeId, "", "taskforge_k3s_observability", false, 0, [], now,
                        ClusterControlModel.SafeError(error));
                    await SaveAsync(nodeId, report, now, stoppingToken);
                }
                catch (Exception saveError) when (!stoppingToken.IsCancellationRequested)
                {
                    // A dead local primary cannot persist its own error. Keep
                    // type-only metadata and let freshness turn the UI to Unknown.
                    logger.LogError("pgEdge telemetry error could not be persisted for {NodeId}: {ErrorType}", nodeId, saveError.GetType().Name);
                }
            }
            try { await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        }
    }

    internal static async Task<DatabaseReport> SampleRemoteAsync(IConfiguration configuration, string nodeId, CancellationToken ct)
    {
        var prefix = configuration["KubernetesTelemetry:DatabaseClusterPrefix"] ?? "taskforge-pg";
        var databaseNamespace = configuration["KubernetesTelemetry:DatabaseNamespace"] ?? "taskforge-v2-db";
        if (!ClusterControlModel.ValidId(nodeId) || !ClusterControlModel.ValidId(prefix) || !ClusterControlModel.ValidId(databaseNamespace))
            throw new InvalidOperationException("Invalid database service identity.");
        var settings = new NpgsqlConnectionStringBuilder(configuration.GetConnectionString("DefaultConnection"))
        {
            Host = $"{prefix}-{nodeId}-rw.{databaseNamespace}.svc.cluster.local",
            Pooling = false,
            Timeout = 3,
            CommandTimeout = 5,
        };
        await using var source = NpgsqlDataSource.Create(settings.ConnectionString);
        return await SampleAsync(source, nodeId, DateTimeOffset.UtcNow, ct);
    }

    private static async Task<DatabaseReport> SampleAsync(NpgsqlDataSource source, string nodeId,
        DateTimeOffset now, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 5;
        command.CommandText = """
            SELECT current_setting('server_version'), pg_is_in_recovery(), current_database(),
                   (SELECT count(*) FROM spock.node),
                   (SELECT n.node_name FROM spock.local_node l JOIN spock.node n ON n.node_id=l.node_id);
            WITH channels AS (
                SELECT subscription_name, status, provider_node FROM spock.sub_show_status()
            )
            SELECT c.subscription_name, c.status, c.provider_node,
                   EXTRACT(EPOCH FROM l.replication_lag), l.replication_lag_bytes
            FROM channels c
            LEFT JOIN spock.lag_tracker l ON l.origin_name=c.provider_node
              AND l.receiver_name=(SELECT n.node_name FROM spock.local_node x JOIN spock.node n ON n.node_id=x.node_id)
            ORDER BY c.subscription_name;
            """;
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("Spock local identity query returned no row.");
        var version = reader.GetString(0);
        var primary = !reader.GetBoolean(1);
        var database = reader.GetString(2);
        var nodeCount = checked((int)reader.GetInt64(3));
        var nodeName = reader.GetString(4);
        if (!primary || nodeName != nodeId)
            throw new InvalidOperationException($"Local PostgreSQL identity mismatch: expected primary {nodeId}, actual {nodeName}, primary={primary}.");
        var channels = new List<SpockChannelReport>(2);
        if (!await reader.NextResultAsync(ct)) throw new InvalidOperationException("Spock channel result set is missing.");
        while (await reader.ReadAsync(ct))
        {
            var lagSeconds = reader.IsDBNull(3) ? (double?)null : (double)reader.GetDecimal(3);
            var lagBytes = reader.IsDBNull(4) ? (long?)null : checked((long)reader.GetDecimal(4));
            channels.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), lagSeconds, lagBytes));
        }
        return new(nodeName, version, database, primary, nodeCount, channels.ToArray(), now, null);
    }

    private async Task SaveAsync(string nodeId, DatabaseReport report, DateTimeOffset now, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ObservabilityDbContext>();
        var row = await db.ClusterDatabaseObservations.SingleOrDefaultAsync(x => x.NodeId == nodeId, ct);
        if (row is null)
        {
            row = new ClusterDatabaseObservation { NodeId = nodeId };
            db.ClusterDatabaseObservations.Add(row);
        }
        row.Version++;
        row.ReportedAt = now;
        row.ReportJson = System.Text.Json.JsonSerializer.Serialize(report, ClusterControlModel.Json);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException)
        {
            // An old Pod and its replacement may overlap briefly. The next sample
            // wins through the normal interval; retain only the concurrency event.
            logger.LogWarning("Concurrent pgEdge telemetry update for {NodeId}", nodeId);
        }
    }
}
