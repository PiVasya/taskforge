using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TaskForge.Observability.Api.Data;
using TaskForge.Observability.Api.Domain;
using TaskForge.Observability.Api.Services.Cluster;

using TaskForge.Observability.Api.Contracts;
using static TaskForge.Observability.Api.Services.Common.ObservabilityApiCommonService;
using static TaskForge.Observability.Api.Services.Mapping.ObservabilityApiMappingService;
using static TaskForge.Observability.Api.Services.Serialization.ObservabilityApiSerializationService;

namespace TaskForge.Observability.Api.Endpoints;

internal static partial class ObservabilityApiEndpoints
{
    private static WebApplication MapSystemStatusEndpoints(WebApplication app)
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
            // The old switch / cleanup / Node Agent routes are deliberately not
            // registered here: there is no Patroni or second server in this lab.
            app.MapGet("/api/system-status", () => Results.Ok(new { status = "ok", generatedAt = DateTimeOffset.UtcNow }));
            return app;
        }

        app.MapGet("/api/admin/system-status", (ClusterTelemetryService telemetry, HttpResponse response) =>
        {
            response.Headers.CacheControl = "no-store";
            return Microsoft.AspNetCore.Http.Results.Ok(telemetry.BuildPublicSnapshot());
        });

        app.MapGet("/api/admin/cluster", (ClusterTelemetryService telemetry, HttpResponse response) =>
        {
            response.Headers.CacheControl = "no-store";
            return Microsoft.AspNetCore.Http.Results.Ok(telemetry.BuildPublicSnapshot());
        });

        app.MapPost("/api/admin/cluster/primary", async (
            ClusterPrimarySwitchRequest request,
            ClusterTelemetryService telemetry,
            HttpResponse response,
            CancellationToken ct) =>
        {
            response.Headers.CacheControl = "no-store";
            try
            {
                var result = await telemetry.RequestPrimarySwitchAsync(request.Target, ct);
                return Results.Json(result, statusCode: result.Changed ? StatusCodes.Status202Accepted : StatusCodes.Status200OK);
            }
            catch (ClusterPrimarySwitchException ex)
            {
                return Results.Json(new
                {
                    status = ex.StatusCode,
                    code = ex.Code,
                    message = ex.Message,
                    severity = ex.StatusCode >= 500 ? "error" : "warning"
                }, statusCode: ex.StatusCode);
            }
        });

        app.MapPost("/api/admin/cluster/logs/cleanup", async (
            ClusterLogCleanupRequest request,
            ClusterTelemetryService telemetry,
            HttpResponse response,
            CancellationToken ct) =>
        {
            response.Headers.CacheControl = "no-store";
            try
            {
                return Results.Json(await telemetry.CleanupLogsAsync(request, ct));
            }
            catch (ClusterLogCleanupException ex)
            {
                return Results.Json(new
                {
                    status = ex.StatusCode,
                    code = ex.Code,
                    message = ex.Message,
                    severity = ex.StatusCode >= 500 ? "error" : "warning"
                }, statusCode: ex.StatusCode);
            }
        });

        app.MapPost("/api/admin/cluster/diagnostics", async (
            ClusterDiagnosticsRequest request,
            ClusterTelemetryService telemetry,
            HttpResponse response,
            CancellationToken ct) =>
        {
            response.Headers.CacheControl = "no-store";
            try
            {
                var result = await telemetry.StartDiagnosticsAsync(request, ct);
                return Results.Json(result, statusCode: StatusCodes.Status202Accepted);
            }
            catch (ClusterDiagnosticsException ex)
            {
                return Results.Json(new
                {
                    status = ex.StatusCode,
                    code = ex.Code,
                    message = ex.Message,
                    severity = ex.StatusCode >= 500 ? "error" : "warning"
                }, statusCode: ex.StatusCode);
            }
        });

        app.MapGet("/api/admin/cluster/diagnostics/archives", async (
            ClusterTelemetryService telemetry,
            HttpResponse response,
            CancellationToken ct) =>
        {
            response.Headers.CacheControl = "no-store";
            try
            {
                return Results.Json(await telemetry.ListDiagnosticsArchivesAsync(ct));
            }
            catch (ClusterDiagnosticsException ex)
            {
                return Results.Json(new { status = ex.StatusCode, code = ex.Code, message = ex.Message, severity = ex.StatusCode >= 500 ? "error" : "warning" }, statusCode: ex.StatusCode);
            }
        });

        app.MapGet("/api/admin/cluster/diagnostics/archives/{archiveId}/download", async (
            string archiveId,
            ClusterTelemetryService telemetry,
            HttpContext context,
            CancellationToken ct) =>
        {
            try
            {
                await telemetry.ProxyStoredDiagnosticsArchiveAsync(archiveId, context.Response, ct);
            }
            catch (ClusterDiagnosticsException ex)
            {
                if (context.Response.HasStarted) return;
                context.Response.StatusCode = ex.StatusCode;
                context.Response.ContentType = "application/json; charset=utf-8";
                await context.Response.WriteAsJsonAsync(new { status = ex.StatusCode, code = ex.Code, message = ex.Message, severity = ex.StatusCode >= 500 ? "error" : "warning" }, ct);
            }
        });

        app.MapGet("/api/admin/cluster/diagnostics/{node}/{jobId}", async (
            string node,
            string jobId,
            ClusterTelemetryService telemetry,
            HttpResponse response,
            CancellationToken ct) =>
        {
            response.Headers.CacheControl = "no-store";
            try
            {
                var result = await telemetry.GetDiagnosticsJobAsync(node, jobId, ct);
                return Results.Json(result);
            }
            catch (ClusterDiagnosticsException ex)
            {
                return Results.Json(new { status = ex.StatusCode, code = ex.Code, message = ex.Message, severity = ex.StatusCode >= 500 ? "error" : "warning" }, statusCode: ex.StatusCode);
            }
        });

        app.MapGet("/api/admin/cluster/diagnostics/{node}/{jobId}/download", async (
            string node,
            string jobId,
            ClusterTelemetryService telemetry,
            HttpContext context,
            CancellationToken ct) =>
        {
            try
            {
                await telemetry.ProxyDiagnosticsArchiveAsync(node, jobId, context.Response, ct);
            }
            catch (ClusterDiagnosticsException ex)
            {
                if (context.Response.HasStarted) return;
                context.Response.StatusCode = ex.StatusCode;
                context.Response.ContentType = "application/json; charset=utf-8";
                await context.Response.WriteAsJsonAsync(new { status = ex.StatusCode, code = ex.Code, message = ex.Message, severity = ex.StatusCode >= 500 ? "error" : "warning" }, ct);
            }
        });

        app.MapGet("/api/system-status", () =>
            Microsoft.AspNetCore.Http.Results.Ok(new { status = "ok", generatedAt = DateTimeOffset.UtcNow }));

        return app;
    }
}

internal sealed record ClusterPrimarySwitchRequest(string? Target);
