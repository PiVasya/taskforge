using TaskForge.Database;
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
            var assignment = await LocalDatabaseRead.ReadAsync(db, cfg, token => db.Assignments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == assignmentId, token), ct);
            if (assignment is null)
                return Results.NotFound(new { message = "Задание не найдено.", code = "ASSIGNMENT_NOT_FOUND" });

            var userId = TaskForgeRequestSecurity.UserId(http, cfg);
            if (!userId.HasValue) return Results.Unauthorized();
            var access = await AssignmentSubmissionAccessService.LoadAsync(assignment, userId.Value, db, clients, cfg, ct, forRead: true);
            var canEdit = access.CanEdit;
            if (!canEdit && (!access.CanView || (assignment.Type == "sql-test"
                && !await LocalDatabaseRead.ReadAsync(db, cfg, token => db.SqlAssignmentSpecs.AsNoTracking()
                    .AnyAsync(x => x.AssignmentId == assignment.Id && x.PublishedVersionId != null, token), ct))))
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
            // Read publication and assignment from the same historical snapshot.
            // Actual submission resolves its current immutable execution contract separately.
            var row = await LocalDatabaseRead.ReadAsync(db, cfg, token => (from assignment in db.Assignments.AsNoTracking()
                where assignment.Id == assignmentId
                join spec in db.SqlAssignmentSpecs.AsNoTracking() on assignment.Id equals spec.AssignmentId into specs
                from spec in specs.DefaultIfEmpty()
                select new { Assignment = assignment, Published = spec == null ? null : spec.PublishedVersionId })
                .SingleOrDefaultAsync(token), ct);
            if (row is null) return Results.NotFound(new { code = "ASSIGNMENT_NOT_FOUND" });
            var access = await AssignmentSubmissionAccessService.LoadAsync(row.Assignment, userId.Value, db, clients, cfg, ct, forRead: true);
            if (!access.CanEdit && !access.CanView) return Results.NotFound(new { code = "ASSIGNMENT_NOT_FOUND" });
            var type = AssignmentTypedReadService.NormalizeStoredType(row.Assignment);
            if (type == "sql-test" && !row.Published.HasValue)
                return access.CanEdit
                    ? Results.Conflict(new { code = "SQL_NOT_PUBLISHED", message = "SQL-задание ещё не опубликовано." })
                    : Results.NotFound(new { code = "ASSIGNMENT_NOT_FOUND" });

            var solved = access.IsSolved ?? (await LoadSolvedAssignmentIdsAsync(userId.Value, new[] { assignmentId }, db, clients, cfg, ct, displayOnly: true)).Contains(assignmentId);
            var dto = await LocalDatabaseRead.ReadAsync(db, cfg, token => AssignmentTypedReadService.BuildDtoAsync(db, row.Assignment, access.CanEdit, solved, token), ct, !access.CanEdit);
            dto["activityEnabled"] = AssignmentAnalyticsSettingsService.FromJson(row.Assignment.AnalyticsSettingsJson).Mode != "off";
            if (type == "sql-test")
            {
                var payload = await LocalDatabaseRead.ReadAsync(db, cfg, token => sql.ReadAsync(db, assignmentId, row.Published!.Value, token), ct);
                if (!payload.HasValue) return Results.Conflict(new { code = "SQL_NOT_PUBLISHED" });
                dto["sqlSpec"] = JsonNode.Parse(payload.Value.GetRawText());
            }
            return Results.Json(dto, JsonOptions());
        });

        return app;
    }
}
