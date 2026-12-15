using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using TaskForge.Execution.Api.Contracts;
using TaskForge.Execution.Api.Services.Interactive;
using static TaskForge.Execution.Api.Services.Results.ExecutionApiResultsService;
using static TaskForge.Execution.Api.Services.Serialization.ExecutionApiSerializationService;

namespace TaskForge.Execution.Api.Endpoints;

internal static partial class ExecutionApiEndpoints
{
    private const int MaxInteractiveCodeBytes = 1024 * 1024;
    private const int MaxWebSocketMessageBytes = 128 * 1024;

    private static void MapInteractiveCompilerEndpoints(WebApplication app)
    {
        app.MapPost("/api/compiler/sessions", CreateInteractiveSessionAsync);
        app.MapGet("/api/compiler/sessions/{sessionId:guid}/socket", ProxyInteractiveSessionAsync);
    }

    private static async Task<IResult> CreateInteractiveSessionAsync(
        CreateInteractiveCompilerSessionRequest request,
        HttpContext context,
        IHttpClientFactory factory,
        IConfiguration configuration,
        InteractiveSessionRegistry registry,
        ILoggerFactory loggerFactory)
    {
        var language = NormalizeLanguage(request.Language);
        if (language == "javascript")
        {
            return Results.BadRequest(new { message = "JavaScript пока не включён в онлайн-компилятор. Для него будет отдельная среда фронтенд-задач." });
        }
        if (language is not "cpp" and not "csharp" and not "java" and not "python" and not "pascal")
        {
            return Results.BadRequest(new { message = "Этот язык пока не поддерживается интерактивным компилятором." });
        }

        var code = request.Code ?? string.Empty;
        var codeBytes = Encoding.UTF8.GetByteCount(code);
        if (codeBytes == 0) return Results.BadRequest(new { message = "Введите код перед запуском." });
        if (codeBytes > MaxInteractiveCodeBytes) return Results.BadRequest(new { message = "Код слишком большой." });

        var userIdText = context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? context.User.FindFirstValue("sub");
        if (!Guid.TryParse(userIdText, out var userId))
        {
            return Results.Unauthorized();
        }
        var isAdmin = TaskForgeRequestSecurity.HasAnyRole(context.User, "Admin");
        var runnerService = RunnerService(language, image: false);
        if (runnerService is null) return Results.BadRequest(new { message = "Для языка не найден раннер." });

        var analyzerClient = factory.CreateClient();
        analyzerClient.Timeout = TimeSpan.FromSeconds(35);
        var analysis = await RequestCodeAttestationAsync(language, code, "standard", analyzerClient, configuration);
        if (analysis.Error is not null) return analysis.Error;

        var columns = Math.Clamp(request.Columns.GetValueOrDefault(110), 40, 240);
        var rows = Math.Clamp(request.Rows.GetValueOrDefault(30), 10, 80);
        var timeLimitMs = Math.Clamp(request.TimeLimitMs.GetValueOrDefault(120_000), 1_000, 120_000);
        var memoryLimitMb = Math.Clamp(request.MemoryLimitMb.GetValueOrDefault(256), 64, 512);
        var created = registry.TryCreate(
            userId,
            isAdmin,
            language,
            runnerService,
            code,
            columns,
            rows,
            timeLimitMs,
            memoryLimitMb,
            analysis.Attestation!.Value);
        if (created is null)
        {
            return Results.Conflict(new { message = isAdmin
                ? "У вас уже запущено максимальное количество консольных сессий."
                : "Сначала остановите текущую консольную сессию." });
        }

        var (payload, ticket) = created.Value;
        var cookieName = InteractiveTicketCookieName(payload.Id);
        var cookiePath = $"/api/compiler/sessions/{payload.Id}/socket";
        var forwardedProto = context.Request.Headers["X-Forwarded-Proto"].ToString();
        context.Response.Cookies.Append(cookieName, ticket, new CookieOptions
        {
            HttpOnly = true,
            Secure = context.Request.IsHttps || string.Equals(forwardedProto, "https", StringComparison.OrdinalIgnoreCase),
            SameSite = SameSiteMode.Strict,
            IsEssential = true,
            Path = cookiePath,
            MaxAge = TimeSpan.FromSeconds(90)
        });

        loggerFactory.CreateLogger("InteractiveCompilerSession").LogInformation(
            "Interactive compiler session {SessionId} created for language {Language}; runner={Runner}; admin={IsAdmin}; limits={TimeLimitMs}ms/{MemoryLimitMb}MB",
            payload.Id,
            payload.Language,
            payload.RunnerService,
            isAdmin,
            payload.TimeLimitMs,
            payload.MemoryLimitMb);

        return Results.Ok(new
        {
            sessionId = payload.Id,
            websocketUrl = cookiePath,
            expiresAt = payload.ExpiresAt,
            language = payload.Language,
            limits = new
            {
                timeLimitMs = payload.TimeLimitMs,
                memoryLimitMb = payload.MemoryLimitMb,
                outputBytes = 2 * 1024 * 1024
            }
        });
    }

