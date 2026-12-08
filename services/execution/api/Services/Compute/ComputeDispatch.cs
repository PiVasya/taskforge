using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RabbitMQ.Client;
using TaskForge.Execution.Api.Data;
using TaskForge.Execution.Api.Domain;
using TaskForge.Sql;

namespace TaskForge.Execution.Api.Services.Compute;

// The existing job row is the durable publication intent. queued = not yet
// confirmed by RabbitMQ; dispatched = confirmed, waiting for a consumer.
// A duplicate publish after a lost confirm/DB commit is fenced by AttemptCount.
internal sealed record ComputeClaim(int Generation, string? WorkerId = null);

internal static class ComputeDispatch
{
    internal const string CodeQueue = "taskforge.compute.code.v1";
    internal const string SqlPrefix = "taskforge.compute.sql.v1.";
    internal const string DeadQueue = "taskforge.compute.dead.v1";
    internal const string Dispatched = "dispatched";
    internal static string PublicStatus(string status) => status == Dispatched ? "queued" : status;
    internal static bool Pending(string status) => status is "queued" or Dispatched;
    internal static string? Queue(ExecutionJob job) => job.Kind == ExecutionJobKinds.Legacy ? CodeQueue
        : SqlWire.IsSqlKind(job.Kind) && SqlWire.IsHash(job.Target) ? SqlPrefix + job.Target : null;
    internal static bool CanClaim(ExecutionJob job, int generation, int maxAttempts) =>
        Pending(job.Status) && job.CompletedAt is null && job.AttemptCount == generation && generation >= 0 && generation < maxAttempts;
    internal static Dictionary<string, object?> QueueArguments() => new()
    {
        ["x-queue-type"] = "quorum",
        ["x-dead-letter-exchange"] = "",
        ["x-dead-letter-routing-key"] = DeadQueue,
        ["x-delivery-limit"] = 20
    };
}

internal sealed class ComputeDispatchSignal
{
    private readonly SemaphoreSlim pending = new(0, 1);
    internal void Signal() { try { pending.Release(); } catch (SemaphoreFullException) { } }
    internal Task<bool> Wait(CancellationToken ct) => pending.WaitAsync(TimeSpan.FromSeconds(15), ct);
}

internal sealed class ComputePublisher(IServiceScopeFactory scopes, IConfiguration cfg,
    ComputeDispatchSignal signal, ILogger<ComputePublisher> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var factory = new ConnectionFactory
        {
            HostName = cfg["RabbitMq:Host"] ?? "rabbitmq",
            Port = cfg.GetValue("RabbitMq:Port", 5672),
            VirtualHost = cfg["RabbitMq:VirtualHost"] ?? "/",
            UserName = cfg["RabbitMq:UserName"] ?? "taskforge",
            Password = cfg["RabbitMq:Password"] ?? throw new InvalidOperationException("RabbitMQ password required"),
            AutomaticRecoveryEnabled = false,
            RequestedHeartbeat = TimeSpan.FromSeconds(15),
            RequestedConnectionTimeout = TimeSpan.FromSeconds(5)
        };
        var hosts = (cfg["RabbitMq:Hosts"] ?? factory.HostName).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var connection = await factory.CreateConnectionAsync(hosts, cancellationToken: stoppingToken);
                await using var channel = await connection.CreateChannelAsync(new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true, outstandingPublisherConfirmationsRateLimiter: null), stoppingToken);
                await channel.QueueDeclareAsync(ComputeDispatch.DeadQueue, true, false, false,
                    new Dictionary<string, object?> { ["x-queue-type"] = "quorum", ["x-message-ttl"] = 86400000 }, cancellationToken: stoppingToken);
                // A broker can reconnect with an empty/recreated queue even after
                // confirming earlier publications. The DB row is the durable
                // outbox: replay only unclaimed jobs on every new connection.
                // Duplicate messages are safe because claim checks the persisted
                // status and generation under a row lock.
                using (var scope = scopes.CreateScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<ExecutionDbContext>();
                    var recovered = await RecoverDispatchedAsync(db, stoppingToken);
                    if (recovered > 0) log.LogWarning("Requeued {Count} unclaimed compute jobs after broker connection.", recovered);
                }
                var declared = new HashSet<string>(StringComparer.Ordinal);
                while (connection.IsOpen && channel.IsOpen && !stoppingToken.IsCancellationRequested)
                {
                    var count = await PublishBatch(channel, declared, stoppingToken);
                    if (count < 64) await signal.Wait(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { log.LogWarning("Compute publication will retry: {ErrorType}", ex.GetType().Name); }
            await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
        }
    }

    internal static Task<int> RecoverDispatchedAsync(ExecutionDbContext db, CancellationToken ct) =>
        db.ExecutionJobs.Where(x => x.Status == ComputeDispatch.Dispatched && x.CompletedAt == null
                && (x.Kind == ExecutionJobKinds.Legacy || x.Kind.StartsWith("sql-")))
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, "queued"), ct);

    private async Task<int> PublishBatch(IChannel channel, HashSet<string> declared, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ExecutionDbContext>();
        var ids = await db.ExecutionJobs.AsNoTracking().Where(x => x.Status == "queued" && x.CompletedAt == null
            && (x.Kind == ExecutionJobKinds.Legacy || x.Kind.StartsWith("sql-")))
            .OrderBy(x => x.CreatedAt).Select(x => x.Id).Take(64).ToArrayAsync(ct);
        var processed = 0;
        foreach (var id in ids)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            var token = deadline.Token;
            await using var tx = await db.Database.BeginTransactionAsync(token);
            var job = await db.ExecutionJobs.FromSqlInterpolated($"SELECT * FROM \"ExecutionJobs\" WHERE \"Id\"={id} FOR UPDATE SKIP LOCKED")
                .SingleOrDefaultAsync(token);
            if (job is null || job.Status != "queued" || job.CompletedAt != null) continue;
            var ttl = (job.CreatedAt.AddMinutes(SqlWire.IsSqlKind(job.Kind) ? 15 : Math.Clamp(cfg.GetValue("ExecutionQueue:QueuedTimeoutMinutes", 30), 5, 1440)) - DateTimeOffset.UtcNow).TotalMilliseconds;
            if (ttl <= 0) continue;
            var queue = ComputeDispatch.Queue(job);
            if (queue is null) continue;
            if (!declared.Contains(queue))
            {
                await channel.QueueDeclareAsync(queue, true, false, false, ComputeDispatch.QueueArguments(), cancellationToken: token);
                declared.Add(queue);
            }
            var body = JsonSerializer.SerializeToUtf8Bytes(new { jobId = job.Id, generation = job.AttemptCount });
            await channel.BasicPublishAsync("", queue, mandatory: true,
                basicProperties: new BasicProperties { Persistent = true, ContentType = "application/json", Expiration = ((long)ttl).ToString(CultureInfo.InvariantCulture), MessageId = $"{job.Id:D}/{job.AttemptCount}" },
                body: body, cancellationToken: token);
            // Commit only after the broker confirms a routed durable publication.
            job.Status = ComputeDispatch.Dispatched;
            await db.SaveChangesAsync(token);
            await tx.CommitAsync(token);
            db.ChangeTracker.Clear();
            processed++;
        }
        return processed;
    }
}
