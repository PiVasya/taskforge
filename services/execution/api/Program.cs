using TaskForge.Database;
using Npgsql;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TaskForge.Execution.Api.Data;
using TaskForge.Execution.Api.Domain;
using TaskForge.Execution.Api.Services.Interactive;

using TaskForge.Execution.Api.Endpoints;
using static TaskForge.Execution.Api.Services.Mapping.ExecutionApiMappingService;
using static TaskForge.Execution.Api.Services.Results.ExecutionApiResultsService;
using static TaskForge.Execution.Api.Services.Serialization.ExecutionApiSerializationService;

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

builder.Services.AddTaskForgeDebugDiagnostics("execution-api");
builder.Services.AddTaskForgeRedisCache(builder.Configuration, "execution-api");

builder.Services.AddHealthChecks();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddHttpClient();
builder.Services.AddHttpClient("worker-admission").ConfigurePrimaryHttpMessageHandler(
    () => new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false });
builder.Services.AddSingleton<TaskForge.Execution.Api.Services.Compute.ComputeDispatchSignal>();
builder.Services.AddHostedService<TaskForge.Execution.Api.Services.Compute.ComputePublisher>();
builder.Services.AddSingleton<TaskForge.Execution.Api.Services.Results.ExecutionDeliveryLease>();
builder.Services.AddSingleton<TaskForge.Execution.Api.Services.Sql.SqlResultDeliverySignal>();
builder.Services.AddHostedService<TaskForge.Execution.Api.Services.Sql.SqlResultDeliveryService>();
builder.Services.AddHostedService<TaskForge.Execution.Api.Services.Sql.SqlRecoveryService>();
builder.Services.AddHostedService<TaskForge.Execution.Api.Services.Legacy.LegacyExecutionQueueMaintenance>();
builder.Services.AddSingleton<TaskForge.Execution.Api.Services.Legacy.CodeResultDeliverySignal>();
builder.Services.AddSingleton<InteractiveSessionRegistry>();
builder.Services.AddSingleton<NpgsqlDataSource>(_ => PersistentDatabasePool.Create(builder.Configuration, 1));
builder.Services.AddDbContext<ExecutionDbContext>((sp, options) =>
{
    options.UseNpgsql(sp.GetRequiredService<NpgsqlDataSource>());
});

var app = builder.Build();

// The cluster API reaches only its local pgEdge primary through the node-local Service.
if (builder.Configuration.GetValue("Database:RequirePgEdge", false))
{
    using var databaseGuardScope = app.Services.CreateScope();
    var databaseGuard = databaseGuardScope.ServiceProvider.GetRequiredService<ExecutionDbContext>();
    var databaseConnection = databaseGuard.Database.GetDbConnection();
    await databaseConnection.OpenAsync();
    try
    {
        await using var databaseCommand = databaseConnection.CreateCommand();
        databaseCommand.CommandText = "SELECT EXISTS (SELECT 1 FROM pg_extension WHERE extname = 'spock')";
        if (await databaseCommand.ExecuteScalarAsync() is not true)
            throw new InvalidOperationException("TaskForge requires PostgreSQL with the pgEdge Spock extension.");
    }
    finally
    {
        await databaseConnection.CloseAsync();
    }
}

app.UseTaskForgeDebugRequestLogging("execution-api");
app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(20)
});

if (builder.Configuration.GetValue("Database:MigrateOnStartup", true))
{
    using var migrationScope = app.Services.CreateScope();
    var db = migrationScope.ServiceProvider.GetRequiredService<ExecutionDbContext>();
    app.Logger.LogInformation("Applying EF Core migrations for ExecutionDbContext...");
    await db.Database.MigrateAsync();
    app.Logger.LogInformation("EF Core migrations for ExecutionDbContext applied.");
}
else if (builder.Configuration.GetValue("Database:EnsureCreated", false))
{
    using var ensureScope = app.Services.CreateScope();
    var db = ensureScope.ServiceProvider.GetRequiredService<ExecutionDbContext>();
    await db.Database.EnsureCreatedAsync();
}

if (app.Environment.IsDevelopment()) { app.UseSwagger(); app.UseSwaggerUI(); }

app.UseTaskForgeRequestSecurity("execution");

app.MapExecutionApiEndpoints();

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
    await PersistentDatabasePool.WarmAsync(app.Services.GetRequiredService<NpgsqlDataSource>(), builder.Configuration, 1);
    app.Run();
}
