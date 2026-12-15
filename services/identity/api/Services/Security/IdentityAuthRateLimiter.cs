using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using StackExchange.Redis;
using Npgsql;

namespace TaskForge.Identity.Api.Services.Security;

public sealed record IdentityRateLimitDecision(bool Allowed, int Limit, int Remaining, int RetryAfterSeconds, bool Unavailable = false);

// A single authoritative counter store for every API replica, including the
// local lab. Never allow password checks against a process-local fallback.
public sealed class IdentityAuthRateLimiter(IServiceProvider services, ILogger<IdentityAuthRateLimiter> logger)
{
    private const string IncrementScript = """
        local count = tonumber(redis.call('GET', KEYS[1]) or '0')
        local limit = tonumber(ARGV[1])
        if count < limit then
          count = redis.call('INCR', KEYS[1])
        else
          count = limit + 1
        end
        local ttl = redis.call('TTL', KEYS[1])
        if ttl < 0 then
          redis.call('EXPIRE', KEYS[1], ARGV[2])
          ttl = tonumber(ARGV[2])
        end
        return { count, ttl }
        """;

    private readonly IConnectionMultiplexer? _redis = services.GetService<IConfiguration>()?.GetValue("Cluster:NodeLocalRedis", false) == true
        ? null : services.GetService<IConnectionMultiplexer>();

    // Called before database lookup, token validation, or expensive password
    // hashing. The gateway replaces X-TaskForge-Client-IP; Identity is private
    // and only trusted workloads may connect to it. Never trust arbitrary
    // X-Forwarded-For or X-Real-IP supplied by a caller.
    public async Task<IdentityRateLimitDecision> CheckNetworkAsync(HttpContext http, string bucket, CancellationToken ct)
    {
        var (limit, window) = ResolveRule(bucket);
        var network = Hash(ResolveNetworkAddress(http));
        var rule = bucket == "register" ? (20, TimeSpan.FromHours(1)) : (checked(limit * 10), window);
        var result = await IncrementAsync($"tf:identity:rl:v2:{bucket}:network:{network}", rule.Item1, rule.Item2, ct);
        if (!result.Allowed || bucket != "register") return result;
        return await IncrementAsync($"tf:identity:rl:v2:{bucket}:network:daily:{network}", 80, TimeSpan.FromDays(1), ct);
    }

    // An account ID, not an IP+login pair, is the canonical identity for a
    // resolved user. Different IPs, aliases and replicas spend the same budget.
    public Task<IdentityRateLimitDecision> CheckAccountAsync(string bucket, Guid userId, CancellationToken ct)
        => CheckTargetAsync(bucket, "account", userId.ToString("N"), ct);

    public Task<IdentityRateLimitDecision> CheckAccountWindowAsync(string bucket, Guid userId, int limit, TimeSpan window, CancellationToken ct)
        => IncrementAsync($"tf:identity:rl:v2:{bucket}:account:{Hash(userId.ToString("N"))}", limit, window, ct);

    public Task<IdentityRateLimitDecision> CheckChallengeAsync(string bucket, string challenge, int limit, TimeSpan window, CancellationToken ct)
        => IncrementAsync($"tf:identity:rl:v2:{bucket}:challenge:{Hash(challenge)}", limit, window, ct);

    private Task<IdentityRateLimitDecision> CheckTargetAsync(string bucket, string scope, string identity, CancellationToken ct)
    {
        var (limit, window) = ResolveRule(bucket);
        return IncrementAsync($"tf:identity:rl:v2:{bucket}:{scope}:{Hash(NormalizeIdentity(identity))}", limit, window, ct);
    }

    public Task<IdentityRateLimitDecision> CheckIdentityAsync(string bucket, string identity, CancellationToken ct)
        => CheckTargetAsync(bucket, "identity", identity, ct);

    public async Task<IdentityRateLimitDecision> CheckAsync(HttpContext http, string bucket, string? identity, CancellationToken cancellationToken)
    {
        var network = await CheckNetworkAsync(http, bucket, cancellationToken);
        if (!network.Allowed || string.IsNullOrWhiteSpace(identity)) return network;
        return await CheckIdentityAsync(bucket, identity, cancellationToken);
    }

    private async Task<IdentityRateLimitDecision> IncrementAsync(string key, int limit, TimeSpan window, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (services.GetService<IConfiguration>()?.GetValue("Cluster:NodeLocalRedis", false) == true)
            return await IncrementSqlAsync(key, limit, window, ct);
        if (_redis is null) return new(false, limit, 0, 5, true);
        try
        {
            var seconds = System.Math.Max(1, (int)System.Math.Ceiling(window.TotalSeconds));
            var result = await TaskForgeLatency.MeasureAsync("redis", "auth.rate-limit", () => _redis.GetDatabase().ScriptEvaluateAsync(IncrementScript,
                new RedisKey[] { key }, new RedisValue[] { limit, seconds }).WaitAsync(ct));
            var values = (RedisResult[]?)result;
            if (values is null || values.Length != 2)
                throw new InvalidOperationException("Invalid rate limiter response.");
            var count = (long)values[0];
            var ttl = (long)values[1];
            if (count < 1 || count > limit + 1L || ttl < 0)
                throw new InvalidOperationException("Invalid rate limiter counter.");
            return new(count <= limit, limit, (int)System.Math.Max(0, limit - count), count <= limit ? 0 : (int)System.Math.Max(1, ttl));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Auth rate limiter unavailable: {ErrorType}", ex.GetType().Name);
            return new(false, limit, 0, 5, true);
        }
    }

