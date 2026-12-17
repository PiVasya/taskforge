using TaskForge.Database;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TaskForge.Sql;
using TaskForge.Tasks.Api.Contracts;
using TaskForge.Tasks.Api.Data;
using TaskForge.Tasks.Api.Domain.Sql;
using TaskForge.Tasks.Api.Services.Runtime;
using static TaskForge.Tasks.Api.Services.Serialization.AssignmentApiSerializationService;

namespace TaskForge.Tasks.Api.Endpoints;

internal static partial class AssignmentApiEndpoints
{
    private static WebApplication MapSqlAssignmentRuntimeEndpoints(WebApplication app)
    {
        app.MapGet("/api/sql-assignments/{assignmentId:guid}", async (
            Guid assignmentId, HttpContext http, IConfiguration cfg, TasksDbContext db, IHttpClientFactory clients, SqlPublicAssignmentReader sql, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var loaded = await RequireTypedAssignmentForRuntimeAsync(assignmentId, "sql-test", http, cfg, db, clients, ct);
            if (loaded.Error is not null) return loaded.Error;
            var root = await LocalDatabaseRead.ReadAsync(db, cfg, token => db.SqlAssignmentSpecs.AsNoTracking().SingleOrDefaultAsync(x => x.AssignmentId == assignmentId, token), ct);
            if (root?.PublishedVersionId is null)
                return Results.Conflict(new { code = "SQL_NOT_PUBLISHED", message = "SQL-задание ещё не опубликовано." });
            var payload = await LocalDatabaseRead.ReadAsync(db, cfg, token => sql.ReadAsync(db, assignmentId, root.PublishedVersionId.Value, token), ct);
            return payload.HasValue ? Results.Json(payload.Value, JsonOptions())
                : Results.Conflict(new { code = "SQL_NOT_PUBLISHED" });
        });

        app.MapGet("/api/sql-assignments/{assignmentId:guid}/solve-shell", async (
            Guid assignmentId, HttpContext http, IConfiguration cfg, TasksDbContext db, IHttpClientFactory clients, CancellationToken ct) =>
        {
            var loaded = await RequireTypedAssignmentForRuntimeAsync(assignmentId, "sql-test", http, cfg, db, clients, ct);
            if (loaded.Error is not null) return loaded.Error;
            var solved = await IsSolvedForCurrentUserAsync(loaded.Assignment!, http, cfg, db, clients, ct);
            return Results.Json(await LocalDatabaseRead.ReadAsync(db, cfg, token => AssignmentTypedReadService.BuildSolveShellAsync(db, loaded.Assignment!, loaded.IncludeSensitive, solved, "/api/sql-assignments", token), ct, !loaded.IncludeSensitive), JsonOptions());
        });

        app.MapGet("/api/sql-assignments/{assignmentId:guid}/statement", async (
            Guid assignmentId, HttpContext http, IConfiguration cfg, TasksDbContext db, IHttpClientFactory clients, CancellationToken ct) =>
        {
            var loaded = await RequireTypedAssignmentForRuntimeAsync(assignmentId, "sql-test", http, cfg, db, clients, ct);
            if (loaded.Error is not null) return loaded.Error;
            return Results.Json(await LocalDatabaseRead.ReadAsync(db, cfg, token => AssignmentTypedReadService.BuildStatementAsync(db, loaded.Assignment!, loaded.IncludeSensitive, token), ct, !loaded.IncludeSensitive), JsonOptions());
        });

        app.MapGet("/api/sql-assignments/{assignmentId:guid}/tests", async (
            Guid assignmentId, HttpContext http, IConfiguration cfg, TasksDbContext db, IHttpClientFactory clients, CancellationToken ct) =>
        {
            var loaded = await RequireTypedAssignmentForRuntimeAsync(assignmentId, "sql-test", http, cfg, db, clients, ct);
            if (loaded.Error is not null) return loaded.Error;
            return Results.Json(await LocalDatabaseRead.ReadAsync(db, cfg, token => AssignmentTypedReadService.BuildTestsAsync(db, loaded.Assignment!, loaded.IncludeSensitive, token), ct, !loaded.IncludeSensitive), JsonOptions());
        });


        return app;
    }
}
