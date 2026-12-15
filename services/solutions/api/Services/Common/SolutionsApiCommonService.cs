using TaskForge.Solutions.Api.Services.Energy;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using TaskForge.Solutions.Api.Data;
using TaskForge.Solutions.Api.Domain;
using TaskForge.Solutions.Api.Services.Results;

using TaskForge.Solutions.Api.Contracts;
using static TaskForge.Solutions.Api.Services.Access.SolutionsApiAccessService;
using static TaskForge.Solutions.Api.Services.Image.SolutionsApiImageService;
using static TaskForge.Solutions.Api.Services.Mapping.SolutionsApiMappingService;
using static TaskForge.Solutions.Api.Services.Results.SolutionsApiResultsService;
using static TaskForge.Solutions.Api.Services.Serialization.SolutionsApiSerializationService;
using static TaskForge.Solutions.Api.Services.Testing.SolutionsApiTestingService;

namespace TaskForge.Solutions.Api.Services.Common;

internal static class SolutionsApiCommonService
{
    internal static IResult? CheckUserRateLimit(HttpContext http, IConfiguration cfg, string bucket)
    {
        if (HasUnlimitedTaskRateLimit(http, cfg))
        {
            http.Response.Headers["X-TaskForge-AI-Task-Rate-Unlimited"] = "true";
            return null;
        }

        var userId = http.User?.FindFirstValue(ClaimTypes.NameIdentifier) ?? http.User?.FindFirstValue("sub") ?? "anonymous";
        var ip = http.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var key = $"{bucket}:{userId}:{ip}";
        var multiplier = IsAiAccount(http, cfg)
            ? System.Math.Clamp(cfg.GetValue("AiAccounts:TaskRateLimitMultiplier", 20), 1, 100)
            : 1;
        if (multiplier > 1) http.Response.Headers["X-TaskForge-AI-Rate-Multiplier"] = multiplier.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (TaskForgeApiRateLimiters.Allow(bucket, key, multiplier)) return null;
        return Microsoft.AspNetCore.Http.Results.Json(new { message = "Слишком много запросов. Подождите немного и попробуйте снова.", code = "RATE_LIMITED" }, statusCode: StatusCodes.Status429TooManyRequests);
    }

