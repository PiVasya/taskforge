using System.Net.Http.Json;
using HttpResults = Microsoft.AspNetCore.Http.Results;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TaskForge.Identity.Api.Data;
using TaskForge.Identity.Api.Domain;
using static TaskForge.Identity.Api.Services.Common.IdentityApiCommonService;

namespace TaskForge.Identity.Api.Services.AdminDirectory;

// Identity owns accounts. Read compact projections from their respective owners,
// never ask Minecraft to calculate balances or load another service's DB.
internal static class AdminDirectoryService
{
    internal sealed record Link(Guid LinkId, string? PlayerName, string? PlayerUuid, DateTimeOffset LinkedAtUtc);
    internal sealed record LinkGroup(Guid UserId, Link[] Links);
    internal sealed record LinkSnapshot(LinkGroup[] Items);
    internal sealed record Rating(Guid UserId, int TotalScore, int SolvedCount);
    internal sealed record RatingSnapshot(bool Ready, Rating[] Items);
    internal sealed record Candidate(Guid Id, bool TelegramLinked);
    internal static readonly string[] SortFields = ["createdAt", "lastLoginAt", "fullName", "login", "email", "role", "accountType", "minecraftNick", "telegramUsername", "minecraftLinkedAt", "telegramLinkedAt", "totalSolved", "rating", "linked", "blocked"];

