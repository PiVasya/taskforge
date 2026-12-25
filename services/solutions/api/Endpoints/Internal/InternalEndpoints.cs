using TaskForge.Database;
using TaskForge.Solutions.Api.Services.Energy;
using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using TaskForge.Solutions.Api.Data;
using TaskForge.Solutions.Api.Domain;
using TaskForge.Solutions.Api.Services.Results;
using HttpResults = Microsoft.AspNetCore.Http.Results;
using TaskForge.Realtime;

using TaskForge.Solutions.Api.Contracts;
using static TaskForge.Solutions.Api.Services.Access.SolutionsApiAccessService;
using static TaskForge.Solutions.Api.Services.Common.SolutionsApiCommonService;
using static TaskForge.Solutions.Api.Services.Image.SolutionsApiImageService;
using static TaskForge.Solutions.Api.Services.Mapping.SolutionsApiMappingService;
using static TaskForge.Solutions.Api.Services.Results.SolutionsApiResultsService;
using static TaskForge.Solutions.Api.Services.Serialization.SolutionsApiSerializationService;
using static TaskForge.Solutions.Api.Services.Testing.SolutionsApiTestingService;

namespace TaskForge.Solutions.Api.Endpoints;

internal static partial class SolutionsApiEndpoints
{
    private static WebApplication MapInternalEndpoints(WebApplication app)
    {
        // Compact rating projection for the admin directory. Ordinary pages pass
        // only their IDs; a global sort requests only numeric keys, never users or solutions.
        app.MapPost("/api/internal/admin-directory/ratings", async (AdminDirectoryRatingRequest request, SolutionsDbContext db, IConfiguration cfg, CancellationToken ct) =>
        {
            if (request.All == (request.UserIds != null) || request.UserIds is { Length: > 100 })
                return HttpResults.BadRequest(new { code = "INVALID_RATING_DIRECTORY_REQUEST" });
            if (!await LocalDatabaseRead.ReadAsync(db, cfg, token => LeaderboardReadModelService.IsReadyAsync(db, token), ct))
                return HttpResults.Ok(new { ready = false, items = Array.Empty<object>() });
            var q = db.UserRatings.AsNoTracking();
            if (!request.All)
            {
                var ids = request.UserIds!;
                q = q.Where(x => ids.Contains(x.UserId));
            }
            var rows = await LocalDatabaseRead.ReadAsync(db, cfg, token => q.Select(x => new { x.UserId, x.TotalScore, x.SolvedCount }).ToListAsync(token), ct);
            return HttpResults.Ok(new { ready = true, items = rows });
        });

        app.MapGet("/api/internal/solutions/code-verdict-reconciliation/ready", () =>
            Microsoft.AspNetCore.Http.Results.Ok(new { supported = true }));

        app.MapPost("/api/internal/solutions/submissions/{submissionId:guid}/live-progress", (
            Guid submissionId, SubmissionLiveProgressRequest request, SubmissionLiveProgress progress,
            HttpContext http, ILoggerFactory logs) =>
        {
            var code = request.NodeCode?.Trim().ToUpperInvariant();
            if (submissionId == Guid.Empty || code is null || code.Length != 2 || !code.All(char.IsAsciiLetter))
                return HttpResults.BadRequest(new { code = "INVALID_LIVE_PROGRESS" });
            if (request.Kind is not ("claimed" or "analyzing" or "compiling" or "testing" or "tests" or "finished"))
                return HttpResults.BadRequest(new { code = "INVALID_LIVE_PROGRESS_KIND" });
            if (request.Kind == "finished" && string.IsNullOrWhiteSpace(request.Status))
                return HttpResults.BadRequest(new { code = "LIVE_VERDICT_REQUIRED" });
            if (request.Kind == "finished" && request.Status is not ("Accepted" or "Rejected" or "CompileError" or "PolicyFailed"
                or "TimeLimitExceeded" or "OutputLimitExceeded" or "RuntimeError" or "NoTestsConfigured" or "JudgeUnavailable"))
                return HttpResults.BadRequest(new { code = "INVALID_LIVE_VERDICT" });
            if (request.Tests is { Length: > 512 })
                return HttpResults.BadRequest(new { code = "LIVE_TEST_BATCH_TOO_LARGE" });
            if (request.Kind == "tests" && request.TestIndex is < 1 or > 512)
                return HttpResults.BadRequest(new { code = "INVALID_LIVE_TEST_INDEX" });
            if (request.Kind == "tests" && !request.Passed.HasValue && request.Tests is not { Length: > 0 })
                return HttpResults.BadRequest(new { code = "LIVE_TEST_RESULT_REQUIRED" });

            progress.Publish(submissionId, request with { NodeCode = code });
            logs.CreateLogger("TaskForge.CodeQueue").LogDebug(
                "[TFQUEUE] LIVE_PROGRESS submission={SubmissionId} kind={Kind} node={NodeCode} tests={TestCount} status={Status}",
                submissionId, request.Kind, code, request.Tests?.Length ?? 0, request.Status);
            http.Response.Headers["Cache-Control"] = "no-store";
            return HttpResults.Ok(new { accepted = true });
        });

        app.MapPost("/api/internal/quotas/consume", async (QuotaMutationRequest request, HttpContext http, IConfiguration cfg, NodeTopEnergy topEnergy, CancellationToken ct) =>
        {
            if (request.UserId == Guid.Empty)
            {
                return Problem(400, "QUOTA_USER_REQUIRED", "quotas.consume", "Не передан пользователь для списания энергии.");
            }

            var bucket = string.Equals(request.Bucket, "top", StringComparison.OrdinalIgnoreCase) ? "top" : "tasks";
            var policy = QuotaPolicy(cfg, bucket);
            if (bucket == "tasks" && (request.OperationId is null || request.OperationId == Guid.Empty))
                return Problem(400, "QUOTA_OPERATION_REQUIRED", "quotas.consume", "Требуется идентификатор списания энергии.");
            var result = bucket == "tasks"
                ? (await topEnergy.ReserveTaskAsync(request.UserId, request.OperationId!.Value, "sync", request.Amount, cfg, ct)).Result
                : await topEnergy.ExecuteAsync(request.UserId, "spend", policy.Capacity, policy.Interval, request.Amount, null, TimeSpan.Zero, ct);
            WriteQuotaHeaders(http.Response, result.quota);
            if (!result.consumed) return QuotaExceeded(result.quota);
            return Microsoft.AspNetCore.Http.Results.Ok(new { ok = true, consumed = true, quota = result.quota, request.Reason });
        });

        app.MapPost("/api/internal/quotas/refund", async (QuotaMutationRequest request, HttpContext http, IConfiguration cfg, NodeTopEnergy topEnergy, CancellationToken ct) =>
        {
            if (request.UserId == Guid.Empty)
            {
                return Problem(400, "QUOTA_USER_REQUIRED", "quotas.refund", "Не передан пользователь для возврата энергии.");
            }

            var bucket = string.Equals(request.Bucket, "top", StringComparison.OrdinalIgnoreCase) ? "top" : "tasks";
            var policy = QuotaPolicy(cfg, bucket);
            if (bucket == "tasks")
            {
                if (request.OperationId is null || request.OperationId == Guid.Empty)
                    return Problem(400, "QUOTA_OPERATION_REQUIRED", "quotas.refund", "Требуется идентификатор списания энергии.");
                var receipt = new TaskEnergyReceipt(request.UserId, request.OperationId.Value, request.OperationId.Value, "sync", request.Amount);
                var mutation = await topEnergy.CompleteTaskAsync(receipt, true, cfg, ct);
                WriteQuotaHeaders(http.Response, mutation.Result.quota);
                return HttpResults.Ok(new { ok = true, refunded = mutation.Result.consumed, quota = mutation.Result.quota, request.Reason });
            }
            var quota = (await topEnergy.ExecuteAsync(request.UserId, "refund", policy.Capacity, policy.Interval, request.Amount, null, TimeSpan.Zero, ct)).quota;
            WriteQuotaHeaders(http.Response, quota);
            return Microsoft.AspNetCore.Http.Results.Ok(new { ok = true, refunded = true, quota, request.Reason });
        });

        async Task<IResult> ReceiveCodeVerdict(Guid submissionId, SolutionVerdictRequest request, SolutionsDbContext db, HttpContext http, ILoggerFactory logs, TaskForge.Solutions.Api.Services.Results.SubmissionCompletionSignal notifications, SubmissionLiveProgress liveProgress, CancellationToken ct)
        {
            // v2 identifies a missing submission separately from an old replica
            // that does not implement this versioned delivery route yet.
            http.Response.Headers["X-TaskForge-Code-Verdict-Protocol"] = "2";
            var worker = QueueWorkerLabel(http.Request.Headers["X-TaskForge-Execution-Worker"].ToString());
            Guid? jobId = Guid.TryParse(http.Request.Headers["X-TaskForge-Execution-Job"].ToString(), out var parsedJobId)
                ? parsedJobId : null;
            var queueLogger = logs.CreateLogger("TaskForge.CodeQueue");
            // Serialize competing worker/reconciliation verdicts for one immutable submission.
            // Otherwise two readers can both observe Queued and the late writer can downgrade Accepted.
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var sub = await db.Submissions
                .FromSqlInterpolated($"SELECT * FROM \"SolutionSubmissions\" WHERE \"Id\" = {submissionId} FOR UPDATE")
                .SingleOrDefaultAsync(ct);
            if (sub == null)
            {
                queueLogger.LogWarning("[TFQUEUE] VERDICT_SUBMISSION_MISSING submission={SubmissionId} job={JobId} worker={Worker} incoming={IncomingVerdict} reconciliation={Reconciliation}",
                    submissionId, jobId, worker, request.Verdict, request.OnlyIfPending);
                TaskForgeDebugTrace.Map("VERDICT_MISS", ("submission", submissionId));
                return Microsoft.AspNetCore.Http.Results.NotFound(new { message = "Решение не найдено.", code = "SOLUTION_NOT_FOUND" });
            }

            if (sub.IsCompilerLaunch()) return Microsoft.AspNetCore.Http.Results.Conflict(new { code = "COMPILER_LAUNCH_NOT_GRADED" });
            if (sub.SqlSpecVersionId.HasValue) return Microsoft.AspNetCore.Http.Results.Conflict(new { code = "SQL_VERDICT_REQUIRES_BINDING" });
            var previous = sub.Status;
            var incomingVerdict = CleanVerdict(request.Verdict);
            queueLogger.LogInformation("[TFQUEUE] VERDICT_RECEIVED submission={SubmissionId} job={JobId} worker={Worker} previous={PreviousVerdict} incoming={IncomingVerdict} score={Score} reconciliation={Reconciliation} ageSeconds={AgeSeconds}",
                submissionId, jobId, worker, previous, incomingVerdict, request.Score, request.OnlyIfPending,
                Math.Max(0, (long)(DateTimeOffset.UtcNow - sub.CreatedAt).TotalSeconds));
            TaskForgeDebugTrace.Map("VERDICT_RECEIVED",
                ("submission", submissionId),
                ("user", sub.UserId),
                ("assignment", sub.AssignmentId),
                ("previousVerdict", previous),
                ("incomingVerdict", incomingVerdict),
                ("previousScore", sub.Score),
                ("incomingScore", request.Score));
            // Replay from execution-api is reconciliation, not a second judge run.
            // Never replace already graded submissions or richer worker results.
            if (request.OnlyIfPending && !ShouldApplyReplayedVerdict(previous, incomingVerdict))
            {
                queueLogger.LogInformation("[TFQUEUE] VERDICT_SKIPPED submission={SubmissionId} job={JobId} worker={Worker} reason=reconciliation_precedence previous={PreviousVerdict} incoming={IncomingVerdict}",
                    submissionId, jobId, worker, previous, incomingVerdict);
                return Microsoft.AspNetCore.Http.Results.Ok(new { ok = true, id = sub.Id, status = sub.Status, score = sub.Score, applied = false });
            }

            if (!ShouldApplyIncomingVerdict(previous, incomingVerdict))
            {
                queueLogger.LogInformation("[TFQUEUE] VERDICT_SKIPPED submission={SubmissionId} job={JobId} worker={Worker} reason=terminal_precedence previous={PreviousVerdict} incoming={IncomingVerdict}",
                    submissionId, jobId, worker, previous, incomingVerdict);
                TaskForgeDebugTrace.Map("VERDICT_IGNORED",
                    ("submission", submissionId),
                    ("user", sub.UserId),
                    ("assignment", sub.AssignmentId),
                    ("previousVerdict", previous),
                    ("incomingVerdict", incomingVerdict));
                return Microsoft.AspNetCore.Http.Results.Ok(new { ok = true, id = sub.Id, status = sub.Status, score = sub.Score, applied = false });
            }

            var previousScore = sub.Score;
            var isRatingRelevantBefore = AffectsRatingStatus(previous);
            sub.Status = incomingVerdict;
            sub.Score = System.Math.Clamp(request.Score, 0, 100);
            sub.ResultJson = request.Result.HasValue
                ? request.Result.Value.GetRawText()
                : JsonSerializer.Serialize(new { verdict = sub.Status, score = sub.Score, message = request.Message }, JsonOptions());

            var isRatingRelevantAfter = AffectsRatingStatus(sub.Status);
            if (sub.UserId.HasValue && (isRatingRelevantBefore || isRatingRelevantAfter) &&
                (!string.Equals(previous, sub.Status, StringComparison.OrdinalIgnoreCase) || previousScore != sub.Score))
            {
                await MarkRatingDirtyAsync(db, sub.UserId.Value, "code-verdict", sub.AssignmentId, ct);
            }

            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            notifications.Publish(submissionId);
            liveProgress.Publish(submissionId, new SubmissionLiveProgressRequest("finished", Status: sub.Status,
                Tests: ReadLiveTestStatuses(request.Result), Score: sub.Score,
                PassedAllTests: string.Equals(sub.Status, "Accepted", StringComparison.OrdinalIgnoreCase)));
            await TaskEnergyResultRecovery.ObserveAsync(http.RequestServices.GetRequiredService<NodeTopEnergy>(), sub.Id, sub.UserId, sub.Status,
                http.RequestServices.GetRequiredService<IConfiguration>(), queueLogger, ct);
            queueLogger.LogInformation("[TFQUEUE] VERDICT_COMMITTED submission={SubmissionId} job={JobId} worker={Worker} previous={PreviousVerdict} verdict={Verdict} score={Score} reconciliation={Reconciliation} createdAt={CreatedAt:O}",
                submissionId, jobId, worker, previous, sub.Status, sub.Score, request.OnlyIfPending, sub.CreatedAt);
            if (sub.UserId.HasValue)

            TaskForgeDebugTrace.Map("VERDICT_SAVED",
                ("submission", submissionId),
                ("user", sub.UserId),
                ("assignment", sub.AssignmentId),
                ("verdict", sub.Status),
                ("score", sub.Score),
                ("accepted", string.Equals(sub.Status, "Accepted", StringComparison.OrdinalIgnoreCase)));
            return Microsoft.AspNetCore.Http.Results.Ok(new { ok = true, id = sub.Id, status = sub.Status, score = sub.Score, applied = true });
        }
        app.MapPost("/api/internal/solutions/submissions/{submissionId:guid}/verdict", ReceiveCodeVerdict);
        app.MapPost("/api/internal/solutions/submissions/{submissionId:guid}/code-verdict/v2", ReceiveCodeVerdict);


        app.MapGet("/api/internal/assignments/{assignmentId:guid}/attempts-summary", async (Guid assignmentId, SolutionsDbContext db, CancellationToken ct) =>
        {
            static bool IsAccepted(string? status) => string.Equals(status, "Accepted", StringComparison.OrdinalIgnoreCase);
            static string? HashCodeText(string? code)
            {
                if (string.IsNullOrEmpty(code)) return null;
                var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(code));
                return Convert.ToHexString(bytes).ToLowerInvariant();
            }
            static string? SampleCode(string? code) => string.IsNullOrEmpty(code) ? null : (code.Length <= 1200 ? code : code[..1200]);

            var codeQuery = db.Submissions.AsNoTracking().Where(x => x.AssignmentId == assignmentId);
            var imageQuery = db.ImageSolutions.AsNoTracking().Where(x => x.AssignmentId == assignmentId);
            // Pending submissions must not be presented as failed checks.
            // SQL-side daily aggregation: charts must not depend on the capped
            // recentAttempts list or pull entire submissions/code blobs into RAM.
            var chartFrom = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(-29), TimeSpan.Zero);
            var codeDaily = await codeQuery.Where(x => x.CreatedAt >= chartFrom)
                .GroupBy(x => x.CreatedAt.Date)
                .Select(g => new { dayUtc = g.Key, total = g.Count(), passed = g.Count(x => x.Status != null && x.Status.ToLower() == "accepted"),
                    pending = g.Count(x => x.Status == null || x.Status.ToLower() == "preparing" || x.Status.ToLower() == "queued"
                        || x.Status.ToLower() == "running" || x.Status.ToLower() == "pending" || x.Status.ToLower() == "judging") })
                .ToListAsync(ct);
            var imageDaily = await imageQuery.Where(x => x.CreatedAt >= chartFrom)
                .GroupBy(x => x.CreatedAt.Date)
                .Select(g => new { dayUtc = g.Key, total = g.Count(), passed = g.Count(x => x.Passed), pending = 0 })
                .ToListAsync(ct);
            var dailyAttempts = codeDaily.Concat(imageDaily)
                .GroupBy(x => x.dayUtc.Date)
                .Select(g => new { dayUtc = g.Key, total = g.Sum(x => x.total), passed = g.Sum(x => x.passed), pending = g.Sum(x => x.pending) })
                .OrderBy(x => x.dayUtc)
                .ToArray();

            var codeCount = await codeQuery.CountAsync(ct);
            var passedCodeCount = await codeQuery.CountAsync(x => x.Status != null && x.Status.ToLower() == "accepted", ct);
            var pendingCodeCount = await codeQuery.CountAsync(x => x.Status == null || x.Status.ToLower() == "preparing"
                || x.Status.ToLower() == "queued" || x.Status.ToLower() == "running" || x.Status.ToLower() == "pending"
                || x.Status.ToLower() == "judging", ct);
            var imageCount = await imageQuery.CountAsync(ct);
            var passedImageCount = await imageQuery.CountAsync(x => x.Passed, ct);

            // Only project fields consumed by the summary. Materializing the
            // complete entities would also load potentially enormous ResultJson
            // blobs left by prior judge runs, even though they are not returned.
            var codeRows = await codeQuery
                .OrderByDescending(x => x.CreatedAt)
                .Take(500)
                .Select(x => new { x.Id, x.UserId, x.AssignmentId, x.Language, x.Status,
                    x.Score, x.CreatedAt, x.ExecutionTarget, x.SqlSpecVersionId, x.Code })
                .ToListAsync(ct);

            var imageRows = await imageQuery
                .OrderByDescending(x => x.CreatedAt)
                .Take(500)
                .Select(x => new { x.Id, x.UserId, x.AssignmentId, x.Language,
                    x.Passed, x.SimilarityPercent, x.CreatedAt, x.Code })
                .ToListAsync(ct);

            var codeAttempts = codeRows.Select(x => new
            {
                attemptId = x.Id,
                userId = x.UserId,
                sourceKind = x.SqlSpecVersionId.HasValue ? "sql" : "code",
                kind = x.SqlSpecVersionId.HasValue ? "sql" : "code",
                executionTarget = x.ExecutionTarget,
                language = x.Language,
                status = x.Status,
                passed = IsAccepted(x.Status),
                scorePercent = x.Score,
                codeLength = string.IsNullOrEmpty(x.Code) ? 0 : x.Code.Length,
                codeHash = HashCodeText(x.Code),
                codeSample = SampleCode(x.Code),
                fullCode = x.Code,
                createdAtUtc = x.CreatedAt,
                submittedAtUtc = x.CreatedAt
            });

            var imageAttempts = imageRows.Select(x => new
            {
                attemptId = x.Id,
                userId = (Guid?)x.UserId,
                sourceKind = "image",
                kind = "image",
                executionTarget = (string?)null,
                language = x.Language,
                status = x.Passed ? "passed" : "failed",
                passed = x.Passed,
                scorePercent = x.SimilarityPercent,
                codeLength = string.IsNullOrEmpty(x.Code) ? 0 : x.Code.Length,
                codeHash = HashCodeText(x.Code),
                codeSample = SampleCode(x.Code),
                fullCode = x.Code,
                createdAtUtc = x.CreatedAt,
                submittedAtUtc = x.CreatedAt
            });

            var all = codeAttempts.Concat(imageAttempts).OrderByDescending(x => x.createdAtUtc).Take(150).ToList();
            var codeUserIds = await codeQuery.Where(x => x.UserId.HasValue && x.UserId.Value != Guid.Empty).Select(x => x.UserId!.Value).Distinct().ToListAsync(ct);
            var imageUserIds = await imageQuery.Where(x => x.UserId != Guid.Empty).Select(x => x.UserId).Distinct().ToListAsync(ct);
            var acceptedCodeUserIds = await codeQuery.Where(x => x.UserId.HasValue && x.UserId.Value != Guid.Empty && x.Status != null && x.Status.ToLower() == "accepted").Select(x => x.UserId!.Value).Distinct().ToListAsync(ct);
            var passedImageUserIds = await imageQuery.Where(x => x.UserId != Guid.Empty && x.Passed).Select(x => x.UserId).Distinct().ToListAsync(ct);
            var userIds = codeUserIds.Concat(imageUserIds).Distinct().ToArray();
            var successUserIds = acceptedCodeUserIds.Concat(passedImageUserIds).Distinct().ToArray();
            var languages = all
                .Where(x => !string.IsNullOrWhiteSpace(x.language))
                .GroupBy(x => x.language)
                .Select(g => new { label = g.Key, value = g.Count() })
                .OrderByDescending(x => x.value)
                .ToArray();

            return Microsoft.AspNetCore.Http.Results.Ok(new
            {
                assignmentId,
                codeAttempts = codeCount,
                passedCodeAttempts = passedCodeCount,
                pendingCodeAttempts = pendingCodeCount,
                imageAttempts = imageCount,
                passedImages = passedImageCount,
                uniqueUsers = userIds.Length,
                successUsers = successUserIds.Length,
                userIds,
                languages,
                dailyAttempts,
                recentAttempts = all
            });
        });

        app.MapGet("/api/internal/solutions/analytics/summary", async (DateTimeOffset? fromUtc, DateTimeOffset? toUtc, int days, SolutionsDbContext db, IConfiguration cfg, IHttpClientFactory httpFactory, CancellationToken ct) =>
        {
            static bool IsAccepted(string? status) => string.Equals(status, "Accepted", StringComparison.OrdinalIgnoreCase);
            static double Percent(int num, int den) => den <= 0 ? 0 : System.Math.Round(num * 100.0 / den, 1);

            days = System.Math.Clamp(days <= 0 ? 30 : days, 1, 365);
            var to = toUtc ?? DateTimeOffset.UtcNow;
            var from = fromUtc ?? to.AddDays(-days);

            // A statistics query must not materialize Code or ResultJson for
            // every submission in the date range. Large historical judge
            // results can be many megabytes each.
            var (codeRows, imageRows) = await LocalDatabaseRead.ReadAsync(db, cfg, async token =>
            {
                var codeRowsRow = await db.Submissions.AsNoTracking()
                    .Where(x => x.AssignmentId != Guid.Empty && x.CreatedAt >= from && x.CreatedAt <= to)
                    .Select(x => new { x.AssignmentId, x.UserId, x.Language, x.Status,
                        x.Score, x.CreatedAt })
                    .ToListAsync(token);
                var imageRowsRow = await db.ImageSolutions.AsNoTracking()
                    .Where(x => x.CreatedAt >= from && x.CreatedAt <= to)
                    .Select(x => new { x.AssignmentId, x.UserId, x.Language,
                        x.Passed, x.SimilarityPercent, x.CreatedAt })
                    .ToListAsync(token);

                return (codeRowsRow, imageRowsRow);
            }, ct);

            var attempts = codeRows.Select(x => new SolutionAnalyticsAttemptRow
                {
                    AssignmentId = x.AssignmentId,
                    UserId = x.UserId,
                    Kind = "code",
                    Language = x.Language,
                    Passed = IsAccepted(x.Status),
                    Score = x.Score,
                    CreatedAt = x.CreatedAt,
                })
                .Concat(imageRows.Select(x => new SolutionAnalyticsAttemptRow
                {
                    AssignmentId = x.AssignmentId,
                    UserId = x.UserId == Guid.Empty ? (Guid?)null : x.UserId,
                    Kind = "image",
                    Language = x.Language,
                    Passed = x.Passed,
                    Score = x.SimilarityPercent,
                    CreatedAt = x.CreatedAt,
                }))
                .ToList();

            var metadata = await LoadAssignmentMetadataAsync(attempts.Select(x => x.AssignmentId), cfg, httpFactory, ct);

            List<object> DayPoints(IEnumerable<SolutionAnalyticsAttemptRow> rows, Func<IEnumerable<SolutionAnalyticsAttemptRow>, double> selector)
            {
                var byDay = rows.GroupBy(x => x.CreatedAt.UtcDateTime.Date).ToDictionary(x => x.Key, x => x.AsEnumerable());
                var start = DateTime.UtcNow.Date.AddDays(-(days - 1));
                return Enumerable.Range(0, days).Select(i =>
                {
                    var day = start.AddDays(i);
                    var value = byDay.TryGetValue(day, out var vals) ? selector(vals) : 0;
                    return (object)new { label = day.ToString("dd.MM"), date = day.ToString("yyyy-MM-dd"), value = System.Math.Round(value, 1), count = System.Math.Round(value, 1) };
                }).ToList();
            }

            var assignmentRows = attempts.GroupBy(x => x.AssignmentId).Select(g =>
            {
                metadata.TryGetValue(g.Key, out var meta);
                var total = g.Count();
                var passed = g.Count(x => x.Passed);
                var uniqueUsers = g.Where(x => x.UserId.HasValue).Select(x => x.UserId!.Value).Distinct().Count();
                var successUsers = g.Where(x => x.Passed && x.UserId.HasValue).Select(x => x.UserId!.Value).Distinct().Count();
                return new
                {
                    assignmentId = g.Key,
                    title = meta?.Title ?? "Задание без названия",
                    courseId = meta?.CourseId,
                    courseTitle = meta?.CourseTitle,
                    type = g.Any(x => x.Kind == "image") ? "image" : "code",
                    rating = meta?.Rating ?? 0,
                    attempts = total,
                    passed,
                    failed = total - passed,
                    uniqueUsers,
                    stuckUsers = System.Math.Max(0, uniqueUsers - successUsers),
                    successRate = Percent(passed, total),
                    value = total,
                };
            }).ToList();

            var totalAttempts = attempts.Count;
            var passedAttempts = attempts.Count(x => x.Passed);

            return Microsoft.AspNetCore.Http.Results.Ok(new
            {
                totals = new
                {
                    totalAttempts,
                    passedAttempts,
                    failedAttempts = totalAttempts - passedAttempts,
                    successRate = Percent(passedAttempts, totalAttempts),
                    codeAttempts = attempts.Count(x => x.Kind == "code"),
                    testAttempts = 0,
                    imageAttempts = attempts.Count(x => x.Kind == "image"),
                    mathAttempts = 0,
                    avgTestScore = 0,
                },
                attemptsByDay = DayPoints(attempts, g => g.Count()),
                successByDay = DayPoints(attempts.Where(x => x.Passed), g => g.Count()),
                failureByDay = DayPoints(attempts.Where(x => !x.Passed), g => g.Count()),
                types = attempts.GroupBy(x => x.Kind).Select(g => new { label = g.Key, value = g.Count() }).OrderByDescending(x => x.value).ToList(),
                languages = attempts.Where(x => !string.IsNullOrWhiteSpace(x.Language)).GroupBy(x => x.Language).Select(g => new { label = g.Key, value = g.Count() }).OrderByDescending(x => x.value).Take(12).ToList(),
                topAssignments = assignmentRows.OrderByDescending(x => x.attempts).Take(20).ToList(),
                hardAssignments = assignmentRows.Where(x => x.attempts >= 2).OrderBy(x => x.successRate).ThenByDescending(x => x.failed).ThenByDescending(x => x.attempts).Take(20).ToList(),
            });
        });

        app.MapPost("/api/internal/users/{userId:guid}/solved-assignments", async (Guid userId, SolvedAssignmentsRequest request, SolutionsDbContext db, IConfiguration cfg, bool? displayOnly, CancellationToken ct) =>
        {
            var ids = (request.AssignmentIds ?? Array.Empty<Guid>())
                .Where(x => x != Guid.Empty)
                .Distinct()
                .Take(2000)
                .ToArray();

            TaskForgeDebugTrace.Map("SOLVED_SERVICE_BEGIN",
                ("user", userId),
                ("requestedCount", ids.Length),
                ("requestedAssignmentIds", TaskForgeDebugTrace.MapList(ids)));

            if (ids.Length == 0)
            {
                TaskForgeDebugTrace.Map("SOLVED_SERVICE_END", ("user", userId), ("solvedCount", 0), ("solvedAssignmentIds", "-"));
                return Microsoft.AspNetCore.Http.Results.Ok(new SolvedAssignmentsResponse(userId, Array.Empty<Guid>()));
            }

            var solved = await LocalDatabaseRead.ReadAsync(db, cfg, token => db.Submissions.AsNoTracking()
                .Where(x => x.UserId == userId && ids.Contains(x.AssignmentId) && x.Status == "Accepted")
                .Select(x => x.AssignmentId)
                .Union(db.ImageSolutions.AsNoTracking()
                    .Where(x => x.UserId == userId && ids.Contains(x.AssignmentId) && x.Passed)
                    .Select(x => x.AssignmentId))
                .Union(db.TaskAttempts.AsNoTracking()
                    .Where(x => x.UserId == userId && ids.Contains(x.TaskAssignmentId) && x.Passed && x.SubmittedAt != null)
                    .Select(x => x.TaskAssignmentId)).ToArrayAsync(token), ct, displayOnly == true);
            TaskForgeDebugTrace.Map("SOLVED_SERVICE_END",
                ("user", userId), ("solvedCount", solved.Length),
                ("solvedAssignmentIds", TaskForgeDebugTrace.MapList(solved)));
            return Microsoft.AspNetCore.Http.Results.Ok(new SolvedAssignmentsResponse(userId, solved));
        });

        app.MapGet("/api/internal/users/{userId:guid}/public-statistics", async (
            Guid userId, SolutionsDbContext db, IDistributedCache cache, IConfiguration cfg, ILoggerFactory logs, CancellationToken ct) =>
        {
            if (userId == Guid.Empty) return Microsoft.AspNetCore.Http.Results.BadRequest();
            var statistics = LocalDatabaseRead.Enabled(cfg)
                ? await LocalDatabaseRead.ReadAsync(db, cfg, token => UserPublicStatisticsService.LoadAsync(db, userId, token), ct)
                : await TaskForgeCache.GetOrSetAsync(
                cache, cfg, logs.CreateLogger("TaskForge.PublicStatistics"),
                TaskForgeCache.Key("public-user-statistics:v2", userId), TimeSpan.FromSeconds(60),
                token => TaskForge.Solutions.Api.Services.Results.UserPublicStatisticsService.LoadAsync(db, userId, token), ct);
            return statistics == null
                ? (IResult)Microsoft.AspNetCore.Http.Results.Json(new { code = "RATING_PROJECTION_BUILDING" }, statusCode: 503)
                : Microsoft.AspNetCore.Http.Results.Ok(statistics);
        });

        app.MapGet("/api/internal/users/{userId:guid}/activity-summary", async (Guid userId, SolutionsDbContext db, IConfiguration cfg, IHttpClientFactory httpFactory, CancellationToken ct) =>
        {
            var (sqlSolutions, codeSolutions, imageSolutions, codeSolvedIds, sqlSolvedIds, imageSolvedIds) = await LocalDatabaseRead.ReadAsync(db, cfg, async token =>
            {
                var sqlSolutionsRow = await db.Submissions.AsNoTracking()
                    .CountAsync(x => x.UserId == userId
                        && ((x.Language == "sql" || x.Language == "SQL" || x.Language == "Sql") || x.SqlSpecVersionId != null || x.SqlEngineProfileId != null), token);
                var codeSolutionsRow = await db.Submissions.AsNoTracking()
                    .CountAsync(x => x.UserId == userId && x.AssignmentId != Guid.Empty
                        && (x.Language != "sql" && x.Language != "SQL" && x.Language != "Sql") && x.SqlSpecVersionId == null && x.SqlEngineProfileId == null, token);
                var imageSolutionsRow = await db.ImageSolutions.AsNoTracking()
                    .CountAsync(x => x.UserId == userId, token);

                var codeSolvedIdsRow = await db.Submissions.AsNoTracking()
                    .Where(x => x.UserId == userId && x.Status == "Accepted" && x.AssignmentId != Guid.Empty
                        && (x.Language != "sql" && x.Language != "SQL" && x.Language != "Sql") && x.SqlSpecVersionId == null && x.SqlEngineProfileId == null)
                    .Select(x => x.AssignmentId)
                    .Distinct()
                    .ToListAsync(token);
                var sqlSolvedIdsRow = await db.Submissions.AsNoTracking()
                    .Where(x => x.UserId == userId && x.Status == "Accepted" && x.AssignmentId != Guid.Empty
                        && ((x.Language == "sql" || x.Language == "SQL" || x.Language == "Sql") || x.SqlSpecVersionId != null || x.SqlEngineProfileId != null))
                    .Select(x => x.AssignmentId)
                    .Distinct()
                    .ToListAsync(token);
                var imageSolvedIdsRow = await db.ImageSolutions.AsNoTracking()
                    .Where(x => x.UserId == userId && x.Passed && x.AssignmentId != Guid.Empty)
                    .Select(x => x.AssignmentId)
                    .Distinct()
                    .ToListAsync(token);

                return (sqlSolutionsRow, codeSolutionsRow, imageSolutionsRow, codeSolvedIdsRow, sqlSolvedIdsRow, imageSolvedIdsRow);
            }, ct);

            var solvedIds = codeSolvedIds.Concat(sqlSolvedIds).Concat(imageSolvedIds).Distinct().ToArray();
            var metadata = await LoadAssignmentMetadataAsync(solvedIds, cfg, httpFactory, ct, requireRatingSources: true, displayOnly: true);
            var validSolvedIds = solvedIds.Where(metadata.ContainsKey).ToArray();
            var score = validSolvedIds.Sum(id => MetadataRating(metadata, id));
            return Microsoft.AspNetCore.Http.Results.Ok(new
            {
                solvedAssignments = validSolvedIds.Length,
                totalAttempts = codeSolutions + sqlSolutions + imageSolutions,
                codeSolutions,
                sqlSolutions,
                imageSolutions,
                testAttempts = 0,
                mathAttempts = 0,
                score,
                rating = score
            });
        });



        app.MapPost("/api/internal/rating/dirty-users", async (RatingDirtyUsersRequest request, SolutionsDbContext db, CancellationToken ct) =>
        {
            var ids = (request.UserIds ?? Array.Empty<Guid>())
                .Where(x => x != Guid.Empty)
                .Distinct()
                .Take(5000)
                .ToArray();
            await MarkRatingDirtyAsync(db, ids, request.Reason ?? "external-change", request.AssignmentId, ct);
            await db.SaveChangesAsync(ct);
            return Microsoft.AspNetCore.Http.Results.Ok(new { marked = ids.Length });
        });

        app.MapPost("/api/internal/rating/assignments/{assignmentId:guid}/dirty-users", async (Guid assignmentId, RatingDirtyUsersRequest request, SolutionsDbContext db, CancellationToken ct) =>
        {
            var explicitIds = (request.UserIds ?? Array.Empty<Guid>())
                .Where(x => x != Guid.Empty)
                .Distinct();

            var codeUserIds = await db.Submissions.AsNoTracking()
                .Where(x => x.AssignmentId == assignmentId && x.UserId.HasValue)
                .Select(x => x.UserId!.Value)
                .ToListAsync(ct);
            var imageUserIds = await db.ImageSolutions.AsNoTracking()
                .Where(x => x.AssignmentId == assignmentId)
                .Select(x => x.UserId)
                .ToListAsync(ct);

            var taskUserIds = await db.TaskAttempts.AsNoTracking()
                .Where(x => x.TaskAssignmentId == assignmentId)
                .Select(x => x.UserId).Distinct().ToListAsync(ct);

            var ids = explicitIds
                .Concat(codeUserIds)
                .Concat(imageUserIds)
                .Concat(taskUserIds)
                .Where(x => x != Guid.Empty)
                .Distinct()
                .Take(5000)
                .ToArray();

            await MarkRatingDirtyAsync(db, ids, request.Reason ?? "assignment-change", assignmentId, ct);
            await db.SaveChangesAsync(ct);
            return Microsoft.AspNetCore.Http.Results.Ok(new { assignmentId, marked = ids.Length });
        });


        return app;
    }

    private static bool[] ReadLiveTestStatuses(JsonElement? result)
    {
        if (!result.HasValue || result.Value.ValueKind != JsonValueKind.Object) return [];
        foreach (var name in new[] { "results", "cases", "testCases" })
            if (result.Value.TryGetProperty(name, out var values) && values.ValueKind == JsonValueKind.Array)
                return values.EnumerateArray().Take(512).Select(IsPassedResult).ToArray();
        return [];
    }

    private static string QueueWorkerLabel(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "unknown-pre-upgrade-worker";
        if (value.Length > 120 || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.' or ':' or '/')))
            return "invalid-worker-label";
        return value;
    }

    private sealed class SolutionAnalyticsAttemptRow
    {
        public Guid AssignmentId { get; set; }
        public Guid? UserId { get; set; }
        public string Kind { get; set; } = "code";
        public string? Language { get; set; }
        public bool Passed { get; set; }
        public int Score { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
    }

}

internal sealed record AdminDirectoryRatingRequest(Guid[]? UserIds, bool All);
