using TaskForge.Solutions.Api.Services.Energy;
using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using TaskForge.Solutions.Api.Data;
using TaskForge.Solutions.Api.Domain;

using TaskForge.Solutions.Api.Contracts;
using static TaskForge.Solutions.Api.Services.Access.SolutionsApiAccessService;
using static TaskForge.Solutions.Api.Services.Common.SolutionsApiCommonService;
using static TaskForge.Solutions.Api.Services.Image.SolutionsApiImageService;
using static TaskForge.Solutions.Api.Services.Mapping.SolutionsApiMappingService;
using static TaskForge.Solutions.Api.Services.Serialization.SolutionsApiSerializationService;
using static TaskForge.Solutions.Api.Services.Testing.SolutionsApiTestingService;

namespace TaskForge.Solutions.Api.Services.Results;

internal static class SolutionsApiResultsService
{
    internal static void ApplyLocalVerdict(SolutionSubmission sub, JudgeRunResult judge)
    {
        sub.Status = judge.Verdict;
        sub.Score = judge.Score;
        sub.ResultJson = JsonSerializer.Serialize(new
        {
            verdict = judge.Verdict,
            status = judge.Verdict,
            pending = false,
            message = judge.Message,
            passedAllTests = judge.PassedAllTests,
            compileError = judge.CompileError,
            results = judge.Results,
            cases = judge.Results,
            raw = judge.Raw
        }, JsonOptions());
    }

    internal static int MetadataRating(Dictionary<Guid, AssignmentMetadata> metadata, Guid assignmentId)
        => metadata.TryGetValue(assignmentId, out var m) ? System.Math.Max(1, m.Rating) : 0;

    internal static async Task<HashSet<Guid>?> LoadCourseTreeIdsAsync(Guid? courseId, IConfiguration cfg, IHttpClientFactory httpFactory, CancellationToken ct)
    {
        if (!courseId.HasValue || courseId.Value == Guid.Empty) return null;

        var result = await GetInternalJsonAsync<CourseTreeResponse>(httpFactory, cfg, ServiceUrl(cfg, "EducationApi", "http://education-api:8080"), $"/api/internal/courses/{courseId.Value:D}/tree?displayOnly=true", ct);
        var ids = (result?.CourseIds ?? Array.Empty<Guid>())
            .Where(x => x != Guid.Empty)
            .Distinct()
            .ToHashSet();

        if (ids.Count == 0) ids.Add(courseId.Value);
        return ids;
    }