    internal static async Task<HttpStatusCode> AdmitCompilerLaunchAsync(IHttpClientFactory factory,
        IConfiguration cfg, InteractiveSessionPayload session, ClaimsPrincipal user, CancellationToken ct)
    {
        var local = cfg["Services:SolutionsEnergyApi"];
        if (cfg.GetValue("Cluster:NodeLocalEnergy", false) && string.IsNullOrWhiteSpace(local)) return HttpStatusCode.ServiceUnavailable;
        var url = (local ?? cfg["Services:SolutionsApi"] ?? cfg["ServiceUrls:SolutionsApi"] ?? "http://solutions-api:8080").TrimEnd('/');
        var key = cfg["InternalApi:Key"] ?? cfg["TaskForgeInternalApi:ApiKey"] ?? cfg["TaskForge:InternalKey"] ?? Environment.GetEnvironmentVariable("TASKFORGE_INTERNAL_KEY");
        if (string.IsNullOrWhiteSpace(key)) return HttpStatusCode.ServiceUnavailable;
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{url}/api/internal/solutions/compiler-launch")
        {
            Content = JsonContent.Create(new
            {
                sessionId = session.Id, userId = session.UserId, language = session.Language,
                code = session.Code,
                isAdmin = TaskForgeRequestSecurity.HasAnyRole(user, "Admin"),
                isAiAccount = string.Equals(user.FindFirstValue("account_type"), "ai", StringComparison.OrdinalIgnoreCase)
            })
        };
        request.Headers.TryAddWithoutValidation("X-Internal-Key", key);
        using var client = factory.CreateClient();
        // The reserved runner waits at most 15 seconds for the start message.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            using var response = await TaskForgeLatency.MeasureAsync("http.send", "send", () => client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token));
            return response.StatusCode;
        }
        catch (HttpRequestException) { return HttpStatusCode.ServiceUnavailable; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return HttpStatusCode.ServiceUnavailable; }
    }

    private static async Task ProxyInteractiveSessionAsync(
        HttpContext context,
        Guid sessionId,
        IHttpClientFactory factory,
        InteractiveSessionRegistry registry,
        IConfiguration configuration,
        ILoggerFactory loggerFactory)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { message = "Ожидалось WebSocket-подключение." });
            return;
        }
        var cookieName = InteractiveTicketCookieName(sessionId);
        var ticket = context.Request.Cookies[cookieName];
        if (string.IsNullOrWhiteSpace(ticket))
        {
            // Compatibility with frontend/backend instances during a rolling deploy.
            ticket = context.Request.Query["ticket"].ToString();
        }
        var callerId = context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? context.User.FindFirstValue("sub");
        if (!Guid.TryParse(callerId, out var caller) || !registry.TryActivate(sessionId, ticket, out var session, caller))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var logger = loggerFactory.CreateLogger("InteractiveCompilerProxy");
        context.Response.Cookies.Delete(cookieName, new CookieOptions
        {
            Path = $"/api/compiler/sessions/{sessionId}/socket"
        });
        WebSocket? browserSocket = null;
        logger.LogInformation(
            "Interactive compiler session {SessionId} activated; language={Language}; runner={Runner}",
            sessionId,
            session.Language,
            session.RunnerService);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        linkedCts.CancelAfter(TimeSpan.FromMinutes(3));
        try
        {
            browserSocket = await context.WebSockets.AcceptWebSocketAsync();
            TcpClient runnerClient;
            try
            {
                runnerClient = await new InteractiveRunnerPool(configuration)
                    .ReserveAsync(session.RunnerService, linkedCts.Token);
                logger.LogInformation(
                    "Interactive compiler session {SessionId} reserved a runner; language={Language}",
                    sessionId, session.Language);
            }
            catch (InteractiveRunnerPoolException ex)
            {
                logger.LogWarning("Interactive runner pool unavailable; language={Language}; busy={Busy}", session.Language, ex.Busy);
                await SendWebSocketJsonAsync(browserSocket, new
                {
                    type = "error",
                    code = ex.Busy ? "RUNNER_POOL_BUSY" : "RUNNER_POOL_UNAVAILABLE",
                    message = ex.Busy
                        ? "Все песочницы этого языка заняты. Повторите запуск через несколько секунд."
                        : "Песочницы этого языка временно недоступны. Повторите запуск позже."
                }, linkedCts.Token);
                return;
            }
            using var ownedRunnerClient = runnerClient;
            using var runnerStream = runnerClient.GetStream();
            var admission = await AdmitCompilerLaunchAsync(factory, configuration, session, context.User, linkedCts.Token);
            if (admission != HttpStatusCode.OK)
            {
                var exhausted = admission == HttpStatusCode.TooManyRequests;
                await SendWebSocketJsonAsync(browserSocket, new
                {
                    type = "error", code = exhausted ? "QUOTA_EXHAUSTED" : "COMPILER_ADMISSION_UNAVAILABLE",
                    message = exhausted ? "Энергия закончилась. Дождитесь восстановления заряда для запуска компилятора."
                        : "Не удалось подтвердить запуск компилятора. Попробуйте позже."
                }, linkedCts.Token);
                return;
            }
            await SendWebSocketJsonAsync(browserSocket, new { type = "quota-changed" }, linkedCts.Token);
            var startMessage = JsonSerializer.Serialize(new
            {
                type = "start",
                language = session.Language,
                code = session.Code,
                columns = session.Columns,
                rows = session.Rows,
                timeLimitMs = session.TimeLimitMs,
                memoryLimitMb = session.MemoryLimitMb,
                attestation = session.Attestation
            });
            var startBytes = Encoding.UTF8.GetBytes(startMessage + "\n");
            await runnerStream.WriteAsync(startBytes, linkedCts.Token);
            await runnerStream.FlushAsync(linkedCts.Token);

            var runnerToBrowser = RelayRunnerToBrowserAsync(runnerStream, browserSocket, linkedCts.Token);
            var browserToRunner = RelayBrowserToRunnerAsync(browserSocket, runnerStream, linkedCts.Token);
            var completed = await Task.WhenAny(runnerToBrowser, browserToRunner);

            if (completed == runnerToBrowser)
            {
                try { await runnerToBrowser; } catch (OperationCanceledException) { }
                if (browserSocket.State == WebSocketState.Open)
                {
                    try
                    {
                        await browserSocket.CloseOutputAsync(
                            WebSocketCloseStatus.NormalClosure,
                            "runner session ended",
                            CancellationToken.None);

                        // Give the browser a short chance to answer the close frame.
                        // Cancelling ReceiveAsync immediately makes nginx report a noisy
                        // "connection reset by peer" even for a correctly ended session.
                        await Task.WhenAny(browserToRunner, Task.Delay(TimeSpan.FromSeconds(2)));
                    }
                    catch { }
                }
            }

            linkedCts.Cancel();
            try { await Task.WhenAll(runnerToBrowser, browserToRunner); } catch { }
            logger.LogInformation(
                "Interactive compiler session {SessionId} relay finished; browserState={BrowserState}",
                sessionId,
                browserSocket.State);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            logger.LogWarning("Interactive compiler proxy session {SessionId} failed", sessionId);
        }
        finally
        {
            registry.Release(sessionId);
            if (browserSocket?.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try
                {
                    await browserSocket.CloseAsync(
                        WebSocketCloseStatus.NormalClosure,
                        "session closed",
                        closeCts.Token);
                }
                catch { }
            }
            logger.LogInformation(
                "Interactive compiler session {SessionId} released; finalBrowserState={BrowserState}",
                sessionId,
                browserSocket?.State);
            browserSocket?.Dispose();
        }
    }

    private static async Task RelayRunnerToBrowserAsync(Stream runnerStream, WebSocket browserSocket, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(runnerStream, new UTF8Encoding(false), false, 16 * 1024, leaveOpen: true);
        while (!cancellationToken.IsCancellationRequested && browserSocket.State == WebSocketState.Open)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line is null) break;
            if (Encoding.UTF8.GetByteCount(line) > MaxWebSocketMessageBytes) continue;
            var bytes = Encoding.UTF8.GetBytes(line);
            await browserSocket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, cancellationToken);
        }
    }

    private static async Task RelayBrowserToRunnerAsync(WebSocket browserSocket, Stream runnerStream, CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        while (!cancellationToken.IsCancellationRequested && browserSocket.State == WebSocketState.Open)
        {
            message.SetLength(0);
            WebSocketReceiveResult result;
            do
            {
                result = await browserSocket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    var stop = Encoding.UTF8.GetBytes("{\"type\":\"stop\"}\n");
                    await runnerStream.WriteAsync(stop, cancellationToken);
                    return;
                }
                if (result.MessageType != WebSocketMessageType.Text) continue;
                await message.WriteAsync(buffer.AsMemory(0, result.Count), cancellationToken);
                if (message.Length > MaxWebSocketMessageBytes) return;
            } while (!result.EndOfMessage);

            if (message.Length == 0) continue;
            await runnerStream.WriteAsync(message.GetBuffer().AsMemory(0, (int)message.Length), cancellationToken);
            await runnerStream.WriteAsync("\n"u8.ToArray(), cancellationToken);
            await runnerStream.FlushAsync(cancellationToken);
        }
    }

    private static string InteractiveTicketCookieName(Guid sessionId) => $"tf_compiler_{sessionId:N}";

    private static async Task SendWebSocketJsonAsync(WebSocket socket, object payload, CancellationToken cancellationToken)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        await socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, cancellationToken);
    }
}
