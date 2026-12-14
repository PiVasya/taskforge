using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace TaskForge.Execution.Worker.Tests;

public sealed class CodeCompletionHotPathTests
{
    private sealed class PipelineHandler(bool analyzerAvailable = true) : HttpMessageHandler, IHttpClientFactory
    {
        internal List<string> Calls { get; } = [];
        internal JsonElement Completion { get; private set; }
        internal JsonElement RunnerRequest { get; private set; }
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Calls.Add(path);
            var body = request.Content is null ? "{}" : await request.Content.ReadAsStringAsync(ct);
            if (path == "/analyze")
                return new(analyzerAvailable ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable)
                { Content = new StringContent("{\"ok\":true,\"attestation\":{\"signature\":\"test-attestation\"}}") };
            if (path == "/run-tests")
            {
                RunnerRequest = JsonSerializer.Deserialize<JsonElement>(body);
                return new(HttpStatusCode.OK)
                { Content = new StringContent("{\"results\":[{\"passed\":true,\"exitCode\":0},{\"passed\":true,\"exitCode\":0}]}") };
            }
            if (path.EndsWith("/complete", StringComparison.Ordinal))
            {
                Completion = JsonSerializer.Deserialize<JsonElement>(body);
                return new(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true}") };
            }
            throw new InvalidOperationException("Unexpected pipeline request: " + path);
        }
    }

    private static Worker.ExecutionJobDto Job()
    {
        var job = new Worker.ExecutionJobDto(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            "python", "print(2)", null, "[{\"input\":\"\",\"output\":\"2\"},{\"input\":\"\",\"output\":\"2\"}]", null, null,
            1000, 64, 1, "running", Guid.NewGuid(), 45);
        Assert.True(job.Budget.Confirm(job.Budget.Timestamp, job.LeaseSeconds));
        return job;
    }

    [Fact]
    public async Task ShortJobKeepsAttestationAndBatchesTestsWithoutAnExtraCompletionHeartbeat()
    {
        using var handler = new PipelineHandler();
        using var worker = new Worker(NullLogger<Worker>.Instance, handler, new ConfigurationBuilder().Build());
        var job = Job();
        await worker.ProcessJobAsync(job, CancellationToken.None);
        Assert.Equal(["/analyze", "/run-tests", $"/api/internal/execution/jobs/{job.Id}/complete"], handler.Calls);
        Assert.Equal("print(2)", handler.RunnerRequest.GetProperty("code").GetString());
        Assert.Equal(2, handler.RunnerRequest.GetProperty("tests").GetArrayLength());
        Assert.Equal("test-attestation", handler.RunnerRequest.GetProperty("attestation").GetProperty("signature").GetString());
        Assert.Equal("Accepted", handler.Completion.GetProperty("status").GetString());
        Assert.Equal(job.LeaseToken, handler.Completion.GetProperty("leaseToken").GetGuid());
        Assert.Equal(job.AttemptCount, handler.Completion.GetProperty("attemptCount").GetInt32());
    }

    [Fact]
    public async Task AnalyzerFailureStillBlocksEveryRunnerAndCompletesAsInfrastructureFailure()
    {
        using var handler = new PipelineHandler(analyzerAvailable: false);
        using var worker = new Worker(NullLogger<Worker>.Instance, handler, new ConfigurationBuilder().Build());
        var job = Job();
        await worker.ProcessJobAsync(job, CancellationToken.None);
        Assert.Equal(["/analyze", $"/api/internal/execution/jobs/{job.Id}/complete"], handler.Calls);
        Assert.Equal("JudgeUnavailable", handler.Completion.GetProperty("status").GetString());
        Assert.False(handler.Completion.GetProperty("passed").GetBoolean());
    }
}
