using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace TaskForge.Database;

/// <summary>One DI-owned pool per service. Never change transaction or reset semantics.</summary>
internal static class PersistentDatabasePool
{
    internal static int RetainedConnections(IConfiguration config, int desired)
    {
        if (!config.GetValue("Database:RequireYugabyte", false) ||
            config.GetValue("Database:MigrationJobOnly", false) ||
            config.GetValue("Database:MigrateOnStartup", false) ||
            config.GetValue("Database:EnsureCreated", false)) return 0;
        var settings = new NpgsqlConnectionStringBuilder(config.GetConnectionString("DefaultConnection"));
        return settings.Pooling ? global::System.Math.Min(settings.MaxPoolSize, global::System.Math.Max(settings.MinPoolSize, desired)) : 0;
    }

    internal static NpgsqlDataSource Create(IConfiguration config, int desired)
    {
        var connectionString = config.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("DefaultConnection is not configured.");
        var builder = new NpgsqlDataSourceBuilder(connectionString);
        var retained = RetainedConnections(config, desired);
        if (retained > 0)
        {
            builder.ConnectionStringBuilder.MinPoolSize = retained;
            builder.ConnectionStringBuilder.ConnectionLifetime = 0;
            // The TServer owns catalog preloading. Never replay application SQL
            // on a physical open, a pool rent or a reconnection.
            if (string.IsNullOrWhiteSpace(builder.ConnectionStringBuilder.ApplicationName))
            {
                var service = typeof(PersistentDatabasePool).Assembly.GetName().Name ?? "TaskForge";
                var name = service + "/" + Environment.MachineName;
                builder.ConnectionStringBuilder.ApplicationName = new string(name
                    .Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '/')
                    .Take(63).ToArray());
            }
            builder.UsePhysicalConnectionInitializer(Initialize, InitializeAsync);
        }
        return builder.Build();
    }

    private static void RequireYugabyte(object? version)
    {
        if (version is not string text || !text.Contains("-YB-", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("K3s requires YugabyteDB YSQL.");
    }

    private static void Initialize(NpgsqlConnection connection)
    {
        using (var guard = new NpgsqlCommand("SELECT version()", connection) { CommandTimeout = 30 })
            RequireYugabyte(guard.ExecuteScalar());
    }

    private static async Task InitializeAsync(NpgsqlConnection connection)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = deadline.Token;
        await using (var guard = new NpgsqlCommand("SELECT version()", connection) { CommandTimeout = 30 })
            RequireYugabyte(await guard.ExecuteScalarAsync(ct));
    }

    // Retain distinct physical sessions. Limit simultaneous authentication and
    // catalog loads per process even when multiple API pods start together.
    internal static async Task WarmAsync(NpgsqlDataSource source, IConfiguration config, int desired)
    {
        var count = RetainedConnections(config, desired);
        if (count == 0) return;
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var started = Stopwatch.GetTimestamp();
        var connections = new NpgsqlConnection?[count];
        try
        {
            await Parallel.ForEachAsync(Enumerable.Range(0, count),
                new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = deadline.Token },
                async (slot, ct) =>
                {
                    connections[slot] = await source.OpenConnectionAsync(ct);
                });
        }
        finally
        {
            // Parallel.ForEachAsync joins the in-flight opens before cleanup,
            // including the case where one open fails or the deadline expires.
            await Task.WhenAll(connections.OfType<NpgsqlConnection>().Select(c => c.DisposeAsync().AsTask()));
        }
        Console.WriteLine(FormattableString.Invariant(
            $"TFDB pool-ready connections={count} durationMs={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1}"));
    }
}
