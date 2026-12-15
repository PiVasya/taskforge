using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using StackExchange.Redis;
using TaskForge.Solutions.Api.Services.Energy;
using TaskForge.Solutions.Api.Data;
using TaskForge.Solutions.Api.Domain;
using TaskForge.Solutions.Api.Services.Common;
using TaskForge.Solutions.Api.Services.Code;
using TaskForge.Solutions.Api.Services.Results;
using TaskForge.Solutions.Api.Services.Sql;
using TaskForge.Sql;
using TaskForge.Testing;
using Xunit;

namespace TaskForge.Solutions.Api.Tests;

[Trait("Category", "SubmissionLatency")]
public sealed class SqlSubmissionLatencyTests
{
    [Fact]
    public void ReusedContractMustMatchEveryPinnedIdentityAndExcludeReferenceSql()
    {
        var (sub, payload) = Attempt();
        SqlSubmissionService.ValidatePinnedPayload(sub, payload);
        payload.SpecVersionId = Guid.NewGuid();
        Assert.Throws<InvalidOperationException>(() => SqlSubmissionService.ValidatePinnedPayload(sub, payload));
        payload.SpecVersionId = sub.SqlSpecVersionId!.Value;
        payload.Profile = payload.Profile with { Id = Guid.NewGuid() };
        Assert.Throws<InvalidOperationException>(() => SqlSubmissionService.ValidatePinnedPayload(sub, payload));
        payload.Profile = payload.Profile with { Id = sub.SqlEngineProfileId!.Value, Fingerprint = new string('b', 64) };
        Assert.Throws<InvalidOperationException>(() => SqlSubmissionService.ValidatePinnedPayload(sub, payload));
        payload.Profile = payload.Profile with { Fingerprint = sub.ExecutionTarget! };
        payload.ReferenceSql = "SELECT 'private reference'";
        Assert.Throws<InvalidOperationException>(() => SqlSubmissionService.ValidatePinnedPayload(sub, payload));
        payload.ReferenceSql = null;
        payload.AssignmentId = Guid.NewGuid();
        Assert.Throws<InvalidOperationException>(() => SqlSubmissionService.ValidatePinnedPayload(sub, payload));
    }

    [PostgresFact]
    public async Task InlineDispatchUsesExistingContractWithoutFetchingTasksAgain()
    {
        await using var fixture = await Fixture.Create();
        var (sub, payload) = Attempt();
        await fixture.Insert(sub);
        var calls = new List<string>();
        var handler = new Handler(async (request, ct) =>
        {
            calls.Add(request.Method.Method + " " + request.RequestUri!.AbsolutePath);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/api/internal/execution/sql-jobs", request.RequestUri.AbsolutePath);
            var input = await request.Content!.ReadFromJsonAsync<SqlCreateJob>(SqlWire.Json, ct);
            Assert.Equal(sub.Id, input!.SubmissionId);
            Assert.Equal(sub.UserId, input.UserId);
            Assert.Equal("sql:check:" + sub.Id.ToString("N"), input.DeduplicationKey);
            Assert.Equal(sub.Code, input.Payload.Source);
            Assert.Equal(sub.SqlSpecVersionId, input.Payload.SpecVersionId);
            Assert.Null(input.Payload.ReferenceSql);
            return Receipt(sub, input.Payload);
        });
        await using var db = fixture.Db();
        var result = await SqlSubmissionService.Dispatch(db, sub, new Clients(handler), fixture.Config, default, payload);
        Assert.Single(calls);
        Assert.Equal("Queued", result.Status);
        Assert.Equal("Queued", (await fixture.Load(sub.Id)).Status);
        Assert.True(SqlSubmissionService.WasCharged(result.ResultJson));
    }

