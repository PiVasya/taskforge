using System.Text.Json;
using System.Text.Json.Nodes;
using TaskForge.Execution.Api.Domain;

namespace TaskForge.Execution.Api.Services.Compute;

internal static class CodeJobIdentity
{
    internal static string Key(Guid submissionId) => $"code:{submissionId:D}";

    // JSONB rewrites whitespace/property order. Compare JSON structurally while
    // retaining exact source, ordered test cases and every grading parameter.
    internal static bool SameRequest(ExecutionJob existing, ExecutionJob requested)
        => existing.Kind == ExecutionJobKinds.Legacy && requested.Kind == ExecutionJobKinds.Legacy
            && existing.SubmissionId == requested.SubmissionId && existing.AssignmentId == requested.AssignmentId
            && existing.UserId == requested.UserId && existing.Language == requested.Language
            && existing.Code == requested.Code && (existing.Input ?? "") == (requested.Input ?? "")
            && existing.TimeLimitMs == requested.TimeLimitMs && existing.MemoryLimitMb == requested.MemoryLimitMb
            && SameJson(existing.TestsJson, requested.TestsJson)
            && SameJson(existing.CodeForbiddenCallsJson, requested.CodeForbiddenCallsJson)
            && SameJson(existing.CodeRequiredCallsJson, requested.CodeRequiredCallsJson);

    private static bool SameJson(string? left, string? right)
    {
        if (string.Equals(left, right, StringComparison.Ordinal)) return true;
        try
        {
            return JsonNode.DeepEquals(JsonNode.Parse(string.IsNullOrWhiteSpace(left) ? "null" : left),
                JsonNode.Parse(string.IsNullOrWhiteSpace(right) ? "null" : right));
        }
        catch (JsonException) { return false; }
    }
}
