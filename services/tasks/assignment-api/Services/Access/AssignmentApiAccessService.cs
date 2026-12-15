using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using TaskForge.Tasks.Api.Data;
using TaskForge.Tasks.Api.Domain;
using TaskForge.Tasks.Api.Domain.Sql;

using TaskForge.Tasks.Api.Contracts;
using static TaskForge.Tasks.Api.Services.Common.AssignmentApiCommonService;
using static TaskForge.Tasks.Api.Services.Image.AssignmentApiImageService;
using static TaskForge.Tasks.Api.Services.Mapping.AssignmentApiMappingService;
using static TaskForge.Tasks.Api.Services.Math.AssignmentApiMathService;
using static TaskForge.Tasks.Api.Services.Results.AssignmentApiResultsService;
using static TaskForge.Tasks.Api.Services.Serialization.AssignmentApiSerializationService;
using static TaskForge.Tasks.Api.Services.Testing.AssignmentApiTestingService;

namespace TaskForge.Tasks.Api.Services.Access;

internal static class AssignmentApiAccessService
{
    internal static async Task<bool> CanUserAccessAssignmentAsync(Assignment assignment, HttpContext http, IConfiguration cfg, TasksDbContext db, IHttpClientFactory clients, CancellationToken ct)
    {
        var editor = IsEditor(http, cfg);
        var userId = TaskForgeRequestSecurity.UserId(http, cfg);
        TaskForgeDebugTrace.Map("ASSIGNMENT_ACCESS_BEGIN",
            ("user", userId),
            ("assignment", assignment.Id),
            ("course", assignment.CourseId),
            ("title", assignment.Title),
            ("assignmentVisible", assignment.IsVisible),
            ("editorBypass", editor));

        if (editor && userId.HasValue)
        {
            var editorCourseAccess = await LoadCourseAccessAsync(assignment.CourseId, userId.Value, clients, cfg, ct);
            if (editorCourseAccess?.CanEdit == true)
            {
                TaskForgeDebugTrace.Map("ASSIGNMENT_ACCESS_END", ("user", userId), ("assignment", assignment.Id), ("allowed", true), ("reason", "course-editor-bypass"));
                return true;
            }
        }
        if (!assignment.IsVisible)
        {
            TaskForgeDebugTrace.Map("ASSIGNMENT_ACCESS_END", ("user", userId), ("assignment", assignment.Id), ("allowed", false), ("reason", "assignment-hidden"));
            return false;
        }
        if (assignment.Type == SqlTaskTypes.SqlTest
            && !await db.SqlAssignmentSpecs.AsNoTracking().AnyAsync(
                x => x.AssignmentId == assignment.Id && x.PublishedVersionId != null, ct))
        {
            TaskForgeDebugTrace.Map("ASSIGNMENT_ACCESS_END", ("user", userId), ("assignment", assignment.Id), ("allowed", false), ("reason", "sql-not-published"));
            return false;
        }
        if (!userId.HasValue)
        {
            TaskForgeDebugTrace.Map("ASSIGNMENT_ACCESS_END", ("user", "anonymous"), ("assignment", assignment.Id), ("allowed", false), ("reason", "no-user"));
            return false;
        }

        var courseAccess = await LoadCourseAccessRowsAsync(
            new[] { assignment.CourseId },
            userId.Value,
            clients,
            cfg,
            ct);
        var courseCanView = courseAccess.Count > 0 && courseAccess[0].CanView;
        TaskForgeDebugTrace.Map("ASSIGNMENT_ACCESS_COURSE",
            ("user", userId.Value),
            ("assignment", assignment.Id),
            ("course", assignment.CourseId),
            ("rows", courseAccess.Count),
            ("canView", courseCanView));
        if (!courseCanView)
        {
            TaskForgeDebugTrace.Map("ASSIGNMENT_ACCESS_END", ("user", userId.Value), ("assignment", assignment.Id), ("allowed", false), ("reason", "course-denied"));
            return false;
        }

        // A display projection is not a permission grant for a write or judge operation.
        var evaluation = await CourseMapProgressionService.LoadEvaluationAsync(assignment.CourseId, userId.Value, db, clients, cfg, ct);
        var allowed = evaluation?.VisibleAssignmentIds.Contains(assignment.Id) == true;
        TaskForgeDebugTrace.Map("ASSIGNMENT_ACCESS_END",
            ("user", userId.Value),
            ("assignment", assignment.Id),
            ("course", assignment.CourseId),
            ("allowed", allowed),
            ("reason", "authoritative-evaluation"),
            ("evaluationPresent", evaluation is not null),
            ("visibleAssignmentIds", TaskForgeDebugTrace.MapList(evaluation?.VisibleAssignmentIds)));
        return allowed;
    }

    internal static async Task<bool> CanUserAccessCourseAsync(Guid courseId, HttpContext http, IConfiguration cfg, IHttpClientFactory clients, CancellationToken ct)
    {
        var userId = TaskForgeRequestSecurity.UserId(http, cfg);
        if (!userId.HasValue) return false;
        var access = await LoadCourseAccessAsync(courseId, userId.Value, clients, cfg, ct);
        return access?.CanView == true || access?.CanEdit == true;
    }

    internal static async Task<CourseAccessDto?> LoadCourseAccessAsync(Guid courseId, Guid userId, IHttpClientFactory clients, IConfiguration cfg, CancellationToken ct, bool displayOnly = false)
    {
        return await GetInternalAsync<CourseAccessDto>(clients, cfg, ServiceUrl(cfg, "EducationApi", "http://education-api:8080"), $"/api/internal/courses/{courseId:D}/access/{userId:D}{(displayOnly ? "?displayOnly=true" : "")}", ct);
    }

