using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TaskForge.Shared.Import;
using TaskForge.Shared.Messaging;
using TaskForge.Tasks.Api.Data;
using TaskForge.Tasks.Api.Domain;
using TaskForge.Testing;
using Xunit;

namespace TaskForge.Tasks.Api.Tests;

public sealed class OperationDispatchFactAttribute : FactAttribute
{
    public OperationDispatchFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TASKFORGE_TEST_POSTGRES")) ||
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TASKFORGE_TEST_RABBIT_PORT")) ||
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TASKFORGE_TEST_RABBIT_PASSWORD")))
            Skip = "Requires disposable PostgreSQL/YSQL and RabbitMQ; run scripts/tests/stateful-api.sh.";
    }
}

public sealed class OperationDispatchTests
{
    private static TasksDbContext Db(string connection) => new(new DbContextOptionsBuilder<TasksDbContext>()
        .UseNpgsql(connection).Options);

    private static TaskGraphTransfer Job() => new()
    {
        Id = Guid.NewGuid(), CourseId = Guid.NewGuid(), UserId = Guid.NewGuid(),
        Lane = "metadata", RequestHash = new string('a', 64)
    };

    private static IConfiguration BrokerConfig(bool available = true) => new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?>
        {
            ["RabbitMq:Host"] = "127.0.0.1",
            ["RabbitMq:Port"] = available ? Environment.GetEnvironmentVariable("TASKFORGE_TEST_RABBIT_PORT") : "1",
            ["RabbitMq:UserName"] = "taskforge",
            ["RabbitMq:Password"] = available ? Environment.GetEnvironmentVariable("TASKFORGE_TEST_RABBIT_PASSWORD") : Guid.NewGuid().ToString("N"),
            ["RabbitMq:VirtualHost"] = available ? "/" : Guid.NewGuid().ToString("N")
        }).Build();

    private static async Task<string> ScopedConnection(TasksDbContext db)
    {
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT current_schema()";
        return new NpgsqlConnectionStringBuilder(PostgresFactAttribute.ConnectionString())
        { SearchPath = (string)(await command.ExecuteScalarAsync())! }.ConnectionString;
    }

    [PostgresFact]
    [Trait("Category", "Ysql")]
    [Trait("Category", "OperationDispatch")]
    public async Task TransactionAdmissionLockFencesExistingWorkerSessionLockUntilCommitOrRollback()
    {
        var name = "task-graph-transfer:" + Guid.NewGuid().ToString("D");
        await using var producer = Db(PostgresFactAttribute.ConnectionString());
        await using var worker = Db(PostgresFactAttribute.ConnectionString());
        foreach (var commit in new[] { true, false })
        {
            await using (var tx = await producer.Database.BeginTransactionAsync())
            {
                Assert.True(await OperationDispatch.TryAcquireAdmissionLockAsync(producer, tx, name, default));
                Assert.Null(await PostgresImportLock.TryAcquireAsync(worker, name, default));
                if (commit) await tx.CommitAsync(); else await tx.RollbackAsync();
            }
            await using var guard = await PostgresImportLock.TryAcquireAsync(worker, name, default);
            Assert.NotNull(guard);
        }
    }

    [PostgresFact]
    [Trait("Category", "OperationDispatch")]
    public async Task UnavailableBrokerRollsBackNewOperation()
    {
        await using var setup = Db(PostgresFactAttribute.ConnectionString());
        await using var schema = await DisposablePostgresSchema.CreateAsync(setup);
        var connection = await ScopedConnection(setup);
        var job = Job();
        var dispatch = new OperationDispatch(BrokerConfig(false), NullLogger<OperationDispatch>.Instance);
        await using (var producer = Db(connection))
        {
            producer.TaskGraphTransfers.Add(job);
            Assert.Equal(OperationCommitResult.Unavailable, await dispatch.CommitAsync(producer,
                "taskforge.operations.test." + Guid.NewGuid().ToString("N"), $"task-graph-transfer:{job.Id:D}", job.Id, default));
        }
        await using var reader = Db(connection);
        Assert.False(await reader.TaskGraphTransfers.AnyAsync(x => x.Id == job.Id));
    }

    [OperationDispatchFact]
    [Trait("Category", "OperationDispatch")]
    public async Task IdleSubscriptionDoesNotScanAndConfirmedOperationIsRetriedAndProcessed()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = budget.Token;
        await using var setup = Db(PostgresFactAttribute.ConnectionString());
        await using var schema = await DisposablePostgresSchema.CreateAsync(setup, ct);
        var connection = await ScopedConnection(setup);
        var queue = "taskforge.operations.test." + Guid.NewGuid().ToString("N");
        var logger = new SubscriptionLogger();
        var dispatch = new OperationDispatch(BrokerConfig(), logger);
        var job = Job();
        var recovered = 0;
        var deliveries = 0;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<Guid[]> Recover(CancellationToken token)
        {
            Interlocked.Increment(ref recovered);
            await using var db = Db(connection);
            return await db.TaskGraphTransfers.Where(x => x.State == "queued").Select(x => x.Id).ToArrayAsync(token);
        }
        async Task<bool> Process(Guid id, CancellationToken token)
        {
            await using var db = Db(connection);
            await using var guard = await PostgresImportLock.TryAcquireAsync(db, $"task-graph-transfer:{id:D}", token);
            if (guard is null) return false;
            var row = await db.TaskGraphTransfers.SingleOrDefaultAsync(x => x.Id == id, token);
            if (row is null || row.State != "queued") return true;
            // Fail the first actual delivery, then require a redelivery without a DB scan.
            if (Interlocked.Increment(ref deliveries) == 1) return false;
            row.State = "succeeded";
            await db.SaveChangesAsync(token);
            done.TrySetResult();
            return true;
        }
        var listener = dispatch.ConsumeAsync(queue, Recover, Process, ct);
        try
        {
            await logger.Subscribed.Task.WaitAsync(ct);
            await Task.Delay(TimeSpan.FromSeconds(4), ct);
            Assert.Equal(1, Volatile.Read(ref recovered));
            Assert.Equal(0, Volatile.Read(ref deliveries));
            await using (var producer = Db(connection))
            {
                producer.TaskGraphTransfers.Add(job);
                Assert.Equal(OperationCommitResult.Committed, await dispatch.CommitAsync(producer, queue,
                    $"task-graph-transfer:{job.Id:D}", job.Id, ct));
            }
            await done.Task.WaitAsync(ct);
            await using var reader = Db(connection);
            Assert.Equal("succeeded", await reader.TaskGraphTransfers.Where(x => x.Id == job.Id).Select(x => x.State).SingleAsync(ct));
            Assert.Equal(2, Volatile.Read(ref deliveries));
            Assert.Equal(1, Volatile.Read(ref recovered));
        }
        finally
        {
            await budget.CancelAsync();
            await listener.WaitAsync(TimeSpan.FromSeconds(15));
        }
    }

    private sealed class SubscriptionLogger : ILogger<OperationDispatch>
    {
        public TaskCompletionSource Subscribed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception).StartsWith("OPERATION_DISPATCH_SUBSCRIBED ", StringComparison.Ordinal))
                Subscribed.TrySetResult();
        }
    }
}
