using System.Globalization;
using Microsoft.EntityFrameworkCore;
using TaskForge.Solutions.Api.Contracts;
using TaskForge.Solutions.Api.Data;
using static TaskForge.Solutions.Api.Services.Common.SolutionsApiCommonService;

namespace TaskForge.Solutions.Api.Services.History;

// Read model only: all three tables are already owned by Solutions. No entity,
// schema, or ownership changes. Do not select Code/ResultJson/ReviewJson here.
internal static class SolutionHistoryService
{
    internal sealed class Row
    {
        public Guid Id { get; set; }
        public Guid AssignmentId { get; set; }
        public string Kind { get; set; } = "";
        public DateTimeOffset SubmittedAt { get; set; }
        public string? Language { get; set; }
        public string? Status { get; set; }
        public int? Score { get; set; }
        public bool? Passed { get; set; }
        public int? AttemptNumber { get; set; }
        public int? ScorePercent { get; set; }
        public int? EarnedScore { get; set; }
        public int? TotalScore { get; set; }
        public bool? TimeExpired { get; set; }
        public int? SimilarityPercent { get; set; }
    }

    internal sealed record Cursor(DateTimeOffset At, Guid Id, string Kind)
    {
        internal string Encode() => $"{At.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)}|{Id:D}|{Kind}";
    }

    internal static bool IsTab(string tab) => tab is "all" or "code" or "sql" or "tests" or "images" or "math";

    internal static bool TryCursor(string? value, out Cursor? cursor)
    {
        cursor = null;
        if (value is null) return true;
        if (value.Length > 120) return false;
        var parts = value.Split('|');
        if (parts.Length != 3 || !DateTimeOffset.TryParseExact(parts[0], "O", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var at) || !Guid.TryParseExact(parts[1], "D", out var id) ||
            parts[2] is not ("code" or "sql" or "compiler" or "test" or "math" or "image")) return false;
        cursor = new(at.ToUniversalTime(), id, parts[2]);
        return true;
    }

    // One bounded statement, one consistent snapshot, a globally ordered page.
    // Keyset pagination doesn't shift offsets when a new solution is submitted.
    // Keep historical SQL languages and standalone compiler launches in history.
    internal static Task<List<Row>> ReadAsync(SolutionsDbContext db, Guid userId, string tab,
        DateTimeOffset since, Cursor? cursor, int take, CancellationToken ct)
    {
        var hasCursor = cursor is not null;
        var at = cursor?.At ?? DateTimeOffset.UnixEpoch;
        var id = cursor?.Id ?? Guid.Empty;
        var kind = cursor?.Kind ?? "";
        var limit = System.Math.Clamp(take, 1, 200) + 1;
        return db.Database.SqlQuery<Row>($"""
            SELECT h.* FROM (
                (SELECT s.* FROM (
                    SELECT s."Id", s."AssignmentId",
                        CASE WHEN s."AssignmentId" = '00000000-0000-0000-0000-000000000000'::uuid
                                  AND s."ExecutionTarget" = 'interactive-compiler' THEN 'compiler'
                             WHEN s."SqlSpecVersionId" IS NOT NULL OR s."SqlEngineProfileId" IS NOT NULL
                                  OR lower(s."Language") IN ('sql', 'postgresql', 'mysql', 'sqlite') THEN 'sql'
                             ELSE 'code' END AS "Kind",
                        s."CreatedAt" AS "SubmittedAt", s."Language", s."Status", s."Score",
                        NULL::boolean AS "Passed", NULL::integer AS "AttemptNumber", NULL::integer AS "ScorePercent",
                        NULL::integer AS "EarnedScore", NULL::integer AS "TotalScore", NULL::boolean AS "TimeExpired",
                        NULL::integer AS "SimilarityPercent"
                    FROM "SolutionSubmissions" s
                    WHERE s."UserId" = {userId} AND s."CreatedAt" >= {since}
                        AND {tab} IN ('all', 'code', 'sql')
                        AND (NOT {hasCursor} OR s."CreatedAt" <= {at})
                ) s
                WHERE ({tab} = 'all' OR s."Kind" = {tab} OR ({tab} = 'code' AND s."Kind" = 'compiler'))
                    AND (NOT {hasCursor} OR (s."SubmittedAt", s."Id", s."Kind") < ({at}, {id}, {kind}))
                ORDER BY s."SubmittedAt" DESC, s."Id" DESC, s."Kind" DESC LIMIT {limit})
                UNION ALL
                (SELECT a."Id", a."TaskAssignmentId", a."Kind", a."SubmittedAt", NULL::text, NULL::text,
                    NULL::integer, a."Passed", a."AttemptNumber", a."ScorePercent", a."EarnedScore", a."TotalScore",
                    a."TimeExpired", NULL::integer
                FROM "TaskAttempts" a
                WHERE a."UserId" = {userId} AND a."SubmittedAt" >= {since}
                    AND a."Kind" IN ('test', 'math')
                    AND ({tab} = 'all' OR ({tab} = 'tests' AND a."Kind" = 'test') OR ({tab} = 'math' AND a."Kind" = 'math'))
                    AND (NOT {hasCursor} OR a."SubmittedAt" <= {at})
                    AND (NOT {hasCursor} OR (a."SubmittedAt", a."Id", a."Kind") < ({at}, {id}, {kind}))
                ORDER BY a."SubmittedAt" DESC, a."Id" DESC, a."Kind" DESC LIMIT {limit})
                UNION ALL
                (SELECT i."Id", i."AssignmentId", 'image', i."CreatedAt", i."Language", NULL::text,
                    NULL::integer, i."Passed", NULL::integer, NULL::integer, NULL::integer, NULL::integer,
                    NULL::boolean, i."SimilarityPercent"
                FROM "UserImageTaskSolutions" i
                WHERE i."UserId" = {userId} AND i."CreatedAt" >= {since} AND {tab} IN ('all', 'images')
                    AND (NOT {hasCursor} OR i."CreatedAt" <= {at})
                    AND (NOT {hasCursor} OR (i."CreatedAt", i."Id", 'image'::text) < ({at}, {id}, {kind}))
                ORDER BY i."CreatedAt" DESC, i."Id" DESC LIMIT {limit})
            ) h
            ORDER BY h."SubmittedAt" DESC, h."Id" DESC, h."Kind" DESC
            LIMIT {limit}
            """).ToListAsync(ct);
    }

