using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace TaskForge.Execution.Worker.Tests;

public sealed class CodeCompletionHotPathTests
{
    [Theory]
    [InlineData(null, "execution-worker--fedora-78c85865d5-8nxtk", "FD")]
    [InlineData(null, "execution-worker--taskforge-91-67c58c44bf-48lhd", "TN")]
    [InlineData(null, "execution-worker--unknown-abc", "XX")]
    [InlineData("taskforge-176", "arbitrary", "TF")]
    public void NodeCodeUsesTheNodeNameOrTheManagedWorkerPodName(string? node, string pod, string expected)
        => Assert.Equal(expected, Worker.ShortNodeCode(node, pod));

    private sealed class PipelineHandler(bool analyzerAvailable = true) : HttpMessageHandler, IHttpClientFactory
    {
        internal ConcurrentQueue<string> Calls { get; } = new();
        internal ConcurrentQueue<JsonElement> LiveProgress { get; } = new();
        internal JsonElement Completion { get; private set; }
        internal JsonElement RunnerRequest { get; private set; }
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Calls.Enqueue(path);
            var body = request.Content is null ? "{}" : await request.Content.ReadAsStringAsync(ct);
            if (path == "/analyze")
                return new(analyzerAvailable ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable)
                { Content = new StringContent("{\"ok\":true,\"attestation\":{\"signature\":\"test-attestation\"}}") };
            if (path == "/run-tests")
            {
                RunnerRequest = JsonSerializer.Deserialize<JsonElement>(body);
                return new(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"kind\":\"stage\",\"stage\":\"compiling\"}\n" +
                        "{\"kind\":\"stage\",\"stage\":\"testing\"}\n" +
                        "{\"kind\":\"test\",\"testIndex\":1,\"passed\":true}\n" +
                        "{\"kind\":\"test\",\"testIndex\":2,\"passed\":true}\n" +
                        "{\"results\":[{\"passed\":true,\"exitCode\":0},{\"passed\":true,\"exitCode\":0}]}\n",
                        System.Text.Encoding.UTF8, "application/x-ndjson")
                };
            }
            if (path.EndsWith("/live-progress", StringComparison.Ordinal))
            {
                LiveProgress.Enqueue(JsonSerializer.Deserialize<JsonElement>(body));
                return new(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true}") };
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
    public async Task ShortJobStreamsEachTestAfterTheRunnerCompletesIt()
    {
        using var handler = new PipelineHandler();
        using var worker = new Worker(NullLogger<Worker>.Instance, handler, new ConfigurationBuilder().Build());
        var job = Job();
        await worker.ProcessJobAsync(job, CancellationToken.None);
        var liveProgressPath = $"/api/internal/solutions/submissions/{job.SubmissionId:D}/live-progress";
        var completionPath = $"/api/internal/execution/jobs/{job.Id}/complete";
        Assert.Equal(new[] { liveProgressPath, "/analyze", "/run-tests" }, handler.Calls.Take(3).ToArray());
        Assert.Equal(6, handler.Calls.Count(path => path == liveProgressPath));
        Assert.Contains(completionPath, handler.Calls);
        Assert.Equal(9, handler.Calls.Count);
        Assert.Equal(new[] { "analyzing", "compiling", "testing", "tests", "tests", "finished" },
            handler.LiveProgress.Select(x => x.GetProperty("kind").GetString()).ToArray());
        Assert.Equal(new[] { 1, 2 }, handler.LiveProgress
            .Where(x => x.GetProperty("kind").GetString() == "tests")
            .Select(x => x.GetProperty("testIndex").GetInt32()).ToArray());
        Assert.All(handler.LiveProgress.Where(x => x.GetProperty("kind").GetString() == "tests"),
            x => Assert.True(x.GetProperty("passed").GetBoolean()));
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
        var liveProgressPath = $"/api/internal/solutions/submissions/{job.SubmissionId:D}/live-progress";
        var completionPath = $"/api/internal/execution/jobs/{job.Id}/complete";
        Assert.Equal(new[] { liveProgressPath, "/analyze" }, handler.Calls.Take(2).ToArray());
        Assert.Equal(2, handler.Calls.Count(path => path == liveProgressPath));
        Assert.Contains(completionPath, handler.Calls);
        Assert.DoesNotContain("/run-tests", handler.Calls);
        Assert.Equal(4, handler.Calls.Count);
        Assert.Equal("JudgeUnavailable", handler.Completion.GetProperty("status").GetString());
        Assert.False(handler.Completion.GetProperty("passed").GetBoolean());
    }
}
