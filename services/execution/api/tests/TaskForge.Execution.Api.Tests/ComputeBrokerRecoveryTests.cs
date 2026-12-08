using Microsoft.EntityFrameworkCore;
using Npgsql;
using TaskForge.Execution.Api.Data;
using TaskForge.Execution.Api.Domain;
using TaskForge.Execution.Api.Services.Compute;
using TaskForge.Testing;
using Xunit;

namespace TaskForge.Execution.Api.Tests;

public sealed class ComputeBrokerRecoveryTests
{
    [PostgresFact]
    [Trait("Category", "BrokerRecovery")]
    public async Task ReconnectRequeuesOnlyUnclaimedOutboxRowsAndRetainsGeneration()
    {
        var connection = PostgresFactAttribute.ConnectionString();
        var builder = new NpgsqlConnectionStringBuilder(connection);
        if (builder.Host is not ("127.0.0.1" or "localhost" or "::1") ||
            builder.Database != "taskforge_broker_recovery_test")
            throw new InvalidOperationException("Use only the dedicated disposable loopback test database.");

        var options = new DbContextOptionsBuilder<ExecutionDbContext>().UseNpgsql(connection).Options;
        await using var db = new ExecutionDbContext(options);
        await db.Database.EnsureCreatedAsync();
        // Roll back fixture rows even if an assertion fails, so rerunning the
        // required gate against the same disposable database is independent.
        await using var fixture = await db.Database.BeginTransactionAsync();
        var code = new ExecutionJob { Status = "dispatched", AttemptCount = 1, Language = "python", Code = "print(2)" };
        var sql = new ExecutionJob { Status = "dispatched", AttemptCount = 2, Kind = ExecutionJobKinds.SqlPreview,
            Language = "sql", Code = "select 1", Target = new string('a', 64), PayloadVersion = 1, PayloadJson = "{}" };
        var running = new ExecutionJob { Status = "running", AttemptCount = 1, Language = "python", Code = "print(3)" };
        var complete = new ExecutionJob { Status = "Accepted", AttemptCount = 1, CompletedAt = DateTimeOffset.UtcNow,
            Language = "python", Code = "print(4)" };
        var queued = new ExecutionJob { Status = "queued", Language = "python", Code = "print(5)" };
        db.ExecutionJobs.AddRange(code, sql, running, complete, queued);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        Assert.Equal(2, await ComputePublisher.RecoverDispatchedAsync(db, CancellationToken.None));
        var rows = await db.ExecutionJobs.AsNoTracking().ToDictionaryAsync(x => x.Id);
        Assert.Equal("queued", rows[code.Id].Status);
        Assert.Equal(1, rows[code.Id].AttemptCount);
        Assert.Equal("queued", rows[sql.Id].Status);
        Assert.Equal(2, rows[sql.Id].AttemptCount);
        Assert.Equal("running", rows[running.Id].Status);
        Assert.Equal("Accepted", rows[complete.Id].Status);
        Assert.Equal("queued", rows[queued.Id].Status);

        var claimed = rows[code.Id];
        Assert.True(CodeExecutionLease.TryClaim(claimed, 1, 3, "worker-1", DateTimeOffset.UtcNow, 45));
        Assert.False(CodeExecutionLease.TryClaim(claimed, 1, 3, "worker-2", DateTimeOffset.UtcNow, 45));
        Assert.Equal(0, await ComputePublisher.RecoverDispatchedAsync(db, CancellationToken.None));
    }
}
