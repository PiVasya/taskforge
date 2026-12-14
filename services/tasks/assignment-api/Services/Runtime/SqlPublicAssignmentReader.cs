using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using TaskForge.Tasks.Api.Data;

namespace TaskForge.Tasks.Api.Services.Runtime;

/// <summary>Only immutable public content is cached. Callers must resolve the
/// current publication and permissions afresh before every read.</summary>
internal sealed class SqlPublicAssignmentReader : IDisposable
{
    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 32 * 1024 * 1024 });
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal async Task<JsonElement?> ReadAsync(TasksDbContext db, Guid assignmentId, Guid versionId, CancellationToken ct)
    {
        var key = (assignmentId, versionId);
        if (cache.TryGetValue<JsonElement>(key, out var cached)) return cached;

        // The published specification, dataset and target membership are immutable.
        // Explicit projection is important: never put reference queries, expected
        // artifacts, hidden comparison settings or provider credentials in this DTO.
        var rows = await (from version in db.SqlAssignmentSpecVersions.AsNoTracking()
            join dataset in db.SqlDatasetVersions.AsNoTracking() on version.DatasetVersionId equals dataset.Id
            join target in db.SqlAssignmentEngineTargets.AsNoTracking() on version.Id equals target.SpecVersionId
            join profile in db.SqlEngineProfiles.AsNoTracking() on target.EngineProfileId equals profile.Id
            where version.Id == versionId && version.AssignmentId == assignmentId && target.Enabled
            orderby target.Sort, profile.Id
            select new
            {
                version.Id, version.DatasetVersionId, version.Mode, version.AllowMultipleStatements,
                version.LimitsJson, dataset.DefinitionJson, dataset.SeedJson,
                EngineProfileId = profile.Id, profile.DisplayName, profile.Engine, profile.EngineVersion,
                profile.Fingerprint, StarterSql = target.StarterSqlOverride ?? version.StarterSql
            }).ToListAsync(ct);
        if (rows.Count == 0) return null;
        var first = rows[0];
        var value = JsonSerializer.SerializeToElement(new
        {
            assignmentId,
            specVersionId = first.Id,
            first.DatasetVersionId,
            first.Mode,
            first.AllowMultipleStatements,
            limits = Parse(first.LimitsJson),
            targets = rows.Select(row => new { row.EngineProfileId, row.DisplayName, row.Engine, row.EngineVersion, row.Fingerprint, row.StarterSql }),
            definition = Parse(first.DefinitionJson),
            seed = Parse(first.SeedJson)
        }, JsonOptions);
        // A single large dataset must not evict the entire cache or make it unbounded.
        var bytes = (long)value.GetRawText().Length * sizeof(char);
        if (bytes <= 4 * 1024 * 1024)
            cache.Set(key, value, new MemoryCacheEntryOptions { Size = bytes, AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10) });
        return value;
    }

    private static JsonElement Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    public void Dispose() => cache.Dispose();
}