    internal static async Task<Dictionary<Guid, AssignmentMetadata>> MetadataAsync(IEnumerable<Guid> assignmentIds,
        IConfiguration cfg, IHttpClientFactory clients, CancellationToken ct)
    {
        var ids = assignmentIds.Where(x => x != Guid.Empty).Distinct().ToArray();
        if (ids.Length == 0) return [];
        // Unlike the rating endpoint, history doesn't require rating eligibility
        // or a duplicate Education call inside Tasks. Only visible list fields.
        var assignments = await PostInternalAsync<List<AssignmentSummaryDto>>(clients, cfg,
            ServiceUrl(cfg, "TasksApi", "http://tasks-api:8080"), "/api/internal/assignments/history-metadata",
            new AssignmentIdsRequest(ids), ct) ?? [];
        ct.ThrowIfCancellationRequested();
        var courseIds = assignments.Select(x => x.CourseId).Where(x => x != Guid.Empty).Distinct().ToArray();
        var courses = courseIds.Length == 0 ? new List<CourseSummaryDto>() :
            await PostInternalAsync<List<CourseSummaryDto>>(clients, cfg,
                ServiceUrl(cfg, "EducationApi", "http://education-api:8080"), "/api/internal/courses/history-metadata",
                new CourseIdsRequest(courseIds), ct) ?? [];
        ct.ThrowIfCancellationRequested();
        var courseMap = courses.GroupBy(x => x.Id).ToDictionary(x => x.Key, x => x.First().Title ?? "Курс");
        return assignments.Where(x => x.Id != Guid.Empty).GroupBy(x => x.Id).ToDictionary(g => g.Key, g =>
        {
            var a = g.First();
            return new AssignmentMetadata(a.Id, a.CourseId, a.Title ?? "Задание без названия",
                courseMap.GetValueOrDefault(a.CourseId) ?? "", 0);
        });
    }

    internal static object ToItem(Row row, AssignmentMetadata? metadata)
    {
        var interactive = row.Kind is "test" or "math";
        return new
        {
            row.Id,
            attemptId = interactive ? (Guid?)row.Id : null,
            assignmentId = row.Kind == "compiler" ? (Guid?)null : row.AssignmentId,
            row.Kind,
            row.SubmittedAt,
            row.Language,
            row.Status,
            row.Score,
            row.Passed,
            row.AttemptNumber,
            row.ScorePercent,
            row.EarnedScore,
            row.TotalScore,
            row.TimeExpired,
            row.SimilarityPercent,
            // Legacy list also advertised review; authoritative Tasks review
            // endpoint still checks the current spec and the attempt owner.
            allowReview = interactive ? (bool?)true : null,
            assignmentTitle = row.Kind == "compiler" ? "Запуск компилятора" : metadata?.Title,
            courseTitle = metadata?.CourseTitle,
            courseId = metadata?.CourseId
        };
    }
}
