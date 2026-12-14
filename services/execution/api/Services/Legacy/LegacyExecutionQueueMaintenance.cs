using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TaskForge.Execution.Api.Data;
using TaskForge.Execution.Api.Domain;
using TaskForge.Execution.Api.Services.Compute;
using TaskForge.Execution.Api.Services.Results;

namespace TaskForge.Execution.Api.Services.Legacy;

// Recovers legacy code jobs after worker failure and redelivers completed verdicts.
// A submission is considered delivered only after solutions-api acknowledges it.
internal sealed class LegacyExecutionQueueMaintenance(
    IServiceScopeFactory scopes,
    IHttpClientFactory httpClients,
    IConfiguration cfg,
    ComputeDispatchSignal dispatch,
    CodeResultDeliverySignal resultDelivery,
    ExecutionDeliveryLease deliveryLease,
    ILogger<LegacyExecutionQueueMaintenance> logger) : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly ExecutionResultRecoveryCursor recovery = new();
    private DateTimeOffset _nextSnapshot = DateTimeOffset.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("[TFQUEUE] WATCHDOG_START api={ApiInstance} maxAttempts={MaxAttempts} leaseSeconds={LeaseSeconds} legacyRunningTimeoutMinutes={RunningTimeoutMinutes} queuedTimeoutMinutes={QueuedTimeoutMinutes} deliveryTimeoutSeconds={DeliveryTimeoutSeconds} snapshotIntervalSeconds={SnapshotIntervalSeconds}",
            CodeQueueTrace.ApiInstance, Math.Clamp(cfg.GetValue("ExecutionQueue:MaxAttempts", 3), 1, 10),
            CodeExecutionLease.DurationSeconds(cfg),
            Math.Clamp(cfg.GetValue("ExecutionQueue:RunningTimeoutMinutes", 5), 1, 60),
            Math.Clamp(cfg.GetValue("ExecutionQueue:QueuedTimeoutMinutes", 30), 5, 1440),
            Math.Clamp(cfg.GetValue("ExecutionQueue:DeliveryTimeoutSeconds", 10), 2, 30),
            Math.Clamp(cfg.GetValue("ExecutionQueue:DiagnosticsIntervalSeconds", 60), 15, 300));
        // Slow Solutions delivery must not stretch the lease recovery interval
        // by a whole batch of HTTP timeouts.
        await Task.WhenAll(RecoverLoopAsync(stoppingToken), DeliverLoopAsync(stoppingToken), DeliverSignaledAsync(stoppingToken));
    }

    private async Task RecoverLoopAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ExpireJobsAsync(stoppingToken);
                if (DateTimeOffset.UtcNow >= _nextSnapshot)
                {
                    _nextSnapshot = DateTimeOffset.UtcNow.AddSeconds(Math.Clamp(cfg.GetValue("ExecutionQueue:DiagnosticsIntervalSeconds", 60), 15, 300));
                    await SnapshotAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogWarning("Legacy execution queue recovery failed; will retry: {ErrorType}", ex.GetType().Name);
            }

            try { await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task DeliverLoopAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await SignalUndeliveredResultsAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogWarning("Legacy result delivery failed; will retry: {ErrorType}", ex.GetType().Name);
            }
            try { await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    private async Task ExpireJobsAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ExecutionDbContext>();
        var now = await CodeExecutionLease.DatabaseNow(db, ct);
        var maxAttempts = Math.Clamp(cfg.GetValue("ExecutionQueue:MaxAttempts", 3), 1, 10);
        var runningTimeout = TimeSpan.FromMinutes(Math.Clamp(cfg.GetValue("ExecutionQueue:RunningTimeoutMinutes", 5), 1, 60));
        var queuedTimeout = TimeSpan.FromMinutes(Math.Clamp(cfg.GetValue("ExecutionQueue:QueuedTimeoutMinutes", 30), 5, 1440));
        var runningBefore = now - runningTimeout;
        var queuedBefore = now - queuedTimeout;

        var candidates = await db.ExecutionJobs.AsNoTracking()
            .Where(x => x.Kind == ExecutionJobKinds.Legacy && x.CompletedAt == null &&
                ((x.Status == "running" &&
                    ((x.LeaseExpiresAt != null && x.LeaseExpiresAt <= now) ||
                     (x.LeaseExpiresAt == null && ((x.StartedAt != null && x.StartedAt <= runningBefore) ||
                      (x.StartedAt == null && x.CreatedAt <= runningBefore))))) ||
                 ((x.Status == "queued" || x.Status == "dispatched") && (x.AttemptCount >= maxAttempts || x.CreatedAt < queuedBefore))))
            .OrderBy(x => x.CreatedAt)
            .Select(x => x.Id)
            .Take(64)
            .ToArrayAsync(ct);

        foreach (var id in candidates)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            // Avoid blocking verdict completion while the watchdog is inspecting a row.
            var job = await db.ExecutionJobs
                .FromSqlInterpolated($"SELECT * FROM \"ExecutionJobs\" WHERE \"Id\" = {id} FOR UPDATE SKIP LOCKED")
                .SingleOrDefaultAsync(ct);
            if (job is null) { await transaction.RollbackAsync(ct); continue; }

            var decisionTime = await CodeExecutionLease.DatabaseNow(db, ct);
            var action = LegacyQueuePolicy.Expiration(job, decisionTime, maxAttempts, runningTimeout, queuedTimeout);
            var originalStatus = job.Status;
            var originalStart = job.StartedAt;
            if (action != LegacyExpirationAction.None)
                logger.LogWarning("[TFQUEUE] WATCHDOG_DECISION api={ApiInstance} job={JobId} submission={SubmissionId} language={Language} action={Action} previousStatus={PreviousStatus} attempt={Attempt} maxAttempts={MaxAttempts} createdAt={CreatedAt:O} heartbeatAt={HeartbeatAt:O} ageSeconds={AgeSeconds} heartbeatAgeSeconds={HeartbeatAgeSeconds}",
                    CodeQueueTrace.ApiInstance, job.Id, job.SubmissionId, job.Language, action, originalStatus,
                    job.AttemptCount, maxAttempts, job.CreatedAt, originalStart,
                    CodeQueueTrace.AgeSeconds(DateTimeOffset.UtcNow, job.CreatedAt),
                    CodeQueueTrace.AgeSeconds(DateTimeOffset.UtcNow, originalStart ?? job.CreatedAt));
            if (action == LegacyExpirationAction.Requeue)
            {
                job.Status = "queued";
                job.StartedAt = null;
                CodeExecutionLease.Clear(job);
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                dispatch.Signal();
                logger.LogWarning("[TFQUEUE] WATCHDOG_REQUEUED api={ApiInstance} job={JobId} submission={SubmissionId} previousAttempt={Attempt} maxAttempts={MaxAttempts} previousHeartbeatAt={PreviousHeartbeatAt:O}",
                    CodeQueueTrace.ApiInstance, job.Id, job.SubmissionId, job.AttemptCount, maxAttempts, originalStart);
            }
            else if (action == LegacyExpirationAction.Fail)
            {
                // An already persisted worker result takes precedence over a timeout.
                var existing = await db.ExecutionResults.FirstOrDefaultAsync(x => x.JobId == id, ct);
                if (existing is not null)
                {
                    job.Status = existing.Status;
                }
                else
                {
                    job.Status = "JudgeUnavailable";
                    db.ExecutionResults.Add(new ExecutionResult
                    {
                        JobId = job.Id,
                        Status = job.Status,
                        Score = 0,
                        Passed = false,
                        ResultJson = JsonSerializer.Serialize(new
                        {
                            verdict = "JudgeUnavailable",
                            code = job.StartedAt.HasValue ? "EXECUTION_ATTEMPTS_EXHAUSTED" : "EXECUTION_QUEUE_TIMEOUT",
                            message = "Проверка не завершилась. Повторите отправку решения, когда сервис проверки будет доступен."
                        }, JsonOptions)
                    });
                }
                job.CompletedAt = decisionTime;
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                resultDelivery.Signal(job.Id);
                logger.LogWarning("[TFQUEUE] WATCHDOG_EXPIRED api={ApiInstance} job={JobId} submission={SubmissionId} status={Status} attempts={Attempt} cause={Cause} recoveredPersistedResult={RecoveredPersistedResult}",
                    CodeQueueTrace.ApiInstance, job.Id, job.SubmissionId, job.Status, job.AttemptCount,
                    ComputeDispatch.Pending(originalStatus) ? "queued_timeout_or_attempt_budget" : "running_timeout_or_attempt_budget", existing is not null);
            }
            else
            {
                logger.LogDebug("[TFQUEUE] WATCHDOG_SKIPPED api={ApiInstance} job={JobId} status={Status} attempt={Attempt}",
                    CodeQueueTrace.ApiInstance, job.Id, job.Status, job.AttemptCount);
                await transaction.RollbackAsync(ct);
            }
            db.ChangeTracker.Clear();
        }
    }

    internal async Task SignalUndeliveredResultsAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ExecutionDbContext>();
        var ids = await recovery.TakeAsync(db, ExecutionJobKinds.Legacy, 64, ct);
        foreach (var id in ids) resultDelivery.Signal(id);
    }

    internal async Task DeliverSignaledAsync(CancellationToken ct)
    {
        try
        {
            await Parallel.ForEachAsync(resultDelivery.ReadAllAsync(ct),
                new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, async (jobId, token) =>
            {
                try { await DeliverResultAsync(jobId, token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    logger.LogWarning("[TFQUEUE] DELIVERY_EXCEPTION api={ApiInstance} job={JobId} errorType={ErrorType}",
                        CodeQueueTrace.ApiInstance, jobId, ex.GetType().Name);
                }
                finally { resultDelivery.Complete(jobId); }
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    internal async Task DeliverResultAsync(Guid jobId, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(cfg.GetValue("ExecutionQueue:DeliveryTimeoutSeconds", 10), 2, 30)));
        ct = deadline.Token;
        // Claim before reading the result, so a delayed snapshot cannot repeat a
        // delivery already acknowledged by another API replica. No DB transaction
        // or row lock is held while the Solutions request runs.
        await using var claim = await deliveryLease.TryAcquireAsync(jobId, ct);
        if (claim is null) return;
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ExecutionDbContext>();
        var delivery = await (
            from job in db.ExecutionJobs.AsNoTracking()
            join result in db.ExecutionResults.AsNoTracking() on job.Id equals result.JobId
            where job.Id == jobId && job.Kind == ExecutionJobKinds.Legacy && job.Status != "delivered" && job.CompletedAt != null
            select new { job.Id, job.SubmissionId, JobStatus = job.Status, job.CompletedAt,
                result.Score, result.Passed, result.ResultJson, Verdict = result.Status }).SingleOrDefaultAsync(ct);
        if (delivery is null) return;

        // A missing submission can be acknowledged by the versioned handler,
        // but an old replica's unknown-route 404 must remain durable for retry.
        var succeeded = delivery.SubmissionId is null;
        if (!succeeded)
        {
            var url = (cfg["Services:SolutionsApi"] ?? cfg["ServiceUrls:SolutionsApi"] ?? "http://solutions-api:8080").TrimEnd('/');
            using var request = new HttpRequestMessage(HttpMethod.Post,
                $"{url}/api/internal/solutions/submissions/{delivery.SubmissionId:D}/code-verdict/v2")
            {
                Content = JsonContent.Create(new
                {
                    verdict = delivery.Verdict,
                    score = delivery.Score,
                    message = "Результат проверки получен из execution-api.",
                    result = SolutionResult(delivery.Verdict, delivery.Score, delivery.Passed, delivery.ResultJson),
                    onlyIfPending = true
                }, options: JsonOptions)
            };
            request.Headers.TryAddWithoutValidation(CodeQueueTrace.JobHeader, delivery.Id.ToString("D"));
            request.Headers.TryAddWithoutValidation(CodeQueueTrace.WorkerHeader, $"reconciliation/{CodeQueueTrace.ApiInstance}");
            AddInternalKey(request);
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            using var response = await httpClients.CreateClient().SendAsync(request, deadline.Token);
            succeeded = await CodeVerdictDeliveryProtocol.IsAcknowledgedAsync(response, delivery.SubmissionId!.Value, ct);
            if (succeeded)
                logger.LogInformation("[TFQUEUE] DELIVERY_ACK api={ApiInstance} job={JobId} submission={SubmissionId} verdict={Verdict} httpStatus={HttpStatus} elapsedMs={ElapsedMs:F1} missingSubmission={MissingSubmission}",
                    CodeQueueTrace.ApiInstance, delivery.Id, delivery.SubmissionId, delivery.Verdict, (int)response.StatusCode,
                    System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds, response.StatusCode == HttpStatusCode.NotFound);
            else
                logger.LogWarning("[TFQUEUE] DELIVERY_HTTP_ERROR api={ApiInstance} job={JobId} submission={SubmissionId} verdict={Verdict} httpStatus={HttpStatus} elapsedMs={ElapsedMs:F1}",
                    CodeQueueTrace.ApiInstance, delivery.Id, delivery.SubmissionId, delivery.Verdict, (int)response.StatusCode,
                    System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        if (!succeeded) return;
        var count = await db.ExecutionJobs
            .Where(x => x.Id == delivery.Id && x.Status == delivery.JobStatus && x.CompletedAt == delivery.CompletedAt)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, "delivered"), ct);
        if (count > 0)
            logger.LogInformation("[TFQUEUE] DELIVERY_FINALIZED api={ApiInstance} job={JobId} submission={SubmissionId} verdict={Verdict}",
                CodeQueueTrace.ApiInstance, delivery.Id, delivery.SubmissionId, delivery.Verdict);
    }

    private async Task SnapshotAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ExecutionDbContext>();
        var now = await CodeExecutionLease.DatabaseNow(db, ct);
        var pending = db.ExecutionJobs.AsNoTracking().Where(x => x.Kind == ExecutionJobKinds.Legacy &&
            x.CompletedAt == null && (x.Status == "queued" || x.Status == "dispatched" || x.Status == "running"));
        var groups = await pending.GroupBy(x => new { x.Status, x.AttemptCount })
            .Select(g => new { g.Key.Status, g.Key.AttemptCount, Count = g.Count(), FirstCreated = g.Min(x => x.CreatedAt) })
            .ToArrayAsync(ct);
        var queued = groups.Where(x => ComputeDispatch.Pending(x.Status)).ToArray();
        var running = groups.Where(x => x.Status == "running").ToArray();
        var queuedCount = queued.Sum(x => x.Count);
        var runningCount = running.Sum(x => x.Count);
        var oldestQueuedSeconds = queued.Length == 0 ? 0 : CodeQueueTrace.AgeSeconds(now, queued.Min(x => x.FirstCreated));
        var oldestRunningSeconds = running.Length == 0 ? 0 : CodeQueueTrace.AgeSeconds(now, running.Min(x => x.FirstCreated));
        var maxAttempts = Math.Clamp(cfg.GetValue("ExecutionQueue:MaxAttempts", 3), 1, 10);
        var stuck = queuedCount > 0 && oldestQueuedSeconds >= 60;
        var oldestQueued = await pending.Where(x => x.Status == "queued" || x.Status == "dispatched").OrderBy(x => x.CreatedAt).Take(4)
            .Select(x => new { x.Id, x.SubmissionId, x.Language, x.Status, x.AttemptCount, x.CreatedAt, x.StartedAt })
            .ToArrayAsync(ct);
        var oldestRunning = await pending.Where(x => x.Status == "running").OrderBy(x => x.StartedAt ?? x.CreatedAt).Take(4)
            .Select(x => new { x.Id, x.SubmissionId, x.Language, x.Status, x.AttemptCount, x.CreatedAt, x.StartedAt })
            .ToArrayAsync(ct);
        var oldest = oldestQueued.Concat(oldestRunning).OrderBy(x => x.CreatedAt).ToArray();
        var staleBefore = now.AddSeconds(-75);
        var staleHeartbeats = await pending.CountAsync(x => x.Status == "running" &&
            ((x.LeaseExpiresAt != null && x.LeaseExpiresAt <= now) ||
             (x.LeaseExpiresAt == null && ((x.StartedAt != null && x.StartedAt < staleBefore) ||
              (x.StartedAt == null && x.CreatedAt < staleBefore)))), ct);
        var pendingDeliveries = await db.ExecutionJobs.AsNoTracking().CountAsync(x => x.Kind == ExecutionJobKinds.Legacy &&
            x.CompletedAt != null && x.Status != "delivered", ct);
        var breakdown = string.Join(",", groups.OrderBy(x => x.Status).ThenBy(x => x.AttemptCount)
            .Select(x => $"{x.Status}:{x.AttemptCount}={x.Count}"));
        // Each entry is bounded and contains only identifiers and timings, never code or test data.
        var samples = string.Join(" | ", oldest.Select(x =>
            $"job={x.Id};sub={x.SubmissionId};lang={x.Language};status={x.Status};attempt={x.AttemptCount};ageSec={CodeQueueTrace.AgeSeconds(now, x.CreatedAt)};heartbeatAgeSec={CodeQueueTrace.AgeSeconds(now, x.StartedAt ?? x.CreatedAt)}"));
        if (stuck || staleHeartbeats > 0 || queued.Any(x => x.AttemptCount >= maxAttempts) || pendingDeliveries >= 16)
            logger.LogWarning("[TFQUEUE] SNAPSHOT_ALERT api={ApiInstance} queued={Queued} running={Running} oldestQueuedSec={OldestQueuedSeconds} oldestRunningSec={OldestRunningSeconds} staleRunning={StaleRunning} pendingDelivery={PendingDelivery} attemptBreakdown={AttemptBreakdown} samples={Samples}",
                CodeQueueTrace.ApiInstance, queuedCount, runningCount, oldestQueuedSeconds, oldestRunningSeconds,
                staleHeartbeats, pendingDeliveries, breakdown, samples);
        else
            logger.LogInformation("[TFQUEUE] SNAPSHOT api={ApiInstance} queued={Queued} running={Running} oldestQueuedSec={OldestQueuedSeconds} oldestRunningSec={OldestRunningSeconds} staleRunning={StaleRunning} pendingDelivery={PendingDelivery} attemptBreakdown={AttemptBreakdown} samples={Samples}",
                CodeQueueTrace.ApiInstance, queuedCount, runningCount, oldestQueuedSeconds, oldestRunningSeconds,
                staleHeartbeats, pendingDeliveries, breakdown, samples);
    }

    private void AddInternalKey(HttpRequestMessage request)
    {
        var key = cfg["InternalApi:Key"] ?? cfg["TaskForgeInternalApi:ApiKey"] ?? cfg["TaskForge:InternalKey"] ?? Environment.GetEnvironmentVariable("TASKFORGE_INTERNAL_KEY");
        if (!string.IsNullOrWhiteSpace(key)) request.Headers.TryAddWithoutValidation("X-Internal-Key", key);
    }

    internal static JsonElement SolutionResult(string verdict, int score, bool passed, string? resultJson)
    {
        JsonElement? raw = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(resultJson))
                raw = JsonSerializer.Deserialize<JsonElement>(resultJson);
        }
        catch (JsonException) { }

        // New workers persist the exact solution DTO alongside the execution
        // result; older rows contain only the raw runner response.
        if (raw.HasValue && raw.Value.ValueKind == JsonValueKind.Object &&
            raw.Value.TryGetProperty("verdict", out var storedVerdict) &&
            storedVerdict.ValueKind == JsonValueKind.String &&
            raw.Value.TryGetProperty("passedAllTests", out _))
            return raw.Value.Clone();

        JsonElement? cases = null;
        if (raw.HasValue && raw.Value.ValueKind == JsonValueKind.Object)
        {
            if (raw.Value.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array)
                cases = results.Clone();
            else if (raw.Value.TryGetProperty("cases", out var alternate) && alternate.ValueKind == JsonValueKind.Array)
                cases = alternate.Clone();
        }

        return JsonSerializer.SerializeToElement(new
        {
            verdict,
            score,
            passedAllTests = passed,
            compileError = string.Equals(verdict, "CompileError", StringComparison.OrdinalIgnoreCase),
            policyFailed = string.Equals(verdict, "PolicyFailed", StringComparison.OrdinalIgnoreCase),
            results = cases,
            cases,
            raw
        }, JsonOptions);
    }
}
