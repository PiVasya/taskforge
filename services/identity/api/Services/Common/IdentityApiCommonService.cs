using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.IdentityModel.Tokens;
using TaskForge.Identity.Api.Data;
using TaskForge.Identity.Api.Domain;
using TaskForge.Identity.Api.Services.Security;

using TaskForge.Identity.Api.Contracts;
using static TaskForge.Identity.Api.Services.Access.IdentityApiAccessService;
using static TaskForge.Identity.Api.Services.Image.IdentityApiImageService;
using static TaskForge.Identity.Api.Services.Mapping.IdentityApiMappingService;
using static TaskForge.Identity.Api.Services.Results.IdentityApiResultsService;
using static TaskForge.Identity.Api.Services.Serialization.IdentityApiSerializationService;

namespace TaskForge.Identity.Api.Services.Common;

internal static class IdentityApiCommonService
{
    internal static async Task<IResult?> CheckAuthRateLimitAsync(HttpContext http, string bucket, string? identity = null)
    {
        var limiter = http.RequestServices.GetRequiredService<IdentityAuthRateLimiter>();
        var decision = await limiter.CheckAsync(http, bucket, identity, http.RequestAborted);
        return RateLimitResult(http, decision);
    }

    internal static Task<IdentityRateLimitDecision> CheckAuthNetworkAsync(HttpContext http, string bucket)
        => http.RequestServices.GetRequiredService<IdentityAuthRateLimiter>().CheckNetworkAsync(http, bucket, http.RequestAborted);

    internal static Task<IdentityRateLimitDecision> CheckAuthAccountAsync(HttpContext http, string bucket, Guid userId)
        => http.RequestServices.GetRequiredService<IdentityAuthRateLimiter>().CheckAccountAsync(bucket, userId, http.RequestAborted);

