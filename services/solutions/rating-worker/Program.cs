using Npgsql;
using TaskForge.Database;
using TaskForge.Solutions.RatingWorker;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddTaskForgeDebugDiagnostics("rating-worker");
builder.Services.AddTaskForgeRedisCache(builder.Configuration, "rating-worker");
builder.Services.AddHttpClient();
builder.Services.AddSingleton<NpgsqlDataSource>(_ => PersistentDatabasePool.Create(builder.Configuration, 1));
builder.Services.AddHostedService<Worker>();
var host = builder.Build();
// Ensure the worker connects to PostgreSQL with Spock before starting jobs.
if (builder.Configuration.GetValue("Database:RequirePgEdge", false))
{
    await using var databaseConnection = host.Services.GetRequiredService<NpgsqlDataSource>().CreateConnection();
    await databaseConnection.OpenAsync();
    await using var databaseCheck = databaseConnection.CreateCommand();
    databaseCheck.CommandText = "SELECT EXISTS (SELECT 1 FROM pg_extension WHERE extname = 'spock')";
    if (await databaseCheck.ExecuteScalarAsync() is not true)
        throw new InvalidOperationException("TaskForge requires PostgreSQL with the pgEdge Spock extension.");
}
await PersistentDatabasePool.WarmAsync(host.Services.GetRequiredService<NpgsqlDataSource>(), builder.Configuration, 1);
host.Run();
