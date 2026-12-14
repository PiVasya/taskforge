using System.Net;
using System.Text.Json;

namespace TaskForge.Execution.Api.Services.Legacy;

internal static class CodeVerdictDeliveryProtocol
{
    internal static async Task<bool> IsAcknowledgedAsync(HttpResponseMessage response, Guid submissionId, CancellationToken ct)
    {
        if (!response.Headers.TryGetValues("X-TaskForge-Code-Verdict-Protocol", out var versions) || !versions.SequenceEqual(["2"]))
            return false;
        if (response.StatusCode == HttpStatusCode.NotFound) return true;
        if (!response.IsSuccessStatusCode) return false;
        try
        {
            using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            var root = body.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True
                && root.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && id.TryGetGuid(out var received) && received == submissionId
                && root.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String
                && Terminal(status.GetString());
        }
        catch (JsonException) { return false; }
    }

    private static bool Terminal(string? status) => new[]
    {
        "Accepted", "Rejected", "CompileError", "PolicyFailed", "NoTestsConfigured", "JudgeUnavailable", "LanguageNotAllowed",
        "WrongAnswer", "RuntimeError", "TimeLimitExceeded", "OutputLimitExceeded"
    }.Contains(status, StringComparer.OrdinalIgnoreCase);
}
