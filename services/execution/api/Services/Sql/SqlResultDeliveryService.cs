using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using TaskForge.Execution.Api.Data;
using TaskForge.Execution.Api.Services.Results;
using TaskForge.Sql;

namespace TaskForge.Execution.Api.Services.Sql;

// Notifications contain only persisted job IDs. Losing a notification on a
// crash or a full channel is harmless: the durable scan rediscovers the row.
internal sealed class SqlResultDeliverySignal
{
    private readonly ConcurrentDictionary<Guid, byte> pending = new();
    private readonly Channel<Guid> channel = Channel.CreateBounded<Guid>(new BoundedChannelOptions(1024)
    {
        FullMode = BoundedChannelFullMode.Wait,
        AllowSynchronousContinuations = false
    });

    internal bool Signal(Guid jobId)
    {
        if (jobId == Guid.Empty || !pending.TryAdd(jobId, 0)) return false;
        if (channel.Writer.TryWrite(jobId)) return true;
        pending.TryRemove(jobId, out _);
        return false;
    }

    internal IAsyncEnumerable<Guid> ReadAllAsync(CancellationToken ct) => channel.Reader.ReadAllAsync(ct);
    internal void Complete(Guid jobId) => pending.TryRemove(jobId, out _);
}

// Delivery has its own consumers, independent of lease recovery and garbage
// collection. Worker completion wakes these immediately after the DB commit.
internal sealed class SqlResultDeliveryService(IServiceScopeFactory scopes, IHttpClientFactory clients,
    IConfiguration cfg, SqlResultDeliverySignal signal, ExecutionDeliveryLease leases,
    ILogger<SqlResultDeliveryService> logger) : BackgroundService
{
    private readonly ExecutionResultRecoveryCursor recovery = new();

    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.WhenAll(
        ScanLoopAsync(stoppingToken), ProcessAsync(stoppingToken));

    internal Task ProcessAsync(CancellationToken stoppingToken) =>
        Parallel.ForEachAsync(signal.ReadAllAsync(stoppingToken),
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = stoppingToken },
            async (jobId, token) =>
            {
                try { await DeliverAsync(jobId, token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    logger.LogWarning("SQL result delivery deferred: job={JobId} errorType={ErrorType}", jobId, ex.GetType().Name);
                }
                finally { signal.Complete(jobId); }
            });

    private async Task ScanLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await RecoverAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogWarning("SQL result delivery recovery deferred: errorType={ErrorType}", ex.GetType().Name);
            }
            try { await Task.Delay(TimeSpan.FromSeconds(5), ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
        }
    }

    internal async Task RecoverAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ExecutionDbContext>();
        var ids = await recovery.TakeAsync(db, "sql-check", 64, ct);
        foreach (var id in ids) signal.Signal(id);
    }

    internal async Task DeliverAsync(Guid jobId, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(cfg.GetValue("Sql:DeliveryTimeoutSeconds", 10), 5, 15)));
        var token = deadline.Token;
        await using var lease = await leases.TryAcquireAsync(jobId, token);
        if (lease is null) return;

        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ExecutionDbContext>();
        // Read after acquiring the lease: a previous replica may already have
        // delivered a row that was present in the recovery scan's snapshot.
        var delivery = await (from job in db.ExecutionJobs.AsNoTracking()
            join result in db.ExecutionResults.AsNoTracking() on job.Id equals result.JobId
            where job.Id == jobId && job.Kind == "sql-check" && job.Status != "delivered" && job.CompletedAt != null
            select new { job.Id, job.SubmissionId, job.PayloadJson, job.CompletedAt,
                Verdict = result.Status, result.Passed, result.Score, result.ResultJson }).SingleOrDefaultAsync(token);
        if (delivery is null) return;

        var payload = JsonSerializer.Deserialize<SqlJobPayload>(delivery.PayloadJson!, SqlWire.Json)!;
        var body = new { jobId = delivery.Id, specVersionId = payload.SpecVersionId, engineProfileId = payload.Profile.Id,
            verdict = delivery.Verdict, passed = delivery.Passed, score = delivery.Score,
            result = delivery.ResultJson is null ? (JsonElement?)null : JsonDocument.Parse(delivery.ResultJson).RootElement.Clone() };
        var started = Stopwatch.GetTimestamp();
        logger.LogInformation("SQL result delivery started: job={JobId} completedAgeMs={CompletedAgeMs:F1}",
            delivery.Id, (DateTimeOffset.UtcNow - delivery.CompletedAt!.Value).TotalMilliseconds);
        var acknowledgement = await SqlHttp.Send<JsonElement>(clients, cfg, HttpMethod.Post,
            SqlHttp.Url(cfg, "SolutionsApi", "http://solutions-api:8080") + $"/api/internal/solutions/submissions/{delivery.SubmissionId:D}/sql-verdict", body, token);
        if (!IsAcknowledged(acknowledgement, delivery.SubmissionId!.Value))
            throw new HttpRequestException("Solutions did not acknowledge the committed SQL verdict.");
        await db.ExecutionJobs.Where(x => x.Id == delivery.Id && x.Status != "delivered" && x.CompletedAt == delivery.CompletedAt)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "delivered"), token);
        logger.LogInformation("SQL result delivery acknowledged: job={JobId} elapsedMs={ElapsedMs:F1}",
            delivery.Id, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
    }

    internal static bool IsAcknowledged(JsonElement response, Guid submissionId)
        => response.ValueKind == JsonValueKind.Object
            && response.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True
            && response.TryGetProperty("submissionId", out var id) && id.ValueKind == JsonValueKind.String
            && id.TryGetGuid(out var acknowledgedId) && acknowledgedId == submissionId
            && response.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String
            && status.GetString() is "Accepted" or "WrongAnswer" or "RuntimeError" or "TimeLimitExceeded"
                or "OutputLimitExceeded" or "JudgeUnavailable" or "removed";
}
