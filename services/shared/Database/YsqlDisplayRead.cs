using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace TaskForge.Database;

/// <summary>Reviewed, materialized display reads only. Never use for write admission,
/// session/role checks, authoring, live verdicts, or a deferred query/stream.</summary>
internal static class YsqlDisplayRead
{
    internal static bool Enabled(IConfiguration configuration) =>
        configuration.GetValue("Database:RequireYugabyte", false) &&
        configuration.GetValue("Database:DisplayFollowerReads", false) &&
        !configuration.GetValue("Database:MigrationJobOnly", false);

    internal static async Task<T> ReadAsync<T>(DbContext db, IConfiguration configuration,
        Func<CancellationToken, Task<T>> read, CancellationToken ct, bool displayOnly = true)
    {
        if (!displayOnly || !Enabled(configuration)) return await read(ct);
        if (db.Database.CurrentTransaction is not null)
            throw new InvalidOperationException("Display reads must not enter an existing transaction.");

        // The connection stays rented only for local SQL. SET LOCAL is scoped to
        // the transaction, including rollback/cancellation and Npgsql pool reuse.
        // Never set the follower GUC at data-source or session level.
        return await TaskForgeLatency.MeasureAsync("db.display", "stale30", async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
            await db.Database.ExecuteSqlRawAsync("""
                SET TRANSACTION READ ONLY;
                SET LOCAL yb_follower_read_staleness_ms = 30000;
                SET LOCAL yb_read_from_followers = true;
                SET LOCAL statement_timeout = '8s';
                """, ct);
            var result = await read(ct);
            await tx.CommitAsync(ct);
            return result;
        });
    }
}
