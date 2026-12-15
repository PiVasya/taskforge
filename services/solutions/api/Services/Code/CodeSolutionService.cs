using TaskForge.Solutions.Api.Services.Energy;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TaskForge.Realtime;
using TaskForge.Solutions.Api.Contracts;
using TaskForge.Solutions.Api.Data;
using TaskForge.Solutions.Api.Domain;
using TaskForge.Solutions.Api.Services.Results;
using static TaskForge.Solutions.Api.Services.Access.SolutionsApiAccessService;
using static TaskForge.Solutions.Api.Services.Common.SolutionsApiCommonService;
using static TaskForge.Solutions.Api.Services.Mapping.SolutionsApiMappingService;
using static TaskForge.Solutions.Api.Services.Results.SolutionsApiResultsService;
using static TaskForge.Solutions.Api.Services.Serialization.SolutionsApiSerializationService;
using static TaskForge.Solutions.Api.Services.Testing.SolutionsApiTestingService;

namespace TaskForge.Solutions.Api.Services.Code;

internal static class CodeSolutionService
{
    internal static async Task<SolutionSubmission?> ReadResultAsync(SolutionsDbContext db, Guid id, Guid userId,
        int waitMilliseconds, SubmissionCompletionSignal notifications, CancellationToken ct)
    {
        var budget = TimeSpan.FromMilliseconds(Math.Clamp(waitMilliseconds, 0, 20_000));
        var started = Stopwatch.GetTimestamp();
        using var observation = notifications.Observe(id);
        while (true)
        {
            var row = await db.Submissions.AsNoTracking().FirstOrDefaultAsync(
                x => x.Id == id && x.AssignmentId != Guid.Empty && x.SqlSpecVersionId == null, ct);
            // Authorization remains in the endpoint; foreign rows never wait.
            if (row is null || row.UserId != userId || !IsPendingVerdict(row.Status)) return row;
            var remaining = budget - Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero) return row;
            await TaskForgeLatency.MeasureAsync("wait", "code.result", () => observation.WaitAsync(
                remaining < notifications.RecoveryInterval ? remaining : notifications.RecoveryInterval, ct));
        }
    }

    internal static async Task<IResult> SubmitAsync(
        Guid assignmentId,
        SubmitRequest request,
        HttpContext http,
        IConfiguration cfg,
        SolutionsDbContext db,
        IHttpClientFactory httpFactory,
        CancellationToken ct)
    {
        var queueLogger = http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("TaskForge.CodeQueue");
        if (CheckUserRateLimit(http, cfg, "solution-submit") is { } limited) return limited;
        var userId = CurrentUserId(http, cfg);
        if (userId == null) return Unauthorized();
        var unlimitedTaskEnergy = HasUnlimitedTaskEnergy(http, cfg);
        var canRevealHidden = IsEditor(http, cfg);

        var language = NormalizeLanguage(request.Language) ?? "csharp";
        var code = request.Code ?? string.Empty;
        if (string.IsNullOrWhiteSpace(code))
            return Problem(400, "SOLUTION_CODE_REQUIRED", "solutions.validation", "Нельзя отправить пустое решение.");

        var contract = await LoadCodeSolutionContractAsync(assignmentId, userId.Value, cfg, httpFactory, ct);
        if (contract is null)
        {
            if (!canRevealHidden)
                return Microsoft.AspNetCore.Http.Results.NotFound(new { message = "Задание не найдено.", code = "ASSIGNMENT_NOT_FOUND" });
            return Problem(503, "TASKS_CONTRACT_UNAVAILABLE", "solutions.tasks-contract", "Не удалось получить контракт code-задания из tasks-api.");
        }
        if (!canRevealHidden && !contract.CanSubmit)
            return Microsoft.AspNetCore.Http.Results.NotFound(new { message = "Задание не найдено.", code = "ASSIGNMENT_NOT_FOUND" });

        var spec = contract.Spec;
        if (!string.Equals(spec.Type, "code-test", StringComparison.OrdinalIgnoreCase))
            return Problem(409, "ASSIGNMENT_TYPE_MISMATCH", "solutions.validation", "Code solution можно отправить только для code-test задания.");

        var sub = new SolutionSubmission
        {
            AssignmentId = assignmentId,
            UserId = userId,
            Language = language,
            Code = code,
            Status = "Preparing",
            Score = 0,
            ResultJson = JsonSerializer.Serialize(new { verdict = "Preparing", message = "Решение принято и готовится к проверке." }, JsonOptions())
        };
        void RecordCreated()
        {
            queueLogger.LogInformation("[TFQUEUE] SUBMISSION_CREATED submission={SubmissionId} assignment={AssignmentId} language={Language} status={Status} createdAt={CreatedAt:O}",
                sub.Id, assignmentId, language, sub.Status, sub.CreatedAt);
            TaskForgeDebugTrace.Map("SUBMISSION_CREATED",
                ("submission", sub.Id), ("user", userId.Value), ("assignment", assignmentId),
                ("language", language), ("codeHash", TaskForgeDebugTrace.Fingerprint(code)),
                ("codeLength", code.Length), ("status", sub.Status));
        }

        if (!IsAllowedLanguage(language, spec))
        {
            queueLogger.LogInformation("[TFQUEUE] SUBMISSION_LOCAL_VERDICT submission={SubmissionId} reason=language_not_allowed language={Language}",
                sub.Id, language);
            ApplyLocalVerdict(sub, new JudgeRunResult(
                "LanguageNotAllowed", 0, false, false,
                $"Язык {language} не разрешён для этого задания.",
                null,
                CloneJson(JsonSerializer.Serialize(new { language, allowedLanguages = EffectiveAllowedLanguages(spec) }, JsonOptions())),
                false));
            db.Submissions.Add(sub);
            await db.SaveChangesAsync(ct);
            RecordCreated();
            return Microsoft.AspNetCore.Http.Results.Ok(ToSubmitDto(sub, canRevealHidden));
        }

        var tests = ExtractTests(spec);
        if (tests.Length == 0)
        {
            queueLogger.LogWarning("[TFQUEUE] SUBMISSION_LOCAL_VERDICT submission={SubmissionId} reason=no_tests language={Language}",
                sub.Id, language);
            ApplyLocalVerdict(sub, new JudgeRunResult(
                "NoTestsConfigured", 0, false, false,
                "Для задания не настроены тесты, поэтому решение не может быть зачтено автоматически.",
                null, null, false));
            db.Submissions.Add(sub);
            await db.SaveChangesAsync(ct);
            RecordCreated();
            return Microsoft.AspNetCore.Http.Results.Ok(ToSubmitDto(sub, canRevealHidden));
        }

        var energy = http.RequestServices.GetRequiredService<NodeTopEnergy>();
        TaskEnergyReceipt? receipt = null;
        // Admission and outbox remain atomic in Solutions DB. Node Redis has a
        // separate receipt; compensate a confirmed rollback, never an unknown COMMIT.
        await using (var admission = await db.Database.BeginTransactionAsync(ct))
        {
            if (!unlimitedTaskEnergy)
            {
                var reserved = await energy.ReserveTaskAsync(userId.Value, sub.Id, "submission", 1, cfg, ct);
                var quotaResult = reserved.Result;
                receipt = reserved.Receipt;
                WriteQuotaHeaders(http.Response, quotaResult.quota);
                if (!quotaResult.consumed) return QuotaExceeded(quotaResult.quota);
            }
            db.Submissions.Add(sub);
            await NodeTopEnergy.CommitAdmissionAsync(db, admission, energy, receipt, cfg, queueLogger, ct);
        }
        RecordCreated();

        var enqueueStarted = Stopwatch.GetTimestamp();
        queueLogger.LogInformation("[TFQUEUE] ENQUEUE_START submission={SubmissionId} assignment={AssignmentId} language={Language} testCount={TestCount}",
            sub.Id, assignmentId, language, tests.Length);
        var enqueue = await EnqueueExecutionJobAsync(sub.Id, assignmentId, userId.Value, language, code, request.Input, tests, spec, cfg, httpFactory, ct);
        queueLogger.LogInformation("[TFQUEUE] ENQUEUE_RESULT submission={SubmissionId} job={JobId} created={Created} durationMs={DurationMs:F1}",
            sub.Id, enqueue.JobId, enqueue.Created, Stopwatch.GetElapsedTime(enqueueStarted).TotalMilliseconds);
        TaskForgeDebugTrace.Map("SUBMISSION_ENQUEUE",
            ("submission", sub.Id),
            ("user", userId.Value),
            ("assignment", assignmentId),
            ("created", enqueue.Created),
            ("executionJob", enqueue.JobId),
            ("message", enqueue.Message));
        if (!enqueue.Created)
        {
            queueLogger.LogWarning("[TFQUEUE] ENQUEUE_FAILED submission={SubmissionId} assignment={AssignmentId} durationMs={DurationMs:F1} outcome={Outcome}",
                sub.Id, assignmentId, Stopwatch.GetElapsedTime(enqueueStarted).TotalMilliseconds, enqueue.Message);
            var unavailableResult = new JudgeRunResult(
                "JudgeUnavailable", 0, false, false,
                enqueue.Message ?? "Execution pipeline временно недоступен.",
                null, enqueue.Raw, false);
            // The execution API can accept a job but lose the enqueue response.
            // Never overwrite a real verdict that arrived before the timeout.
            var fallback = new SolutionSubmission();
            ApplyLocalVerdict(fallback, unavailableResult);
            await using (var feedTransaction = await db.Database.BeginTransactionAsync(ct))
            {
                var replaced = await db.Submissions.Where(x => x.Id == sub.Id && x.Status == "Preparing")
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.Status, fallback.Status)
                        .SetProperty(x => x.Score, fallback.Score)
                        .SetProperty(x => x.ResultJson, fallback.ResultJson), ct);
                // ExecuteUpdate bypasses SaveChanges and its atomic outbox hook.
                // Emit the terminal event explicitly in the same transaction.
                if (replaced > 0)
                {
                    db.AdminSolutionFeedEvents.Add(new AdminSolutionFeedEntry
                    {
                        Kind = "code", ItemId = sub.Id, UserId = userId.Value,
                        AssignmentId = assignmentId, Status = fallback.Status, Score = fallback.Score
                    });
                    await db.SaveChangesAsync(ct);
                }
                await feedTransaction.CommitAsync(ct);
            }
            db.Entry(sub).State = EntityState.Detached;
            var latest = await db.Submissions.AsNoTracking().SingleAsync(x => x.Id == sub.Id, ct);
            var resolved = await TaskEnergyResultRecovery.ObserveAsync(energy, latest.Id, latest.UserId, latest.Status, cfg, queueLogger, ct);
            if (resolved is not null) WriteQuotaHeaders(http.Response, resolved);
            return Microsoft.AspNetCore.Http.Results.Ok(ToSubmitDto(latest, canRevealHidden));
        }

        var queuedPayload = JsonSerializer.Serialize(new
        {
            verdict = "Queued",
            status = "Queued",
            pending = true,
            executionJobId = enqueue.JobId,
            message = "Решение поставлено в очередь проверки. Результат появится после обработки execution-worker."
        }, JsonOptions());
        // The worker may publish its terminal verdict immediately after enqueue.
        // A tracked entity SaveChanges here would overwrite that verdict with Queued.
        var pendingChanged = await db.Submissions.Where(x => x.Id == sub.Id && x.Status == "Preparing")
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Status, "Queued")
                .SetProperty(x => x.Score, 0)
                .SetProperty(x => x.ResultJson, queuedPayload), ct);
        queueLogger.LogInformation("[TFQUEUE] SUBMISSION_QUEUED submission={SubmissionId} job={JobId} changed={Changed} alreadyTerminal={AlreadyTerminal}",
            sub.Id, enqueue.JobId, pendingChanged, pendingChanged == 0);
        db.Entry(sub).State = EntityState.Detached;

        var waitStarted = Stopwatch.GetTimestamp();
        var final = await WaitForTerminalSubmissionAsync(db, sub.Id, cfg,
            http.RequestServices.GetRequiredService<SubmissionCompletionSignal>(), ct);
        var returned = final ?? await db.Submissions.AsNoTracking().SingleAsync(x => x.Id == sub.Id, ct);
        queueLogger.LogInformation("[TFQUEUE] SUBMISSION_RETURN submission={SubmissionId} job={JobId} status={Status} score={Score} terminal={Terminal} waitedMs={WaitedMs:F1} ageSec={AgeSec}",
            sub.Id, enqueue.JobId, returned.Status, returned.Score, IsTerminalVerdict(returned.Status),
            Stopwatch.GetElapsedTime(waitStarted).TotalMilliseconds, Math.Max(0, (long)(DateTimeOffset.UtcNow - returned.CreatedAt).TotalSeconds));
        TaskForgeDebugTrace.Map("SUBMISSION_RETURN",
            ("submission", sub.Id),
            ("user", userId.Value),
            ("assignment", assignmentId),
            ("status", returned.Status),
            ("score", returned.Score),
            ("terminalObserved", IsTerminalVerdict(final?.Status)));
        var completedQuota = await TaskEnergyResultRecovery.ObserveAsync(energy, returned.Id, returned.UserId, returned.Status, cfg, queueLogger, ct);
        if (completedQuota is not null) WriteQuotaHeaders(http.Response, completedQuota);
        return Microsoft.AspNetCore.Http.Results.Ok(ToSubmitDto(returned, canRevealHidden));
    }
}
