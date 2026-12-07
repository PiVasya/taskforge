using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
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
        if (Enabled)
        {
            Console.WriteLine($"[TFDBG BOOT] service={serviceName} logs=on utc={DateTimeOffset.UtcNow:O}");
        }
        return services;
    }

    public static IApplicationBuilder UseTaskForgeDebugRequestLogging(this IApplicationBuilder app, string serviceName)
    {
        if (!Enabled)
        {
            return app;
        }

        return app.Use(async (context, next) =>
        {
            var traceId = NewTraceId(serviceName);
            context.Response.Headers["X-TaskForge-Trace-Id"] = traceId;

            var logger = context.RequestServices
                .GetRequiredService<ILoggerFactory>()
                .CreateLogger("TaskForge.Debug.Runner");
            var started = Stopwatch.GetTimestamp();

            logger.LogInformation(
                "TFDBG RUNNER IN START trace={TraceId} service={Service} method={Method} contentLength={ContentLength}",
                traceId,
                serviceName,
                SafeMethod(context.Request.Method),
                context.Request.ContentLength);

            try
            {
                await next();
            }
            catch (Exception ex)
            {
                logger.LogError(
                    "TFDBG RUNNER IN EXCEPTION trace={TraceId} service={Service} method={Method} exceptionType={ExceptionType} durationMs={DurationMs:F2}",
                    traceId,
                    serviceName,
                    SafeMethod(context.Request.Method),
                    ex.GetType().Name,
                    Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                throw;
            }
            finally
            {
                logger.LogInformation(
                    "TFDBG RUNNER IN END trace={TraceId} service={Service} method={Method} status={Status} durationMs={DurationMs:F2} responseLength={ResponseLength}",
                    traceId,
                    serviceName,
                    SafeMethod(context.Request.Method),
                    context.Response.StatusCode,
                    Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                    context.Response.ContentLength);
            }
        });
    }

    private static string SafeMethod(string method) => method switch
    {
        "GET" or "HEAD" or "POST" or "PUT" or "PATCH" or "DELETE" or "OPTIONS" => method,
        _ => "OTHER"
    };

    private static string NewTraceId(string serviceName)
    {
        var raw = $"{serviceName}-{DateTimeOffset.UtcNow:HHmmssfff}-{Guid.NewGuid():N}";
        return raw[..Math.Min(48, raw.Length)];
    }

    private static bool IsTruthy(string? value)
    {
        var normalized = (value ?? string.Empty).Trim().ToLowerInvariant();
        return normalized is "1" or "true" or "yes" or "on" or "debug";
    }
}
