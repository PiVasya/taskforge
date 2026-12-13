using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

public static class TaskForgeRequestSecurity
{
    internal enum Requirement
    {
        Public,
        Authenticated,
        Editor,
        Admin,
        Internal
    }

    public static IApplicationBuilder UseTaskForgeRequestSecurity(this IApplicationBuilder app, string service)
    {
        return app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/api/auth", StringComparison.OrdinalIgnoreCase))
                context.Response.Headers.CacheControl = "no-store";
            if (!IsBrowserRequestAllowed(context.Request))
            {
                await WriteProblem(context, StatusCodes.Status403Forbidden,
                    "\u0417\u0430\u043f\u0440\u043e\u0441 \u043d\u0435 \u043f\u0440\u043e\u0448\u0451\u043b \u043f\u0440\u043e\u0432\u0435\u0440\u043a\u0443 \u0431\u0435\u0437\u043e\u043f\u0430\u0441\u043d\u043e\u0441\u0442\u0438. \u041e\u0431\u043d\u043e\u0432\u0438\u0442\u0435 \u0441\u0442\u0440\u0430\u043d\u0438\u0446\u0443.", "CSRF_VALIDATION_FAILED");
                return;
            }

            var requirement = GetRequirement(service, context.Request.Method, Normalize(context.Request.Path));
            if (requirement == Requirement.Public)
            {
                // Public auth endpoints manage their own credentials. Other public API
                // endpoints may use an optional authenticated user, never a raw JWT.
                if (context.Request.Path.StartsWithSegments("/api") && !context.Request.Path.StartsWithSegments("/api/auth"))
                {
                    var optional = ValidateAccessCredential(context, context.RequestServices.GetRequiredService<IConfiguration>());
                    if (optional is not null)
                    {
                        try
                        {
                            if (await HasActiveSessionAsync(context, optional) && UserIdFromPrincipal(optional) is Guid uid
                                && !await IsAccountBlockedAsync(context, uid))
                                SetVerifiedUser(context, optional);
                        }
                        catch (Exception ex) when (ex is StackExchange.Redis.RedisException or InvalidOperationException)
                        {
                            // Remain anonymous; never trust a token while state is unavailable.
                        }
                    }
                }
                await next();
                return;
            }

            if (HttpMethods.IsOptions(context.Request.Method))
            {
                context.Response.StatusCode = StatusCodes.Status204NoContent;
                return;
            }

            var config = context.RequestServices.GetRequiredService<IConfiguration>();

            if (requirement == Requirement.Internal)
            {
                if (!IsInternalRequest(context, config))
                {
                    await WriteProblem(context, StatusCodes.Status404NotFound,
                        "Ресурс не найден.",
                        "NOT_FOUND");
                    return;
                }

                await next();
                return;
            }

            var principal = ValidateAccessCredential(context, config);
            if (principal is null)
            {
                await WriteProblem(context, StatusCodes.Status401Unauthorized,
                    "Сессия истекла или вы не вошли в систему.",
                    "AUTH_REQUIRED");
                return;
            }

            bool accountBlocked;
            try
            {
                if (!await HasActiveSessionAsync(context, principal))
                {
                    await WriteProblem(context, StatusCodes.Status401Unauthorized, "Сессия отозвана или истекла. Войдите заново.", "AUTH_REQUIRED");
                    return;
                }
                var accountId = UserIdFromPrincipal(principal);
                accountBlocked = accountId.HasValue && await IsAccountBlockedAsync(context, accountId.Value);
            }
            catch (Exception ex) when (ex is StackExchange.Redis.RedisException or InvalidOperationException)
            {
                await WriteProblem(context, StatusCodes.Status503ServiceUnavailable, "Проверка сессии временно недоступна.", "AUTH_SESSION_UNAVAILABLE");
                return;
            }

            if (requirement == Requirement.Admin && !HasAnyRole(principal, "Admin"))
            {
                await WriteProblem(context, StatusCodes.Status403Forbidden,
                    "У вас нет доступа к этому разделу.",
                    "ADMIN_REQUIRED");
                return;
            }

            if (requirement == Requirement.Editor && !HasAnyRole(principal, "Admin", "Editor", "LearningEditor"))
            {
                await WriteProblem(context, StatusCodes.Status403Forbidden,
                    "Для этого действия нужны права редактора.",
                    "EDITOR_REQUIRED");
                return;
            }

            if (accountBlocked)
            {
                await WriteProblem(context, StatusCodes.Status423Locked,
                    "Аккаунт заблокирован или больше недоступен.",
                    "ACCOUNT_BLOCKED");
                return;
            }

            SetVerifiedUser(context, principal);
            await next();
        });
    }

    // Cookie credentials are ambient. Unsafe API calls require a non-simple
    // header; browser-origin checks also protect WebSocket/SSE handshakes.
    // The gateway preserves Host and overwrites X-Forwarded-Proto.
    public static bool IsBrowserRequestAllowed(HttpRequest request)
    {
        var authEndpoint = request.Path.StartsWithSegments("/api/auth", StringComparison.OrdinalIgnoreCase);
        var hub = request.Path.StartsWithSegments("/hubs", StringComparison.OrdinalIgnoreCase);
        var socket = string.Equals(request.Headers["Upgrade"].ToString(), "websocket", StringComparison.OrdinalIgnoreCase);
        var cookie = request.Cookies.ContainsKey("tf_at") || request.Cookies.ContainsKey("tf_rt");
        if (!cookie && !authEndpoint && !(socket && request.Headers.ContainsKey("Cookie"))) return true;
        if (HttpMethods.IsOptions(request.Method)) return true;
        var safe = HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method);
        if (safe && !hub && !socket) return true;

        var fetchSite = request.Headers["Sec-Fetch-Site"].ToString();
        if (fetchSite.Length > 0 && fetchSite != "same-origin" && fetchSite != "none") return false;
        var originText = request.Headers["Origin"].ToString();
        var sameOrigin = false;
        if (originText.Length > 0)
        {
            var scheme = request.Headers["X-Forwarded-Proto"].ToString();
            if (scheme != "https" && scheme != "http") scheme = request.Scheme;
            if (!Uri.TryCreate(originText, UriKind.Absolute, out var origin)
                || !Uri.TryCreate($"{scheme}://{request.Host}", UriKind.Absolute, out var target)
                || (origin.Scheme != "https" && origin.Scheme != "http")
                || origin.UserInfo.Length > 0 || origin.AbsolutePath != "/"
                || origin.Query.Length > 0 || origin.Fragment.Length > 0
                || !string.Equals(origin.Scheme, target.Scheme, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(origin.IdnHost, target.IdnHost, StringComparison.OrdinalIgnoreCase)
                || origin.Port != target.Port) return false;
            sameOrigin = true;
        }

        var hasHeader = request.Headers["X-TaskForge-CSRF"].ToString() == "1";
        // Browser WebSocket and EventSource APIs cannot attach custom headers.
        if (safe && (hub || socket)) return sameOrigin || fetchSite == "same-origin" || hasHeader;
        return hasHeader;
    }

    internal static Requirement GetRequirement(string service, string method, string path)
    {
        if (path is "" or "/" || path.StartsWith("/health") || path.StartsWith("/swagger")) return Requirement.Public;
        if (!path.StartsWith("/api") && !path.StartsWith("/hubs")) return Requirement.Public;
        if (path.Contains("/schema-owner")) return Requirement.Admin;
        if (path.StartsWith("/api/internal/")) return Requirement.Internal;
        if (string.Equals(service, "tasks", StringComparison.OrdinalIgnoreCase) && path.StartsWith("/api/admin/assignments")) return Requirement.Editor;
        if (path.StartsWith("/api/admin/")) return Requirement.Admin;
        if (path.StartsWith("/hubs/")) return Requirement.Authenticated;

        var safeMethod = HttpMethods.IsGet(method) || HttpMethods.IsHead(method);
        var writeMethod = HttpMethods.IsPost(method) || HttpMethods.IsPut(method) || HttpMethods.IsPatch(method) || HttpMethods.IsDelete(method);

        if (path.StartsWith("/api/auth/login") || path.StartsWith("/api/auth/register") || path.StartsWith("/api/auth/refresh") || path.StartsWith("/api/auth/logout")) return Requirement.Public;
        if (path.StartsWith("/api/users/") && path.EndsWith("/public-profile")) return Requirement.Public;
        if (path == "/api/system-status") return Requirement.Public;
        if (path == "/api/activity/page-view" && HttpMethods.IsPost(method)) return Requirement.Public;

        if (path.StartsWith("/api/profile") || path.StartsWith("/api/me/") || path.StartsWith("/api/integrations/")) return Requirement.Authenticated;
        if (path.StartsWith("/api/notifications")) return Requirement.Authenticated;
        if (path.StartsWith("/api/private-files")) return Requirement.Authenticated;
        if (path.StartsWith("/api/files/images")) return Requirement.Editor;
        if (path == "/api/files") return Requirement.Editor;
        if (path.StartsWith("/api/files/")) return safeMethod ? Requirement.Public : Requirement.Authenticated;
        if (path.StartsWith("/api/support")) return Requirement.Authenticated;
        if (path.StartsWith("/api/agent")) return Requirement.Authenticated;
        if (path.StartsWith("/api/telegram")) return Requirement.Internal;


        // learning-map/delta is a learner-side state refresh, not a course edit.
        // Keep it authenticated while all other unsafe /api/courses/* operations stay Editor-only.
        if (string.Equals(service, "tasks", StringComparison.OrdinalIgnoreCase)
            && path.StartsWith("/api/courses/", StringComparison.OrdinalIgnoreCase)
            && path.EndsWith("/learning-map/delta", StringComparison.OrdinalIgnoreCase)
            && HttpMethods.IsPost(method))
            return Requirement.Authenticated;
        if (path == "/api/courses" || path.StartsWith("/api/courses/")) return safeMethod ? Requirement.Authenticated : Requirement.Editor;
        if (path == "/api/groups" || path.StartsWith("/api/groups/")) return safeMethod ? Requirement.Authenticated : Requirement.Admin;
        if (path.StartsWith("/api/code-assignments")
            || path.StartsWith("/api/image-assignments")
            || path.StartsWith("/api/test-assignments")
            || path.StartsWith("/api/math-assignments")
            || path.StartsWith("/api/sql-assignments"))
        {
            if (path.EndsWith("/edit", StringComparison.OrdinalIgnoreCase)
                || path.Contains("/spec", StringComparison.OrdinalIgnoreCase)
                || path.Contains("/reference", StringComparison.OrdinalIgnoreCase)
                || HttpMethods.IsPut(method)
                || HttpMethods.IsPatch(method)
                || HttpMethods.IsDelete(method))
                return Requirement.Editor;
            return Requirement.Authenticated;
        }
        if (path == "/api/assignments/course-progress") return Requirement.Authenticated;
        if (path.StartsWith("/api/assignments/") && path.EndsWith("/activity/batch")) return Requirement.Authenticated;
        if (path.StartsWith("/api/assignments/") && (path.EndsWith("/edit") || path.EndsWith("/edit-meta"))) return Requirement.Editor;
        if (path.StartsWith("/api/assignments")) return writeMethod ? Requirement.Editor : Requirement.Authenticated;
        if (path.StartsWith("/api/tests")) return Requirement.Editor;

        if (path.StartsWith("/api/compiler") || path.StartsWith("/api/execution") || path.StartsWith("/api/image-runners")) return Requirement.Editor;
        if (path.Contains("/image-test/reference")) return Requirement.Editor;
        if (path.Contains("/image-test")) return Requirement.Authenticated;

        if (path.StartsWith("/api/leaderboard")) return Requirement.Authenticated;
        if (path.StartsWith("/api/badges")) return safeMethod || path.Contains("/user/") ? Requirement.Public : Requirement.Admin;
        if (path.StartsWith("/api/quotas")) return Requirement.Authenticated;
        if (path.StartsWith("/api/solutions") || path.StartsWith("/api/judge")) return Requirement.Authenticated;

        if (path.StartsWith("/api/minecraft") || path.StartsWith("/api/integrations/minecraft")) return Requirement.Authenticated;

        return Requirement.Authenticated;
    }

    private static readonly object VerifiedUserKey = new();

    private static void SetVerifiedUser(HttpContext context, ClaimsPrincipal principal)
    {
        context.Items[VerifiedUserKey] = principal;
        context.User = principal;
    }

    public static ClaimsPrincipal? ValidateUser(HttpContext context, IConfiguration config)
    {
        if (TaskForge.Shared.Import.GraphTransferActor.Get(context) is { } worker) return worker;
        return context.Items.TryGetValue(VerifiedUserKey, out var verified) ? verified as ClaimsPrincipal : null;
    }

    public static string? SessionKey(ClaimsPrincipal principal)
    {
        var uid = UserIdFromPrincipal(principal);
        return uid.HasValue && Guid.TryParse(principal.FindFirstValue("tf_sid"), out var sid)
            ? $"tf:auth:session:v2:{{{uid.Value:N}}}:{sid:N}" : null;
    }

    private static async Task<bool> HasActiveSessionAsync(HttpContext context, ClaimsPrincipal principal)
    {
        var key = SessionKey(principal);
        if (key is null) return false; // Old stateless JWTs must be replaced by login.
        var redis = context.RequestServices.GetService<StackExchange.Redis.IConnectionMultiplexer>()
            ?? throw new InvalidOperationException("Auth sessions require Redis.");
        // The generation check and session lookup must be atomic with revoke,
        // refresh and remember-me changes. All keys share the account hash tag.
        const string activeScript = """
            local generation = redis.call('GET', KEYS[2])
            local session = redis.call('GET', KEYS[1])
            if not generation or string.len(generation) ~= 32 or not session then return 0 end
            if string.sub(session, 1, 33) ~= generation .. '|' then return 0 end
            return 1
            """;
        var userId = UserIdFromPrincipal(principal)!.Value;
        return (long)await TaskForgeLatency.MeasureAsync("redis", "auth.session", () => redis.GetDatabase().ScriptEvaluateAsync(activeScript,
            new StackExchange.Redis.RedisKey[] { key, $"tf:auth:generation:v2:{{{userId:N}}}" })) == 1;
    }

    internal static ClaimsPrincipal? ValidateAccessCredential(HttpContext context, IConfiguration config)
    {
        var token = ReadCookie(context, "tf_at") ?? ReadBearer(context);
        if (string.IsNullOrWhiteSpace(token)) return null;

        try
        {
            var keyText = config["Jwt:Key"] ?? config["Jwt:SigningKey"] ?? "dev_change_me_please_change_me_please_32_chars";
            if (IsProduction() && IsUnsafeSecret(keyText, minLength: 48)) return null;
            var key = Encoding.UTF8.GetBytes(keyText);
            var principal = new JwtSecurityTokenHandler().ValidateToken(token, new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidateAudience = true,
                ValidateIssuerSigningKey = true,
                ValidateLifetime = true,
                ValidIssuer = config["Jwt:Issuer"] ?? "TaskForge",
                ValidAudience = config["Jwt:Audience"] ?? "TaskForge",
                IssuerSigningKey = new SymmetricSecurityKey(key),
                ValidAlgorithms = new[] { SecurityAlgorithms.HmacSha256 },
                ClockSkew = TimeSpan.FromSeconds(30)
            }, out _);
            return string.Equals(principal.FindFirstValue("token_type"), "access", StringComparison.Ordinal)
                ? principal : null;
        }
        catch
        {
            return null;
        }
    }

    public static Guid? UserId(HttpContext context, IConfiguration config)
    {
        var principal = ValidateUser(context, config);
        var raw = principal?.FindFirstValue(ClaimTypes.NameIdentifier) ?? principal?.FindFirstValue("sub");
        return Guid.TryParse(raw, out var id) ? id : null;
    }

    public static bool IsAiAccount(ClaimsPrincipal? principal)
        => principal is not null
           && string.Equals(principal.FindFirstValue("account_type"), "ai", StringComparison.OrdinalIgnoreCase);

    public static bool HasAnyRole(ClaimsPrincipal principal, params string[] allowedRoles)
    {
        var allowed = allowedRoles.Select(x => x.Trim()).Where(x => x.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var roles = principal.Claims
            .Where(c => c.Type == ClaimTypes.Role || c.Type == "role" || c.Type == "roles" || c.Type == "primary_role")
            .SelectMany(c => c.Value.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return roles.Any(allowed.Contains);
    }


    private static Guid? UserIdFromPrincipal(ClaimsPrincipal principal)
    {
        var raw = principal.FindFirstValue(ClaimTypes.NameIdentifier) ?? principal.FindFirstValue("sub");
        return Guid.TryParse(raw, out var id) ? id : null;
    }

    private static Task<bool> IsAccountBlockedAsync(HttpContext context, Guid userId)
    {
        // Account status is part of authentication, just like the positive session
        // registry. An unavailable store must never authorize an existing token.
        var redis = context.RequestServices.GetService<StackExchange.Redis.IConnectionMultiplexer>()
            ?? throw new InvalidOperationException("Account status requires Redis.");
        return TaskForgeLatency.MeasureAsync("redis", "auth.blocked", () => redis.GetDatabase().KeyExistsAsync($"tf:auth:blocked:{userId:N}"));
    }

    private static bool IsInternalRequest(HttpContext context, IConfiguration config)
    {
        var expected = config["InternalApi:Key"]
            ?? config["TaskForgeInternalApi:ApiKey"]
            ?? config["TaskForge:InternalKey"]
            ?? Environment.GetEnvironmentVariable("TASKFORGE_INTERNAL_KEY")
            ?? Environment.GetEnvironmentVariable("TASKFORGE_AGENT_INTERNAL_KEY");
        if (string.IsNullOrWhiteSpace(expected)) return false;
        if (IsProduction() && IsUnsafeSecret(expected, minLength: 32)) return false;
        var provided = context.Request.Headers["X-Internal-Key"].ToString();
        return FixedEquals(provided, expected);
    }

    private static bool FixedEquals(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
        var aa = Encoding.UTF8.GetBytes(a);
        var bb = Encoding.UTF8.GetBytes(b);
        return aa.Length == bb.Length && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(aa, bb);
    }

    private static string Normalize(PathString path)
    {
        var value = path.Value ?? string.Empty;
        if (value.Length > 1) value = value.TrimEnd('/');
        return value.ToLowerInvariant();
    }

    private static string? ReadBearer(HttpContext http)
    {
        var auth = http.Request.Headers.Authorization.ToString();
        return auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? auth[7..].Trim() : null;
    }

    private static string? ReadCookie(HttpContext http, string name) => http.Request.Cookies.TryGetValue(name, out var v) ? v : null;

    private static bool IsProduction() => string.Equals(Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT"), "Production", StringComparison.OrdinalIgnoreCase);

    private static bool IsUnsafeSecret(string? value, int minLength)
    {
        var v = (value ?? string.Empty).Trim();
        if (v.Length < minLength) return true;
        if (v.Contains("CHANGE_ME", StringComparison.OrdinalIgnoreCase)) return true;
        if (v.Contains("dev_change_me", StringComparison.OrdinalIgnoreCase)) return true;
        if (v.Contains("password", StringComparison.OrdinalIgnoreCase)) return true;
        if (v.Distinct().Count() < 8) return true;
        return false;
    }

    private static async Task WriteProblem(HttpContext context, int statusCode, string message, string code)
    {
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json; charset=utf-8";
        await context.Response.WriteAsJsonAsync(new
        {
            status = statusCode,
            code,
            message,
            severity = statusCode >= 500 ? "error" : "warning"
        });
    }
}
