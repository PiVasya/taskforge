using System.Net;
using System.Net.Http.Json;

namespace TaskForge.Execution.Api.Services.Compute;

internal sealed record WorkerSubscription(string Workload, string WorkerId);

internal static class WorkerAdmission
{
    // Do this before taking the job lock. Only the claim endpoint issues work.
    // Renew/complete remain available for attempts admitted before a drain.
    internal static async Task<IResult?> RefusalAsync(HttpContext http, string workload, string workerId, CancellationToken ct, bool subscribe = false)
    {
        var cfg = http.RequestServices.GetRequiredService<IConfiguration>();
        if (!cfg.GetValue("Cluster:MultiNode", false)) return null;
        var peer = http.Connection.RemoteIpAddress;
        if (peer?.IsIPv4MappedToIPv6 == true) peer = peer.MapToIPv4();
        if (peer is null || workload is not ("sql-worker" or "execution-worker") ||
            string.IsNullOrWhiteSpace(workerId) || workerId.Length > 160) return Denied();
        var key = cfg["InternalApi:Key"] ?? cfg["TaskForgeInternalApi:ApiKey"] ?? cfg["TaskForge:InternalKey"] ??
            Environment.GetEnvironmentVariable("TASKFORGE_INTERNAL_KEY");
        if (string.IsNullOrWhiteSpace(key)) return Unavailable();
        var origin = (cfg["Services:ObservabilityApi"] ?? "http://observability-api:8080").TrimEnd('/');
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(3));
        using var client = http.RequestServices.GetRequiredService<IHttpClientFactory>().CreateClient("worker-admission");
        using var request = new HttpRequestMessage(HttpMethod.Post, origin + "/api/internal/cluster/worker-access")
        {
            Content = JsonContent.Create(new { workload, workerId, podIp = peer.ToString(), subscribe })
        };
        request.Headers.Add("X-Internal-Key", key);
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token);
            if (response.StatusCode == HttpStatusCode.NoContent) return null;
            if (response.StatusCode == HttpStatusCode.Conflict) return Denied();
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or OperationCanceledException) { }
        return Unavailable();
    }

    private static IResult Denied() => Microsoft.AspNetCore.Http.Results.Conflict(new { code = "COMPUTE_WORKER_INACTIVE" });
    private static IResult Unavailable() => Microsoft.AspNetCore.Http.Results.Json(new { code = "COMPUTE_INVENTORY_UNAVAILABLE" }, statusCode: 503);
}
