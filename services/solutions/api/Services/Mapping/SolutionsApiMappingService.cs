using TaskForge.Database;
using System.Collections.Concurrent;
using System.IO.Pipelines;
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
using static TaskForge.Solutions.Api.Services.Results.SolutionsApiResultsService;
using static TaskForge.Solutions.Api.Services.Serialization.SolutionsApiSerializationService;
using static TaskForge.Solutions.Api.Services.Testing.SolutionsApiTestingService;

namespace TaskForge.Solutions.Api.Services.Mapping;

internal static class SolutionsApiMappingService
{
    internal static async Task<CodeSolutionContractDto?> LoadCodeSolutionContractAsync(Guid assignmentId, Guid userId, IConfiguration cfg, IHttpClientFactory httpFactory, CancellationToken ct)
    {
        return await GetInternalAsync<CodeSolutionContractDto>(
            httpFactory,
            cfg,
            ServiceUrl(cfg, "TasksApi", "http://tasks-api:8080"),
            $"/api/internal/code-assignments/{assignmentId:D}/solution-contract/{userId:D}",
            ct);
    }

    internal static async Task<JudgeSpec?> LoadJudgeSpecAsync(Guid assignmentId, IConfiguration cfg, IHttpClientFactory httpFactory, CancellationToken ct)
    {
        var baseUrl = ServiceUrl(cfg, "TasksApi", "http://tasks-api:8080");
        var client = httpFactory.CreateClient();
        using var msg = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/internal/assignments/{assignmentId}/judge-spec");
        AddInternalKey(msg, cfg);

        try
        {
            using var resp = await TaskForgeLatency.MeasureAsync("http.send", "send", () => client.SendAsync(msg, ct));
            if (!resp.IsSuccessStatusCode) return null;
            return await TaskForgeLatency.MeasureAsync("http.read", "content", () => resp.Content.ReadFromJsonAsync<JudgeSpec>(JsonOptions(), ct));
        }
        catch
        {
            return null;
        }
    }

