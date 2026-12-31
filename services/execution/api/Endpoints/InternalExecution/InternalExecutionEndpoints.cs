using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TaskForge.Execution.Api.Data;
using TaskForge.Execution.Api.Domain;
using TaskForge.Execution.Api.Services.Legacy;
using TaskForge.Execution.Api.Services.Compute;

using TaskForge.Execution.Api.Contracts;
using static TaskForge.Execution.Api.Services.Mapping.ExecutionApiMappingService;
using static TaskForge.Execution.Api.Services.Results.ExecutionApiResultsService;
using static TaskForge.Execution.Api.Services.Serialization.ExecutionApiSerializationService;

namespace TaskForge.Execution.Api.Endpoints;

internal static partial class ExecutionApiEndpoints
{
    private static WebApplication MapInternalExecutionEndpoints(WebApplication app)
    {
        app.MapPost("/api/internal/execution/compile-run", async (RunnerRequest request, IHttpClientFactory factory, IConfiguration cfg) => await ProxyRunAsync(request, factory, cfg, tests: false));

        app.MapPost("/api/internal/execution/run-tests", async (RunnerRequest request, IHttpClientFactory factory, IConfiguration cfg) => await ProxyRunAsync(request, factory, cfg, tests: true));

        app.MapPost("/api/internal/execution/jobs", async (CreateExecutionJobRequest request, ExecutionDbContext db, ComputeDispatchSignal dispatch, ILoggerFactory logs, CancellationToken ct) =>
        {
            if (request.SubmissionId == Guid.Empty) return Microsoft.AspNetCore.Http.Results.BadRequest(new { message = "submissionId is required", code = "SUBMISSION_ID_REQUIRED" });
            if (string.IsNullOrWhiteSpace(request.Code)) return Microsoft.AspNetCore.Http.Results.BadRequest(new { message = "code is required", code = "CODE_REQUIRED" });

            var job = new ExecutionJob
            {
                SubmissionId = request.SubmissionId,
                AssignmentId = request.AssignmentId,
                UserId = request.UserId,
                Language = NormalizeLanguage(request.Language),
                Code = request.Code ?? string.Empty,
                Input = request.Input,
                TestsJson = request.Tests.HasValue ? request.Tests.Value.GetRawText() : request.TestCases.HasValue ? request.TestCases.Value.GetRawText() : request.TestsJson,
                CodeForbiddenCallsJson = request.CodeForbiddenCalls.HasValue ? request.CodeForbiddenCalls.Value.GetRawText() : StringArrayJson(request.PolicyForbiddenCalls),
                CodeRequiredCallsJson = request.CodeRequiredCalls.HasValue ? request.CodeRequiredCalls.Value.GetRawText() : StringArrayJson(request.PolicyRequiredCalls),
                TimeLimitMs = request.TimeLimitMs,
                MemoryLimitMb = request.MemoryLimitMb,
                DeduplicationKey = CodeJobIdentity.Key(request.SubmissionId),
                Status = "queued"
            };

            async Task<ExecutionJob?> FindExisting() => await db.ExecutionJobs.AsNoTracking()
                .Where(x => x.Kind == ExecutionJobKinds.Legacy && x.SubmissionId == request.SubmissionId)
                .OrderBy(x => x.CreatedAt).FirstOrDefaultAsync(ct);
            IResult Replay(ExecutionJob existing)
            {
                if (!CodeJobIdentity.SameRequest(existing, job))
                    return Microsoft.AspNetCore.Http.Results.Conflict(new { code = "EXECUTION_SUBMISSION_REUSED" });
                dispatch.Signal();
                return Microsoft.AspNetCore.Http.Results.Ok(new { id = existing.Id, status = ComputeDispatch.PublicStatus(existing.Status) });
            }

            var existing = await FindExisting();
            if (existing is not null) return Replay(existing);
            db.ExecutionJobs.Add(job);
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                // A concurrent API replica won the existing unique key. Its
                // committed row is the result of this request, not another job.
                db.Entry(job).State = EntityState.Detached;
                existing = await FindExisting();
                if (existing is null) throw;
                return Replay(existing);
            }
            dispatch.Signal();
            logs.CreateLogger("TaskForge.CodeQueue").LogInformation(
                "[TFQUEUE] CREATED api={ApiInstance} job={JobId} submission={SubmissionId} assignment={AssignmentId} language={Language} queuedAt={QueuedAt:O} attempts={Attempts} testsConfigured={TestsConfigured}",
                CodeQueueTrace.ApiInstance, job.Id, job.SubmissionId, job.AssignmentId, job.Language,
                job.CreatedAt, job.AttemptCount, !string.IsNullOrWhiteSpace(job.TestsJson));
            return Microsoft.AspNetCore.Http.Results.Ok(new { id = job.Id, status = job.Status });
        });

