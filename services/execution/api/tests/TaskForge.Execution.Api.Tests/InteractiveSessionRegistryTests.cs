using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using TaskForge.Execution.Api.Services.Interactive;
using TaskForge.Testing;
using Xunit;

namespace TaskForge.Execution.Api.Tests;

public sealed class InteractiveSessionRegistryTests
{
    private static InteractiveSessionRegistry LocalRegistry() =>
        new(new ConfigurationBuilder().Build());

    private static (InteractiveSessionPayload Payload, string Ticket)? Create(
        InteractiveSessionRegistry registry, Guid userId, bool isAdmin = false)
    {
        using var doc = JsonDocument.Parse("{}");
        return registry.TryCreate(userId, isAdmin, "csharp", "csharp-runner", "Console.WriteLine(1);",
            80, 24, 120_000, 256, doc.RootElement);
    }

    [Fact]
    public void LocalTicketsAreSingleUseAndFreedAfterRelease()
    {
        var registry = LocalRegistry();
        var user = Guid.NewGuid();
        var first = Create(registry, user);
        Assert.NotNull(first);
        Assert.Null(Create(registry, user));
        Assert.False(registry.TryActivate(first.Value.Payload.Id, "wrong", out _));
        Assert.False(registry.TryActivate(first.Value.Payload.Id, first.Value.Ticket, out _, Guid.NewGuid()));
        Assert.True(registry.TryActivate(first.Value.Payload.Id, first.Value.Ticket, out var activated, user));
        Assert.Equal(user, activated.UserId);
        Assert.False(registry.TryActivate(first.Value.Payload.Id, first.Value.Ticket, out _));
        registry.Release(first.Value.Payload.Id);
        Assert.NotNull(Create(registry, user));
    }

    [Fact]
    public void AdminCanOpenThreeSessionsButNotFour()
    {
        var registry = LocalRegistry();
        var user = Guid.NewGuid();
        Assert.NotNull(Create(registry, user, isAdmin: true));
        Assert.NotNull(Create(registry, user, isAdmin: true));
        Assert.NotNull(Create(registry, user, isAdmin: true));
        Assert.Null(Create(registry, user, isAdmin: true));
    }

    [Fact]
    public void MultiNodeNeverFallsBackToLocalMemory()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cluster:MultiNode"] = "true"
        }).Build();
        Assert.Throws<InvalidOperationException>(() => new InteractiveSessionRegistry(config));
    }

    [Fact]
    public void ExplicitLocalStoreIsRejectedInMultiNodeMode()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cluster:MultiNode"] = "true",
            ["InteractiveSessions:Store"] = "memory"
        }).Build();
        Assert.Throws<InvalidOperationException>(() => new InteractiveSessionRegistry(config));
    }
}

