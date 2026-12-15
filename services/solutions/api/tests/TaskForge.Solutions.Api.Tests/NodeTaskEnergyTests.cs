using Microsoft.Extensions.Configuration;
using StackExchange.Redis;
using TaskForge.Solutions.Api.Services.Energy;
using TaskForge.Testing;
using Xunit;

namespace TaskForge.Solutions.Api.Tests;

public sealed class NodeTaskEnergyTests
{
    private static readonly (int Capacity, TimeSpan Interval) Policy = (5, TimeSpan.FromMinutes(5));
    private static TaskEnergyReceipt Receipt(Guid user, Guid id, string kind = "submission") =>
        new(user, id, kind == "sync" ? id : Guid.NewGuid(), kind, 1);

    private static Task<TaskEnergyMutation> Run(IDatabase db, Guid user, string op, TaskEnergyReceipt? receipt = null) =>
        NodeTopEnergy.ExecuteTaskAsync(db, user, op, Policy, receipt, 1, default);

    private static async Task Cleanup(IDatabase db, Guid user, IEnumerable<Guid> ids)
    {
        await db.KeyDeleteAsync($"energy:tasks:{user:N}");
        foreach (var id in ids)
        {
            await db.KeyDeleteAsync($"energy:tasks:receipt:{id:N}");
            await db.SortedSetRemoveAsync("energy:tasks:pending-results", id.ToString("N"));
        }
    }

    [Fact]
    public void AllRuntimeProfilesRejectDatabaseQuotaMode()
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Quotas:Top:Storage"] = "NodeRedis",
            ["Quotas:Tasks:Storage"] = "Database", ["EnergyRedis:Node"] = "node-a", ["EnergyRedis:Password"] = "test"
        }).Build();
        Assert.Throws<InvalidOperationException>(() => new NodeTopEnergy(cfg));
    }

    [RedisFact]
    [Trait("Category", "Redis")]
    public async Task ParallelReservationsAreAtomicAndIndependentOfTopBucket()
    {
        using var conn = await ConnectionMultiplexer.ConnectAsync(RedisFactAttribute.ConnectionString());
        var db = conn.GetDatabase();
        var user = Guid.NewGuid();
        var ids = Enumerable.Range(0, 40).Select(_ => Guid.NewGuid()).ToArray();
        try
        {
            var results = await Task.WhenAll(ids.Select(id => Run(db, user, "reserve", Receipt(user, id))));
            Assert.Equal(5, results.Count(x => x.Result.consumed));
            Assert.All(results, x => Assert.InRange(x.Result.quota.remaining, 0, 5));
            Assert.Equal(0, (await Run(db, user, "status")).Result.quota.remaining);
            var top = await NodeTopEnergy.ExecuteAsync(db, user, "status", 5, Policy.Interval, 1, null, TimeSpan.Zero, default);
            Assert.Equal(5, top.quota.remaining);
            var ttl = await db.KeyTimeToLiveAsync($"energy:tasks:{user:N}");
            Assert.NotNull(ttl);
            Assert.InRange(ttl.Value.TotalSeconds, 1450, 1500);
        }
        finally { await Cleanup(db, user, ids); }
    }

    [RedisFact]
    [Trait("Category", "Redis")]
    public async Task RetryingOneOperationSpendsOnceAndOldGenerationCannotRefundNewDebit()
    {
        using var conn = await ConnectionMultiplexer.ConnectAsync(RedisFactAttribute.ConnectionString());
        var db = conn.GetDatabase();
        var user = Guid.NewGuid();
        var id = Guid.NewGuid();
        try
        {
            var reservations = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Run(db, user, "reserve", Receipt(user, id))));
            Assert.All(reservations, r => { Assert.True(r.Result.consumed); Assert.Equal(4, r.Result.quota.remaining); });
            var first = reservations[0].Receipt!;
            Assert.All(reservations, r => Assert.Equal(first.Token, r.Receipt!.Token));
            var refunds = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Run(db, user, "refund", first)));
            Assert.Single(refunds.Where(r => r.Result.consumed));
            Assert.False(await db.KeyExistsAsync($"energy:tasks:{user:N}"));
            var reopened = await Run(db, user, "reserve", Receipt(user, id));
            Assert.True(reopened.Result.consumed);
            Assert.NotEqual(first.Token, reopened.Receipt!.Token);
            Assert.False((await Run(db, user, "refund", first)).Result.consumed);
            Assert.Equal(4, (await Run(db, user, "status")).Result.quota.remaining);
            Assert.True((await Run(db, user, "settle", reopened.Receipt)).Result.consumed);
            Assert.False((await Run(db, user, "refund", reopened.Receipt)).Result.consumed);
        }
        finally { await Cleanup(db, user, [id]); }
    }

    [RedisFact]
    [Trait("Category", "Redis")]
    public async Task LostReceiptCannotCreditLaterBalanceAndRefillUsesRedisClock()
    {
        using var conn = await ConnectionMultiplexer.ConnectAsync(RedisFactAttribute.ConnectionString());
        var db = conn.GetDatabase();
        var user = Guid.NewGuid();
        var oldId = Guid.NewGuid();
        var newId = Guid.NewGuid();
        var key = $"energy:tasks:{user:N}";
        try
        {
            var old = (await Run(db, user, "reserve", Receipt(user, oldId, "sync"))).Receipt!;
            await db.KeyDeleteAsync(new RedisKey[] { key, $"energy:tasks:receipt:{oldId:N}" });
            Assert.Equal(5, (await Run(db, user, "status")).Result.quota.remaining);
            var latest = await Run(db, user, "reserve", Receipt(user, newId, "sync"));
            Assert.Equal(4, latest.Result.quota.remaining);
            Assert.False((await Run(db, user, "refund", old)).Result.consumed);
            var wrongToken = latest.Receipt! with { Token = Guid.NewGuid() };
            Assert.False((await Run(db, user, "refund", wrongToken)).Result.consumed);
            var time = (RedisResult[])(await db.ExecuteAsync("TIME"))!;
            var now = (long)time[0] * 1000 + (long)time[1] / 1000;
            await db.StringSetAsync(key, $"1:{now - 450_000}", TimeSpan.FromMinutes(20));
            Assert.Equal(2, (await Run(db, user, "status")).Result.quota.remaining);
        }
        finally { await Cleanup(db, user, [oldId, newId]); }
    }
}
