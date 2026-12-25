using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Runner.Models;
using Runner.Services;

namespace Runner.Controllers;

[ApiController]
[Route("[controller]")]
[RequestSizeLimit(RunnerLimits.MaxRequestBytes)]
public sealed class RunController : ControllerBase
{
    private static readonly TimeSpan CompilationTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan MaxBatchDuration = TimeSpan.FromSeconds(40);
    private static readonly JsonSerializerOptions ProgressJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IRoslynCompilationService _compiler;
    private readonly IExecutionService _execution;
    private readonly RunnerJobGate _jobGate;
    private readonly PolicyAttestationVerifier _attestationVerifier;
    private readonly ILogger<RunController> _logger;

    public RunController(
        IRoslynCompilationService compiler,
        IExecutionService execution,
        RunnerJobGate jobGate,
        PolicyAttestationVerifier attestationVerifier,
        ILogger<RunController> logger)
    {
        _compiler = compiler;
        _execution = execution;
        _jobGate = jobGate;
        _attestationVerifier = attestationVerifier;
        _logger = logger;
    }

    [HttpPost("run")]
    [HttpPost("/run")]
    public async Task<ActionResult<RunResponse>> Run([FromBody] RunRequest request)
    {
        if (request is null)
        {
            return BadRequest(new RunResponse
            {
                Status = "bad_request",
                ExitCode = 1,
                Error = "Request is empty."
            });
        }

        var validationError = RunnerLimits.Validate(request);
        if (validationError is not null)
        {
            return BadRequest(new RunResponse
            {
                Status = "bad_request",
                ExitCode = 1,
                Error = validationError
            });
        }

        var attestationError = _attestationVerifier.Verify("csharp", "standard", request.Code, request.Attestation);
        if (attestationError is not null)
        {
            _logger.LogWarning("C# runner rejected unattested source: {Reason}", attestationError);
            return StatusCode(StatusCodes.Status403Forbidden, new RunResponse
            {
                Status = "policy_error",
                ExitCode = 126,
                Error = "Решение не прошло обязательную проверку безопасности."
            });
        }

        var entered = false;
        try
        {
            await _jobGate.EnterAsync(HttpContext.RequestAborted);
            entered = true;

            RoslynCompilationResult compileResult;
            using (var compilationCts = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted))
            {
                compilationCts.CancelAfter(CompilationTimeout);
                try
                {
                    compileResult = _compiler.Compile(request.Code, compilationCts.Token);
                }
                catch (OperationCanceledException) when (!HttpContext.RequestAborted.IsCancellationRequested)
                {
                    return Ok(new RunResponse
                    {
                        Status = "compile_time_limit",
                        Stdout = "",
                        Stderr = "Compilation time limit exceeded.",
                        ExitCode = 124,
                        Error = "Compilation time limit exceeded."
                    });
                }
            }

            if (!compileResult.Ok || compileResult.Pe is null)
            {
                var policyFailure = compileResult.FailureKind == CompilationFailureKind.PolicyError;
                var infrastructureFailure = compileResult.FailureKind == CompilationFailureKind.InfrastructureError;
                return Ok(new RunResponse
                {
                    Status = infrastructureFailure ? "judge_unavailable" : policyFailure ? "policy_error" : "compile_error",
                    Stdout = "",
                    Stderr = "",
                    ExitCode = policyFailure ? 126 : 1,
                    Error = infrastructureFailure
                        ? "Runner compiler resources are temporarily unavailable."
                        : SanitizeRunnerText(compileResult.Error)
                });
            }

            var input = string.IsNullOrEmpty(request.Input) ? "\n" : request.Input;
            var (ran, stdout, error, status) = await _execution.RunAsync(
                compileResult.Pe,
                compileResult.Pdb ?? [],
                input,
                RunnerLimits.TimeLimitMs(request.TimeLimitMs),
                RunnerLimits.MemoryLimitMb(request.MemoryLimitMb),
                HttpContext.RequestAborted);

            return Ok(new RunResponse
            {
                Status = status,
                Stdout = stdout,
                Stderr = ran ? "" : FriendlyRunnerError(error),
                ExitCode = ran ? 0 : status == "policy_error" ? 126 : (status is "time_limit" or "cpu_limit" or "compile_time_limit" or "batch_time_limit") ? 124 : status == "output_limit" ? 125 : 1,
                Error = ran ? "" : FriendlyRunnerError(error)
            });
        }
        finally
        {
            if (entered)
            {
                _jobGate.Exit();
            }
        }
    }

    [HttpPost("tests")]
    [HttpPost("/run/tests")]
    [HttpPost("/run-tests")]
    public async Task<ActionResult<TestResultsResponse>> RunTests([FromBody] RunRequestWithTests request)
    {
        if (request is null)
        {
            return BadRequest(new { error = "Request is empty." });
        }

        var validationError = RunnerLimits.Validate(request);
        if (validationError is not null)
        {
            return BadRequest(new { error = validationError });
        }

        var attestationError = _attestationVerifier.Verify("csharp", "standard", request.Code, request.Attestation);
        if (attestationError is not null)
        {
            _logger.LogWarning("C# runner rejected unattested source: {Reason}", attestationError);
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                status = "policy_error",
                message = "Решение не прошло обязательную проверку безопасности."
            });
        }

        var entered = false;
        var streamProgress = string.Equals(Request.Query["stream"], "1", StringComparison.Ordinal);
        try
        {
            await _jobGate.EnterAsync(HttpContext.RequestAborted);
            entered = true;

            if (streamProgress)
            {
                Response.ContentType = "application/x-ndjson; charset=utf-8";
                Response.Headers["Cache-Control"] = "no-store";
                await WriteRunnerProgressAsync(new { kind = "stage", stage = "compiling" }, HttpContext.RequestAborted);
            }

            var tests = request.Tests ?? [];
            var previewLimit = RunnerLimits.BatchTestResultPreviewChars(tests.Count);
            RoslynCompilationResult compileResult;
            using (var compilationCts = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted))
            {
                compilationCts.CancelAfter(CompilationTimeout);
                try
                {
                    compileResult = _compiler.Compile(request.Code, compilationCts.Token);
                }
                catch (OperationCanceledException) when (!HttpContext.RequestAborted.IsCancellationRequested)
                {
                    var first = tests.FirstOrDefault();
                    var timedOut = new TestResultsResponse
                    {
                        Results =
                        [
                            new TestResult
                            {
                                Input = PreviewCaseText(first?.Input, previewLimit),
                                ExpectedOutput = PreviewCaseText(first?.ExpectedOutput, previewLimit),
                                ActualOutput = "",
                                Passed = false,
                                Status = "compile_time_limit",
                                ExitCode = 124,
                                Stderr = "Compilation time limit exceeded.",
                                CompileStderr = "Compilation time limit exceeded.",
                                Hidden = first?.IsHidden ?? false
                            }
                        ]
                    };
                    if (streamProgress)
                    {
                        await WriteRunnerProgressAsync(new { kind = "test", testIndex = 1, passed = false }, HttpContext.RequestAborted);
                        await WriteRunnerProgressAsync(new { results = timedOut.Results }, HttpContext.RequestAborted);
                        return new EmptyResult();
                    }
                    return Ok(timedOut);
                }
            }

            if (!compileResult.Ok || compileResult.Pe is null)
            {
                var first = tests.FirstOrDefault();
                var policyFailure = compileResult.FailureKind == CompilationFailureKind.PolicyError;
                var infrastructureFailure = compileResult.FailureKind == CompilationFailureKind.InfrastructureError;
                var failed = new TestResultsResponse
                {
                    Results =
                    [
                        new TestResult
                        {
                            Input = PreviewCaseText(first?.Input, previewLimit),
                            ExpectedOutput = PreviewCaseText(first?.ExpectedOutput, previewLimit),
                            ActualOutput = "",
                            Passed = false,
                            Status = infrastructureFailure ? "judge_unavailable" : policyFailure ? "policy_error" : "compile_error",
                            ExitCode = policyFailure ? 126 : 1,
                            Stderr = infrastructureFailure
                                ? "Runner compiler resources are temporarily unavailable."
                                : policyFailure ? "Решение отклонено системой безопасности." : "",
                            CompileStderr = policyFailure || infrastructureFailure ? null : PreviewCaseText(SanitizeRunnerText(compileResult.Error), previewLimit),
                            Hidden = first?.IsHidden ?? false
                        }
                    ]
                };
                if (streamProgress)
                {
                    await WriteRunnerProgressAsync(new { kind = "test", testIndex = 1, passed = false }, HttpContext.RequestAborted);
                    await WriteRunnerProgressAsync(new { results = failed.Results }, HttpContext.RequestAborted);
                    return new EmptyResult();
                }
                return Ok(failed);
            }

            if (streamProgress)
                await WriteRunnerProgressAsync(new { kind = "stage", stage = "testing" }, HttpContext.RequestAborted);

            var results = new List<TestResult>(tests.Count);
            var stoppedAfterFirstFailure = false;
            var timeLimitMs = RunnerLimits.TimeLimitMs(request.TimeLimitMs);
            var memoryLimitMb = RunnerLimits.MemoryLimitMb(request.MemoryLimitMb);

            using var batchCts = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
            batchCts.CancelAfter(MaxBatchDuration);

            foreach (var test in tests)
            {
                HttpContext.RequestAborted.ThrowIfCancellationRequested();
                if (batchCts.IsCancellationRequested)
                {
                    results.Add(BatchTimeoutResult(test, previewLimit));
                    if (streamProgress)
                        await WriteRunnerProgressAsync(new { kind = "test", testIndex = results.Count, passed = false }, HttpContext.RequestAborted);
                    break;
                }

                var input = string.IsNullOrEmpty(test.Input) ? "\n" : test.Input;
                (bool ran, string stdout, string error, string status) runResult;
                try
                {
                    runResult = await _execution.RunAsync(
                        compileResult.Pe,
                        compileResult.Pdb ?? [],
                        input,
                        timeLimitMs,
                        memoryLimitMb,
                        batchCts.Token);
                }
                catch (OperationCanceledException) when (!HttpContext.RequestAborted.IsCancellationRequested)
                {
                    results.Add(BatchTimeoutResult(test, previewLimit));
                    if (streamProgress)
                        await WriteRunnerProgressAsync(new { kind = "test", testIndex = results.Count, passed = false }, HttpContext.RequestAborted);
                    break;
                }

                var (ran, stdout, error, status) = runResult;
                var actual = stdout ?? "";
                var passed = ran && string.Equals(
                    NormalizeOutput(test.ExpectedOutput ?? ""),
                    NormalizeOutput(actual),
                    StringComparison.Ordinal);

                if (!ran && string.IsNullOrEmpty(actual))
                {
                    actual = FriendlyRunnerError(error);
                }

                results.Add(new TestResult
                {
                    Input = PreviewCaseText(test.Input, previewLimit),
                    ExpectedOutput = PreviewCaseText(test.ExpectedOutput, previewLimit),
                    ActualOutput = PreviewCaseText(actual, previewLimit),
                    Passed = passed,
                    Status = passed ? "ok" : ran ? "wrong_answer" : status,
                    ExitCode = ran ? 0 : status == "policy_error" ? 126 : (status is "time_limit" or "cpu_limit" or "compile_time_limit" or "batch_time_limit") ? 124 : status == "output_limit" ? 125 : 1,
                    Stderr = ran ? "" : PreviewCaseText(FriendlyRunnerError(error), previewLimit),
                    CompileStderr = null,
                    Hidden = test.IsHidden
                });
                if (streamProgress)
                    await WriteRunnerProgressAsync(new { kind = "test", testIndex = results.Count, passed }, HttpContext.RequestAborted);

                if (!passed)
                {
                    stoppedAfterFirstFailure = results.Count < tests.Count;
                    break;
                }

                if (string.Equals(status, "policy_error", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(status, "judge_unavailable", StringComparison.OrdinalIgnoreCase)
                    || batchCts.IsCancellationRequested)
                {
                    break;
                }
            }

            var response = new TestResultsResponse { Results = results, StoppedAfterFirstFailure = stoppedAfterFirstFailure };
            if (streamProgress)
            {
                await WriteRunnerProgressAsync(new { results = response.Results, stoppedAfterFirstFailure = response.StoppedAfterFirstFailure }, HttpContext.RequestAborted);
                return new EmptyResult();
            }
            return Ok(response);
        }
        finally
        {
            if (entered)
            {
                _jobGate.Exit();
            }
        }
    }

    private static TestResult BatchTimeoutResult(TestCase test, int previewLimit)
        => new()
        {
            Input = PreviewCaseText(test.Input, previewLimit),
            ExpectedOutput = PreviewCaseText(test.ExpectedOutput, previewLimit),
            ActualOutput = "",
            Passed = false,
            Status = "batch_time_limit",
            ExitCode = 124,
            Stderr = "Batch time limit exceeded.",
            CompileStderr = null,
            Hidden = test.IsHidden
        };

    private static string PreviewCaseText(string? text, int previewLimit)
    {
        var value = text ?? string.Empty;
        if (value.Length <= previewLimit) return value;
        var end = previewLimit;
        if (end > 0 && char.IsHighSurrogate(value[end - 1])) end--;
        return value[..end] + "...<preview truncated>";
    }

    private static string NormalizeOutput(string value)
    {
        var normalized = value
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("\r", "\n", StringComparison.Ordinal);
        var lines = normalized.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            // Match the other runners: a trailing ASCII space at the end of a
            // line is ignored, while leading/internal whitespace stays exact.
            lines[i] = lines[i].TrimEnd(' ');
        }
        return string.Join("\n", lines).TrimEnd('\n');
    }

    private static string FriendlyRunnerError(string? value)
    {
        var text = value ?? "";
        var lower = text.ToLowerInvariant();
        if (lower.Contains("fork/exec", StringComparison.Ordinal) && lower.Contains("permission denied", StringComparison.Ordinal))
        {
            return "Не удалось запустить программу: нет прав на выполнение файла проверки.";
        }
        return SanitizeRunnerText(text);
    }

    private static string SanitizeRunnerText(string? value)
    {
        var text = value ?? "";
        if (string.IsNullOrWhiteSpace(text))
        {
            return text;
        }
        text = System.Text.RegularExpressions.Regex.Replace(text, @"/tmp/taskforge-[^\s:]+", "[временный файл]");
        text = System.Text.RegularExpressions.Regex.Replace(text, @"/tmp/go-build[^\s:]+", "[временный файл]");
        text = System.Text.RegularExpressions.Regex.Replace(text, @"/app/[^\s:]+", "[внутренний файл]");
        return text.Length <= 64 * 1024 ? text : text[..(64 * 1024)];
    }

    private async Task WriteRunnerProgressAsync(object value, CancellationToken ct)
    {
        await Response.WriteAsync(JsonSerializer.Serialize(value, ProgressJsonOptions) + "\n", ct);
        await Response.Body.FlushAsync(ct);
    }
}
