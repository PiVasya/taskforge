using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace TaskForge.Identity.Api.Tests;

public sealed class DebugResponseSafetyTests
{
    [Fact]
    public async Task HealthJsonResponse_DoesNotCrashOrCorruptTheHealthcheck()
    {
        await RunPipelineAsync("/health/ready", async response =>
        {
            await response.WriteAsJsonAsync(new { status = "ready", service = "identity-api" });
        }, async body =>
        {
            using var doc = JsonDocument.Parse(body.ToArray());
            Assert.Equal("ready", doc.RootElement.GetProperty("status").GetString());
            await Task.CompletedTask;
        });
    }

    [Fact]
    public async Task NormalJsonResponse_IsDeliveredWithoutDiagnosticBodyCapture()
    {
        await RunPipelineAsync("/api/diagnostic-probe", async response =>
        {
            await response.WriteAsJsonAsync(new { status = "ready", service = "identity-api" });
        }, async body =>
        {
            using var doc = JsonDocument.Parse(body.ToArray());
            Assert.Equal("ready", doc.RootElement.GetProperty("status").GetString());
            await Task.CompletedTask;
        });
    }

    [Fact]
    public async Task MixedWriteOverloadsAndOverflow_AreDeliveredOnceAndInOrder()
    {
        var original = Encoding.UTF8.GetBytes(new string('x', 128 * 1024));
        await RunPipelineAsync("/api/bounded-response", async response =>
        {
            response.Body.Write(original, 0, 20);
            response.Body.Write(original.AsSpan(20, 20));
            await response.Body.WriteAsync(original.AsMemory(40, 64 * 1024));
            await response.Body.WriteAsync(original.AsMemory(40 + 64 * 1024));
            await response.Body.FlushAsync();
            response.Body.WriteByte((byte)'!');
        }, async body =>
        {
            var bytes = body.ToArray();
            Assert.Equal(original.Length + 1, bytes.Length);
            Assert.True(bytes.AsSpan(0, original.Length).SequenceEqual(original));
            Assert.Equal((byte)'!', bytes[^1]);
            await Task.CompletedTask;
        });
    }

    [Fact]
    public async Task PrivateRequestAndResponseValuesNeverReachDiagnosticLogger()
    {
        const string sentinel = "PRIVATE-DO-NOT-LOG-54ad777c";
        var previous = Environment.GetEnvironmentVariable("TASKFORGE_DEBUG_LOGS");
        Environment.SetEnvironmentVariable("TASKFORGE_DEBUG_LOGS", "1");
        try
        {
            using var provider = new RecordingProvider();
            using var services = new ServiceCollection().AddLogging(x => x.AddProvider(provider)).BuildServiceProvider();
            var app = new ApplicationBuilder(services);
            global::TaskForgeDebugDiagnostics.UseTaskForgeDebugRequestLogging(app, "identity-api");
            app.Run(async context =>
            {
                using var reader = new StreamReader(context.Request.Body);
                Assert.Equal(sentinel, await reader.ReadToEndAsync());
                await context.Response.WriteAsync(sentinel);
            });
            var context = new DefaultHttpContext { RequestServices = services };
            context.Request.Method = "POST";
            context.Request.Path = "/" + sentinel;
            context.Request.QueryString = new QueryString("?token=" + sentinel);
            context.Request.Headers["Authorization"] = "Bearer " + sentinel;
            context.Request.Headers["X-TaskForge-Trace-Id"] = sentinel;
            using var input = new MemoryStream(Encoding.UTF8.GetBytes(sentinel));
            using var output = new MemoryStream();
            context.Request.Body = input;
            context.Response.Body = output;
            await app.Build()(context);
            Assert.Equal(sentinel, Encoding.UTF8.GetString(output.ToArray()));
            Assert.Contains(provider.Messages, x => x.Contains("TFDBG IN START"));
            Assert.Contains(provider.Messages, x => x.Contains("TFDBG IN END"));
            Assert.All(provider.Messages, x => Assert.DoesNotContain(sentinel, x));
            Assert.DoesNotContain(sentinel, context.Response.Headers["X-TaskForge-Trace-Id"].ToString());
        }
        finally { Environment.SetEnvironmentVariable("TASKFORGE_DEBUG_LOGS", previous); }
    }

    private sealed class RecordingProvider : ILoggerProvider, ILogger
    {
        public List<string> Messages { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception) + exception?.Message);
    }

    private static async Task RunPipelineAsync(
        string path,
        Func<HttpResponse, Task> handler,
        Func<MemoryStream, Task> verify)
    {
        var previous = Environment.GetEnvironmentVariable("TASKFORGE_DEBUG_LOGS");
        Environment.SetEnvironmentVariable("TASKFORGE_DEBUG_LOGS", "1");
        try
        {
            using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
            var app = new ApplicationBuilder(services);
            global::TaskForgeDebugDiagnostics.UseTaskForgeDebugRequestLogging(app, "identity-api");
            app.Run(context => handler(context.Response));

            var context = new DefaultHttpContext { RequestServices = services };
            context.Request.Path = path;
            using var responseBody = new MemoryStream();
            context.Response.Body = responseBody;
            await app.Build()(context).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
            await verify(responseBody);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TASKFORGE_DEBUG_LOGS", previous);
        }
    }
}
