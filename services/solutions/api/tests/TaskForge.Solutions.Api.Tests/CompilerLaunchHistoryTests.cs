using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;
using TaskForge.Solutions.Api.Data;
using TaskForge.Solutions.Api.Domain;
using TaskForge.Solutions.Api.Endpoints;
using TaskForge.Solutions.Api.Services.Common;
using TaskForge.Solutions.Api.Services.Mapping;
using TaskForge.Solutions.Api.Services.Results;
using TaskForge.Testing;
using Xunit;

namespace TaskForge.Solutions.Api.Tests;

public sealed class CompilerLaunchHistoryTests
{
    private static SolutionSubmission Launch(Guid user) => new()
    {
        UserId = user, AssignmentId = Guid.Empty, Language = "python", Code = "print(42)",
        ExecutionTarget = SolutionSubmission.CompilerExecutionTarget,
        Status = SolutionSubmission.CompilerLaunchStatus
    };

    [Fact]
    public void CompilerLaunchIsVisibleInCodeHistoryButIsNotAnAssignmentVerdict()
    {
        var user = Guid.NewGuid();
        var launch = Launch(user);
        var code = new SolutionSubmission { UserId = user, AssignmentId = Guid.NewGuid(), Language = "cpp" };
        var sql = new SolutionSubmission { UserId = user, AssignmentId = Guid.NewGuid(), Language = "sql" };
        var rows = new[] { code, launch, sql }.AsQueryable();
        Assert.Equal(new[] { code.Id, launch.Id }, SolutionsApiEndpoints.FilterSolutionHistoryKind(rows, "code").Select(x => x.Id).ToArray());
        Assert.Equal(launch.Id, Assert.Single(SolutionsApiEndpoints.FilterSolutionHistoryKind(rows, "compiler")).Id);
        Assert.Equal(sql.Id, Assert.Single(SolutionsApiEndpoints.FilterSolutionHistoryKind(rows, "sql")).Id);

        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var history = JsonSerializer.SerializeToElement(SolutionsApiMappingService.ToAdminHistoryDto(launch), options);
        var detail = JsonSerializer.SerializeToElement(SolutionsApiMappingService.ToDto(launch), options);
        Assert.Equal("compiler", history.GetProperty("kind").GetString());
        Assert.Equal(JsonValueKind.Null, history.GetProperty("assignmentId").ValueKind);
        Assert.Equal(JsonValueKind.Null, history.GetProperty("code").ValueKind);
        Assert.False(history.TryGetProperty("score", out _));
        Assert.False(history.GetProperty("isPending").GetBoolean());
        Assert.Equal(launch.Code, detail.GetProperty("code").GetString());
        Assert.Equal(SolutionSubmission.CompilerLaunchStatus, detail.GetProperty("status").GetString());
        var deleted = OwnershipDeletionEvents.ForSubmission(launch);
        Assert.Equal("compiler", deleted.Kind);
        Assert.Null(deleted.Score);
    }

    [PostgresFact]
    [Trait("Category", "CompilerHistory")]
    public async Task QuotaHistoryAndAdminEventCommitTogetherAndShareAssignmentEnergy()
    {
        var connection = PostgresFactAttribute.ConnectionString();
        var parsed = new NpgsqlConnectionStringBuilder(connection);
        if (parsed.Host is not ("127.0.0.1" or "localhost" or "::1") ||
            parsed.Database != "taskforge_compiler_history_test")
            throw new InvalidOperationException("Use only the dedicated disposable loopback compiler history test database.");
        var options = new DbContextOptionsBuilder<SolutionsDbContext>().UseNpgsql(connection).Options;
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Quotas:Tasks:Capacity"] = "2", ["Quotas:Tasks:RefillSeconds"] = "86400"
        }).Build();
        var ct = CancellationToken.None;
        var user = Guid.NewGuid();
        var admin = Guid.NewGuid();
        var concurrentUser = Guid.NewGuid();
        var session = Guid.NewGuid();
        var denied = Guid.NewGuid();
        var adminSession = Guid.NewGuid();
        var concurrentSession = Guid.NewGuid();
        var users = new[] { user, admin, concurrentUser };
        await using var db = new SolutionsDbContext(options);
        await db.Database.EnsureCreatedAsync(ct);
        try
        {
            async Task<(bool Accepted, bool Conflict, TaskForge.Solutions.Api.Contracts.QuotaView? Quota)> Record(
                Guid id, Guid uid, bool unlimited = false, string code = "print(42)")
            {
                await using var replica = new SolutionsDbContext(options);
                return await SolutionsApiCommonService.RecordCompilerLaunchAsync(replica, cfg, id, uid, "python", code, unlimited, ct);
            }
            async Task<bool> AssignmentDebit(Guid uid)
            {
                await using var replica = new SolutionsDbContext(options);
                var result = await SolutionsApiCommonService.ConsumeQuotaAsync(replica, uid, "tasks", 2, TimeSpan.FromDays(1), ct: ct);
                return result.consumed;
            }

            var first = await Record(session, user);
            Assert.True(first.Accepted);
            Assert.Equal(1, first.Quota!.remaining);
            var replay = await Record(session, user);
            Assert.True(replay.Accepted);
            Assert.Equal(1, replay.Quota!.remaining);
            Assert.True((await Record(session, user, code: "print(43)")).Conflict);
            Assert.True(await AssignmentDebit(user));
            var exhausted = await Record(denied, user);
            Assert.False(exhausted.Accepted);
            Assert.Equal(0, exhausted.Quota!.remaining);
            Assert.True((await Record(adminSession, admin, unlimited: true)).Accepted);
            Assert.False(await db.UserQuotaBuckets.AnyAsync(x => x.UserId == admin, ct));

            Assert.True(await AssignmentDebit(concurrentUser));
            // Two different API DbContexts compete for the last shared token.
            var compilerTask = Record(concurrentSession, concurrentUser);
            var assignmentTask = AssignmentDebit(concurrentUser);
            await Task.WhenAll(compilerTask, assignmentTask);
            var compilerWon = (await compilerTask).Accepted;
            Assert.NotEqual(compilerWon, await assignmentTask);
            Assert.Equal(0, (await db.UserQuotaBuckets.AsNoTracking().SingleAsync(x => x.UserId == concurrentUser, ct)).Tokens);

            var rows = await db.Submissions.AsNoTracking().Where(x => x.UserId.HasValue && users.Contains(x.UserId.Value)).ToListAsync(ct);
            Assert.Equal(compilerWon ? 3 : 2, rows.Count);
            Assert.DoesNotContain(rows, x => x.Id == denied);
            var stored = Assert.Single(rows, x => x.Id == session);
            Assert.True(stored.IsCompilerLaunch());
            Assert.Equal("print(42)", stored.Code);
            var events = await db.AdminSolutionFeedEvents.AsNoTracking().Where(x => users.Contains(x.UserId)).ToListAsync(ct);
            Assert.Equal(rows.Count, events.Count);
            Assert.All(events, entry =>
            {
                Assert.Equal("compiler", entry.Kind);
                Assert.Null(entry.Score);
                Assert.Contains(rows, row => row.Id == entry.ItemId && row.UserId == entry.UserId);
            });
        }
        finally
        {
            await db.AdminSolutionFeedEvents.Where(x => users.Contains(x.UserId)).ExecuteDeleteAsync(ct);
            await db.Submissions.Where(x => x.UserId.HasValue && users.Contains(x.UserId.Value)).ExecuteDeleteAsync(ct);
            await db.UserQuotaBuckets.Where(x => users.Contains(x.UserId)).ExecuteDeleteAsync(ct);
        }
    }
}
