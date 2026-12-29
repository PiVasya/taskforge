using TaskForge.Observability.Api.Services.Cluster;
using System.Text.Json;

namespace TaskForge.Observability.Api.Endpoints;

internal static partial class ObservabilityApiEndpoints
{
    internal static WebApplication MapSystemStatusEndpoints(this WebApplication app)
    {
        if (app.Configuration.GetValue("KubernetesTelemetry:Enabled", false))
        {
            static async Task<IResult> Snapshot(KubernetesClusterService service, HttpContext http, HttpResponse response,
                IConfiguration cfg, ILoggerFactory logs, CancellationToken ct)
            {
                response.Headers.CacheControl = "no-store";
                if (!IsSuperAdmin(http, cfg)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                try { return Results.Ok(await service.ReadSnapshotAsync(ct)); }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    logs.CreateLogger("KubernetesTelemetry").LogWarning("Kubernetes API unavailable: {Type}", ex.GetType().Name);
                    return Results.Json(new { mode = "kubernetes", code = "KUBERNETES_TELEMETRY_UNAVAILABLE", message = "Не удалось получить состояние Kubernetes. Проверьте ServiceAccount, RBAC и доступ к API." }, statusCode: 503);
                }
            }
            app.MapGet("/api/admin/system-status", Snapshot);
            app.MapGet("/api/admin/cluster", Snapshot);
            app.MapGet("/api/admin/cluster/etcd/{node}", async (string node, KubernetesClusterService service, HttpContext http, IConfiguration cfg, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                if (!IsSuperAdmin(http, cfg)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                try { return Results.Ok(await service.EtcdAgentRequestAsync(node, null, ct)); }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or InvalidOperationException or IOException or OperationCanceledException or JsonException)
                { return Results.Json(new { code = "ETCD_STATUS_UNAVAILABLE", message = "Не удалось получить состояние etcd через агент узла." }, statusCode: 503); }
            });
            app.MapPost("/api/admin/cluster/etcd/{node}/leader", async (string node, KubernetesClusterService service, HttpContext http, IConfiguration cfg, ILoggerFactory logs, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                if (!IsSuperAdmin(http, cfg) || TaskForgeRequestSecurity.UserId(http, cfg) is not Guid actor) return Results.StatusCode(StatusCodes.Status403Forbidden);
                if (http.Request.ContentLength is > 4096) return Results.BadRequest();
                try
                {
                    var input = await http.Request.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
                    var target = input.ValueKind == JsonValueKind.Object && input.TryGetProperty("target", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                    if (string.IsNullOrWhiteSpace(target)) return Results.BadRequest();
                    logs.CreateLogger("EtcdControl").LogInformation("Etcd leader transfer requested by {Actor} via {Node} to {Target}", actor, node, target);
                    var result = await service.EtcdAgentRequestAsync(node, target, ct);
                    logs.CreateLogger("EtcdControl").LogInformation("Etcd leader transfer confirmed for {Actor} to {Target}", actor, target);
                    return Results.Ok(result);
                }
                catch (KubernetesClusterService.RolloutConflictException ex) when (!ct.IsCancellationRequested)
                { return Results.Json(new { code = "ETCD_CONTROL_BLOCKED", message = ex.Message }, statusCode: 409); }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or InvalidOperationException or IOException or OperationCanceledException or JsonException)
                { return Results.Json(new { code = "ETCD_CONTROL_UNAVAILABLE", message = "Не удалось выполнить или подтвердить операцию. Обновите состояние перед повтором." }, statusCode: 503); }
            });
            app.MapPost("/api/admin/cluster/update", async (KubernetesClusterService service, HttpContext http, IConfiguration cfg, ILoggerFactory logs, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                if (!IsSuperAdmin(http, cfg)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                try
                {
                    var payload = await http.Request.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
                    var manifest = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("releaseManifest", out var value)
                        ? value.GetRawText() : string.Empty;
                    var result = await service.StartReleaseUpdateAsync(manifest, ct);
                    return Results.Accepted($"/api/admin/cluster/update/{result.UpdateId}", result);
                }
                catch (KubernetesClusterService.RolloutConflictException ex) when (!ct.IsCancellationRequested)
                {
                    logs.CreateLogger("KubernetesTelemetry").LogWarning("Kubernetes rollout was blocked: {Reason}", ex.Message);
                    return Results.Json(new
                    {
                        code = "KUBERNETES_ROLLOUT_BLOCKED",
                        message = ex.Message
                    }, statusCode: StatusCodes.Status409Conflict);
                }
                catch (InvalidOperationException ex) when (!ct.IsCancellationRequested)
                {
                    return Results.Json(new { code = "KUBERNETES_RELEASE_INVALID", message = ex.Message },
                        statusCode: StatusCodes.Status409Conflict);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested &&
                    (ex is HttpRequestException or IOException or OperationCanceledException or TimeoutException or JsonException))
                {
                    logs.CreateLogger("KubernetesTelemetry").LogWarning("Kubernetes rollout request failed: {Type}", ex.GetType().Name);
                    return Results.Json(new
                    {
                        code = "KUBERNETES_ROLLOUT_FAILED",
                        message = "Не удалось запустить обновление workload Kubernetes. Проверьте права ServiceAccount и доступ к API."
                    }, statusCode: StatusCodes.Status503ServiceUnavailable);
                }
            });
            app.MapGet("/api/admin/cluster/update/active", async (KubernetesClusterService service, HttpContext http, IConfiguration cfg, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                if (!IsSuperAdmin(http, cfg)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                try
                {
                    var result = await service.ReadActiveReleaseUpdateAsync(ct);
                    return result is null ? Results.NoContent() : Results.Ok(result);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested &&
                    (ex is HttpRequestException or InvalidOperationException or IOException or OperationCanceledException))
                {
                    return Results.Json(new
                    {
                        code = "KUBERNETES_ROLLOUT_STATUS_UNAVAILABLE",
                        message = "Не удалось прочитать состояние обновления Kubernetes. Сам rollout продолжает выполняться."
                    }, statusCode: StatusCodes.Status503ServiceUnavailable);
                }
            });
            app.MapGet("/api/admin/cluster/update/{updateId}", async (string updateId, KubernetesClusterService service, HttpContext http, IConfiguration cfg, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                if (!IsSuperAdmin(http, cfg)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                try
                {
                    var result = await service.ReadReleaseUpdateAsync(updateId, ct);
                    return result is null ? Results.NotFound() : Results.Ok(result);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested &&
                    (ex is HttpRequestException or InvalidOperationException or IOException or OperationCanceledException))
                {
                    return Results.Json(new
                    {
                        code = "KUBERNETES_ROLLOUT_STATUS_UNAVAILABLE",
                        message = "Не удалось прочитать состояние обновления Kubernetes. Сам rollout продолжает выполняться."
                    }, statusCode: StatusCodes.Status503ServiceUnavailable);
                }
            });
            app.MapGet("/api/admin/cluster/kubernetes/logs/download", async (KubernetesClusterService service, HttpContext http, IConfiguration cfg, ILoggerFactory logs, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                if (!IsSuperAdmin(http, cfg)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                try { return await service.DownloadLogsAsync(ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    logs.CreateLogger("KubernetesTelemetry").LogWarning("Kubernetes log archive failed: {Type}", ex.GetType().Name);
                    return Results.Json(new { code = "KUBERNETES_LOG_ARCHIVE_FAILED", message = "Не удалось собрать архив Kubernetes." }, statusCode: 503);
                }
            });
            app.MapGet("/api/admin/cluster/kubernetes/namespaces/{ns}/pods/{pod}/containers/{container}/logs", async (
                string ns, string pod, string container, bool? previous, int? tailLines,
                KubernetesClusterService service, HttpContext http, IConfiguration cfg, ILoggerFactory logs, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                if (!IsSuperAdmin(http, cfg)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                try { return await service.ReadContainerLogsAsync(ns, pod, container, previous ?? false, tailLines ?? 200, ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested &&
                    (ex is HttpRequestException or InvalidOperationException or IOException or OperationCanceledException or TimeoutException))
                {
                    logs.CreateLogger("KubernetesTelemetry").LogWarning("Kubernetes container log request failed: {Type}", ex.GetType().Name);
                    return Results.Json(new { code = "KUBERNETES_CONTAINER_LOG_UNAVAILABLE", message = "Не удалось прочитать лог контейнера Kubernetes." }, statusCode: 503);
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
            app.MapPost("/api/admin/cluster/update", (HttpResponse response) => Disabled(response));
            app.MapGet("/api/admin/cluster/update/active", (HttpResponse response) => Disabled(response));
            app.MapGet("/api/admin/cluster/update/{updateId}", (HttpResponse response) => Disabled(response));
            app.MapGet("/api/admin/cluster/kubernetes/logs/download", Disabled);
            app.MapGet("/api/admin/cluster/kubernetes/namespaces/{ns}/pods/{pod}/containers/{container}/logs", (HttpResponse response) => Disabled(response));
        }

        app.MapGet("/api/system-status", () => Results.Ok(new { status = "ok", generatedAt = DateTimeOffset.UtcNow }));
        return app;
    }
}