        app.MapPost("/api/internal/execution/worker-access", async (WorkerSubscription request, HttpContext http, CancellationToken ct) =>
            await WorkerAdmission.RefusalAsync(http, request.Workload, request.WorkerId, ct, subscribe: true)
                ?? Microsoft.AspNetCore.Http.Results.NoContent());

        app.MapPost("/api/internal/execution/jobs/{jobId:guid}/claim", async (Guid jobId, ComputeClaim request, HttpContext http, ExecutionDbContext db, IConfiguration cfg, ILoggerFactory logs, CancellationToken ct) =>
        {
            if (!CodeExecutionLease.ValidWorker(request.WorkerId))
                return Microsoft.AspNetCore.Http.Results.BadRequest(new { code = "EXECUTION_WORKER_REQUIRED" });
            if (await WorkerAdmission.RefusalAsync(http, "execution-worker", request.WorkerId!, ct) is { } refusal)
                return refusal;
            var logger = logs.CreateLogger("TaskForge.CodeQueue");
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var job = await db.ExecutionJobs.FromSqlInterpolated($"SELECT * FROM \"ExecutionJobs\" WHERE \"Id\"={jobId} FOR UPDATE").SingleOrDefaultAsync(ct);
            var now = await CodeExecutionLease.DatabaseNow(db, ct);
            var leaseSeconds = CodeExecutionLease.DurationSeconds(cfg);
            if (job is null || !CodeExecutionLease.TryClaim(job, request.Generation,
                Math.Clamp(cfg.GetValue("ExecutionQueue:MaxAttempts", 3), 1, 10), request.WorkerId!, now, leaseSeconds))
            {
                logger.LogInformation("[TFQUEUE] CLAIM_REJECTED api={ApiInstance} worker={Worker} job={JobId} generation={Generation} jobFound={JobFound} actualAttempt={ActualAttempt} actualStatus={ActualStatus}",
                    CodeQueueTrace.ApiInstance, request.WorkerId, jobId, request.Generation, job is not null,
                    job?.AttemptCount, job?.Status ?? "missing");
                return Microsoft.AspNetCore.Http.Results.Ok(new { job = (object?)null });
            }
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            logger.LogInformation("[TFQUEUE] CLAIM_GRANTED api={ApiInstance} worker={Worker} job={JobId} generation={Generation} attempt={Attempt} leaseSeconds={LeaseSeconds}",
                CodeQueueTrace.ApiInstance, request.WorkerId, jobId, request.Generation, job.AttemptCount, leaseSeconds);
            return Microsoft.AspNetCore.Http.Results.Ok(new { job = ToJobDto(job, leaseSeconds) });
        });

        app.MapPost("/api/internal/execution/jobs/{jobId:guid}/heartbeat", async (Guid jobId, ExecutionJobHeartbeatRequest request, ExecutionDbContext db, HttpContext http, IConfiguration cfg, ILoggerFactory logs, CancellationToken ct) =>
        {
            var worker = CodeQueueTrace.FromRequest(http);
            var logger = logs.CreateLogger("TaskForge.CodeQueue");
            if (request.AttemptCount <= 0 || !request.LeaseToken.HasValue || request.LeaseToken == Guid.Empty)
                return Microsoft.AspNetCore.Http.Results.BadRequest(new { code = "INVALID_EXECUTION_ATTEMPT" });

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var job = await db.ExecutionJobs.FromSqlInterpolated($"SELECT * FROM \"ExecutionJobs\" WHERE \"Id\"={jobId} FOR UPDATE").SingleOrDefaultAsync(ct);
            var now = await CodeExecutionLease.DatabaseNow(db, ct);
            var leaseSeconds = CodeExecutionLease.DurationSeconds(cfg);
            if (job is not null && CodeExecutionLease.TryRenew(job, request.AttemptCount, request.LeaseToken, worker, now, leaseSeconds))
            {
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                logger.LogDebug("[TFQUEUE] HEARTBEAT_OK api={ApiInstance} worker={Worker} job={JobId} attempt={Attempt}",
                    CodeQueueTrace.ApiInstance, worker, jobId, request.AttemptCount);
                return Microsoft.AspNetCore.Http.Results.Ok(new { ok = true, leaseSeconds });
            }
            logger.LogWarning("[TFQUEUE] HEARTBEAT_REJECTED api={ApiInstance} worker={Worker} job={JobId} requestedAttempt={RequestedAttempt} actualAttempt={ActualAttempt} actualStatus={ActualStatus} completedAt={CompletedAt:O}",
                CodeQueueTrace.ApiInstance, worker, jobId, request.AttemptCount, job?.AttemptCount,
                job?.Status ?? "missing", job?.CompletedAt);
            return Microsoft.AspNetCore.Http.Results.Conflict(new { code = "EXECUTION_ATTEMPT_EXPIRED" });
        });

