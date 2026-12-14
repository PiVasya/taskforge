using System.Text.Json.Nodes;
using TaskForge.Tasks.Api.Services.Access;
using TaskForge.Tasks.Api.Services.Analytics;
using static TaskForge.Tasks.Api.Services.Results.AssignmentApiResultsService;
using static TaskForge.Tasks.Api.Services.Serialization.AssignmentApiSerializationService;
using Microsoft.EntityFrameworkCore;
using TaskForge.Tasks.Api.Data;
using TaskForge.Tasks.Api.Services.Runtime;
using static TaskForge.Tasks.Api.Services.Access.AssignmentApiAccessService;

namespace TaskForge.Tasks.Api.Endpoints;

internal static partial class AssignmentApiEndpoints
{
    private static WebApplication MapAssignmentRuntimeMetadataEndpoints(WebApplication app)
    {
        app.MapGet("/api/assignments/{assignmentId:guid}/runtime-meta", async (
            Guid assignmentId,
            HttpContext http,
            IConfiguration cfg,
            TasksDbContext db,
            IHttpClientFactory clients,
            CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var assignment = await db.Assignments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == assignmentId, ct);
            if (assignment is null)
                return Results.NotFound(new { message = "Задание не найдено.", code = "ASSIGNMENT_NOT_FOUND" });

            var canEdit = await CanUserEditCourseAsync(assignment.CourseId, http, cfg, clients, ct);
            if (!canEdit && !await CanUserAccessAssignmentAsync(assignment, http, cfg, db, clients, ct))
                return Results.NotFound(new { message = "Задание не найдено.", code = "ASSIGNMENT_NOT_FOUND" });

            var type = AssignmentTypedReadService.NormalizeStoredType(assignment);
            var route = type switch
            {
                "code-test" => "code-assignments",
                "image-test" => "image-assignments",
                "test" => "test-assignments",
                "math" => "math-assignments",
                "sql-test" => "sql-assignments",
                _ => throw new InvalidOperationException($"Unsupported assignment type '{type}'.")
            };
            return Results.Ok(new { assignmentId = assignment.Id, assignment.CourseId, type, route, canEdit });
        });

        app.MapGet("/api/assignments/{assignmentId:guid}/solve", async (
            Guid assignmentId, HttpContext http, IConfiguration cfg, TasksDbContext db,
            IHttpClientFactory clients, SqlPublicAssignmentReader sql, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var userId = TaskForgeRequestSecurity.UserId(http, cfg);
            if (!userId.HasValue) return Results.Unauthorized();
            // Always read current publication together with the assignment. Cache
            // neither permissions nor the mutable publication pointer.
            var row = await (from assignment in db.Assignments.AsNoTracking()
                where assignment.Id == assignmentId
                join spec in db.SqlAssignmentSpecs.AsNoTracking() on assignment.Id equals spec.AssignmentId into specs
                from spec in specs.DefaultIfEmpty()
                select new { Assignment = assignment, Published = spec == null ? null : spec.PublishedVersionId })
                .SingleOrDefaultAsync(ct);
            if (row is null) return Results.NotFound(new { code = "ASSIGNMENT_NOT_FOUND" });
            var access = await AssignmentSubmissionAccessService.LoadAsync(row.Assignment, userId.Value, db, clients, cfg, ct, forRead: true);
            if (!access.CanEdit && !access.CanView) return Results.NotFound(new { code = "ASSIGNMENT_NOT_FOUND" });
            var type = AssignmentTypedReadService.NormalizeStoredType(row.Assignment);
            if (type == "sql-test" && !row.Published.HasValue)
                return access.CanEdit
                    ? Results.Conflict(new { code = "SQL_NOT_PUBLISHED", message = "SQL-задание ещё не опубликовано." })
                    : Results.NotFound(new { code = "ASSIGNMENT_NOT_FOUND" });

            var solved = access.IsSolved ?? (await LoadSolvedAssignmentIdsAsync(userId.Value, new[] { assignmentId }, db, clients, cfg, ct)).Contains(assignmentId);
            var dto = await AssignmentTypedReadService.BuildDtoAsync(db, row.Assignment, access.CanEdit, solved, ct);
            dto["activityEnabled"] = AssignmentAnalyticsSettingsService.FromJson(row.Assignment.AnalyticsSettingsJson).Mode != "off";
            if (type == "sql-test")
            {
                var payload = await sql.ReadAsync(db, assignmentId, row.Published!.Value, ct);
                if (!payload.HasValue) return Results.Conflict(new { code = "SQL_NOT_PUBLISHED" });
                dto["sqlSpec"] = JsonNode.Parse(payload.Value.GetRawText());
            }
            return Results.Json(dto, JsonOptions());
        });

        return app;
    }
}
