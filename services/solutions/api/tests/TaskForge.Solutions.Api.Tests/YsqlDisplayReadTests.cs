using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Npgsql;
using TaskForge.Database;
using TaskForge.Solutions.Api.Data;
using TaskForge.Testing;
using Xunit;

namespace TaskForge.Solutions.Api.Tests;

public sealed class YsqlDisplayReadTests
{
    private static IConfiguration Config(bool ysql, bool enabled, bool migration = false) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:RequireYugabyte"] = ysql.ToString(),
            ["Database:DisplayFollowerReads"] = enabled.ToString(),
            ["Database:MigrationJobOnly"] = migration.ToString()
        }).Build();

    [Fact]
    public void FollowerModeRequiresExplicitOptInAndIsDisabledForMigrationJobs()
    {
        Assert.False(YsqlDisplayRead.Enabled(Config(false, true)));
        Assert.False(YsqlDisplayRead.Enabled(Config(true, false)));
        Assert.False(YsqlDisplayRead.Enabled(Config(true, true, true)));
        Assert.True(YsqlDisplayRead.Enabled(Config(true, true)));
    }

    [PostgresFact]
    [Trait("Category", "Ysql")]
    public async Task DisplayTransactionScopesSettingsAcrossCommitRollbackAndPoolReuse()
    {
        var cs = new NpgsqlConnectionStringBuilder(PostgresFactAttribute.ConnectionString())
        { Pooling = true, MinPoolSize = 0, MaxPoolSize = 1 };
        await using var source = NpgsqlDataSource.Create(cs.ConnectionString);
        var options = new DbContextOptionsBuilder<SolutionsDbContext>().UseNpgsql(source).Options;
        await using var db = new SolutionsDbContext(options);
        await db.Database.OpenConnectionAsync();
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        async Task<string> Scalar(string sql)
        {
            await using var cmd = new NpgsqlCommand(sql, connection,
                db.Database.CurrentTransaction?.GetDbTransaction() as NpgsqlTransaction);
            return (string)(await cmd.ExecuteScalarAsync())!;
        }
        if (!(await Scalar("SELECT version()")).Contains("-YB-", StringComparison.OrdinalIgnoreCase)) return;
        var originalFollower = await Scalar("SHOW yb_read_from_followers");
        var originalReadOnly = await Scalar("SHOW transaction_read_only");
        var originalTimeout = await Scalar("SHOW statement_timeout");
        var originalStaleness = await Scalar("SHOW yb_follower_read_staleness_ms");
        var pid = connection.ProcessID;
        var cfg = Config(true, true);
        async Task<string> Read(CancellationToken ct)
        {
            Assert.Equal("on", await Scalar("SHOW transaction_read_only"));
            Assert.Equal("on", await Scalar("SHOW yb_read_from_followers"));
            Assert.Equal("30000", await Scalar("SHOW yb_follower_read_staleness_ms"));
            return await Scalar("SELECT 'display'::text");
        }
        async Task AssertRestored()
        {
            Assert.Null(db.Database.CurrentTransaction);
            Assert.Equal(originalFollower, await Scalar("SHOW yb_read_from_followers"));
            Assert.Equal(originalReadOnly, await Scalar("SHOW transaction_read_only"));
            Assert.Equal(originalTimeout, await Scalar("SHOW statement_timeout"));
            Assert.Equal(originalStaleness, await Scalar("SHOW yb_follower_read_staleness_ms"));
        }
        Assert.Equal("display", await YsqlDisplayRead.ReadAsync(db, cfg, Read, CancellationToken.None));
        await AssertRestored();
        await Assert.ThrowsAsync<InvalidOperationException>(() => YsqlDisplayRead.ReadAsync<string>(db, cfg,
            async ct => { await Read(ct); throw new InvalidOperationException("test rollback"); }, CancellationToken.None));
        await AssertRestored();
        Assert.Equal(originalFollower, await YsqlDisplayRead.ReadAsync(db, cfg,
            _ => Scalar("SHOW yb_read_from_followers"), CancellationToken.None, displayOnly: false));
        await db.Database.CloseConnectionAsync();
        await db.Database.OpenConnectionAsync();
        Assert.Equal(pid, connection.ProcessID);
        await AssertRestored();
    }
}
