using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TaskForge.Education.Api.Contracts;
using TaskForge.Education.Api.Data;
using TaskForge.Education.Api.Domain;
using static TaskForge.Education.Api.Services.Access.EducationApiAccessService;
using static TaskForge.Education.Api.Services.Common.EducationApiCommonService;
using static TaskForge.Education.Api.Services.Serialization.EducationApiSerializationService;

namespace TaskForge.Education.Api.Services.Access;

/// <summary>One fresh Education response for a code/SQL submission access decision.</summary>
internal static class CourseSubmissionContextService
{
    internal sealed record Context(Guid RootCourseId, Guid RequestedCourseId, Guid UserId,
        int Version, JsonElement? Document, DateTimeOffset? UpdatedAt, Guid? UpdatedBy,
        CourseTreeResponse Tree, CourseAccessDto[] Access);

    internal static async Task<Context?> LoadAsync(Guid courseId, Guid userId, EducationDbContext db,
        IHttpClientFactory clients, IConfiguration cfg, CancellationToken ct)
    {
        if (courseId == Guid.Empty || userId == Guid.Empty) return null;

        // UNION (not UNION ALL) bounds cycles. A broken ancestry cannot produce a
        // root, so a direct child URL never bypasses its unavailable parent.
        // Read the complete relevant hierarchy once, including private audience
        // fields used below; none of those fields leave this service.
        // Nest the ancestor traversal so each WITH has only one recursive CTE,
        // as required by the YSQL recursive-CTE grammar.
        var courses = await db.Courses.FromSqlInterpolated($"""
            WITH RECURSIVE subtree AS (
                SELECT root.* FROM (
                    WITH RECURSIVE ancestors AS (
                        SELECT c.* FROM "Courses" c WHERE c."Id" = {courseId}
                        UNION
                        SELECT parent.* FROM "Courses" parent
                        JOIN ancestors child ON parent."Id" = child."ParentCourseId"
                    )
                    SELECT a.* FROM ancestors a WHERE a."ParentCourseId" IS NULL
                ) root
                UNION
                SELECT child.* FROM "Courses" child
                JOIN subtree parent ON child."ParentCourseId" = parent."Id"
            )
            SELECT * FROM subtree
            """).AsNoTracking().ToListAsync(ct);
        var root = courses.SingleOrDefault(x => x.ParentCourseId is null);
        if (root is null || courses.All(x => x.Id != courseId)) return null;

        var groups = await db.GroupMembers.AsNoTracking().Where(x => x.UserId == userId)
            .Select(x => x.GroupId).ToArrayAsync(ct);
        var map = await db.CourseMaps.AsNoTracking().SingleOrDefaultAsync(x => x.RootCourseId == root.Id, ct);
        var requested = courses.Single(x => x.Id == courseId);
        var ownerIds = DeserializeIds(requested.OwnerIdsJson)
            .Concat(courses.SelectMany(x => DeserializeIds(x.OwnerIdsJson)));
        var levels = await LoadUserAccessLevelsAsync(ownerIds.Prepend(userId), clients, cfg, ct);
        var access = BuildInternalAccess(userId, groups, levels);
        return Build(courseId, userId, courses, map, access);
    }

    internal static Context? Build(Guid requestedCourseId, Guid userId, IReadOnlyCollection<Course> courses,
        CourseMap? map, EducationAccessContext access)
    {
        if (userId == Guid.Empty || access.UserId != userId) return null;
        var byId = courses.ToDictionary(x => x.Id);
        if (!byId.TryGetValue(requestedCourseId, out var current)) return null;
        var seen = new HashSet<Guid>();
        while (current.ParentCourseId.HasValue)
        {
            if (!seen.Add(current.Id) || !byId.TryGetValue(current.ParentCourseId.Value, out var parent)) return null;
            current = parent;
        }
        var root = current;
        if (map is not null && map.RootCourseId != root.Id) return null;

        // Match the existing /tree breadth-first ordering, but without one query
        // per depth or a second load of the same ancestor and ownership rows.
        var childrenByParent = courses.Where(x => x.ParentCourseId.HasValue)
            .GroupBy(x => x.ParentCourseId!.Value).ToDictionary(x => x.Key,
                x => x.OrderBy(c => c.Sort).ThenBy(c => c.Title).ToArray());
        var ordered = new List<Course>();
        var frontier = new Queue<Course>();
        seen.Clear();
        frontier.Enqueue(root);
        while (frontier.TryDequeue(out var course))
        {
            if (!seen.Add(course.Id)) continue;
            ordered.Add(course);
            foreach (var child in childrenByParent.GetValueOrDefault(course.Id) ?? []) frontier.Enqueue(child);
        }
        if (!seen.Contains(requestedCourseId)) return null;

        var rows = ordered.Select(course => new CourseTreeCourseDto(course.Id, course.ParentCourseId,
            course.Title, course.Description, course.IsPublic && !course.IsHiddenFromStudents,
            course.IsHiddenFromStudents, course.Sort)).ToList();
        var permissions = ordered.Select(course => new CourseAccessDto(course.Id, userId,
            CanViewCourseWithAncestors(access, course, byId), CanEditCourse(access, course),
            course.IsPublic && !course.IsHiddenFromStudents, root.Id, false,
            IsCourseOwner(access, course))).ToArray();
        return new Context(root.Id, requestedCourseId, userId, map?.Version ?? 0,
            ReadDocument(map?.DocumentJson), map?.UpdatedAt, map?.UpdatedBy,
            new CourseTreeResponse(root.Id, rows.Select(x => x.Id).ToArray(), rows), permissions);
    }

    private static JsonElement? ReadDocument(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }
        catch (JsonException) { return null; }
    }
}
