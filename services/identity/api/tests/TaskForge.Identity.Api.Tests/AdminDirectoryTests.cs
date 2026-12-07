using Microsoft.EntityFrameworkCore;
using TaskForge.Identity.Api.Data;
using TaskForge.Identity.Api.Domain;
using TaskForge.Identity.Api.Services.AdminDirectory;
using Xunit;

namespace TaskForge.Identity.Api.Tests;

public sealed class AdminDirectoryTests
{
    [Fact]
    public void SearchAndFiltersApplyBeforePagingBeyondOldLimit()
    {
        var users = Enumerable.Range(0, 538).Select(i => new IdentityUser
        {
            Login = $"account-{i:000}", CreatedAt = DateTimeOffset.UnixEpoch.AddSeconds(i)
        }).ToArray();
        var blocks = new[] { users[537].Id }.AsQueryable();
        var all = users.AsQueryable();
        var matches = AdminDirectoryService.Filter(all, blocks, "account-537", null, "", "", false, [], []);
        Assert.Equal(users[537].Id, Assert.Single(matches).Id);
        Assert.Empty(AdminDirectoryService.Filter(all, blocks, "account-537", null, "", "active", false, [], []));
        var filtered = AdminDirectoryService.Filter(all, blocks, "", null, "", "active", false, [], []);
        var ordered = AdminDirectoryService.Order(filtered, blocks, [], "login", false);
        Assert.Equal(537, filtered.Count());
        Assert.Equal(37, ordered.Skip(500).Take(50).Count());
        Assert.Equal("account-500", ordered.Skip(500).First().Login);
    }

    [Fact]
    public void MinecraftSearchAndRatingSortWorkOutsideFirstPage()
    {
        var users = Enumerable.Range(0, 538).Select(i => new IdentityUser { Login = $"u-{i}" }).ToArray();
        var user = users[^1];
        var links = new Dictionary<Guid, AdminDirectoryService.Link[]>
        {
            [user.Id] = [new(Guid.NewGuid(), "PlayerTarget", "player-uuid", DateTimeOffset.UnixEpoch)]
        };
        var ids = links.Keys.ToArray();
        var matches = AdminDirectoryService.SearchMinecraft(links, "playertarget");
        var filtered = AdminDirectoryService.Filter(users.AsQueryable(), Array.Empty<Guid>().AsQueryable(), "playertarget", null, "", "active", true, ids, matches);
        Assert.Equal(user.Id, Assert.Single(filtered).Id);
        var ratings = new Dictionary<Guid, AdminDirectoryService.Rating> { [user.Id] = new(user.Id, 999, 113) };
        var ordered = AdminDirectoryService.ExternalOrder(users.Select(x => new AdminDirectoryService.Candidate(x.Id, false)), links, ratings, "totalSolved", true);
        Assert.Equal(user.Id, ordered.First().Id);
        Assert.Equal(538, ordered.Select(x => x.Id).Distinct().Count());
    }

    [Fact]
    public void PagedQueryTranslatesToPostgresqlWithoutLoadingAllUsers()
    {
        using var db = new IdentityDbContext(new DbContextOptionsBuilder<IdentityDbContext>()
            .UseNpgsql("Host=127.0.0.1;Database=contract_test;Username=test;Password=test").Options);
        var now = DateTimeOffset.UtcNow;
        var blocks = db.BlockedAccounts.Where(b => b.ExpiresAtUtc == null || b.ExpiresAtUtc > now).Select(b => b.UserId);
        var id = Guid.NewGuid();
        var q = AdminDirectoryService.Filter(db.Users, blocks, "test", "User", "human", "active", true, [id], [id]);
        foreach (var field in AdminDirectoryService.SortFields.Except(["rating", "totalSolved", "minecraftNick", "minecraftLinkedAt"]))
        {
            var sql = AdminDirectoryService.Order(q, blocks, [id], field, true).Skip(50).Take(50).ToQueryString();
            Assert.Contains("LIMIT", sql);
            Assert.Contains("OFFSET", sql);
        }
    }
}
