using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;

internal static class TaskForgeDebugDiagnostics
{

    internal static bool Enabled => IsTruthy(Environment.GetEnvironmentVariable("TASKFORGE_DEBUG_LOGS"));

    public static IServiceCollection AddTaskForgeDebugDiagnostics(this IServiceCollection services, string serviceName)
    {
        services.AddLogging(logging =>
        {
            logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.None);
            logging.AddFilter("Microsoft.AspNetCore.HttpLogging", LogLevel.None);
            logging.AddFilter("Microsoft.AspNetCore.Diagnostics", LogLevel.None);
            logging.AddFilter("Microsoft.AspNetCore.Server.Kestrel", LogLevel.None);
            logging.AddFilter("Microsoft.EntityFrameworkCore.Database.Command", LogLevel.None);
            logging.AddFilter("Microsoft.EntityFrameworkCore.Update", LogLevel.None);
            logging.AddFilter("Microsoft.EntityFrameworkCore.Query", LogLevel.None);
            logging.AddFilter("System.Net.Http.HttpClient", LogLevel.None);
        });
        services.TryAddSingleton(new TaskForgeDebugServiceName(serviceName));
        services.TryAddTransient<TaskForgeDebugHttpHandler>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHttpMessageHandlerBuilderFilter, TaskForgeDebugHttpMessageHandlerBuilderFilter>());
        TaskForgeDebugTrace.ServiceBoot(serviceName);
        return services;
    }

    public static IApplicationBuilder UseTaskForgeDebugRequestLogging(this IApplicationBuilder app, string serviceName)
    {
        if (!Enabled) return app;
        TaskForgeLatency.Start();
        return app.Use(async (context, next) =>
        {
            // Never trust a client-supplied trace ID, path, query, header or body.
            var traceId = NewTraceId(serviceName);
            context.Response.Headers["X-TaskForge-Trace-Id"] = traceId;
            context.Items["TaskForgeTraceId"] = traceId;
            using var traceScope = TaskForgeDebugTrace.PushTraceId(traceId);
            var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("TaskForge.Debug.Inbound");
            var started = Stopwatch.GetTimestamp();
            using var latency = TaskForgeLatency.Begin(logger, serviceName, traceId);
            var method = SafeMethod(context.Request.Method);
            var route = (context.GetEndpoint() as Microsoft.AspNetCore.Routing.RouteEndpoint)?.RoutePattern.RawText ?? "unmatched";
            logger.LogInformation("TFDBG IN START trace={TraceId} service={Service} method={Method} route={Route} contentLength={ContentLength}",
                traceId, serviceName, method, route, context.Request.ContentLength);
            try
            {
                await next();
            }
            catch (Exception ex)
            {
                logger.LogError("TFDBG IN EXCEPTION trace={TraceId} service={Service} method={Method} route={Route} exceptionType={ExceptionType}",
                    traceId, serviceName, method, route, ex.GetType().Name);
                throw;
            }
            finally
            {
                logger.LogInformation("TFDBG IN END trace={TraceId} service={Service} method={Method} route={Route} status={Status} durationMs={DurationMs:F2} responseLength={ResponseLength}",
                    traceId, serviceName, method, route, context.Response.StatusCode,
                    Stopwatch.GetElapsedTime(started).TotalMilliseconds, context.Response.ContentLength);
                latency.Complete(method, route, context.Response.StatusCode);
            }
        });
    }

    internal static string SafeMethod(string method) => method switch
    {
        "GET" or "HEAD" or "POST" or "PUT" or "PATCH" or "DELETE" or "OPTIONS" => method,
        _ => "OTHER"
    };

    internal static bool IsTruthy(string? value)
    {
        var v = (value ?? string.Empty).Trim().ToLowerInvariant();
        return v is "1" or "true" or "yes" or "on" or "debug";
    }

    internal static string NewTraceId(string serviceName)
    {
        // An independent, full-entropy server ID; never reuse an incoming header.
        return Guid.NewGuid().ToString("N");
    }


}

internal sealed record TaskForgeDebugServiceName(string Value);

internal sealed class TaskForgeDebugHttpMessageHandlerBuilderFilter : IHttpMessageHandlerBuilderFilter
{
    private readonly IServiceProvider _services;

    public TaskForgeDebugHttpMessageHandlerBuilderFilter(IServiceProvider services) => _services = services;

    public Action<HttpMessageHandlerBuilder> Configure(Action<HttpMessageHandlerBuilder> next)
    {
        return builder =>
        {
            next(builder);
            if (TaskForgeDebugDiagnostics.Enabled)
            {
                builder.AdditionalHandlers.Add(_services.GetRequiredService<TaskForgeDebugHttpHandler>());
            }
        };
    }
}

internal sealed class TaskForgeDebugHttpHandler : DelegatingHandler
{
    private readonly ILogger<TaskForgeDebugHttpHandler> _logger;
    private readonly TaskForgeDebugServiceName _serviceName;

