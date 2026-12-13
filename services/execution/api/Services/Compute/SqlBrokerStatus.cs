using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using TaskForge.Sql;

namespace TaskForge.Execution.Api.Services.Compute;

// Diagnostic only. Broker subscription counts never gate admission or execution.
internal static class SqlBrokerStatus
{
    internal static async Task<string[]?> Targets(IHttpClientFactory clients, IConfiguration cfg, CancellationToken ct)
    {
        var management = cfg["RabbitMq:ManagementUrl"];
        if (string.IsNullOrWhiteSpace(management)) return null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            var vhost = Uri.EscapeDataString(cfg["RabbitMq:VirtualHost"] ?? "/");
            // The queue list with disable_stats=true omits the consumers field.
            // Query subscriptions directly rather than treating every active
            // queue as offline or fetching all queue statistics.
            using var request = new HttpRequestMessage(HttpMethod.Get, management.TrimEnd('/') + $"/api/consumers/{vhost}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(
                (cfg["RabbitMq:UserName"] ?? "taskforge") + ":" + cfg["RabbitMq:Password"])));
            using var response = await TaskForgeLatency.MeasureAsync("http.send", "send", () => clients.CreateClient().SendAsync(request, timeout.Token));
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(timeout.Token));
            return doc.RootElement.EnumerateArray()
                .Where(consumer => consumer.TryGetProperty("queue", out var queue)
                    && queue.TryGetProperty("name", out var name)
                    && name.ValueKind == JsonValueKind.String
                    && name.GetString()!.StartsWith(ComputeDispatch.SqlPrefix, StringComparison.Ordinal))
                .Select(consumer => consumer.GetProperty("queue").GetProperty("name").GetString()![ComputeDispatch.SqlPrefix.Length..])
                .Where(SqlWire.IsHash).Distinct(StringComparer.Ordinal).ToArray();
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return null; }
    }
}