    internal static IResult? RateLimitResult(HttpContext http, IdentityRateLimitDecision decision)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (decision.Unavailable)
        {
            http.Response.Headers.RetryAfter = decision.RetryAfterSeconds.ToString();
            return Microsoft.AspNetCore.Http.Results.Json(new
            {
                message = "Проверка безопасности временно недоступна. Повторите попытку позже.",
                code = "AUTH_RATE_LIMIT_UNAVAILABLE"
            }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        http.Response.Headers["X-RateLimit-Limit"] = decision.Limit.ToString();
        http.Response.Headers["X-RateLimit-Remaining"] = decision.Remaining.ToString();
        if (decision.Allowed) return null;

        http.Response.Headers.RetryAfter = decision.RetryAfterSeconds.ToString();
        return Microsoft.AspNetCore.Http.Results.Json(new
        {
            message = "Слишком много попыток. Подождите немного и попробуйте снова.",
            code = "RATE_LIMITED",
            retryAfterSeconds = decision.RetryAfterSeconds
        }, statusCode: StatusCodes.Status429TooManyRequests);
    }

    internal static IQueryable<IdentityUser> FilterUsers(IQueryable<IdentityUser> query, string? text, string? role, bool linkedOnly)
    {
        if (!string.IsNullOrWhiteSpace(text))
        {
            var q = text.Trim().ToLowerInvariant();
            query = query.Where(x =>
                (x.Login != null && x.Login.ToLower().Contains(q)) ||
                (x.Email != null && x.Email.ToLower().Contains(q)) ||
                x.FirstName.ToLower().Contains(q) ||
                x.LastName.ToLower().Contains(q) ||
                (x.TelegramUsername != null && x.TelegramUsername.ToLower().Contains(q)) ||
                (x.TelegramChatId != null && x.TelegramChatId.ToString()!.Contains(q)));
        }
        if (!string.IsNullOrWhiteSpace(role)) query = query.Where(x => x.Role == role.Trim());
        if (linkedOnly) query = query.Where(x => x.TelegramLinkedAtUtc != null);
        return query;
    }

    internal static async Task<List<IdentityUser>> SearchUsersAsync(
        IdentityDbContext db,
        string? text,
        string? role,
        bool linkedOnly,
        string? sortBy,
        string? sortDir,
        int take,
        bool includeInactive = false,
        string? accountStatus = null,
        string? accountType = null)
    {
        var query = db.Users.AsNoTracking().AsQueryable();
        if (!includeInactive) query = query.Where(x => x.AccountStatus == "active");
        if (!string.IsNullOrWhiteSpace(accountStatus))
        {
            var normalizedStatus = accountStatus.Trim().ToLowerInvariant();
            query = query.Where(x => x.AccountStatus == normalizedStatus);
        }
        if (!string.IsNullOrWhiteSpace(accountType))
        {
            var normalizedType = NormalizeAccountType(accountType);
            query = query.Where(x => x.AccountType == normalizedType);
        }
        if (!string.IsNullOrWhiteSpace(role)) query = query.Where(x => x.Role == role.Trim());
        if (linkedOnly) query = query.Where(x => x.TelegramLinkedAtUtc != null);

        var q = NormalizeSearch(text);
        if (string.IsNullOrWhiteSpace(q))
        {
            return await SortUsers(query, sortBy, sortDir).Take(System.Math.Clamp(take, 1, 500)).ToListAsync();
        }

        var rows = await query.Take(5000).ToListAsync();
        var maxDistance = System.Math.Max(1, System.Math.Min(4, q.Length / 3));
        return rows
            .Select(u => new { User = u, Score = UserSearchScore(u, q) })
            .Where(x => x.Score <= maxDistance || UserSearchHaystack(x.User).Contains(q, StringComparison.OrdinalIgnoreCase))
            .OrderBy(x => x.Score)
            .ThenBy(x => x.User.Login ?? x.User.Email ?? x.User.Id.ToString())
            .Take(System.Math.Clamp(take, 1, 500))
            .Select(x => x.User)
            .ToList();
    }

    internal static async Task<int> CountUsersAsync(
        IdentityDbContext db,
        string? text,
        string? role,
        bool linkedOnly,
        bool includeInactive = false,
        string? accountStatus = null,
        string? accountType = null)
    {
        var query = db.Users.AsNoTracking().AsQueryable();
        if (!includeInactive) query = query.Where(x => x.AccountStatus == "active");
        if (!string.IsNullOrWhiteSpace(accountStatus))
        {
            var normalizedStatus = accountStatus.Trim().ToLowerInvariant();
            query = query.Where(x => x.AccountStatus == normalizedStatus);
        }
        if (!string.IsNullOrWhiteSpace(accountType))
        {
            var normalizedType = NormalizeAccountType(accountType);
            query = query.Where(x => x.AccountType == normalizedType);
        }
        if (linkedOnly) query = query.Where(x => x.TelegramLinkedAtUtc != null);
        if (string.IsNullOrWhiteSpace(text))
        {
            if (!string.IsNullOrWhiteSpace(role)) query = query.Where(x => x.Role == role.Trim());
            return await query.CountAsync();
        }
        return (await SearchUsersAsync(db, text, role, linkedOnly, "login", "asc", 5000, includeInactive, accountStatus, accountType)).Count;
    }

    internal static string UserSearchHaystack(IdentityUser user)
        => NormalizeSearch($"{user.Login} {user.Email} {user.FirstName} {user.LastName} {DisplayName(user)} {user.TelegramUsername} {user.TelegramChatId} {user.AccountType} {user.Id}");

    internal static int Levenshtein(string a, string b)
    {
        if (a == b) return 0;
        if (a.Length == 0) return b.Length;
        if (b.Length == 0) return a.Length;
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) prev[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                cur[j] = System.Math.Min(System.Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length];
    }

    internal static async Task<(ActivitySummaryDto Summary, bool Reliable)> FetchUserActivitySummaryAsync(
        Guid userId,
        IConfiguration cfg,
        IHttpClientFactory httpFactory,
        CancellationToken ct,
        ILogger? logger = null)
    {
        var solutions = await FetchActivitySummaryFromAsync(
            ServiceUrl(cfg, "SolutionsApi", "http://solutions-api:8080"),
            "solutions-api",
            userId,
            cfg,
            httpFactory,
            ct,
            logger);
        var tasks = await FetchActivitySummaryFromAsync(
            ServiceUrl(cfg, "TasksApi", "http://tasks-api:8080"),
            "tasks-api",
            userId,
            cfg,
            httpFactory,
            ct,
            logger);

        var summary = new ActivitySummaryDto(
            solutions.Summary.SolvedAssignments + tasks.Summary.SolvedAssignments,
            solutions.Summary.TotalAttempts + tasks.Summary.TotalAttempts,
            solutions.Summary.CodeSolutions,
            solutions.Summary.SqlSolutions,
            solutions.Summary.ImageSolutions,
            tasks.Summary.TestAttempts,
            tasks.Summary.MathAttempts,
            solutions.Summary.Score + tasks.Summary.Score);

        return (summary, solutions.Available && tasks.Available);
    }

    internal static async Task<(ActivitySummaryDto Summary, bool Available)> FetchActivitySummaryFromAsync(
        string baseUrl,
        string sourceName,
        Guid userId,
        IConfiguration cfg,
        IHttpClientFactory httpFactory,
        CancellationToken ct,
        ILogger? logger = null)
    {
        try
        {
            var client = httpFactory.CreateClient();
            using var msg = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl.TrimEnd('/')}/api/internal/users/{userId}/activity-summary");
            AddInternalKey(msg, cfg);
            using var resp = await TaskForgeLatency.MeasureAsync("http.send", "send", () => client.SendAsync(msg, ct));
            if (!resp.IsSuccessStatusCode)
            {
                logger?.LogWarning(
                    "Profile activity summary source {SourceName} returned HTTP {StatusCode} for user {UserId}",
                    sourceName,
                    (int)resp.StatusCode,
                    userId);
                return (ActivitySummaryDto.Empty, false);
            }

            var summary = await TaskForgeLatency.MeasureAsync("http.read", "content", () => resp.Content.ReadFromJsonAsync<ActivitySummaryDto>(JsonOptions(), ct));
            if (summary == null)
            {
                logger?.LogWarning(
                    "Profile activity summary source {SourceName} returned an empty payload for user {UserId}",
                    sourceName,
                    userId);
                return (ActivitySummaryDto.Empty, false);
            }

            return (summary, true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger?.LogWarning(
                ex,
                "Profile activity summary source {SourceName} failed for user {UserId}",
                sourceName,
                userId);
            return (ActivitySummaryDto.Empty, false);
        }
    }

    internal static async Task<(UserPublicStatisticsDto? Statistics, bool Available)> FetchPublicStatisticsAsync(
        Guid userId, IConfiguration cfg, IHttpClientFactory httpFactory, CancellationToken ct, ILogger? logger = null)
    {
        try
        {
            var client = httpFactory.CreateClient();
            var baseUrl = ServiceUrl(cfg, "SolutionsApi", "http://solutions-api:8080");
            using var msg = new HttpRequestMessage(HttpMethod.Get,
                $"{baseUrl}/api/internal/users/{userId:D}/public-statistics");
            AddInternalKey(msg, cfg);
            using var resp = await TaskForgeLatency.MeasureAsync("http.send", "send", () => client.SendAsync(msg, ct));
            if (!resp.IsSuccessStatusCode)
            {
                logger?.LogWarning("Public statistics unavailable for user {UserId}: HTTP {StatusCode}",
                    userId, (int)resp.StatusCode);
                return (null, false);
            }
            var data = await TaskForgeLatency.MeasureAsync("http.read", "content", () => resp.Content.ReadFromJsonAsync<UserPublicStatisticsDto>(JsonOptions(), ct));
            if (data?.DailyResults is null || data.ResultTypes is null)
            {
                logger?.LogWarning("Public statistics Solutions API is missing full-result projection for {UserId}", userId);
                return (null, false);
            }

            // Task attempts are owned by another database. Combine both sources
            // only after both have answered, never mislabel partial stats as all.
            var tasksUrl = ServiceUrl(cfg, "TasksApi", "http://tasks-api:8080");
            using var tasksMsg = new HttpRequestMessage(HttpMethod.Get,
                $"{tasksUrl}/api/internal/users/{userId:D}/public-attempt-statistics");
            AddInternalKey(tasksMsg, cfg);
            using var tasksResp = await TaskForgeLatency.MeasureAsync("http.send", "send", () => client.SendAsync(tasksMsg, ct));
            if (!tasksResp.IsSuccessStatusCode)
            {
                logger?.LogWarning("Public statistics Tasks API unavailable for {UserId}: HTTP {StatusCode}",
                    userId, (int)tasksResp.StatusCode);
                return (null, false);
            }
            var tasksData = await TaskForgeLatency.MeasureAsync("http.read", "content", () => tasksResp.Content.ReadFromJsonAsync<PublicTaskStatisticsDto>(JsonOptions(), ct));
            if (tasksData?.DailyResults is null || tasksData.ResultTypes is null)
                return (null, false);
            return (MergePublicStatistics(data, tasksData), true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger?.LogWarning("Public statistics request failed for user {UserId}", userId);
            return (null, false);
        }
    }

    internal static UserPublicStatisticsDto MergePublicStatistics(
        UserPublicStatisticsDto solutions, PublicTaskStatisticsDto tasks)
    {
        var days = solutions.DailyResults!.Concat(tasks.DailyResults)
            .GroupBy(x => x.Day, StringComparer.Ordinal)
            .OrderBy(x => x.Key, StringComparer.Ordinal)
            .Select(g => new PublicStatisticsDayDto(g.Key,
                checked(g.Sum(x => x.Accepted)), checked(g.Sum(x => x.Failed)),
                checked(g.Sum(x => x.Pending)))).ToArray();
        var kinds = solutions.ResultTypes!.Concat(tasks.ResultTypes)
            .GroupBy(x => x.Kind, StringComparer.Ordinal)
            .OrderBy(x => x.Key, StringComparer.Ordinal)
            .Select(g => new PublicResultTypeDto(g.Key,
                g.Sum(x => x.Attempts), g.Sum(x => x.Accepted),
                g.Sum(x => x.Failed), g.Sum(x => x.Pending))).ToArray();
        return solutions with
        {
            ResultAttempts = solutions.ResultAttempts + tasks.ResultAttempts,
            ResultAccepted = solutions.ResultAccepted + tasks.ResultAccepted,
            ResultFailed = solutions.ResultFailed + tasks.ResultFailed,
            ResultPending = solutions.ResultPending + tasks.ResultPending,
            DailyResults = days,
            ResultTypes = kinds
        };
    }

    internal static string ServiceUrl(IConfiguration cfg, string name, string fallback)
        => (cfg[$"Services:{name}"] ?? cfg[$"ServiceUrls:{name}"] ?? fallback).TrimEnd('/');

    internal static void AddInternalKey(HttpRequestMessage msg, IConfiguration cfg)
    {
        var key = cfg["InternalApi:Key"] ?? cfg["TaskForgeInternalApi:ApiKey"] ?? cfg["TaskForge:InternalKey"] ?? Environment.GetEnvironmentVariable("TASKFORGE_INTERNAL_KEY");
        if (!string.IsNullOrWhiteSpace(key)) msg.Headers.TryAddWithoutValidation("X-Internal-Key", key);
    }

    internal static IQueryable<IdentityUser> SortUsers(IQueryable<IdentityUser> query, string? sortBy, string? sortDir)
    {
        var desc = !string.Equals(sortDir, "asc", StringComparison.OrdinalIgnoreCase);
        return (sortBy ?? "createdAt") switch
        {
            "login" => desc ? query.OrderByDescending(x => x.Login) : query.OrderBy(x => x.Login),
            "email" => desc ? query.OrderByDescending(x => x.Email) : query.OrderBy(x => x.Email),
            "role" => desc ? query.OrderByDescending(x => x.Role) : query.OrderBy(x => x.Role),
            "accountType" => desc ? query.OrderByDescending(x => x.AccountType) : query.OrderBy(x => x.AccountType),
            "fullName" => desc ? query.OrderByDescending(x => x.FirstName).ThenByDescending(x => x.LastName) : query.OrderBy(x => x.FirstName).ThenBy(x => x.LastName),
            "lastLoginAt" => desc ? query.OrderByDescending(x => x.LastLoginAt) : query.OrderBy(x => x.LastLoginAt),
            _ => desc ? query.OrderByDescending(x => x.CreatedAt) : query.OrderBy(x => x.CreatedAt)
        };
    }

    internal static string UserLoginOrFallback(IdentityUser user)
        => !string.IsNullOrWhiteSpace(user.Login) ? user.Login! : user.Email ?? user.Id.ToString();

    internal static async Task BackfillUserLoginsAsync(IdentityDbContext db, ILogger logger)
    {
        var users = await db.Users.OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToListAsync();
        if (users.Count == 0) return;

        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var user in users)
        {
            var normalized = NormalizeLogin(user.Login);
            if (!string.IsNullOrWhiteSpace(normalized) && IsValidLogin(normalized, out _))
            {
                user.Login = normalized;
                used.Add(normalized);
            }
            else if (!string.IsNullOrWhiteSpace(user.Login))
            {
                user.Login = null;
            }
        }

        var changed = 0;
        foreach (var user in users.Where(x => string.IsNullOrWhiteSpace(x.Login)))
        {
            var login = BuildBackfilledLogin(user, used);
            user.Login = login;
            used.Add(login);
            changed++;
        }

        if (changed > 0)
        {
            await db.SaveChangesAsync();
            logger.LogInformation("Backfilled {Count} missing user logins.", changed);
        }
    }

    internal static IResult Unauthorized(string message, string code = "UNAUTHORIZED") => Microsoft.AspNetCore.Http.Results.Json(new { message, code, severity = "warning" }, statusCode: StatusCodes.Status401Unauthorized);

    internal static bool IsUnsafeProductionSecret(string? value, int minLength)
    {
        var v = (value ?? string.Empty).Trim();
        if (v.Length < minLength) return true;
        if (v.Contains("CHANGE_ME", StringComparison.OrdinalIgnoreCase)) return true;
        if (v.Contains("dev_change_me", StringComparison.OrdinalIgnoreCase)) return true;
        if (v.Contains("password", StringComparison.OrdinalIgnoreCase)) return true;
        if (v.Distinct().Count() < 8) return true;
        return false;
    }

    internal static bool IsValidLogin(string? login, out string message)
    {
        var value = (login ?? string.Empty).Trim();
        if (value.Length < 3)
        {
            message = "Логин должен быть не короче 3 символов.";
            return false;
        }
        if (value.Length > 64)
        {
            message = "Логин должен быть не длиннее 64 символов.";
            return false;
        }
        if (value.Any(ch => !((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch == '_' || ch == '.' || ch == '-')))
        {
            message = "Логин может содержать только латинские буквы, цифры, точку, дефис и подчёркивание.";
            return false;
        }
        message = string.Empty;
        return true;
    }

    internal static string NormalizeAccountType(string? value)
        => string.Equals(value?.Trim(), "ai", StringComparison.OrdinalIgnoreCase) ? "ai" : "human";

    internal static bool TryNormalizeAccountType(string? value, out string accountType)
    {
        var normalized = (value ?? "human").Trim().ToLowerInvariant();
        if (normalized is "" or "human")
        {
            accountType = "human";
            return true;
        }
        if (normalized == "ai")
        {
            accountType = "ai";
            return true;
        }
        accountType = "human";
        return false;
    }

    internal static string NewSalt() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    internal static string PublicDisplayName(IdentityUser user) => DisplayName(user);

    internal static string DisplayName(IdentityUser user)
    {
        var full = string.Join(' ', new[] { user.FirstName, user.LastName }.Where(x => !string.IsNullOrWhiteSpace(x))).Trim();
        if (!string.IsNullOrWhiteSpace(full)) return full;
        if (!string.IsNullOrWhiteSpace(user.Login)) return user.Login!;
        return "Пользователь";
    }

    internal static string ResolveDeviceHash(HttpContext http, IConfiguration cfg)
    {
        var token = ReadCookie(http, "tf_did");
        if (string.IsNullOrWhiteSpace(token) || token.Length < 32 || token.Length > 160)
        {
            token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            var secure = string.Equals(http.Request.Headers["X-Forwarded-Proto"].ToString(), "https", StringComparison.OrdinalIgnoreCase) || http.Request.IsHttps;
            http.Response.Cookies.Append("tf_did", token, new CookieOptions
            {
                HttpOnly = true,
                Secure = secure,
                SameSite = SameSiteMode.Lax,
                Expires = DateTimeOffset.UtcNow.AddYears(2),
                Path = "/",
                IsEssential = true
            });
        }

        var key = cfg["AccountIntelligence:DeviceHashKey"]
            ?? cfg["InternalApi:Key"]
            ?? cfg["TaskForgeInternalApi:ApiKey"]
            ?? Environment.GetEnvironmentVariable("TASKFORGE_AGENT_INTERNAL_KEY")
            ?? Environment.GetEnvironmentVariable("TASKFORGE_INTERNAL_KEY")
            ?? cfg["Jwt:Key"]
            ?? cfg["Jwt:SigningKey"]
            ?? "taskforge-device-hash-dev-key";
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(key));
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();
    }

    internal sealed record LoginCredentials(Guid SessionId, string Access, string? Refresh, TimeSpan AccessLifetime, TimeSpan RefreshLifetime);

    internal static LoginCredentials CreateLoginCredentials(IdentityUser user, IConfiguration cfg, IReadOnlyCollection<string> roles, bool rememberMe, Guid? sessionId = null)
    {
        var sid = sessionId ?? Guid.NewGuid();
        var accessLifetime = TimeSpan.FromMinutes(cfg.GetValue<int?>("Jwt:ExpireMinutes") ?? 120);
        var refreshLifetime = TimeSpan.FromDays(7);
        var access = CreateJwt(user, cfg, accessLifetime, "access", roles, sid);
        var refresh = rememberMe ? CreateJwt(user, cfg, refreshLifetime, "refresh", roles, sid) : null;
        return new LoginCredentials(sid, access, refresh, accessLifetime, refreshLifetime);
    }

    // Only non-credential metadata may cross the JSON/browser boundary.
    internal static object BrowserSessionInfo(string access, object profile, bool rememberMe, string? uiSettingsJson = null)
    {
        var expiry = new JwtSecurityTokenHandler().ReadJwtToken(access).ValidTo;
        return new
        {
            authenticated = true,
            expiresAtUtc = new DateTimeOffset(DateTime.SpecifyKind(expiry, DateTimeKind.Utc)),
            rememberMe,
            user = profile,
            uiSettings = ReadBrowserUiSettings(uiSettingsJson)
        };
    }

    private static JsonElement? ReadBrowserUiSettings(string? json)
    {
        if (json is null) return null; // older callers retain the fallback GET
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
                return document.RootElement.Clone();
        }
        catch (JsonException) { }
        using var defaults = JsonDocument.Parse(DefaultUiSettingsJson());
        return defaults.RootElement.Clone();
    }