// The Redis gate runs against a disposable store. Without its endpoint xUnit
// reports a skip rather than recording an unexecuted integration as a pass.
public sealed class InteractiveSessionRedisIntegrationTests
{
    [RedisFact]
    [Trait("Category", "Redis")]
    public async Task CompetingReplicasCannotExceedTheUserLimitOrConsumeATicketTwice()
    {
        var connection = RedisFactAttribute.ConnectionString();
        using var redis1 = await StackExchange.Redis.ConnectionMultiplexer.ConnectAsync(connection);
        using var redis2 = await StackExchange.Redis.ConnectionMultiplexer.ConnectAsync(connection);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cluster:MultiNode"] = "true",
            ["InteractiveSessions:Store"] = "redis"
        }).Build();
        var replicas = new[] { new InteractiveSessionRegistry(config, redis1), new InteractiveSessionRegistry(config, redis2) };
        var user = Guid.NewGuid();
        using var doc = JsonDocument.Parse("{}");
        var createStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var creations = replicas.Select(async replica =>
        {
            await createStart.Task;
            return replica.TryCreate(user, false, "csharp", "csharp-runner", "Console.WriteLine(42);",
                80, 24, 120_000, 256, doc.RootElement);
        }).ToArray();
        createStart.SetResult();
        try
        {
            var results = await Task.WhenAll(creations);
            var winner = Assert.Single(results, result => result.HasValue)
                ?? throw new Xunit.Sdk.XunitException("One replica must create the user's session.");
            var activateStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var activations = replicas.Select(async replica =>
            {
                await activateStart.Task;
                return replica.TryActivate(winner.Payload.Id, winner.Ticket, out _, user);
            }).ToArray();
            activateStart.SetResult();

            Assert.Single(await Task.WhenAll(activations), accepted => accepted);
        }
        finally
        {
            // Also clean up successful creations if another replica failed or a
            // regression allowed two winners; never flush unrelated test keys.
            foreach (var creation in creations.Where(task => task.IsCompletedSuccessfully))
                if (await creation is { } result) replicas[0].Release(result.Payload.Id);
        }
    }

    [RedisFact]
    [Trait("Category", "Redis")]
    public void TicketsAndPerUserLimitsAreSharedAcrossInstances()
    {
        var connection = RedisFactAttribute.ConnectionString();

        using var multiplexer = StackExchange.Redis.ConnectionMultiplexer.Connect(connection);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cluster:MultiNode"] = "true",
            ["InteractiveSessions:Store"] = "redis"
        }).Build();
        var api1 = new InteractiveSessionRegistry(config, multiplexer);
        var api2 = new InteractiveSessionRegistry(config, multiplexer);
        var user = Guid.NewGuid();
        using var doc = JsonDocument.Parse("{}");
        var original = api1.TryCreate(user, false, "csharp", "csharp-runner", "Console.WriteLine(42);",
            80, 24, 120_000, 256, doc.RootElement);
        Assert.NotNull(original);
        try
        {
            Assert.Null(api2.TryCreate(user, false, "csharp", "csharp-runner", "Console.WriteLine(0);",
                80, 24, 120_000, 256, doc.RootElement));
            Assert.False(api2.TryActivate(original.Value.Payload.Id, original.Value.Ticket, out _, Guid.NewGuid()));
            Assert.True(api2.TryActivate(original.Value.Payload.Id, original.Value.Ticket, out var session, user));
            Assert.Equal("Console.WriteLine(42);", session.Code);
            Assert.False(api1.TryActivate(original.Value.Payload.Id, original.Value.Ticket, out _));
        }
        finally
        {
            api1.Release(original.Value.Payload.Id);
        }
        var replacement = api2.TryCreate(user, false, "csharp", "csharp-runner", "Console.WriteLine(1);",
            80, 24, 120_000, 256, doc.RootElement);
        Assert.NotNull(replacement);
        try
        {
            Assert.True(api1.TryActivate(replacement.Value.Payload.Id, replacement.Value.Ticket, out _, user));
        }
        finally
        {
            api2.Release(replacement.Value.Payload.Id);
        }
    }
}

public sealed class InteractiveSessionSqlIntegrationTests
{
    [PostgresFact]
    [Trait("Category", "BrokerRecovery")]
    public async Task IndependentReplicasShareAtomicReservationsWithoutRedis()
    {
        var cfg = new Npgsql.NpgsqlConnectionStringBuilder(PostgresFactAttribute.ConnectionString());
        if (cfg.Host is not ("127.0.0.1" or "localhost" or "::1") || cfg.Database != "taskforge_broker_recovery_test")
            throw new InvalidOperationException("Dedicated loopback Execution test database required.");
        cfg.Database = "taskforge_reservation_test_" + Guid.NewGuid().ToString("N"); cfg.Pooling = false;
        var options = new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<TaskForge.Execution.Api.Data.ExecutionDbContext>().UseNpgsql(cfg.ConnectionString).Options;
        await using var db = new TaskForge.Execution.Api.Data.ExecutionDbContext(options);
        try
        {
            await db.Database.EnsureCreatedAsync();
            await using var a = Npgsql.NpgsqlDataSource.Create(cfg.ConnectionString);
            await using var b = Npgsql.NpgsqlDataSource.Create(cfg.ConnectionString);
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                { ["Cluster:MultiNode"] = "true", ["Cluster:NodeLocalRedis"] = "true" }).Build();
            var one = new InteractiveSessionRegistry(config, sql: a);
            var two = new InteractiveSessionRegistry(config, sql: b);
            var user = Guid.NewGuid();
            using var doc = JsonDocument.Parse("{}");
            (InteractiveSessionPayload Payload, string Ticket)? Reserve(InteractiveSessionRegistry r) =>
                r.TryCreate(user, false, "csharp", "csharp-runner", "Console.WriteLine(1);", 80, 24, 1000, 256, doc.RootElement);
            var reserved = await Task.WhenAll(Task.Run(() => Reserve(one)), Task.Run(() => Reserve(two)));
            var winner = Assert.Single(reserved.Where(x => x.HasValue)).Value;
            var claimed = await Task.WhenAll(Task.Run(() => one.TryActivate(winner.Payload.Id, winner.Ticket, out _, user)),
                Task.Run(() => two.TryActivate(winner.Payload.Id, winner.Ticket, out _, user)));
            Assert.Single(claimed.Where(x => x));
            Assert.False(two.TryActivate(winner.Payload.Id, winner.Ticket, out _, user));
            two.Release(winner.Payload.Id);
            Assert.NotNull(Reserve(one));
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }
}
