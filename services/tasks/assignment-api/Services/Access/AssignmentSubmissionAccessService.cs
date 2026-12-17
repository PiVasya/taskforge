using TaskForge.Database;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TaskForge.Tasks.Api.Contracts;
using TaskForge.Tasks.Api.Data;
using TaskForge.Tasks.Api.Domain;
using TaskForge.Tasks.Api.Domain.Sql;
using static TaskForge.Tasks.Api.Services.Access.AssignmentApiAccessService;
using static TaskForge.Tasks.Api.Services.Common.AssignmentApiCommonService;
using static TaskForge.Tasks.Api.Services.Mapping.AssignmentApiMappingService;
using static TaskForge.Tasks.Api.Services.Results.AssignmentApiResultsService;
using static TaskForge.Tasks.Api.Services.Serialization.AssignmentApiSerializationService;

namespace TaskForge.Tasks.Api.Services.Access;

/// <summary>Fresh permissions for submission; no cached positive authorization.</summary>
internal static class AssignmentSubmissionAccessService
{
    internal sealed record Decision(bool CanView, bool CanEdit, bool? IsSolved = null);

    internal sealed class Context
    {
        public Guid RootCourseId { get; set; }
        public Guid RequestedCourseId { get; set; }
        public Guid UserId { get; set; }
        public int Version { get; set; }
        public JsonElement? Document { get; set; }
        public DateTimeOffset? UpdatedAt { get; set; }
        public Guid? UpdatedBy { get; set; }
        public CourseTreeResponse Tree { get; set; } = new();
        public CourseAccessDto[] Access { get; set; } = [];
    }

    internal static async Task<Decision> LoadAsync(Assignment assignment, Guid userId,
        TasksDbContext db, IHttpClientFactory clients, IConfiguration cfg, CancellationToken ct, bool forRead = false)
    {
        var url = ServiceUrl(cfg, "EducationApi", "http://education-api:8080").TrimEnd('/');
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"{url}/api/internal/courses/{assignment.CourseId:D}/submission-context/{userId:D}{(forRead ? "?displayOnly=true" : "")}");
        AddInternalKey(request, cfg);
        using var response = await clients.CreateClient().SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            // Older Education replicas can still serve requests during a rolling
            // update. Only a missing route uses the original authoritative path;
            // transport/auth failures never turn into a permissive decision.
            var course = await LoadCourseAccessAsync(assignment.CourseId, userId, clients, cfg, ct, displayOnly: forRead);
            if (forRead && course?.CanEdit == true && await ConfirmSensitiveReadAsync(assignment, userId, db, clients, cfg, ct))
                return new Decision(true, true);
            var evaluation = assignment.IsVisible && course?.CanView == true
                ? await CourseMapProgressionService.LoadEvaluationAsync(assignment.CourseId, userId, db, clients, cfg, ct, displayOnly: forRead)
                : null;
            return new Decision(assignment.IsVisible && evaluation?.VisibleAssignmentIds.Contains(assignment.Id) == true,
                !forRead && course?.CanEdit == true, evaluation?.SolvedAssignmentIds.Contains(assignment.Id));
        }
        response.EnsureSuccessStatusCode();
        var context = await response.Content.ReadFromJsonAsync<Context>(JsonOptions(), ct)
            ?? throw new HttpRequestException("Education returned no submission context.");

        var basic = BasicDecision(assignment, userId, context);
        // Educational visibility may be stale. Hidden checks and draft/editor
        // data cannot be authorized by a stale role/ownership snapshot.
        if (forRead && basic.CanEdit && await ConfirmSensitiveReadAsync(assignment, userId, db, clients, cfg, ct))
            return basic with { CanEdit = true };
        if (!basic.CanView || !RequiresProgression(context))
            return forRead ? basic with { CanEdit = false } : basic;
        var accessible = AccessibleCourseIds(context, userId);
        var rows = await LocalDatabaseRead.ReadAsync(db, cfg, token => db.Assignments.AsNoTracking()
            .Where(x => accessible.Contains(x.CourseId) && x.IsVisible
                && (x.Type != SqlTaskTypes.SqlTest
                    || db.SqlAssignmentSpecs.Any(spec => spec.AssignmentId == x.Id && spec.PublishedVersionId != null)))
            .Select(x => new CourseMapProgressionService.AssignmentProgressionRow(
                x.Id, x.CourseId, x.Title, x.Type, x.Language, x.Tags, x.Description, x.IsVisible, x.Sort))
            .ToListAsync(token), ct, forRead);
        var solved = await LoadSolvedAssignmentIdsAsync(userId, rows.Select(x => x.Id), db, clients, cfg, ct, displayOnly: forRead);
        var decision = Evaluate(assignment, userId, context, rows, solved) with { IsSolved = solved.Contains(assignment.Id) };
        return forRead ? decision with { CanEdit = false } : decision;
    }

    private static async Task<bool> ConfirmSensitiveReadAsync(Assignment assignment, Guid userId,
        TasksDbContext db, IHttpClientFactory clients, IConfiguration cfg, CancellationToken ct)
    {
        // A stale assignment may already have moved to another course. Verify the
        // current ownership anchor before allowing any sensitive spec fields.
        if (!await db.Assignments.AsNoTracking().AnyAsync(x => x.Id == assignment.Id
            && x.CourseId == assignment.CourseId && x.Type == assignment.Type, ct)) return false;
        return await LoadCourseEditAuthorityAsync(assignment.CourseId, userId, clients, cfg, ct);
    }

    internal static bool RequiresProgression(Context context)
        => context.Document is { ValueKind: JsonValueKind.Object };

    private static HashSet<Guid> AccessibleCourseIds(Context context, Guid userId)
        => context.Access.Where(x => x.UserId == userId && x.CanView
                && context.Tree.CourseIds.Contains(x.CourseId)).Select(x => x.CourseId).ToHashSet();

    internal static Decision BasicDecision(Assignment assignment, Guid userId, Context context)
    {
        if (userId == Guid.Empty || context.UserId != userId || context.RequestedCourseId != assignment.CourseId
            || context.RootCourseId == Guid.Empty || context.Tree.CourseId != context.RootCourseId
            || !context.Tree.CourseIds.Contains(assignment.CourseId)
            || context.Tree.Courses.All(x => x.Id != assignment.CourseId)) return new Decision(false, false);
        var course = context.Access.SingleOrDefault(x => x.CourseId == assignment.CourseId && x.UserId == userId);
        return new Decision(assignment.IsVisible && course?.CanView == true, course?.CanEdit == true);
    }

    internal static Decision Evaluate(Assignment assignment, Guid userId, Context context,
        List<CourseMapProgressionService.AssignmentProgressionRow> rows, HashSet<Guid> solved)
    {
        var basic = BasicDecision(assignment, userId, context);
        if (!basic.CanView || !RequiresProgression(context)) return basic;
        var evaluation = CourseMapProgressionService.EvaluatePrepared(context.RootCourseId, assignment.CourseId,
            context.Version, context.Document!.Value, context.Tree, AccessibleCourseIds(context, userId), rows,
            solved, context.UpdatedAt, context.UpdatedBy, userId, includeLearningDocument: false);
        return new Decision(evaluation.VisibleCourseIds.Contains(assignment.CourseId)
            && evaluation.VisibleAssignmentIds.Contains(assignment.Id), basic.CanEdit);
    }
}