        app.MapPost("/api/internal/execution/jobs/{jobId:guid}/complete", async (Guid jobId, CompleteExecutionJobRequest request, ExecutionDbContext db, HttpContext http, ILoggerFactory logs, CodeResultDeliverySignal resultDelivery, CancellationToken ct) =>
        {
            var worker = CodeQueueTrace.FromRequest(http);
            var logger = logs.CreateLogger("TaskForge.CodeQueue");
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var job = await db.ExecutionJobs
                .FromSqlInterpolated($"SELECT * FROM \"ExecutionJobs\" WHERE \"Id\" = {jobId} FOR UPDATE")
                .SingleOrDefaultAsync(ct);
            if (job == null)
            {
                logger.LogWarning("[TFQUEUE] COMPLETE_MISSING api={ApiInstance} worker={Worker} job={JobId} requestedAttempt={RequestedAttempt}",
                    CodeQueueTrace.ApiInstance, worker, jobId, request.AttemptCount);
                return Microsoft.AspNetCore.Http.Results.NotFound(new { message = "Execution job not found", code = "EXECUTION_JOB_NOT_FOUND" });
            }
            if (job.Kind != ExecutionJobKinds.Legacy) return Microsoft.AspNetCore.Http.Results.Conflict(new { code = "EXECUTION_CAPABILITY_MISMATCH" });
            var now = await CodeExecutionLease.DatabaseNow(db, ct);
            var replay = CodeExecutionLease.IsCompletionReplay(job, request.AttemptCount, request.LeaseToken, worker);
            if (!replay && !CodeExecutionLease.Active(job, request.AttemptCount, request.LeaseToken, worker, now))
            {
                logger.LogWarning("[TFQUEUE] COMPLETE_REJECTED api={ApiInstance} worker={Worker} job={JobId} submission={SubmissionId} requestedAttempt={RequestedAttempt} actualAttempt={ActualAttempt} actualStatus={ActualStatus} incomingStatus={IncomingStatus}",
                    CodeQueueTrace.ApiInstance, worker, jobId, job.SubmissionId, request.AttemptCount,
                    job.AttemptCount, job.Status, request.Status);
                return Microsoft.AspNetCore.Http.Results.Conflict(new { code = "EXECUTION_ATTEMPT_EXPIRED" });
            }

            // Replayed completion from the same worker is harmless. The row lock
            // serializes it with watchdog expiry and result creation.
            if (replay)
            {
                resultDelivery.Signal(job.Id);
                logger.LogInformation("[TFQUEUE] COMPLETE_REPLAY api={ApiInstance} worker={Worker} job={JobId} submission={SubmissionId} attempt={Attempt} status={Status}",
                    CodeQueueTrace.ApiInstance, worker, job.Id, job.SubmissionId, request.AttemptCount, job.Status);
                return Microsoft.AspNetCore.Http.Results.Ok(new { ok = true, id = job.Id, status = job.Status });
            }

            if (request.Status is not ("Accepted" or "Rejected" or "CompileError" or "PolicyFailed"
                or "TimeLimitExceeded" or "OutputLimitExceeded" or "RuntimeError" or "NoTestsConfigured" or "JudgeUnavailable"))
                return Microsoft.AspNetCore.Http.Results.BadRequest(new { code = "INVALID_EXECUTION_VERDICT" });
            job.Status = request.Status;
            job.CompletedAt = now;

            var result = await db.ExecutionResults.FirstOrDefaultAsync(x => x.JobId == jobId, ct);
            if (result == null)
            {
                result = new ExecutionResult { JobId = jobId };
                db.ExecutionResults.Add(result);
            }

            result.Status = job.Status;
            result.Stdout = request.Stdout;
            result.Stderr = request.Stderr;
            result.ExitCode = request.ExitCode;
            result.Score = System.Math.Clamp(request.Score, 0, 100);
            result.Passed = request.Passed;
            result.DurationMs = System.Math.Max(0, request.DurationMs);
            result.ResultJson = request.Result.HasValue ? request.Result.Value.GetRawText() : null;

            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            resultDelivery.Signal(job.Id);
            logger.LogInformation("[TFQUEUE] COMPLETED api={ApiInstance} worker={Worker} job={JobId} submission={SubmissionId} attempt={Attempt} verdict={Verdict} score={Score} durationMs={DurationMs} elapsedSeconds={ElapsedSeconds}",
                CodeQueueTrace.ApiInstance, worker, job.Id, job.SubmissionId, job.AttemptCount,
                job.Status, result.Score, result.DurationMs, CodeQueueTrace.AgeSeconds(job.CompletedAt.Value, job.CreatedAt));
            return Microsoft.AspNetCore.Http.Results.Ok(new { ok = true, id = job.Id, status = job.Status });
        });

        return app;
    }
}
