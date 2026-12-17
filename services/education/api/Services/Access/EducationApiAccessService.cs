using TaskForge.Database;
using Npgsql;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using TaskForge.Education.Api.Data;
using TaskForge.Education.Api.Domain;
using TaskForge.Education.Api.Contracts;
using static TaskForge.Education.Api.Services.Serialization.EducationApiSerializationService;

namespace TaskForge.Education.Api.Services.Access;

internal static class EducationApiAccessService
{
    internal static async Task<EducationAccessContext> ResolveAccessContext(HttpContext http, IConfiguration cfg, EducationDbContext db, CancellationToken ct,
        IReadOnlyList<Course>? catalogRows = null, IReadOnlyList<Guid>? catalogGroups = null, bool displayOnly = false)
    {
        var principal = http.User?.Identity?.IsAuthenticated == true ? http.User : TaskForgeRequestSecurity.ValidateUser(http, cfg);
        var isAuthor = principal is not null && TaskForgeRequestSecurity.HasAnyRole(principal, "Admin", "Editor", "LearningEditor", "SuperAdmin");
        var isSuperAdmin = principal is not null && TaskForgeRequestSecurity.HasAnyRole(principal, "SuperAdmin");
        var userId = TaskForgeRequestSecurity.UserId(http, cfg);
        var groupIds = catalogGroups ?? (userId.HasValue
            ? await LocalDatabaseRead.ReadAsync(db, cfg, token => db.GroupMembers.AsNoTracking().Where(x => x.UserId == userId.Value).Select(x => x.GroupId).ToListAsync(token), ct, displayOnly)
            : new List<Guid>());

        var roleRank = isSuperAdmin ? 1000
            : principal is not null && TaskForgeRequestSecurity.HasAnyRole(principal, "Admin") ? 800
            : principal is not null && TaskForgeRequestSecurity.HasAnyRole(principal, "Editor", "LearningEditor") ? 400
            : 0;

        var userRanks = new Dictionary<Guid, int>();
        if (isAuthor && userId.HasValue)
        {
            var ownerJsonRows = catalogRows is not null
                ? catalogRows.Select(x => x.OwnerIdsJson).ToList()
                : await LocalDatabaseRead.ReadAsync(db, cfg, token => db.Courses.AsNoTracking().Select(x => x.OwnerIdsJson).ToListAsync(token), ct, displayOnly);
            var ids = ownerJsonRows.SelectMany(DeserializeIds).Append(userId.Value).Where(x => x != Guid.Empty).Distinct().Take(2000).ToArray();
            var levels = await LoadUserAccessLevelsAsync(ids, http.RequestServices.GetRequiredService<IHttpClientFactory>(), cfg, ct, displayOnly);
            userRanks = levels.ToDictionary(x => x.UserId, x => x.EffectiveRank);
            if (levels.FirstOrDefault(x => x.UserId == userId.Value) is { } actor)
            {
                roleRank = actor.EffectiveRank;
                isSuperAdmin = actor.IsSuperAdmin;
                isAuthor = actor.CanAuthorCourses;
            }
        }

        return new EducationAccessContext(userId, isAuthor, false, groupIds.ToHashSet(), roleRank, isSuperAdmin, userRanks);
    }

    internal static async Task<List<UserAccessLevelDto>> LoadUserAccessLevelsAsync(IEnumerable<Guid> userIds, IHttpClientFactory clients, IConfiguration cfg, CancellationToken ct, bool displayOnly = false)
    {
        var ids = userIds.Where(x => x != Guid.Empty).Distinct().Take(2000).ToArray();
        if (ids.Length == 0) return new List<UserAccessLevelDto>();
        // Course and group display requests use the replicated local Identity
        // database directly. This data is only a display projection; write
        // authorization below still asks the owning Identity API for a fresh
        // decision. The database role is granted SELECT on only the role fields.
        if (displayOnly && cfg.GetValue("Database:LocalIdentityReadEnabled", false))
        {
            try
            {
                return await TaskForgeLatency.MeasureAsync("db.display", "local-postgres-identity",
                    () => ReadLocalUserAccessLevelsAsync(ids, cfg, ct));
            }
            catch
            {
                // Preserve display-only fail-closed behavior if the optional
                // local projection is unavailable. Never fall back to a remote API.
                return new List<UserAccessLevelDto>();
            }
        }
        try
        {
            var baseUrl = (cfg["Services:IdentityApi"] ?? cfg["ServiceUrls:IdentityApi"] ?? "http://identity-api:8080").TrimEnd('/');
            using var msg = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/internal/users/access-levels{(displayOnly ? "?displayOnly=true" : "")}")
            {
                Content = JsonContent.Create(new { userIds = ids })
            };
            var key = cfg["InternalApi:Key"] ?? cfg["TaskForgeInternalApi:ApiKey"] ?? cfg["TaskForge:InternalKey"] ?? Environment.GetEnvironmentVariable("TASKFORGE_INTERNAL_KEY");
            if (!string.IsNullOrWhiteSpace(key)) msg.Headers.TryAddWithoutValidation("X-Internal-Key", key);
            using var response = await TaskForgeLatency.MeasureAsync("http.send", "send", () => clients.CreateClient().SendAsync(msg, ct));
            if (!response.IsSuccessStatusCode) return new List<UserAccessLevelDto>();
            return await TaskForgeLatency.MeasureAsync("http.read", "content", () => response.Content.ReadFromJsonAsync<List<UserAccessLevelDto>>(cancellationToken: ct)) ?? new List<UserAccessLevelDto>();
        }
        catch
        {
            return new List<UserAccessLevelDto>();
        }
    }

