using Microsoft.Extensions.Configuration;
using StackExchange.Redis;
using TaskForge.Solutions.Api.Services.Energy;
using TaskForge.Testing;
using Xunit;

namespace TaskForge.Solutions.Api.Tests;

public sealed class NodeTopEnergyTests
{
    [Fact]
    public void NodeRedisModeRejectsMissingCredentialsInsteadOfUsingDatabase()
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Quotas:Top:Storage"] = "NodeRedis", ["Quotas:Tasks:Storage"] = "NodeRedis", ["EnergyRedis:Node"] = "node-a" }).Build();
        Assert.Throws<InvalidOperationException>(() => new NodeTopEnergy(cfg));
    }

    [RedisFact]
    [Trait("Category", "Redis")]
    public async Task ParallelSpendsCannotOverdrawAndUsersAreIndependent()
    {
        using var conn = await ConnectionMultiplexer.ConnectAsync(RedisFactAttribute.ConnectionString());
        var db = conn.GetDatabase();
        var user = Guid.NewGuid();
        var other = Guid.NewGuid();
        RedisKey key = $"energy:top:{user:N}";
        try
        {
            var results = await Task.WhenAll(Enumerable.Range(0, 40).Select(_ =>
                NodeTopEnergy.ExecuteAsync(db, user, "spend", 5, TimeSpan.FromMinutes(5), 1, null, TimeSpan.Zero, default)));
            Assert.Equal(5, results.Count(x => x.consumed));
            Assert.All(results, x => Assert.InRange(x.quota.remaining, 0, 5));
            var exhausted = await NodeTopEnergy.ExecuteAsync(db, user, "status", 5, TimeSpan.FromMinutes(5), 1, null, TimeSpan.Zero, default);
            Assert.Equal(0, exhausted.quota.remaining);
            var independent = await NodeTopEnergy.ExecuteAsync(db, other, "status", 5, TimeSpan.FromMinutes(5), 1, null, TimeSpan.Zero, default);
            Assert.Equal(5, independent.quota.remaining);
            var ttl = await db.KeyTimeToLiveAsync(key);
            Assert.NotNull(ttl);
            Assert.InRange(ttl.Value.TotalSeconds, 1450, 1500);
        }
        finally { await db.KeyDeleteAsync(key); }
    }

    [RedisFact]
    [Trait("Category", "Redis")]
    public async Task ParallelRetriesOfOneViewSpendOnceAndRefundDeletesFullBalance()
    {
        using var conn = await ConnectionMultiplexer.ConnectAsync(RedisFactAttribute.ConnectionString());
        var db = conn.GetDatabase();
        var user = Guid.NewGuid();
        var view = Guid.NewGuid();
        RedisKey key = $"energy:top:{user:N}";
        RedisKey marker = $"energy:top:{user:N}:view:{view:N}";
        try
        {
            var results = await Task.WhenAll(Enumerable.Range(0, 40).Select(_ =>
                NodeTopEnergy.ExecuteAsync(db, user, "spend", 5, TimeSpan.FromMinutes(5), 1, view, TimeSpan.FromMinutes(1), default)));
            Assert.All(results, x => { Assert.True(x.consumed); Assert.Equal(4, x.quota.remaining); });
            var refunded = await NodeTopEnergy.ExecuteAsync(db, user, "refund", 5, TimeSpan.FromMinutes(5), 1, null, TimeSpan.Zero, default);
            Assert.Equal(5, refunded.quota.remaining);
            Assert.False(await db.KeyExistsAsync(key));
            Assert.True(await db.KeyExistsAsync(marker));
        }
        finally { await db.KeyDeleteAsync(new[] { key, marker }); }
    }

    [RedisFact]
    [Trait("Category", "Redis")]
    public async Task RefillUsesRedisTimeAndExpiryRepresentsFullEnergy()
    {
        using var conn = await ConnectionMultiplexer.ConnectAsync(RedisFactAttribute.ConnectionString());
        var db = conn.GetDatabase();
        var user = Guid.NewGuid();
        RedisKey key = $"energy:top:{user:N}";
        try
        {
            var interval = TimeSpan.FromSeconds(10);
            var depleted = await NodeTopEnergy.ExecuteAsync(db, user, "spend", 3, interval, 3, null, TimeSpan.Zero, default);
            Assert.Equal(0, depleted.quota.remaining);
            // Construct a historical state using Redis's clock, not the test machine clock.
            var time = (RedisResult[])(await db.ExecuteAsync("TIME"))!;
            var now = (long)time[0] * 1000 + (long)time[1] / 1000;
            await db.StringSetAsync(key, $"0:{now - 15_000}", TimeSpan.FromSeconds(30));
            var restored = await NodeTopEnergy.ExecuteAsync(db, user, "status", 3, interval, 1, null, TimeSpan.Zero, default);
            Assert.Equal(1, restored.quota.remaining);
            Assert.InRange(restored.quota.retryAfterSeconds, 1, 5);
            var ttl = await db.KeyTimeToLiveAsync(key);
            Assert.NotNull(ttl);
            Assert.InRange(ttl.Value.TotalSeconds, 10, 15);
            await db.KeyDeleteAsync(key); // Equivalent to missing ephemeral state after reset.
            var reset = await NodeTopEnergy.ExecuteAsync(db, user, "status", 3, interval, 1, null, TimeSpan.Zero, default);
            Assert.Equal(3, reset.quota.remaining);
            Assert.False(await db.KeyExistsAsync(key));
        }
        finally { await db.KeyDeleteAsync(key); }
    }
}
