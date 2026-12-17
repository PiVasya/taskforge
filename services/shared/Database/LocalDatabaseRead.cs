using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace TaskForge.Database;

/// <summary>Measures materialized reads against the local PostgreSQL primary.</summary>
internal static class LocalDatabaseRead
{
    internal static bool Enabled(IConfiguration configuration) =>
        configuration.GetValue("Database:RequirePgEdge", false)
        && configuration.GetValue("Database:LocalIdentityReadEnabled", false);

    internal static async Task<T> ReadAsync<T>(DbContext db, IConfiguration configuration,
        Func<CancellationToken, Task<T>> read, CancellationToken ct, bool displayOnly = true)
    {
        _ = db;
        _ = configuration;
        if (!displayOnly) return await read(ct);

        return await TaskForgeLatency.MeasureAsync("db.display", "local-postgres", () => read(ct));
    }
}
