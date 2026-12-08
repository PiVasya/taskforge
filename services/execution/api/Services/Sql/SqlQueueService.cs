using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TaskForge.Execution.Api.Data;
using TaskForge.Execution.Api.Domain;
using TaskForge.Sql;
using TaskForge.Execution.Api.Services.Compute;

namespace TaskForge.Execution.Api.Services.Sql;

internal static class SqlQueueService
{
    internal static SqlJobView View(ExecutionJob job, ExecutionResult? result = null) => new(job.Id, job.SubmissionId,
        job.UserId, job.Kind, ComputeDispatch.PublicStatus(job.Status), job.LeaseToken, job.LeaseExpiresAt,
        JsonSerializer.Deserialize<SqlJobPayload>(job.PayloadJson!, SqlWire.Json)!,
        result?.ResultJson is null ? null : JsonDocument.Parse(result.ResultJson).RootElement.Clone(), job.CreatedAt);

    internal static void Validate(SqlCreateJob request)
    {
        var p = request.Payload ?? throw new ArgumentException("SQL payload is required.");
        if (!SqlWire.IsSqlKind(request.Kind) || p.ContractVersion != SqlWire.Version || p.AssignmentId == Guid.Empty
            || p.SpecVersionId == Guid.Empty || p.DatasetVersionId == Guid.Empty || p.EngineTargetId == Guid.Empty
            || p.Profile is null || !SqlWire.IsHash(p.Profile.Fingerprint) || !SqlWire.IsHash(p.MaterializationKey)
            || !SqlWire.IsHash(p.ArtifactKey) || !SqlWire.IsHash(p.DatasetHash)
            || p.Profile.AdapterVersion != SqlWire.AdapterVersion || p.Profile.Engine is not ("postgresql" or "mysql" or "sqlite"))
            throw new ArgumentException("Invalid SQL execution binding.");
        if (string.IsNullOrWhiteSpace(request.DeduplicationKey) || request.DeduplicationKey.Length > 160
            || !request.DeduplicationKey.StartsWith("sql:", StringComparison.Ordinal)) throw new ArgumentException("Invalid idempotency key.");
        if (p.Limits is null || p.Comparison is null || p.StateCheck is null || p.SchemaCheck is null) throw new ArgumentException("SQL limits and settings are required.");
        p.Limits.Validate(); p.Comparison.Validate();
        if (p.Mode is not ("result" or "state" or "schema")) throw new ArgumentException("Invalid SQL mode.");
        SqlPortableValidator.Definition(new SqlDatasetVersionInput(p.Definition, p.Seed, p.EngineOverrides));
        if (request.Kind == "sql-materialize")
        {
            if (request.SubmissionId is not null || request.UserId is not null || p.ValidationRunId is null || p.ValidationRunId == Guid.Empty
                || string.IsNullOrWhiteSpace(p.ReferenceSql) || p.ReferenceSql.Length > SqlWire.MaxSourceLength)
                throw new ArgumentException("Invalid materialization job.");
        }
        else
        {
            if (request.UserId is null || request.UserId == Guid.Empty || string.IsNullOrWhiteSpace(p.Source)
                || p.Source.Length > SqlWire.MaxSourceLength || p.ReferenceSql is not null)
                throw new ArgumentException("Invalid student SQL job.");
            if (request.Kind == "sql-check" && (request.SubmissionId is null || request.SubmissionId == Guid.Empty || p.Expected is null || !SqlWire.IsHash(p.ExpectedContentHash)))
                throw new ArgumentException("A graded check must pin a validated expected artifact and submission.");
            if (request.Kind == "sql-preview" && (request.SubmissionId is not null || p.Expected is not null))
                throw new ArgumentException("A preview cannot contain a graded submission or hidden answer.");
        }
        if (SqlWire.Serialize(p).Length > 4_500_000) throw new ArgumentException("SQL job payload is too large.");
    }

    internal static async Task Fail(ExecutionDbContext db, Guid id, string code, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var job = await db.ExecutionJobs.FromSqlInterpolated($"SELECT * FROM \"ExecutionJobs\" WHERE \"Id\"={id} FOR UPDATE").SingleOrDefaultAsync(ct);
        if (job is null || !SqlWire.IsSqlKind(job.Kind) || SqlWire.IsTerminal(job.Status)) return;
        var now = DateTimeOffset.UtcNow;
        if (job.CreatedAt >= now.AddMinutes(-15) && !(job.Status == "running" && job.LeaseExpiresAt < now && job.AttemptCount >= 3)) return;
        job.Status = "JudgeUnavailable"; job.CompletedAt = DateTimeOffset.UtcNow;
        db.ExecutionResults.Add(new ExecutionResult { JobId = id, Status = job.Status, Passed = false, Score = 0,
            ResultJson = SqlWire.Serialize(new { contractVersion = 1, verdict = job.Status, passed = false, error = new { code, message = "The SQL execution service did not complete this job. Retry when the engine is available." } }) });
        await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct);
    }
}

