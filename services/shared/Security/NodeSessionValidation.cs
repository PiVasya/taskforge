using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace TaskForge.Cluster;

public sealed record NodeSessionRequest(string Site, Guid UserId, Guid SessionId);
public sealed record NodeSessionState(string Site, bool Active);
public sealed record NodeRevokeRequest(string ExcludeSite, Guid UserId);
public sealed record NodeRevokeResult(string Site, bool Revoked);

// A site's issuer, audience and derived signing key bind a credential to the
// physical entry node. The gateway overwrites the site header in EVERY proxy
// location. The headless identity service is only used for administrative
// revocation and for an exceptional remote API invocation, never a local read.
public static class NodeSessionValidation
{
    public const string SiteHeader = "X-TaskForge-Site";
    private static readonly HttpClient PeerClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2), ConnectTimeout = TimeSpan.FromSeconds(2)
    });
    public static bool Enabled(IConfiguration cfg) => cfg.GetValue("Cluster:NodeLocalRedis", false);
    public static bool Enabled(HttpContext http) => Enabled(http.RequestServices.GetRequiredService<IConfiguration>());
    public static string[] Sites(IConfiguration cfg) => (cfg["Cluster:SessionSites"] ?? "")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    public static string LocalSite(IConfiguration cfg)
    {
        var site = cfg["Cluster:SessionSite"];
        if (string.IsNullOrEmpty(site) || !Sites(cfg).Contains(site, StringComparer.Ordinal))
            throw new InvalidOperationException("Missing local session site.");
        return site;
    }
    public static string? RequestSite(HttpContext http, IConfiguration cfg)
    {
        if (!Enabled(cfg)) return null;
        var local = LocalSite(cfg);
        if (!http.Request.Headers.TryGetValue(SiteHeader, out var supplied)) return local;
        return supplied.Count == 1 && Sites(cfg).Contains(supplied[0], StringComparer.Ordinal)
            ? supplied[0] : throw new InvalidOperationException("Invalid session site.");
    }
    public static string Issuer(IConfiguration cfg, string? site) => Scoped(cfg["Jwt:Issuer"] ?? "TaskForge", site);
    public static string Audience(IConfiguration cfg, string? site) => Scoped(cfg["Jwt:Audience"] ?? "TaskForge", site);
    private static string Scoped(string value, string? site) => site is null ? value : value + "/site/" + site;
    public static byte[] SigningKey(string key, string? site) => site is null ? Encoding.UTF8.GetBytes(key) :
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes("TaskForge/site-token/v1/" + site));

    public static async Task<bool> IsActiveAsync(HttpContext http, ClaimsPrincipal principal)
    {
        var uid = principal.FindFirstValue(ClaimTypes.NameIdentifier) ?? principal.FindFirstValue("sub");
        if (!Guid.TryParse(uid, out var userId) || !Guid.TryParse(principal.FindFirstValue("tf_sid"), out var sessionId)) return false;
        var cfg = http.RequestServices.GetRequiredService<IConfiguration>();
        var site = RequestSite(http, cfg);
        if (site == LocalSite(cfg)) return await LocalActiveAsync(http.RequestServices, userId, sessionId);
        // The signed token still belongs to the ingress site. If Kubernetes
        // chose a remote API, ask the origin site's Identity (not its Redis).
        // Never create a copy of the session or accept an unverified token.
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
            budget.CancelAfter(TimeSpan.FromSeconds(5));
            var peers = await IdentityPeersAsync(cfg, budget.Token);
            var states = await Task.WhenAll(peers.Select(p => PostAsync<NodeSessionRequest, NodeSessionState>(cfg, p,
                "/api/internal/auth/session-state", new(site!, userId, sessionId), budget.Token)));
            var valid = states.Where(x => x is not null && x.Site == site).ToArray();
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("TaskForge.AuthSite")
                .LogInformation("AUTH_SITE_FALLBACK Origin={Origin} API={API} Confirmed={Confirmed}", site, LocalSite(cfg), valid.Length == 1);
            if (valid.Length == 1) return valid[0]!.Active;
            throw new InvalidOperationException("Origin session store unavailable.");
        }
        catch (Exception ex) when (!http.RequestAborted.IsCancellationRequested)
        {
            throw new InvalidOperationException("Origin session store unavailable.", ex);
        }
    }
    public static async Task<bool> LocalActiveAsync(IServiceProvider services, Guid uid, Guid sid)
    {
        var redis = services.GetRequiredService<IConnectionMultiplexer>().GetDatabase();
        const string script = """
            local generation = redis.call('GET', KEYS[2])
            local session = redis.call('GET', KEYS[1])
            if not generation or string.len(generation) ~= 32 or not session then return 0 end
            if string.sub(session, 1, 33) ~= generation .. '|' then return 0 end
            return 1
            """;
        return (long)await TaskForgeLatency.MeasureAsync("redis", "auth.session", () => redis.ScriptEvaluateAsync(script,
            new RedisKey[] { $"tf:auth:session:v2:{{{uid:N}}}:{sid:N}", $"tf:auth:generation:v2:{{{uid:N}}}" })) == 1;
    }
    public static async Task<IPAddress[]> IdentityPeersAsync(IConfiguration cfg, CancellationToken ct)
    {
        var host = cfg["Cluster:SessionIdentityPeers"];
        if (string.IsNullOrWhiteSpace(host)) throw new InvalidOperationException("Missing Identity peer discovery.");
        return (await Dns.GetHostAddressesAsync(host, ct)).Distinct().Take(100).ToArray();
    }
    public static async Task<TResponse?> PostAsync<TRequest,TResponse>(IConfiguration cfg, IPAddress address,
        string path, TRequest body, CancellationToken ct) where TResponse : class
    {
        try
        {
            var key = cfg["InternalApi:Key"] ?? cfg["TaskForgeInternalApi:ApiKey"] ?? cfg["TaskForge:InternalKey"];
            if (string.IsNullOrWhiteSpace(key)) throw new InvalidOperationException("Missing internal credential.");
            var url = new UriBuilder("http", address.ToString(), 8080, path).Uri;
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
            request.Headers.TryAddWithoutValidation("X-Internal-Key", key);
            using var response = await PeerClient.SendAsync(request, ct);
            return response.IsSuccessStatusCode ? await response.Content.ReadFromJsonAsync<TResponse>(cancellationToken: ct) : null;
        }
        catch (Exception) { return null; }
    }
}
