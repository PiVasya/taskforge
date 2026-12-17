using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TaskForge.Execution.Api.Data;
using TaskForge.Execution.Api.Domain;
using TaskForge.Execution.Api.Services.Results;
using TaskForge.Execution.Api.Services.Sql;
using TaskForge.Sql;
using TaskForge.Testing;
using Xunit;

namespace TaskForge.Execution.Api.Tests;

[Trait("Category", "BrokerRecovery")]
public sealed class SqlResultDeliveryTests
{
    [PostgresFact]
    public async Task CommittedResultNotificationDeliversWithoutRunningRecoveryAndPreservesBindings()
    {
        var received = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DeliveryHandler(async (request, ct) =>
        {
            Assert.Equal("test-internal-key", Assert.Single(request.Headers.GetValues("X-Internal-Key")));
            received.TrySetResult(JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(ct)));
            return Ack(request);
        });
        await using var fixture = await Fixture.Create(handler);
        var job = await fixture.CompletedJob();
        using var stop = new CancellationTokenSource();
        // Run the production notification consumer without its recovery loop:
        // only the committed completion notification can cause this delivery.
        var processor = fixture.Service.ProcessAsync(stop.Token);
        try
        {
            Assert.True(fixture.Signal.Signal(job.Id));
            var body = await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(job.Id, body.GetProperty("jobId").GetGuid());
            var payload = JsonSerializer.Deserialize<SqlJobPayload>(job.PayloadJson!, SqlWire.Json)!;
            Assert.Equal(payload.SpecVersionId, body.GetProperty("specVersionId").GetGuid());
            Assert.Equal(payload.Profile.Id, body.GetProperty("engineProfileId").GetGuid());
            Assert.Equal("Accepted", body.GetProperty("verdict").GetString());
            Assert.False(body.TryGetProperty("source", out _));
            Assert.False(body.TryGetProperty("expected", out _));
            await fixture.WaitDelivered(job.Id);
            await fixture.Service.DeliverAsync(job.Id, CancellationToken.None);
            Assert.Equal(1, handler.Calls);
            var stored = await fixture.Job(job.Id);
            Assert.Equal(job.LeaseToken, stored.LeaseToken);
            Assert.Equal(job.ClaimedByWorkerId, stored.ClaimedByWorkerId);
            Assert.Equal(job.AttemptCount, stored.AttemptCount);
        }
        finally
        {
            stop.Cancel();
            try { await processor; } catch (OperationCanceledException) { }
        }
    }

    [PostgresFact]
    public async Task FailedHttpDeliveryRetainsDurableResultAndRecoveryCanRetryAfterLostNotification()
    {
        var succeed = false;
        var handler = new DeliveryHandler((request, _) => Task.FromResult(succeed ? Ack(request) : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        await using var fixture = await Fixture.Create(handler);
        var job = await fixture.CompletedJob();
        await Assert.ThrowsAsync<HttpRequestException>(() => fixture.Service.DeliverAsync(job.Id, CancellationToken.None));
        Assert.Equal("Accepted", (await fixture.Job(job.Id)).Status);
        Assert.Equal(1, handler.Calls);

        // A new signal/service models process restart: there is no memory of
        // completion, but its committed row is still a recoverable outbox item.
        var recoveredSignal = new SqlResultDeliverySignal();
        var restarted = fixture.NewService(recoveredSignal);
        await restarted.RecoverAsync(CancellationToken.None);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var pending = recoveredSignal.ReadAllAsync(stop.Token).GetAsyncEnumerator();
        Assert.True(await pending.MoveNextAsync());
        Assert.Equal(job.Id, pending.Current);
        succeed = true;
        await restarted.DeliverAsync(pending.Current, stop.Token);
        recoveredSignal.Complete(pending.Current);
        Assert.Equal("delivered", (await fixture.Job(job.Id)).Status);
        Assert.Equal(2, handler.Calls);
        await restarted.DeliverAsync(job.Id, stop.Token);
        Assert.Equal(2, handler.Calls);
    }

    [PostgresFact]
    public async Task DeliveryLeasePreventsConcurrentPostAndDoesNotHoldDatabaseTransactionAcrossHttp()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DeliveryHandler(async (request, ct) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(ct);
            return Ack(request);
        });
        await using var fixture = await Fixture.Create(handler);
        var job = await fixture.CompletedJob();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var first = fixture.Service.DeliverAsync(job.Id, stop.Token);
        try
        {
            await started.Task.WaitAsync(stop.Token);
            // Same persisted row can be locked while HTTP is waiting. The
            // sender holds only its coordination lease, not a PostgreSQL transaction.
            await using var db = fixture.Db();
            await using var tx = await db.Database.BeginTransactionAsync(stop.Token);
            await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '500ms'", stop.Token);
            var unlocked = await db.ExecutionJobs.FromSqlInterpolated($"SELECT * FROM \"ExecutionJobs\" WHERE \"Id\"={job.Id} FOR UPDATE NOWAIT")
                .SingleAsync(stop.Token);
            Assert.Equal(job.Id, unlocked.Id);
            await tx.RollbackAsync(stop.Token);
            await fixture.NewService(new SqlResultDeliverySignal()).DeliverAsync(job.Id, stop.Token);
            Assert.Equal(1, handler.Calls);
            release.TrySetResult();
            await first;
            Assert.Equal("delivered", (await fixture.Job(job.Id)).Status);
        }
        finally
        {
            release.TrySetResult();
            await first;
        }
    }

    [PostgresFact]
    public async Task CancelledDeliveryKeepsOriginalVerdictForRetry()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var block = true;
        var handler = new DeliveryHandler(async (request, ct) =>
        {
            if (block)
            {
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            return Ack(request);
        });
        await using var fixture = await Fixture.Create(handler);
        var job = await fixture.CompletedJob();
        using var cancel = new CancellationTokenSource();
        var delivery = fixture.Service.DeliverAsync(job.Id, cancel.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => delivery);
        Assert.Equal("Accepted", (await fixture.Job(job.Id)).Status);
        block = false;
        await fixture.Service.DeliverAsync(job.Id, CancellationToken.None);
        Assert.Equal("delivered", (await fixture.Job(job.Id)).Status);
        Assert.Equal(2, handler.Calls);
    }

    [PostgresFact]
    public async Task InvalidSuccessResponseDoesNotRetireDurableResult()
    {
        var handler = new DeliveryHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent("{\"ok\":true}") }));
        await using var fixture = await Fixture.Create(handler);
        var job = await fixture.CompletedJob();
        await Assert.ThrowsAsync<HttpRequestException>(() => fixture.Service.DeliverAsync(job.Id, CancellationToken.None));
        Assert.Equal("Accepted", (await fixture.Job(job.Id)).Status);
    }

    [PostgresFact]
    public async Task ExplicitRemovedSubmissionAcknowledgementRetiresOrphanedResult()
    {
        var handler = new DeliveryHandler((request, _) => Task.FromResult(Ack(request, "removed")));
        await using var fixture = await Fixture.Create(handler);
        var job = await fixture.CompletedJob();
        await fixture.Service.DeliverAsync(job.Id, CancellationToken.None);
        Assert.Equal("delivered", (await fixture.Job(job.Id)).Status);
    }

    [PostgresFact]
    public async Task RecoverySweepsPastFailedFirstBatchEvenWhenCompletionTimesMatch()
    {
        var handler = new DeliveryHandler((_, _) => throw new InvalidOperationException("No HTTP expected during recovery scan."));
        await using var fixture = await Fixture.Create(handler);
        var completedAt = DateTimeOffset.UtcNow;
        var expected = new HashSet<Guid>();
        for (var i = 0; i < 65; i++) expected.Add((await fixture.CompletedJob(completedAt)).Id);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var reader = fixture.Signal.ReadAllAsync(stop.Token).GetAsyncEnumerator();
        await fixture.Service.RecoverAsync(stop.Token);
        var observed = new HashSet<Guid>();
        for (var i = 0; i < 64; i++)
        {
            Assert.True(await reader.MoveNextAsync());
            Assert.True(observed.Add(reader.Current));
            fixture.Signal.Complete(reader.Current);
        }
        // None of the first batch was delivered. A repeat scan must still reach
        // the next row rather than enqueueing only the same poisoned prefix.
        await fixture.Service.RecoverAsync(stop.Token);
        Assert.True(await reader.MoveNextAsync());
        Assert.True(observed.Add(reader.Current));
        fixture.Signal.Complete(reader.Current);
        Assert.Equal(expected.Order(), observed.Order());
    }

    private static HttpResponseMessage Ack(HttpRequestMessage request, string status = "Accepted")
    {
        var submissionId = Guid.Parse(request.RequestUri!.Segments[^2].TrimEnd('/'));
        return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { ok = true, submissionId, status })) };
    }

    private sealed class DeliveryHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        private int calls;
        internal int Calls => Volatile.Read(ref calls);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls);
            return send(request, cancellationToken);
        }
    }

    private sealed class Clients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string connection;
        private readonly ServiceProvider services;
        private readonly IConfiguration cfg;
        private readonly IHttpClientFactory clients;
        private readonly ExecutionDeliveryLease leases;
        internal readonly SqlResultDeliverySignal Signal = new();
        internal SqlResultDeliveryService Service { get; }

        private Fixture(string connection, DeliveryHandler handler)
        {
            this.connection = connection;
            cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                { ["InternalApi:Key"] = "test-internal-key", ["Services:SolutionsApi"] = "http://solutions.invalid" }).Build();
            clients = new Clients(handler);
            leases = new ExecutionDeliveryLease(cfg, NullLogger<ExecutionDeliveryLease>.Instance);
            services = new ServiceCollection().AddDbContext<ExecutionDbContext>(options => options.UseNpgsql(connection)).BuildServiceProvider();
            Service = NewService(Signal);
        }

        internal static async Task<Fixture> Create(DeliveryHandler handler)
        {
            var builder = new NpgsqlConnectionStringBuilder(PostgresFactAttribute.ConnectionString());
            if (builder.Host is not ("127.0.0.1" or "localhost" or "::1")
                || builder.Database is not ("taskforge_tests" or "taskforge_broker_recovery_test"))
                throw new InvalidOperationException("Use only the dedicated disposable loopback test database.");
            builder.Database = "taskforge_delivery_test_" + Guid.NewGuid().ToString("N");
            builder.Pooling = false;
            var fixture = new Fixture(builder.ConnectionString, handler);
            await using var db = fixture.Db();
            await db.Database.EnsureCreatedAsync();
            return fixture;
        }

        internal ExecutionDbContext Db() => new(new DbContextOptionsBuilder<ExecutionDbContext>().UseNpgsql(connection).Options);
        internal SqlResultDeliveryService NewService(SqlResultDeliverySignal signal) => new(
            services.GetRequiredService<IServiceScopeFactory>(), clients, cfg, signal, leases, NullLogger<SqlResultDeliveryService>.Instance);
        internal async Task<ExecutionJob> Job(Guid id)
        {
            await using var db = Db();
            return await db.ExecutionJobs.AsNoTracking().SingleAsync(x => x.Id == id);
        }
        internal async Task<ExecutionJob> CompletedJob(DateTimeOffset? completedAt = null)
        {
            var profile = new SqlProfile(Guid.NewGuid(), "mysql", "MySQL", "mysql", "8.4.0", "sha256:test",
                "1.0.0", JsonSerializer.SerializeToElement(new { }), new string('a', 64));
            var payload = new SqlJobPayload { SpecVersionId = Guid.NewGuid(), Profile = profile, Source = "private-student-source" };
            var job = new ExecutionJob { Kind = "sql-check", SubmissionId = Guid.NewGuid(), AssignmentId = Guid.NewGuid(),
                UserId = Guid.NewGuid(), Target = profile.Fingerprint, PayloadVersion = 1, PayloadJson = SqlWire.Serialize(payload),
                Status = "Accepted", CompletedAt = completedAt ?? DateTimeOffset.UtcNow, AttemptCount = 1,
                ClaimedByWorkerId = "worker-test", LeaseToken = Guid.NewGuid(), LeaseExpiresAt = DateTimeOffset.UtcNow.AddSeconds(30) };
            await using var db = Db();
            db.ExecutionJobs.Add(job);
            db.ExecutionResults.Add(new ExecutionResult { JobId = job.Id, Status = "Accepted", Passed = true, Score = 100,
                ResultJson = "{\"verdict\":\"Accepted\"}" });
            await db.SaveChangesAsync();
            return job;
        }
        internal async Task WaitDelivered(Guid id)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while ((await Job(id)).Status != "delivered") await Task.Delay(10, timeout.Token);
        }
        public async ValueTask DisposeAsync()
        {
            await services.DisposeAsync();
            await using var db = Db();
            await db.Database.EnsureDeletedAsync();
        }
    }
}