    internal static void SetAuthCookies(HttpContext http, string access, string? refresh, TimeSpan accessLifetime, TimeSpan refreshLifetime)
    {
        var secure = string.Equals(http.Request.Headers["X-Forwarded-Proto"].ToString(), "https", StringComparison.OrdinalIgnoreCase) || http.Request.IsHttps;
        http.Response.Cookies.Append("tf_at", access, new CookieOptions { HttpOnly = true, Secure = secure, SameSite = SameSiteMode.Lax, Expires = DateTimeOffset.UtcNow.Add(accessLifetime), Path = "/" });
        if (refresh is null) ClearRefreshCookie(http);
        else SetRefreshCookie(http, refresh, refreshLifetime);
    }

    internal static void SetRefreshCookie(HttpContext http, string refresh, TimeSpan refreshLifetime)
    {
        var secure = string.Equals(http.Request.Headers["X-Forwarded-Proto"].ToString(), "https", StringComparison.OrdinalIgnoreCase) || http.Request.IsHttps;
        http.Response.Cookies.Append("tf_rt", refresh, new CookieOptions { HttpOnly = true, Secure = secure, SameSite = SameSiteMode.Lax, Expires = DateTimeOffset.UtcNow.Add(refreshLifetime), Path = "/" });
    }

    internal static void ClearRefreshCookie(HttpContext http)
    {
        var secure = string.Equals(http.Request.Headers["X-Forwarded-Proto"].ToString(), "https", StringComparison.OrdinalIgnoreCase) || http.Request.IsHttps;
        http.Response.Cookies.Delete("tf_rt", new CookieOptions { Path = "/", HttpOnly = true, Secure = secure, SameSite = SameSiteMode.Lax });
    }

    internal static void ClearAuthCookies(HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        var secure = string.Equals(http.Request.Headers["X-Forwarded-Proto"].ToString(), "https", StringComparison.OrdinalIgnoreCase) || http.Request.IsHttps;
        http.Response.Cookies.Delete("tf_at", new CookieOptions { Path = "/", HttpOnly = true, Secure = secure, SameSite = SameSiteMode.Lax });
        ClearRefreshCookie(http);
    }

}
