using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;
using TaskForge.Identity.Api.Data;
using TaskForge.Identity.Api.Endpoints;
using TaskForge.Identity.Api.Services.Security;
using TaskForge.Testing;
using Xunit;

namespace TaskForge.Identity.Api.Tests;

public sealed class PasswordRecoveryStateTests
{
    [RedisFact]
    [Trait("Category", "Redis")]
    public async Task RealVerifyEndpointIssuesOneGrantAcrossTwoApiReplicas()
    {
        using var redis = await ConnectionMultiplexer.ConnectAsync(RedisFactAttribute.ConnectionString());
        await using var a = await Replica.StartAsync(redis);
        await using var b = await Replica.StartAsync(redis);
        var fixture = await a.IssueAsync();
        var responses = await Task.WhenAll(Enumerable.Range(0, 24)
            .Select(i => (i % 2 == 0 ? a : b).VerifyAsync(fixture.Token, fixture.Code)));
        try
        {
            var winner = Assert.Single(responses, r => r.IsSuccessStatusCode);
            Assert.All(responses.Where(r => !r.IsSuccessStatusCode), r =>
                Assert.Contains(r.StatusCode, new[] { HttpStatusCode.BadRequest, HttpStatusCode.TooManyRequests }));
            var cookie = Assert.Single(winner.Headers.GetValues("Set-Cookie"), x => x.StartsWith("tf_prt="));
            var resetToken = cookie.Split(';')[0]["tf_prt=".Length..];
            var key = IdentityApiEndpoints.PasswordRecoveryGrantKey(resetToken);
            var raw = await a.State.ReadAsync(key, default);
            Assert.NotNull(raw);
            Assert.Null(await a.State.ReadAsync(fixture.Key, default));
            // The very same production operation used before the SQL password
            // compare-and-swap is also single-use under parallel reset requests.
            var consumed = await Task.WhenAll(Enumerable.Range(0, 24).Select(i =>
                (i % 2 == 0 ? a : b).State.ConsumeAsync(key, fixture.UserKey, raw!, default)));
            Assert.Equal(1, consumed.Count(x => x));
        }
        finally { foreach (var response in responses) response.Dispose(); }
    }

    [RedisFact]
    [Trait("Category", "Redis")]
    public async Task RealVerifyEndpointExhaustsChallengeAndCannotReviveIt()
    {
        using var redis = await ConnectionMultiplexer.ConnectAsync(RedisFactAttribute.ConnectionString());
        await using var a = await Replica.StartAsync(redis);
        await using var b = await Replica.StartAsync(redis);
        var fixture = await a.IssueAsync();
        var responses = await Task.WhenAll(Enumerable.Range(0, 24)
            .Select(i => (i % 2 == 0 ? a : b).VerifyAsync(fixture.Token, "00000000")));
        try
        {
            Assert.All(responses, r => Assert.False(r.IsSuccessStatusCode));
            Assert.Contains(responses, r => r.StatusCode == HttpStatusCode.TooManyRequests);
            Assert.Null(await a.State.ReadAsync(fixture.Key, default));
            using var correctAfterExhaustion = await b.VerifyAsync(fixture.Token, fixture.Code);
            Assert.False(correctAfterExhaustion.IsSuccessStatusCode);
        }
        finally { foreach (var response in responses) response.Dispose(); }
    }

    [RedisFact]
    [Trait("Category", "Redis")]
    public async Task ReissueAndOldCancellationCannotRestoreOrCancelNewChallenge()
    {
        using var redis = await ConnectionMultiplexer.ConnectAsync(RedisFactAttribute.ConnectionString());
        await using var a = await Replica.StartAsync(redis);
        await using var b = await Replica.StartAsync(redis);
        var old = await a.IssueAsync();
        var current = await b.IssueAsync(old.UserId);
        await a.State.CancelAsync(old.Key, old.UserKey, default);
        using var staleResponse = await a.VerifyAsync(old.Token, old.Code);
        Assert.Equal(HttpStatusCode.BadRequest, staleResponse.StatusCode);
        using var currentResponse = await b.VerifyAsync(current.Token, current.Code);
        Assert.Equal(HttpStatusCode.OK, currentResponse.StatusCode);
    }

