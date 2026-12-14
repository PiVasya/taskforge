using Microsoft.EntityFrameworkCore;
using TaskForge.Execution.Api.Data;

namespace TaskForge.Execution.Api.Services.Results;

// One cursor per recovery loop/kind. A rejected old result must not monopolize
// the first bounded page and starve other recoverable completion notifications.
internal sealed class ExecutionResultRecoveryCursor
{
    private DateTimeOffset? after;
    private Guid afterId;

    internal async Task<Guid[]> TakeAsync(ExecutionDbContext db, string kind, int size, CancellationToken ct)
    {
        var pending = db.ExecutionJobs.AsNoTracking()
            .Where(x => x.Kind == kind && x.Status != "delivered" && x.CompletedAt != null);
        var completedAfter = after;
        var idAfter = afterId;
        var page = completedAfter.HasValue
            ? pending.Where(x => x.CompletedAt > completedAfter
                || (x.CompletedAt == completedAfter && x.Id.CompareTo(idAfter) > 0))
            : pending;
        var rows = await page.OrderBy(x => x.CompletedAt).ThenBy(x => x.Id)
            .Select(x => new { x.Id, x.CompletedAt }).Take(Math.Clamp(size, 1, 256)).ToArrayAsync(ct);
        if (rows.Length == 0 && completedAfter.HasValue)
        {
            after = null;
            rows = await pending.OrderBy(x => x.CompletedAt).ThenBy(x => x.Id)
                .Select(x => new { x.Id, x.CompletedAt }).Take(Math.Clamp(size, 1, 256)).ToArrayAsync(ct);
        }
        if (rows.Length > 0)
        {
            after = rows[^1].CompletedAt;
            afterId = rows[^1].Id;
        }
        return rows.Select(x => x.Id).ToArray();
    }
}
