using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TaskForge.Execution.Api.Data;
using TaskForge.Execution.Api.Domain;
using TaskForge.Execution.Api.Services.Compute;
using TaskForge.Execution.Api.Services.Legacy;
using TaskForge.Execution.Api.Services.Results;
using TaskForge.Testing;
using Xunit;

namespace TaskForge.Execution.Api.Tests;

public sealed class CodeResultDeliveryTests
{
    [PostgresFact]
    public async Task CompletionNotificationDeliversImmediatelyAndRetainsExecutionLeaseForReplays()
    {
        var sent = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new DeliveryHandler(async (request, ct) =>
        {
            Assert.EndsWith("/code-verdict/v2", request.RequestUri!.AbsolutePath);
            sent.TrySetResult(JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(ct)));
            return Ack(request);
        });
        await using var fixture = await Fixture.Create(handler);
        var job = await fixture.CompletedJob();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        // No recovery timer is started: delivery must follow the committed signal.
        var processor = fixture.Service.DeliverSignaledAsync(stop.Token);
        try
        {
            fixture.Signal.Signal(job.Id);
            var body = await sent.Task.WaitAsync(stop.Token);
            Assert.True(body.GetProperty("onlyIfPending").GetBoolean());
            Assert.Equal("Accepted", body.GetProperty("verdict").GetString());
            Assert.Equal(100, body.GetProperty("score").GetInt32());
            while ((await fixture.Job(job.Id)).Status != "delivered") await Task.Delay(10, stop.Token);
            var stored = await fixture.Job(job.Id);
            Assert.Equal(job.LeaseToken, stored.LeaseToken);
            Assert.Equal(job.ClaimedByWorkerId, stored.ClaimedByWorkerId);
            Assert.True(CodeExecutionLease.IsCompletionReplay(stored, job.AttemptCount, job.LeaseToken, job.ClaimedByWorkerId!));
            await fixture.Service.DeliverResultAsync(job.Id, stop.Token);
            Assert.Equal(1, handler.Calls);
        }
        finally { stop.Cancel(); await processor; }
    }

    [PostgresFact]
    public async Task OldReplica404IsRetainedAndRecoveredButConfirmedMissingSubmissionIsFinalized()
    {
        var versioned = false;
        using var handler = new DeliveryHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.NotFound);
            if (versioned) response.Headers.TryAddWithoutValidation("X-TaskForge-Code-Verdict-Protocol", "2");
            return Task.FromResult(response);
        });
        await using var fixture = await Fixture.Create(handler);
        var job = await fixture.CompletedJob();
        await fixture.Service.DeliverResultAsync(job.Id, CancellationToken.None);
        Assert.Equal("Accepted", (await fixture.Job(job.Id)).Status);
        await fixture.Service.SignalUndeliveredResultsAsync(CancellationToken.None);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var pending = fixture.Signal.ReadAllAsync(stop.Token).GetAsyncEnumerator();
        Assert.True(await pending.MoveNextAsync());
        Assert.Equal(job.Id, pending.Current);
        versioned = true;
        await fixture.Service.DeliverResultAsync(pending.Current, stop.Token);
        fixture.Signal.Complete(pending.Current);
        Assert.Equal("delivered", (await fixture.Job(job.Id)).Status);
        Assert.Equal(2, handler.Calls);
    }

    [PostgresFact]
    public async Task ConcurrentSendersPostOnceAndDoNotHoldARowLockDuringHttp()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new DeliveryHandler(async (request, ct) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return Ack(request);
        });
        await using var fixture = await Fixture.Create(handler);
        var job = await fixture.CompletedJob();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var first = fixture.Service.DeliverResultAsync(job.Id, stop.Token);
        try
        {
            await entered.Task.WaitAsync(stop.Token);
            await fixture.Service.DeliverResultAsync(job.Id, stop.Token);
            Assert.Equal(1, handler.Calls);
            await using var db = fixture.Db();
            await using var transaction = await db.Database.BeginTransactionAsync(stop.Token);
            Assert.NotNull(await db.ExecutionJobs.FromSqlInterpolated($"SELECT * FROM \"ExecutionJobs\" WHERE \"Id\"={job.Id} FOR UPDATE NOWAIT")
                .SingleAsync(stop.Token));
            await transaction.RollbackAsync(stop.Token);
        }
        finally { release.TrySetResult(); await first; }
        Assert.Equal("delivered", (await fixture.Job(job.Id)).Status);
    }

    private static HttpResponseMessage Ack(HttpRequestMessage request)
    {
        var id = Guid.Parse(request.RequestUri!.Segments[^3].Trim('/'));
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { ok = true, id, status = "Accepted" }))
        };
        response.Headers.TryAddWithoutValidation("X-TaskForge-Code-Verdict-Protocol", "2");
        return response;
    }

    private sealed class DeliveryHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler, IHttpClientFactory
    {
        private int calls;
        internal int Calls => Volatile.Read(ref calls);
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref calls);
            return send(request, ct);
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string connection;
        private readonly ServiceProvider services;
        internal CodeResultDeliverySignal Signal { get; } = new();
        internal LegacyExecutionQueueMaintenance Service { get; }
        private Fixture(string connection, DeliveryHandler handler)
        {
            this.connection = connection;
            services = new ServiceCollection().AddDbContext<ExecutionDbContext>(o => o.UseNpgsql(connection)).BuildServiceProvider();
            var cfg = new ConfigurationBuilder().Build();
            Service = new(services.GetRequiredService<IServiceScopeFactory>(), handler, cfg, new ComputeDispatchSignal(), Signal,
                new ExecutionDeliveryLease(cfg, NullLogger<ExecutionDeliveryLease>.Instance), NullLogger<LegacyExecutionQueueMaintenance>.Instance);
        }
        internal static async Task<Fixture> Create(DeliveryHandler handler)
        {
            var builder = new NpgsqlConnectionStringBuilder(PostgresFactAttribute.ConnectionString());
            if (builder.Host is not ("127.0.0.1" or "localhost" or "::1") || builder.Database is not ("taskforge_tests" or "taskforge_broker_recovery_test"))
                throw new InvalidOperationException("Use only the dedicated disposable loopback test database.");
            builder.Database = "taskforge_code_delivery_" + Guid.NewGuid().ToString("N");
            builder.Pooling = false;
            var fixture = new Fixture(builder.ConnectionString, handler);
            await using var db = fixture.Db();
            await db.Database.EnsureCreatedAsync();
            return fixture;
        }
        internal ExecutionDbContext Db() => new(new DbContextOptionsBuilder<ExecutionDbContext>().UseNpgsql(connection).Options);
        internal async Task<ExecutionJob> Job(Guid id)
        {
            await using var db = Db();
            return await db.ExecutionJobs.AsNoTracking().SingleAsync(x => x.Id == id);
        }
        internal async Task<ExecutionJob> CompletedJob()
        {
            var job = new ExecutionJob { Kind = ExecutionJobKinds.Legacy, SubmissionId = Guid.NewGuid(), AssignmentId = Guid.NewGuid(),
                UserId = Guid.NewGuid(), Status = "Accepted", AttemptCount = 1, ClaimedByWorkerId = "worker-test",
                LeaseToken = Guid.NewGuid(), LeaseExpiresAt = DateTimeOffset.UtcNow.AddSeconds(45), CompletedAt = DateTimeOffset.UtcNow };
            await using var db = Db();
            db.ExecutionJobs.Add(job);
            db.ExecutionResults.Add(new ExecutionResult { JobId = job.Id, Status = "Accepted", Passed = true, Score = 100,
                ResultJson = "{\"verdict\":\"Accepted\",\"score\":100,\"passedAllTests\":true}" });
            await db.SaveChangesAsync();
            return job;
        }
        public async ValueTask DisposeAsync()
        {
            Service.Dispose();
            await services.DisposeAsync();
            await using var db = Db();
            await db.Database.EnsureDeletedAsync();
        }
    }
}