    internal static JsonElement[] ElementToArray(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Array) return element.EnumerateArray().Select(x => x.Clone()).ToArray();
        if (element.ValueKind == JsonValueKind.Object)
        {
            var merged = new List<JsonElement>();
            if (element.TryGetProperty("publicTests", out var publicTests) && publicTests.ValueKind == JsonValueKind.Array)
                merged.AddRange(publicTests.EnumerateArray().Select(x => NormalizeTestCase(x, hidden: false)));
            if (element.TryGetProperty("hiddenTests", out var hiddenTests) && hiddenTests.ValueKind == JsonValueKind.Array)
                merged.AddRange(hiddenTests.EnumerateArray().Select(x => NormalizeTestCase(x, hidden: true)));
            if (merged.Count > 0) return merged.ToArray();

            foreach (var name in new[] { "testCases", "tests", "cases" })
            {
                if (element.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Array)
                {
                    return prop.EnumerateArray().Select(x => x.Clone()).ToArray();
                }
            }
        }
        return [];
    }

    internal static async Task<Dictionary<Guid, AssignmentMetadata>> LoadAssignmentMetadataAsync(IEnumerable<Guid> assignmentIds, IConfiguration cfg, IHttpClientFactory httpFactory, CancellationToken ct, bool requireRatingSources = false, bool displayOnly = false)
    {
        var ids = assignmentIds.Where(x => x != Guid.Empty).Distinct().ToArray();
        if (ids.Length == 0) return new Dictionary<Guid, AssignmentMetadata>();

        // Both internal APIs cap input lists. Resolve every assignment rather
        // than silently ignoring solutions after the first 2000 identifiers.
        var assignments = new List<AssignmentSummaryDto>();
        foreach (var chunk in ids.Chunk(2000))
        {
            var batch = await PostInternalAsync<List<AssignmentSummaryDto>>(httpFactory, cfg,
                ServiceUrl(cfg, "TasksApi", "http://tasks-api:8080"),
                "/api/internal/assignments/summaries" + (displayOnly ? "?displayOnly=true" : ""), new AssignmentIdsRequest(chunk), ct);
            if (batch is null)
            {
                if (requireRatingSources) throw new HttpRequestException("RATING_TASK_CATALOG_UNAVAILABLE");
                continue;
            }
            assignments.AddRange(batch);
        }

        var courseIds = assignments.Select(x => x.CourseId).Where(x => x != Guid.Empty).Distinct().ToArray();
        var courses = new List<CourseSummaryDto>();
        foreach (var chunk in courseIds.Chunk(1000))
        {
            var batch = await PostInternalAsync<List<CourseSummaryDto>>(httpFactory, cfg,
                ServiceUrl(cfg, "EducationApi", "http://education-api:8080"),
                "/api/internal/courses/metadata" + (displayOnly ? "?displayOnly=true" : ""), new CourseIdsRequest(chunk), ct);
            if (batch is null)
            {
                if (requireRatingSources) throw new HttpRequestException("RATING_COURSE_CATALOG_UNAVAILABLE");
                continue;
            }
            courses.AddRange(batch);
        }
        var courseMap = courses
            .GroupBy(x => x.CourseId != Guid.Empty ? x.CourseId : x.Id)
            .ToDictionary(x => x.Key, x => x.First().Title ?? x.First().CourseTitle ?? "Курс");

        var map = new Dictionary<Guid, AssignmentMetadata>();
        foreach (var a in assignments)
        {
            var id = a.AssignmentId != Guid.Empty ? a.AssignmentId : a.Id;
            if (id == Guid.Empty || !courseMap.TryGetValue(a.CourseId, out var courseTitle)) continue;
            map[id] = new AssignmentMetadata(id, a.CourseId, a.Title ?? a.AssignmentTitle ?? "Задание без названия", courseTitle ?? "Курс", System.Math.Max(0, a.Rating));
        }
        return map;
    }

    internal static async Task<Dictionary<Guid, UserSummaryDto>> LoadUserSummariesAsync(IEnumerable<Guid> userIds, IConfiguration cfg, IHttpClientFactory httpFactory, CancellationToken ct)
    {
        var ids = userIds.Where(x => x != Guid.Empty).Distinct().Take(2000).ToArray();
        if (ids.Length == 0) return new Dictionary<Guid, UserSummaryDto>();
        TaskForgeDebugTrace.UserSummaryRequest("solutions-api", "identity-api", ids);
        var rows = await PostInternalAsync<List<UserSummaryDto>>(httpFactory, cfg, ServiceUrl(cfg, "IdentityApi", "http://identity-api:8080"), "/api/internal/users/summaries", new UserIdsRequest(ids), ct) ?? new List<UserSummaryDto>();
        var map = rows.Select(x => { x.Normalize(); return x; }).Where(x => x.UserId != Guid.Empty).GroupBy(x => x.UserId).ToDictionary(x => x.Key, x => x.First());
        TaskForgeDebugTrace.UserSummaryResponse("solutions-api", "identity-api", ids, map);
        return map;
    }

    internal static async Task<Guid[]> LoadGroupMemberIdsAsync(Guid groupId, IConfiguration cfg, IHttpClientFactory httpFactory, CancellationToken ct)
    {
        var response = await GetInternalAsync<GroupMembersResponse>(httpFactory, cfg, ServiceUrl(cfg, "EducationApi", "http://education-api:8080"), $"/api/internal/groups/{groupId}/members?displayOnly=true", ct);
        return response?.UserIds?.Where(x => x != Guid.Empty).Distinct().ToArray() ?? Array.Empty<Guid>();
    }

    internal static async Task<T?> GetInternalAsync<T>(IHttpClientFactory httpFactory, IConfiguration cfg, string baseUrl, string path, CancellationToken ct)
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

    internal static string UserLabel(UserSummaryDto? user)
    {
        var name = (user?.DisplayName ?? string.Empty).Trim();
        if (!string.IsNullOrWhiteSpace(name) && !LooksLikeEmail(name)) return name;
        var full = string.Join(' ', new[] { user?.FirstName, user?.LastName }.Where(x => !string.IsNullOrWhiteSpace(x))).Trim();
        if (!string.IsNullOrWhiteSpace(full)) return full;
        var login = (user?.Login ?? string.Empty).Trim();
        if (!string.IsNullOrWhiteSpace(login)) return login;
        var masked = (user?.MaskedEmail ?? string.Empty).Trim();
        if (!string.IsNullOrWhiteSpace(masked)) return masked;
        return "Пользователь";
    }

    // A Stream-backed Utf8JsonWriter may call Stream.Flush() synchronously from
    // JsonSerializer.Serialize, even if the caller later awaits FlushAsync().
    // PipeWriter keeps the serializer's synchronous flush in memory; only the
    // explicit batch flush writes to the HTTP response, asynchronously.
    internal static async Task WriteStreamingJsonArrayAsync(
        Stream stream,
        Func<Utf8JsonWriter, Func<CancellationToken, ValueTask>, CancellationToken, Task> writeItemsAsync,
        CancellationToken ct)
    {
        var pipe = PipeWriter.Create(stream, new StreamPipeWriterOptions(leaveOpen: true));
        try
        {
            using var writer = new Utf8JsonWriter(pipe);
            async ValueTask FlushBatchAsync(CancellationToken cancellationToken)
            {
                writer.Flush();
                await pipe.FlushAsync(cancellationToken);
            }

            writer.WriteStartArray();
            await writeItemsAsync(writer, FlushBatchAsync, ct);
            writer.WriteEndArray();
            await FlushBatchAsync(ct);
        }
        finally
        {
            await pipe.CompleteAsync();
        }
    }

    // JSON array on the wire is unchanged. No request materializes its entire
    // history, and old oversized results are processed in bounded DB batches.
    internal static IResult StreamSolutionHistory(
        IQueryable<SolutionSubmission> ordered,
        SolutionsDbContext db,
        int skip,
        int? take,
        bool adminHistory,
        bool includeSensitiveResult,
        IConfiguration cfg,
        IHttpClientFactory httpFactory,
        CancellationToken ct)
    {
        return Microsoft.AspNetCore.Http.Results.Stream(
            stream => WriteStreamingJsonArrayAsync(stream, async (writer, flushBatchAsync, cancellationToken) =>
            {
                var offset = skip;
                var remaining = take ?? int.MaxValue;
                const int batchSize = 16;
                while (remaining > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var wanted = System.Math.Min(batchSize, remaining);
                    var batch = await LocalDatabaseRead.ReadAsync(db, cfg, token => ordered.Skip(offset).Take(wanted).ToListAsync(token), cancellationToken);
                    if (batch.Count == 0) break;
                    var metadata = await LoadAssignmentMetadataAsync(
                        batch.Select(x => x.AssignmentId), cfg, httpFactory, cancellationToken, displayOnly: true);
                    foreach (var row in batch)
                    {
                        var dto = adminHistory
                            ? ToAdminHistoryDto(row, metadata.GetValueOrDefault(row.AssignmentId))
                            : row.IsCompilerLaunch() ? CompilerLaunchDto(row, includeCode: false)
                                : ToDto(row, includeSensitiveResult, metadata.GetValueOrDefault(row.AssignmentId));
                        JsonSerializer.Serialize(writer, dto, JsonOptions());
                    }
                    await flushBatchAsync(cancellationToken);
                    offset += batch.Count;
                    remaining -= batch.Count;
                    if (batch.Count < wanted) break;
                }
            }, ct),
            "application/json; charset=utf-8");
    }

    internal static bool ShouldLoadAllAdminHistory(bool all, int? days, int take)
        => all || days.HasValue || take > 999;

    internal static object ToAdminHistoryDto(SolutionSubmission x, AssignmentMetadata? metadata = null)
    {
        if (x.IsCompilerLaunch()) return CompilerLaunchDto(x, includeCode: false);
        var counts = CountCasesFromRawJson(x.ResultJson);
        var acceptedStatus = string.Equals(x.Status, "Accepted", StringComparison.OrdinalIgnoreCase);
        var accepted = acceptedStatus && (counts.total == 0 || counts.failed == 0);
        return new
        {
            x.Id,
            x.AssignmentId,
            assignmentTitle = metadata?.Title,
            title = metadata?.Title,
            courseId = metadata?.CourseId,
            courseTitle = metadata?.CourseTitle,
            x.UserId,
            x.Language,
            kind = x.SqlSpecVersionId.HasValue ? "sql" : "code",
            verdict = accepted ? "Accepted" : x.Status,
            status = accepted ? "Accepted" : x.Status,
            x.Score,
            isPending = IsPendingVerdict(x.Status),
            passedAllTests = accepted,
            passedAll = accepted,
            compileError = string.Equals(x.Status, "CompileError", StringComparison.OrdinalIgnoreCase),
            policyFailed = string.Equals(x.Status, "PolicyFailed", StringComparison.OrdinalIgnoreCase),
            passedCount = counts.passed,
            failedCount = counts.failed,
            totalCount = counts.total,
            x.CreatedAt,
            createdAtUtc = x.CreatedAt,
            submittedAt = x.CreatedAt
        };
    }

    internal static object ToDto(SolutionSubmission x, bool includeSensitiveResult = false, AssignmentMetadata? metadata = null)
    {
        if (x.IsCompilerLaunch()) return CompilerLaunchDto(x, includeCode: true);
        var result = SanitizeSolutionResult(ParseJsonElement(x.ResultJson), includeSensitiveResult);
        var counts = CountCases(result);
        var acceptedStatus = string.Equals(x.Status, "Accepted", StringComparison.OrdinalIgnoreCase);
        var accepted = acceptedStatus && (counts.total == 0 || counts.failed == 0);
        return new
        {
            x.Id,
            x.AssignmentId,
            assignmentTitle = metadata?.Title,
            title = metadata?.Title,
            courseId = metadata?.CourseId,
            courseTitle = metadata?.CourseTitle,
            x.UserId,
            x.Language,
            x.ExecutionTarget,
            x.SqlSpecVersionId,
            x.SqlEngineProfileId,
            kind = x.SqlSpecVersionId.HasValue ? "sql" : "code",
            x.Code,
            submittedCode = x.Code,
            hiddenTestFailed = HasHiddenTestFailure(x.ResultJson),
            verdict = accepted ? "Accepted" : x.Status,
            status = accepted ? "Accepted" : x.Status,
            x.Score,
            result = result.HasValue ? (object)result.Value : null,
            isPending = IsPendingVerdict(x.Status),
            passedAllTests = accepted,
            passedAll = accepted,
            compileError = string.Equals(x.Status, "CompileError", StringComparison.OrdinalIgnoreCase),
            policyFailed = string.Equals(x.Status, "PolicyFailed", StringComparison.OrdinalIgnoreCase),
            passedCount = counts.passed,
            failedCount = counts.failed,
            totalCount = counts.total,
            x.CreatedAt,
            createdAtUtc = x.CreatedAt,
            submittedAt = x.CreatedAt
        };
    }

    private static object CompilerLaunchDto(SolutionSubmission x, bool includeCode) => new
    {
        x.Id, assignmentId = (Guid?)null,
        assignmentTitle = "Запуск компилятора", title = "Запуск компилятора",
        x.UserId, x.Language, kind = "compiler", status = x.Status, verdict = x.Status,
        code = includeCode ? x.Code : null,
        isPending = false, x.CreatedAt, createdAtUtc = x.CreatedAt, submittedAt = x.CreatedAt
    };

    internal static (int passed, int failed, int total) CountCasesFromRawJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return (0, 0, 0);
        try
        {
            using var document = JsonDocument.Parse(json);
            return CountCases(document.RootElement);
        }
        catch (JsonException)
        {
            return (0, 0, 0);
        }
    }

    internal static (int passed, int failed, int total) CountCases(JsonElement? element)
    {
        if (!element.HasValue || element.Value.ValueKind != JsonValueKind.Object) return (0, 0, 0);
        var root = element.Value;
        JsonElement cases;
        if (root.TryGetProperty("cases", out cases) || root.TryGetProperty("results", out cases) || root.TryGetProperty("testCases", out cases))
        {
            if (cases.ValueKind == JsonValueKind.Array)
            {
                var passed = 0;
                var failed = 0;
                foreach (var item in cases.EnumerateArray())
                {
                    if (IsPassedResult(item)) passed++;
                    else failed++;
                }
                return (passed, failed, passed + failed);
            }
        }
        return (0, 0, 0);
    }

}