    private long nextCleanup;
    private async Task<IdentityRateLimitDecision> IncrementSqlAsync(string key, int limit, TimeSpan window, CancellationToken ct)
    {
        try
        {
            var seconds = System.Math.Max(1, (int)System.Math.Ceiling(window.TotalSeconds));
            var source = services.GetRequiredService<NpgsqlDataSource>();
            await using var cmd = source.CreateCommand("""
                INSERT INTO "IdentityRateWindows" AS w ("Key", "Count", "ExpiresAt")
                VALUES (@key, 1, CURRENT_TIMESTAMP + @seconds * INTERVAL '1 second')
                ON CONFLICT ("Key") DO UPDATE SET
                  "Count" = CASE WHEN w."ExpiresAt" <= CURRENT_TIMESTAMP THEN 1 ELSE LEAST(w."Count" + 1, @limit + 1) END,
                  "ExpiresAt" = CASE WHEN w."ExpiresAt" <= CURRENT_TIMESTAMP THEN CURRENT_TIMESTAMP + @seconds * INTERVAL '1 second' ELSE w."ExpiresAt" END
                RETURNING "Count", GREATEST(1, CEIL(EXTRACT(EPOCH FROM ("ExpiresAt" - CURRENT_TIMESTAMP))))::int
                """);
            cmd.Parameters.AddWithValue("key", key);
            cmd.Parameters.AddWithValue("seconds", seconds);
            cmd.Parameters.AddWithValue("limit", limit);
            int count, ttl;
            await using (var reader = await cmd.ExecuteReaderAsync(ct))
            {
                if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("Missing counter result.");
                count = reader.GetInt32(0); ttl = reader.GetInt32(1);
            }
            // Traffic-triggered, bounded expiration cleanup, not idle polling.
            var now = Environment.TickCount64;
            var next = Interlocked.Read(ref nextCleanup);
            if (now >= next && Interlocked.CompareExchange(ref nextCleanup, now + 60_000, next) == next)
            {
                try
                {
                    await using var cleanup = source.CreateCommand("""
                        DELETE FROM "IdentityRateWindows" WHERE "Key" IN
                        (SELECT "Key" FROM "IdentityRateWindows" WHERE "ExpiresAt" <= CURRENT_TIMESTAMP ORDER BY "ExpiresAt" LIMIT 500)
                        AND "ExpiresAt" <= CURRENT_TIMESTAMP
                        """);
                    await cleanup.ExecuteNonQueryAsync(ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                { logger.LogWarning("Rate window cleanup deferred: {ErrorType}", ex.GetType().Name); }
            }
            return new(count <= limit, limit, System.Math.Max(0, limit - count), count <= limit ? 0 : ttl);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Auth rate limiter unavailable: {ErrorType}", ex.GetType().Name);
            return new(false, limit, 0, 5, true);
        }
    }

    private static (int Limit, TimeSpan Window) ResolveRule(string bucket) => bucket switch
    {
        "login" => (12, TimeSpan.FromMinutes(5)),
        "register" => (5, TimeSpan.FromMinutes(10)),
        "refresh" => (120, TimeSpan.FromMinutes(5)),
        "password" => (8, TimeSpan.FromMinutes(10)),
        "password-recovery-request" => (6, TimeSpan.FromMinutes(15)),
        "password-recovery-verify" => (12, TimeSpan.FromMinutes(10)),
        "password-recovery-reset" => (6, TimeSpan.FromMinutes(10)),
        _ => (60, TimeSpan.FromMinutes(1))
    };

    internal static string ResolveNetworkAddress(HttpContext http)
    {
        var header = http.Request.Headers["X-TaskForge-Client-IP"];
        var address = header.Count == 1 && IPAddress.TryParse(header[0], out var forwarded)
            ? forwarded : http.Connection.RemoteIpAddress;
        if (address is null) return "unknown";
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            // IPv6 privacy addresses may change freely inside a /64.
            var bytes = address.GetAddressBytes();
            Array.Clear(bytes, 8, 8);
            return new IPAddress(bytes).ToString() + "/64";
        }
        return address.ToString();
    }

    private static string NormalizeIdentity(string value)
    {
        var normalized = value.Trim().ToLowerInvariant();
        return normalized[..System.Math.Min(normalized.Length, 320)];
    }

    private static string Hash(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