    private sealed record CourseEditAuthority(bool CanEdit);

    internal static async Task<bool> LoadCourseEditAuthorityAsync(Guid courseId, Guid userId,
        IHttpClientFactory clients, IConfiguration cfg, CancellationToken ct)
    {
        var authority = await GetInternalAsync<CourseEditAuthority>(clients, cfg,
            ServiceUrl(cfg, "EducationApi", "http://education-api:8080"),
            $"/api/internal/courses/{courseId:D}/edit-authority/{userId:D}", ct);
        // Mixed-release compatibility; the fallback is always STRONG too.
        return authority?.CanEdit ?? ((await LoadCourseAccessAsync(courseId, userId, clients, cfg, ct))?.CanEdit == true);
    }

    internal static async Task<bool> CanReadCourseMapDisplayAsync(Guid courseId, HttpContext http, IConfiguration cfg, IHttpClientFactory clients, CancellationToken ct)
    {
        if (!IsEditor(http, cfg)) return false;
        var userId = TaskForgeRequestSecurity.UserId(http, cfg);
        return userId.HasValue && (await LoadCourseAccessAsync(courseId, userId.Value, clients, cfg, ct, displayOnly: true))?.CanEdit == true;
    }

    internal static Task<bool> CanReadEditorContentAsync(Guid courseId, HttpContext http, IConfiguration cfg, IHttpClientFactory clients, CancellationToken ct)
        => IsEditor(http, cfg) ? CanUserEditCourseAsync(courseId, http, cfg, clients, ct) : Task.FromResult(false);

    internal static async Task<bool> CanUserEditCourseAsync(Guid courseId, HttpContext http, IConfiguration cfg, IHttpClientFactory clients, CancellationToken ct)
    {
        var userId = TaskForgeRequestSecurity.UserId(http, cfg);
        if (!userId.HasValue) return false;
        return await LoadCourseEditAuthorityAsync(courseId, userId.Value, clients, cfg, ct);
    }

    internal static async Task<CourseAccessDto?> LoadCurrentUserCourseAccessAsync(Guid courseId, HttpContext http, IConfiguration cfg, IHttpClientFactory clients, CancellationToken ct)
    {
        var userId = TaskForgeRequestSecurity.UserId(http, cfg);
        if (!userId.HasValue) return null;
        return await LoadCourseAccessAsync(courseId, userId.Value, clients, cfg, ct);
    }

    internal static async Task<bool> CanViewAssignmentAnalyticsAsync(Assignment assignment, HttpContext http, IConfiguration cfg, IHttpClientFactory clients, CancellationToken ct)
    {
        var principal = TaskForgeRequestSecurity.ValidateUser(http, cfg);
        if (principal == null) return false;
        if (TaskForgeRequestSecurity.HasAnyRole(principal, "SuperAdmin")) return true;

        var access = await LoadCurrentUserCourseAccessAsync(assignment.CourseId, http, cfg, clients, ct);
        if (TaskForgeRequestSecurity.HasAnyRole(principal, "Admin")) return access?.CanEdit == true;
        if (TaskForgeRequestSecurity.HasAnyRole(principal, "Editor", "LearningEditor")) return access?.IsOwner == true;
        return false;
    }


    internal static async Task<List<CourseAccessDto>> LoadCourseAccessRowsAsync(IEnumerable<Guid> courseIds, Guid userId, IHttpClientFactory clients, IConfiguration cfg, CancellationToken ct, bool bypassStudentVisibility = false, bool displayOnly = false)
    {
        var ids = courseIds.Where(x => x != Guid.Empty).Distinct().Take(2000).ToArray();
        if (ids.Length == 0 || userId == Guid.Empty) return new List<CourseAccessDto>();

        return await PostInternalAsync<List<CourseAccessDto>>(
            clients,
            cfg,
            ServiceUrl(cfg, "EducationApi", "http://education-api:8080"),
            "/api/internal/courses/access" + (displayOnly ? "?displayOnly=true" : ""),
            new { userId, courseIds = ids, bypassStudentVisibility, includeProgressionRules = false },
            ct)
            ?? new List<CourseAccessDto>();
    }

    internal static async Task<HashSet<Guid>> LoadAccessibleCourseIdsAsync(IEnumerable<Guid> courseIds, Guid userId, IHttpClientFactory clients, IConfiguration cfg, CancellationToken ct, bool bypassStudentVisibility = false, bool displayOnly = false)
    {
        var ids = courseIds.Where(x => x != Guid.Empty).Distinct().ToArray();
        var result = new HashSet<Guid>();
        foreach (var batch in ids.Chunk(2000))
        {
            var rows = await LoadCourseAccessRowsAsync(batch, userId, clients, cfg, ct, bypassStudentVisibility, displayOnly);
            foreach (var row in rows)
            {
                if (row.CanView) result.Add(row.CourseId);
            }
        }
        return result;
    }

    internal static bool IsEditor(HttpContext http, IConfiguration cfg)
    {
        var principal = TaskForgeRequestSecurity.ValidateUser(http, cfg);
        return principal != null && TaskForgeRequestSecurity.HasAnyRole(principal, "Admin", "Editor", "LearningEditor", "SuperAdmin");
    }

}
