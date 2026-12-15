using TaskForge.Cluster;
using StackExchange.Redis;

namespace TaskForge.Identity.Api.Services.Security;

// Block/deletion is already committed to Identity DB. Revocation is best
// effort per site; a failed node cannot roll back the committed account state.
// No polling and no peer Redis connection. Only these rare security events
// touch other sites; password writers keep their mandatory local fence.
internal static class AccountSessionRevocation
{
    internal static async Task<bool> TryLocalAsync(IServiceProvider services, Guid uid, string reason)
    {
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("TaskForge.AuthRevocation");
        try
        {
            await IdentityAuthSessions.RevokeAllAsync(services.GetRequiredService<IConnectionMultiplexer>().GetDatabase(), uid)
                .WaitAsync(TimeSpan.FromSeconds(2));
            logger.LogInformation("AUTH_REVOKE_LOCAL Reason={Reason} Success=true", reason);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning("AUTH_REVOKE_LOCAL Reason={Reason} Success=false ErrorType={ErrorType}", reason, ex.GetType().Name);
            return false;
        }
    }
    internal static async Task TryAllAsync(IServiceProvider services, Guid uid, string reason, CancellationToken ct)
    {
        // Once the DB write is committed, still attempt invalidation on a
        // client disconnect. The independent bounded budget prevents hangs.
        await Task.WhenAll(TryLocalAsync(services, uid, reason), TryRemoteAsync(services, uid, reason));
    }
    internal static async Task TryRemoteAsync(IServiceProvider services, Guid uid, string reason)
    {
        var cfg = services.GetRequiredService<IConfiguration>();
        if (!NodeSessionValidation.Enabled(cfg)) return;
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("TaskForge.AuthRevocation");
        try
        {
            var local = NodeSessionValidation.LocalSite(cfg);
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var peers = await NodeSessionValidation.IdentityPeersAsync(cfg, budget.Token);
            var responses = await Task.WhenAll(peers.Select(p => NodeSessionValidation.PostAsync<NodeRevokeRequest, NodeRevokeResult>(cfg, p,
                "/api/internal/auth/revoke-site", new(local, uid), budget.Token)));
            var success = responses.Where(x => x is { Revoked: true }).Select(x => x!.Site).ToHashSet(StringComparer.Ordinal);
            foreach (var site in NodeSessionValidation.Sites(cfg).Where(s => s != local))
                if (success.Contains(site)) logger.LogInformation("AUTH_REVOKE_PEER Site={Site} Reason={Reason} Success=true", site, reason);
                else logger.LogWarning("AUTH_REVOKE_PEER Site={Site} Reason={Reason} Success=false", site, reason);
        }
        catch (Exception ex) { logger.LogWarning("AUTH_REVOKE_DISCOVERY Reason={Reason} ErrorType={ErrorType}", reason, ex.GetType().Name); }
    }
}