    [RedisFact]
    [Trait("Category", "Redis")]
    public async Task ExpiredChallengeCannotIssueGrantAndReissueSharesAccountBudget()
    {
        using var redis = await ConnectionMultiplexer.ConnectAsync(RedisFactAttribute.ConnectionString());
        await using var a = await Replica.StartAsync(redis);
        var expired = await a.IssueAsync(lifetime: TimeSpan.FromMilliseconds(20));
        await Task.Delay(60);
        using var expiredResponse = await a.VerifyAsync(expired.Token, expired.Code);
        Assert.Equal(HttpStatusCode.BadRequest, expiredResponse.StatusCode);

        var user = Guid.NewGuid();
        // Three independent challenges cannot turn twelve account attempts
        // into eighteen. The fixture bypasses delivery only, not verification.
        for (var challenge = 0; challenge < 2; challenge++)
        {
            var f = await a.IssueAsync(user);
            for (var attempt = 0; attempt < 6; attempt++)
            {
                using var response = await a.VerifyAsync(f.Token, "00000000");
                Assert.False(response.IsSuccessStatusCode);
            }
        }
        var last = await a.IssueAsync(user);
        using var blocked = await a.VerifyAsync(last.Token, last.Code);
        Assert.Equal(HttpStatusCode.TooManyRequests, blocked.StatusCode);
    }

    [Fact]
    public async Task MissingRedisReturns503FromActualRecoveryEndpoint()
    {
        await using var app = await Replica.StartAsync(null);
        using var response = await app.VerifyAsync(Guid.NewGuid().ToString("N"), "12345678");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    private sealed record Fixture(Guid UserId, string Token, string Code, string Key, string UserKey);

    private sealed class Replica(WebApplication app, HttpClient client) : IAsyncDisposable
    {
        internal PasswordRecoveryState State => app.Services.GetRequiredService<PasswordRecoveryState>();

        internal static async Task<Replica> StartAsync(IConnectionMultiplexer? redis)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
            builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["PasswordRecovery:SigningKey"] = "test-only-recovery-signing-key-not-used-by-application"
            });
            if (redis != null) builder.Services.AddSingleton(redis);
            builder.Services.AddSingleton<PasswordRecoveryState>();
            builder.Services.AddSingleton<IdentityAuthRateLimiter>();
            builder.Services.AddHttpClient();
            // Verify never touches SQL. Register the real context solely for
            // DI binding of the other endpoints; no database connection opens.
            builder.Services.AddDbContext<IdentityDbContext>(o => o.UseNpgsql("Host=127.0.0.1;Database=unused;Username=unused"));
            var app = builder.Build();
            IdentityApiEndpoints.MapPasswordRecoveryEndpoints(app);
            await app.StartAsync();
            var client = new HttpClient(new HttpClientHandler { UseCookies = false })
            {
                BaseAddress = new Uri(app.Urls.Single()), Timeout = TimeSpan.FromSeconds(15)
            };
            // Distinct simulated trusted gateway networks keep independent
            // tests from sharing the production network-rate-limit key.
            var id = Guid.NewGuid().ToString("N");
            client.DefaultRequestHeaders.Add("X-TaskForge-Client-IP", $"2001:db8:{id[..4]}:{id[4..8]}::1");
            return new(app, client);
        }

        internal async Task<Fixture> IssueAsync(Guid? user = null, TimeSpan? lifetime = null)
        {
            var userId = user ?? Guid.NewGuid();
            var token = Guid.NewGuid().ToString("N");
            const string code = "12345678";
            var ttl = lifetime ?? TimeSpan.FromMinutes(2);
            var key = IdentityApiEndpoints.PasswordRecoveryChallengeKey(token);
            var userKey = IdentityApiEndpoints.PasswordRecoveryUserChallengeKey(userId);
            var challenge = new IdentityApiEndpoints.PasswordRecoveryChallenge(userId,
                IdentityApiEndpoints.PasswordRecoveryCodeHash(token, code, app.Configuration),
                "test-password-marker", DateTimeOffset.UtcNow.Add(ttl));
            await State.IssueAsync(key, userKey, JsonSerializer.Serialize(challenge), ttl, default);
            return new(userId, token, code, key, userKey);
        }

        internal async Task<HttpResponseMessage> VerifyAsync(string token, string code)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/password-recovery/verify")
            {
                Content = JsonContent.Create(new { verificationCode = code })
            };
            request.Headers.Add("Cookie", $"tf_prc={token}");
            return await client.SendAsync(request);
        }

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }
}
