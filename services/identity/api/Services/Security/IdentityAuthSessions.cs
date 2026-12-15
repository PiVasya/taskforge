using System.Security.Cryptography;
using System.Text;
using StackExchange.Redis;

namespace TaskForge.Identity.Api.Services.Security;

// A session belongs to one account generation. Replacing that generation
// revokes every access/refresh credential without scanning Redis. The account
// generation outlives each live session: if it is lost, old sessions fail closed and the
// next login initializes a new random generation, never a reusable default.
internal static class IdentityAuthSessions
{
    private const string CreateScript = """
        local generation = redis.call('GET', KEYS[2])
        if not generation then
          generation = ARGV[3]
          redis.call('SET', KEYS[2], generation, 'PX', ARGV[2])
        end
        if string.len(generation) ~= 32 then return 0 end
        if redis.call('EXISTS', KEYS[1]) ~= 0 then return 0 end
        redis.call('SET', KEYS[1], generation .. '|' .. ARGV[1], 'PX', ARGV[2])
        if redis.call('PTTL', KEYS[2]) < tonumber(ARGV[2]) then redis.call('PEXPIRE', KEYS[2], ARGV[2]) end
        return 1
        """;

    private const string RotateScript = """
        local generation = redis.call('GET', KEYS[2])
        if not generation or string.len(generation) ~= 32 then return 0 end
        if redis.call('GET', KEYS[1]) ~= generation .. '|' .. ARGV[1] then return 0 end
        redis.call('SET', KEYS[1], generation .. '|' .. ARGV[2], 'PX', ARGV[3])
        if redis.call('PTTL', KEYS[2]) < tonumber(ARGV[3]) then redis.call('PEXPIRE', KEYS[2], ARGV[3]) end
        return 1
        """;

    private const string RememberScript = """
        local generation = redis.call('GET', KEYS[2])
        local session = redis.call('GET', KEYS[1])
        if not generation or string.len(generation) ~= 32 or not session then return 0 end
        if string.sub(session, 1, 33) ~= generation .. '|' then return 0 end
        redis.call('SET', KEYS[1], generation .. '|' .. ARGV[1], 'PX', ARGV[2])
        if redis.call('PTTL', KEYS[2]) < tonumber(ARGV[2]) then redis.call('PEXPIRE', KEYS[2], ARGV[2]) end
        return 1
        """;

    private const string ActiveScript = """
        local generation = redis.call('GET', KEYS[2])
        local session = redis.call('GET', KEYS[1])
        if not generation or string.len(generation) ~= 32 or not session then return 0 end
        if string.sub(session, 1, 33) ~= generation .. '|' then return 0 end
        return 1
        """;

    private const string MatchesScript = """
        local generation = redis.call('GET', KEYS[2])
        if not generation or string.len(generation) ~= 32 then return 0 end
        if redis.call('GET', KEYS[1]) ~= generation .. '|' .. ARGV[1] then return 0 end
        return 1
        """;

    internal static IDatabase Database(HttpContext http) =>
        (http.RequestServices.GetService<IConnectionMultiplexer>()
            ?? throw new InvalidOperationException("Auth sessions require Redis.")).GetDatabase();

    internal static string Key(Guid userId, Guid sessionId) => $"tf:auth:session:v2:{{{userId:N}}}:{sessionId:N}";
    internal static string GenerationKey(Guid userId) => $"tf:auth:generation:v2:{{{userId:N}}}";
    private static string GenerationKey(string sessionKey)
    {
        const string prefix = "tf:auth:session:v2:{";
        if (!sessionKey.StartsWith(prefix, StringComparison.Ordinal) || sessionKey.Length != prefix.Length + 66
            || sessionKey[prefix.Length + 32] != '}' || sessionKey[prefix.Length + 33] != ':'
            || !Guid.TryParseExact(sessionKey.AsSpan(prefix.Length, 32), "N", out var userId)
            || !Guid.TryParseExact(sessionKey.AsSpan(prefix.Length + 34, 32), "N", out _))
            throw new InvalidOperationException("Invalid session key.");
        return GenerationKey(userId);
    }

