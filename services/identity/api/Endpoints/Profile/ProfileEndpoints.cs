using TaskForge.Database;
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
    internal static void MapChangePasswordEndpoint(WebApplication app)
    {
        app.MapPost("/api/profile/change-password", async (ChangePasswordRequest request, HttpContext http, IdentityDbContext db, IConfiguration cfg) =>
        {
            if (RateLimitResult(http, await CheckAuthNetworkAsync(http, "password")) is { } networkLimited) return networkLimited;
            var principal = TaskForgeRequestSecurity.ValidateUser(http, cfg);
            var userId = principal == null ? null : TryGetUserId(principal);
            if (userId is null) return Unauthorized("Сессия истекла. Войдите заново.");
            if (RateLimitResult(http, await CheckAuthAccountAsync(http, "password", userId.Value)) is { } limited) return limited;
            if (!IsValidPassword(request.NewPassword, out var passwordMessage)) return Results.BadRequest(new { message = passwordMessage });

            await using var passwordTransaction = await db.Database.BeginTransactionAsync(http.RequestAborted);
            var user = await db.Users.FromSqlInterpolated($"SELECT * FROM \"Users\" WHERE \"Id\"={userId.Value} FOR UPDATE")
                .AsNoTracking().SingleOrDefaultAsync(http.RequestAborted);
            if (user == null || user.AccountStatus != "active") return Unauthorized("Сессия истекла. Войдите заново.");
            // The request may have waited behind a recovery after middleware
            // authenticated it. Check its generation again under the row lock.
            try
            {
                var key = TaskForgeRequestSecurity.SessionKey(principal!);
                if (key is null || !await IdentityAuthSessions.IsActiveAsync(http, key))
                    return Unauthorized("Сессия истекла. Войдите заново.");
            }
            catch (Exception ex) when (ex is RedisException or InvalidOperationException)
            { return IdentityAuthSessions.Unavailable(); }
            if (!VerifyPassword(request.CurrentPassword ?? string.Empty, user.PasswordSalt, user.PasswordHash))
                return Results.BadRequest(new { message = "Неверный текущий пароль" });
            var salt = NewSalt();
            var passwordHash = HashPassword(request.NewPassword ?? string.Empty, salt);
            try { await IdentityAuthSessions.RevokeAllAsync(http, user.Id); }
            catch (Exception ex) when (ex is RedisException or InvalidOperationException)
            { return IdentityAuthSessions.Unavailable(); }
            var changed = await db.Users.Where(x => x.Id == user.Id &&
                    x.PasswordHash == user.PasswordHash && x.PasswordSalt == user.PasswordSalt && x.AccountStatus == "active")
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.PasswordSalt, salt)
                    .SetProperty(x => x.PasswordHash, passwordHash), http.RequestAborted);
            if (changed != 1)
                return Results.Conflict(new { code = "PASSWORD_CHANGED_CONCURRENTLY", message = "Пароль уже изменён другим запросом. Войдите заново." });
            await passwordTransaction.CommitAsync(http.RequestAborted);
            ClearAuthCookies(http);
            return Results.Ok(new { message = "Пароль изменён. Войдите заново.", requiresLogin = true });
        });
    }

    private static WebApplication MapProfileEndpoints(WebApplication app)
    {
        app.MapGet("/api/profile", async (HttpContext http, IdentityDbContext db, IConfiguration cfg) =>
        {
            var userId = TaskForgeRequestSecurity.UserId(http, cfg);
            if (!userId.HasValue) return Unauthorized("Сессия истекла. Войдите заново.");
            return await LocalDatabaseRead.ReadAsync<IResult>(db, cfg, async token =>
            {
                var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == userId.Value, token);
                return user == null ? Unauthorized("Сессия истекла. Войдите заново.") : Microsoft.AspNetCore.Http.Results.Ok(ToProfile(user, await RolesForUser(db, user)));
            }, http.RequestAborted);
        });

        app.MapGet("/api/profile/activity-summary", async (HttpContext http, IdentityDbContext db, IConfiguration cfg, IHttpClientFactory httpFactory, ILogger<Program> logger, CancellationToken ct) =>
        {
            var userId = TaskForgeRequestSecurity.UserId(http, cfg);
            if (!userId.HasValue) return Unauthorized("Сессия истекла. Войдите заново.");

            var result = await FetchUserActivitySummaryAsync(userId.Value, cfg, httpFactory, ct, logger);
            return Microsoft.AspNetCore.Http.Results.Ok(new
            {
                solvedAssignments = result.Summary.SolvedAssignments,
                totalAttempts = result.Summary.TotalAttempts,
                codeSolutions = result.Summary.CodeSolutions,
                sqlSolutions = result.Summary.SqlSolutions,
                imageSolutions = result.Summary.ImageSolutions,
                testAttempts = result.Summary.TestAttempts,
                mathAttempts = result.Summary.MathAttempts,
                score = result.Summary.Score,
                rating = result.Summary.Score,
                totalScore = result.Summary.Score,
                statsReliable = result.Reliable
            });
        });

        app.MapPut("/api/profile", async (ProfileUpdateRequest request, HttpContext http, IdentityDbContext db, IConfiguration cfg) =>
        {
            var user = await FindCurrentUserAsync(http, db, cfg);
            if (user == null) return Unauthorized("Сессия истекла. Войдите заново.");

            if (request.Login != null)
            {
                var login = NormalizeLogin(request.Login);
                if (!IsValidLogin(login, out var loginMessage)) return Microsoft.AspNetCore.Http.Results.BadRequest(new { message = loginMessage });
                if (await db.Users.AnyAsync(x => x.Login == login && x.Id != user.Id)) return Microsoft.AspNetCore.Http.Results.BadRequest(new { message = "Логин уже занят" });
                user.Login = login;
            }

            user.FirstName = (request.FirstName ?? user.FirstName).Trim();
            user.LastName = (request.LastName ?? user.LastName).Trim();
            if (request.PhoneNumber != null) user.PhoneNumber = string.IsNullOrWhiteSpace(request.PhoneNumber) ? null : request.PhoneNumber.Trim();
            if (request.ProfilePictureUrl != null) user.ProfilePictureUrl = string.IsNullOrWhiteSpace(request.ProfilePictureUrl) ? null : request.ProfilePictureUrl.Trim();
            if (request.AdditionalDataJson != null) user.AdditionalDataJson = string.IsNullOrWhiteSpace(request.AdditionalDataJson) ? null : request.AdditionalDataJson;
            await db.SaveChangesAsync();
            return Microsoft.AspNetCore.Http.Results.Ok(ToProfile(user, await RolesForUser(db, user)));
        });

        MapChangePasswordEndpoint(app);

        app.MapPost("/api/profile/change-email", async (ChangeEmailRequest request, HttpContext http, IdentityDbContext db, IConfiguration cfg) =>
        {
            if (RateLimitResult(http, await CheckAuthNetworkAsync(http, "password")) is { } networkLimited) return networkLimited;
            var user = await FindCurrentUserAsync(http, db, cfg);
            if (user == null) return Unauthorized("Сессия истекла. Войдите заново.");
            if (RateLimitResult(http, await CheckAuthAccountAsync(http, "password", user.Id)) is { } limited) return limited;
            if (!VerifyPassword(request.Password ?? string.Empty, user.PasswordSalt, user.PasswordHash)) return Microsoft.AspNetCore.Http.Results.BadRequest(new { message = "Неверный пароль" });
            var email = NormalizeOptionalEmail(request.NewEmail);
            if (!string.IsNullOrWhiteSpace(request.NewEmail) && string.IsNullOrWhiteSpace(email)) return Microsoft.AspNetCore.Http.Results.BadRequest(new { message = "Email указан в неверном формате" });
            if (!string.IsNullOrWhiteSpace(email) && await db.Users.AnyAsync(x => x.Email == email && x.Id != user.Id)) return Microsoft.AspNetCore.Http.Results.BadRequest(new { message = "Email уже занят" });
            user.Email = email;
            await db.SaveChangesAsync();
            return Microsoft.AspNetCore.Http.Results.Ok(ToProfile(user, await RolesForUser(db, user)));
        });

        app.MapPost("/api/profile/reveal-email", async (RevealEmailRequest request, HttpContext http, IdentityDbContext db, IConfiguration cfg) =>
        {
            if (RateLimitResult(http, await CheckAuthNetworkAsync(http, "password")) is { } networkLimited) return networkLimited;
            var user = await FindCurrentUserAsync(http, db, cfg);
            if (user == null) return Unauthorized("Сессия истекла. Войдите заново.");
            if (RateLimitResult(http, await CheckAuthAccountAsync(http, "password", user.Id)) is { } limited) return limited;
            if (!VerifyPassword(request.Password ?? string.Empty, user.PasswordSalt, user.PasswordHash)) return Microsoft.AspNetCore.Http.Results.BadRequest(new { message = "Неверный пароль" });
            return Microsoft.AspNetCore.Http.Results.Ok(new { email = user.Email, revealedAt = DateTimeOffset.UtcNow });
        });

        app.MapGet("/api/me/ui-settings", async (HttpContext http, IdentityDbContext db, IConfiguration cfg) =>
        {
            var userId = TaskForgeRequestSecurity.UserId(http, cfg);
            if (!userId.HasValue) return Unauthorized("Сессия истекла. Войдите заново.");
            var row = await LocalDatabaseRead.ReadAsync(db, cfg, token => db.UiSettings.AsNoTracking()
                .SingleOrDefaultAsync(x => x.UserId == userId.Value, token), http.RequestAborted);
            return Microsoft.AspNetCore.Http.Results.Text(row?.DataJson ?? DefaultUiSettingsJson(), "application/json");
        });

        app.MapPut("/api/me/ui-settings", async (JsonElement payload, HttpContext http, IdentityDbContext db, IConfiguration cfg) =>
        {
            var user = await FindCurrentUserAsync(http, db, cfg);
            if (user == null) return Unauthorized("Сессия истекла. Войдите заново.");
            var row = await db.UiSettings.FindAsync(user.Id);
            if (row == null)
            {
                row = new UserUiSettings { UserId = user.Id };
                db.UiSettings.Add(row);
            }
            row.DataJson = payload.GetRawText();
            row.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
            return Microsoft.AspNetCore.Http.Results.Text(row.DataJson, "application/json");
        });

        app.MapGet("/api/users/{userId:guid}/public-profile", async (Guid userId, IdentityDbContext db, IConfiguration cfg, IHttpClientFactory httpFactory, CancellationToken ct) =>
        {
            var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(x => x.Id == userId, ct);
            if (user == null) return Microsoft.AspNetCore.Http.Results.NotFound(new { message = "Профиль не найден" });

            var extra = ReadPublicProfileExtra(user.AdditionalDataJson);
            if (!extra.PublicProfileEnabled) return Microsoft.AspNetCore.Http.Results.NotFound(new { message = "Профиль не найден" });

            var insightsRequest = extra.ShowStats
                ? FetchPublicStatisticsAsync(userId, cfg, httpFactory, ct, app.Logger)
                : Task.FromResult(((UserPublicStatisticsDto?)null, true));
            var statsResult = extra.ShowStats
                ? await FetchUserActivitySummaryAsync(userId, cfg, httpFactory, ct, app.Logger)
                : (ActivitySummaryDto.Empty, true);
            var stats = statsResult.Item1;
            var statsReliable = statsResult.Item2;
            var publicStats = await insightsRequest;
            return Microsoft.AspNetCore.Http.Results.Ok(new
            {
                user.Id,
                login = UserLoginOrFallback(user),
                user.FirstName,
                user.LastName,
                avatarUrl = user.ProfilePictureUrl,
                profilePictureUrl = user.ProfilePictureUrl,
                displayName = PublicDisplayName(user),
                user.AccountType,
                isAi = string.Equals(user.AccountType, "ai", StringComparison.OrdinalIgnoreCase),
                user.CreatedAt,
                bio = extra.ShowBio ? extra.Bio : null,
                bioVisible = extra.ShowBio,
                location = extra.ShowLocation ? extra.Location : null,
                locationVisible = extra.ShowLocation,
                education = extra.ShowEducation ? extra.Education : null,
                educationVisible = extra.ShowEducation,
                github = extra.ShowGithub ? extra.Github : null,
                telegram = extra.ShowTelegram ? extra.Telegram : null,
                website = extra.ShowWebsite ? extra.Website : null,
                linksVisible = extra.ShowGithub || extra.ShowTelegram || extra.ShowWebsite,
                skills = extra.ShowSkills ? extra.Skills : Array.Empty<string>(),
                skillsVisible = extra.ShowSkills,
                showInLeaderboard = extra.ShowInLeaderboard,
                statsVisible = extra.ShowStats,
                statsReliable = !extra.ShowStats || statsReliable,
                insightsReliable = !extra.ShowStats || publicStats.Item2,
                insights = extra.ShowStats ? publicStats.Item1 : null,
                solvedAssignments = extra.ShowStats && statsReliable ? stats.SolvedAssignments : (int?)null,
                totalAttempts = extra.ShowStats && statsReliable ? stats.TotalAttempts : (int?)null,
                codeSolutions = extra.ShowStats && statsReliable ? stats.CodeSolutions : (int?)null,
                sqlSolutions = extra.ShowStats && statsReliable ? stats.SqlSolutions : (int?)null,
                imageSolutions = extra.ShowStats && statsReliable ? stats.ImageSolutions : (int?)null,
                testAttempts = extra.ShowStats && statsReliable ? stats.TestAttempts : (int?)null,
                mathAttempts = extra.ShowStats && statsReliable ? stats.MathAttempts : (int?)null,
                score = extra.ShowStats && publicStats.Item2 ? publicStats.Item1?.Rating : (int?)null,
                rating = extra.ShowStats && publicStats.Item2 ? publicStats.Item1?.Rating : (int?)null,
                totalScore = extra.ShowStats && publicStats.Item2 ? publicStats.Item1?.Rating : (int?)null
            });
        });

        return app;
    }
}