    internal static async Task<EnqueueResult> EnqueueExecutionJobAsync(Guid submissionId, Guid assignmentId, Guid userId, string language, string code, string? input, JsonElement[] tests, JudgeSpec? spec, IConfiguration cfg, IHttpClientFactory httpFactory, CancellationToken ct)
    {
        var baseUrl = ServiceUrl(cfg, "ExecutionApi", "http://execution-api:8080");
        var client = httpFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(System.Math.Clamp(cfg.GetValue("Judge:EnqueueTimeoutSeconds", 10), 2, 60));

        var payload = new CreateExecutionJobRequest(
            submissionId,
            assignmentId,
            userId,
            language,
            code,
            input,
            tests,
            null,
            null,
            null,
            spec?.CodeForbiddenCalls,
            spec?.CodeRequiredCalls);

        using var msg = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/internal/execution/jobs")
        {
            Content = JsonContent.Create(payload, options: JsonOptions())
        };
        AddInternalKey(msg, cfg);

        try
        {
            using var resp = await TaskForgeLatency.MeasureAsync("http.send", "send", () => client.SendAsync(msg, ct));
            var text = await TaskForgeLatency.MeasureAsync("http.read", "content", () => resp.Content.ReadAsStringAsync(ct));
            if (!resp.IsSuccessStatusCode)
            {
                return new EnqueueResult(false, null, $"Execution API не принял задачу проверки: {(int)resp.StatusCode}.", CloneJson(text));
            }

            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(text) ? "{}" : text);
            var root = doc.RootElement.Clone();
            var jobId = TryReadGuid(root, "id") ?? (root.TryGetProperty("job", out var job) ? TryReadGuid(job, "id") : null);
            return new EnqueueResult(true, jobId, "Задача проверки создана.", root);
        }
        catch (Exception ex)
        {
            return new EnqueueResult(false, null, "Execution pipeline временно недоступен.", CloneJson(JsonSerializer.Serialize(new { error = ex.Message }, JsonOptions())));
        }
    }

    internal static async Task<SolutionSubmission?> WaitForTerminalSubmissionAsync(SolutionsDbContext db, Guid submissionId, IConfiguration cfg,
        SubmissionCompletionSignal notifications, CancellationToken ct)
    {
        var timeoutMs = System.Math.Clamp(cfg.GetValue("Judge:SubmitWaitMilliseconds", 18000), 0, 60000);
        if (timeoutMs <= 0) return null;

        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var budget = TimeSpan.FromMilliseconds(timeoutMs);
        using var observation = notifications.Observe(submissionId);
        while (System.Diagnostics.Stopwatch.GetElapsedTime(started) < budget && !ct.IsCancellationRequested)
        {
            var row = await db.Submissions.AsNoTracking().FirstOrDefaultAsync(x => x.Id == submissionId, ct);
            if (row == null) return null;
            if (IsTerminalVerdict(row.Status))
            {
                return row;
            }

            var remaining = budget - System.Diagnostics.Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero) break;
            await TaskForgeLatency.MeasureAsync("wait", "code.result", () =>
                observation.WaitAsync(remaining < notifications.RecoveryInterval ? remaining : notifications.RecoveryInterval, ct));
        }

        return await db.Submissions.AsNoTracking().FirstOrDefaultAsync(x => x.Id == submissionId, ct);
    }

    internal static string[] EffectiveAllowedLanguages(JudgeSpec spec)
    {
        var values = spec.AllowedLanguages ?? [];
        var list = values.Select(NormalizeLanguage).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (list.Length > 0) return list;
        var fallback = NormalizeLanguage(spec.Language) ?? "csharp";
        return [fallback];
    }

    internal static bool IsAllowedLanguage(string language, JudgeSpec spec)
        => EffectiveAllowedLanguages(spec).Contains(language, StringComparer.OrdinalIgnoreCase);

    internal static bool IsPassedResult(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return false;
        if (item.TryGetProperty("passed", out var passed) && passed.ValueKind is JsonValueKind.True or JsonValueKind.False) return passed.GetBoolean();
        if (item.TryGetProperty("status", out var status))
        {
            var value = NormalizeStatusKey(status.ToString());
            return value is "ok" or "accepted" or "passed" or "success";
        }
        return false;
    }

    internal static bool IsCompileErrorResult(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return false;
        if (item.TryGetProperty("status", out var status) && string.Equals(status.ToString(), "compile_error", StringComparison.OrdinalIgnoreCase)) return true;
        if (item.TryGetProperty("compileStderr", out var compileStderr) && !string.IsNullOrWhiteSpace(compileStderr.ToString())) return true;
        return false;
    }

    internal static bool IsCompileErrorRoot(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return false;
        if (root.TryGetProperty("status", out var status))
        {
            var value = status.ToString();
            if (string.Equals(value, "compile_error", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "compilation_error", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "compileerror", StringComparison.OrdinalIgnoreCase)) return true;
        }
        if (root.TryGetProperty("compileStderr", out var compileStderr) && !string.IsNullOrWhiteSpace(compileStderr.ToString())) return true;
        if (root.TryGetProperty("stderr", out var stderr) && root.TryGetProperty("exitCode", out var exitCode) && exitCode.ValueKind == JsonValueKind.Number && exitCode.GetInt32() != 0 && !string.IsNullOrWhiteSpace(stderr.ToString())) return true;
        return false;
    }

    internal static string ServiceUrl(IConfiguration cfg, string name, string fallback)
    {
        return (cfg[$"Services:{name}"] ?? cfg[$"ServiceUrls:{name}"] ?? fallback).TrimEnd('/');
    }

    internal static void AddInternalKey(HttpRequestMessage msg, IConfiguration cfg)
    {
        var key = cfg["InternalApi:Key"] ?? cfg["TaskForgeInternalApi:ApiKey"] ?? cfg["TaskForge:InternalKey"] ?? Environment.GetEnvironmentVariable("TASKFORGE_INTERNAL_KEY");
        if (!string.IsNullOrWhiteSpace(key)) msg.Headers.TryAddWithoutValidation("X-Internal-Key", key);
    }

    internal static async Task<T?> PostInternalAsync<T>(IHttpClientFactory httpFactory, IConfiguration cfg, string baseUrl, string path, object payload, CancellationToken ct)
    {
        try
        {
            var client = httpFactory.CreateClient();
            using var msg = new HttpRequestMessage(HttpMethod.Post, baseUrl.TrimEnd('/') + path)
            {
                Content = JsonContent.Create(payload, options: JsonOptions())
            };
            AddInternalKey(msg, cfg);
            using var resp = await TaskForgeLatency.MeasureAsync("http.send", "send", () => client.SendAsync(msg, ct));
            if (!resp.IsSuccessStatusCode) return default;
            return await TaskForgeLatency.MeasureAsync("http.read", "content", () => resp.Content.ReadFromJsonAsync<T>(JsonOptions(), ct));
        }
        catch
        {
            return default;
        }
    }

    internal static bool LooksLikeEmail(string value) => value.Contains('@') && value.Contains('.');

    internal static string UserSummaryHaystack(UserSummaryDto? user, Guid id) => NormalizeSearch($"{id} {user?.Login} {user?.MaskedEmail} {user?.DisplayName} {user?.FirstName} {user?.LastName}");

    internal static int Levenshtein(string a, string b, int maxDistance = int.MaxValue)
    {
        if (a == b) return 0;
        if (a.Length == 0) return b.Length;
        if (b.Length == 0) return a.Length;
        // Admin search only accepts distances up to four. Do not spend O(n*m)
        // CPU on very different names or attacker-controlled long strings.
        var bounded = maxDistance != int.MaxValue;
        if (bounded && System.Math.Abs(a.Length - b.Length) > maxDistance)
            return maxDistance + 1;
        var infinity = bounded ? maxDistance + 1 : int.MaxValue;
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) prev[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            if (bounded) Array.Fill(cur, infinity);
            cur[0] = i;
            var lower = bounded ? System.Math.Max(1, i - maxDistance) : 1;
            var upper = bounded ? System.Math.Min(b.Length, i + maxDistance) : b.Length;
            var rowMin = cur[0];
            for (var j = lower; j <= upper; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                cur[j] = System.Math.Min(System.Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
                rowMin = System.Math.Min(rowMin, cur[j]);
            }
            if (bounded && rowMin > maxDistance) return maxDistance + 1;
            (prev, cur) = (cur, prev);
        }
        return bounded && prev[b.Length] > maxDistance ? maxDistance + 1 : prev[b.Length];
    }

    internal static (int Capacity, TimeSpan Interval) QuotaPolicy(IConfiguration cfg, string bucket)
    {
        var normalized = string.Equals(bucket, "top", StringComparison.OrdinalIgnoreCase) ? "top" : "tasks";
        if (normalized == "top")
        {
            var capacity = System.Math.Clamp(cfg.GetValue("Quotas:Top:Capacity", 5), 1, 100);
            var seconds = System.Math.Clamp(cfg.GetValue("Quotas:Top:RefillSeconds", 1800), 1, 86400);
            return (capacity, TimeSpan.FromSeconds(seconds));
        }

        var taskCapacity = System.Math.Clamp(cfg.GetValue("Quotas:Tasks:Capacity", 10), 1, 1000);
        var taskSeconds = System.Math.Clamp(cfg.GetValue("Quotas:Tasks:RefillSeconds", 90), 1, 86400);
        return (taskCapacity, TimeSpan.FromSeconds(taskSeconds));
    }

    internal static QuotaView UnlimitedQuotaView(string bucket, int capacity)
    {
        var normalized = string.Equals(bucket, "top", StringComparison.OrdinalIgnoreCase) ? "top" : "tasks";
        return new QuotaView(normalized, capacity, capacity, 0, DateTimeOffset.UtcNow, true, true);
    }

    // The durable submission and admin feed commit together; the local Redis
    // debit is compensated on a confirmed rollback.
    internal static async Task<(bool Accepted, bool Conflict, QuotaView? Quota)> RecordCompilerLaunchAsync(
        SolutionsDbContext db, IConfiguration cfg, Guid sessionId, Guid userId,
        string language, string code, bool unlimited, CancellationToken ct, NodeTopEnergy energy, ILogger logger)
    {
        var policy = QuotaPolicy(cfg, "tasks");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Same immutable session ID is serialized across replicas; unrelated
        // users/sessions never contend on a durable quota row.
        var key = BitConverter.ToInt64(sessionId.ToByteArray(), 0);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({key})", ct);
        var existing = await db.Submissions.AsNoTracking().SingleOrDefaultAsync(x => x.Id == sessionId, ct);
        if (existing is not null)
        {
            if (!existing.IsCompilerLaunch() || existing.UserId != userId || existing.Language != language || existing.Code != code)
                return (false, true, null);
            var current = unlimited ? UnlimitedQuotaView("tasks", policy.Capacity) : await energy.TaskStatusAsync(userId, cfg, ct);
            await tx.CommitAsync(ct);
            return (true, false, current);
        }
        var reserved = unlimited ? null : await energy.ReserveTaskAsync(userId, sessionId, "submission", 1, cfg, ct);
        var quota = reserved?.Result ?? new QuotaMutationResult(true, UnlimitedQuotaView("tasks", policy.Capacity));
        if (!quota.consumed) return (false, false, quota.quota);
        db.Submissions.Add(new SolutionSubmission
        {
            Id = sessionId, UserId = userId, AssignmentId = Guid.Empty,
            ExecutionTarget = SolutionSubmission.CompilerExecutionTarget, Status = SolutionSubmission.CompilerLaunchStatus,
            Language = language, CreatedAt = DateTimeOffset.UtcNow, Code = code, Score = 0
        });
        await NodeTopEnergy.CommitAdmissionAsync(db, tx, energy, reserved?.Receipt, cfg, logger, ct);
        await TaskEnergyResultRecovery.ObserveAsync(energy, sessionId, userId, SolutionSubmission.CompilerLaunchStatus, cfg, logger, ct);
        return (true, false, quota.quota);
    }

    internal static void WriteQuotaHeaders(HttpResponse response, QuotaView quota)
    {
        response.Headers["X-Quota-Bucket"] = quota.bucket;
        response.Headers["X-Quota-Remaining"] = quota.remaining.ToString(System.Globalization.CultureInfo.InvariantCulture);
        response.Headers["X-Quota-Capacity"] = quota.capacity.ToString(System.Globalization.CultureInfo.InvariantCulture);
        response.Headers["X-Quota-Retry-After"] = quota.retryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        response.Headers["X-Quota-Next-Refill-At"] = quota.nextRefillAtUtc.ToString("O");
        if (!quota.allowed && quota.retryAfterSeconds > 0)
        {
            response.Headers.RetryAfter = quota.retryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    internal static IResult QuotaExceeded(QuotaView quota, string? message = null)
    {
        var text = message ?? (quota.bucket == "top"
            ? "Энергия рейтинга закончилась. Дождитесь восстановления заряда."
            : "Энергия для решения заданий закончилась. Дождитесь восстановления заряда.");
        return Microsoft.AspNetCore.Http.Results.Json(new
        {
            message = text,
            code = "QUOTA_EXHAUSTED",
            bucket = quota.bucket,
            remaining = quota.remaining,
            capacity = quota.capacity,
            retryAfterSeconds = quota.retryAfterSeconds,
            nextRefillAtUtc = quota.nextRefillAtUtc
        }, statusCode: StatusCodes.Status429TooManyRequests);
    }

    internal static IResult Unauthorized() => Microsoft.AspNetCore.Http.Results.Json(new { message = "Сессия истекла или вы не вошли в систему.", code = "AUTH_REQUIRED" }, statusCode: StatusCodes.Status401Unauthorized);

    internal static IResult Problem(int status, string code, string stage, string message, string? detail = null) => Microsoft.AspNetCore.Http.Results.Json(new { status, code, stage, message, detail, severity = status >= 500 ? "error" : "warning" }, statusCode: status);

    internal static void RemoveReferenceFields(JsonNode? node)
    {
        if (node is JsonArray arr)
        {
            foreach (var item in arr) RemoveReferenceFields(item);
            return;
        }
        if (node is not JsonObject obj) return;
        foreach (var key in new[] { "referenceUrl", "ReferenceUrl", "expectedUrl", "ExpectedUrl", "expectedImageUrl", "expectedImageKey", "referenceKey", "imageTestReferenceKey", "expectedImageBase64", "referenceBase64", "imageBase64" })
        {
            obj.Remove(key);
        }
        foreach (var item in obj.ToList()) RemoveReferenceFields(item.Value);
    }

}