    public TaskForgeDebugHttpHandler(ILogger<TaskForgeDebugHttpHandler> logger, TaskForgeDebugServiceName serviceName)
    {
        _logger = logger;
        _serviceName = serviceName;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var traceId = TaskForgeDebugTrace.CurrentTraceId ?? TaskForgeDebugDiagnostics.NewTraceId(_serviceName.Value);
        request.Headers.Remove("X-TaskForge-Trace-Id");
        request.Headers.TryAddWithoutValidation("X-TaskForge-Trace-Id", traceId);
        request.Headers.Remove("X-TaskForge-Caller-Service");
        request.Headers.TryAddWithoutValidation("X-TaskForge-Caller-Service", _serviceName.Value);
        var method = TaskForgeDebugDiagnostics.SafeMethod(request.Method.Method);
        var peer = TaskForgeLatency.Peer(request.RequestUri);
        _logger.LogInformation("TFDBG OUT START trace={TraceId} caller={Caller} method={Method} contentLength={ContentLength}",
            traceId, _serviceName.Value, method, request.Content?.Headers.ContentLength);
        var started = Stopwatch.GetTimestamp();
        try
        {
            var response = await base.SendAsync(request, cancellationToken);
            TaskForgeLatency.Record("http.headers", method, started, "ok", peer: peer,
                child: TaskForgeLatency.ChildTrace(peer, response));
            _logger.LogInformation("TFDBG OUT END trace={TraceId} caller={Caller} method={Method} status={Status} durationMs={DurationMs:F2} responseLength={ResponseLength}",
                traceId, _serviceName.Value, method, (int)response.StatusCode,
                Stopwatch.GetElapsedTime(started).TotalMilliseconds, response.Content.Headers.ContentLength);
            return response;
        }
        catch (Exception ex)
        {
            TaskForgeLatency.Record("http.headers", method, started,
                ex is OperationCanceledException ? "canceled" : "error", peer: peer);
            _logger.LogError("TFDBG OUT EXCEPTION trace={TraceId} caller={Caller} method={Method} exceptionType={ExceptionType}",
                traceId, _serviceName.Value, method, ex.GetType().Name);
            throw;
        }
    }
}

internal static class TaskForgeDebugTrace
{
    private static readonly AsyncLocal<string?> TraceIdContext = new();

    internal static bool Enabled => TaskForgeDebugDiagnostics.Enabled;
    internal static string? CurrentTraceId => TraceIdContext.Value;

    internal static IDisposable PushTraceId(string? traceId)
    {
        var previous = TraceIdContext.Value;
        TraceIdContext.Value = string.IsNullOrWhiteSpace(traceId) ? null : traceId.Trim();
        return new TraceScope(previous);
    }

    // Domain traces use a code-defined event and counts/booleans only. Do not
    // serialize arbitrary objects, identifiers, private answers or hashes of them.
    public static void Map(string action, params (string Key, object? Value)[] fields)
    {
        if (!Enabled) return;
        // Even scalar values may be private grades, answers or account state.
        // Only code-defined event names and server-generated correlation IDs are logged.
        const string details = "";
        Console.WriteLine($"[TFDBG MAP {action}] trace={CurrentTraceId ?? "none"} {details} utc={DateTimeOffset.UtcNow:O}");
    }

    public static string MapList<T>(IEnumerable<T>? values, int take = 120)
        => (values?.Take(take).Count() ?? 0).ToString();

    public static string Fingerprint(string? value) => "omitted";

    private sealed class TraceScope : IDisposable
    {
        private readonly string? _previous;
        private bool _disposed;

        public TraceScope(string? previous) => _previous = previous;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            TraceIdContext.Value = _previous;
        }
    }

    public static void ServiceBoot(string serviceName)
    {
        if (!Enabled) return;
        Console.WriteLine($"[TFDBG BOOT] service={serviceName} logs=on utc={DateTimeOffset.UtcNow:O}");
    }

    public static void UserSummaryRequest(string serviceName, string target, IEnumerable<Guid> ids)
    {
        if (Enabled) Console.WriteLine($"[TFDBG USERS ASK] service={serviceName} target={target} count={ids.Count()}");
    }

    public static void UserSummaryResponse<T>(string serviceName, string target, IReadOnlyCollection<Guid> requestedIds, IReadOnlyDictionary<Guid, T> users)
    {
        if (Enabled) Console.WriteLine($"[TFDBG USERS GOT] service={serviceName} target={target} requested={requestedIds.Count} found={users.Count}");
    }

    public static void UserSummaryServed<T>(string serviceName, IReadOnlyCollection<Guid> requestedIds, IReadOnlyCollection<T> users)
    {
        if (Enabled) Console.WriteLine($"[TFDBG USERS SERVE] service={serviceName} requested={requestedIds.Count} returned={users.Count}");
    }
}
