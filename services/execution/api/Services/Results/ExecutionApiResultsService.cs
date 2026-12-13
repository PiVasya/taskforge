using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TaskForge.Execution.Api.Data;
using TaskForge.Execution.Api.Domain;

using TaskForge.Execution.Api.Contracts;
using static TaskForge.Execution.Api.Services.Mapping.ExecutionApiMappingService;
using static TaskForge.Execution.Api.Services.Serialization.ExecutionApiSerializationService;

namespace TaskForge.Execution.Api.Services.Results;

internal static class ExecutionApiResultsService
{
    internal static async Task<IResult> ProxyRunAsync(RunnerRequest request, IHttpClientFactory factory, IConfiguration configuration, bool tests, bool image = false)
    {
        var language = NormalizeLanguage(request.Language);
        var service = RunnerService(language, image);
        var port = 8080;
        if (service == null) return Microsoft.AspNetCore.Http.Results.BadRequest(new { message = $"Unsupported language: {request.Language}" });

        var client = factory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(40);
        var analysis = await RequestCodeAttestationAsync(language, request.Code ?? string.Empty, image ? "image" : "standard", client, configuration);
        if (analysis.Error is not null) return analysis.Error;
        var attestation = analysis.Attestation!.Value;

        var url = $"http://{service}:{port}" + (tests ? "/run-tests" : "/run");
        object payload;
        if (language == "pascalabc")
        {
            payload = tests
                ? new { code = request.Code ?? string.Empty, runtime = "pascalabc", tests = request.TestCases ?? request.Tests ?? Array.Empty<JsonElement>(), timeLimitMs = request.TimeLimitMs, memoryLimitMb = request.MemoryLimitMb, attestation }
                : new { code = request.Code ?? string.Empty, runtime = "pascalabc", input = request.Input, timeLimitMs = request.TimeLimitMs, memoryLimitMb = request.MemoryLimitMb, attestation };
        }
        else
        {
            payload = tests
                ? new { code = request.Code ?? string.Empty, tests = request.TestCases ?? request.Tests ?? Array.Empty<JsonElement>(), timeLimitMs = request.TimeLimitMs, memoryLimitMb = request.MemoryLimitMb, attestation }
                : new { code = request.Code ?? string.Empty, input = request.Input, timeLimitMs = request.TimeLimitMs, memoryLimitMb = request.MemoryLimitMb, attestation };
        }

        try
        {
            using var response = await client.PostAsJsonAsync(url, payload);
            var text = await TaskForgeLatency.MeasureAsync("http.read", "content", () => response.Content.ReadAsStringAsync());
            return Microsoft.AspNetCore.Http.Results.Content(text, response.Content.Headers.ContentType?.ToString() ?? "application/json", statusCode: (int)response.StatusCode);
        }
        catch (Exception ex)
        {
            return Microsoft.AspNetCore.Http.Results.Json(new { status = "runner_unavailable", message = ex.Message, runner = service }, statusCode: 503);
        }
    }

    internal sealed record CodeAnalysisResult(JsonElement? Attestation, IResult? Error);

    internal static async Task<CodeAnalysisResult> RequestCodeAttestationAsync(
        string language,
        string source,
        string profile,
        HttpClient client,
        IConfiguration configuration)
    {
        var analyzerUrl = (configuration["CodeAnalyzer:Url"] ?? "http://code-analyzer:8080").TrimEnd('/');
        var timeoutSeconds = Math.Clamp(configuration.GetValue("CodeAnalyzer:TimeoutSeconds", 8), 2, 30);
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        try
        {
            using var analyzerResponse = await client.PostAsJsonAsync(
                $"{analyzerUrl}/analyze",
                new
                {
                    language,
                    profile,
                    source,
                    extra_forbidden = (object?)null,
                    forbidden_calls = (string[]?)null,
                    required_calls = (string[]?)null
                },
                timeoutCts.Token);
            var analyzerText = await analyzerResponse.Content.ReadAsStringAsync(timeoutCts.Token);
            if (!analyzerResponse.IsSuccessStatusCode)
            {
                return new CodeAnalysisResult(null, Microsoft.AspNetCore.Http.Results.Json(
                    new { status = "judge_unavailable", message = "Обязательный анализ кода временно недоступен." },
                    statusCode: StatusCodes.Status503ServiceUnavailable));
            }

            using var analyzerDocument = JsonDocument.Parse(string.IsNullOrWhiteSpace(analyzerText) ? "{}" : analyzerText);
            var root = analyzerDocument.RootElement;
            var ok = root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("ok", out var okProperty)
                && okProperty.ValueKind is JsonValueKind.True or JsonValueKind.False
                && okProperty.GetBoolean();
            if (!ok)
            {
                // A policy rejection is not a form validation error. Do not expose
                // raw analyzer payloads (source snippets, internal rules or tokens).
                if (root.ValueKind != JsonValueKind.Object
                    || !root.TryGetProperty("ok", out var decision)
                    || decision.ValueKind != JsonValueKind.False)
                {
                    return new CodeAnalysisResult(null, Microsoft.AspNetCore.Http.Results.Json(
                        new { status = "judge_unavailable", message = "Анализатор вернул некорректный результат." },
                        statusCode: StatusCodes.Status503ServiceUnavailable));
                }
                return new CodeAnalysisResult(null, Microsoft.AspNetCore.Http.Results.Json(new
                {
                    status = "policy_error",
                    code = "CODE_POLICY_REJECTED",
                    message = "Код отклонён обязательной проверкой безопасности.",
                    howToFix = new[] { "Проверьте используемые библиотеки и операции: в учебной песочнице доступ к системным ресурсам ограничен." }
                }, statusCode: StatusCodes.Status422UnprocessableEntity));
            }
            if (!root.TryGetProperty("attestation", out var attestationProperty)
                || attestationProperty.ValueKind != JsonValueKind.Object)
            {
                return new CodeAnalysisResult(null, Microsoft.AspNetCore.Http.Results.Json(
                    new { status = "judge_unavailable", message = "Анализатор не выдал обязательную подпись безопасности." },
                    statusCode: StatusCodes.Status503ServiceUnavailable));
            }
            return new CodeAnalysisResult(attestationProperty.Clone(), null);
        }
        catch
        {
            return new CodeAnalysisResult(null, Microsoft.AspNetCore.Http.Results.Json(
                new { status = "judge_unavailable", message = "Обязательный анализ кода временно недоступен." },
                statusCode: StatusCodes.Status503ServiceUnavailable));
        }
    }

    internal static string? RunnerService(string lang, bool image) => (lang, image) switch
    {
        ("csharp", false) => "csharp-runner",
        ("cpp", false) => "cpp-runner",
        ("python", false) => "python-runner",
        ("java", false) => "java-runner",
        ("javascript", false) => "javascript-runner",
        ("pascal", false) => "pascal-runner",
        ("pascalabc", false) => "pascal-runner",
        ("cpp", true) => "cpp-runner",
        ("pascal", true) => "pascal-runner",
        ("pascalabc", true) => "pascal-runner",
        ("python", true) => "python-runner",
        _ => null
    };

}
