using TaskForge.Observability.Api.Services.Cluster;

namespace TaskForge.Observability.Api.Endpoints;

internal static partial class ObservabilityApiEndpoints
{
    internal static WebApplication MapSystemStatusEndpoints(this WebApplication app)
    {
        if (app.Configuration.GetValue("KubernetesTelemetry:Enabled", false))
        {
            static async Task<IResult> Snapshot(KubernetesClusterService service, HttpResponse response, ILoggerFactory logs, CancellationToken ct)
            {
                response.Headers.CacheControl = "no-store";
                try { return Results.Ok(await service.ReadSnapshotAsync(ct)); }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    logs.CreateLogger("KubernetesTelemetry").LogWarning("Kubernetes API unavailable: {Type}", ex.GetType().Name);
                    return Results.Json(new { mode = "kubernetes", code = "KUBERNETES_TELEMETRY_UNAVAILABLE", message = "Не удалось получить состояние Kubernetes. Проверьте ServiceAccount, RBAC и доступ к API." }, statusCode: 503);
                }
            }
            app.MapGet("/api/admin/system-status", Snapshot);
            app.MapGet("/api/admin/cluster", Snapshot);
            app.MapGet("/api/admin/cluster/kubernetes/logs/download", async (KubernetesClusterService service, HttpResponse response, ILoggerFactory logs, CancellationToken ct) =>
            {
                response.Headers.CacheControl = "no-store";
                try { return await service.DownloadLogsAsync(ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    logs.CreateLogger("KubernetesTelemetry").LogWarning("Kubernetes log archive failed: {Type}", ex.GetType().Name);
                    return Results.Json(new { code = "KUBERNETES_LOG_ARCHIVE_FAILED", message = "Не удалось собрать архив Kubernetes." }, statusCode: 503);
                }
            });
        }
        else
        {
            // An omitted/disabled Kubernetes setting must never activate the
            // retired Compose/Patroni controller or contact legacy Node Agents.
            static IResult Disabled(HttpResponse response)
            {
                response.Headers.CacheControl = "no-store";
                return Results.Json(new
                {
                    mode = "kubernetes",
                    code = "KUBERNETES_TELEMETRY_DISABLED",
                    message = "Телеметрия Kubernetes отключена в observability-api."
                }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            app.MapGet("/api/admin/system-status", Disabled);
            app.MapGet("/api/admin/cluster", Disabled);
            app.MapGet("/api/admin/cluster/kubernetes/logs/download", Disabled);
        }

        app.MapGet("/api/system-status", () => Results.Ok(new { status = "ok", generatedAt = DateTimeOffset.UtcNow }));
        return app;
    }
}