    internal static async Task<IResult> LoadAsync(IdentityDbContext db, IConfiguration cfg, IHttpClientFactory factory,
        ILogger logger, string? query, string? role, string? accountType, string? status, bool linkedOnly,
        string? sortBy, string? sortDir, int skip, int take, CancellationToken ct)
    {
        take = System.Math.Clamp(take, 1, 100);
        skip = System.Math.Max(0, skip);
        var field = sortBy ?? "createdAt";
        var descending = !string.Equals(sortDir, "asc", StringComparison.OrdinalIgnoreCase);
        var state = (status ?? "active").Trim().ToLowerInvariant();
        if (state == "all") state = "";
        var type = (accountType ?? "").Trim().ToLowerInvariant();
        var text = (query ?? "").Trim().ToLowerInvariant();
        if (!SortFields.Contains(field) || state is not ("" or "active" or "blocked" or "merged" or "deleted") ||
            type is not ("" or "human" or "ai") || text.Length > 256)
            return HttpResults.BadRequest(new { code = "INVALID_DIRECTORY_FILTER", message = "Некорректные фильтры пользователей." });

        var minecraftEnabled = cfg.GetValue("AdminDirectory:MinecraftEnabled", true);
        var ratingSort = field is "rating" or "totalSolved";
        // Both external requests can run concurrently; EF operations use one DbContext sequentially.
        var linksTask = minecraftEnabled
            ? ReadAsync<LinkSnapshot>(factory, cfg, "MinecraftApi", "http://minecraft-api:8080", "/api/internal/account-intelligence/minecraft-snapshot", null, logger, ct)
            : Task.FromResult<LinkSnapshot?>(new LinkSnapshot([]));
        var allRatingsTask = ratingSort
            ? ReadRatingsAsync(factory, cfg, null, logger, ct)
            : Task.FromResult<RatingSnapshot?>(null);

        var linksSnapshot = await linksTask;
        var linksReady = linksSnapshot != null;
        var linkGroups = (linksSnapshot?.Items ?? []).ToDictionary(x => x.UserId,
            x => x.Links.OrderByDescending(y => y.LinkedAtUtc).ThenBy(y => y.LinkId).ToArray());
        var minecraftIds = linkGroups.Keys.ToArray();
        var warnings = new List<string>();
        if (!linksReady)
        {
            // Never silently omit accounts from an integration-dependent filter.
            if (linkedOnly || field is "minecraftNick" or "minecraftLinkedAt" or "linked")
                return HttpResults.Json(new { code = "MINECRAFT_DIRECTORY_UNAVAILABLE", message = "Minecraft-привязки временно недоступны. Повторите запрос." }, statusCode: 503);
            warnings.Add("Minecraft-привязки недоступны; поиск по Minecraft временно не выполняется.");
        }

        var allRatings = await allRatingsTask;
        if (ratingSort && allRatings?.Ready != true)
            return HttpResults.Json(new { code = "RATING_DIRECTORY_UNAVAILABLE", message = "Рейтинг временно недоступен или пересчитывается." }, statusCode: 503);

        var now = DateTimeOffset.UtcNow;
        var activeBlocks = db.BlockedAccounts.AsNoTracking().Where(b => b.ExpiresAtUtc == null || b.ExpiresAtUtc > now).Select(b => b.UserId);
        var users = db.Users.AsNoTracking();
        var filtered = Filter(users, activeBlocks, text, role, type, state, linkedOnly, minecraftIds, SearchMinecraft(linkGroups, text));
        var total = await filtered.CountAsync(ct);
        var statistics = await users.GroupBy(_ => 1).Select(g => new
        {
            total = g.Count(),
            active = g.Count(x => x.AccountStatus == "active" && !activeBlocks.Contains(x.Id)),
            blocked = g.Count(x => activeBlocks.Contains(x.Id)),
            linked = g.Count(x => x.TelegramChatId.HasValue || minecraftIds.Contains(x.Id)),
            ai = g.Count(x => x.AccountType == "ai")
        }).SingleOrDefaultAsync(ct);
        var roles = await users.Select(x => x.Role).Distinct().OrderBy(x => x).ToArrayAsync(ct);
        var ratingById = (allRatings?.Items ?? []).ToDictionary(x => x.UserId);
        List<IdentityUser> page;
        if (field is "rating" or "totalSolved" or "minecraftNick" or "minecraftLinkedAt")
        {
            // Cross-database sorting must compare the complete filtered population,
            // not just a page. Only UUIDs (no account records) are materialized here.
            var candidates = await filtered.Select(x => new Candidate(x.Id, x.TelegramChatId.HasValue)).ToListAsync(ct);
            var pageIds = ExternalOrder(candidates, linkGroups, ratingById, field, descending).Skip(skip).Take(take).Select(x => x.Id).ToArray();
            var rows = await users.Where(x => pageIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, ct);
            page = pageIds.Where(rows.ContainsKey).Select(id => rows[id]).ToList();
        }
        else
        {
            page = await Order(filtered, activeBlocks, minecraftIds, field, descending).Skip(skip).Take(take).ToListAsync(ct);
        }

        var ids = page.Select(x => x.Id).ToArray();
        if (!ratingSort)
        {
            var ratings = ids.Length == 0 ? new RatingSnapshot(true, []) : await ReadRatingsAsync(factory, cfg, ids, logger, ct);
            allRatings = ratings;
            ratingById = (ratings?.Items ?? []).ToDictionary(x => x.UserId);
        }
        var ratingReady = allRatings?.Ready == true;
        if (!ratingReady) warnings.Add("Рейтинг и число решённых заданий временно недоступны или пересчитываются.");
        var blockedIds = (await activeBlocks.Where(id => ids.Contains(id)).ToArrayAsync(ct)).ToHashSet();
        var items = page.Select(u =>
        {
            ratingById.TryGetValue(u.Id, out var rating);
            return new
            {
                u.Id, login = UserLoginOrFallback(u), u.Email, u.FirstName, u.LastName, fullName = DisplayName(u),
                u.Role, u.AccountType, u.AccountStatus, u.MergedIntoUserId, u.CreatedAt, u.LastLoginAt,
                blocked = blockedIds.Contains(u.Id), telegramLinked = u.TelegramChatId.HasValue,
                u.TelegramUsername, u.TelegramLinkedAtUtc,
                score = ratingReady ? (int?)(rating?.TotalScore ?? 0) : null,
                solvedCount = ratingReady ? (int?)(rating?.SolvedCount ?? 0) : null,
                minecraftLinks = linksReady ? (linkGroups.GetValueOrDefault(u.Id) ?? []).Select(x => new
                { id = x.LinkId, nick = x.PlayerName, uuid = x.PlayerUuid, x.LinkedAtUtc }).ToArray() : null
            };
        }).ToArray();
        return HttpResults.Ok(new
        {
            items, total, skip, take, roles, warnings,
            stats = new { total = statistics?.total ?? 0, active = statistics?.active ?? 0, blocked = statistics?.blocked ?? 0,
                linked = linksReady ? statistics?.linked ?? 0 : (int?)null, ai = statistics?.ai ?? 0 }
        });
    }

