using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;

internal static class TaskForgeDebugDiagnostics
{
    internal const int MaxLoggedBodyChars = 4000;
    internal static bool Enabled => IsTruthy(Environment.GetEnvironmentVariable("TASKFORGE_DEBUG_LOGS"));

    public static IServiceCollection AddTaskForgeDebugDiagnostics(this IServiceCollection services, string serviceName)
    {
        services.TryAddSingleton(new TaskForgeDebugServiceName(serviceName));
        services.TryAddTransient<TaskForgeDebugHttpHandler>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHttpMessageHandlerBuilderFilter, TaskForgeDebugHttpMessageHandlerBuilderFilter>());
        TaskForgeDebugTrace.ServiceBoot(serviceName);
        return services;
    }

    internal static bool IsTruthy(string? value)
    {
        var v = (value ?? string.Empty).Trim().ToLowerInvariant();
        return v is "1" or "true" or "yes" or "on" or "debug";
    }

    internal static string NewTraceId(string serviceName)
    {
        var raw = $"{serviceName}-{DateTimeOffset.UtcNow:HHmmssfff}-{Guid.NewGuid():N}";
        return raw[..System.Math.Min(48, raw.Length)];
    }

    internal static string Short(string? value)
    {
        var s = (value ?? string.Empty).Trim();
        if (s.Length <= 12) return string.IsNullOrWhiteSpace(s) ? "none" : s;
        return s[..8] + "..." + s[^4..];
    }

    internal static string Redact(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var s = value.Replace("\r", " ").Replace("\n", " ");
        s = Regex.Replace(s, "(?i)(\\\"?(password|token|accessToken|refreshToken|authorization|secret|internalKey|apiKey|x-internal-key)\\\"?\\s*[:=]\\s*)\\\"?[^\\\",} ]+\\\"?", "$1\"[redacted]\"");
        if (s.Length > MaxLoggedBodyChars) s = s[..MaxLoggedBodyChars] + $"...<trimmed {s.Length - MaxLoggedBodyChars} chars>";
        return s;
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
            if (TaskForgeDebugDiagnostics.Enabled) builder.AdditionalHandlers.Add(_services.GetRequiredService<TaskForgeDebugHttpHandler>());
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
        var traceId = TaskForgeDebugDiagnostics.NewTraceId(_serviceName.Value);
        request.Headers.TryAddWithoutValidation("X-TaskForge-Trace-Id", traceId);
        request.Headers.TryAddWithoutValidation("X-TaskForge-Caller-Service", _serviceName.Value);
        var uri = request.RequestUri;
        var target = uri?.IsAbsoluteUri == true ? uri.Host : "unknown";
        var path = uri?.IsAbsoluteUri == true ? uri.AbsolutePath : "relative";
        _logger.LogInformation("TFDBG OUT START trace={TraceId} caller={Caller} target={Target} method={Method} path={Path} contentLength={ContentLength}",
            traceId, _serviceName.Value, target, request.Method.Method, path, request.Content?.Headers.ContentLength);
        var started = Stopwatch.GetTimestamp();
        try
        {
            var response = await base.SendAsync(request, cancellationToken);
            _logger.LogInformation("TFDBG OUT END trace={TraceId} caller={Caller} target={Target} method={Method} path={Path} status={Status} durationMs={DurationMs:F2} responseLength={ResponseLength}",
                traceId, _serviceName.Value, target, request.Method.Method, path, (int)response.StatusCode,
                Stopwatch.GetElapsedTime(started).TotalMilliseconds, response.Content.Headers.ContentLength);
            return response;
        }
        catch (Exception ex)
        {
            _logger.LogError("TFDBG OUT EXCEPTION trace={TraceId} caller={Caller} method={Method} path={Path} durationMs={DurationMs:F2} exceptionType={ExceptionType}",
                traceId, _serviceName.Value, request.Method.Method, path, Stopwatch.GetElapsedTime(started).TotalMilliseconds, ex.GetType().Name);
            throw;
        }
    }
}

internal static class TaskForgeDebugTrace
{
    internal static bool Enabled => TaskForgeDebugDiagnostics.Enabled;
    public static void ServiceBoot(string serviceName)
    {
        if (Enabled) Console.WriteLine($"[TFDBG BOOT] service={serviceName} logs=on utc={DateTimeOffset.UtcNow:O}");
    }
}
