using Microsoft.Extensions.Configuration;
using Npgsql;
using TaskForge.Database;
using TaskForge.Testing;
using Xunit;

namespace TaskForge.Identity.Api.Tests;

public sealed class PersistentDatabasePoolTests
{
    private static IConfiguration Config(string cs, bool yugabyte, bool migration = false) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = cs,
            ["Database:RequireYugabyte"] = yugabyte.ToString(),
            ["Database:MigrationJobOnly"] = migration.ToString()
        }).Build();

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
        Assert.Equal(0, PersistentDatabasePool.RetainedConnections(Config("Host=localhost;Pooling=false", true), 4));
        Assert.Equal(0, PersistentDatabasePool.RetainedConnections(Config("Host=localhost", true, migration: true), 4));
    }

    [PostgresFact]
    [Trait("Category", "Ysql")]
    public async Task PersistentSourceReusesPhysicalConnectionsAndYsqlWarmupIsExecutable()
    {
        var cs = new NpgsqlConnectionStringBuilder(PostgresFactAttribute.ConnectionString())
        { Pooling = true, MinPoolSize = 0, MaxPoolSize = 2, ConnectionLifetime = 0 };
        bool ysql;
        await using (var probe = new NpgsqlConnection(PostgresFactAttribute.ConnectionString()))
        {
            await probe.OpenAsync();
            await using var command = new NpgsqlCommand("SELECT version()", probe);
            ysql = ((string)(await command.ExecuteScalarAsync())!).Contains("-YB-", StringComparison.OrdinalIgnoreCase);
        }
        var cfg = Config(cs.ConnectionString, ysql);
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
        // Clear only the test-owned pool. The next physical opens must also
        // run the initializer on YSQL, not depend on the initial startup batch.
        source.Clear();
        Assert.Equal(2, (await Pids()).Count);
    }
}