public sealed class SqlDeliveryAcknowledgementTests
{
    [Theory]
    [InlineData("Accepted")]
    [InlineData("WrongAnswer")]
    [InlineData("RuntimeError")]
    [InlineData("TimeLimitExceeded")]
    [InlineData("OutputLimitExceeded")]
    [InlineData("JudgeUnavailable")]
    [InlineData("removed")]
    public void OnlyExactSubmissionAndTerminalDecisionCanAcknowledge(string status)
    {
        var id = Guid.NewGuid();
        var acknowledgement = JsonSerializer.SerializeToElement(new { ok = true, submissionId = id, status });
        Assert.True(SqlResultDeliveryService.IsAcknowledged(acknowledgement, id));
        Assert.False(SqlResultDeliveryService.IsAcknowledged(acknowledgement, Guid.NewGuid()));
    }

    [Theory]
    [InlineData("Queued")]
    [InlineData("Preparing")]
    [InlineData("Validated")]
    [InlineData("Previewed")]
    [InlineData("delivered")]
    [InlineData("unknown")]
    public void NonFinalOrWrongProtocolResponseCannotAcknowledge(string status)
    {
        var id = Guid.NewGuid();
        Assert.False(SqlResultDeliveryService.IsAcknowledged(
            JsonSerializer.SerializeToElement(new { ok = true, submissionId = id, status }), id));
        Assert.False(SqlResultDeliveryService.IsAcknowledged(
            JsonSerializer.SerializeToElement(new { ok = false, submissionId = id, status = "Accepted" }), id));
        Assert.False(SqlResultDeliveryService.IsAcknowledged(
            JsonSerializer.SerializeToElement(new { ok = true, submissionId = 123, status = "Accepted" }), id));
        Assert.False(SqlResultDeliveryService.IsAcknowledged(default, id));
    }
}
