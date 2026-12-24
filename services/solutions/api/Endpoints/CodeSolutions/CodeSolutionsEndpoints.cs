using TaskForge.Solutions.Api.Services.Energy;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using TaskForge.Realtime;
using TaskForge.Solutions.Api.Contracts;
using TaskForge.Solutions.Api.Data;
using TaskForge.Solutions.Api.Services.Code;
using TaskForge.Solutions.Api.Services.Results;
using static TaskForge.Solutions.Api.Services.Access.SolutionsApiAccessService;
using static TaskForge.Solutions.Api.Services.Common.SolutionsApiCommonService;
using static TaskForge.Solutions.Api.Services.Mapping.SolutionsApiMappingService;
using static TaskForge.Solutions.Api.Services.Results.SolutionsApiResultsService;
using static TaskForge.Solutions.Api.Services.Serialization.SolutionsApiSerializationService;

namespace TaskForge.Solutions.Api.Endpoints;

internal static partial class SolutionsApiEndpoints
{
    private static WebApplication MapCodeSolutionsEndpoints(WebApplication app)
    {
        app.MapPost("/api/code-solutions", async (CodeSolutionSubmitRequest request, HttpContext http, IConfiguration cfg, SolutionsDbContext db, IHttpClientFactory httpFactory, SubmissionLiveProgress liveProgress, CancellationToken ct) =>
        {
            if (request.AssignmentId == Guid.Empty)
                return Problem(400, "ASSIGNMENT_ID_REQUIRED", "code-solutions.validation", "Для code solution требуется assignmentId.");
            return await CodeSolutionService.SubmitAsync(request.AssignmentId, new SubmitRequest(request.Language, request.Code, request.Input, null), http, cfg, db, httpFactory, liveProgress, ct);
        });

        app.MapGet("/api/code-solutions", async (HttpContext http, IConfiguration cfg, SolutionsDbContext db, IHttpClientFactory httpFactory, Guid? assignmentId, int? days, int skip = 0, int take = 50, CancellationToken ct = default) =>
        {
            var uid = CurrentUserId(http, cfg);
            if (uid == null) return Unauthorized();
            var q = db.Submissions.AsNoTracking().Where(x => x.UserId == uid.Value && x.AssignmentId != Guid.Empty && x.SqlSpecVersionId == null);
            if (assignmentId.HasValue) q = q.Where(x => x.AssignmentId == assignmentId.Value);
            if (days.HasValue && days.Value > 0)
            {
                var since = DateTimeOffset.UtcNow.AddDays(-days.Value);
                q = q.Where(x => x.CreatedAt >= since);
            }
            var ordered = q.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id);
            return StreamSolutionHistory(ordered, db, System.Math.Max(0, skip),
                System.Math.Clamp(take, 1, 200), false, IsEditor(http, cfg), cfg, httpFactory, ct);
        });

        app.MapGet("/api/code-solutions/{id:guid}", async (Guid id, int? waitMs, HttpContext http, IConfiguration cfg, SolutionsDbContext db, IHttpClientFactory httpFactory, TaskForge.Solutions.Api.Services.Results.SubmissionCompletionSignal notifications, CancellationToken ct) =>
        {
            var uid = CurrentUserId(http, cfg);
            if (uid == null) return Unauthorized();
            var row = await CodeSolutionService.ReadResultAsync(db, id, uid.Value, waitMs ?? 0, notifications, ct);
            if (row == null) return Microsoft.AspNetCore.Http.Results.NotFound(new { message = "Решение не найдено.", code = "SOLUTION_NOT_FOUND" });
            if (row.UserId != uid.Value) return Microsoft.AspNetCore.Http.Results.Json(new { message = "Нет доступа к этому решению.", code = "SOLUTION_FORBIDDEN" }, statusCode: 403);
            await TaskEnergyResultRecovery.ObserveAsync(http.RequestServices.GetRequiredService<NodeTopEnergy>(), row.Id, row.UserId, row.Status, cfg,
                http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("TaskForge.TaskEnergy"), ct);
            // The solve page already has the definition. Status waits return only
            // the owned result instead of refetching Tasks metadata on every poll.
            if (waitMs.HasValue) return Microsoft.AspNetCore.Http.Results.Ok(ToDto(row, IsEditor(http, cfg)));
            var metadata = await LoadAssignmentMetadataAsync(new[] { row.AssignmentId }, cfg, httpFactory, ct);
            return Microsoft.AspNetCore.Http.Results.Ok(ToDto(row, IsEditor(http, cfg), metadata.GetValueOrDefault(row.AssignmentId)));
        });

