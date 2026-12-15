using Microsoft.EntityFrameworkCore;
using TaskForge.Ai.Api.Data;
using TaskForge.Shared.Import;
using TaskForge.Shared.Messaging;

namespace TaskForge.Ai.Api.Services.AccountIntelligence;

// Multi-replica safe: an operation can be executed by only one API instance at
// a time. Recovery happens only after its PostgreSQL session lock is released.
// Completed step receipts remain intact, so the coordinator can resume them.
internal sealed class AccountLifecycleWorker(
    IServiceScopeFactory scopeFactory,
    AccountLifecycleCoordinator coordinator,
    OperationDispatch dispatch,
    ILogger<AccountLifecycleWorker> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        dispatch.ConsumeAsync(OperationDispatch.AccountLifecycle, PendingAsync, RunOneAsync, stoppingToken);

    private async Task<Guid[]> PendingAsync(CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AiDbContext>();
        return await db.AccountManagementOperations.AsNoTracking()
            .Where(x => x.Status == "queued" || x.Status == "starting" || x.Status == "running")
            .OrderBy(x => x.CreatedAtUtc).Select(x => x.Id).ToArrayAsync(ct);
    }

    private async Task<bool> RunOneAsync(Guid id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var lockScope = scopeFactory.CreateAsyncScope();
        var lockDb = lockScope.ServiceProvider.GetRequiredService<AiDbContext>();
        await using var guard = await PostgresImportLock.TryAcquireAsync(lockDb, $"ai-account-lifecycle:{id:N}", ct);
        if (guard is null) return false;

        var operation = await lockDb.AccountManagementOperations.AsNoTracking()
            .Where(x => x.Id == id)
            .Select(x => new { x.Status, x.CancelRequested })
            .SingleOrDefaultAsync(ct);
        if (operation is null || operation.Status is not ("queued" or "starting" or "running")) return true;
        if (operation.CancelRequested)
        {
            await lockDb.AccountManagementOperations
                .Where(x => x.Id == id && (x.Status == "queued" || x.Status == "starting" || x.Status == "running"))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.Status, "cancelled")
                    .SetProperty(x => x.Phase, "cancelled")
                    .SetProperty(x => x.CompletedAtUtc, DateTimeOffset.UtcNow)
                    .SetProperty(x => x.UpdatedAtUtc, DateTimeOffset.UtcNow), ct);
            return true;
        }

        var updated = await lockDb.AccountManagementOperations
            .Where(x => x.Id == id && !x.CancelRequested &&
                (x.Status == "queued" || x.Status == "starting" || x.Status == "running"))
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.Status, "starting")
                .SetProperty(x => x.Phase, "starting")
                .SetProperty(x => x.UpdatedAtUtc, DateTimeOffset.UtcNow), ct);
        if (updated == 0) return !await lockDb.AccountManagementOperations.AsNoTracking().AnyAsync(x => x.Id == id &&
            (x.Status == "queued" || x.Status == "starting" || x.Status == "running"), ct);

        logger.LogInformation("Claimed account lifecycle {OperationId} under PostgreSQL advisory lock", id);
        await AccountWorkerLease.RunAsync(lockDb, token => coordinator.ProcessOperationAsync(id, token), logger, ct);
        return !await lockDb.AccountManagementOperations.AsNoTracking().AnyAsync(x => x.Id == id &&
            (x.Status == "queued" || x.Status == "starting" || x.Status == "running"), ct);
    }
}
