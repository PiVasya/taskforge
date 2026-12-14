using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;

namespace TaskForge.Testing;

/// <summary>Isolated model tables in an already disposable PostgreSQL/YSQL test database.</summary>
public sealed class DisposablePostgresSchema : IAsyncDisposable
{
    private readonly DbContext db;
    private readonly string name = "tf_test_" + Guid.NewGuid().ToString("N");
    private bool created;

    private DisposablePostgresSchema(DbContext context) => db = context;

    public static async Task<DisposablePostgresSchema> CreateAsync(DbContext db, CancellationToken ct = default)
    {
        if (db.Database.CurrentTransaction is not null)
            throw new InvalidOperationException("Test schema setup must run outside a transaction.");
        var schema = new DisposablePostgresSchema(db);
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            // These identifiers contain only a fixed prefix and generated hex.
            await schema.ExecuteAsync($"CREATE SCHEMA \"{schema.name}\"", ct);
            schema.created = true;
            await schema.ExecuteAsync($"SET search_path TO \"{schema.name}\"", ct);

            // YSQL need not enable experimental transactional DDL for this test.
            // Use EF's generated commands separately without a transaction, and
            // clean up explicitly instead of assuming ROLLBACK undoes DDL.
            var model = db.GetService<IDesignTimeModel>().Model;
            var operations = db.GetService<IMigrationsModelDiffer>()
                .GetDifferences(null, model.GetRelationalModel());
            var commands = db.GetService<IMigrationsSqlGenerator>().Generate(operations, model);
            foreach (var command in commands) await schema.ExecuteAsync(command.CommandText, ct);
            return schema;
        }
        catch
        {
            await schema.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (created)
            {
                await ExecuteAsync("SET search_path TO public", CancellationToken.None);
                // Only the exact schema successfully created by this instance.
                await ExecuteAsync($"DROP SCHEMA \"{name}\" CASCADE", CancellationToken.None);
                created = false;
            }
        }
        finally { await db.Database.CloseConnectionAsync(); }
    }

    private async Task ExecuteAsync(string sql, CancellationToken ct)
    {
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(ct);
    }
}
