using TaskForge.Solutions.Api.Services.Energy;
using System.Text;
using TaskForge.Solutions.Api.Data;
using static TaskForge.Solutions.Api.Services.Common.SolutionsApiCommonService;

namespace TaskForge.Solutions.Api.Endpoints;

internal static partial class SolutionsApiEndpoints
{
    private sealed record CompilerLaunchRequest(Guid SessionId, Guid UserId, string Language, string Code, bool IsAdmin, bool IsAiAccount);

    private static void MapCompilerLaunchInternalEndpoints(WebApplication app)
    {
        app.MapPost("/api/internal/solutions/compiler-launch", async (CompilerLaunchRequest request,
            SolutionsDbContext db, IConfiguration cfg, HttpContext http, NodeTopEnergy energy, ILoggerFactory logs, CancellationToken ct) =>
        {
            if (request.SessionId == Guid.Empty || request.UserId == Guid.Empty ||
                request.Language is not ("cpp" or "csharp" or "java" or "python" or "pascal") ||
                string.IsNullOrEmpty(request.Code) || Encoding.UTF8.GetByteCount(request.Code) > 1024 * 1024)
                return Results.BadRequest(new { code = "INVALID_COMPILER_LAUNCH" });

            // Role/account type comes from the authenticated Execution API, never a browser request.
            var unlimited = request.IsAdmin || (request.IsAiAccount && cfg.GetValue("AiAccounts:UnlimitedTaskEnergy", true));
            var result = await RecordCompilerLaunchAsync(db, cfg, request.SessionId, request.UserId,
                request.Language, request.Code, unlimited, ct, energy, logs.CreateLogger("TaskForge.TaskEnergy"));
            if (result.Conflict) return Results.Conflict(new { code = "COMPILER_SESSION_CONFLICT" });
            WriteQuotaHeaders(http.Response, result.Quota!);
            if (!result.Accepted) return QuotaExceeded(result.Quota!, "Энергия закончилась. Дождитесь восстановления заряда для запуска компилятора.");
            return Results.Ok(new { quota = result.Quota });
        });
    }
}
