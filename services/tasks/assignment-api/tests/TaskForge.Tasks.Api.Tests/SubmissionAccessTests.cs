using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using TaskForge.Tasks.Api.Contracts;
using TaskForge.Tasks.Api.Data;
using TaskForge.Tasks.Api.Domain;
using TaskForge.Tasks.Api.Services.Access;
using Xunit;

namespace TaskForge.Tasks.Api.Tests;

public sealed class SubmissionAccessTests
{
    [Fact]
    public async Task GraphlessSubmissionUsesOneFreshEducationCallAndNoDatabaseOrProgressCalls()
    {
        var user = Guid.NewGuid();
        var assignment = new Assignment { CourseId = Guid.NewGuid(), IsVisible = true };
        var context = Context(assignment, user);
        using var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(context) });
        var clients = new Clients(handler);
        // A DB connection attempt makes this test fail: graphless access is fully
        // decided from Education's fresh audience decision and the loaded task.
        await using var db = new TasksDbContext(new DbContextOptionsBuilder<TasksDbContext>()
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=not_used;Username=test;Timeout=1").Options);
        var config = Config();

        var allowed = await AssignmentSubmissionAccessService.LoadAsync(assignment, user, db, clients, config, default);
        Assert.True(allowed.CanView);
        Assert.False(allowed.CanEdit);
        Assert.Equal(1, handler.Requests);

        context.Access = [context.Access[0] with { CanView = false }];
        var revoked = await AssignmentSubmissionAccessService.LoadAsync(assignment, user, db, clients, config, default);
        Assert.False(revoked.CanView);
        Assert.Equal(2, handler.Requests);
    }

    [Theory]
    [InlineData(true, "?displayOnly=true")]
    [InlineData(false, "")]
    public async Task DisplayPolicyPropagatesOnlyOnRead(bool forRead, string expectedQuery)
    {
        var user = Guid.NewGuid();
        var assignment = new Assignment { CourseId = Guid.NewGuid(), IsVisible = true };
        using var handler = new Handler(request =>
        {
            Assert.Equal(expectedQuery, request.RequestUri!.Query);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(Context(assignment, user)) };
        });
        await using var db = new TasksDbContext(new DbContextOptionsBuilder<TasksDbContext>()
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=not_used;Username=test;Timeout=1").Options);
        var decision = await AssignmentSubmissionAccessService.LoadAsync(assignment, user, db, new Clients(handler), Config(), default, forRead);
        Assert.True(decision.CanView);
        Assert.False(decision.CanEdit);
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public void FreshContextCannotGrantAnotherUserOrCourseOrExposeHiddenAssignment()
    {
        var user = Guid.NewGuid();
        var assignment = new Assignment { CourseId = Guid.NewGuid(), IsVisible = true };
        var context = Context(assignment, user);
        Assert.True(AssignmentSubmissionAccessService.BasicDecision(assignment, user, context).CanView);
        Assert.False(AssignmentSubmissionAccessService.BasicDecision(assignment, Guid.NewGuid(), context).CanView);
        context.RequestedCourseId = Guid.NewGuid();
        Assert.False(AssignmentSubmissionAccessService.BasicDecision(assignment, user, context).CanView);
        context.RequestedCourseId = assignment.CourseId;
        assignment.IsVisible = false;
        context.Access = [context.Access[0] with { CanEdit = true }];
        var decision = AssignmentSubmissionAccessService.BasicDecision(assignment, user, context);
        Assert.False(decision.CanView);
        Assert.True(decision.CanEdit);
    }

    [Fact]
    public void GraphPrerequisitesStillRequireAllPredecessors()
    {
        var user = Guid.NewGuid();
        var assignment = new Assignment { CourseId = Guid.NewGuid(), IsVisible = true };
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var context = Context(assignment, user);
        using var graph = JsonDocument.Parse($$$"""
        {"nodes":[
          {"id":"root","type":"course","entityId":"{{{assignment.CourseId}}}"},
          {"id":"a","type":"assignment","entityId":"{{{a}}}"},
          {"id":"b","type":"assignment","entityId":"{{{b}}}"},
          {"id":"target","type":"assignment","entityId":"{{{assignment.Id}}}"}],
         "edges":[
          {"id":"r-a","source":"root","target":"a"},
          {"id":"r-b","source":"root","target":"b"},
          {"id":"a-t","source":"a","target":"target","settings":{"hiddenEffect":"start"}},
          {"id":"b-t","source":"b","target":"target","settings":{"hiddenEffect":"start"}}]}
        """);
        context.Document = graph.RootElement.Clone();
        List<CourseMapProgressionService.AssignmentProgressionRow> rows = [
            new(a, assignment.CourseId, "A", "code-test", "cpp", null, null, true, 0),
            new(b, assignment.CourseId, "B", "code-test", "cpp", null, null, true, 1),
            new(assignment.Id, assignment.CourseId, "Target", "sql-test", "sql", null, null, true, 2)];

        Assert.False(AssignmentSubmissionAccessService.Evaluate(assignment, user, context, rows, [a]).CanView);
        Assert.True(AssignmentSubmissionAccessService.Evaluate(assignment, user, context, rows, [a, b]).CanView);
        context.Access = [context.Access[0] with { CanView = false }];
        Assert.False(AssignmentSubmissionAccessService.Evaluate(assignment, user, context, rows, [a, b]).CanView);
    }

    [Fact]
    public async Task EducationFailureCannotBeMistakenForEmptyGraphOrPermission()
    {
        using var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        await using var db = new TasksDbContext(new DbContextOptionsBuilder<TasksDbContext>()
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=not_used;Username=test;Timeout=1").Options);
        await Assert.ThrowsAsync<HttpRequestException>(() => AssignmentSubmissionAccessService.LoadAsync(
            new Assignment { CourseId = Guid.NewGuid(), IsVisible = true }, Guid.NewGuid(), db, new Clients(handler), Config(), default));
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task RollingUpgrade404RetainsOriginalAccessDecision()
    {
        var user = Guid.NewGuid();
        var assignment = new Assignment { CourseId = Guid.NewGuid(), IsVisible = true };
        using var handler = new Handler(request => request.RequestUri!.AbsolutePath.Contains("submission-context", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.NotFound)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(
                new CourseAccessDto(assignment.CourseId, user, false, true, false, assignment.CourseId, false)) });
        await using var db = new TasksDbContext(new DbContextOptionsBuilder<TasksDbContext>()
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=not_used;Username=test;Timeout=1").Options);
        var decision = await AssignmentSubmissionAccessService.LoadAsync(assignment, user, db, new Clients(handler), Config(), default);
        Assert.False(decision.CanView);
        Assert.True(decision.CanEdit);
        Assert.Equal(2, handler.Requests);
    }

    private static AssignmentSubmissionAccessService.Context Context(Assignment assignment, Guid user) => new()
    {
        RootCourseId = assignment.CourseId, RequestedCourseId = assignment.CourseId, UserId = user,
        Tree = new CourseTreeResponse { CourseId = assignment.CourseId, CourseIds = [assignment.CourseId],
            Courses = [new CourseTreeCourseDto { Id = assignment.CourseId, IsPublic = true }] },
        Access = [new CourseAccessDto(assignment.CourseId, user, true, false, true, assignment.CourseId, false)]
    };

    private static IConfiguration Config() => new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?> { ["InternalApi:Key"] = "test-internal-key" }).Build();

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        internal int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            Assert.Equal("test-internal-key", request.Headers.GetValues("X-Internal-Key").Single());
            return Task.FromResult(respond(request));
        }
    }

    private sealed class Clients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
