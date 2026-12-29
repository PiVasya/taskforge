using TaskForge.Observability.Api.Services.Activity;
using TaskForge.Database;
using Npgsql;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TaskForge.Observability.Api.Data;
using TaskForge.Observability.Api.Domain;
using TaskForge.Observability.Api.Services.Cluster;

using TaskForge.Observability.Api.Endpoints;
using static TaskForge.Observability.Api.Services.Common.ObservabilityApiCommonService;
using static TaskForge.Observability.Api.Services.Mapping.ObservabilityApiMappingService;
using static TaskForge.Observability.Api.Services.Serialization.ObservabilityApiSerializationService;

if (args.Length == 1 && args[0] == "--taskforge-cluster-update")
{
    await KubernetesClusterUpdateCommand.RunAsync();
    return;
}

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

builder.Services.AddTaskForgeDebugDiagnostics("observability-api");
builder.Services.AddTaskForgeRedisCache(builder.Configuration, "observability-api");
builder.Services.AddHealthChecks();
builder.Services.AddSingleton<PageViewQueue>();
builder.Services.AddHostedService<PageViewQueue>(sp => sp.GetRequiredService<PageViewQueue>());
if (ClusterDatabaseTelemetryWorker.Enabled(builder.Configuration))
    builder.Services.AddHostedService<ClusterDatabaseTelemetryWorker>();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddHttpClient();
if (builder.Configuration.GetValue("KubernetesTelemetry:Enabled", false))
{
    builder.Services.AddHttpClient(KubernetesClusterService.ClientName, client =>
    {
        client.BaseAddress = new Uri("https://kubernetes.default.svc/");
        client.Timeout = TimeSpan.FromSeconds(20);
    }).ConfigurePrimaryHttpMessageHandler(KubernetesClusterService.CreateHandler);
    builder.Services.AddHttpClient(KubernetesClusterService.HostMetricsClientName, client =>
    {
        client.Timeout = TimeSpan.FromSeconds(2);
    }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false });
    builder.Services.AddHttpClient(KubernetesClusterService.NodeControlClientName, client =>
    {
        client.Timeout = TimeSpan.FromSeconds(50);
    }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false });
    builder.Services.AddSingleton<KubernetesClusterService>();
}
builder.Services.AddSingleton<NpgsqlDataSource>(_ => PersistentDatabasePool.Create(builder.Configuration, 1));
builder.Services.AddDbContext<ObservabilityDbContext>((sp, options) =>
{
    options.UseNpgsql(sp.GetRequiredService<NpgsqlDataSource>());
});
var app = builder.Build();

// The cluster API reaches only its local pgEdge primary through the node-local Service.
if (builder.Configuration.GetValue("Database:RequirePgEdge", false))
{
    using var databaseGuardScope = app.Services.CreateScope();
    var databaseGuard = databaseGuardScope.ServiceProvider.GetRequiredService<ObservabilityDbContext>();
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

app.UseTaskForgeDebugRequestLogging("observability-api");
if (builder.Configuration.GetValue("Database:MigrateOnStartup", true)) { using var s = app.Services.CreateScope(); var db = s.ServiceProvider.GetRequiredService<ObservabilityDbContext>(); app.Logger.LogInformation("Applying EF Core migrations for ObservabilityDbContext..."); await db.Database.MigrateAsync(); app.Logger.LogInformation("EF Core migrations for ObservabilityDbContext applied."); }
else if (builder.Configuration.GetValue("Database:EnsureCreated", false)) { using var s = app.Services.CreateScope(); await s.ServiceProvider.GetRequiredService<ObservabilityDbContext>().Database.EnsureCreatedAsync(); }
if (app.Environment.IsDevelopment()) { app.UseSwagger(); app.UseSwaggerUI(); }
app.UseTaskForgeRequestSecurity("observability");

app.MapObservabilityApiEndpoints();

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
