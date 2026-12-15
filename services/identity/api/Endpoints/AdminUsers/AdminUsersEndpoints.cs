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
    private static WebApplication MapAdminUsersEndpoints(WebApplication app)
    {
        // A separate paged directory preserves the existing lightweight lookup contracts.
        app.MapGet("/api/admin/users/page", (IdentityDbContext db, IConfiguration cfg, IHttpClientFactory clients,
            ILoggerFactory logs, string? query, string? role, string? accountType, string? status,
            bool linkedOnly = false, string? sortBy = "createdAt", string? sortDir = "desc", int skip = 0, int take = 50,
            CancellationToken ct = default) =>
            TaskForge.Identity.Api.Services.AdminDirectory.AdminDirectoryService.LoadAsync(db, cfg, clients,
                logs.CreateLogger("AdminDirectory"), query, role, accountType, status, linkedOnly, sortBy, sortDir, skip, take, ct));

        app.MapGet("/api/admin/solution-users", async (IdentityDbContext db, string? q, int take = 50) =>
        {
            var rows = await SearchUsersAsync(db, q, null, false, "login", "asc", System.Math.Clamp(take, 1, 200));
            return Microsoft.AspNetCore.Http.Results.Ok(rows.Select(u => ToAdminUserDto(u)).ToList());
        });

        app.MapGet("/api/admin/users/{userId:guid}", async (Guid userId, IdentityDbContext db, CancellationToken ct) =>
        {
            var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(x => x.Id == userId, ct);
            if (user == null) return Microsoft.AspNetCore.Http.Results.NotFound(new { message = "Пользователь не найден.", code = "USER_NOT_FOUND" });
            var roles = await db.UserFeatureRoles.AsNoTracking().Where(x => x.UserId == userId).Select(x => x.Code).ToListAsync(ct);
            var block = await db.BlockedAccounts.AsNoTracking().FirstOrDefaultAsync(x => x.UserId == userId, ct);
            return Microsoft.AspNetCore.Http.Results.Ok(ToAdminUserDto(user, roles, block));
        });

        app.MapGet("/api/admin/users", async (
            IdentityDbContext db,
            string? query,
            string? q,
            string? role,
            string? accountType,
            bool linkedOnly = false,
            string? accountStatus = null,
            bool includeInactive = false,
            string? sortBy = "createdAt",
            string? sortDir = "desc",
            int take = 300,
            CancellationToken ct = default) =>
        {
            take = System.Math.Clamp(take, 1, 500);
            if (!string.IsNullOrWhiteSpace(accountType))
            {
                if (!TryNormalizeAccountType(accountType, out var normalizedAccountType))
                {
                    return Microsoft.AspNetCore.Http.Results.BadRequest(new
                    {
                        message = "accountType должен быть human или ai.",
                        code = "INVALID_ACCOUNT_TYPE"
                    });
                }

                accountType = normalizedAccountType;
            }
            var rows = await SearchUsersAsync(db, query ?? q, role, linkedOnly, sortBy, sortDir, take, includeInactive, accountStatus, accountType);
            var total = await CountUsersAsync(db, query ?? q, role, linkedOnly, includeInactive, accountStatus, accountType);
            var ids = rows.Select(x => x.Id).ToArray();
            var blocks = ids.Length == 0
                ? new Dictionary<Guid, BlockedAccount>()
                : await db.BlockedAccounts.AsNoTracking()
                    .Where(x => ids.Contains(x.UserId))
                    .ToDictionaryAsync(x => x.UserId, ct);
            var now = DateTimeOffset.UtcNow;
            var items = rows.Select(user =>
            {
                blocks.TryGetValue(user.Id, out var block);
                return ToAdminUserDto(user, null, block);
            }).ToList();

            return Microsoft.AspNetCore.Http.Results.Ok(new
            {
                items,
                stats = new
                {
                    total,
                    shown = rows.Count,
                    admins = rows.Count(x => string.Equals(x.Role, "Admin", StringComparison.OrdinalIgnoreCase) || string.Equals(x.Role, "SuperAdmin", StringComparison.OrdinalIgnoreCase)),
                    aiAccounts = rows.Count(x => string.Equals(x.AccountType, "ai", StringComparison.OrdinalIgnoreCase)),
                    humanAccounts = rows.Count(x => !string.Equals(x.AccountType, "ai", StringComparison.OrdinalIgnoreCase)),
                    telegramLinked = rows.Count(x => x.TelegramChatId.HasValue),
                    blocked = rows.Count(x => blocks.TryGetValue(x.Id, out var block) && (!block.ExpiresAtUtc.HasValue || block.ExpiresAtUtc > now)),
                    active = rows.Count(x => string.Equals(x.AccountStatus, "active", StringComparison.OrdinalIgnoreCase)),
                    merged = rows.Count(x => string.Equals(x.AccountStatus, "merged", StringComparison.OrdinalIgnoreCase)),
                    deleted = rows.Count(x => string.Equals(x.AccountStatus, "deleted", StringComparison.OrdinalIgnoreCase))
                }
            });
        });

        app.MapPut("/api/admin/users/{userId:guid}", async (Guid userId, HttpContext http, AdminUserUpdateRequest request, IdentityDbContext db, CancellationToken ct) =>
        {
            var user = await db.Users.FirstOrDefaultAsync(x => x.Id == userId, ct);
            if (user == null) return Microsoft.AspNetCore.Http.Results.NotFound(new { message = "Пользователь не найден.", code = "USER_NOT_FOUND" });
            if (!string.Equals(user.AccountStatus, "active", StringComparison.OrdinalIgnoreCase))
                return Microsoft.AspNetCore.Http.Results.Conflict(new { message = "Удалённый или объединённый аккаунт нельзя редактировать.", code = "ACCOUNT_NOT_ACTIVE" });
            if (!string.IsNullOrWhiteSpace(request.Login))
            {
                var login = NormalizeLogin(request.Login);
                if (!IsValidLogin(login, out var loginMessage)) return Microsoft.AspNetCore.Http.Results.BadRequest(new { message = loginMessage });
                if (await db.Users.AnyAsync(x => x.Login == login && x.Id != user.Id, ct)) return Microsoft.AspNetCore.Http.Results.BadRequest(new { message = "Логин уже занят" });
                user.Login = login;
            }
            if (request.Email != null)
            {
                var email = NormalizeOptionalEmail(request.Email);
                if (!string.IsNullOrWhiteSpace(request.Email) && string.IsNullOrWhiteSpace(email)) return Microsoft.AspNetCore.Http.Results.BadRequest(new { message = "Email указан в неверном формате" });
                if (!string.IsNullOrWhiteSpace(email) && await db.Users.AnyAsync(x => x.Email == email && x.Id != user.Id, ct)) return Microsoft.AspNetCore.Http.Results.BadRequest(new { message = "Email уже занят" });
                user.Email = email;
            }
            if (request.FirstName != null) user.FirstName = request.FirstName.Trim();
            if (request.LastName != null) user.LastName = request.LastName.Trim();
            if (request.PhoneNumber != null) user.PhoneNumber = string.IsNullOrWhiteSpace(request.PhoneNumber) ? null : request.PhoneNumber.Trim();
            if (request.ProfilePictureUrl != null) user.ProfilePictureUrl = string.IsNullOrWhiteSpace(request.ProfilePictureUrl) ? null : request.ProfilePictureUrl.Trim();
            if (request.Bio != null)
            {
                if (request.Bio.Length > 4000)
                    return Microsoft.AspNetCore.Http.Results.BadRequest(new { message = "Описание профиля не может быть длиннее 4000 символов.", code = "BIO_TOO_LONG" });
                user.AdditionalDataJson = UpdatePublicProfileBio(user.AdditionalDataJson, request.Bio);
            }
            if (!string.IsNullOrWhiteSpace(request.Role))
            {
                var nextRoleCode = NormalizeRole(request.Role);
                if (!string.Equals(user.Role, nextRoleCode, StringComparison.OrdinalIgnoreCase))
                {
                    var actorRole = await ActorRoleAsync(db, http.User, ct);
                    var currentRole = await db.FeatureRoles.AsNoTracking().FirstOrDefaultAsync(x => x.Code == user.Role, ct);
                    var nextRole = await db.FeatureRoles.AsNoTracking().FirstOrDefaultAsync(x => x.Code == nextRoleCode && x.IsActive, ct);
                    if (currentRole == null || nextRole == null || !CanChangePrimaryRole(actorRole, currentRole, nextRole))
                    {
                        return Microsoft.AspNetCore.Http.Results.Json(
                            new { message = "Можно назначать и снимать только базовые роли, стоящие строго ниже вашей.", code = "ROLE_HIERARCHY_FORBIDDEN" },
                            statusCode: StatusCodes.Status403Forbidden);
                    }
                    user.Role = nextRole.Code;
                }
            }
            if (request.AccountType != null)
            {
                if (!TryNormalizeAccountType(request.AccountType, out var accountType)) return Microsoft.AspNetCore.Http.Results.BadRequest(new { message = "accountType должен быть human или ai.", code = "INVALID_ACCOUNT_TYPE" });
                user.AccountType = accountType;
            }
            await db.SaveChangesAsync(ct);
            var roles = await db.UserFeatureRoles.AsNoTracking().Where(x => x.UserId == userId).Select(x => x.Code).ToListAsync(ct);
            var block = await db.BlockedAccounts.AsNoTracking().FirstOrDefaultAsync(x => x.UserId == userId, ct);
            return Microsoft.AspNetCore.Http.Results.Ok(ToAdminUserDto(user, roles, block));
        });

        app.MapDelete("/api/admin/users/{userId:guid}/telegram-link", async (
            Guid userId,
            IdentityDbContext db,
            IDistributedCache cache,
            TaskForge.Identity.Api.Services.Security.PasswordRecoveryState recovery, IConfiguration cfg,
            CancellationToken ct) =>
        {
            var user = await db.Users.FirstOrDefaultAsync(x => x.Id == userId, ct);
            if (user == null) return Microsoft.AspNetCore.Http.Results.NotFound(new { message = "Пользователь не найден.", code = "USER_NOT_FOUND" });
            if (!string.Equals(user.AccountStatus, "active", StringComparison.OrdinalIgnoreCase))
                return Microsoft.AspNetCore.Http.Results.Conflict(new { message = "Интеграции неактивного аккаунта уже недоступны.", code = "ACCOUNT_NOT_ACTIVE" });

            user.TelegramChatId = null;
            user.TelegramUsername = null;
            user.TelegramLinkedAtUtc = null;
            if (string.Equals(user.PrimaryMessenger, "telegram", StringComparison.OrdinalIgnoreCase))
                user.PrimaryMessenger = user.DiscordUserId == null ? null : "discord";
            await db.TelegramLinkCodes.Where(x => x.UserId == userId).ExecuteDeleteAsync(ct);
            await db.SaveChangesAsync(ct);
            if (cfg.GetValue("Cluster:NodeLocalRedis", false)) await recovery.RemoveAsync(PasswordRecoveryUserChallengeKey(userId), ct);
            else await TaskForgeLatency.MeasureAsync("cache", "remove", () => cache.RemoveAsync(PasswordRecoveryUserChallengeKey(userId), ct));

            var roles = await db.UserFeatureRoles.AsNoTracking().Where(x => x.UserId == userId).Select(x => x.Code).ToListAsync(ct);
            var block = await db.BlockedAccounts.AsNoTracking().FirstOrDefaultAsync(x => x.UserId == userId, ct);
            return Microsoft.AspNetCore.Http.Results.Ok(ToAdminUserDto(user, roles, block));
        });

        app.MapDelete("/api/admin/users/{userId:guid}", (Guid userId) =>
            Microsoft.AspNetCore.Http.Results.Conflict(new
            {
                message = "Прямое удаление отключено: используйте безопасную операцию жизненного цикла аккаунта.",
                code = "ACCOUNT_LIFECYCLE_REQUIRED",
                userId
            }));

        return app;
    }
}