    private static async Task<T?> GetInternalJsonAsync<T>(IHttpClientFactory httpFactory, IConfiguration cfg, string baseUrl, string path, CancellationToken ct)
    {
        try
        {
            var client = httpFactory.CreateClient();
            using var msg = new HttpRequestMessage(HttpMethod.Get, baseUrl.TrimEnd('/') + path);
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

    internal static async Task<Dictionary<Guid, List<object>>> LoadBadgeMapAsync(SolutionsDbContext db, IEnumerable<Guid> userIds, CancellationToken ct)
    {
        var ids = userIds.Where(x => x != Guid.Empty).Distinct().ToArray();
        if (ids.Length == 0) return new Dictionary<Guid, List<object>>();
        var userBadges = await db.UserBadges.AsNoTracking().Where(x => ids.Contains(x.UserId)).ToListAsync(ct);
        var badgeIds = userBadges.Select(x => x.BadgeId).Distinct().ToArray();
        var badges = await db.Badges.AsNoTracking().Where(x => badgeIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, ct);
        return userBadges
            .Where(x => badges.ContainsKey(x.BadgeId))
            .GroupBy(x => x.UserId)
            .ToDictionary(g => g.Key, g => g.Select(x => badges[x.BadgeId]).Select(b => (object)new { b.Id, b.Name, b.Description, b.ImageUrl }).ToList());
    }

    internal static int UserSummarySearchScore(UserSummaryDto? user, Guid id, string query)
    {
        var values = new[] { id.ToString(), user?.Login, user?.MaskedEmail, user?.DisplayName, user?.FirstName, user?.LastName }
            .Select(x => NormalizeSearch(x is { Length: > 512 } ? x[..512] : x))
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .ToArray();
        if (values.Any(x => x.Contains(query, StringComparison.OrdinalIgnoreCase))) return 0;
        var distanceCap = System.Math.Max(1, System.Math.Min(4, query.Length / 3));
        var best = distanceCap + 1;
        foreach (var value in values)
        {
            best = System.Math.Min(best, Levenshtein(value, query, distanceCap));
            if (best == 0) return 0;
            foreach (var token in value.Split(new[] { ' ', '@', '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                best = System.Math.Min(best, Levenshtein(token, query, distanceCap));
                if (best == 0) return 0;
            }
        }
        return best;
    }

    internal static bool IsTerminalVerdict(string? value) => value is not null && new[]
    {
        "Accepted", "Rejected", "CompileError", "PolicyFailed", "NoTestsConfigured", "JudgeUnavailable", "LanguageNotAllowed",
        "WrongAnswer", "RuntimeError", "TimeLimitExceeded", "OutputLimitExceeded"
    }.Contains(value, StringComparer.OrdinalIgnoreCase);

    internal static bool IsPendingVerdict(string? value) => value is not null && (string.Equals(value, "Preparing", StringComparison.OrdinalIgnoreCase) || string.Equals(value, "Queued", StringComparison.OrdinalIgnoreCase) || string.Equals(value, "Running", StringComparison.OrdinalIgnoreCase));

    internal static bool ShouldApplyReplayedVerdict(string? current, string? incoming)
        => IsPendingVerdict(current) ||
            (string.Equals(current, "JudgeUnavailable", StringComparison.OrdinalIgnoreCase) &&
             IsTerminalVerdict(incoming) &&
             !string.Equals(incoming, "JudgeUnavailable", StringComparison.OrdinalIgnoreCase));

    internal static string CleanVerdict(string? value) => string.IsNullOrWhiteSpace(value) ? "Rejected" : value.Trim();

    // A submission can be replayed when the worker already published a verdict but
    // temporarily failed to mark its execution job completed. Never let that stale replay
    // downgrade an already deterministic terminal result to JudgeUnavailable.
    // JudgeUnavailable is intentionally weak and may be replaced by a later real verdict.
    internal static bool ShouldApplyIncomingVerdict(string? current, string? incoming)
    {
        var currentVerdict = CleanVerdict(current);
        var incomingVerdict = CleanVerdict(incoming);

        if (!IsTerminalVerdict(currentVerdict)) return true;
        if (string.Equals(currentVerdict, incomingVerdict, StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(currentVerdict, "JudgeUnavailable", StringComparison.OrdinalIgnoreCase)) return IsTerminalVerdict(incomingVerdict);
        if (string.Equals(incomingVerdict, "JudgeUnavailable", StringComparison.OrdinalIgnoreCase)) return false;

        // Same immutable submission + same code/tests should have one deterministic terminal
        // result. A real rejudge should use a fresh execution/submission flow.
        return false;
    }

    internal static bool AffectsRatingStatus(string? status)
        => IsTerminalVerdict(status) || string.Equals(status, "Accepted", StringComparison.OrdinalIgnoreCase);

    private static string CleanDirtyReason(string? reason)
    {
        var clean = string.IsNullOrWhiteSpace(reason) ? "changed" : reason.Trim();
        return clean[..System.Math.Min(clean.Length, 200)];
    }

    internal static async Task MarkRatingDirtyAsync(SolutionsDbContext db, Guid userId, string reason, Guid? assignmentId = null, CancellationToken ct = default)
    {
        if (userId == Guid.Empty) return;

        var cleanReason = CleanDirtyReason(reason);
        var now = DateTimeOffset.UtcNow;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "RatingDirtyUsers" ("UserId", "Reason", "AssignmentId", "MarkedAtUtc")
            VALUES ({userId}, {cleanReason}, {assignmentId}, {now})
            ON CONFLICT ("UserId") DO UPDATE SET
                "Reason" = EXCLUDED."Reason",
                "AssignmentId" = COALESCE(EXCLUDED."AssignmentId", "RatingDirtyUsers"."AssignmentId"),
                "MarkedAtUtc" = EXCLUDED."MarkedAtUtc";
            """, ct);
    }

    internal static async Task MarkRatingDirtyAsync(SolutionsDbContext db, IEnumerable<Guid> userIds, string reason, Guid? assignmentId = null, CancellationToken ct = default)
    {
        var ids = userIds.Where(x => x != Guid.Empty).Distinct().Take(5000).ToArray();
        if (ids.Length == 0) return;

        var cleanReason = CleanDirtyReason(reason);
        var now = DateTimeOffset.UtcNow;
        // One set-based UPSERT keeps the hot rating-dirty path race-free without
        // turning a course-wide invalidation into thousands of SQL round trips.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "RatingDirtyUsers" ("UserId", "Reason", "AssignmentId", "MarkedAtUtc")
            SELECT "UserId", {cleanReason}, {assignmentId}, {now}
            FROM unnest({ids}) AS input("UserId")
            ON CONFLICT ("UserId") DO UPDATE SET
                "Reason" = EXCLUDED."Reason",
                "AssignmentId" = COALESCE(EXCLUDED."AssignmentId", "RatingDirtyUsers"."AssignmentId"),
                "MarkedAtUtc" = EXCLUDED."MarkedAtUtc";
            """, ct);
    }

    internal static async Task AddRating(SolutionsDbContext db, Guid userId, int score, bool accepted)
    {
        await MarkRatingDirtyAsync(db, userId, accepted ? "accepted-verdict" : "terminal-verdict");
    }

    internal static async Task<object> GetQuotaStatus(
        NodeTopEnergy topEnergy,
        Guid userId,
        IConfiguration cfg,
        bool unlimitedTasks,
        bool unlimitedTop,
        bool isAiAccount,
        CancellationToken ct = default)
    {
        var taskPolicy = QuotaPolicy(cfg, "tasks");
        var topPolicy = QuotaPolicy(cfg, "top");
        var tasks = unlimitedTasks
            ? UnlimitedQuotaView("tasks", taskPolicy.Capacity)
            : await topEnergy.TaskStatusAsync(userId, cfg, ct);
        var top = unlimitedTop
            ? UnlimitedQuotaView("top", topPolicy.Capacity)
            : (await topEnergy.ExecuteAsync(userId, "status", topPolicy.Capacity, topPolicy.Interval, 1, null, TimeSpan.Zero, ct)).quota;
        return new
        {
            enabled = true,
            unlimited = unlimitedTasks && unlimitedTop,
            unlimitedTasks,
            unlimitedTop,
            tasks,
            top,
            buckets = new[] { tasks, top },
            remaining = tasks.remaining,
            capacity = tasks.capacity,
            aiTaskPacing = new
            {
                enabled = isAiAccount,
                unlimitedTaskRateLimit = isAiAccount && cfg.GetValue("AiAccounts:UnlimitedTaskRateLimit", true),
                unlimitedTaskAttempts = isAiAccount && cfg.GetValue("AiAccounts:UnlimitedTaskAttempts", true),
                ignoreTaskAttemptTimeLimits = isAiAccount && cfg.GetValue("AiAccounts:IgnoreTaskAttemptTimeLimits", true)
            }
        };
    }

    internal static object ToTopSolutionDto(SolutionSubmission x, bool includeCode, AssignmentMetadata? metadata = null, UserSummaryDto? user = null)
    {
        var result = SanitizeSolutionResult(ParseJsonElement(x.ResultJson), includeHiddenDetails: false);
        var counts = CountCases(result);
        return new
        {
            x.Id,
            x.AssignmentId,
            assignmentTitle = metadata?.Title,
            title = metadata?.Title,
            courseId = metadata?.CourseId,
            courseTitle = metadata?.CourseTitle,
            x.UserId,
            login = user?.Login,
            userName = UserLabel(user),
            displayName = UserLabel(user),
            email = user?.MaskedEmail,
            maskedEmail = user?.MaskedEmail,
            x.Language,
            code = includeCode ? x.Code : null,
            submittedCode = includeCode ? x.Code : null,
            verdict = x.Status,
            status = x.Status,
            x.Score,
            result = result.HasValue ? (object)result.Value : null,
            passedCount = counts.passed,
            failedCount = counts.failed,
            totalCount = counts.total,
            codeHiddenUntilSolved = !includeCode,
            x.CreatedAt,
            createdAtUtc = x.CreatedAt,
            submittedAt = x.CreatedAt
        };
    }

    internal static JsonElement? SanitizeSolutionResult(JsonElement? result, bool includeHiddenDetails)
    {
        if (includeHiddenDetails || !result.HasValue) return result;
        try
        {
            var node = JsonNode.Parse(result.Value.GetRawText());
            RemoveHiddenTestNodes(node);
            return JsonSerializer.SerializeToElement(node, JsonOptions());
        }
        catch
        {
            // Fail closed: if we cannot safely remove hidden tests, do not return
            // potentially sensitive result payload to a regular user.
            return null;
        }
    }

    internal static bool HasHiddenTestFailure(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var document = JsonDocument.Parse(json);
            return ContainsHiddenFailure(document.RootElement);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool ContainsHiddenFailure(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var hidden = TryGetBoolean(element, "hidden") || TryGetBoolean(element, "isHidden");
            var hasPassed = TryGetBoolean(element, "passed", out var passed);
            var failed = hasPassed && !passed;
            if (!failed && hidden && TryGetString(element, "status", out var status))
                failed = !string.Equals(status, "ok", StringComparison.OrdinalIgnoreCase);
            if (hidden && failed) return true;
            foreach (var property in element.EnumerateObject())
                if (ContainsHiddenFailure(property.Value)) return true;
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                if (ContainsHiddenFailure(item)) return true;
        }
        return false;
    }

    private static bool TryGetBoolean(JsonElement element, string propertyName)
        => TryGetBoolean(element, propertyName, out var value) && value;

    private static bool TryGetBoolean(JsonElement element, string propertyName, out bool value)
    {
        value = false;
        if (element.ValueKind != JsonValueKind.Object) return false;
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                value = property.Value.GetBoolean();
                return true;
            }
        }
        return false;
    }

    private static bool TryGetString(JsonElement element, string propertyName, out string value)
    {
        value = string.Empty;
        if (element.ValueKind != JsonValueKind.Object) return false;
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind == JsonValueKind.String)
            {
                value = property.Value.GetString() ?? string.Empty;
                return true;
            }
        }
        return false;
    }

    internal static object ToSubmitDto(SolutionSubmission x, bool includeSensitiveResult = false) => ToDto(x, includeSensitiveResult);

    internal static object BadgeDto(Badge x) => new { x.Id, x.Name, x.Description, x.ImageUrl, x.CreatedAt };

}
