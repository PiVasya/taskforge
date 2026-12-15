using StackExchange.Redis;
using TaskForge.Identity.Api.Services.Security;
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
using TaskForge.Identity.Api.Services.Telemetry;

using TaskForge.Identity.Api.Contracts;
using static TaskForge.Identity.Api.Services.Access.IdentityApiAccessService;
using static TaskForge.Identity.Api.Services.Common.IdentityApiCommonService;
using static TaskForge.Identity.Api.Services.Image.IdentityApiImageService;
using static TaskForge.Identity.Api.Services.Mapping.IdentityApiMappingService;
using static TaskForge.Identity.Api.Services.Results.IdentityApiResultsService;
using static TaskForge.Identity.Api.Services.Serialization.IdentityApiSerializationService;

namespace TaskForge.Identity.Api.Endpoints;

internal static partial class IdentityApiEndpoints
{
    internal static WebApplication MapAuthEndpoints(WebApplication app)
    {
        app.MapPost("/api/auth/register", async (RegisterRequest request, HttpContext http, IdentityDbContext db, IConfiguration cfg, AiAccessTelemetryClient aiTelemetry) =>
        {
            if (await CheckAuthRateLimitAsync(http, "register", request.Login ?? request.Email) is { } limited) return limited;

            var login = NormalizeLogin(request.Login);
            if (!IsValidLogin(login, out var loginMessage)) return Microsoft.AspNetCore.Http.Results.BadRequest(new { message = loginMessage });

            var email = NormalizeOptionalEmail(request.Email);
            if (!string.IsNullOrWhiteSpace(request.Email) && string.IsNullOrWhiteSpace(email))
                return Microsoft.AspNetCore.Http.Results.BadRequest(new { message = "Email указан в неверном формате." });

            if (!IsValidPassword(request.Password, out var passwordMessage)) return Microsoft.AspNetCore.Http.Results.BadRequest(new { message = passwordMessage });
            if (!TryNormalizeAccountType(request.AccountType, out var accountType)) return Microsoft.AspNetCore.Http.Results.BadRequest(new { message = "accountType должен быть human или ai.", code = "INVALID_ACCOUNT_TYPE" });
            if (await db.Users.AnyAsync(x => x.Login == login)) return Microsoft.AspNetCore.Http.Results.BadRequest(new { message = "Пользователь с таким логином уже существует." });
            if (!string.IsNullOrWhiteSpace(email) && await db.Users.AnyAsync(x => x.Email == email)) return Microsoft.AspNetCore.Http.Results.BadRequest(new { message = "Пользователь с таким email уже существует." });

            // AI accounts are deliberately self-declared and must never acquire
            // bootstrap/admin privileges just by being the first registration.
            // Preserve the original first-user bootstrap for the first human account.
            var firstHumanUser = string.Equals(accountType, "human", StringComparison.OrdinalIgnoreCase)
                                 && !await db.Users.AnyAsync(x => x.AccountType == "human");
            var role = string.Equals(accountType, "ai", StringComparison.OrdinalIgnoreCase)
                ? "User"
                : ResolveInitialRole(email ?? string.Empty, firstHumanUser, cfg);
            var salt = NewSalt();
            var user = new IdentityUser
            {
                Login = login,
                Email = email,
                FirstName = (request.FirstName ?? string.Empty).Trim(),
                LastName = (request.LastName ?? string.Empty).Trim(),
                PhoneNumber = string.IsNullOrWhiteSpace(request.PhoneNumber) ? null : request.PhoneNumber.Trim(),
                AdditionalDataJson = string.IsNullOrWhiteSpace(request.AdditionalDataJson) ? null : request.AdditionalDataJson,
                PasswordSalt = salt,
                PasswordHash = HashPassword(request.Password ?? string.Empty, salt),
                Role = role,
                AccountType = accountType
            };
            db.Users.Add(user);
            db.UiSettings.Add(new UserUiSettings { UserId = user.Id, DataJson = DefaultUiSettingsJson() });
            await db.SaveChangesAsync();
            if (string.Equals(user.AccountType, "ai", StringComparison.OrdinalIgnoreCase))
            {
                aiTelemetry.RecordAiAccountEvent(http, user.Id, user.Login, "ai-account-register");
            }

            return Microsoft.AspNetCore.Http.Results.Ok(new { message = "Пользователь зарегистрирован", userId = user.Id, login = user.Login, role = user.Role, accountType = user.AccountType, isAi = user.AccountType == "ai" });
        });

        app.MapPost("/api/auth/login", async (LoginRequest request, HttpContext http, IdentityDbContext db, IConfiguration cfg, AiAccessTelemetryClient aiTelemetry) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            // Reject floods before querying the DB or running PBKDF2. A valid
            // password (including for an AI account) never bypasses this gate.
            if (RateLimitResult(http, await CheckAuthNetworkAsync(http, "login")) is { } networkLimited) return networkLimited;
            var identity = (request.Login ?? request.Email ?? string.Empty).Trim();
            var identityIsEmail = identity.Contains('@');
            var email = NormalizeOptionalEmail(request.Email);
            if (email == null && identityIsEmail) email = NormalizeOptionalEmail(identity);

            var login = identityIsEmail ? string.Empty : NormalizeLogin(identity);
            IdentityUser? user = null;
            if (!string.IsNullOrWhiteSpace(email))
            {
                user = await db.Users.AsNoTracking().FirstOrDefaultAsync(x => x.Email == email);
            }
            if (user == null && !string.IsNullOrWhiteSpace(login))
            {
                user = await db.Users.AsNoTracking().FirstOrDefaultAsync(x => x.Login == login);
            }

            var limiter = http.RequestServices.GetRequiredService<IdentityAuthRateLimiter>();
            var attempt = user is not null
                ? await limiter.CheckAccountAsync("login", user.Id, http.RequestAborted)
                : await limiter.CheckIdentityAsync("login", email ?? login, http.RequestAborted);
            if (RateLimitResult(http, attempt) is { } limited) return limited;

            if (user is null)
                return Unauthorized("Неверный логин/email или пароль. Проверьте данные или зарегистрируйтесь.", "INVALID_CREDENTIALS");

            // Serialize credential verification/session issuance with every
            // password writer. Read a fresh row after obtaining the lock; the
            // lookup used for account throttling may have preceded a reset.
            await using var loginTransaction = await db.Database.BeginTransactionAsync(http.RequestAborted);
            user = await db.Users.FromSqlInterpolated($"SELECT * FROM \"Users\" WHERE \"Id\"={user.Id} FOR UPDATE")
                .SingleOrDefaultAsync(http.RequestAborted);
            var password = request.Password ?? string.Empty;
            var passwordValid = password.Length <= 256 && user is not null && VerifyPassword(password, user.PasswordSalt, user.PasswordHash);

            if (user is null || !passwordValid)
            {
                return Unauthorized("Неверный логин/email или пароль. Проверьте данные или зарегистрируйтесь.", "INVALID_CREDENTIALS");
            }

            if (!string.Equals(user.AccountStatus, "active", StringComparison.OrdinalIgnoreCase))
            {
                return Microsoft.AspNetCore.Http.Results.Json(new
                {
                    message = user.AccountStatus == "merged"
                        ? "Этот аккаунт объединён с другим. Используйте основной аккаунт."
                        : "Этот аккаунт удалён и больше недоступен.",
                    code = user.AccountStatus == "merged" ? "ACCOUNT_MERGED" : "ACCOUNT_DELETED"
                }, statusCode: StatusCodes.Status423Locked);
            }

            var loginBlock = await db.BlockedAccounts.AsNoTracking().FirstOrDefaultAsync(x => x.UserId == user.Id);
            if (loginBlock != null && (!loginBlock.ExpiresAtUtc.HasValue || loginBlock.ExpiresAtUtc > DateTimeOffset.UtcNow))
            {
                return Microsoft.AspNetCore.Http.Results.Json(new
                {
                    message = "Аккаунт заблокирован администратором.",
                    code = "ACCOUNT_BLOCKED",
                    reason = loginBlock.Reason,
                    expiresAtUtc = loginBlock.ExpiresAtUtc
                }, statusCode: StatusCodes.Status423Locked);
            }

            if (NeedsPasswordRehash(user.PasswordHash))
            {
                var freshSalt = NewSalt();
                var freshHash = HashPassword(password, freshSalt);
                var rehashed = await db.Users.Where(x => x.Id == user.Id &&
                        x.PasswordHash == user.PasswordHash && x.PasswordSalt == user.PasswordSalt && x.AccountStatus == "active")
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.PasswordSalt, freshSalt)
                        .SetProperty(x => x.PasswordHash, freshHash), http.RequestAborted);
                if (rehashed != 1)
                    return Unauthorized("Пароль уже изменён. Повторите вход с актуальным паролем.", "INVALID_CREDENTIALS");
                // Mint the refresh marker from the newly persisted credential.
                user.PasswordSalt = freshSalt;
                user.PasswordHash = freshHash;
            }

