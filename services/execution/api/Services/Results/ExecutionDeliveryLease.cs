using System.Collections.Concurrent;
using StackExchange.Redis;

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
    private readonly ILogger<ExecutionDeliveryLease> logger;

    public ExecutionDeliveryLease(IConfiguration cfg, ILogger<ExecutionDeliveryLease> logger,
        IConnectionMultiplexer? redis = null)
    {
        this.redis = redis;
        this.logger = logger;
        if (cfg.GetValue("Cluster:MultiNode", false) && redis is null)
            throw new InvalidOperationException("Multi-node verdict delivery requires the configured Redis connection.");
    }

    internal async Task<IAsyncDisposable?> TryAcquireAsync(Guid jobId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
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

    internal static RedisKey Key(Guid jobId) => $"tf:execution:result-delivery:{jobId:N}";

    private sealed class Handle(Func<ValueTask> release) : IAsyncDisposable
    {
        private int disposed;
        public ValueTask DisposeAsync() => Interlocked.Exchange(ref disposed, 1) == 0 ? release() : ValueTask.CompletedTask;
    }
}
