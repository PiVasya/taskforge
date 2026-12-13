using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TaskForge.Testing;
using Xunit;

namespace TaskForge.Identity.Api.Tests;

public sealed class LatencyDiagnosticsTests
{
    [Fact]
    public async Task ParallelRequestsRemainSeparateAndFailuresDoNotLeakValues()
    {
        var logger = new RecordingLogger();
        const string privateValue = "PRIVATE-TEST-DO-NOT-LOG";
        var traces = new[] { Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N") };
        await Task.WhenAll(traces.Select(async trace =>
        {
            using var request = TaskForgeLatency.Begin(logger, "identity-api", trace);
            Assert.Equal(42, await TaskForgeLatency.MeasureAsync("redis", "auth.session", async () =>
            {
                await Task.Yield();
                return 42;
            }));
            await Assert.ThrowsAsync<InvalidOperationException>(() => TaskForgeLatency.MeasureAsync("cache", "get",
                () => Task.FromException<int>(new InvalidOperationException(privateValue))));
            request.Complete("GET", "/api/test", 200);
        }));
        foreach (var trace in traces)
        {
            var lines = logger.Messages.Where(x => x.Contains($"trace={trace}")).ToArray();
            Assert.Equal(3, lines.Length);
            Assert.Contains(lines, x => x.Contains("kind=redis") && x.Contains("outcome=ok"));
            Assert.Contains(lines, x => x.Contains("kind=cache") && x.Contains("outcome=error"));
            Assert.Contains(lines, x => x.Contains("TFPERF SUMMARY") && x.Contains("redisCount=1") && x.Contains("cacheCount=1"));
        }
        Assert.DoesNotContain(logger.Messages, x => x.Contains(privateValue));
    }

    [Fact]
    public void ChildTraceRequiresKnownInternalResponseAndGeneratedIdShape()
    {
        var trace = Guid.NewGuid().ToString("N");
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://education-api:8080/api/internal/test?secret=hidden");
        using var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK) { RequestMessage = request };
        response.Headers.TryAddWithoutValidation("X-TaskForge-Trace-Id", trace);
        Assert.Equal("education-api", TaskForgeLatency.Peer(request.RequestUri));
        Assert.Equal(trace, TaskForgeLatency.ChildTrace("education-api", response));
        Assert.Equal("-", TaskForgeLatency.ChildTrace("identity-api", response));
        request.RequestUri = new Uri("https://example.invalid:8080/");
        Assert.Equal("other", TaskForgeLatency.Peer(request.RequestUri));
        Assert.Equal("-", TaskForgeLatency.ChildTrace("education-api", response));
        request.RequestUri = new Uri("http://education-api:8080/");
        response.Headers.Remove("X-TaskForge-Trace-Id");
        response.Headers.TryAddWithoutValidation("X-TaskForge-Trace-Id", "PRIVATE-TEST-DO-NOT-LOG");
        Assert.Equal("-", TaskForgeLatency.ChildTrace("education-api", response));
    }

    [PostgresFact]
    [Trait("Category", "Postgres")]
    public async Task RealRelationalQueryProducesConnectionCommandAndReaderTimingsWithoutSqlOrParameter()
    {
        var logger = new RecordingLogger();
        const string privateValue = "PRIVATE-TEST-PARAMETER";
        const string sql = "SELECT CAST({0} AS text) AS \"Value\"";
        TaskForgeLatency.Start();
        await using var db = new DbContext(new DbContextOptionsBuilder().UseNpgsql(PostgresFactAttribute.ConnectionString()).Options);
        using var request = TaskForgeLatency.Begin(logger, "identity-api", Guid.NewGuid().ToString("N"));
        var result = await db.Database.SqlQueryRaw<string>(sql, privateValue).ToListAsync();
        Assert.Equal(privateValue, Assert.Single(result));
        request.Complete("GET", "/api/test", 200);
        Assert.Contains(logger.Messages, x => x.Contains("kind=db.open"));
        Assert.Contains(logger.Messages, x => x.Contains("kind=sql.execute"));
        Assert.Contains(logger.Messages, x => x.Contains("kind=sql.reader"));
        Assert.Contains(logger.Messages, x => x.Contains("TFPERF SUMMARY") && x.Contains("sqlCount=1"));
        Assert.DoesNotContain(logger.Messages, x => x.Contains("SELECT CAST") || x.Contains(privateValue));
    }

    private sealed class RecordingLogger : ILogger
    {
        internal ConcurrentQueue<string> Messages { get; } = new();
        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Enqueue(formatter(state, exception));
    }
}
