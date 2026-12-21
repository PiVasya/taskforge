using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Npgsql;
using TaskForge.Solutions.Api.Data;
using TaskForge.Solutions.Api.Domain;
using TaskForge.Solutions.Api.Services.History;
using TaskForge.Testing;
using Xunit;

namespace TaskForge.Solutions.Api.Tests;

public sealed class SolutionHistoryReadTests
{
    [PostgresFact]
    [Trait("Category", "Postgres")]
    [Trait("Category", "SolutionHistory")]
    public async Task OneStatementPagesAllKindsWithoutForeignDraftsOrOffsetShifts()
    {
        var connection = PostgresFactAttribute.ConnectionString();
        var parsed = new NpgsqlConnectionStringBuilder(connection);
        if (parsed.Host is not ("127.0.0.1" or "localhost" or "::1") ||
            parsed.Database is not ("taskforge_k3s_solutions" or "taskforge_solution_history_test"))
            throw new InvalidOperationException("Use only the dedicated disposable loopback history test database.");
        var counter = new ReaderCounter();
        await using var db = new SolutionsDbContext(new DbContextOptionsBuilder<SolutionsDbContext>()
            .UseNpgsql(connection).AddInterceptors(counter).Options);
        await using var schema = await DisposablePostgresSchema.CreateAsync(db);
        var owner = Guid.NewGuid();
        var other = Guid.NewGuid();
        var when = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
        var assignment = Guid.NewGuid();
        var tiedId = Guid.NewGuid();
        var code = new SolutionSubmission { Id = tiedId, UserId = owner, AssignmentId = assignment,
            Status = "Accepted", Score = 100, CreatedAt = when, Code = new string('x', 100_000), ResultJson = "{\"hidden\":\"secret\"}" };
        var image = new UserImageTaskSolution { Id = tiedId, UserId = owner, AssignmentId = assignment,
            CreatedAt = when, SimilarityPercent = 1, Passed = false, Code = new string('y', 100_000) };
        var sql = new SolutionSubmission { UserId = owner, AssignmentId = assignment,
            Language = "MySQL", CreatedAt = when.AddSeconds(1), Status = "Rejected" };
        var pinned = new SolutionSubmission { UserId = owner, AssignmentId = assignment,
            Language = "csharp", SqlSpecVersionId = Guid.NewGuid(), SqlEngineProfileId = Guid.NewGuid(),
            ExecutionTarget = "postgresql", CreatedAt = when.AddSeconds(-1) };
        var compiler = new SolutionSubmission { UserId = owner, AssignmentId = Guid.Empty,
            ExecutionTarget = SolutionSubmission.CompilerExecutionTarget, Status = SolutionSubmission.CompilerLaunchStatus,
            CreatedAt = when.AddSeconds(2) };
        var test = new TaskAttempt { UserId = owner, TaskAssignmentId = assignment, Kind = "test",
            SubmittedAt = when.AddSeconds(3), ScorePercent = 80, Passed = true, AttemptNumber = 1 };
        var math = new TaskAttempt { UserId = owner, TaskAssignmentId = assignment, Kind = "math",
            SubmittedAt = when.AddSeconds(-2), ScorePercent = 40, EarnedScore = 2, TotalScore = 5, AttemptNumber = 2 };
        db.Submissions.AddRange(code, sql, pinned, compiler,
            new SolutionSubmission { UserId = other, AssignmentId = assignment, CreatedAt = when.AddSeconds(20) });
        db.ImageSolutions.AddRange(image, new UserImageTaskSolution { UserId = other, AssignmentId = assignment, CreatedAt = when.AddSeconds(20) });
        db.TaskAttempts.AddRange(test, math,
            new TaskAttempt { UserId = owner, TaskAssignmentId = assignment, Kind = "test" },
            new TaskAttempt { UserId = other, TaskAssignmentId = assignment, Kind = "math", SubmittedAt = when.AddSeconds(20) });
        await db.SaveChangesAsync();
        var since = when.AddDays(-1);
        async Task<List<SolutionHistoryService.Row>> Read(string tab, SolutionHistoryService.Cursor? cursor = null, int size = 20, DateTimeOffset? from = null)
        {
            counter.Reads = 0;
            var rows = await SolutionHistoryService.ReadAsync(db, owner, tab, from ?? since, cursor, size, default);
            Assert.Equal(1, counter.Reads);
            return rows;
        }
        var first = await Read("all", size: 3);
        Assert.Equal(new[] { test.Id, compiler.Id, sql.Id, image.Id }, first.Select(x => x.Id));
        Assert.Equal(new[] { "test", "compiler", "sql", "image" }, first.Select(x => x.Kind));
        var last = first[2];
        var encoded = new SolutionHistoryService.Cursor(last.SubmittedAt, last.Id, last.Kind).Encode();
        Assert.True(SolutionHistoryService.TryCursor(encoded, out var position));
        Assert.NotNull(position);
        // A newly committed newer solution must not shift the following page.
        db.Submissions.Add(new SolutionSubmission { UserId = owner, AssignmentId = assignment, CreatedAt = when.AddSeconds(30) });
        await db.SaveChangesAsync();
        var next = await Read("all", position, 1);
        Assert.Equal(new[] { "image", "code" }, next.Select(x => x.Kind));
        Assert.All(next, x => Assert.Equal(tiedId, x.Id));
        var nextPosition = new SolutionHistoryService.Cursor(next[0].SubmittedAt, next[0].Id, next[0].Kind);
        var remainder = await Read("all", nextPosition);
        Assert.Equal(new[] { "code", "sql", "math" }, remainder.Select(x => x.Kind));
        Assert.Equal(new[] { sql.Id, pinned.Id }, (await Read("sql")).Select(x => x.Id));
        Assert.Contains(await Read("code"), x => x.Kind == "compiler");
        Assert.Equal(test.Id, Assert.Single(await Read("tests")).Id);
        Assert.Equal<int?>(2, Assert.Single(await Read("math")).EarnedScore);
        Assert.Equal<int?>(1, Assert.Single(await Read("images")).SimilarityPercent);
        Assert.Empty(await Read("all", from: when.AddMinutes(1)));
        var json = JsonSerializer.SerializeToElement(SolutionHistoryService.ToItem(next[1], null), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal("Accepted", json.GetProperty("status").GetString());
        Assert.False(json.TryGetProperty("code", out _));
        Assert.False(json.TryGetProperty("submittedCode", out _));
        Assert.False(json.TryGetProperty("result", out _));
        Assert.False(json.TryGetProperty("reviewJson", out _));
    }

    [Fact]
    public async Task MetadataUsesOneDeduplicatedBatchPerOwnerAndCompilerOnlyUsesNone()
    {
        var course = Guid.NewGuid();
        var tasks = new[] { Guid.NewGuid(), Guid.NewGuid() };
        using var handler = new MetadataHandler(course);
        using var client = new HttpClient(handler);
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["InternalApi:Key"] = "test-internal-key" }).Build();
        var factory = new ClientFactory(client);
        Assert.Empty(await SolutionHistoryService.MetadataAsync([Guid.Empty], cfg, factory, default));
        Assert.Empty(handler.Calls);
        var map = await SolutionHistoryService.MetadataAsync([tasks[0], tasks[1], tasks[0], Guid.Empty], cfg, factory, default);
        Assert.Equal(2, map.Count);
        Assert.All(map.Values, value => Assert.Equal("Course", value.CourseTitle));
        Assert.Equal(new[] { "/api/internal/assignments/history-metadata", "/api/internal/courses/history-metadata" }, handler.Calls);
        Assert.Equal(tasks, handler.AssignmentIds);
        Assert.Equal(new[] { course }, handler.CourseIds);
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("2026-12-14T12:00:00.0000000+00:00|00000000-0000-0000-0000-000000000001|unknown")]
    public void InvalidCursorIsRejected(string value) => Assert.False(SolutionHistoryService.TryCursor(value, out _));

    private sealed class ReaderCounter : DbCommandInterceptor
    {
        internal int Reads;
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        { Reads++; return ValueTask.FromResult(result); }
    }

    private sealed class ClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class MetadataHandler(Guid course) : HttpMessageHandler
    {
        internal List<string> Calls { get; } = [];
        internal Guid[] AssignmentIds { get; private set; } = [];
        internal Guid[] CourseIds { get; private set; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Calls.Add(path);
            Assert.Equal("test-internal-key", request.Headers.GetValues("X-Internal-Key").Single());
            using var input = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            if (path == "/api/internal/assignments/history-metadata")
            {
                AssignmentIds = input.RootElement.GetProperty("assignmentIds").EnumerateArray().Select(x => x.GetGuid()).ToArray();
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(AssignmentIds.Select(id => new { id, courseId = course, title = "Task" }).ToArray()) };
            }
            CourseIds = input.RootElement.GetProperty("courseIds").EnumerateArray().Select(x => x.GetGuid()).ToArray();
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new[] { new { id = course, title = "Course" } }) };
        }
    }
}