            user.LastLoginAt = DateTimeOffset.UtcNow;
            db.LoginLogs.Add(new UserLoginLog
            {
                UserId = user.Id,
                IpAddress = http.Connection.RemoteIpAddress?.ToString(),
                UserAgent = http.Request.Headers.UserAgent.ToString(),
                DeviceHash = ResolveDeviceHash(http, cfg)
            });
            await db.SaveChangesAsync();

            var snapshot = await BrowserSessionSnapshot.LoadAsync(db, user.Id, http.RequestAborted)
                ?? throw new InvalidOperationException("Account disappeared during login.");
            var roles = snapshot.Roles;
            var credentials = CreateLoginCredentials(snapshot.User, cfg, roles, request.RememberMe);
            try
            {
                if (!await IdentityAuthSessions.CreateAsync(http, IdentityAuthSessions.Key(user.Id, credentials.SessionId), credentials.Refresh,
                    credentials.Refresh is null ? credentials.AccessLifetime : credentials.RefreshLifetime))
                    return IdentityAuthSessions.Unavailable();
            }
            catch (Exception ex) when (ex is RedisException or InvalidOperationException) { return IdentityAuthSessions.Unavailable(); }
            await loginTransaction.CommitAsync(http.RequestAborted);
            SetAuthCookies(http, credentials.Access, credentials.Refresh, credentials.AccessLifetime, credentials.RefreshLifetime);
            var access = credentials.Access;
            if (string.Equals(user.AccountType, "ai", StringComparison.OrdinalIgnoreCase))
            {
                aiTelemetry.RecordAiAccountEvent(http, user.Id, user.Login, "ai-account-login");
            }
            return Microsoft.AspNetCore.Http.Results.Ok(BrowserSessionInfo(access, ToProfile(user, roles), request.RememberMe, snapshot.UiSettingsJson));
        });

        // Describe the still-valid cookie session without exposing its credential.
        // This does not extend the session or issue a refresh token.
        app.MapGet("/api/auth/session", async (HttpContext http, IdentityDbContext db, IConfiguration cfg) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var access = ReadCookie(http, "tf_at");
            var principal = ValidateToken(access, cfg, validateLifetime: true);
            if (principal == null || !string.Equals(principal.FindFirstValue("token_type"), "access", StringComparison.Ordinal))
                return Unauthorized("Сессия истекла. Войдите заново.");

            var uid = TryGetUserId(principal);
            var snapshot = uid is null ? null : await BrowserSessionSnapshot.LoadAsync(db, uid.Value, http.RequestAborted);
            if (snapshot is null || !string.Equals(snapshot.User.AccountStatus, "active", StringComparison.OrdinalIgnoreCase)
                || snapshot.IsBlocked(DateTimeOffset.UtcNow) || !MatchesCredential(principal, snapshot.User, cfg))
                return Unauthorized("Сессия истекла. Войдите заново.");

            var refreshToken = ReadCookie(http, "tf_rt");
            var refreshPrincipal = ValidateToken(refreshToken, cfg, validateLifetime: true);
            var key = TaskForgeRequestSecurity.SessionKey(principal);
            if (key is null) return Unauthorized("Сессия истекла. Войдите заново.");
            bool remembered;
            try
            {
                remembered = refreshPrincipal != null && refreshPrincipal.FindFirstValue("token_type") == "refresh"
                    && MatchesCredential(refreshPrincipal, snapshot.User, cfg)
                    && TaskForgeRequestSecurity.SessionKey(refreshPrincipal) == key
                    && await IdentityAuthSessions.MatchesRefreshAsync(http, key, refreshToken!);
            }
            catch (Exception ex) when (ex is RedisException or InvalidOperationException) { return IdentityAuthSessions.Unavailable(); }
            return Microsoft.AspNetCore.Http.Results.Ok(BrowserSessionInfo(access!, ToProfile(snapshot.User, snapshot.Roles), remembered, snapshot.UiSettingsJson));
        });

        // The cookie session is authenticated here; middleware verifies browser CSRF.
        // It only changes refresh-cookie state for the browser making the request.
        app.MapPost("/api/auth/remember", async (RememberMeRequest request, HttpContext http, IdentityDbContext db, IConfiguration cfg) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var principal = ValidateToken(ReadCookie(http, "tf_at"), cfg, validateLifetime: true);
            if (principal == null || !string.Equals(principal.FindFirstValue("token_type"), "access", StringComparison.Ordinal))
                return Unauthorized("Сессия истекла. Войдите заново.");

            var uid = TryGetUserId(principal);
            if (uid == null)
                return Unauthorized("Сессия истекла. Войдите заново.");
            await using var rememberTransaction = await db.Database.BeginTransactionAsync(http.RequestAborted);
            var user = await db.Users.FromSqlInterpolated($"SELECT * FROM \"Users\" WHERE \"Id\"={uid.Value} FOR UPDATE").AsNoTracking().SingleOrDefaultAsync(http.RequestAborted);
            if (user == null || !MatchesCredential(principal, user, cfg) || !string.Equals(user.AccountStatus, "active", StringComparison.OrdinalIgnoreCase))
                return Unauthorized("Сессия истекла. Войдите заново.");
            var block = await db.BlockedAccounts.AsNoTracking().FirstOrDefaultAsync(x => x.UserId == user.Id);
            if (block != null && (!block.ExpiresAtUtc.HasValue || block.ExpiresAtUtc > DateTimeOffset.UtcNow))
                return Unauthorized("Сессия истекла. Войдите заново.");

            var key = TaskForgeRequestSecurity.SessionKey(principal);
            if (key is null || !Guid.TryParse(principal.FindFirstValue("tf_sid"), out var sessionId))
                return Unauthorized("Сессия истекла. Войдите заново.");
            var refreshLifetime = TimeSpan.FromDays(7);
            var accessLifetime = new JwtSecurityTokenHandler().ReadJwtToken(ReadCookie(http, "tf_at")!).ValidTo - DateTime.UtcNow;
            var refresh = request.RememberMe ? CreateJwt(user, cfg, refreshLifetime, "refresh", await RolesForUser(db, user), sessionId) : null;
            try
            {
                if (!await IdentityAuthSessions.ChangeRememberAsync(http, key, refresh,
                    request.RememberMe ? refreshLifetime : accessLifetime))
                    return Unauthorized("Сессия истекла. Войдите заново.");
            }
            catch (Exception ex) when (ex is RedisException or InvalidOperationException) { return IdentityAuthSessions.Unavailable(); }
            await rememberTransaction.CommitAsync(http.RequestAborted);
            if (refresh is not null) SetRefreshCookie(http, refresh, refreshLifetime);
            else ClearRefreshCookie(http);
            return Microsoft.AspNetCore.Http.Results.Ok(new { rememberMe = request.RememberMe });
        });

        app.MapPost("/api/auth/refresh", async (HttpContext http, IdentityDbContext db, IConfiguration cfg) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (RateLimitResult(http, await CheckAuthNetworkAsync(http, "refresh")) is { } networkLimited) return networkLimited;
            var oldRefresh = ReadCookie(http, "tf_rt");
            var principal = ValidateToken(oldRefresh, cfg, validateLifetime: true);
            var uid = principal == null ? null : TryGetUserId(principal);
            if (uid == null) return Unauthorized("Сессия истекла. Войдите заново.");
            if (!string.Equals(principal!.FindFirstValue("token_type"), "refresh", StringComparison.OrdinalIgnoreCase)) return Unauthorized("Сессия истекла. Войдите заново.");

            if (RateLimitResult(http, await CheckAuthAccountAsync(http, "refresh", uid.Value)) is { } limited) return limited;

            // Serialize refresh with password writers and new blocks, so a
            // pre-change refresh cannot mint a fresh token after the change.
            await using var refreshTransaction = await db.Database.BeginTransactionAsync(http.RequestAborted);
            var locked = await db.Users.FromSqlInterpolated($"SELECT * FROM \"Users\" WHERE \"Id\"={uid.Value} FOR UPDATE")
                .AsNoTracking().SingleOrDefaultAsync(http.RequestAborted);
            if (locked is null || !MatchesCredential(principal, locked, cfg)) return Unauthorized("Сессия истекла. Войдите заново.");
            var snapshot = await BrowserSessionSnapshot.LoadAsync(db, uid.Value, http.RequestAborted);
            var user = snapshot?.User;
            if (user == null) return Unauthorized("Сессия истекла. Войдите заново.");
            if (!string.Equals(user.AccountStatus, "active", StringComparison.OrdinalIgnoreCase))
            {
                ClearAuthCookies(http);
                return Microsoft.AspNetCore.Http.Results.Json(new
                {
                    message = "Аккаунт больше недоступен.",
                    code = user.AccountStatus == "merged" ? "ACCOUNT_MERGED" : "ACCOUNT_DELETED"
                }, statusCode: StatusCodes.Status423Locked);
            }
            var refreshBlock = snapshot!.Block;
            if (refreshBlock != null && (!refreshBlock.ExpiresAtUtc.HasValue || refreshBlock.ExpiresAtUtc > DateTimeOffset.UtcNow))
            {
                ClearAuthCookies(http);
                return Microsoft.AspNetCore.Http.Results.Json(new
                {
                    message = "Аккаунт заблокирован администратором.",
                    code = "ACCOUNT_BLOCKED",
                    reason = refreshBlock.Reason,
                    expiresAtUtc = refreshBlock.ExpiresAtUtc
                }, statusCode: StatusCodes.Status423Locked);
            }

            var key = TaskForgeRequestSecurity.SessionKey(principal!);
            if (key is null || !Guid.TryParse(principal!.FindFirstValue("tf_sid"), out var sid))
                return Unauthorized("Сессия истекла. Войдите заново.");
            var roles = snapshot!.Roles;
            var credentials = CreateLoginCredentials(user, cfg, roles, true, sid);
            try
            {
                if (!await IdentityAuthSessions.RotateAsync(http, key, oldRefresh!, credentials.Refresh!, credentials.RefreshLifetime))
                    return Unauthorized("Сессия истекла или refresh-токен уже использован. Войдите заново.");
            }
            catch (Exception ex) when (ex is RedisException or InvalidOperationException) { return IdentityAuthSessions.Unavailable(); }
            await refreshTransaction.CommitAsync(http.RequestAborted);
            SetAuthCookies(http, credentials.Access, credentials.Refresh, credentials.AccessLifetime, credentials.RefreshLifetime);
            return Microsoft.AspNetCore.Http.Results.Ok(BrowserSessionInfo(credentials.Access, ToProfile(user, roles), true, snapshot!.UiSettingsJson));
        });

        app.MapPost("/api/auth/logout", async (HttpContext http, IConfiguration cfg) =>
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (token, type) in new[] { (ReadCookie(http, "tf_at"), "access"), (ReadCookie(http, "tf_rt"), "refresh") })
            {
                var principal = ValidateToken(token, cfg, validateLifetime: true);
                if (principal?.FindFirstValue("token_type") == type && TaskForgeRequestSecurity.SessionKey(principal) is { } key)
                    keys.Add(key);
            }
            var bearer = http.Request.Headers.Authorization.ToString();
            if (bearer.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                var principal = ValidateToken(bearer[7..].Trim(), cfg, validateLifetime: true);
                if (principal?.FindFirstValue("token_type") == "access" && TaskForgeRequestSecurity.SessionKey(principal) is { } key)
                    keys.Add(key);
            }
            try
            {
                foreach (var key in keys) await IdentityAuthSessions.RevokeAsync(http, key);
            }
            catch (Exception ex) when (ex is RedisException or InvalidOperationException) { return IdentityAuthSessions.Unavailable(); }
            ClearAuthCookies(http);
            return Microsoft.AspNetCore.Http.Results.Ok(new { message = "ok" });
        });

        MapPasswordRecoveryEndpoints(app);

        return app;
    }
}