    private static async Task<List<UserAccessLevelDto>> ReadLocalUserAccessLevelsAsync(Guid[] ids, IConfiguration cfg, CancellationToken ct)
    {
        var connectionString = cfg.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("DefaultConnection is not configured.");
        var localIdentityConnection = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Database = cfg["Database:IdentityDatabase"] ?? "taskforge_k3s_identity"
        };
        var localHost = cfg["Database:LocalHost"];
        if (cfg.GetValue("Database:RequirePgEdge", false))
        {
            if (string.IsNullOrWhiteSpace(localHost))
                throw new InvalidOperationException("Database:LocalHost is required for the local Identity projection.");
            localIdentityConnection.Host = localHost;
        }
        await using var connection = new NpgsqlConnection(localIdentityConnection.ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT 0 AS kind, u."Id" AS user_id, u."Role" AS code, NULL::integer AS rank
              FROM "Users" u WHERE u."Id" = ANY (@user_ids)
            UNION ALL
            SELECT 1, r."UserId", r."Code", NULL::integer
              FROM "UserFeatureRoles" r WHERE r."UserId" = ANY (@user_ids)
            UNION ALL
            SELECT 2, NULL::uuid, r."Code", r."Rank"
              FROM "FeatureRoles" r WHERE r."IsActive" = TRUE
            """;
        command.Parameters.AddWithValue("user_ids", ids);

        var users = new Dictionary<Guid, (string? PrimaryRole, List<string> Roles)>();
        var ranks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var kind = reader.GetInt32(0);
            if (kind == 2)
            {
                var code = NormalizeRoleCode(reader.GetString(2));
                if (!string.IsNullOrWhiteSpace(code) && !reader.IsDBNull(3)) ranks[code] = reader.GetInt32(3);
                continue;
            }

            if (reader.IsDBNull(1)) continue;
            var userId = reader.GetGuid(1);
            var codeValue = NormalizeRoleCode(reader.GetString(2));
            if (!users.TryGetValue(userId, out var user))
            {
                user = (null, new List<string>());
                users[userId] = user;
            }
            if (kind == 0)
            {
                var primaryRole = NormalizePrimaryRole(codeValue);
                user.PrimaryRole = primaryRole;
                user.Roles.Add(primaryRole);
            }
            else if (!string.IsNullOrWhiteSpace(codeValue))
            {
                user.Roles.Add(codeValue);
            }
            users[userId] = user;
        }

        return users.Where(pair => pair.Value.PrimaryRole is not null).Select(pair =>
        {
            var (primaryRole, assigned) = pair.Value;
            var primary = primaryRole!;
            var roles = assigned.Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (roles.Contains("SuperAdmin", StringComparer.OrdinalIgnoreCase) &&
                !roles.Contains("Admin", StringComparer.OrdinalIgnoreCase)) roles.Add("Admin");
            var rank = roles.Select(role => ranks.GetValueOrDefault(role, 0)).DefaultIfEmpty(0).Max();
            var superAdmin = roles.Contains("SuperAdmin", StringComparer.OrdinalIgnoreCase);
            var canAuthor = superAdmin || roles.Any(role => role is "Admin" or "Editor" or "LearningEditor");
            return new UserAccessLevelDto(pair.Key, primary, roles.ToArray(), rank, superAdmin, canAuthor);
        }).ToList();
    }

    private static string NormalizePrimaryRole(string? role) => role switch
    {
        "SuperAdmin" => "SuperAdmin",
        "Admin" => "Admin",
        "Editor" => "Editor",
        "LearningEditor" => "LearningEditor",
        "Minecraft" => "Minecraft",
        _ => "User"
    };

    private static string NormalizeRoleCode(string? role) => (role ?? string.Empty).Trim() switch
    {
        "superadmin" or "super-admin" or "SuperAdmin" => "SuperAdmin",
        "admin" or "Admin" => "Admin",
        "editor" or "Editor" => "Editor",
        "learning-editor" or "LearningEditor" => "LearningEditor",
        "minecraft" or "Minecraft" => "Minecraft",
        var value => value
    };

    internal static EducationAccessContext BuildInternalAccess(Guid userId, IReadOnlyCollection<Guid> groupIds, IReadOnlyCollection<UserAccessLevelDto> levels, bool bypassStudentVisibility = false)
    {
        var actor = levels.FirstOrDefault(x => x.UserId == userId);
        var ranks = levels.ToDictionary(x => x.UserId, x => x.EffectiveRank);
        return new EducationAccessContext(
            userId,
            actor?.CanAuthorCourses == true,
            bypassStudentVisibility,
            groupIds.ToHashSet(),
            actor?.EffectiveRank ?? 0,
            actor?.IsSuperAdmin == true,
            ranks);
    }
}
