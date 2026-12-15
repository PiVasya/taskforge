using Microsoft.EntityFrameworkCore;
using TaskForge.Ai.Api.Data;
using TaskForge.Shared.Import;
using TaskForge.Shared.Messaging;

namespace TaskForge.Ai.Api.Services.AccountIntelligence;

// Every API replica may run this worker. A PostgreSQL session lock protects each
// run across nodes. A crashed owner releases its lock, so a different replica
// can recover the run without resetting another replica's live work on startup.
internal sealed class AccountIntelligenceWorker(
    IServiceScopeFactory scopeFactory,
    AccountIntelligenceScanner scanner,
    OperationDispatch dispatch,
    ILogger<AccountIntelligenceWorker> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        dispatch.ConsumeAsync(OperationDispatch.AccountAnalysis, PendingAsync, RunOneAsync, stoppingToken);

    private async Task<Guid[]> PendingAsync(CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AiDbContext>();
        return await db.AccountAnalysisRuns.AsNoTracking()
            .Where(x => x.Status == "queued" || x.Status == "starting" || x.Status == "running")
            .OrderBy(x => x.CreatedAtUtc).Select(x => x.Id).ToArrayAsync(ct);
    }

    private async Task<bool> RunOneAsync(Guid id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var lockScope = scopeFactory.CreateAsyncScope();
        var lockDb = lockScope.ServiceProvider.GetRequiredService<AiDbContext>();
        await using var guard = await PostgresImportLock.TryAcquireAsync(lockDb, $"ai-account-analysis:{id:N}", ct);
        if (guard is null) return false;

        // Lock first, then inspect current state. A completed run can never
        // be revived by a worker that observed an older snapshot.
        var updated = await lockDb.AccountAnalysisRuns
            .Where(x => x.Id == id && (x.Status == "queued" || x.Status == "starting" || x.Status == "running"))
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.Status, "starting")
                .SetProperty(x => x.Phase, "starting")
                .SetProperty(x => x.ProgressPercent, 0)
                .SetProperty(x => x.ErrorJson, (string?)null)
                .SetProperty(x => x.UpdatedAtUtc, DateTimeOffset.UtcNow), ct);
        if (updated == 0) return !await lockDb.AccountAnalysisRuns.AsNoTracking().AnyAsync(x => x.Id == id &&
            (x.Status == "queued" || x.Status == "starting" || x.Status == "running"), ct);

        logger.LogInformation("Claimed account analysis {RunId} under PostgreSQL advisory lock", id);
        await AccountWorkerLease.RunAsync(lockDb, token => scanner.ProcessRunAsync(id, token), logger, ct);
        return !await lockDb.AccountAnalysisRuns.AsNoTracking().AnyAsync(x => x.Id == id &&
            (x.Status == "queued" || x.Status == "starting" || x.Status == "running"), ct);
    }
}
