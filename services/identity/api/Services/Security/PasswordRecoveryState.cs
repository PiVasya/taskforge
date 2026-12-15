using StackExchange.Redis;
using Microsoft.EntityFrameworkCore;
using TaskForge.Identity.Api.Data;

namespace TaskForge.Identity.Api.Services.Security;

// Recovery grants are credentials, not an optional cache. Keep one current
// challenge OR grant per account, with atomic transitions across API replicas.
// The common hash tag keeps every script in one slot if Redis is clustered.
internal sealed class PasswordRecoveryState(IServiceProvider services)
{
    internal const string Prefix = "tf:identity:{password-recovery-v2}:";

    private const string IssueScript = """
        redis.call('SET', KEYS[1], ARGV[1], 'PX', ARGV[2])
        redis.call('SET', KEYS[2], KEYS[1], 'PX', ARGV[2])
        return 1
        """;

    private const string CurrentScript = """
        if redis.call('GET', KEYS[2]) ~= KEYS[1] then return 0 end
        if redis.call('GET', KEYS[1]) ~= ARGV[1] then return 0 end
        return 1
        """;

    private const string PromoteScript = """
        if redis.call('GET', KEYS[2]) ~= KEYS[1] then return 0 end
        if redis.call('GET', KEYS[1]) ~= ARGV[1] then return 0 end
        redis.call('SET', KEYS[3], ARGV[2], 'PX', ARGV[3])
        redis.call('SET', KEYS[2], KEYS[3], 'PX', ARGV[3])
        redis.call('DEL', KEYS[1])
        return 1
        """;

    private const string ConsumeScript = """
        if redis.call('GET', KEYS[2]) ~= KEYS[1] then return 0 end
        if redis.call('GET', KEYS[1]) ~= ARGV[1] then return 0 end
        redis.call('DEL', KEYS[1], KEYS[2])
        return 1
        """;

    private const string CancelScript = """
        redis.call('DEL', KEYS[1])
        if redis.call('GET', KEYS[2]) == KEYS[1] then
          redis.call('DEL', KEYS[2])
        end
        return 1
        """;

    private IdentityDbContext? Sql => services.GetService<IConfiguration>()?.GetValue("Cluster:NodeLocalRedis", false) == true
        ? services.GetRequiredService<IdentityDbContext>() : null;

    private static async Task<T> GuardSql<T>(Func<Task<T>> operation)
    {
        try { return await operation(); }
        catch (Exception ex) when (ex is Npgsql.NpgsqlException or DbUpdateException or TimeoutException)
        { throw new PasswordRecoveryUnavailableException(); }
    }
    private static IQueryable<Domain.IdentityRecoveryRecord> Current(IdentityDbContext db, string key, string userKey, string raw) =>
        db.RecoveryRecords.Where(x => x.Key == key && x.UserKey == userKey && x.Payload == raw && x.ExpiresAt > DateTimeOffset.UtcNow);

    private IDatabase Database => (services.GetService<IConnectionMultiplexer>()
        ?? throw new PasswordRecoveryUnavailableException()).GetDatabase();

    internal async Task<string?> ReadAsync(string key, CancellationToken ct)
    {
        if (Sql is { } db) return await GuardSql(() => db.RecoveryRecords.AsNoTracking()
            .Where(x => x.Key == key && x.ExpiresAt > DateTimeOffset.UtcNow).Select(x => x.Payload).SingleOrDefaultAsync(ct));
        var value = await TaskForgeLatency.MeasureAsync("redis", "auth.recovery", () => Database.StringGetAsync(key).WaitAsync(ct));
        return value.IsNull ? null : value.ToString();
    }

    internal async Task RemoveAsync(string key, CancellationToken ct)
    {
        if (Sql is { } db) _ = await GuardSql(() => db.RecoveryRecords.Where(x => x.Key == key || x.UserKey == key).ExecuteDeleteAsync(ct));
        else _ = await TaskForgeLatency.MeasureAsync("redis", "auth.recovery", () => Database.KeyDeleteAsync(key).WaitAsync(ct));
    }

    internal Task<bool> IsCurrentAsync(string key, string userKey, string raw, CancellationToken ct) =>
        Sql is { } db ? GuardSql(() => Current(db, key, userKey, raw).AnyAsync(ct)) : EvaluateAsync(CurrentScript, [key, userKey], [raw], ct);

    internal Task<bool> IssueAsync(string key, string userKey, string raw, TimeSpan lifetime, CancellationToken ct) =>
        Sql is { } db ? GuardSql(async () => await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "IdentityRecoveryRecords" ("UserKey", "Key", "Payload", "ExpiresAt")
            VALUES ({userKey}, {key}, {raw}, CURRENT_TIMESTAMP + {Milliseconds(lifetime)} * INTERVAL '1 millisecond')
            ON CONFLICT ("UserKey") DO UPDATE SET "Key"=EXCLUDED."Key", "Payload"=EXCLUDED."Payload", "ExpiresAt"=EXCLUDED."ExpiresAt"
            """, ct) == 1) : EvaluateAsync(IssueScript, [key, userKey], [raw, Milliseconds(lifetime)], ct);

    internal Task<bool> PromoteAsync(string challengeKey, string userKey, string challengeRaw,
        string grantKey, string grantRaw, TimeSpan lifetime, CancellationToken ct) =>
        Sql is { } db ? GuardSql(async () => await Current(db, challengeKey, userKey, challengeRaw).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.Key, grantKey).SetProperty(x => x.Payload, grantRaw).SetProperty(x => x.ExpiresAt, DateTimeOffset.UtcNow + lifetime), ct) == 1) :
        EvaluateAsync(PromoteScript, [challengeKey, userKey, grantKey],
            [challengeRaw, grantRaw, Milliseconds(lifetime)], ct);

    internal Task<bool> ConsumeAsync(string grantKey, string userKey, string grantRaw, CancellationToken ct) =>
        Sql is { } db ? GuardSql(async () => await Current(db, grantKey, userKey, grantRaw).ExecuteDeleteAsync(ct) == 1) : EvaluateAsync(ConsumeScript, [grantKey, userKey], [grantRaw], ct);

    internal Task<bool> CancelAsync(string key, string userKey, CancellationToken ct) =>
        Sql is { } db ? GuardSql(async () => { await db.RecoveryRecords.Where(x => x.Key == key && x.UserKey == userKey).ExecuteDeleteAsync(ct); return true; }) : EvaluateAsync(CancelScript, [key, userKey], [], ct);

    private async Task<bool> EvaluateAsync(string script, RedisKey[] keys, RedisValue[] values, CancellationToken ct) =>
        (long)await TaskForgeLatency.MeasureAsync("redis", "auth.recovery", () => Database.ScriptEvaluateAsync(script, keys, values).WaitAsync(ct)) == 1;

    private static long Milliseconds(TimeSpan lifetime) =>
        lifetime > TimeSpan.Zero ? checked((long)System.Math.Ceiling(lifetime.TotalMilliseconds))
            : throw new ArgumentOutOfRangeException(nameof(lifetime));
}

internal sealed class PasswordRecoveryUnavailableException : Exception { }