        app.MapGet("/api/code-solutions/{id:guid}/events", async (Guid id, HttpContext http, IConfiguration cfg, SolutionsDbContext db, SubmissionLiveProgress liveProgress, CancellationToken ct) =>
        {
            var uid = CurrentUserId(http, cfg);
            if (uid == null) return Unauthorized();
            var knownOwner = liveProgress.IsOwner(id, uid.Value);
            if (knownOwner == false) return Microsoft.AspNetCore.Http.Results.Json(new { code = "SOLUTION_FORBIDDEN" }, statusCode: 403);
            var row = knownOwner == true ? null : await db.Submissions.AsNoTracking()
                .Where(x => x.Id == id && x.AssignmentId != Guid.Empty && x.SqlSpecVersionId == null)
                .Select(x => new { x.UserId, x.Status, x.Score, x.ResultJson })
                .FirstOrDefaultAsync(ct);
            if (knownOwner is null && row is null) return Microsoft.AspNetCore.Http.Results.NotFound(new { code = "SOLUTION_NOT_FOUND" });
            if (row is not null && row.UserId != uid.Value)
                return Microsoft.AspNetCore.Http.Results.Json(new { code = "SOLUTION_FORBIDDEN" }, statusCode: 403);

            if (row is not null && !IsPendingVerdict(row.Status) && !liveProgress.HasFinished(id))
            {
                liveProgress.Publish(id, new SubmissionLiveProgressRequest("claimed"));
                liveProgress.Publish(id, new SubmissionLiveProgressRequest("testing"));
                var testStatuses = ReadLiveTestStatuses(row.ResultJson);
                if (testStatuses.Length > 0)
                    liveProgress.Publish(id, new SubmissionLiveProgressRequest("tests", Tests: testStatuses));
                liveProgress.Publish(id, new SubmissionLiveProgressRequest("finished", Status: row.Status,
                    Score: row.Score, PassedAllTests: string.Equals(row.Status, "Accepted", StringComparison.OrdinalIgnoreCase)));
            }

            var cursor = long.TryParse(http.Request.Headers["Last-Event-ID"].ToString(), out var parsedCursor) ? parsedCursor : 0;
            using var subscription = liveProgress.Observe(id, cursor);
            http.Response.StatusCode = StatusCodes.Status200OK;
            http.Response.ContentType = "text/event-stream; charset=utf-8";
            http.Response.Headers.CacheControl = "no-cache, no-store";
            http.Response.Headers["X-Accel-Buffering"] = "no";
            await http.Response.StartAsync(ct);

            while (!ct.IsCancellationRequested)
            {
                using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(ct);
                heartbeat.CancelAfter(TimeSpan.FromSeconds(15));
                SubmissionLiveEvent evt;
                try { evt = await subscription.ReadAsync(heartbeat.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    await http.Response.WriteAsync(": keepalive\n\n", ct);
                    await http.Response.Body.FlushAsync(ct);
                    continue;
                }

                var json = JsonSerializer.Serialize(evt, JsonOptions());
                await http.Response.WriteAsync($"id: {evt.Sequence}\nevent: progress\ndata: {json}\n\n", ct);
                await http.Response.Body.FlushAsync(ct);
                if (string.Equals(evt.Kind, "finished", StringComparison.Ordinal)) break;
            }
            return Microsoft.AspNetCore.Http.Results.Empty;
        });

        app.MapGet("/api/code-solutions/top", async (Guid assignmentId, HttpContext http, IConfiguration cfg, SolutionsDbContext db, IHttpClientFactory httpFactory, int top = 20, CancellationToken ct = default) =>
        {
            var uid = CurrentUserId(http, cfg);
            if (uid == null) return Unauthorized();
            var isEditor = IsEditor(http, cfg);
            var contract = await LoadCodeSolutionContractAsync(assignmentId, uid.Value, cfg, httpFactory, ct);
            if (contract is null || (!isEditor && !contract.CanView))
                return Microsoft.AspNetCore.Http.Results.NotFound(new { message = "Задание не найдено.", code = "ASSIGNMENT_NOT_FOUND" });

            var limit = System.Math.Clamp(top, 1, 100);
            var canViewCode = isEditor || await db.Submissions.AsNoTracking().AnyAsync(x => x.AssignmentId == assignmentId && x.UserId == uid.Value && x.Status == "Accepted" && x.SqlSpecVersionId == null, ct);
            var ordered = db.Submissions.AsNoTracking()
                .Where(x => x.AssignmentId == assignmentId && x.Status == "Accepted" && x.SqlSpecVersionId == null)
                .OrderByDescending(x => x.Score).ThenBy(x => x.CreatedAt).ThenBy(x => x.Id);
            return Microsoft.AspNetCore.Http.Results.Stream(
                stream => WriteStreamingJsonArrayAsync(stream, async (writer, flushBatchAsync, cancellationToken) =>
                {
                    var metadata = await LoadAssignmentMetadataAsync(new[] { assignmentId }, cfg, httpFactory, cancellationToken);
                    for (var offset = 0; offset < limit; offset += 16)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var wanted = System.Math.Min(16, limit - offset);
                        var batch = await ordered.Skip(offset).Take(wanted).ToListAsync(cancellationToken);
                        if (batch.Count == 0) break;
                        var users = await LoadUserSummariesAsync(
                            batch.Where(x => x.UserId.HasValue).Select(x => x.UserId!.Value), cfg, httpFactory, cancellationToken);
                        foreach (var row in batch)
                        {
                            var dto = ToTopSolutionDto(row, canViewCode || row.UserId == uid.Value,
                                metadata.GetValueOrDefault(row.AssignmentId),
                                row.UserId.HasValue ? users.GetValueOrDefault(row.UserId.Value) : null);
                            JsonSerializer.Serialize(writer, dto, JsonOptions());
                        }
                        await flushBatchAsync(cancellationToken);
                        if (batch.Count < wanted) break;
                    }
                }, ct),
                "application/json; charset=utf-8");
        });

        return app;
    }

    private static bool[] ReadLiveTestStatuses(string? resultJson)
    {
        if (string.IsNullOrWhiteSpace(resultJson)) return [];
        try
        {
            using var document = JsonDocument.Parse(resultJson);
            foreach (var name in new[] { "results", "cases", "testCases" })
                if (document.RootElement.ValueKind == JsonValueKind.Object
                    && document.RootElement.TryGetProperty(name, out var values)
                    && values.ValueKind == JsonValueKind.Array)
                    return values.EnumerateArray().Take(512).Select(IsPassedResult).ToArray();
        }
        catch (JsonException) { }
        return [];
    }
}
