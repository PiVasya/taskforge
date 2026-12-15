using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;
using TaskForge.Identity.Api.Domain;
using TaskForge.Identity.Api.Services.Access;
using TaskForge.Identity.Api.Services.Common;
using TaskForge.Identity.Api.Services.Security;
using TaskForge.Testing;
using Xunit;

namespace TaskForge.Identity.Api.Tests;

public sealed class AuthSessionRegistryTests
{
    private static IConfiguration Config() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Jwt:Key"] = "auth-session-test-key-123456789-abcdefghijklmnopqrstuvwxyz-ABCDEFGHIJKLMN",
        ["Jwt:Issuer"] = "SessionTests", ["Jwt:Audience"] = "SessionTests"
    }).Build();

    private static async Task<int> AccessAsync(IServiceProvider services, string access)
    {
        var app = new ApplicationBuilder(services);
        app.UseTaskForgeRequestSecurity("identity");
        app.Run(context => {
            Assert.NotNull(TaskForgeRequestSecurity.ValidateUser(context, Config()));
            context.Response.StatusCode = 204;
            return Task.CompletedTask;
        });
        var http = new DefaultHttpContext { RequestServices = services };
        http.Request.Method = "GET";
        http.Request.Path = "/api/profile";
        http.Request.Headers.Cookie = "tf_at=" + access;
        http.Response.Body = new MemoryStream();
        await app.Build()(http);
        return http.Response.StatusCode;
    }

    [Fact]
    public async Task LegacyAndUnavailableSessionStateCannotAuthorize()
    {
        var cfg = Config();
        var user = new IdentityUser { Id = Guid.NewGuid(), Login = "test", Role = "User" };
        using var services = new ServiceCollection().AddSingleton(cfg).BuildServiceProvider();
        Assert.Equal(401, await AccessAsync(services, IdentityApiAccessService.CreateJwt(user, cfg, TimeSpan.FromMinutes(5), "access")));
        var creds = IdentityApiCommonService.CreateLoginCredentials(user, cfg, ["User"], true);
        Assert.Equal(503, await AccessAsync(services, creds.Access));
    }

    [RedisFact]
    [Trait("Category", "Redis")]
    public async Task RedisRotationAndRevocationAreAtomicAndApplyAcrossRequests()
    {
        var connection = RedisFactAttribute.ConnectionString();
        using var redis = await ConnectionMultiplexer.ConnectAsync(connection);
        var db = redis.GetDatabase();
        var cfg = Config();
        var user = new IdentityUser { Id = Guid.NewGuid(), Login = "test", Role = "User" };
        var creds = IdentityApiCommonService.CreateLoginCredentials(user, cfg, ["User"], true);
        var key = IdentityAuthSessions.Key(user.Id, creds.SessionId);
        using var services = new ServiceCollection().AddSingleton(cfg).AddSingleton<IConnectionMultiplexer>(redis).BuildServiceProvider();
        try
        {
            Assert.Equal(401, await AccessAsync(services, creds.Access));
            Assert.True(await IdentityAuthSessions.CreateAsync(db, key, creds.Refresh, creds.RefreshLifetime));
            Assert.Equal(204, await AccessAsync(services, creds.Access));
            Assert.NotEqual(creds.Refresh, (await db.StringGetAsync(key)).ToString());
            var next = IdentityApiCommonService.CreateLoginCredentials(user, cfg, ["User"], true, creds.SessionId);
            var other = IdentityApiCommonService.CreateLoginCredentials(user, cfg, ["User"], true, creds.SessionId);
            var results = await Task.WhenAll(
                IdentityAuthSessions.RotateAsync(db, key, creds.Refresh!, next.Refresh!, next.RefreshLifetime),
                IdentityAuthSessions.RotateAsync(db, key, creds.Refresh!, other.Refresh!, other.RefreshLifetime));
            Assert.Single(results, x => x);
            Assert.False(await IdentityAuthSessions.MatchesRefreshAsync(db, key, creds.Refresh!));
            var winner = results[0] ? next : other;
            Assert.True(await IdentityAuthSessions.MatchesRefreshAsync(db, key, winner.Refresh!));
            await IdentityAuthSessions.RevokeAsync(db, key);
            Assert.Equal(401, await AccessAsync(services, creds.Access));
            Assert.Equal(401, await AccessAsync(services, winner.Access));
            Assert.False(await IdentityAuthSessions.RotateAsync(db, key, winner.Refresh!, other.Refresh!, other.RefreshLifetime));
            Assert.False(await IdentityAuthSessions.ChangeRememberAsync(db, key, other.Refresh, other.RefreshLifetime));
        }
        finally { await db.KeyDeleteAsync(new RedisKey[] { key, IdentityAuthSessions.GenerationKey(user.Id) }); }
    }

    [RedisFact]
    [Trait("Category", "Redis")]
    public async Task AccountRevocationFencesAccessRefreshAndRememberWithoutDeletingSessionKeys()
    {
        using var redis = await ConnectionMultiplexer.ConnectAsync(RedisFactAttribute.ConnectionString());
        var db = redis.GetDatabase();
        var cfg = Config();
        var user = new IdentityUser { Id = Guid.NewGuid(), Login = "test", Role = "User" };
        using var a = new ServiceCollection().AddSingleton(cfg).AddSingleton<IConnectionMultiplexer>(redis).BuildServiceProvider();
        using var b = new ServiceCollection().AddSingleton(cfg).AddSingleton<IConnectionMultiplexer>(redis).BuildServiceProvider();
        var sessions = Enumerable.Range(0, 3).Select(i =>
            IdentityApiCommonService.CreateLoginCredentials(user, cfg, ["User"], i != 0)).ToArray();
        var keys = sessions.Select(x => IdentityAuthSessions.Key(user.Id, x.SessionId)).ToArray();
        try
        {
            for (var i = 0; i < sessions.Length; i++)
            {
                Assert.True(await IdentityAuthSessions.CreateAsync(db, keys[i], sessions[i].Refresh, sessions[i].AccessLifetime));
                Assert.Equal(204, await AccessAsync(i % 2 == 0 ? a : b, sessions[i].Access));
            }
            // Race old-session writes with revocation. A write may win before
            // revocation, but none may resurrect access after it has completed.
            await Task.WhenAll(
                IdentityAuthSessions.RotateAsync(db, keys[1], sessions[1].Refresh!, "test-next-refresh", TimeSpan.FromMinutes(1)),
                IdentityAuthSessions.ChangeRememberAsync(db, keys[0], "test-remember-refresh", TimeSpan.FromMinutes(1)),
                IdentityAuthSessions.RevokeAllAsync(db, user.Id));
            for (var i = 0; i < sessions.Length; i++)
            {
                Assert.True(await db.KeyExistsAsync(keys[i]));
                Assert.Equal(401, await AccessAsync(i % 2 == 0 ? b : a, sessions[i].Access));
                Assert.False(await IdentityAuthSessions.ChangeRememberAsync(db, keys[i], null, TimeSpan.FromMinutes(1)));
            }
            Assert.False(await IdentityAuthSessions.RotateAsync(db, keys[1], "test-next-refresh", "another", TimeSpan.FromMinutes(1)));
            Assert.False(await IdentityAuthSessions.MatchesRefreshAsync(db, keys[2], sessions[2].Refresh!));
            var fresh = IdentityApiCommonService.CreateLoginCredentials(user, cfg, ["User"], true);
            var freshKey = IdentityAuthSessions.Key(user.Id, fresh.SessionId);
            try
            {
                Assert.True(await IdentityAuthSessions.CreateAsync(db, freshKey, fresh.Refresh, fresh.RefreshLifetime));
                Assert.Equal(204, await AccessAsync(a, fresh.Access));
                Assert.Equal(401, await AccessAsync(b, sessions[1].Access));
            }
            finally { await db.KeyDeleteAsync(freshKey); }
        }
        finally { await db.KeyDeleteAsync(keys.Select(x => (RedisKey)x).Append(IdentityAuthSessions.GenerationKey(user.Id)).ToArray()); }
    }

    [RedisFact]
    [Trait("Category", "Redis")]
    public async Task MissingGenerationFailsClosedAndNewLoginNeverResurrectsOldSessions()
    {
        using var redis = await ConnectionMultiplexer.ConnectAsync(RedisFactAttribute.ConnectionString());
        var db = redis.GetDatabase();
        var cfg = Config();
        var user = new IdentityUser { Id = Guid.NewGuid(), Login = "test", Role = "User" };
        using var services = new ServiceCollection().AddSingleton(cfg).AddSingleton<IConnectionMultiplexer>(redis).BuildServiceProvider();
        var old = IdentityApiCommonService.CreateLoginCredentials(user, cfg, ["User"], true);
        var fresh = IdentityApiCommonService.CreateLoginCredentials(user, cfg, ["User"], true);
        var oldKey = IdentityAuthSessions.Key(user.Id, old.SessionId);
        var freshKey = IdentityAuthSessions.Key(user.Id, fresh.SessionId);
        try
        {
            Assert.True(await IdentityAuthSessions.CreateAsync(db, oldKey, old.Refresh, old.RefreshLifetime));
            await db.KeyDeleteAsync(IdentityAuthSessions.GenerationKey(user.Id));
            Assert.Equal(401, await AccessAsync(services, old.Access));
            Assert.False(await IdentityAuthSessions.RotateAsync(db, oldKey, old.Refresh!, fresh.Refresh!, fresh.RefreshLifetime));
            Assert.True(await IdentityAuthSessions.CreateAsync(db, freshKey, fresh.Refresh, fresh.RefreshLifetime));
            Assert.Equal(204, await AccessAsync(services, fresh.Access));
            Assert.Equal(401, await AccessAsync(services, old.Access));
        }
        finally { await db.KeyDeleteAsync(new RedisKey[] { oldKey, freshKey, IdentityAuthSessions.GenerationKey(user.Id) }); }
    }

    private static IConfiguration SiteConfig(string site)
    {
        var cfg = Config();
        cfg["Cluster:NodeLocalRedis"] = "true";
        cfg["Cluster:SessionSite"] = site;
        cfg["Cluster:SessionSites"] = "node-a,node-b";
        return cfg;
    }

    [Fact]
    public void NodeCredentialsAreDistinctAndOldRefreshCannotSurvivePasswordChange()
    {
        var user = new IdentityUser { Id = Guid.NewGuid(), Login = "test", PasswordHash = "old", PasswordSalt = "salt" };
        var a = SiteConfig("node-a"); var b = SiteConfig("node-b");
        var creds = IdentityApiCommonService.CreateLoginCredentials(user, a, ["User"], true);
        Assert.NotNull(IdentityApiAccessService.ValidateToken(creds.Access, a, true));
        Assert.Null(IdentityApiAccessService.ValidateToken(creds.Access, b, true));
        Assert.Null(IdentityApiAccessService.ValidateToken(creds.Refresh, b, true));
        var refresh = IdentityApiAccessService.ValidateToken(creds.Refresh, a, true)!;
        Assert.True(IdentityApiAccessService.MatchesCredential(refresh, user, a));
        user.PasswordHash = "new";
        Assert.False(IdentityApiAccessService.MatchesCredential(refresh, user, a));
    }

    [RedisFact]
    [Trait("Category", "Redis")]
    public async Task SiteSessionsStayInTheirOwnRedisKeyspaceAndRevocationIsExplicit()
    {
        // Two separate Redis logical databases are isolated state boundaries in
        // the disposable Redis fixture. Deployment tests additionally enforce
        // distinct physical instances and Local-only Services.
        var optsA = ConfigurationOptions.Parse(RedisFactAttribute.ConnectionString());
        var optsB = ConfigurationOptions.Parse(RedisFactAttribute.ConnectionString());
        optsA.DefaultDatabase = 0; optsB.DefaultDatabase = 1;
        using var redisA = await ConnectionMultiplexer.ConnectAsync(optsA);
        using var redisB = await ConnectionMultiplexer.ConnectAsync(optsB);
        var dbA = redisA.GetDatabase(); var dbB = redisB.GetDatabase();
        var cfgA = SiteConfig("node-a"); var cfgB = SiteConfig("node-b");
        var user = new IdentityUser { Id = Guid.NewGuid(), Login = "test", Role = "User" };
        var first = IdentityApiCommonService.CreateLoginCredentials(user, cfgA, ["User"], true);
        var second = IdentityApiCommonService.CreateLoginCredentials(user, cfgB, ["User"], true);
        var keyA = IdentityAuthSessions.Key(user.Id, first.SessionId);
        var keyB = IdentityAuthSessions.Key(user.Id, second.SessionId);
        using var a = new ServiceCollection().AddSingleton(cfgA).AddSingleton<IConnectionMultiplexer>(redisA).BuildServiceProvider();
        using var b = new ServiceCollection().AddSingleton(cfgB).AddSingleton<IConnectionMultiplexer>(redisB).BuildServiceProvider();
        try
        {
            Assert.True(await IdentityAuthSessions.CreateAsync(dbA, keyA, first.Refresh, first.RefreshLifetime));
            Assert.False(await dbB.KeyExistsAsync(keyA));
            Assert.True(await IdentityAuthSessions.CreateAsync(dbB, keyB, second.Refresh, second.RefreshLifetime));
            Assert.Equal(204, await AccessAsync(a, first.Access));
            Assert.Equal(204, await AccessAsync(b, second.Access));
            Assert.Equal(401, await AccessAsync(b, first.Access));
            Assert.Equal(401, await AccessAsync(a, second.Access));
            await IdentityAuthSessions.RevokeAllAsync(dbA, user.Id);
            Assert.Equal(401, await AccessAsync(a, first.Access));
            Assert.Equal(204, await AccessAsync(b, second.Access));
            await IdentityAuthSessions.RevokeAllAsync(dbB, user.Id);
            Assert.Equal(401, await AccessAsync(b, second.Access));
        }
        finally
        {
            await dbA.KeyDeleteAsync(new RedisKey[] { keyA, IdentityAuthSessions.GenerationKey(user.Id) });
            await dbB.KeyDeleteAsync(new RedisKey[] { keyB, IdentityAuthSessions.GenerationKey(user.Id) });
        }
    }

}
