using System.Diagnostics;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Text.Json.Serialization;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace TaskForge.Execution.Worker;

public sealed partial class Worker(ILogger<Worker> logger, IHttpClientFactory httpClientFactory, IConfiguration configuration) : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    // Unique per process restart; the container hostname disambiguates cluster instances.
    private readonly string _workerInstance = BuildWorkerInstance();

    internal static string BuildWorkerInstance()
    {
        var configured = Environment.GetEnvironmentVariable("TASKFORGE_NODE_LABEL") ?? "unlabeled";
        var label = configured.Length is > 0 and <= 32 && configured.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
            ? configured : "unlabeled";
        var host = Environment.MachineName;
        if (host.Length > 40) host = host[..40];
        return $"{label}/{host}/{Guid.NewGuid():N}";
    }

    private void AddWorkerHeaders(HttpRequestMessage request, ExecutionJobDto? job = null)
    {
        request.Headers.TryAddWithoutValidation("X-TaskForge-Execution-Worker", _workerInstance);
        if (job is null) return;
        request.Headers.TryAddWithoutValidation("X-TaskForge-Execution-Job", job.Id.ToString("D"));
        request.Headers.TryAddWithoutValidation("X-TaskForge-Execution-Attempt", job.AttemptCount.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private const string QueueName = "taskforge.compute.code.v1";
    private sealed record DispatchMessage(Guid JobId, int Generation);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var factory = new ConnectionFactory
        {
            HostName = configuration["RabbitMq:Host"] ?? "rabbitmq",
            Port = configuration.GetValue("RabbitMq:Port", 5672),
            VirtualHost = configuration["RabbitMq:VirtualHost"] ?? "/",
            UserName = configuration["RabbitMq:UserName"] ?? "taskforge",
            Password = configuration["RabbitMq:Password"] ?? throw new InvalidOperationException("RabbitMQ password required"),
            AutomaticRecoveryEnabled = false,
            RequestedHeartbeat = TimeSpan.FromSeconds(15),
            RequestedConnectionTimeout = TimeSpan.FromSeconds(5)
        };
        var hosts = (configuration["RabbitMq:Hosts"] ?? factory.HostName).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var suspended = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (suspended && !await MayResubscribeAsync(stoppingToken))
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                    continue;
                }
                suspended = false;
                await using var connection = await factory.CreateConnectionAsync(hosts, cancellationToken: stoppingToken);
                await using var channel = await connection.CreateChannelAsync(cancellationToken: stoppingToken);
                using var session = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                connection.ConnectionShutdownAsync += (_, _) => { ended.TrySetResult(); return Task.CompletedTask; };
                channel.ChannelShutdownAsync += (_, _) => { ended.TrySetResult(); return Task.CompletedTask; };
                await channel.QueueDeclareAsync("taskforge.compute.dead.v1", true, false, false,
                    new Dictionary<string, object?> { ["x-queue-type"] = "quorum", ["x-message-ttl"] = 86400000 }, cancellationToken: session.Token);
                await channel.QueueDeclareAsync(QueueName, true, false, false, new Dictionary<string, object?>
                {
                    ["x-queue-type"] = "quorum", ["x-dead-letter-exchange"] = "",
                    ["x-dead-letter-routing-key"] = "taskforge.compute.dead.v1", ["x-delivery-limit"] = 20
                }, cancellationToken: session.Token);
                await channel.BasicQosAsync(0, 1, false, session.Token);
                var consumer = new AsyncEventingBasicConsumer(channel);
                consumer.UnregisteredAsync += (_, _) => { ended.TrySetResult(); return Task.CompletedTask; };
                consumer.ReceivedAsync += async (_, delivery) =>
                {
                    var token = session.Token;
                    DispatchMessage? message;
                    try { message = JsonSerializer.Deserialize<DispatchMessage>(delivery.Body.Span, JsonOptions); }
                    catch (JsonException) { message = null; }
                    if (message is null || message.JobId == Guid.Empty || message.Generation < 0)
                    {
                        await channel.BasicRejectAsync(delivery.DeliveryTag, false, token);
                        return;
                    }
                    try
                    {
                        var job = await ClaimJobAsync(message, token);
                        if (job is not null)
                        {
                            await PublishLiveProgressAsync(job, "claimed", token);
                            await ProcessJobAsync(job, token);
                        }
                        // Duplicate/stale messages are safe to acknowledge; the DB owns expiry recovery.
                        await channel.BasicAckAsync(delivery.DeliveryTag, false, token);
                    }
                    catch (WorkerNotAdmittedException)
                    {
                        // Closing this channel returns the unacknowledged message to a
                        // different consumer. Never ACK a refusal as a duplicate job.
                        suspended = true;
                        logger.LogWarning("Compute worker {Worker} suspended until admitted by the cluster", _workerInstance);
                        ended.TrySetResult();
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                    catch (Exception ex)
                    {
                        logger.LogWarning("Compute delivery failed: {ErrorType}", ex.GetType().Name);
                        // Bounded backoff on a failed delivery, never idle polling.
                        try { await Task.Delay(TimeSpan.FromSeconds(2), token); await channel.BasicRejectAsync(delivery.DeliveryTag, true, token); }
                        catch (Exception) { ended.TrySetResult(); }
                    }
                };
                await channel.BasicConsumeAsync(QueueName, false, consumer, session.Token);
                try { await ended.Task.WaitAsync(stoppingToken); }
                finally { await session.CancelAsync(); }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogWarning("Compute consumer will reconnect: {ErrorType}", ex.GetType().Name); }
            await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
        }
    }

    private sealed class WorkerNotAdmittedException : Exception { }

    private async Task<bool> MayResubscribeAsync(CancellationToken ct)
    {
        using var client = httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(5);
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"{ServiceUrl("ExecutionApi", "http://execution-api:8080")}/api/internal/execution/worker-access")
        { Content = JsonContent.Create(new { workload = "execution-worker", workerId = _workerInstance }) };
        AddInternalKey(request);
        using var response = await client.SendAsync(request, ct);
        return response.StatusCode == System.Net.HttpStatusCode.NoContent;
    }

    private async Task<ExecutionJobDto?> ClaimJobAsync(DispatchMessage message, CancellationToken ct)
    {
        var client = httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(5);
        var budget = new ExecutionLeaseBudget();
        var sentAt = budget.Timestamp;
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{ServiceUrl("ExecutionApi", "http://execution-api:8080")}/api/internal/execution/jobs/{message.JobId:D}/claim")
        { Content = JsonContent.Create(new { generation = message.Generation, workerId = _workerInstance }) };
        AddInternalKey(request);
        AddWorkerHeaders(request);
        using var response = await client.SendAsync(request, ct);
        if (response.StatusCode is System.Net.HttpStatusCode.Conflict or System.Net.HttpStatusCode.ServiceUnavailable)
            throw new WorkerNotAdmittedException();
        response.EnsureSuccessStatusCode();
        var payload = await response.Content.ReadFromJsonAsync<ClaimResponse>(JsonOptions, ct);
        if (payload?.Job is not { } job) return null;
        if (job.LeaseToken == Guid.Empty || !budget.Confirm(sentAt, job.LeaseSeconds))
            throw new ExecutionClaimLostException();
        job.Budget = budget;
        return job;
    }

    internal async Task ProcessJobAsync(ExecutionJobDto job, CancellationToken ct)
    {
        using var work = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var started = Stopwatch.StartNew();
        var stage = "prepare";
        var heartbeat = KeepClaimAliveAsync(job, work, ct, () => stage, started);
        var leaseGuard = StopAtLeaseDeadlineAsync(job, work);
        logger.LogInformation("[TFQUEUE] WORK_START worker={Worker} job={JobId} submission={SubmissionId} assignment={AssignmentId} attempt={Attempt} language={Language}",
            _workerInstance, job.Id, job.SubmissionId, job.AssignmentId, job.AttemptCount, job.Language);
        try
        {
            var tests = ParseTests(job.TestsJson);
            RunnerResult runnerResult;
            logger.LogInformation("[TFQUEUE] TESTS_READY worker={Worker} job={JobId} attempt={Attempt} testCount={TestCount}",
                _workerInstance, job.Id, job.AttemptCount, tests.Length);
            if (tests.Length == 0)
            {
                runnerResult = RunnerResult.NoTests();
            }
            else
            {
                stage = "analyze";
                await PublishLiveProgressAsync(job, "analyzing", ct);
                var analyzerStarted = Stopwatch.GetTimestamp();
                logger.LogInformation("[TFQUEUE] ANALYZER_START worker={Worker} job={JobId} attempt={Attempt} language={Language}",
                    _workerInstance, job.Id, job.AttemptCount, job.Language);
                var policy = await AnalyzePolicyAsync(job, work.Token);
                logger.LogInformation("[TFQUEUE] ANALYZER_DONE worker={Worker} job={JobId} attempt={Attempt} durationMs={DurationMs:F1} attested={Attested} blockedVerdict={BlockedVerdict}",
                    _workerInstance, job.Id, job.AttemptCount, Stopwatch.GetElapsedTime(analyzerStarted).TotalMilliseconds,
                    policy.Attestation.HasValue, policy.Block?.Verdict ?? "none");
                stage = "runner";
                runnerResult = policy.Block
                    ?? (policy.Attestation.HasValue
                        ? await RunTestsAsync(job, tests, policy.Attestation.Value, work.Token)
                        : RunnerResult.Error("JudgeUnavailable", "Сервис анализа кода не выдал обязательную подпись безопасности."));
            }

            stage = "complete";
            logger.LogInformation("[TFQUEUE] WORK_RESULT worker={Worker} job={JobId} submission={SubmissionId} attempt={Attempt} verdict={Verdict} score={Score} elapsedMs={ElapsedMs}",
                _workerInstance, job.Id, job.SubmissionId, job.AttemptCount, runnerResult.Verdict, runnerResult.Score, started.ElapsedMilliseconds);
            var complete = new CompleteExecutionJobRequest(
                Status: runnerResult.Verdict,
                Stdout: runnerResult.Stdout,
                Stderr: runnerResult.Stderr,
                ExitCode: runnerResult.ExitCode,
                DurationMs: started.ElapsedMilliseconds,
                Score: runnerResult.Score,
                Passed: runnerResult.Passed,
                Result: runnerResult.ToSolutionJson(),
                AttemptCount: job.AttemptCount,
                LeaseToken: job.LeaseToken);

            if (!job.Budget.IsAlive) throw new ExecutionClaimLostException();
            work.Token.ThrowIfCancellationRequested();

            // Runner currently returns its test array as one batch. Forward only
            // pass/fail bits; the UI reveals them in order without exposing test data.
            // Start that compact browser event and the durable result write together.
            var liveDelivery = PublishLiveProgressAsync(job, "finished", work.Token,
                tests: GetLiveTestStatuses(runnerResult.Results), status: runnerResult.Verdict,
                score: runnerResult.Score, passedAllTests: runnerResult.Passed);
            var durableCompletion = CompleteJobAsync(job, complete, work.Token);
            await Task.WhenAll(liveDelivery, durableCompletion);

            // Completion atomically checks the same worker/token/attempt and
            // unexpired lease under the job row lock. A separate final heartbeat
            // duplicated that transaction without strengthening this fence.
            // Periodic renewal and the monotonic deadline still protect long runs.
            stage = "job-complete";
            logger.LogInformation("[TFQUEUE] COMPLETE_SEND worker={Worker} job={JobId} submission={SubmissionId} attempt={Attempt}",
                _workerInstance, job.Id, job.SubmissionId, job.AttemptCount);
            stage = "finished";
            logger.LogInformation("[TFQUEUE] WORK_FINISHED worker={Worker} job={JobId} submission={SubmissionId} attempt={Attempt} verdict={Verdict} score={Score} elapsedMs={ElapsedMs}",
                _workerInstance, job.Id, job.SubmissionId, job.AttemptCount, runnerResult.Verdict, runnerResult.Score, started.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested || ct.IsCancellationRequested)
        {
            logger.LogWarning("[TFQUEUE] WORK_CANCELLED worker={Worker} job={JobId} submission={SubmissionId} attempt={Attempt} stage={Stage} elapsedMs={ElapsedMs} shuttingDown={ShuttingDown}",
                _workerInstance, job.Id, job.SubmissionId, job.AttemptCount, stage, started.ElapsedMilliseconds, ct.IsCancellationRequested);
            throw;
        }
        catch (ExecutionClaimLostException)
        {
            logger.LogWarning("[TFQUEUE] WORK_CLAIM_LOST worker={Worker} job={JobId} submission={SubmissionId} attempt={Attempt} stage={Stage} elapsedMs={ElapsedMs}",
                _workerInstance, job.Id, job.SubmissionId, job.AttemptCount, stage, started.ElapsedMilliseconds);
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError("[TFQUEUE] WORK_FAILED worker={Worker} job={JobId} submission={SubmissionId} attempt={Attempt} stage={Stage} elapsedMs={ElapsedMs} errorType={ErrorType}",
                _workerInstance, job.Id, job.SubmissionId, job.AttemptCount, stage, started.ElapsedMilliseconds, ex.GetType().Name);
            throw;
        }
        finally
        {
            await work.CancelAsync();
            try { await Task.WhenAll(heartbeat, leaseGuard); }
            catch (OperationCanceledException) when (work.IsCancellationRequested) { }
            logger.LogInformation("[TFQUEUE] WORK_EXIT worker={Worker} job={JobId} submission={SubmissionId} attempt={Attempt} lastStage={Stage} elapsedMs={ElapsedMs}",
                _workerInstance, job.Id, job.SubmissionId, job.AttemptCount, stage, started.ElapsedMilliseconds);
        }
    }

    private async Task KeepClaimAliveAsync(ExecutionJobDto job, CancellationTokenSource work, CancellationToken stoppingToken,
        Func<string> currentStage, Stopwatch started)
    {
        while (!work.IsCancellationRequested && !stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(job.LeaseSeconds / 3, 5, 20)), work.Token);
                await RenewClaimAsync(job, work.Token, requireConfirmation: false);
                logger.LogInformation("[TFQUEUE] WORK_PROGRESS worker={Worker} job={JobId} submission={SubmissionId} attempt={Attempt} stage={Stage} elapsedSeconds={ElapsedSeconds}",
                    _workerInstance, job.Id, job.SubmissionId, job.AttemptCount, currentStage(), (long)started.Elapsed.TotalSeconds);
            }
            catch (OperationCanceledException) when (work.IsCancellationRequested || stoppingToken.IsCancellationRequested) { break; }
            catch (ExecutionClaimLostException)
            {
                logger.LogWarning("[TFQUEUE] HEARTBEAT_CLAIM_LOST worker={Worker} job={JobId} attempt={Attempt}; stopping stale attempt",
                    _workerInstance, job.Id, job.AttemptCount);
                await work.CancelAsync();
                break;
            }
            catch (Exception ex)
            {
                // A failed request never extends the local lease. The separate
                // monotonic deadline guard cancels work before its last ack expires.
                logger.LogWarning("[TFQUEUE] HEARTBEAT_EXCEPTION worker={Worker} job={JobId} attempt={Attempt} errorType={ErrorType}",
                    _workerInstance, job.Id, job.AttemptCount, ex.GetType().Name);
            }
        }
    }

    private async Task StopAtLeaseDeadlineAsync(ExecutionJobDto job, CancellationTokenSource work)
    {
        while (!work.IsCancellationRequested)
        {
            if (!job.Budget.IsAlive)
            {
                logger.LogWarning("[TFQUEUE] LEASE_DEADLINE worker={Worker} job={JobId} attempt={Attempt}; cancelling execution",
                    _workerInstance, job.Id, job.AttemptCount);
                await work.CancelAsync();
                return;
            }
            try { await Task.Delay(TimeSpan.FromMilliseconds(250), work.Token); }
            catch (OperationCanceledException) when (work.IsCancellationRequested) { return; }
        }
    }

    private async Task RenewClaimAsync(ExecutionJobDto job, CancellationToken ct, bool requireConfirmation)
    {
        if (!job.Budget.IsAlive) throw new ExecutionClaimLostException();
        var client = httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(5);
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"{ServiceUrl("ExecutionApi", "http://execution-api:8080")}/api/internal/execution/jobs/{job.Id}/heartbeat")
        {
            Content = JsonContent.Create(new { attemptCount = job.AttemptCount, leaseToken = job.LeaseToken }, options: JsonOptions)
        };
        AddInternalKey(request);
        AddWorkerHeaders(request, job);
        var started = job.Budget.Timestamp;
        using var response = await client.SendAsync(request, ct);
        if (response.StatusCode is System.Net.HttpStatusCode.Conflict or System.Net.HttpStatusCode.NotFound)
        {
            logger.LogWarning("[TFQUEUE] HEARTBEAT_CONFLICT worker={Worker} job={JobId} attempt={Attempt} status=409",
                _workerInstance, job.Id, job.AttemptCount);
            throw new ExecutionClaimLostException();
        }
        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning("[TFQUEUE] HEARTBEAT_HTTP_ERROR worker={Worker} job={JobId} attempt={Attempt} httpStatus={Status} confirm={Confirm}",
                _workerInstance, job.Id, job.AttemptCount, (int)response.StatusCode, requireConfirmation);
            response.EnsureSuccessStatusCode();
        }
        var renewal = await response.Content.ReadFromJsonAsync<LeaseRenewal>(JsonOptions, ct);
        if (renewal is not { Ok: true } || !job.Budget.Confirm(started, renewal.LeaseSeconds))
            throw new ExecutionClaimLostException();
        logger.LogDebug("[TFQUEUE] HEARTBEAT_ACK worker={Worker} job={JobId} attempt={Attempt} confirm={Confirm}",
            _workerInstance, job.Id, job.AttemptCount, requireConfirmation);
    }

    private sealed class ExecutionClaimLostException : Exception { }

    private async Task<PolicyAnalysisResult> AnalyzePolicyAsync(ExecutionJobDto job, CancellationToken ct)
    {
        if (!configuration.GetValue("CodeAnalyzer:Enabled", true))
        {
            return new PolicyAnalysisResult(
                RunnerResult.Error("JudgeUnavailable", "Обязательный сервис анализа кода отключён."),
                null);
        }

        var baseUrl = (configuration["CodeAnalyzer:Url"] ?? "http://code-analyzer:8080").TrimEnd('/');
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return new PolicyAnalysisResult(
                RunnerResult.Error("JudgeUnavailable", "Не настроен обязательный сервис анализа кода."),
                null);
        }

        var forbidden = ParseStringArray(job.CodeForbiddenCallsJson);
        var required = ParseStringArray(job.CodeRequiredCallsJson);
        var client = httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(System.Math.Clamp(configuration.GetValue("CodeAnalyzer:TimeoutSeconds", 8), 2, 60));

        var payload = new AnalyzerRequest(
            Language: NormalizeLanguage(job.Language),
            Profile: "standard",
            Source: job.Code ?? string.Empty,
            ExtraForbidden: null,
            ForbiddenCalls: forbidden.Length > 0 ? forbidden : null,
            RequiredCalls: required.Length > 0 ? required : null);

        try
        {
            using var response = await client.PostAsJsonAsync($"{baseUrl}/analyze", payload, JsonOptions, ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                var failClosed = configuration.GetValue("CodeAnalyzer:FailClosed", true);
                return new PolicyAnalysisResult(
                    failClosed
                        ? RunnerResult.Error("JudgeUnavailable", $"Code analyzer returned {(int)response.StatusCode}.", CloneJson(text))
                        : RunnerResult.Error("JudgeUnavailable", "Обязательная проверка кода не выполнена."),
                    null);
            }

            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(text) ? "{}" : text);
            var root = doc.RootElement.Clone();
            var ok = root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("ok", out var okProp)
                && okProp.ValueKind is JsonValueKind.True or JsonValueKind.False
                && okProp.GetBoolean();

            if (ok)
            {
                if (!root.TryGetProperty("attestation", out var attestation)
                    || attestation.ValueKind != JsonValueKind.Object)
                {
                    return new PolicyAnalysisResult(
                        RunnerResult.Error("JudgeUnavailable", "Code analyzer returned success without a signed attestation.", root),
                        null);
                }
                return new PolicyAnalysisResult(null, attestation.Clone());
            }

            var clientPolicyPayload = BuildClientPolicyPayload(root, job.Code ?? string.Empty);
            return new PolicyAnalysisResult(
                RunnerResult.PolicyFailed(clientPolicyPayload, BuildPolicyMessage(clientPolicyPayload)),
                null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            var failClosed = configuration.GetValue("CodeAnalyzer:FailClosed", true);
            return new PolicyAnalysisResult(
                failClosed
                    ? RunnerResult.Error("JudgeUnavailable", "Сервис анализа кода недоступен: " + ex.Message, CloneJson(JsonSerializer.Serialize(new { error = ex.Message }, JsonOptions)))
                    : RunnerResult.Error("JudgeUnavailable", "Обязательная проверка кода не выполнена."),
                null);
        }
    }

    private async Task<RunnerResult> RunTestsAsync(ExecutionJobDto job, JsonElement[] tests, JsonElement attestation, CancellationToken ct)
    {
        var language = NormalizeLanguage(job.Language);
        var baseUrl = RunnerUrl(language);
        if (baseUrl is null)
        {
            return RunnerResult.Error("JudgeUnavailable", $"Unsupported language: {job.Language}");
        }

        // Go runners use json.Decoder.DisallowUnknownFields(), so the worker must not
        // send the broader internal RunnerRequest shape here. Sending fields such as
        // language, input or testCases to /run-tests makes cpp/java/js/pascal/python
        // runners reject the request with 400 before the code is executed.
        object payload = language == "pascalabc"
            ? new PascalAbcRunnerTestsRequest(job.Code ?? string.Empty, "pascalabc", tests, job.TimeLimitMs, job.MemoryLimitMb, attestation)
            : new RunnerTestsRequest(job.Code ?? string.Empty, tests, job.TimeLimitMs, job.MemoryLimitMb, attestation);
        var client = httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(System.Math.Clamp(configuration.GetValue("Judge:TimeoutSeconds", 90), 80, 180));
        var attempts = System.Math.Clamp(configuration.GetValue("Judge:RunnerAttempts", 3), 1, 5);

        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            try
            {
                logger.LogInformation(
                    "Dispatching execution job {JobId} to {Language} runner at {RunnerUrl} with {TestCount} tests (attempt {Attempt}/{Attempts}).",
                    job.Id, language, baseUrl, tests.Length, attempt, attempts);

                var runnerStarted = Stopwatch.GetTimestamp();
                using var runnerRequest = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/run-tests?stream=1")
                {
                    Content = JsonContent.Create(payload, options: JsonOptions)
                };
                using var response = await client.SendAsync(runnerRequest, HttpCompletionOption.ResponseHeadersRead, ct);
                var streamingProgress = string.Equals(response.Content.Headers.ContentType?.MediaType,
                    "application/x-ndjson", StringComparison.OrdinalIgnoreCase);
                if (!streamingProgress) await PublishLiveProgressAsync(job, "testing", ct);
                var text = streamingProgress
                    ? await ReadRunnerResponseWithProgressAsync(job, response.Content, ct)
                    : await ReadBoundedRunnerResponseAsync(response.Content, ct);
                logger.LogInformation("[TFQUEUE] RUNNER_HTTP worker={Worker} job={JobId} submission={SubmissionId} attempt={Attempt} runnerAttempt={RunnerAttempt} language={Language} httpStatus={HttpStatus} elapsedMs={ElapsedMs:F1} responseBytes={ResponseBytes}",
                    _workerInstance, job.Id, job.SubmissionId, job.AttemptCount, attempt, language,
                    (int)response.StatusCode, Stopwatch.GetElapsedTime(runnerStarted).TotalMilliseconds, Encoding.UTF8.GetByteCount(text));
                if (!response.IsSuccessStatusCode)
                {
                    var safeText = SanitizeRunnerText(text);
                    logger.LogWarning(
                        "Runner for job {JobId} returned status {StatusCode} on attempt {Attempt}/{Attempts}",
                        job.Id, (int)response.StatusCode, attempt, attempts);

                    if (attempt < attempts && IsTransientRunnerStatus(response.StatusCode))
                    {
                        await DelayRunnerRetryAsync(attempt, ct);
                        continue;
                    }

                    return RunnerResult.Error("JudgeUnavailable", $"Runner returned {(int)response.StatusCode}.", CloneJson(safeText));
                }

                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(text) ? "{}" : text);
                var root = SanitizeRunnerPayload(doc.RootElement.Clone());
                var results = ExtractResults(root);
                var hasResults = results.HasValue && results.Value.ValueKind == JsonValueKind.Array;
                var total = hasResults ? results!.Value.GetArrayLength() : 0;
                var passed = hasResults ? results!.Value.EnumerateArray().Count(IsPassedResult) : 0;
                var allPassed = total > 0 && passed == total;
                var judgeUnavailable = IsJudgeUnavailableRoot(root)
                    || (hasResults && results!.Value.EnumerateArray().Any(IsJudgeUnavailableResult));
                var incompleteSuccessfulBatch = hasResults && total > 0 && passed == total && total < tests.Length;
                var incompleteOrMalformedBatch = IsIncompleteRunnerBatch(root, results, tests.Length);

                if (judgeUnavailable || incompleteSuccessfulBatch || incompleteOrMalformedBatch)
                {
                    logger.LogWarning(
                        "Runner for job {JobId} reported an infrastructure or incomplete-batch failure on attempt {Attempt}/{Attempts}; the submission will not be classified as Rejected.",
                        job.Id, attempt, attempts);

                    if (attempt < attempts)
                    {
                        await DelayRunnerRetryAsync(attempt, ct);
                        continue;
                    }

                    return RunnerResult.Error("JudgeUnavailable", "Runner temporarily unavailable.", root);
                }

                var policyError = IsPolicyErrorRoot(root)
                    || (hasResults && results!.Value.EnumerateArray().Any(IsPolicyErrorResult));
                var compileError = !policyError && (IsCompileErrorRoot(root)
                    || (hasResults && results!.Value.EnumerateArray().Any(IsCompileErrorResult)));
                var timeLimit = IsTimeLimitRoot(root)
                    || (hasResults && results!.Value.EnumerateArray().Any(IsTimeLimitResult));
                var outputLimit = IsOutputLimitResult(root) || (hasResults && results!.Value.EnumerateArray().Any(IsOutputLimitResult));
                var runtimeError = IsRuntimeErrorResult(root) || (hasResults && results!.Value.EnumerateArray().Any(IsRuntimeErrorResult));
                // An explicit runner failure outranks a vacuous all-passed summary.
                var verdict = policyError ? "PolicyFailed" : timeLimit ? "TimeLimitExceeded" : outputLimit ? "OutputLimitExceeded" : compileError ? "CompileError" : runtimeError ? "RuntimeError" : allPassed ? "Accepted" : "Rejected";
                logger.LogInformation(
                    "[TFJUDGE OUTCOME] job={JobId} submission={SubmissionId} language={Language} attempt={Attempt} requested_tests={RequestedTests} completed_tests={CompletedTests} passed_tests={PassedTests} runner_duration_ms={RunnerDurationMs} configured_time_limit_ms={TimeLimitMs} configured_memory_limit_mb={MemoryLimitMb} response_bytes={ResponseBytes} verdict={Verdict} case_statuses={CaseStatuses}",
                    job.Id, job.SubmissionId, language, attempt, tests.Length, total, passed,
                    Stopwatch.GetElapsedTime(runnerStarted).TotalMilliseconds, job.TimeLimitMs, job.MemoryLimitMb,
                    Encoding.UTF8.GetByteCount(text), verdict, RunnerCaseStatusSummary(results));
                var score = ComputeRunnerScore(passed, tests.Length);
                var policyMessage = policyError ? "\u0420\u0435\u0448\u0435\u043d\u0438\u0435 \u043e\u0442\u043a\u043b\u043e\u043d\u0435\u043d\u043e \u0441\u0438\u0441\u0442\u0435\u043c\u043e\u0439 \u0431\u0435\u0437\u043e\u043f\u0430\u0441\u043d\u043e\u0441\u0442\u0438." : null;
                return new RunnerResult(verdict, score, verdict == "Accepted", root, results, null, policyMessage, null, compileError);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (InvalidDataException)
            {
                logger.LogError("[TFJUDGE OVERSIZED RESPONSE] job={JobId} language={Language} limit_bytes={LimitBytes}; no retry because the response violates the runner contract.",
                    job.Id, language, MaxRunnerResponseBytes);
                return RunnerResult.Error("JudgeUnavailable", "Runner returned a response larger than the safe limit.");
            }
            catch (Exception ex)
            {
                var safeMessage = FriendlyRunnerText(ex.Message);
                logger.LogWarning("[TFQUEUE] RUNNER_EXCEPTION worker={Worker} job={JobId} submission={SubmissionId} attempt={Attempt} runnerAttempt={RunnerAttempt} runnerAttempts={RunnerAttempts} language={Language} errorType={ErrorType}",
                    _workerInstance, job.Id, job.SubmissionId, job.AttemptCount, attempt, attempts, language, ex.GetType().Name);

                if (attempt < attempts)
                {
                    await DelayRunnerRetryAsync(attempt, ct);
                    continue;
                }

                return RunnerResult.Error(
                    "JudgeUnavailable",
                    safeMessage,
                    CloneJson(JsonSerializer.Serialize(new { error = safeMessage }, JsonOptions)));
            }
        }

        return RunnerResult.Error("JudgeUnavailable", "Runner temporarily unavailable.");
    }

    internal const int MaxRunnerResponseBytes = 2 * 1024 * 1024;

    private async Task<string> ReadRunnerResponseWithProgressAsync(ExecutionJobDto job, HttpContent content, CancellationToken ct)
    {
        await using var source = await content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(source, Encoding.UTF8, detectEncodingFromByteOrderMarks: false,
            bufferSize: 32 * 1024, leaveOpen: true);
        var totalBytes = 0;
        string? finalResponse = null;
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            totalBytes += Encoding.UTF8.GetByteCount(line) + 1;
            if (totalBytes > MaxRunnerResponseBytes)
                throw new InvalidDataException("Runner response exceeds configured size limit.");
            if (string.IsNullOrWhiteSpace(line)) continue;

            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) continue;
            var kind = root.TryGetProperty("kind", out var kindValue) ? kindValue.GetString() : null;
            if (string.Equals(kind, "stage", StringComparison.Ordinal)
                && root.TryGetProperty("stage", out var stageValue)
                && stageValue.GetString() is "compiling" or "testing")
            {
                await PublishLiveProgressAsync(job, stageValue.GetString()!, ct);
                continue;
            }
            if (string.Equals(kind, "test", StringComparison.Ordinal)
                && root.TryGetProperty("testIndex", out var indexValue)
                && indexValue.TryGetInt32(out var testIndex)
                && testIndex is >= 1 and <= 512
                && root.TryGetProperty("passed", out var passedValue)
                && (passedValue.ValueKind is JsonValueKind.True or JsonValueKind.False))
            {
                await PublishLiveProgressAsync(job, "tests", ct, testIndex: testIndex,
                    passed: passedValue.GetBoolean());
                continue;
            }
            if (root.TryGetProperty("results", out _) || root.TryGetProperty("cases", out _))
                finalResponse = line;
        }
        return finalResponse ?? "{}";
    }

    internal static async Task<string> ReadBoundedRunnerResponseAsync(HttpContent content, CancellationToken ct)
    {
        if (content.Headers.ContentLength is > MaxRunnerResponseBytes)
            throw new InvalidDataException("Runner response exceeds configured size limit.");

        await using var source = await content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[32 * 1024];
        int read;
        while ((read = await source.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > MaxRunnerResponseBytes)
                throw new InvalidDataException("Runner response exceeds configured size limit.");
            buffer.Write(chunk, 0, read);
        }
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    internal static string RunnerCaseStatusSummary(JsonElement? results)
    {
        if (!results.HasValue || results.Value.ValueKind != JsonValueKind.Array) return "none";
        var cases = new List<string>();
        var index = 0;
        foreach (var test in results.Value.EnumerateArray())
        {
            if (index >= 16) { cases.Add("more"); break; }
            var status = test.ValueKind == JsonValueKind.Object
                && test.TryGetProperty("status", out var value)
                ? value.ToString() : "unknown";
            if (status.Length > 30) status = status[..30];
            cases.Add($"{index}:{status}");
            index++;
        }
        return string.Join(",", cases);
    }

    internal static bool IsTransientRunnerStatus(System.Net.HttpStatusCode statusCode)
    {
        var code = (int)statusCode;
        return code == 408 || code == 429 || code >= 500;
    }

    private static Task DelayRunnerRetryAsync(int attempt, CancellationToken ct)
        => Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), ct);

    private async Task CompleteJobAsync(ExecutionJobDto job, CompleteExecutionJobRequest requestBody, CancellationToken ct)
    {
        var jobId = job.Id;
        var attempts = System.Math.Clamp(configuration.GetValue("Judge:CompletionAttempts", 5), 1, 10);
        Exception? lastException = null;
        int? lastStatus = null;

        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            var client = httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(5);
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{ServiceUrl("ExecutionApi", "http://execution-api:8080")}/api/internal/execution/jobs/{jobId}/complete")
            {
                Content = JsonContent.Create(requestBody, options: JsonOptions)
            };
            AddInternalKey(request);
            AddWorkerHeaders(request, job);

            try
            {
                var sentAt = Stopwatch.GetTimestamp();
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                if (response.IsSuccessStatusCode)
                {
                    logger.LogInformation("[TFQUEUE] COMPLETE_ACK worker={Worker} job={JobId} submission={SubmissionId} attempt={Attempt} httpStatus={HttpStatus} sendAttempt={SendAttempt} durationMs={DurationMs:F1}",
                        _workerInstance, jobId, job.SubmissionId, job.AttemptCount, (int)response.StatusCode, attempt,
                        Stopwatch.GetElapsedTime(sentAt).TotalMilliseconds);
                    return;
                }
                if (response.StatusCode is System.Net.HttpStatusCode.Conflict or System.Net.HttpStatusCode.NotFound)
                {
                    logger.LogWarning("[TFQUEUE] COMPLETE_REJECTED_BY_API worker={Worker} job={JobId} submission={SubmissionId} attempt={Attempt} httpStatus={HttpStatus} sendAttempt={SendAttempt} durationMs={DurationMs:F1}",
                        _workerInstance, jobId, job.SubmissionId, job.AttemptCount, (int)response.StatusCode, attempt,
                        Stopwatch.GetElapsedTime(sentAt).TotalMilliseconds);
                    throw new ExecutionClaimLostException();
                }
                lastStatus = (int)response.StatusCode;

                logger.LogWarning(
                    "Completing execution job {JobId} failed on attempt {Attempt}/{Attempts} with status {StatusCode}",
                    jobId, attempt, attempts, response.StatusCode);
            }
            catch (ExecutionClaimLostException) { throw; }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                lastException = ex;
                logger.LogWarning("Completing execution job {JobId} failed on attempt {Attempt}/{Attempts}.", jobId, attempt, attempts);
            }

            if (attempt < attempts) await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), ct);
        }

        throw new InvalidOperationException(
            $"Failed to complete execution job {jobId} after {attempts} attempts. Last HTTP status: {lastStatus}",
            lastException);
    }

    private async Task PublishLiveProgressAsync(ExecutionJobDto job, string kind, CancellationToken ct,
        bool[]? tests = null, string? status = null, int? score = null, bool? passedAllTests = null,
        int? testIndex = null, bool? passed = null)
    {
        var client = httpClientFactory.CreateClient();
        client.Timeout = kind == "tests" ? TimeSpan.FromMilliseconds(250) : TimeSpan.FromSeconds(2);
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"{ServiceUrl("SolutionsApi", "http://solutions-api:8080")}/api/internal/solutions/submissions/{job.SubmissionId:D}/live-progress")
        {
            Content = JsonContent.Create(new LiveProgressRequest(kind, ShortNodeCode(), tests, status, score,
                passedAllTests, testIndex, passed), options: JsonOptions)
        };
        AddInternalKey(request);
        AddWorkerHeaders(request, job);
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
                logger.LogWarning("[TFQUEUE] LIVE_PROGRESS_FAILED worker={Worker} job={JobId} submission={SubmissionId} kind={Kind} httpStatus={HttpStatus}",
                    _workerInstance, job.Id, job.SubmissionId, kind, (int)response.StatusCode);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("[TFQUEUE] LIVE_PROGRESS_TIMEOUT worker={Worker} job={JobId} submission={SubmissionId} kind={Kind}",
                _workerInstance, job.Id, job.SubmissionId, kind);
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning("[TFQUEUE] LIVE_PROGRESS_UNAVAILABLE worker={Worker} job={JobId} submission={SubmissionId} kind={Kind} errorType={ErrorType}",
                _workerInstance, job.Id, job.SubmissionId, kind, ex.GetType().Name);
        }
    }

    private static bool[] GetLiveTestStatuses(JsonElement? results)
    {
        if (!results.HasValue || results.Value.ValueKind != JsonValueKind.Array) return [];
        return results.Value.EnumerateArray().Take(512).Select(IsPassedResult).ToArray();
    }

    internal static string ShortNodeCode()
    {
        var node = Environment.GetEnvironmentVariable("TASKFORGE_NODE_LABEL")
            ?? Environment.GetEnvironmentVariable("TASKFORGE_NODE_NAME");
        return ShortNodeCode(node, Environment.MachineName);
    }

    internal static string ShortNodeCode(string? node, string podName)
    {
        if (string.IsNullOrWhiteSpace(node))
        {
            var pod = podName.Trim().ToLowerInvariant();
            node = new[] { "taskforge-176", "taskforge-91", "taskforge-244", "fedora" }
                .FirstOrDefault(name => pod.StartsWith($"execution-worker--{name}-", StringComparison.Ordinal));
        }
        return node?.Trim().ToLowerInvariant() switch
        {
            "taskforge-176" => "TF",
            "taskforge-91" => "TN",
            "taskforge-244" => "ET",
            "fedora" => "FD",
            null or "" => "XX",
            _ => new string(node.Where(char.IsAsciiLetter).Take(2).Select(char.ToUpperInvariant).ToArray()) is { Length: 2 } code ? code : "XX"
        };
    }

    private sealed record LiveProgressRequest(string Kind, string NodeCode, bool[]? Tests,
        string? Status, int? Score, bool? PassedAllTests, int? TestIndex, bool? Passed);

    private string ServiceUrl(string name, string fallback)
        => (configuration[$"Services:{name}"] ?? configuration[$"ServiceUrls:{name}"] ?? fallback).TrimEnd('/');

    private string? RunnerUrl(string language) => language switch
    {
        "csharp" => configuration["Runners:CSharp"] ?? "http://csharp-runner:8080",
        "cpp" => configuration["Runners:Cpp"] ?? "http://cpp-runner:8080",
        "python" => configuration["Runners:Python"] ?? "http://python-runner:8080",
        "java" => configuration["Runners:Java"] ?? "http://java-runner:8080",
        "javascript" => configuration["Runners:Javascript"] ?? "http://javascript-runner:8080",
        "pascal" => configuration["Runners:Pascal"] ?? "http://pascal-runner:8080",
        "pascalabc" => configuration["Runners:Pascal"] ?? "http://pascal-runner:8080",
        _ => null
    };

    private void AddInternalKey(HttpRequestMessage request)
    {
        var key = configuration["InternalApi:Key"] ?? configuration["TaskForge:InternalKey"] ?? Environment.GetEnvironmentVariable("TASKFORGE_INTERNAL_KEY");
        if (!string.IsNullOrWhiteSpace(key)) request.Headers.TryAddWithoutValidation("X-Internal-Key", key);
    }

    private static string NormalizeLanguage(string? lang) => (lang ?? "csharp").Trim().ToLowerInvariant() switch
    {
        "c#" or "cs" or "csharp" => "csharp",
        "c++" or "cpp" or "g++" or "gcc" or "cxx" => "cpp",
        "py" or "python" or "python3" => "python",
        "js" or "javascript" or "node" or "nodejs" or "node.js" => "javascript",
        "java" => "java",
        "pas" or "pascal" => "pascal",
        "pascalabc" or "pascalabcnet" or "pascalabc.net" or "pabc" => "pascalabc",
        var x => x
    };
}
