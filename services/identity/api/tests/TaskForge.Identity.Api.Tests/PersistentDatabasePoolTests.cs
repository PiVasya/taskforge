using Microsoft.Extensions.Configuration;
using Npgsql;
using TaskForge.Database;
using TaskForge.Testing;
using Xunit;

namespace TaskForge.Identity.Api.Tests;

public sealed class PersistentDatabasePoolTests
{
    private static IConfiguration Config(string cs, bool pgEdge, bool migration = false) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = cs,
            ["Database:RequirePgEdge"] = pgEdge.ToString(),
            ["Database:LocalHost"] = new NpgsqlConnectionStringBuilder(cs).Host,
            ["Database:MigrationJobOnly"] = migration.ToString()
        }).Build();

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public void LocalDatabaseReadRequiresPgEdgeAndExplicitOptIn(
        bool requirePgEdge, bool localIdentityReadEnabled, bool expected)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:RequirePgEdge"] = requirePgEdge.ToString(),
            ["Database:LocalIdentityReadEnabled"] = localIdentityReadEnabled.ToString()
        }).Build();

        Assert.Equal(expected, LocalDatabaseRead.Enabled(config));
    }

    [Fact]
    public void RetentionNeverExpandsMaximumOrEnablesPoolingForMigrations()
    {
        var cfg = Config("Host=127.0.0.1;MaxPoolSize=2;Connection Lifetime=1", true);
        Assert.Equal(2, PersistentDatabasePool.RetainedConnections(cfg, 4));
        using var source = PersistentDatabasePool.Create(cfg, 4);
        var actual = new NpgsqlConnectionStringBuilder(source.ConnectionString);
        Assert.Equal(2, actual.MinPoolSize);
        Assert.Equal(2, actual.MaxPoolSize);
        Assert.Equal(0, actual.ConnectionLifetime);
        Assert.False(actual.NoResetOnClose);
        Assert.False(string.IsNullOrWhiteSpace(actual.ApplicationName));
        using var named = PersistentDatabasePool.Create(Config("Host=localhost;Application Name=custom", true), 1);
        Assert.Equal("custom", new NpgsqlConnectionStringBuilder(named.ConnectionString).ApplicationName);
        Assert.Equal(0, PersistentDatabasePool.RetainedConnections(Config("Host=localhost;Pooling=false", true), 4));
        Assert.Equal(0, PersistentDatabasePool.RetainedConnections(Config("Host=localhost", true, migration: true), 4));
    }

    [PostgresFact]
    [Trait("Category", "Postgres")]
    public async Task WarmupRetainsDistinctSessionsAndReturnsEveryLease()
    {
        var cs = new NpgsqlConnectionStringBuilder(PostgresFactAttribute.ConnectionString())
        { Pooling = true, MinPoolSize = 0, MaxPoolSize = 3, ConnectionLifetime = 0, Timeout = 10 };
        var created = 0;
        var builder = new NpgsqlDataSourceBuilder(cs.ConnectionString);
        builder.UsePhysicalConnectionInitializer(
            _ => { Interlocked.Increment(ref created); },
            _ => { Interlocked.Increment(ref created); return Task.CompletedTask; });
        await using var source = builder.Build();
        var cfg = Config(cs.ConnectionString, true);
        await PersistentDatabasePool.WarmAsync(source, cfg, 4);
        Assert.Equal(3, created);
        await using var a = await source.OpenConnectionAsync();
        await using var b = await source.OpenConnectionAsync();
        await using var c = await source.OpenConnectionAsync();
        Assert.Equal(3, created);
        Assert.Equal(3, new[] { a.ProcessID, b.ProcessID, c.ProcessID }.Distinct().Count());
    }

    [PostgresFact]
    [Trait("Category", "Postgres")]
    public async Task PersistentSourceReusesPhysicalConnectionsWithoutAnExtraWarmupQuery()
    {
        var cs = new NpgsqlConnectionStringBuilder(PostgresFactAttribute.ConnectionString())
        { Pooling = true, MinPoolSize = 0, MaxPoolSize = 2, ConnectionLifetime = 0 };
        bool pgEdge;
        await using (var probe = new NpgsqlConnection(PostgresFactAttribute.ConnectionString()))
        {
            await probe.OpenAsync();
            await using var command = new NpgsqlCommand("SELECT version()", probe);
            pgEdge = ((string)(await command.ExecuteScalarAsync())!).Contains("PostgreSQL", StringComparison.OrdinalIgnoreCase);
        }
        var cfg = Config(cs.ConnectionString, pgEdge);
        await using var source = PersistentDatabasePool.Create(cfg, 2);
        await PersistentDatabasePool.WarmAsync(source, cfg, 2);
        async Task<HashSet<int>> Pids()
        {
            await using var a = await source.OpenConnectionAsync();
            await using var b = await source.OpenConnectionAsync();
            Assert.NotEqual(a.ProcessID, b.ProcessID);
            return [a.ProcessID, b.ProcessID];
        }
        var first = await Pids();
        Assert.True(first.SetEquals(await Pids()));
        // Clear only the test-owned pool, then confirm physical connections
        // can be opened again without a startup version probe.
        source.Clear();
        Assert.Equal(2, (await Pids()).Count);
    }
}
