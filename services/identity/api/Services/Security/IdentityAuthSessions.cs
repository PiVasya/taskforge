using System.Security.Cryptography;
using System.Text;
using StackExchange.Redis;

namespace TaskForge.Identity.Api.Services.Security;

// Authoritative positive session registry. No fallback to a local cache; no raw JWT storage.
internal static class IdentityAuthSessions
{
    private const string RotateScript = """
        local existing = redis.call('GET', KEYS[1])
        if not existing or existing ~= ARGV[1] then return 0 end
        redis.call('SET', KEYS[1], ARGV[2], 'PX', ARGV[3])
        return 1
        """;

    internal static IDatabase Database(HttpContext http) =>
        (http.RequestServices.GetService<IConnectionMultiplexer>()
            ?? throw new InvalidOperationException("Auth sessions require Redis.")).GetDatabase();

    internal static string Key(Guid userId, Guid sessionId) => $"tf:auth:session:v1:{userId:N}:{sessionId:N}";
    internal static string Digest(string? refresh) => refresh is null ? "-" : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(refresh)));
    internal static TimeSpan WithSkew(TimeSpan lifetime) => (lifetime > TimeSpan.Zero ? lifetime : TimeSpan.Zero) + TimeSpan.FromSeconds(30);

    internal static Task<bool> CreateAsync(IDatabase db, string key, string? refresh, TimeSpan lifetime) =>
        db.StringSetAsync(key, Digest(refresh), expiry: WithSkew(lifetime), when: When.NotExists);

    internal static Task<bool> ChangeRememberAsync(IDatabase db, string key, string? refresh, TimeSpan lifetime) =>
        db.StringSetAsync(key, Digest(refresh), expiry: WithSkew(lifetime), when: When.Exists);

    internal static async Task<bool> RotateAsync(IDatabase db, string key, string oldRefresh, string newRefresh, TimeSpan lifetime) =>
        (long)await db.ScriptEvaluateAsync(RotateScript, new RedisKey[] { key },
            new RedisValue[] { Digest(oldRefresh), Digest(newRefresh), (long)WithSkew(lifetime).TotalMilliseconds }) == 1;

    internal static async Task<bool> MatchesRefreshAsync(IDatabase db, string key, string refresh) =>
        await db.StringGetAsync(key) == (RedisValue)Digest(refresh);

    internal static async Task RevokeAsync(IDatabase db, string key) => _ = await db.KeyDeleteAsync(key);

    internal static IResult Unavailable() => Microsoft.AspNetCore.Http.Results.Json(new
    {
        code = "AUTH_SESSION_UNAVAILABLE",
        message = "Хранилище сессий временно недоступно. Повторите попытку."
    }, statusCode: StatusCodes.Status503ServiceUnavailable);
}