    internal static Guid[] SearchMinecraft(IReadOnlyDictionary<Guid, Link[]> links, string text)
        => string.IsNullOrEmpty(text) ? [] : links.Where(g => g.Value.Any(l =>
            (l.PlayerName ?? "").Contains(text, StringComparison.OrdinalIgnoreCase) ||
            (l.PlayerUuid ?? "").Contains(text, StringComparison.OrdinalIgnoreCase))).Select(g => g.Key).ToArray();

    internal static IQueryable<IdentityUser> Filter(IQueryable<IdentityUser> users, IQueryable<Guid> blocks,
        string text, string? role, string type, string state, bool linkedOnly, Guid[] minecraftIds, Guid[] minecraftMatches)
    {
        if (!string.IsNullOrWhiteSpace(role)) users = users.Where(x => x.Role == role.Trim());
        if (type.Length > 0) users = users.Where(x => x.AccountType == type);
        users = state switch
        {
            "active" => users.Where(x => x.AccountStatus == "active" && !blocks.Contains(x.Id)),
            "blocked" => users.Where(x => blocks.Contains(x.Id)),
            "merged" or "deleted" => users.Where(x => x.AccountStatus == state),
            _ => users
        };
        if (linkedOnly) users = users.Where(x => x.TelegramChatId.HasValue || minecraftIds.Contains(x.Id));
        if (text.Length != 0)
        {
            var telegram = text.TrimStart('@');
            users = users.Where(x => (x.Login ?? "").ToLower().Contains(text) || (x.Email ?? "").ToLower().Contains(text) ||
                (x.FirstName + " " + x.LastName).ToLower().Contains(text) || (x.LastName + " " + x.FirstName).ToLower().Contains(text) ||
                (telegram != "" && (x.TelegramUsername ?? "").ToLower().Contains(telegram)) ||
                (x.TelegramChatId.HasValue && x.TelegramChatId.Value.ToString().Contains(text)) ||
                x.AccountType.ToLower().Contains(text) || x.Id.ToString().Contains(text) || minecraftMatches.Contains(x.Id));
        }
        return users;
    }