    [PostgresFact]
    public async Task RecoveryFetchesOnlyThePinnedVersionAndFastVerdictCannotBeDowngraded()
    {
        await using var fixture = await Fixture.Create();
        var (sub, payload) = Attempt();
        await fixture.Insert(sub);
        var calls = new List<HttpMethod>();
        var handler = new Handler(async (request, ct) =>
        {
            calls.Add(request.Method);
            if (request.Method == HttpMethod.Get)
            {
                Assert.Equal($"/api/internal/sql/specs/{sub.SqlSpecVersionId}/targets/{sub.SqlEngineProfileId}", request.RequestUri!.AbsolutePath);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(payload, options: SqlWire.Json) };
            }
            // A different Solutions replica commits the verdict before the
            // enqueue HTTP receipt reaches the admitting replica.
            await using var winner = fixture.Db();
            await winner.Submissions.Where(x => x.Id == sub.Id).ExecuteUpdateAsync(s => s
                .SetProperty(x => x.Status, "Accepted").SetProperty(x => x.Score, 100)
                .SetProperty(x => x.ResultJson, "{\"verdict\":\"Accepted\",\"pending\":false}"), ct);
            return Receipt(sub, payload);
        });
        await using var db = fixture.Db();
        var result = await SqlSubmissionService.Dispatch(db, sub, new Clients(handler), fixture.Config, default);
        Assert.Equal(new[] { HttpMethod.Get, HttpMethod.Post }, calls);
        Assert.Equal("Accepted", result.Status);
        Assert.Equal(100, result.Score);
        Assert.Equal("Accepted", (await fixture.Load(sub.Id)).Status);
    }

    [PostgresFact]
    public async Task MismatchedContractIsRejectedBeforeEnqueueAndLeavesDurableAttempt()
    {
        await using var fixture = await Fixture.Create();
        var (sub, payload) = Attempt();
        await fixture.Insert(sub);
        payload.SpecVersionId = Guid.NewGuid();
        var handler = new Handler((_, _) => throw new InvalidOperationException("Must not contact Execution"));
        await using var db = fixture.Db();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SqlSubmissionService.Dispatch(db, sub, new Clients(handler), fixture.Config, default, payload));
        Assert.Equal("Preparing", (await fixture.Load(sub.Id)).Status);
    }

    [PostgresFact]
    public async Task RedisDebitIsCompensatedAfterConfirmedSaveFailureAndSubmissionFeedCommitTogether()
    {
        await using var fixture = await Fixture.Create();
        using var redis = await ConnectionMultiplexer.ConnectAsync(RedisFactAttribute.ConnectionString());
        var redisDb = redis.GetDatabase();
        await using var energy = new NodeTopEnergy(redisDb);
        var cfg = fixture.Config;
        var (existing, _) = Attempt();
        var (next, _) = Attempt();
        next.UserId = existing.UserId;
        var user = existing.UserId!.Value;
        try
        {
            await fixture.Insert(existing);
            // A real duplicate PK causes SaveChanges to fail. The admission
            // implementation must roll back and refund the local debit only once.
            await using (var db = fixture.Db())
            {
                await using var tx = await db.Database.BeginTransactionAsync();
                var reserved = await energy.ReserveTaskAsync(user, existing.Id, "submission", 1, cfg, default);
                Assert.True(reserved.Result.consumed);
                Assert.Equal(9, reserved.Result.quota.remaining);
                db.Submissions.Add(existing);
                await Assert.ThrowsAsync<DbUpdateException>(() => NodeTopEnergy.CommitAdmissionAsync(
                    db, tx, energy, reserved.Receipt, cfg, NullLogger.Instance, default));
                Assert.Equal(10, (await energy.TaskStatusAsync(user, cfg, default)).remaining);
                Assert.False((await energy.CompleteTaskAsync(reserved.Receipt!, true, cfg, default)).Result.consumed);
            }
            await using (var observer = fixture.Db())
            {
                Assert.Equal(existing.Id, (await observer.Submissions.SingleAsync()).Id);
                Assert.Equal(existing.Id, (await observer.AdminSolutionFeedEvents.SingleAsync()).ItemId);
            }
            await using (var db = fixture.Db())
            {
                await using var tx = await db.Database.BeginTransactionAsync();
                var reserved = await energy.ReserveTaskAsync(user, next.Id, "submission", 1, cfg, default);
                Assert.True(reserved.Result.consumed);
                db.Submissions.Add(next);
                await NodeTopEnergy.CommitAdmissionAsync(db, tx, energy, reserved.Receipt, cfg, NullLogger.Instance, default);
            }
            await using var committed = fixture.Db();
            Assert.Equal(2, await committed.Submissions.CountAsync());
            Assert.Equal(2, await committed.AdminSolutionFeedEvents.CountAsync());
            Assert.True(await committed.Submissions.AnyAsync(x => x.Id == next.Id));
            Assert.True(await committed.AdminSolutionFeedEvents.AnyAsync(x => x.ItemId == next.Id));
            Assert.Equal(9, (await energy.TaskStatusAsync(user, cfg, default)).remaining);
        }
        finally
        {
            await redisDb.KeyDeleteAsync($"energy:tasks:{user:N}");
            foreach (var id in new[] { existing.Id, next.Id })
            {
                await redisDb.KeyDeleteAsync($"energy:tasks:receipt:{id:N}");
                await redisDb.SortedSetRemoveAsync("energy:tasks:pending-results", id.ToString("N"));
            }
        }
    }

    [PostgresFact]
    public async Task BoundedWaitReadsCommittedResultAndNeverWaitsForAnotherUsersAttempt()
    {
        await using var fixture = await Fixture.Create();
        foreach (var sql in new[] { true, false })
        {
        var (sub, _) = Attempt();
        if (!sql)
        {
            sub.SqlSpecVersionId = null;
            sub.SqlEngineProfileId = null;
            sub.ExecutionTarget = null;
            sub.Language = "python";
        }
        await fixture.Insert(sub);
        using var services = new ServiceCollection().BuildServiceProvider();
        using var notifications = new SubmissionCompletionSignal(services, fixture.Config, NullLogger<SubmissionCompletionSignal>.Instance);
        await using var reader = fixture.Db();
        Task<SolutionSubmission?> Read(Guid user, CancellationToken ct = default) => sql
            ? SqlSubmissionService.ReadResult(reader, sub.Id, user, 20_000, notifications, ct)
            : CodeSolutionService.ReadResultAsync(reader, sub.Id, user, 20_000, notifications, ct);
        var foreign = await Read(Guid.NewGuid())
            .WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(sub.UserId, foreign!.UserId);
        var wait = Read(sub.UserId!.Value);
        await using (var writer = fixture.Db())
        {
            await writer.Submissions.Where(x => x.Id == sub.Id).ExecuteUpdateAsync(s => s
                .SetProperty(x => x.Status, "Accepted").SetProperty(x => x.Score, 100));
        }
        notifications.Publish(sub.Id);
        Assert.Equal("Accepted", (await wait.WaitAsync(TimeSpan.FromSeconds(2)))!.Status);
        using var cancellation = new CancellationTokenSource();
        await using (var writer = fixture.Db())
            await writer.Submissions.Where(x => x.Id == sub.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "Preparing"));
        var abandoned = Read(sub.UserId.Value, cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
        }
    }

    private static (SolutionSubmission, SqlJobPayload) Attempt()
    {
        var sub = new SolutionSubmission
        {
            Id = Guid.NewGuid(), AssignmentId = Guid.NewGuid(), UserId = Guid.NewGuid(),
            SqlSpecVersionId = Guid.NewGuid(), SqlEngineProfileId = Guid.NewGuid(),
            ExecutionTarget = new string('a', 64), Language = "sql", Code = "SELECT * FROM movies;",
            ResultJson = "{\"verdict\":\"Preparing\",\"pending\":true,\"energyCharged\":true}"
        };
        return (sub, new SqlJobPayload
        {
            AssignmentId = sub.AssignmentId, SpecVersionId = sub.SqlSpecVersionId.Value,
            Profile = new SqlProfile(sub.SqlEngineProfileId.Value, "mysql", "MySQL", "mysql", "8.4.0",
                "sha256:" + new string('c', 64), "1.0.0", SqlWire.Object(), sub.ExecutionTarget)
        });
    }

    private static HttpResponseMessage Receipt(SolutionSubmission sub, SqlJobPayload payload) => new(HttpStatusCode.Accepted)
    {
        Content = JsonContent.Create(new SqlJobView(Guid.NewGuid(), sub.Id, sub.UserId, "sql-check", "queued", null, null, payload), options: SqlWire.Json)
    };

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
    }
    private sealed class Clients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
    private sealed class Fixture(string connection) : IAsyncDisposable
    {
        internal IConfiguration Config { get; } = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["InternalApi:Key"] = "test-internal-key", ["Quotas:Tasks:Capacity"] = "10", ["Quotas:Tasks:RefillSeconds"] = "86400" }).Build();
        internal SolutionsDbContext Db() => new(new DbContextOptionsBuilder<SolutionsDbContext>().UseNpgsql(connection).Options);
        internal static async Task<Fixture> Create()
        {
            var builder = new NpgsqlConnectionStringBuilder(PostgresFactAttribute.ConnectionString());
            if (builder.Host is not ("127.0.0.1" or "localhost" or "::1")
                || builder.Database is not ("taskforge_tests" or "taskforge_submission_latency_test"))
                throw new InvalidOperationException("Use only the dedicated disposable loopback test database.");
            builder.Database = "taskforge_submission_test_" + Guid.NewGuid().ToString("N");
            builder.Pooling = false;
            var fixture = new Fixture(builder.ConnectionString);
            await using var db = fixture.Db();
            await db.Database.EnsureCreatedAsync();
            return fixture;
        }
        internal async Task Insert(SolutionSubmission sub)
        {
            await using var db = Db();
            db.Submissions.Add(sub);
            await db.SaveChangesAsync();
        }
        internal async Task<SolutionSubmission> Load(Guid id)
        {
            await using var db = Db();
            return await db.Submissions.AsNoTracking().SingleAsync(x => x.Id == id);
        }
        public async ValueTask DisposeAsync()
        {
            await using var db = Db();
            await db.Database.EnsureDeletedAsync();
        }
    }
}