internal sealed class SqlRecoveryService(IServiceScopeFactory scopes, IHttpClientFactory clients,
    IConfiguration cfg, ComputeDispatchSignal dispatch, ILogger<SqlRecoveryService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var lastGc = DateTimeOffset.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ExecutionDbContext>();
                var now = DateTimeOffset.UtcNow;
                var expired = await db.ExecutionJobs.AsNoTracking().Where(x => x.Kind.StartsWith("sql-") &&
                    ((x.Status == "running" && x.LeaseExpiresAt < now) || ((x.Status == "queued" || x.Status == "dispatched") && x.CreatedAt < now.AddMinutes(-15))))
                    .OrderBy(x => x.CreatedAt).Take(64).ToListAsync(stoppingToken);
                foreach (var job in expired)
                {
                    if (job.AttemptCount >= 3 || job.CreatedAt < now.AddMinutes(-15))
                        await SqlQueueService.Fail(db, job.Id, "SQL_JOB_EXPIRED", stoppingToken);
                    else
                    {
                        await db.ExecutionJobs.Where(x => x.Id == job.Id && x.Status == "running" && x.LeaseExpiresAt < now)
                            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "queued").SetProperty(x => x.StartedAt, (DateTimeOffset?)null)
                                .SetProperty(x => x.ClaimedByWorkerId, (string?)null).SetProperty(x => x.LeaseToken, (Guid?)null)
                                .SetProperty(x => x.LeaseExpiresAt, (DateTimeOffset?)null), stoppingToken);
                        dispatch.Signal();
                    }
                }
                var deliveries = await (from job in db.ExecutionJobs.AsNoTracking()
                    join result in db.ExecutionResults.AsNoTracking() on job.Id equals result.JobId
                    where job.Kind == "sql-check" && job.Status != "delivered" && job.CompletedAt != null
                    orderby job.CompletedAt select new { job, result }).Take(16).ToListAsync(stoppingToken);
                await Parallel.ForEachAsync(deliveries, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = stoppingToken }, async (delivery, _) =>
                {
                    using var deliveryScope = scopes.CreateScope();
                    var deliveryDb = deliveryScope.ServiceProvider.GetRequiredService<ExecutionDbContext>();
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    deadline.CancelAfter(TimeSpan.FromSeconds(3));
                    try
                    {
                        var payload = JsonSerializer.Deserialize<SqlJobPayload>(delivery.job.PayloadJson!, SqlWire.Json)!;
                        var body = new { jobId = delivery.job.Id, specVersionId = payload.SpecVersionId, engineProfileId = payload.Profile.Id,
                            verdict = delivery.result.Status, passed = delivery.result.Passed, score = delivery.result.Score,
                            result = delivery.result.ResultJson is null ? (JsonElement?)null : JsonDocument.Parse(delivery.result.ResultJson).RootElement.Clone() };
                        await SqlHttp.Send<JsonElement>(clients, cfg, HttpMethod.Post,
                            SqlHttp.Url(cfg, "SolutionsApi", "http://solutions-api:8080") + $"/api/internal/solutions/submissions/{delivery.job.SubmissionId:D}/sql-verdict", body, deadline.Token);
                        await deliveryDb.ExecutionJobs.Where(x => x.Id == delivery.job.Id && x.Status != "delivered")
                            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "delivered"), stoppingToken);
                    }
                    catch (HttpRequestException) { }
                    catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested) { }
                });
                if (now - lastGc > TimeSpan.FromHours(1))
                {
                    var cutoff = now.AddDays(-14);
                    var ids = await db.ExecutionJobs.AsNoTracking().Where(x => x.Kind.StartsWith("sql-") && x.CompletedAt < cutoff
                        && (x.Kind != "sql-check" || x.Status == "delivered")).Select(x => x.Id).Take(1000).ToArrayAsync(stoppingToken);
                    if (ids.Length > 0)
                    {
                        await db.ExecutionResults.Where(x => ids.Contains(x.JobId)).ExecuteDeleteAsync(stoppingToken);
                        await db.ExecutionJobs.Where(x => ids.Contains(x.Id)).ExecuteDeleteAsync(stoppingToken);
                    }
                    lastGc = now;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogWarning("SQL queue maintenance unavailable: {ErrorType}", ex.GetType().Name); }
            try { await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken); } catch (OperationCanceledException) { break; }
        }
    }
}
