using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using StackExchange.Redis;
using TaskForge.Identity.Api.Contracts;
using TaskForge.Identity.Api.Data;
using TaskForge.Identity.Api.Domain;
using TaskForge.Identity.Api.Services.Security;

using static TaskForge.Identity.Api.Services.Access.IdentityApiAccessService;
using static TaskForge.Identity.Api.Services.Common.IdentityApiCommonService;
using static TaskForge.Identity.Api.Services.Serialization.IdentityApiSerializationService;

namespace TaskForge.Identity.Api.Endpoints;

internal static partial class IdentityApiEndpoints
{
    private const string PasswordRecoveryChallengeCookie = "tf_prc";
    private const string PasswordRecoveryResetCookie = "tf_prt";

    internal static WebApplication MapPasswordRecoveryEndpoints(WebApplication app)
    {
        var endpoints = app.MapGroup("/api/auth/password-recovery").AddEndpointFilter(async (context, next) =>
        {
            try { return await next(context); }
            catch (Exception ex) when (ex is RedisException or PasswordRecoveryUnavailableException or TimeoutException)
            {
                context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>()
                    .CreateLogger("TaskForge.PasswordRecovery")
                    .LogWarning("Password recovery state unavailable: {ErrorType}", ex.GetType().Name);
                return Results.Json(new
                {
                    code = "RECOVERY_STATE_UNAVAILABLE",
                    message = "Восстановление пароля временно недоступно. Повторите попытку."
                }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });
        endpoints.MapGet("/status", async (
            HttpContext http,
            IdentityDbContext db,
            PasswordRecoveryState state,
            IConfiguration cfg,
            CancellationToken ct) =>
        {
            var now = DateTimeOffset.UtcNow;
            var resetToken = ReadCookie(http, PasswordRecoveryResetCookie);
            if (!string.IsNullOrWhiteSpace(resetToken))
            {
                var grantKey = PasswordRecoveryGrantKey(resetToken);
                var grantRaw = await state.ReadAsync(grantKey, ct);
                var grant = DeserializePasswordRecoveryGrant(grantRaw);
                if (grant != null && grant.ExpiresAtUtc > now &&
                    await state.IsCurrentAsync(grantKey, PasswordRecoveryUserChallengeKey(grant.UserId), grantRaw!, ct))
                {
                    var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(x => x.Id == grant.UserId, ct);
                    return Microsoft.AspNetCore.Http.Results.Ok(new
                    {
                        stage = "password",
                        identity = user == null ? null : UserLoginOrFallback(user),
                        expiresInSeconds = Math.Max(1, (int)Math.Ceiling((grant.ExpiresAtUtc - now).TotalSeconds))
                    });
                }

                await state.RemoveAsync(grantKey, ct);
                DeletePasswordRecoveryCookie(http, PasswordRecoveryResetCookie);
            }

            var challengeId = ReadCookie(http, PasswordRecoveryChallengeCookie);
            if (!string.IsNullOrWhiteSpace(challengeId))
            {
                var challengeKey = PasswordRecoveryChallengeKey(challengeId);
                var challengeRaw = await state.ReadAsync(challengeKey, ct);
                var challenge = DeserializePasswordRecoveryChallenge(challengeRaw);
                if (challenge != null && challenge.ExpiresAtUtc > now &&
                    await state.IsCurrentAsync(challengeKey, PasswordRecoveryUserChallengeKey(challenge.UserId), challengeRaw!, ct))
                {
                    var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(x => x.Id == challenge.UserId, ct);
                    return Microsoft.AspNetCore.Http.Results.Ok(new
                    {
                        stage = "code",
                        identity = user == null ? null : UserLoginOrFallback(user),
                        expiresInSeconds = Math.Max(1, (int)Math.Ceiling((challenge.ExpiresAtUtc - now).TotalSeconds)),
                        botUsername = TelegramBotUsername(cfg)
                    });
                }

                await state.RemoveAsync(challengeKey, ct);
                DeletePasswordRecoveryCookie(http, PasswordRecoveryChallengeCookie);
            }

            return Microsoft.AspNetCore.Http.Results.Ok(new { stage = "identity" });
        });

        endpoints.MapPost("/cancel", async (
            HttpContext http,
            PasswordRecoveryState state,
            CancellationToken ct) =>
        {
            var resetToken = ReadCookie(http, PasswordRecoveryResetCookie);
            if (!string.IsNullOrWhiteSpace(resetToken))
            {
                var grantKey = PasswordRecoveryGrantKey(resetToken);
                var grant = DeserializePasswordRecoveryGrant(await state.ReadAsync(grantKey, ct));
                if (grant != null) await state.CancelAsync(grantKey, PasswordRecoveryUserChallengeKey(grant.UserId), ct);
                else await state.RemoveAsync(grantKey, ct);
            }

            var challengeId = ReadCookie(http, PasswordRecoveryChallengeCookie);
            if (!string.IsNullOrWhiteSpace(challengeId))
            {
                var challengeKey = PasswordRecoveryChallengeKey(challengeId);
                var challenge = DeserializePasswordRecoveryChallenge(await state.ReadAsync(challengeKey, ct));
                if (challenge != null) await state.CancelAsync(challengeKey, PasswordRecoveryUserChallengeKey(challenge.UserId), ct);
                else await state.RemoveAsync(challengeKey, ct);
            }

            ClearPasswordRecoveryCookies(http);
            return Microsoft.AspNetCore.Http.Results.Ok(new { cancelled = true });
        });

        endpoints.MapPost("/request", async (
            PasswordRecoveryRequest request,
            HttpContext http,
            IdentityDbContext db,
            PasswordRecoveryState state,
            IConfiguration cfg,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            var identity = (request.Identity ?? string.Empty).Trim();
            if (RateLimitResult(http, await CheckAuthNetworkAsync(http, "password-recovery-request")) is { } networkLimited) return networkLimited;
            ClearPasswordRecoveryCookies(http);

            if (string.IsNullOrWhiteSpace(identity))
            {
                return Microsoft.AspNetCore.Http.Results.BadRequest(new
                {
                    message = "Укажите логин или email аккаунта."
                });
            }

            var user = await FindPasswordRecoveryUserAsync(db, identity, ct);
            var limiter = http.RequestServices.GetRequiredService<IdentityAuthRateLimiter>();
            var attempt = user is not null
                ? await limiter.CheckAccountAsync("password-recovery-request", user.Id, ct)
                : await limiter.CheckIdentityAsync("password-recovery-request", identity, ct);
            if (RateLimitResult(http, attempt) is { } limited) return limited;
            if (user == null || !string.Equals(user.AccountStatus, "active", StringComparison.OrdinalIgnoreCase))
            {
                return PasswordRecoveryUnavailable();
            }

            var activeBlock = await db.BlockedAccounts.AsNoTracking()
                .AnyAsync(x => x.UserId == user.Id && (!x.ExpiresAtUtc.HasValue || x.ExpiresAtUtc > DateTimeOffset.UtcNow), ct);
            if (activeBlock)
            {
                return Microsoft.AspNetCore.Http.Results.Ok(new
                {
                    available = false,
                    message = "Извините, автоматическое восстановление этого аккаунта невозможно.",
                    code = "RECOVERY_NOT_AVAILABLE"
                });
            }

            if (user.TelegramChatId == null)
            {
                return PasswordRecoveryUnavailable();
            }

            var now = DateTimeOffset.UtcNow;
            var throttle = await limiter.CheckAccountWindowAsync("password-recovery-issue", user.Id,
                PasswordRecoveryIssueLimit(cfg), TimeSpan.FromMinutes(PasswordRecoveryIssueWindowMinutes(cfg)), ct);
            if (RateLimitResult(http, throttle) is { } issueLimited) return issueLimited;

            var challengeId = NewOpaquePasswordRecoveryToken();
            var verificationCode = RandomNumberGenerator.GetInt32(0, 100_000_000).ToString("D8");
            var lifetime = TimeSpan.FromMinutes(PasswordRecoveryCodeLifetimeMinutes(cfg));
            var expiresAt = now.Add(lifetime);
            var challengeKey = PasswordRecoveryChallengeKey(challengeId);
            var userChallengeKey = PasswordRecoveryUserChallengeKey(user.Id);
            var challenge = new PasswordRecoveryChallenge(
                user.Id,
                PasswordRecoveryCodeHash(challengeId, verificationCode, cfg),
                PasswordHashMarker(user.PasswordHash),
                expiresAt);

            await state.IssueAsync(challengeKey, userChallengeKey, JsonSerializer.Serialize(challenge), lifetime, ct);
            SetPasswordRecoveryCookie(http, PasswordRecoveryChallengeCookie, challengeId, expiresAt);

            var delivered = await SendPasswordRecoveryViaSupportBotAsync(
                http.RequestServices.GetRequiredService<IHttpClientFactory>(),
                cfg,
                user,
                verificationCode,
                PasswordRecoveryCodeLifetimeMinutes(cfg),
                loggerFactory.CreateLogger("TaskForge.PasswordRecovery"),
                ct);
            if (!delivered)
            {
                await state.CancelAsync(challengeKey, userChallengeKey, ct);
                ClearPasswordRecoveryCookies(http);
                return Microsoft.AspNetCore.Http.Results.Json(new
                {
                    available = false,
                    message = "Не удалось отправить код в Telegram. Попробуйте позже.",
                    code = "RECOVERY_DELIVERY_FAILED"
                }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            return Microsoft.AspNetCore.Http.Results.Ok(new
            {
                available = true,
                message = "Код восстановления отправлен в привязанный Telegram.",
                expiresInSeconds = (int)lifetime.TotalSeconds,
                botUsername = TelegramBotUsername(cfg)
            });
        });

        endpoints.MapPost("/verify", async (
            PasswordRecoveryVerifyRequest request,
            HttpContext http,
            PasswordRecoveryState state,
            IConfiguration cfg,
            CancellationToken ct) =>
        {
            if (await CheckAuthRateLimitAsync(http, "password-recovery-verify") is { } limited) return limited;

            var challengeId = ReadCookie(http, PasswordRecoveryChallengeCookie);
            var verificationCode = NormalizePasswordRecoveryCode(request.VerificationCode);
            if (string.IsNullOrWhiteSpace(challengeId) || verificationCode.Length != 8 || verificationCode.Any(ch => !char.IsDigit(ch)))
            {
                return Microsoft.AspNetCore.Http.Results.BadRequest(new
                {
                    message = "Код восстановления указан неверно или запрос уже истёк.",
                    code = "RECOVERY_CHALLENGE_INVALID"
                });
            }

            var challengeKey = PasswordRecoveryChallengeKey(challengeId);
            var raw = await state.ReadAsync(challengeKey, ct);
            var challenge = DeserializePasswordRecoveryChallenge(raw);
            if (challenge == null || challenge.ExpiresAtUtc <= DateTimeOffset.UtcNow ||
                !await state.IsCurrentAsync(challengeKey, PasswordRecoveryUserChallengeKey(challenge.UserId), raw!, ct))
            {
                await state.RemoveAsync(challengeKey, ct);
                ClearPasswordRecoveryCookies(http);
                return Microsoft.AspNetCore.Http.Results.BadRequest(new
                {
                    message = "Код восстановления истёк. Запросите новый код.",
                    code = "RECOVERY_CHALLENGE_EXPIRED"
                });
            }

            var limiter = http.RequestServices.GetRequiredService<IdentityAuthRateLimiter>();
            // A new challenge or another source address cannot reset the account budget.
            var accountAttempt = await limiter.CheckAccountAsync("password-recovery-verify", challenge.UserId, ct);
            if (RateLimitResult(http, accountAttempt) is { } accountLimited) return accountLimited;
            var attempt = await limiter.CheckChallengeAsync("password-recovery-verify", challengeId,
                PasswordRecoveryCodeAttemptLimit(cfg), TimeSpan.FromMinutes(PasswordRecoveryCodeLifetimeMinutes(cfg)), ct);
            if (RateLimitResult(http, attempt) is { } challengeLimited) return challengeLimited;

            var expectedHash = PasswordRecoveryCodeHash(challengeId, verificationCode, cfg);
            if (!FixedTimeEqualsHex(expectedHash, challenge.CodeHash))
            {
                if (attempt.Remaining == 0)
                {
                    await state.CancelAsync(challengeKey, PasswordRecoveryUserChallengeKey(challenge.UserId), ct);
                    ClearPasswordRecoveryCookies(http);
                    return Results.Json(new
                    {
                        message = "Слишком много неверных попыток. Запросите новый код.",
                        code = "RECOVERY_CODE_ATTEMPTS_EXCEEDED"
                    }, statusCode: StatusCodes.Status429TooManyRequests);
                }
                return Results.BadRequest(new
                {
                    message = "Неверный код восстановления.",
                    code = "RECOVERY_CODE_INVALID",
                    attemptsRemaining = attempt.Remaining
                });
            }

            var resetToken = NewOpaquePasswordRecoveryToken();
            var resetLifetime = TimeSpan.FromMinutes(PasswordRecoveryResetLifetimeMinutes(cfg));
            var resetExpiresAt = DateTimeOffset.UtcNow.Add(resetLifetime);
            var grant = new PasswordRecoveryGrant(challenge.UserId, challenge.PasswordHashMarker, resetExpiresAt);
            if (!await state.PromoteAsync(challengeKey, PasswordRecoveryUserChallengeKey(challenge.UserId), raw!,
                PasswordRecoveryGrantKey(resetToken), JsonSerializer.Serialize(grant), resetLifetime, ct))
            {
                ClearPasswordRecoveryCookies(http);
                return Results.BadRequest(new
                {
                    message = "Код уже использован или заменён. Начните восстановление заново.",
                    code = "RECOVERY_CHALLENGE_EXPIRED"
                });
            }

            DeletePasswordRecoveryCookie(http, PasswordRecoveryChallengeCookie);
            SetPasswordRecoveryCookie(http, PasswordRecoveryResetCookie, resetToken, resetExpiresAt);

            return Microsoft.AspNetCore.Http.Results.Ok(new
            {
                verified = true,
                message = "Telegram подтверждён. Теперь задайте новый пароль.",
                expiresInSeconds = (int)resetLifetime.TotalSeconds
            });
        });

        endpoints.MapPost("/reset", async (
            PasswordRecoveryResetRequest request,
            HttpContext http,
            IdentityDbContext db,
            PasswordRecoveryState state,
            IConfiguration cfg,
            CancellationToken ct) =>
        {
            if (await CheckAuthRateLimitAsync(http, "password-recovery-reset") is { } limited) return limited;
            if (!IsValidPassword(request.NewPassword, out var passwordMessage))
            {
                return Microsoft.AspNetCore.Http.Results.BadRequest(new { message = passwordMessage });
            }

            var resetToken = ReadCookie(http, PasswordRecoveryResetCookie);
            if (string.IsNullOrWhiteSpace(resetToken))
            {
                return Microsoft.AspNetCore.Http.Results.BadRequest(new
                {
                    message = "Подтверждение восстановления отсутствует или истекло.",
                    code = "RECOVERY_GRANT_INVALID"
                });
            }

            var grantKey = PasswordRecoveryGrantKey(resetToken);
            var raw = await state.ReadAsync(grantKey, ct);
            var grant = DeserializePasswordRecoveryGrant(raw);
            if (grant == null || grant.ExpiresAtUtc <= DateTimeOffset.UtcNow ||
                !await state.IsCurrentAsync(grantKey, PasswordRecoveryUserChallengeKey(grant.UserId), raw!, ct))
            {
                await state.RemoveAsync(grantKey, ct);
                ClearPasswordRecoveryCookies(http);
                return Microsoft.AspNetCore.Http.Results.BadRequest(new
                {
                    message = "Время восстановления истекло. Начните заново.",
                    code = "RECOVERY_GRANT_EXPIRED"
                });
            }

            await using var passwordTransaction = await db.Database.BeginTransactionAsync(ct);
            var user = await db.Users.FromSqlInterpolated($"SELECT * FROM \"Users\" WHERE \"Id\"={grant.UserId} FOR UPDATE")
                .AsNoTracking().SingleOrDefaultAsync(ct);
            if (user == null || !string.Equals(user.AccountStatus, "active", StringComparison.OrdinalIgnoreCase))
            {
                await state.RemoveAsync(grantKey, ct);
                ClearPasswordRecoveryCookies(http);
                return Microsoft.AspNetCore.Http.Results.BadRequest(new
                {
                    message = "Аккаунт больше недоступен.",
                    code = "RECOVERY_ACCOUNT_UNAVAILABLE"
                });
            }

            if (!string.Equals(PasswordHashMarker(user.PasswordHash), grant.PasswordHashMarker, StringComparison.Ordinal))
            {
                await state.RemoveAsync(grantKey, ct);
                ClearPasswordRecoveryCookies(http);
                return Microsoft.AspNetCore.Http.Results.BadRequest(new
                {
                    message = "Пароль уже был изменён. Войдите с новым паролем или начните восстановление заново.",
                    code = "RECOVERY_PASSWORD_ALREADY_CHANGED"
                });
            }

            if (VerifyPassword(request.NewPassword ?? string.Empty, user.PasswordSalt, user.PasswordHash))
            {
                return Microsoft.AspNetCore.Http.Results.BadRequest(new
                {
                    message = "Новый пароль должен отличаться от предыдущего."
                });
            }

            // Consume the grant before writing. A failed/interrupted database write
            // requires a fresh recovery, never a reusable credential.
            if (!await state.ConsumeAsync(grantKey, PasswordRecoveryUserChallengeKey(grant.UserId), raw!, ct))
            {
                ClearPasswordRecoveryCookies(http);
                return Results.BadRequest(new { code = "RECOVERY_GRANT_EXPIRED", message = "Подтверждение уже использовано. Начните заново." });
            }

            // Revoke before changing SQL. If revocation cannot be confirmed,
            // do not change the password; if the SQL write fails afterwards,
            // keep sessions revoked. A new login can use the current DB password.
            try { await IdentityAuthSessions.RevokeAllAsync(IdentityAuthSessions.Database(http), user.Id); }
            catch (Exception ex) when (ex is RedisException or InvalidOperationException)
            { return IdentityAuthSessions.Unavailable(); }

            var salt = NewSalt();
            var passwordHash = HashPassword(request.NewPassword ?? string.Empty, salt);
            // Compare-and-swap also fences a different grant or normal password
            // change racing this request. No EF model/schema change is needed.
            var updated = await db.Users.Where(x => x.Id == user.Id &&
                    x.PasswordHash == user.PasswordHash && x.PasswordSalt == user.PasswordSalt && x.AccountStatus == "active")
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.PasswordSalt, salt)
                    .SetProperty(x => x.PasswordHash, passwordHash), ct);
            if (updated != 1)
            {
                ClearPasswordRecoveryCookies(http);
                return Results.BadRequest(new { code = "RECOVERY_PASSWORD_ALREADY_CHANGED", message = "Аккаунт уже изменён. Начните восстановление заново." });
            }

            await passwordTransaction.CommitAsync(ct);
            ClearPasswordRecoveryCookies(http);
            ClearAuthCookies(http);

            return Microsoft.AspNetCore.Http.Results.Ok(new
            {
                completed = true,
                message = "Пароль изменён. Теперь можно войти в аккаунт.",
                login = UserLoginOrFallback(user)
            });
        });

        return app;
    }

    private static async Task<IdentityUser?> FindPasswordRecoveryUserAsync(IdentityDbContext db, string identity, CancellationToken ct)
    {
        if (identity.Contains('@'))
        {
            var email = NormalizeOptionalEmail(identity);
            return string.IsNullOrWhiteSpace(email)
                ? null
                : await db.Users.FirstOrDefaultAsync(x => x.Email == email, ct);
        }

        var login = NormalizeLogin(identity);
        return string.IsNullOrWhiteSpace(login)
            ? null
            : await db.Users.FirstOrDefaultAsync(x => x.Login == login, ct);
    }

    private static IResult PasswordRecoveryUnavailable() => Microsoft.AspNetCore.Http.Results.Ok(new
    {
        available = false,
        message = "Извините, автоматическое восстановление невозможно: аккаунт не найден или к нему не привязан Telegram.",
        code = "RECOVERY_NOT_AVAILABLE"
    });

    private static async Task<bool> SendPasswordRecoveryViaSupportBotAsync(
        IHttpClientFactory clients,
        IConfiguration cfg,
        IdentityUser user,
        string verificationCode,
        int lifetimeMinutes,
        ILogger logger,
        CancellationToken ct)
    {
        if (user.TelegramChatId == null) return false;

        var supportBotBaseUrl = ServiceUrl(cfg, "SupportBot", "http://support-bot:8080");
        var endpoint = new Uri($"{supportBotBaseUrl.TrimEnd('/')}/api/internal/password-recovery/send");

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = JsonContent.Create(new
                {
                    telegramChatId = user.TelegramChatId.Value,
                    verificationCode,
                    accountName = DisplayName(user),
                    login = UserLoginOrFallback(user),
                    lifetimeMinutes
                })
            };
            AddInternalKey(request, cfg);

            using var response = await clients.CreateClient("password-recovery-delivery").SendAsync(request, ct);
            if (response.IsSuccessStatusCode) return true;

            logger.LogWarning(
                "Password recovery delivery through support-bot failed with status {StatusCode}.",
                (int)response.StatusCode);
            return false;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                "Password recovery delivery through support-bot failed. Exception type: {ExceptionType}",
                ex.GetType().Name);
            return false;
        }
    }

    private static int PasswordRecoveryCodeLifetimeMinutes(IConfiguration cfg)
        => Math.Clamp(cfg.GetValue("PasswordRecovery:CodeLifetimeMinutes", 10), 3, 30);

    private static int PasswordRecoveryResetLifetimeMinutes(IConfiguration cfg)
        => Math.Clamp(cfg.GetValue("PasswordRecovery:ResetLifetimeMinutes", 10), 3, 30);

    private static int PasswordRecoveryCodeAttemptLimit(IConfiguration cfg)
        => Math.Clamp(cfg.GetValue("PasswordRecovery:CodeAttemptLimit", 6), 3, 12);

    private static int PasswordRecoveryIssueLimit(IConfiguration cfg)
        => Math.Clamp(cfg.GetValue("PasswordRecovery:IssueLimit", 3), 1, 10);

    private static int PasswordRecoveryIssueWindowMinutes(IConfiguration cfg)
        => Math.Clamp(cfg.GetValue("PasswordRecovery:IssueWindowMinutes", 60), 5, 1440);

    private static string NewOpaquePasswordRecoveryToken()
        => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    private static string NormalizePasswordRecoveryCode(string? value)
        => new((value ?? string.Empty).Where(char.IsDigit).ToArray());

    internal static string PasswordRecoveryChallengeKey(string challengeId)
        => $"{PasswordRecoveryState.Prefix}challenge:{HashOpaquePasswordRecoveryValue(challengeId)}";

    internal static string PasswordRecoveryGrantKey(string resetToken)
        => $"{PasswordRecoveryState.Prefix}grant:{HashOpaquePasswordRecoveryValue(resetToken)}";

    internal static string PasswordRecoveryUserChallengeKey(Guid userId)
        => $"{PasswordRecoveryState.Prefix}user:{userId:N}";

    private static string HashOpaquePasswordRecoveryValue(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static string PasswordHashMarker(string passwordHash)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(passwordHash ?? string.Empty))).ToLowerInvariant();

    internal static string PasswordRecoveryCodeHash(string challengeId, string verificationCode, IConfiguration cfg)
    {
        var key = cfg["PasswordRecovery:SigningKey"]
            ?? cfg["Jwt:Key"]
            ?? cfg["Jwt:SigningKey"]
            ?? Environment.GetEnvironmentVariable("JWT_SIGNING_KEY")
            ?? "taskforge-password-recovery-dev-key";
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(key));
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes($"{challengeId}:{verificationCode}"))).ToLowerInvariant();
    }

    private static bool FixedTimeEqualsHex(string left, string right)
    {
        try
        {
            var leftBytes = Convert.FromHexString(left);
            var rightBytes = Convert.FromHexString(right);
            return leftBytes.Length == rightBytes.Length && CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
        }
        catch
        {
            return false;
        }
    }

    private static PasswordRecoveryChallenge? DeserializePasswordRecoveryChallenge(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try { return JsonSerializer.Deserialize<PasswordRecoveryChallenge>(raw); }
        catch { return null; }
    }

    private static PasswordRecoveryGrant? DeserializePasswordRecoveryGrant(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try { return JsonSerializer.Deserialize<PasswordRecoveryGrant>(raw); }
        catch { return null; }
    }

    private static void SetPasswordRecoveryCookie(HttpContext http, string name, string value, DateTimeOffset expiresAt)
    {
        var secure = string.Equals(http.Request.Headers["X-Forwarded-Proto"].ToString(), "https", StringComparison.OrdinalIgnoreCase) || http.Request.IsHttps;
        http.Response.Cookies.Append(name, value, new CookieOptions
        {
            HttpOnly = true,
            Secure = secure,
            SameSite = SameSiteMode.Strict,
            Expires = expiresAt,
            Path = "/",
            IsEssential = true
        });
    }

    private static void DeletePasswordRecoveryCookie(HttpContext http, string name)
        => http.Response.Cookies.Delete(name, new CookieOptions { Path = "/" });

    private static void ClearPasswordRecoveryCookies(HttpContext http)
    {
        DeletePasswordRecoveryCookie(http, PasswordRecoveryChallengeCookie);
        DeletePasswordRecoveryCookie(http, PasswordRecoveryResetCookie);
    }

    internal sealed record PasswordRecoveryChallenge(
        Guid UserId,
        string CodeHash,
        string PasswordHashMarker,
        DateTimeOffset ExpiresAtUtc);

    internal sealed record PasswordRecoveryGrant(
        Guid UserId,
        string PasswordHashMarker,
        DateTimeOffset ExpiresAtUtc);
}
