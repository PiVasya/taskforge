using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;
using TaskForge.Identity.Api.Domain;
using TaskForge.Identity.Api.Services.Access;
using TaskForge.Identity.Api.Services.Common;
using TaskForge.Identity.Api.Services.Security;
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

    [Fact]
    public async Task RedisRotationAndRevocationAreAtomicAndApplyAcrossRequests()
    {
        var connection = Environment.GetEnvironmentVariable("TASKFORGE_TEST_REDIS");
        if (string.IsNullOrWhiteSpace(connection))
        {
            Assert.False(Environment.GetEnvironmentVariable("CI") == "true", "CI must supply disposable Redis");
            return;
        }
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
        finally { await db.KeyDeleteAsync(key); }
    }
}
