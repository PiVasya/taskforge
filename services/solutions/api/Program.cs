using TaskForge.Database;
using TaskForge.Solutions.Api.Services.Energy;
using Npgsql;
using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using TaskForge.Solutions.Api.Data;
using TaskForge.Solutions.Api.Domain;
using TaskForge.Realtime;

using TaskForge.Solutions.Api.Endpoints;
using static TaskForge.Solutions.Api.Services.Access.SolutionsApiAccessService;
using static TaskForge.Solutions.Api.Services.Common.SolutionsApiCommonService;
using static TaskForge.Solutions.Api.Services.Image.SolutionsApiImageService;
using static TaskForge.Solutions.Api.Services.Mapping.SolutionsApiMappingService;
using static TaskForge.Solutions.Api.Services.Results.SolutionsApiResultsService;
using static TaskForge.Solutions.Api.Services.Serialization.SolutionsApiSerializationService;
using static TaskForge.Solutions.Api.Services.Testing.SolutionsApiTestingService;

var builder = WebApplication.CreateBuilder(args);

// Schema migrations and one-off initialization are deployment jobs in a cluster.
// Do not let every API replica race to mutate the schema during startup.
if (builder.Configuration.GetValue("Cluster:MultiNode", false) &&
    !builder.Configuration.GetValue("Database:MigrationJobOnly", false) &&
    (builder.Configuration.GetValue("Database:MigrateOnStartup", true) ||
     builder.Configuration.GetValue("Database:EnsureCreated", false)))
{
    throw new InvalidOperationException(
        "Multi-node API replicas must not run automatic database migrations or EnsureCreated. " +
        "Set Database__MigrateOnStartup=false and Database__EnsureCreated=false; use a dedicated migration job.");
}

builder.Services.AddTaskForgeDebugDiagnostics("solutions-api");
builder.Services.AddTaskForgeRedisCache(builder.Configuration, "solutions-api");
builder.Services.AddHealthChecks();
builder.Services.AddSingleton<NodeTopEnergy>();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddHttpClient();
if (builder.Configuration.GetValue("Cluster:NodeLocalRedis", false) && !builder.Configuration.GetValue("Database:MigrationJobOnly", false))
    TaskForge.Cluster.NodeEventFanout.Add(builder.Services, "solutions-api");
builder.Services.AddSingleton<TaskForge.Solutions.Api.Services.Results.SubmissionCompletionSignal>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<TaskForge.Solutions.Api.Services.Results.SubmissionCompletionSignal>());
builder.Services.AddSingleton<NpgsqlDataSource>(_ => PersistentDatabasePool.Create(builder.Configuration, 4));
builder.Services.AddDbContext<SolutionsDbContext>((sp, options) =>
{
    options.UseNpgsql(sp.GetRequiredService<NpgsqlDataSource>());
    if (builder.Configuration.GetValue("Database:RequireYugabyte", false) &&
        builder.Configuration.GetValue("Database:MigrationJobOnly", false))
        options.ReplaceService<Microsoft.EntityFrameworkCore.Migrations.IHistoryRepository,
            TaskForge.Yugabyte.SingleJobYugabyteHistoryRepository>();
});
builder.Services.AddHostedService<TaskForge.Solutions.Api.Services.Sql.SqlSubmissionDispatcher>();
builder.Services.AddHostedService<TaskForge.Solutions.Api.Services.Code.CodeSubmissionRecovery>();

var app = builder.Build();
// Validate the explicitly selected energy configuration before serving requests.
_ = app.Services.GetRequiredService<NodeTopEnergy>();

// Explicit, opt-in protection for the new K3s environment: never silently send
// its writes (or EF schema migrations) to the legacy PostgreSQL server.
if (builder.Configuration.GetValue("Database:RequireYugabyte", false))
{
    using var ysqlGuardScope = app.Services.CreateScope();
    var ysqlGuardDb = ysqlGuardScope.ServiceProvider.GetRequiredService<SolutionsDbContext>();
    var ysqlGuardConnection = ysqlGuardDb.Database.GetDbConnection();
    await ysqlGuardConnection.OpenAsync();
    try
    {
        await using var ysqlGuardCommand = ysqlGuardConnection.CreateCommand();
        ysqlGuardCommand.CommandText = "SELECT version()";
        var ysqlVersion = (await ysqlGuardCommand.ExecuteScalarAsync())?.ToString();
        if (ysqlVersion is null || !ysqlVersion.Contains("-YB-", global::System.StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("K3s requires YugabyteDB YSQL, but the connected engine is not YugabyteDB.");
    }
    finally
    {
        await ysqlGuardConnection.CloseAsync();
    }
}

app.UseTaskForgeDebugRequestLogging("solutions-api");

if (builder.Configuration.GetValue("Database:MigrateOnStartup", true))
{
    using var migrationScope = app.Services.CreateScope();
    var db = migrationScope.ServiceProvider.GetRequiredService<SolutionsDbContext>();
    app.Logger.LogInformation("Applying EF Core migrations for SolutionsDbContext...");
    await db.Database.MigrateAsync();
    app.Logger.LogInformation("EF Core migrations for SolutionsDbContext applied.");
}
else if (builder.Configuration.GetValue("Database:EnsureCreated", false))
{
    using var ensureScope = app.Services.CreateScope();
    await ensureScope.ServiceProvider.GetRequiredService<SolutionsDbContext>().Database.EnsureCreatedAsync();
}

if (app.Environment.IsDevelopment()) { app.UseSwagger(); app.UseSwaggerUI(); }
app.UseTaskForgeRequestSecurity("solutions");
// A local Redis outage must not charge a different node or fall back to SQL.
app.Use(async (http, next) =>
{
    try { await next(http); }
    catch (NodeEnergyUnavailableException) when (!http.Response.HasStarted)
    {
        app.Logger.LogWarning("Local energy Redis unavailable; returning 503.");
        http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await http.Response.WriteAsJsonAsync(new { code = "QUOTA_SERVICE_UNAVAILABLE", message = "Энергия временно недоступна." });
    }
});

app.MapSolutionsApiEndpoints();

// Kubernetes runs EF migrations in a single-run Job using this same API image.
// The Job executes the existing migration block above and exits before binding
// HTTP ports or starting BackgroundService workers.
if (builder.Configuration.GetValue("Database:MigrationJobOnly", false))
{
    if (!builder.Configuration.GetValue("Database:MigrateOnStartup", true) ||
        builder.Configuration.GetValue("Database:EnsureCreated", false))
        throw new InvalidOperationException("MigrationJobOnly requires MigrateOnStartup=true and EnsureCreated=false.");
    app.Logger.LogInformation("EF migration Job completed; exiting without starting API or hosted workers.");
}
else
{
    await PersistentDatabasePool.WarmAsync(app.Services.GetRequiredService<NpgsqlDataSource>(), builder.Configuration, 4);
    app.Run();
}
