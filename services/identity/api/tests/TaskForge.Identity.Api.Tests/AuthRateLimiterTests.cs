using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;
using TaskForge.Identity.Api.Services.Common;
using TaskForge.Identity.Api.Services.Security;
using TaskForge.Testing;
using Xunit;

namespace TaskForge.Identity.Api.Tests;

public sealed class AuthRateLimiterTests
{
    private static IdentityAuthRateLimiter Limiter(IServiceProvider services) =>
        new(services, NullLogger<IdentityAuthRateLimiter>.Instance);

    [Fact]
    public async Task MissingRedisNeverAllowsAuthentication()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var http = new DefaultHttpContext();
        var decision = await Limiter(services).CheckAsync(http, "login", "example", default);
        Assert.False(decision.Allowed);
        Assert.True(decision.Unavailable);
        var result = IdentityApiCommonService.RateLimitResult(http, decision);
        Assert.Equal(503, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
    }

    [Fact]
    public void NormalizesIpv6PrivacyAddressesAndIgnoresUntrustedForwardedFor()
    {
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.1");
        http.Request.Headers["X-Forwarded-For"] = "192.0.2.99";
        http.Request.Headers["X-Real-IP"] = "192.0.2.99";
        Assert.Equal("192.0.2.1", IdentityAuthRateLimiter.ResolveNetworkAddress(http));
        http.Request.Headers["X-TaskForge-Client-IP"] = "2001:db8:10:20:abcd:1:2:3";
        var first = IdentityAuthRateLimiter.ResolveNetworkAddress(http);
        http.Request.Headers["X-TaskForge-Client-IP"] = "2001:db8:10:20:ffff:4:5:6";
        Assert.Equal(first, IdentityAuthRateLimiter.ResolveNetworkAddress(http));
        http.Request.Headers["X-TaskForge-Client-IP"] = "::ffff:192.0.2.1";
        Assert.Equal("192.0.2.1", IdentityAuthRateLimiter.ResolveNetworkAddress(http));
    }

    [RedisFact]
    [Trait("Category", "Redis")]
    public async Task AccountBudgetIsAtomicAcrossIndependentApiInstances()
    {
        using var a = await ConnectionMultiplexer.ConnectAsync(RedisFactAttribute.ConnectionString());
        using var b = await ConnectionMultiplexer.ConnectAsync(RedisFactAttribute.ConnectionString());
        using var servicesA = new ServiceCollection().AddSingleton<IConnectionMultiplexer>(a).BuildServiceProvider();
        using var servicesB = new ServiceCollection().AddSingleton<IConnectionMultiplexer>(b).BuildServiceProvider();
        var replicas = new[] { Limiter(servicesA), Limiter(servicesB) };
        var user = Guid.NewGuid();
        var attempts = await Task.WhenAll(Enumerable.Range(0, 40).Select(i =>
            replicas[i % 2].CheckAccountAsync("login", user, default)));
        Assert.Equal(12, attempts.Count(x => x.Allowed));
        Assert.All(attempts.Where(x => !x.Allowed), x =>
        {
            Assert.False(x.Unavailable);
            Assert.InRange(x.RetryAfterSeconds, 1, 300);
        });
        Assert.True((await replicas[1].CheckAccountAsync("login", Guid.NewGuid(), default)).Allowed);
    }

    [RedisFact]
    [Trait("Category", "Redis")]
    public async Task RecoveryChallengeCannotExceedAtomicBudgetOrExtendWindow()
    {
        using var redis = await ConnectionMultiplexer.ConnectAsync(RedisFactAttribute.ConnectionString());
        using var services = new ServiceCollection().AddSingleton<IConnectionMultiplexer>(redis).BuildServiceProvider();
        var challenge = Guid.NewGuid().ToString("N");
        var limiter = Limiter(services);
        var attempts = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => limiter.CheckChallengeAsync(
            "password-recovery-verify", challenge, 5, TimeSpan.FromSeconds(4), default)));
        Assert.Equal(5, attempts.Count(x => x.Allowed));
        Assert.False((await limiter.CheckChallengeAsync("password-recovery-verify", challenge, 5, TimeSpan.FromSeconds(4), default)).Allowed);
        await Task.Delay(TimeSpan.FromSeconds(5));
        Assert.True((await limiter.CheckChallengeAsync("password-recovery-verify", challenge, 5, TimeSpan.FromSeconds(4), default)).Allowed);
    }
}
