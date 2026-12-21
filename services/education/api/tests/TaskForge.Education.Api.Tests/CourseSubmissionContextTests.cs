using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using TaskForge.Education.Api.Contracts;
using TaskForge.Education.Api.Data;
using TaskForge.Education.Api.Domain;
using TaskForge.Education.Api.Services.Access;
using TaskForge.Testing;
using Xunit;

namespace TaskForge.Education.Api.Tests;

public sealed class CourseSubmissionContextTests
{
    [Fact]
    public void ChildContextUsesRootAndBlocksHiddenAncestorsWithoutLeakingAudienceFields()
    {
        var user = Guid.NewGuid();
        var root = new Course { Title = "Root", IsHiddenFromStudents = true };
        var child = new Course { Title = "Child", ParentCourseId = root.Id };
        var access = new EducationAccessContext(user, false, false, []);
        var map = new CourseMap { RootCourseId = root.Id, Version = 9, DocumentJson = "{\"nodes\":[],\"edges\":[]}" };

        var context = CourseSubmissionContextService.Build(child.Id, user, [child, root], map, access);

        Assert.NotNull(context);
        Assert.Equal(root.Id, context.RootCourseId);
        Assert.Equal(9, context.Version);
        Assert.Equal(new[] { root.Id, child.Id }, context.Tree.CourseIds);
        Assert.All(context.Access, x => Assert.False(x.CanView));
        var json = JsonSerializer.Serialize(context);
        Assert.DoesNotContain("OwnerIdsJson", json);
        Assert.DoesNotContain("VisibleGroupIdsJson", json);
    }

    [Fact]
    public void GroupMembershipAndEditorAuthorityKeepTheirExistingSemantics()
    {
        var user = Guid.NewGuid();
        var group = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var root = new Course { IsPublic = false, VisibleGroupIdsJson = JsonSerializer.Serialize(new[] { group }),
            OwnerIdsJson = JsonSerializer.Serialize(new[] { owner }) };
        var child = new Course { ParentCourseId = root.Id };
        var learner = new EducationAccessContext(user, false, false, [group]);
        var learnerContext = CourseSubmissionContextService.Build(child.Id, user, [root, child], null, learner)!;
        Assert.All(learnerContext.Access, row => { Assert.True(row.CanView); Assert.False(row.CanEdit); });

        root.IsHiddenFromStudents = true;
        var editor = new EducationAccessContext(user, true, false, [], 400, false,
            new Dictionary<Guid, int> { [user] = 400, [owner] = 400 });
        var editorContext = CourseSubmissionContextService.Build(child.Id, user, [root, child], null, editor)!;
        Assert.All(editorContext.Access, row => { Assert.True(row.CanView); Assert.False(row.CanEdit); });
    }

    [Fact]
    public void BrokenAncestryForeignMapOrWrongUserCannotCreateAContext()
    {
        var user = Guid.NewGuid();
        var access = new EducationAccessContext(user, false, false, []);
        var root = new Course();
        var child = new Course { ParentCourseId = root.Id };
        Assert.Null(CourseSubmissionContextService.Build(child.Id, user, [child], null, access));
        root.ParentCourseId = child.Id;
        Assert.Null(CourseSubmissionContextService.Build(child.Id, user, [root, child], null, access));
        root.ParentCourseId = null;
        Assert.Null(CourseSubmissionContextService.Build(child.Id, user, [root, child],
            new CourseMap { RootCourseId = Guid.NewGuid() }, access));
        Assert.Null(CourseSubmissionContextService.Build(child.Id, Guid.NewGuid(), [root, child], null, access));
    }

    [PostgresFact]
    [Trait("Category", "Postgres")]
    public async Task DatabaseContextLoadsOnlyAncestorsWithoutMapAndFullTreeWithMap()
    {
        var counter = new ReaderCounter();
        await using var db = new EducationDbContext(new DbContextOptionsBuilder<EducationDbContext>()
            .UseNpgsql(PostgresFactAttribute.ConnectionString()).AddInterceptors(counter).Options);
        await using var schema = await DisposablePostgresSchema.CreateAsync(db);
        var root = new Course { Title = "Root" };
        var child = new Course { Title = "Child", ParentCourseId = root.Id };
        var grandchild = new Course { Title = "Grandchild", ParentCourseId = child.Id };
        var sibling = new Course { Title = "Sibling", ParentCourseId = root.Id };
        db.Courses.AddRange(root, child, grandchild, sibling, new Course { Title = "Other root" });
        await db.SaveChangesAsync();

        var user = Guid.NewGuid();
        using var handler = new IdentityHandler(user);
        var factory = new ClientFactory(handler);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["InternalApi:Key"] = "test-internal-key" }).Build();
        counter.Reads = 0;
        var context = await CourseSubmissionContextService.LoadAsync(grandchild.Id, user, db, factory, config, default);
        Assert.NotNull(context);
        Assert.Equal(new[] { root.Id, child.Id, grandchild.Id }, context.Tree.CourseIds);
        Assert.All(context.Access, row => Assert.True(row.CanView));
        Assert.Equal(3, counter.Reads);
        Assert.Equal(1, handler.Requests);

        db.CourseMaps.Add(new CourseMap { RootCourseId = root.Id, Version = 4, DocumentJson = "{\"nodes\":[],\"edges\":[]}" });
        await db.SaveChangesAsync();
        counter.Reads = 0;
        var mapped = await CourseSubmissionContextService.LoadAsync(grandchild.Id, user, db, factory, config, default);
        Assert.NotNull(mapped);
        Assert.Contains(sibling.Id, mapped.Tree.CourseIds);
        Assert.Equal(4, counter.Reads);
        Assert.Equal(2, handler.Requests);

        root.IsHiddenFromStudents = true;
        await db.SaveChangesAsync();
        var revoked = await CourseSubmissionContextService.LoadAsync(grandchild.Id, user, db, factory, config, default);
        Assert.NotNull(revoked);
        Assert.All(revoked.Access, row => Assert.False(row.CanView));
        Assert.Equal(3, handler.Requests);

        // A cycle or orphan cannot silently become its own root. The CTE must
        // terminate and refuse the context before consulting user roles.
        root.ParentCourseId = grandchild.Id;
        await db.SaveChangesAsync();
        Assert.Null(await CourseSubmissionContextService.LoadAsync(grandchild.Id, user, db, factory, config, default));
        Assert.Equal(3, handler.Requests);
    }

    private sealed class ReaderCounter : DbCommandInterceptor
    {
        internal int Reads;
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        { Reads++; return ValueTask.FromResult(result); }
    }

    private sealed class IdentityHandler(Guid user) : HttpMessageHandler
    {
        internal int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.EndsWith("/api/internal/users/access-levels", request.RequestUri!.AbsolutePath);
            Assert.Equal("test-internal-key", request.Headers.GetValues("X-Internal-Key").Single());
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = JsonContent.Create(new[] { new UserAccessLevelDto(user, "User", ["User"], 0, false, false) }) });
        }
    }

    private sealed class ClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