    internal static string Digest(string? refresh) => refresh is null ? "-" : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(refresh)));
    internal static TimeSpan WithSkew(TimeSpan lifetime) => (lifetime > TimeSpan.Zero ? lifetime : TimeSpan.Zero) + TimeSpan.FromSeconds(30);

    // Login holds the user's SQL row lock from password verification until
    // session creation/commit. Password writers take the same lock and revoke
    // BEFORE changing SQL, so a delayed old-password login cannot mint a new
    // generation's session after a password change.
    internal static async Task<bool> CreateAsync(IDatabase db, string key, string? refresh, TimeSpan lifetime) =>
        (long)await TaskForgeLatency.MeasureAsync("redis", "auth.session", () => db.ScriptEvaluateAsync(CreateScript, new RedisKey[] { key, GenerationKey(key) },
            new RedisValue[] { Digest(refresh), (long)WithSkew(lifetime).TotalMilliseconds, Guid.NewGuid().ToString("N") })) == 1;

    internal static async Task<bool> ChangeRememberAsync(IDatabase db, string key, string? refresh, TimeSpan lifetime) =>
        (long)await TaskForgeLatency.MeasureAsync("redis", "auth.session", () => db.ScriptEvaluateAsync(RememberScript, new RedisKey[] { key, GenerationKey(key) },
            new RedisValue[] { Digest(refresh), (long)WithSkew(lifetime).TotalMilliseconds })) == 1;

    internal static async Task<bool> RotateAsync(IDatabase db, string key, string oldRefresh, string newRefresh, TimeSpan lifetime) =>
        (long)await TaskForgeLatency.MeasureAsync("redis", "auth.session", () => db.ScriptEvaluateAsync(RotateScript, new RedisKey[] { key, GenerationKey(key) },
            new RedisValue[] { Digest(oldRefresh), Digest(newRefresh), (long)WithSkew(lifetime).TotalMilliseconds })) == 1;

    internal static async Task<bool> MatchesRefreshAsync(IDatabase db, string key, string refresh) =>
        (long)await TaskForgeLatency.MeasureAsync("redis", "auth.session", () => db.ScriptEvaluateAsync(MatchesScript, new RedisKey[] { key, GenerationKey(key) },
            new RedisValue[] { Digest(refresh) })) == 1;

    internal static async Task<bool> IsActiveAsync(IDatabase db, string key) =>
        (long)await TaskForgeLatency.MeasureAsync("redis", "auth.session", () => db.ScriptEvaluateAsync(ActiveScript, new RedisKey[] { key, GenerationKey(key) })) == 1;

    internal static async Task RevokeAllAsync(IDatabase db, Guid userId)
    {
        if (!await TaskForgeLatency.MeasureAsync("redis", "auth.session", () => db.StringSetAsync(GenerationKey(userId), Guid.NewGuid().ToString("N"), TimeSpan.FromDays(8))))
            throw new InvalidOperationException("Session revocation was not confirmed.");
    }

    internal static async Task RevokeAsync(IDatabase db, string key) => _ = await TaskForgeLatency.MeasureAsync("redis", "auth.session", () => db.KeyDeleteAsync(key));

    internal static Task<bool> CreateAsync(HttpContext h, string key, string? refresh, TimeSpan life) => CreateAsync(Database(h), key, refresh, life);
    internal static Task<bool> ChangeRememberAsync(HttpContext h, string key, string? refresh, TimeSpan life) => ChangeRememberAsync(Database(h), key, refresh, life);
    internal static Task<bool> RotateAsync(HttpContext h, string key, string oldRefresh, string newRefresh, TimeSpan life) => RotateAsync(Database(h), key, oldRefresh, newRefresh, life);
    internal static Task<bool> MatchesRefreshAsync(HttpContext h, string key, string refresh) => MatchesRefreshAsync(Database(h), key, refresh);
    internal static Task<bool> IsActiveAsync(HttpContext h, string key) => IsActiveAsync(Database(h), key);
    internal static async Task RevokeAllAsync(HttpContext h, Guid uid)
    {
        // A password change retains its mandatory local generation fence.
        await RevokeAllAsync(Database(h), uid);
        await AccountSessionRevocation.TryRemoteAsync(h.RequestServices, uid, "password-change");
    }
    internal static Task RevokeAsync(HttpContext h, string key) => RevokeAsync(Database(h), key);

    internal static IResult Unavailable() => Microsoft.AspNetCore.Http.Results.Json(new
    {
        code = "AUTH_SESSION_UNAVAILABLE",
        message = "Хранилище сессий временно недоступно. Повторите попытку."
    }, statusCode: StatusCodes.Status503ServiceUnavailable);
}
