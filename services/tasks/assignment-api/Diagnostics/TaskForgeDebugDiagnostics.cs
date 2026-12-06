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
    internal const int MaxLoggedBodyChars = 4000;
    internal const int MaxCapturedBodyBytes = 64 * 1024;

    internal static bool Enabled => IsTruthy(Environment.GetEnvironmentVariable("TASKFORGE_DEBUG_LOGS"));

    public static IServiceCollection AddTaskForgeDebugDiagnostics(this IServiceCollection services, string serviceName)
    {
        services.TryAddSingleton(new TaskForgeDebugServiceName(serviceName));
        services.TryAddTransient<TaskForgeDebugHttpHandler>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHttpMessageHandlerBuilderFilter, TaskForgeDebugHttpMessageHandlerBuilderFilter>());
        TaskForgeDebugTrace.ServiceBoot(serviceName);
        return services;
    }

    public static IApplicationBuilder UseTaskForgeDebugRequestLogging(this IApplicationBuilder app, string serviceName)
    {
        if (!Enabled) return app;

        return app.Use(async (context, next) =>
        {
            if (context.WebSockets.IsWebSocketRequest)
            {
                await next();
                return;
            }

            var traceId = ExistingTraceId(context) ?? NewTraceId(serviceName);
            context.Response.Headers["X-TaskForge-Trace-Id"] = traceId;
            context.Items["TaskForgeTraceId"] = traceId;
            using var traceScope = TaskForgeDebugTrace.PushTraceId(traceId);

            var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("TaskForge.Debug.Inbound");
            var started = Stopwatch.GetTimestamp();
            var userId = context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? context.User.FindFirstValue("sub") ?? context.User.FindFirstValue("userId") ?? "anonymous";
            var role = context.User.FindFirstValue(ClaimTypes.Role) ?? context.User.FindFirstValue("role") ?? "none";
            var caller = context.Request.Headers["X-TaskForge-Caller-Service"].FirstOrDefault()
                ?? context.Request.Headers["X-Internal-Service"].FirstOrDefault()
                ?? context.Request.Headers["X-Forwarded-Host"].FirstOrDefault()
                ?? "external/browser";

            logger.LogInformation(
                "TFDBG IN START trace={TraceId} service={Service} caller={Caller} method={Method} path={Path} endpoint={Endpoint} remote={Remote} user={UserId} role={Role} contentType={ContentType} contentLength={ContentLength}",
                traceId,
                serviceName,
                caller,
                context.Request.Method,
                context.Request.Path.Value,
                context.GetEndpoint()?.DisplayName ?? "<unmatched>",
                context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                Short(userId),
                role,
                context.Request.ContentType ?? "none",
                context.Request.ContentLength);

            // Never read or buffer request/response bodies for diagnostics.
            Exception? pipelineException = null;
            try
            {
                await next();
            }
            catch (Exception ex)
            {
                pipelineException = ex;
                var elapsedOnError = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                logger.LogError("TFDBG IN EXCEPTION trace={TraceId} service={Service} method={Method} path={Path} durationMs={DurationMs:F2} exceptionType={ExceptionType}", traceId, serviceName, context.Request.Method, context.Request.Path.Value, elapsedOnError, ex.GetType().Name);
                throw;
            }
            finally
            {
                var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                var statusForLog = pipelineException is null || context.Response.HasStarted
                    ? context.Response.StatusCode
                    : StatusCodes.Status500InternalServerError;
                var userAfter = context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? context.User.FindFirstValue("sub") ?? context.User.FindFirstValue("userId") ?? userId;
                var roleAfter = context.User.FindFirstValue(ClaimTypes.Role) ?? context.User.FindFirstValue("role") ?? role;
                logger.LogInformation(
                    "TFDBG IN END trace={TraceId} service={Service} caller={Caller} method={Method} path={Path} status={Status} durationMs={DurationMs:F2} user={UserId} role={Role} responseType={ResponseType} responseLength={ResponseLength}",
                    traceId,
                    serviceName,
                    caller,
                    context.Request.Method,
                    context.Request.Path.Value,
                    statusForLog,
                    elapsed,
                    Short(userAfter),
                    roleAfter,
                    context.Response.ContentType ?? "none",
                    context.Response.ContentLength);

            }
        });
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

    private static string? ExistingTraceId(HttpContext context)
    {
        var headers = context.Request.Headers;
        return headers["X-TaskForge-Trace-Id"].FirstOrDefault()
            ?? headers["X-TaskForge-Front-Trace-Id"].FirstOrDefault()
            ?? headers["X-Request-ID"].FirstOrDefault()
            ?? headers["X-TaskForge-Gateway-Request-Id"].FirstOrDefault();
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
        var traceId = request.Headers.TryGetValues("X-TaskForge-Trace-Id", out var existing)
            ? existing.FirstOrDefault() ?? TaskForgeDebugTrace.CurrentTraceId ?? TaskForgeDebugDiagnostics.NewTraceId(_serviceName.Value)
            : TaskForgeDebugTrace.CurrentTraceId ?? TaskForgeDebugDiagnostics.NewTraceId(_serviceName.Value);
        request.Headers.Remove("X-TaskForge-Trace-Id");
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
    private static readonly AsyncLocal<string?> TraceIdContext = new();

    internal static bool Enabled => TaskForgeDebugDiagnostics.Enabled;
    internal static string? CurrentTraceId => TraceIdContext.Value;

    internal static IDisposable PushTraceId(string? traceId)
    {
        var previous = TraceIdContext.Value;
        TraceIdContext.Value = string.IsNullOrWhiteSpace(traceId) ? null : traceId.Trim();
        return new TraceScope(previous);
    }

    public static void Map(string action, params (string Key, object? Value)[] fields)
    {
        if (!Enabled) return;
        var details = fields.Length == 0
            ? string.Empty
            : " " + string.Join(" ", fields.Select(field => $"{MapKey(field.Key)}={MapValue(field.Value)}"));
        Console.WriteLine($"[TFDBG MAP {MapKey(action)}] trace={MapValue(CurrentTraceId ?? "none")}{details} utc={DateTimeOffset.UtcNow:O}");
    }

    public static string MapList<T>(IEnumerable<T>? values, int take = 120)
    {
        if (values is null) return "-";
        var rows = values
            .Select(value => value is null ? null : value.ToString()?.Trim())
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!)
            .Distinct(StringComparer.Ordinal)
            .Take(System.Math.Max(1, take) + 1)
            .ToArray();
        if (rows.Length == 0) return "-";
        if (rows.Length <= take) return string.Join("|", rows);
        return string.Join("|", rows.Take(take)) + $"|...+{rows.Length - take}";
    }

    public static string Fingerprint(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "none";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash.AsSpan(0, 12)).ToLowerInvariant();
    }

    private static string MapKey(string? value)
    {
        var raw = (value ?? string.Empty).Trim();
        if (raw.Length == 0) return "EVENT";
        var chars = raw.Select(ch => char.IsLetterOrDigit(ch) || ch is '_' or '-' ? char.ToUpperInvariant(ch) : '_').ToArray();
        return new string(chars);
    }

    private static string MapValue(object? value)
    {
        if (value is null) return "-";
        if (value is bool boolean) return boolean ? "true" : "false";
        if (value is DateTimeOffset dto) return dto.ToString("O");
        if (value is DateTime dt) return dt.ToUniversalTime().ToString("O");
        var raw = TaskForgeDebugDiagnostics.Redact(value.ToString()).Trim();
        if (raw.Length == 0) return "-";
        if (raw.Length > 1200) raw = raw[..1200] + $"...<trimmed {raw.Length - 1200}>";
        return raw.Any(char.IsWhiteSpace) || raw.Contains('=') || raw.Contains('"')
            ? JsonSerializer.Serialize(raw)
            : raw;
    }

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
        if (!Enabled) return;
        var arr = ids.Where(x => x != Guid.Empty).Distinct().Take(40).Select(x => TaskForgeDebugDiagnostics.Short(x.ToString())).ToArray();
        Console.WriteLine($"[TFDBG USERS ASK] service={serviceName} target={target} count={arr.Length} ids={string.Join("|", arr)}");
    }

    public static void UserSummaryResponse<T>(string serviceName, string target, IReadOnlyCollection<Guid> requestedIds, IReadOnlyDictionary<Guid, T> users)
    {
        if (!Enabled) return;
        var found = users.Keys.ToHashSet();
        var missing = requestedIds.Where(x => x != Guid.Empty && !found.Contains(x)).Take(40).Select(x => TaskForgeDebugDiagnostics.Short(x.ToString())).ToArray();
        var names = users.Values.Take(20).Select(ExtractUserName).Where(x => !string.IsNullOrWhiteSpace(x)).ToArray();
        Console.WriteLine($"[TFDBG USERS GOT] service={serviceName} target={target} requested={requestedIds.Count} found={users.Count} missing={missing.Length} names={string.Join("|", names)} missingIds={string.Join("|", missing)}");
        if (requestedIds.Count > 0 && (users.Count == 0 || missing.Length > 0 || names.Length == 0))
        {
            Console.WriteLine($"[TFDBG USERS WRONG] service={serviceName} target={target} message=asked_identity_for_real_user_names_but_mapping_is_incomplete_or_placeholder requested={requestedIds.Count} found={users.Count} names={names.Length}");
        }
    }

    public static void UserSummaryServed<T>(string serviceName, IReadOnlyCollection<Guid> requestedIds, IReadOnlyCollection<T> users)
    {
        if (!Enabled) return;
        var names = users.Take(30).Select(ExtractUserName).Where(x => !string.IsNullOrWhiteSpace(x)).ToArray();
        Console.WriteLine($"[TFDBG USERS SERVE] service={serviceName} requester=internal-users-summaries requested={requestedIds.Count} returned={users.Count} names={string.Join("|", names)}");
        if (requestedIds.Count > users.Count)
        {
            var foundIds = users.Select(ExtractUserId).Where(x => x.HasValue).Select(x => x!.Value).ToHashSet();
            var missing = requestedIds.Where(x => !foundIds.Contains(x)).Take(40).Select(x => TaskForgeDebugDiagnostics.Short(x.ToString())).ToArray();
            Console.WriteLine($"[TFDBG USERS MISSING] service={serviceName} requested={requestedIds.Count} returned={users.Count} missingIds={string.Join("|", missing)}");
        }
    }

    private static string? ExtractUserName<T>(T value)
    {
        if (value is null) return null;
        var type = value.GetType();
        string? Get(params string[] names)
        {
            foreach (var name in names)
            {
                var prop = type.GetProperty(name);
                var raw = prop?.GetValue(value)?.ToString()?.Trim();
                if (!string.IsNullOrWhiteSpace(raw)) return raw;
            }
            return null;
        }
        var explicitName = Get("DisplayName", "FullName", "displayName", "fullName");
        if (!string.IsNullOrWhiteSpace(explicitName)) return explicitName;
        var first = Get("FirstName", "firstName");
        var last = Get("LastName", "lastName");
        var full = string.Join(' ', new[] { first, last }.Where(x => !string.IsNullOrWhiteSpace(x))).Trim();
        return string.IsNullOrWhiteSpace(full) ? Get("Email", "email", "MaskedEmail", "maskedEmail") : full;
    }

    private static Guid? ExtractUserId<T>(T value)
    {
        if (value is null) return null;
        var type = value.GetType();
        foreach (var name in new[] { "UserId", "userId", "Id", "id" })
        {
            var raw = type.GetProperty(name)?.GetValue(value);
            if (raw is Guid g) return g;
            if (Guid.TryParse(raw?.ToString(), out var parsed)) return parsed;
        }
        return null;
    }
}
