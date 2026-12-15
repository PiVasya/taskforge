using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using StackExchange.Redis;
using TaskForge.Solutions.Api.Contracts;
using TaskForge.Solutions.Api.Data;
using static TaskForge.Solutions.Api.Services.Common.SolutionsApiCommonService;

namespace TaskForge.Solutions.Api.Services.Energy;

internal sealed record TaskEnergyReceipt(Guid UserId, Guid OperationId, Guid Token, string Kind, int Amount);
internal sealed record TaskEnergyMutation(QuotaMutationResult Result, TaskEnergyReceipt? Receipt);

internal sealed partial class NodeTopEnergy
{
    private const string PendingKey = "energy:tasks:pending-results";
    private static RedisKey ReceiptKey(Guid id) => $"energy:tasks:receipt:{id:N}";

    internal Task<QuotaView> TaskStatusAsync(Guid user, IConfiguration cfg, CancellationToken ct)
        => WithDatabaseAsync(async db => (await ExecuteTaskAsync(db, user, "status", QuotaPolicy(cfg, "tasks"),
            null, 1, ct)).Result.quota, ct);

    internal Task<TaskEnergyMutation> ReserveTaskAsync(Guid user, Guid id, string kind, int amount,
        IConfiguration cfg, CancellationToken ct)
    {
        var receipt = new TaskEnergyReceipt(user, id, kind == "sync" ? id : Guid.NewGuid(), kind, amount);
        return WithDatabaseAsync(db => ExecuteTaskAsync(db, user, "reserve", QuotaPolicy(cfg, "tasks"), receipt, amount, ct), ct);
    }

    internal Task<TaskEnergyMutation> CompleteTaskAsync(TaskEnergyReceipt receipt, bool refund, IConfiguration cfg, CancellationToken ct)
        => WithDatabaseAsync(db => ExecuteTaskAsync(db, receipt.UserId, refund ? "refund" : "settle",
            QuotaPolicy(cfg, "tasks"), receipt, receipt.Amount, ct), ct);

    internal Task<TaskEnergyReceipt?> FindReceiptAsync(Guid id, CancellationToken ct)
        => WithDatabaseAsync(async db => ParseReceipt(id, (await db.StringGetAsync(ReceiptKey(id)).WaitAsync(ct)).ToString()), ct);

    internal Task<IReadOnlyList<TaskEnergyReceipt>> DueReceiptsAsync(CancellationToken ct)
        => WithDatabaseAsync(async db =>
        {
            var values = (RedisResult[])(await db.ScriptEvaluateAsync(DueScript, [PendingKey]).WaitAsync(ct))!;
            var receipts = new List<TaskEnergyReceipt>(values.Length / 2);
            for (var i = 0; i + 1 < values.Length; i += 2)
                if (Guid.TryParseExact((string?)values[i], "N", out var id) && ParseReceipt(id, (string?)values[i + 1]) is { } receipt)
                    receipts.Add(receipt);
            return (IReadOnlyList<TaskEnergyReceipt>)receipts;
        }, ct);

    private static TaskEnergyReceipt? ParseReceipt(Guid id, string? value)
    {
        var parts = value?.Split(':');
        return parts is { Length: 5 } && parts[4] == "charged" &&
            Guid.TryParseExact(parts[0], "N", out var user) && Guid.TryParseExact(parts[1], "N", out var token) &&
            int.TryParse(parts[2], out var amount) && amount > 0 && (parts[3] is "sync" or "submission")
            ? new TaskEnergyReceipt(user, id, token, parts[3], amount) : null;
    }

    internal static async Task<TaskEnergyMutation> ExecuteTaskAsync(StackExchange.Redis.IDatabase db, Guid user, string operation,
        (int Capacity, TimeSpan Interval) policy, TaskEnergyReceipt? receipt, int amount, CancellationToken ct)
    {
        if (user == Guid.Empty || (receipt is not null && (receipt.UserId != user || receipt.OperationId == Guid.Empty || receipt.Token == Guid.Empty)))
            throw new ArgumentException("Invalid task energy receipt.");
        RedisKey balance = $"energy:tasks:{user:N}";
        RedisKey[] keys = receipt is null ? [balance] : [balance, ReceiptKey(receipt.OperationId), PendingKey];
        RedisValue[] args = [operation, policy.Capacity, (long)policy.Interval.TotalMilliseconds,
            System.Math.Clamp(amount, 1, policy.Capacity), user.ToString("N"), receipt?.OperationId.ToString("N") ?? "",
            receipt?.Token.ToString("N") ?? "", receipt?.Kind ?? ""];
        ct.ThrowIfCancellationRequested();
        var raw = await TaskForgeLatency.MeasureAsync("redis", "energy.tasks", () => db.ScriptEvaluateAsync(TaskScript, keys, args).WaitAsync(ct));
        var values = (RedisResult[])raw!;
        var accepted = (long)values[0] == 1;
        var remaining = (int)(long)values[1];
        var actual = accepted && receipt is not null && operation == "reserve"
            ? receipt with { Token = Guid.ParseExact(((string?)values[4])!, "N"), Amount = System.Math.Clamp(amount, 1, policy.Capacity) }
            : null;
        return new TaskEnergyMutation(new QuotaMutationResult(accepted,
            new QuotaView("tasks", remaining, policy.Capacity, (int)(long)values[2],
                DateTimeOffset.FromUnixTimeMilliseconds((long)values[3]), remaining > 0)), actual);
    }

    // Only a CONFIRMED rollback permits immediate compensation. A failed COMMIT
    // has an unknown outcome and must be reconciled using the durable result.
    internal static async Task CommitAdmissionAsync(SolutionsDbContext db, IDbContextTransaction tx,
        NodeTopEnergy energy, TaskEnergyReceipt? receipt, IConfiguration cfg, ILogger logger, CancellationToken ct)
    {
        try { await db.SaveChangesAsync(ct); }
        catch
        {
            if (receipt is not null)
            {
                try
                {
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await tx.RollbackAsync(deadline.Token);
                    await energy.CompleteTaskAsync(receipt, true, cfg, deadline.Token);
                }
                catch (Exception ex) { logger.LogWarning("Task energy rollback compensation unresolved: {ErrorType}", ex.GetType().Name); }
            }
            throw;
        }
        await tx.CommitAsync(ct);
    }
}
