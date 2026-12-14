using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using TaskForge.Tasks.Api.Data;

namespace TaskForge.Tasks.Api.Services.Analytics;

// Retention was already best-effort and sampled. Move only that maintenance
// out of the request; event and aggregate persistence still precedes ACK.
internal sealed class AssignmentAnalyticsCleanupQueue(IServiceScopeFactory scopes,
    ILogger<AssignmentAnalyticsCleanupQueue> logger) : BackgroundService
{
    private readonly Channel<Guid> pending = Channel.CreateBounded<Guid>(new BoundedChannelOptions(32)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.DropWrite
    });

    internal void Schedule(Guid assignmentId, int retentionDays)
    {
        if (retentionDays > 0 && Random.Shared.Next(0, 25) == 0)
            pending.Writer.TryWrite(assignmentId);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var id in pending.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<TasksDbContext>();
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(30));
                await CleanupAsync(db, id, deadline.Token);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogWarning("Assignment analytics retention cleanup failed for {AssignmentId}: {ErrorType}", id, ex.GetType().Name); }
        }
    }

    internal static async Task CleanupAsync(TasksDbContext db, Guid id, CancellationToken ct)
    {
        // Read the latest retention policy, not the policy captured by a queued request.
        var row = await db.Assignments.AsNoTracking().Where(x => x.Id == id)
            .Select(x => new { x.AnalyticsSettingsJson }).SingleOrDefaultAsync(ct);
        if (row is null) return;
        var retention = AssignmentAnalyticsSettingsService.FromJson(row.AnalyticsSettingsJson).RetentionDays;
        if (retention <= 0) return;
        var cutoff = DateTimeOffset.UtcNow.AddDays(-retention);
        // Bounded work per pass; never turn a busy database into a full-table
        // maintenance job. The original assignment and age restrictions remain.
        var events = db.AssignmentActivityEvents.Where(x => x.AssignmentId == id && x.CreatedAt < cutoff)
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).Take(500).Select(x => x.Id);
        await db.AssignmentActivityEvents.Where(x => x.AssignmentId == id && x.CreatedAt < cutoff && events.Contains(x.Id)).ExecuteDeleteAsync(ct);
        var snapshots = db.AssignmentCodeSnapshots.Where(x => x.AssignmentId == id && x.CreatedAt < cutoff)
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).Take(500).Select(x => x.Id);
        await db.AssignmentCodeSnapshots.Where(x => x.AssignmentId == id && x.CreatedAt < cutoff && snapshots.Contains(x.Id)).ExecuteDeleteAsync(ct);
        var sessions = db.AssignmentWorkSessions.Where(x => x.AssignmentId == id && x.LastActivityAt < cutoff)
            .OrderBy(x => x.LastActivityAt).ThenBy(x => x.Id).Take(500).Select(x => x.Id);
        await db.AssignmentWorkSessions.Where(x => x.AssignmentId == id && x.LastActivityAt < cutoff && sessions.Contains(x.Id)).ExecuteDeleteAsync(ct);
    }
}