    internal static IOrderedQueryable<IdentityUser> Order(IQueryable<IdentityUser> users, IQueryable<Guid> blocks,
        Guid[] minecraftIds, string field, bool desc)
    {
        IOrderedQueryable<IdentityUser> ordered = field switch
        {
            "login" => desc ? users.OrderByDescending(x => (x.Login ?? x.Email ?? "").ToLower()) : users.OrderBy(x => (x.Login ?? x.Email ?? "").ToLower()),
            "email" => desc ? users.OrderByDescending(x => (x.Email ?? "").ToLower()) : users.OrderBy(x => (x.Email ?? "").ToLower()),
            "fullName" => desc ? users.OrderByDescending(x => (x.FirstName + " " + x.LastName).Trim().ToLower()) : users.OrderBy(x => (x.FirstName + " " + x.LastName).Trim().ToLower()),
            "role" => desc ? users.OrderByDescending(x => x.Role) : users.OrderBy(x => x.Role),
            "accountType" => desc ? users.OrderByDescending(x => x.AccountType) : users.OrderBy(x => x.AccountType),
            "lastLoginAt" => desc ? users.OrderByDescending(x => x.LastLoginAt ?? DateTimeOffset.MinValue) : users.OrderBy(x => x.LastLoginAt ?? DateTimeOffset.MinValue),
            "telegramUsername" => desc ? users.OrderByDescending(x => (x.TelegramUsername ?? "").ToLower()) : users.OrderBy(x => (x.TelegramUsername ?? "").ToLower()),
            "telegramLinkedAt" => desc ? users.OrderByDescending(x => x.TelegramLinkedAtUtc ?? DateTimeOffset.MinValue) : users.OrderBy(x => x.TelegramLinkedAtUtc ?? DateTimeOffset.MinValue),
            "linked" => desc ? users.OrderByDescending(x => (x.TelegramChatId.HasValue ? 1 : 0) + (minecraftIds.Contains(x.Id) ? 1 : 0)) : users.OrderBy(x => (x.TelegramChatId.HasValue ? 1 : 0) + (minecraftIds.Contains(x.Id) ? 1 : 0)),
            "blocked" => desc ? users.OrderByDescending(x => blocks.Contains(x.Id)) : users.OrderBy(x => blocks.Contains(x.Id)),
            _ => desc ? users.OrderByDescending(x => x.CreatedAt) : users.OrderBy(x => x.CreatedAt)
        };
        return ordered.ThenBy(x => x.Id);
    }

    internal static IOrderedEnumerable<Candidate> ExternalOrder(IEnumerable<Candidate> users, IReadOnlyDictionary<Guid, Link[]> links,
        IReadOnlyDictionary<Guid, Rating> ratings, string field, bool desc)
    {
        // Missing projection entries mean zero/no link only when that projection is healthy.
        IOrderedEnumerable<Candidate> ordered = field switch
        {
            "rating" => Sort(x => ratings.GetValueOrDefault(x.Id)?.TotalScore ?? 0),
            "totalSolved" => Sort(x => ratings.GetValueOrDefault(x.Id)?.SolvedCount ?? 0),
            "minecraftLinkedAt" => Sort(x => links.GetValueOrDefault(x.Id)?.FirstOrDefault()?.LinkedAtUtc ?? DateTimeOffset.MinValue),
            _ => Sort(x => links.GetValueOrDefault(x.Id)?.FirstOrDefault()?.PlayerName ?? "", StringComparer.OrdinalIgnoreCase)
        };
        return ordered.ThenBy(x => x.Id);
        IOrderedEnumerable<Candidate> Sort<T>(Func<Candidate, T> selector, IComparer<T>? comparer = null)
            => desc ? users.OrderByDescending(selector, comparer) : users.OrderBy(selector, comparer);
    }

    private static Task<RatingSnapshot?> ReadRatingsAsync(IHttpClientFactory factory, IConfiguration cfg, Guid[]? ids, ILogger logger, CancellationToken ct)
        => ReadAsync<RatingSnapshot>(factory, cfg, "SolutionsApi", "http://solutions-api:8080", "/api/internal/admin-directory/ratings",
            new { userIds = ids, all = ids == null }, logger, ct);

    private static async Task<T?> ReadAsync<T>(IHttpClientFactory factory, IConfiguration cfg, string service, string fallback,
        string path, object? body, ILogger logger, CancellationToken ct) where T : class
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            using var client = factory.CreateClient();
            using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, ServiceUrl(cfg, service, fallback) + path);
            if (body != null) request.Content = JsonContent.Create(body);
            AddInternalKey(request, cfg);
            using var response = await TaskForgeLatency.MeasureAsync("http.send", "send", () => client.SendAsync(request, timeout.Token));
            response.EnsureSuccessStatusCode();
            return await TaskForgeLatency.MeasureAsync("http.read", "content", () => response.Content.ReadFromJsonAsync<T>(cancellationToken: timeout.Token));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && (ex is HttpRequestException or OperationCanceledException or JsonException or NotSupportedException))
        {
            logger.LogWarning("Admin directory projection {Service} unavailable ({ErrorType})", service, ex.GetType().Name);
            return null;
        }
    }
}
