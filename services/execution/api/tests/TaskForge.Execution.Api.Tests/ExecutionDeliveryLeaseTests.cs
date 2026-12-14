using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;
using TaskForge.Execution.Api.Services.Results;
using TaskForge.Execution.Api.Services.Sql;
using TaskForge.Testing;
using Xunit;

namespace TaskForge.Execution.Api.Tests;

public sealed class ExecutionDeliveryLeaseTests
{
    [Fact]
    public async Task StandaloneDuplicateDeliveriesAreExcludedUntilDisposal()
    {
        var lease = new ExecutionDeliveryLease(new ConfigurationBuilder().Build(), NullLogger<ExecutionDeliveryLease>.Instance);
        var id = Guid.NewGuid();
        var first = await lease.TryAcquireAsync(id, CancellationToken.None);
        Assert.NotNull(first);
        Assert.Null(await lease.TryAcquireAsync(id, CancellationToken.None));
        await first.DisposeAsync();
        await using var second = await lease.TryAcquireAsync(id, CancellationToken.None);
        Assert.NotNull(second);
        // Double-disposal of an old holder cannot release a newer owner.
        await first.DisposeAsync();
        Assert.Null(await lease.TryAcquireAsync(id, CancellationToken.None));
    }

    [Fact]
    public void MultiNodeDeliveryCannotFallBackToProcessLocalCoordination()
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Cluster:MultiNode"] = "true" }).Build();
        Assert.Throws<InvalidOperationException>(() => new ExecutionDeliveryLease(cfg, NullLogger<ExecutionDeliveryLease>.Instance));
    }

    [Fact]
    public async Task CompletionNotificationWakesImmediatelyAndCoalescesWhileInFlight()
    {
        var signals = new SqlResultDeliverySignal();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await using var reader = signals.ReadAllAsync(stop.Token).GetAsyncEnumerator();
        var waiting = reader.MoveNextAsync().AsTask();
        Assert.False(waiting.IsCompleted);
        var id = Guid.NewGuid();
        Assert.True(signals.Signal(id));
        Assert.True(await waiting.WaitAsync(stop.Token));
        Assert.Equal(id, reader.Current);
        Assert.False(signals.Signal(id));
        signals.Complete(id);
        Assert.True(signals.Signal(id));
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal(id, reader.Current);
    }

    [Fact]
    public async Task FullNotificationBufferDoesNotBlockCompletionAndAllowsRecoveryLater()
    {
        var signals = new SqlResultDeliverySignal();
        for (var i = 0; i < 1024; i++) Assert.True(signals.Signal(Guid.NewGuid()));
        var overflow = Guid.NewGuid();
        Assert.False(signals.Signal(overflow));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await using var reader = signals.ReadAllAsync(stop.Token).GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync());
        signals.Complete(reader.Current);
        Assert.True(signals.Signal(overflow));
    }

    [RedisFact]
    [Trait("Category", "Redis")]
    public async Task RedisReplicasHaveOneOwnerAndLateReleaseCannotDeleteReplacementLease()
    {
        using var redis = await ConnectionMultiplexer.ConnectAsync(RedisFactAttribute.ConnectionString());
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Cluster:MultiNode"] = "true" }).Build();
        var replicas = new[]
        {
            new ExecutionDeliveryLease(cfg, NullLogger<ExecutionDeliveryLease>.Instance, redis),
            new ExecutionDeliveryLease(cfg, NullLogger<ExecutionDeliveryLease>.Instance, redis)
        };
        var id = Guid.NewGuid();
        var holders = await Task.WhenAll(replicas.Select(x => x.TryAcquireAsync(id, CancellationToken.None)));
        var winner = Assert.Single(holders, x => x is not null)!;
        try
        {
            Assert.All(await Task.WhenAll(replicas.Select(x => x.TryAcquireAsync(id, CancellationToken.None))), Assert.Null);
            var database = redis.GetDatabase();
            Assert.InRange((await database.KeyTimeToLiveAsync(ExecutionDeliveryLease.Key(id)))!.Value.TotalSeconds, 1, 60);
            // Model a lease that expired and was replaced before its original
            // process resumed: compare-and-delete must retain the new owner.
            await database.StringSetAsync(ExecutionDeliveryLease.Key(id), "replacement-owner", TimeSpan.FromSeconds(60));
            await winner.DisposeAsync();
            Assert.Equal("replacement-owner", (string?)await database.StringGetAsync(ExecutionDeliveryLease.Key(id)));
        }
        finally
        {
            await winner.DisposeAsync();
            await redis.GetDatabase().KeyDeleteAsync(ExecutionDeliveryLease.Key(id));
        }
        await using var next = await replicas[1].TryAcquireAsync(id, CancellationToken.None);
        Assert.NotNull(next);
    }
}
