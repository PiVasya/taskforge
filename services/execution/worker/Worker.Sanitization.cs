using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Text.Json.Serialization;

namespace TaskForge.Execution.Worker;

public sealed partial class Worker
{
    private static readonly Regex TmpTaskforgePathRegex = new(@"/tmp/taskforge-[^\s:]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex TmpGoBuildPathRegex = new(@"/tmp/go-build[^\s:]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex AppPathRegex = new(@"/app/[^\s:]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    internal static string SanitizeRunnerText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return value ?? string.Empty;
        var s = TmpTaskforgePathRegex.Replace(value, "[временный файл]");
        s = TmpGoBuildPathRegex.Replace(s, "[временный файл]");
        s = AppPathRegex.Replace(s, "[внутренний файл]");
        return s;
    }

    private static string FriendlyRunnerText(string? value)
    {
        var s = SanitizeRunnerText(value);
        if (s.Contains("fork/exec", StringComparison.OrdinalIgnoreCase)
            && s.Contains("permission denied", StringComparison.OrdinalIgnoreCase))
        {
            return "Не удалось запустить программу: нет прав на выполнение файла проверки.";
        }
        return s;
    }

    internal static JsonElement SanitizeRunnerPayload(JsonElement root)
    {
        try
        {
            var node = JsonNode.Parse(root.GetRawText());
            if (node is null) return root;
            SanitizeRunnerNode(node);
            return CloneJson(node.ToJsonString(JsonOptions)) ?? root;
        }
        catch
        {
            return root;
        }
    }

    private static void SanitizeRunnerNode(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var kv in obj.ToList())
                {
                    if (kv.Value is JsonValue value && value.TryGetValue<string>(out var textValue))
                    {
                        if (ShouldSanitizeRunnerField(kv.Key)) obj[kv.Key] = FriendlyRunnerText(textValue);
                    }
                    else
                    {
                        SanitizeRunnerNode(kv.Value);
                    }
                }
                break;
            case JsonArray arr:
                foreach (var child in arr)
                {
                    SanitizeRunnerNode(child);
                }
                break;
        }
    }

    private static bool ShouldSanitizeRunnerField(string? name)
    {
        var key = (name ?? string.Empty).Trim().ToLowerInvariant();
        return key == "stderr"
            || key == "compilestderr"
            || key == "compileerror"
            || key == "error"
            || key == "message"
            || key == "detail"
            || key == "errormessage"
            || key.Contains("exception")
            || key.Contains("stacktrace");
    }

    private static JsonElement? ExtractResults(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        foreach (var name in new[] { "results", "testCases", "cases" })
        {
            if (root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Array)
            {
                return prop.Clone();
            }
        }
        return null;
    }

    // Scoring must use the requested test count, not just cases returned before
    // a terminal timeout or compilation failure.
    internal static int ComputeRunnerScore(int passed, int requested)
        => requested <= 0 ? 0 : (int)System.Math.Round(
            System.Math.Clamp(passed, 0, requested) * 100.0 / requested,
            MidpointRounding.AwayFromZero);

    // A legacy runner that stops after an ordinary wrong answer has not
    // completed the requested batch. New runners may return a validated
    // stoppedAfterFirstFailure prefix as a final grade.
    // Compilation, policy, time and output limit failures are terminal: the
    // remaining cases are intentionally not executed in those situations.
    internal static bool IsIncompleteRunnerBatch(JsonElement root, JsonElement? results, int requestedTests)
    {
        if (requestedTests <= 0) return false;
        // No result array is a malformed runner reply, not a student failure.
        if (!results.HasValue || results.Value.ValueKind != JsonValueKind.Array)
            return !IsTimeLimitRoot(root) && !IsCompileErrorRoot(root) && !IsPolicyErrorRoot(root);
        var cases = results.Value;
        if (cases.GetArrayLength() == requestedTests) return false;
        if (cases.GetArrayLength() > requestedTests) return true;
        if (IsValidStoppedAfterFirstFailure(root, cases, requestedTests)) return false;
        if (IsTimeLimitRoot(root) || IsCompileErrorRoot(root) || IsPolicyErrorRoot(root)) return false;
        foreach (var item in cases.EnumerateArray())
        {
            if (IsTimeLimitResult(item) || IsCompileErrorResult(item) || IsPolicyErrorResult(item)
                || IsOutputLimitResult(item)) return false;
        }
        return true;
    }

    private static bool IsValidStoppedAfterFirstFailure(JsonElement root, JsonElement cases, int requestedTests)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("stoppedAfterFirstFailure", out var stopped)
            || stopped.ValueKind != JsonValueKind.True)
            return false;

        var count = cases.GetArrayLength();
        if (count <= 0 || count >= requestedTests) return false;

        var index = 0;
        foreach (var item in cases.EnumerateArray())
        {
            var isLast = index == count - 1;
            if (isLast ? IsPassedResult(item) : !IsPassedResult(item)) return false;
            index++;
        }

        return true;
    }

    private static bool IsPassedResult(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return false;
        if (item.TryGetProperty("passed", out var passed) && passed.ValueKind is JsonValueKind.True or JsonValueKind.False) return passed.GetBoolean();
        if (item.TryGetProperty("status", out var status)) return string.Equals(status.ToString(), "ok", StringComparison.OrdinalIgnoreCase);
        return false;
    }

    internal static bool IsTimeLimitResult(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return false;
        return item.TryGetProperty("status", out var status) && IsTimeLimitStatus(status.ToString());
    }

    internal static bool IsTimeLimitRoot(JsonElement root)
        => root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("status", out var status)
            && IsTimeLimitStatus(status.ToString());

    private static bool IsTimeLimitStatus(string? status)
        => string.Equals(status, "time_limit", StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, "time_limit_exceeded", StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, "TimeLimitExceeded", StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, "cpu_limit", StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, "compile_time_limit", StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, "batch_time_limit", StringComparison.OrdinalIgnoreCase);

    // The safe top-level reason survives removal of hidden test payloads by
    // Solutions. Never derive it from user stdout/stderr or hidden input.
    internal static string TimeLimitMessage(JsonElement? root, JsonElement? results)
    {
        var statuses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(JsonElement item)
        {
            if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("status", out var status))
                statuses.Add(status.ToString());
        }
        if (root.HasValue) Add(root.Value);
        if (results.HasValue && results.Value.ValueKind == JsonValueKind.Array)
            foreach (var item in results.Value.EnumerateArray()) Add(item);
        if (statuses.Contains("compile_time_limit")) return "Превышен лимит времени компиляции.";
        if (statuses.Contains("cpu_limit")) return "Программа превысила лимит процессорного времени.";
        if (statuses.Contains("time_limit") || statuses.Contains("time_limit_exceeded") || statuses.Contains("TimeLimitExceeded"))
            return "Программа не завершилась за отведённое время выполнения теста. Проверьте циклы и ожидание ввода.";
        if (statuses.Contains("batch_time_limit")) return "Превышен общий лимит времени проверки тестов.";
        return "Программа превысила лимит времени выполнения.";
    }

    internal static bool IsRuntimeErrorResult(JsonElement item)
        => item.ValueKind == JsonValueKind.Object && item.TryGetProperty("status", out var status)
            && (string.Equals(status.ToString(), "runtime_error", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status.ToString(), "RuntimeError", StringComparison.OrdinalIgnoreCase));

    internal static bool IsOutputLimitResult(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return false;
        return item.TryGetProperty("status", out var status)
            && string.Equals(status.ToString(), "output_limit", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsCompileErrorResult(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return false;
        if (IsTimeLimitResult(item)) return false;
        if (item.TryGetProperty("status", out var status) && string.Equals(status.ToString(), "compile_error", StringComparison.OrdinalIgnoreCase)) return true;
        if (item.TryGetProperty("compileStderr", out var compileStderr) && !string.IsNullOrWhiteSpace(compileStderr.ToString())) return true;
        return false;
    }

    internal static bool IsCompileErrorRoot(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return false;
        if (IsTimeLimitRoot(root) || IsRuntimeErrorResult(root) || IsOutputLimitResult(root)) return false;
        if (root.TryGetProperty("status", out var status))
        {
            var value = status.ToString();
            if (string.Equals(value, "compile_error", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "compilation_error", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "compileerror", StringComparison.OrdinalIgnoreCase)) return true;
        }
        if (root.TryGetProperty("compileStderr", out var compileStderr) && !string.IsNullOrWhiteSpace(compileStderr.ToString())) return true;
        if (root.TryGetProperty("stderr", out var stderr) && root.TryGetProperty("exitCode", out var exitCode) && exitCode.ValueKind == JsonValueKind.Number && exitCode.GetInt32() != 0 && !string.IsNullOrWhiteSpace(stderr.ToString())) return true;
        return false;
    }

    internal static bool IsJudgeUnavailableResult(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return false;

        if (item.TryGetProperty("status", out var status)
            && IsJudgeUnavailableStatus(status.ToString()))
        {
            return true;
        }

        return ContainsRunnerInfrastructureDiagnostic(item);
    }

    internal static bool IsJudgeUnavailableRoot(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return false;

        if (root.TryGetProperty("status", out var status)
            && IsJudgeUnavailableStatus(status.ToString()))
        {
            return true;
        }

        return ContainsRunnerInfrastructureDiagnostic(root);
    }

    private static bool IsJudgeUnavailableStatus(string? value)
        => string.Equals(value, "judge_unavailable", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "runner_unavailable", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "infrastructure_error", StringComparison.OrdinalIgnoreCase);

    private static bool ContainsRunnerInfrastructureDiagnostic(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String)
        {
            return IsRunnerInfrastructureDiagnostic(value.GetString());
        }

        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in value.EnumerateObject())
            {
                if (property.NameEquals("actualOutput")
                    || property.NameEquals("stderr")
                    || property.NameEquals("error")
                    || property.NameEquals("message")
                    || property.NameEquals("detail")
                    || property.NameEquals("errorMessage"))
                {
                    if (property.Value.ValueKind == JsonValueKind.String
                        && IsRunnerInfrastructureDiagnostic(property.Value.GetString()))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    internal static bool IsRunnerInfrastructureDiagnostic(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;

        return value.Contains("Too many open files", StringComparison.OrdinalIgnoreCase)
            || value.Contains("error=24", StringComparison.OrdinalIgnoreCase)
            || value.Contains("EMFILE", StringComparison.OrdinalIgnoreCase)
            || value.Contains("ENFILE", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPolicyErrorResult(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return false;
        return item.TryGetProperty("status", out var status)
            && (string.Equals(status.ToString(), "policy_error", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status.ToString(), "policy_failed", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsPolicyErrorRoot(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return false;
        return root.TryGetProperty("status", out var status)
            && (string.Equals(status.ToString(), "policy_error", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status.ToString(), "policy_failed", StringComparison.OrdinalIgnoreCase));
    }

    private static JsonElement? CloneJson(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.Clone();
        }
        catch
        {
            return null;
        }
    }

    private static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        return value.Length <= maxLength ? value : value[..maxLength] + "...";
    }

}
