using System.Collections.Concurrent;
using StackExchange.Redis;
using Npgsql;

namespace TaskForge.Execution.Api.Services.Results;

// The completed job/result rows remain the durable delivery intent. This lease
// only prevents healthy API replicas from posting the same verdict concurrently;
// an expired lease or a lost HTTP acknowledgement is still safe because the
// Solutions endpoint applies a verdict idempotently.
internal sealed class ExecutionDeliveryLease
{
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(60);
    private const string ReleaseScript = "if redis.call('GET', KEYS[1]) == ARGV[1] then return redis.call('DEL', KEYS[1]) else return 0 end";
    private readonly ConcurrentDictionary<Guid, byte> local = new();
    private readonly IConnectionMultiplexer? redis;
    private readonly NpgsqlDataSource? sql;
    private readonly ILogger<ExecutionDeliveryLease> logger;

    public ExecutionDeliveryLease(IConfiguration cfg, ILogger<ExecutionDeliveryLease> logger,
        IConnectionMultiplexer? redis = null, NpgsqlDataSource? source = null)
    {
        if (cfg.GetValue("Cluster:NodeLocalRedis", false))
        {
            sql = source ?? throw new InvalidOperationException("Verdict leases require Execution database.");
            this.logger = logger;
            return;
        }
        this.redis = redis;
        this.logger = logger;
        if (cfg.GetValue("Cluster:MultiNode", false) && redis is null)
            throw new InvalidOperationException("Multi-node verdict delivery requires the configured Redis connection.");
    }

    internal async Task<IAsyncDisposable?> TryAcquireAsync(Guid jobId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (sql is not null) return await AcquireSqlAsync(jobId, ct);
        if (redis is null)
            return local.TryAdd(jobId, 0) ? new Handle(() =>
            {
                local.TryRemove(jobId, out _);
                return ValueTask.CompletedTask;
            }) : null;

        var database = redis.GetDatabase();
        var key = Key(jobId);
        var owner = Guid.NewGuid().ToString("N");
        if (!await database.StringSetAsync(key, owner, LeaseDuration, When.NotExists).WaitAsync(ct)) return null;
        return new Handle(async () =>
        {
            try
            {
                // Release even when the request/host token has been cancelled.
                // A failed release remains bounded and the lease expires itself.
                await database.ScriptEvaluateAsync(ReleaseScript, [key], [owner])
                    .WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is RedisException or TimeoutException)
            {
                logger.LogWarning("Result delivery lease release deferred: job={JobId} errorType={ErrorType}", jobId, ex.GetType().Name);
            }
        });
    }

    private async Task<IAsyncDisposable?> AcquireSqlAsync(Guid jobId, CancellationToken ct)
    {
        var owner = Guid.NewGuid().ToString("N");
        await using var cmd = sql!.CreateCommand("""
            INSERT INTO "ExecutionVerdictLeases" ("JobId", "Owner", "ExpiresAt")
            VALUES (@id, @owner, CURRENT_TIMESTAMP + INTERVAL '60 seconds')
            ON CONFLICT ("JobId") DO UPDATE SET "Owner"=EXCLUDED."Owner", "ExpiresAt"=EXCLUDED."ExpiresAt"
            WHERE "ExecutionVerdictLeases"."ExpiresAt" <= CURRENT_TIMESTAMP
            """);
        cmd.Parameters.AddWithValue("id", jobId); cmd.Parameters.AddWithValue("owner", owner);
        if (await cmd.ExecuteNonQueryAsync(ct) != 1) return null;
        return new Handle(async () =>
        {
            try
            {
                using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await using var release = sql.CreateCommand("""DELETE FROM "ExecutionVerdictLeases" WHERE "JobId"=@id AND "Owner"=@owner""");
                release.Parameters.AddWithValue("id", jobId); release.Parameters.AddWithValue("owner", owner);
                await release.ExecuteNonQueryAsync(budget.Token);
            }
            catch (Exception ex) when (ex is NpgsqlException or TimeoutException or OperationCanceledException)
            { logger.LogWarning("Result delivery lease release deferred: job={JobId} errorType={ErrorType}", jobId, ex.GetType().Name); }
        });
    }

    internal static RedisKey Key(Guid jobId) => $"tf:execution:result-delivery:{jobId:N}";

    private sealed class Handle(Func<ValueTask> release) : IAsyncDisposable
    {
        private int disposed;
        public ValueTask DisposeAsync() => Interlocked.Exchange(ref disposed, 1) == 0 ? release() : ValueTask.CompletedTask;
    }
}
