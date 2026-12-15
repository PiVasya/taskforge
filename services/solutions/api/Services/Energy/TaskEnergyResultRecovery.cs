using Microsoft.EntityFrameworkCore;
using TaskForge.Solutions.Api.Contracts;
using TaskForge.Solutions.Api.Data;
using TaskForge.Solutions.Api.Domain;
using static TaskForge.Solutions.Api.Services.Results.SolutionsApiResultsService;

namespace TaskForge.Solutions.Api.Services.Energy;

// A result is durable independently of the ephemeral energy receipt. Reconcile
// only receipts from THIS Redis, and only against already committed verdicts.
// This also recovers a verdict delivered on a different Solutions replica.
internal static class TaskEnergyResultRecovery
{
    private static bool IsCompleted(string? status) => IsTerminalVerdict(status) ||
        status == SolutionSubmission.CompilerLaunchStatus;

    internal static async Task<QuotaView?> ObserveAsync(NodeTopEnergy energy, Guid id, Guid? user,
        string? status, IConfiguration cfg, ILogger logger, CancellationToken ct)
    {
        if (!IsCompleted(status)) return null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            var receipt = await energy.FindReceiptAsync(id, timeout.Token);
            if (receipt is null || receipt.Kind != "submission") return null;
            return await ResolveAsync(energy, receipt, user, status, cfg, timeout.Token);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Local task energy result reconciliation deferred: {ErrorType}", ex.GetType().Name);
            return null;
        }
    }

    internal static async Task ReconcileAsync(NodeTopEnergy energy, SolutionsDbContext db, IConfiguration cfg,
        CancellationToken ct)
    {
        var pending = await energy.DueReceiptsAsync(ct);
        if (pending.Count == 0) return;
        var ids = pending.Select(x => x.OperationId).ToArray();
        // Recovery is a STRONG read of committed submission status, not of a
        // quota table. No missing/uncommitted row is treated as a failed job.
        var rows = await db.Submissions.AsNoTracking().Where(x => ids.Contains(x.Id))
            .Select(x => new { x.Id, x.UserId, x.Status }).ToDictionaryAsync(x => x.Id, ct);
        foreach (var receipt in pending)
            if (rows.TryGetValue(receipt.OperationId, out var row) && IsCompleted(row.Status))
                await ResolveAsync(energy, receipt, row.UserId, row.Status, cfg, ct);
    }

    private static async Task<QuotaView?> ResolveAsync(NodeTopEnergy energy, TaskEnergyReceipt receipt,
        Guid? user, string? status, IConfiguration cfg, CancellationToken ct)
    {
        // An account merge/delete must never credit a different user or recreate
        // the old user's entitlement. Old local balances expire naturally.
        var refund = user == receipt.UserId && string.Equals(status, "JudgeUnavailable", StringComparison.OrdinalIgnoreCase);
        var mutation = await energy.CompleteTaskAsync(receipt, refund, cfg, ct);
        return mutation.Result.consumed ? mutation.Result.quota : null;
    }
}
