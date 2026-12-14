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
            // Every replacement or burst connection must also warm its own catalog.
            // Keep the command bounded and never disable Npgsql session reset.
            builder.UsePhysicalConnectionInitializer(Initialize, InitializeAsync);
        }
        return builder.Build();
    }

    private const string Tables = """
        SELECT schemaname, tablename FROM pg_catalog.pg_tables
        WHERE schemaname = 'public' AND has_table_privilege(
            format('%I.%I', schemaname, tablename), 'SELECT')
        ORDER BY tablename
        """;

    private static string Quote(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";

    private static string WarmStatement(string schema, string table)
        => $"SELECT * FROM {Quote(schema)}.{Quote(table)} LIMIT 0";

    private static void RequireYugabyte(object? version)
    {
        if (version is not string text || !text.Contains("-YB-", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("K3s requires YugabyteDB YSQL.");
    }

    private static void Initialize(NpgsqlConnection connection)
    {
        using (var guard = new NpgsqlCommand("SELECT version()", connection) { CommandTimeout = 30 })
            RequireYugabyte(guard.ExecuteScalar());
        using var tx = connection.BeginTransaction();
        using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, tx) { CommandTimeout = 30 })
            readOnly.ExecuteNonQuery();
        using var batch = new NpgsqlBatch(connection, tx) { Timeout = 60 };
        using (var command = new NpgsqlCommand(Tables, connection, tx) { CommandTimeout = 30 })
        using (var reader = command.ExecuteReader())
            while (reader.Read()) batch.BatchCommands.Add(new NpgsqlBatchCommand(WarmStatement(reader.GetString(0), reader.GetString(1))));
        if (batch.BatchCommands.Count > 0) batch.ExecuteNonQuery();
        tx.Rollback();
    }

    private static async Task InitializeAsync(NpgsqlConnection connection)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = deadline.Token;
        await using (var guard = new NpgsqlCommand("SELECT version()", connection) { CommandTimeout = 30 })
            RequireYugabyte(await guard.ExecuteScalarAsync(ct));
        await using var tx = await connection.BeginTransactionAsync(ct);
        await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, tx) { CommandTimeout = 30 })
            await readOnly.ExecuteNonQueryAsync(ct);
        await using var batch = new NpgsqlBatch(connection, tx) { Timeout = 60 };
        await using (var command = new NpgsqlCommand(Tables, connection, tx) { CommandTimeout = 30 })
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) batch.BatchCommands.Add(new NpgsqlBatchCommand(WarmStatement(reader.GetString(0), reader.GetString(1))));
        if (batch.BatchCommands.Count > 0) await batch.ExecuteNonQueryAsync(ct);
        await tx.RollbackAsync(ct);
    }

    // Hold each connection until all have been opened, otherwise the pool would
    // hand the same already-warm physical connection back to us repeatedly.
    internal static async Task WarmAsync(NpgsqlDataSource source, IConfiguration config, int desired)
    {
        var count = RetainedConnections(config, desired);
        if (count == 0) return;
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var connections = new List<NpgsqlConnection>(count);
        try
        {
            for (var i = 0; i < count; i++)
                connections.Add(await source.OpenConnectionAsync(deadline.Token));
        }
        finally
        {
            foreach (var connection in connections) await connection.DisposeAsync();
        }
    }
}
