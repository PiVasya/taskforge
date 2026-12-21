using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TaskForge.Tasks.Api.Data;
using TaskForge.Tasks.Api.Domain;
using TaskForge.Tasks.Api.Domain.Sql;
using TaskForge.Tasks.Api.Services.Sql;
using TaskForge.Tasks.Api.Services.Runtime;
using TaskForge.Testing;
using Xunit;

namespace TaskForge.Tasks.Api.Tests;

public sealed class SqlPayloadReadTests
{
    [Fact]
    public void ReadSnapshotPreservesPinnedIdentityAndNeverSendsReferenceSqlToCheck()
    {
        var fixture = Snapshot();
        var payload = SqlTaskService.BuildPayload(fixture, requireReady: true);
        Assert.Equal(fixture.Spec.Id, payload.SpecVersionId);
        Assert.Equal(fixture.Target.Id, payload.EngineTargetId);
        Assert.Equal(fixture.Profile.Id, payload.Profile.Id);
        Assert.Equal(fixture.Profile.Fingerprint, payload.Profile.Fingerprint);
        Assert.Equal(fixture.Dataset.Id, payload.DatasetVersionId);
        Assert.Equal(fixture.Expected.ArtifactKey, payload.ArtifactKey);
        Assert.NotNull(payload.Expected);
        Assert.Null(payload.ReferenceSql);
        Assert.Null(payload.ValidationRunId);

        var validation = SqlTaskService.BuildPayload(fixture, requireReady: false);
        Assert.Equal("SELECT 2", validation.ReferenceSql);
        Assert.Equal(fixture.Expected.ValidationRunId, validation.ValidationRunId);
        Assert.Null(validation.Expected);
        Assert.Null(validation.ExpectedContentHash);
    }

    [Fact]
    public void MissingValidationOrMismatchedBindingRemainsRejected()
    {
        var fixture = Snapshot();
        Assert.Throws<SqlNotReadyException>(() => SqlTaskService.BuildPayload(fixture with { DatasetValid = false }, true));
        fixture.Expected.Status = "pending";
        Assert.Throws<SqlNotReadyException>(() => SqlTaskService.BuildPayload(fixture, true));
        fixture.Expected.Status = "valid";
        fixture.Expected.ExpectedJson = null;
        Assert.Throws<SqlNotReadyException>(() => SqlTaskService.BuildPayload(fixture, true));
        fixture = Snapshot();
        fixture.Target.EngineProfileId = Guid.NewGuid();
        Assert.Throws<SqlNotFoundException>(() => SqlTaskService.BuildPayload(fixture, true));
    }

    [PostgresFact]
    [Trait("Category", "Postgres")]
    public async Task PinnedPayloadUsesOneDatabaseReadAndRejectsAnotherProfileOrInvalidReceipt()
    {
        var counter = new ReaderCounter();
        await using var db = new TasksDbContext(new DbContextOptionsBuilder<TasksDbContext>()
            .UseNpgsql(PostgresFactAttribute.ConnectionString()).AddInterceptors(counter).Options);
        await using var schema = await DisposablePostgresSchema.CreateAsync(db);

        var fixture = Snapshot();
        var dataset = new SqlDataset { Id = fixture.Dataset.DatasetId, Name = "Fixture", OwnerUserId = Guid.NewGuid() };
        var assignment = new Assignment { Id = fixture.Spec.AssignmentId, CourseId = Guid.NewGuid(), Type = "sql-test", Title = "Fixture" };
        db.AddRange(dataset, assignment, fixture.Dataset, fixture.Profile, new SqlAssignmentSpec { AssignmentId = assignment.Id });
        await db.SaveChangesAsync();
        db.AddRange(fixture.Spec, fixture.Target);
        await db.SaveChangesAsync();
        fixture.Expected.ArtifactKey = SqlContentKeys.Expected(fixture.Spec, fixture.Target, fixture.Dataset, fixture.Profile);
        var validation = new SqlDatasetEngineValidation
        {
            DatasetVersionId = fixture.Dataset.Id, EngineProfileId = fixture.Profile.Id, Status = "valid",
            MaterializationKey = SqlContentKeys.Materialization(fixture.Dataset, fixture.Profile), ValidatedAt = DateTimeOffset.UtcNow
        };
        db.AddRange(fixture.Expected, validation);
        await db.SaveChangesAsync();

        counter.Reads = 0;
        var payload = await SqlTaskService.Payload(db, fixture.Spec.Id, fixture.Profile.Id, true, default);
        Assert.Equal(1, counter.Reads);
        Assert.Equal(fixture.Spec.Id, payload.SpecVersionId);
        Assert.Equal(fixture.Profile.Fingerprint, payload.Profile.Fingerprint);
        Assert.Equal(fixture.Expected.ContentHash, payload.ExpectedContentHash);
        Assert.Null(payload.ReferenceSql);

        using var publicReader = new SqlPublicAssignmentReader();
        counter.Reads = 0;
        var publicSpec = await publicReader.ReadAsync(db, assignment.Id, fixture.Spec.Id, default);
        Assert.NotNull(publicSpec);
        Assert.Equal(1, counter.Reads);
        Assert.Equal(fixture.Spec.Id, publicSpec.Value.GetProperty("specVersionId").GetGuid());
        Assert.DoesNotContain("referenceSql", publicSpec.Value.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SELECT 2", publicSpec.Value.GetRawText());
        Assert.Equal(publicSpec.Value.GetRawText(), (await publicReader.ReadAsync(db, assignment.Id, fixture.Spec.Id, default))!.Value.GetRawText());
        Assert.Equal(1, counter.Reads);
        Assert.Null(await publicReader.ReadAsync(db, Guid.NewGuid(), fixture.Spec.Id, default));
        Assert.Null(await publicReader.ReadAsync(db, assignment.Id, Guid.NewGuid(), default));

        await Assert.ThrowsAsync<SqlNotFoundException>(() => SqlTaskService.Payload(db, fixture.Spec.Id, Guid.NewGuid(), true, default));
        validation.Status = "invalid";
        validation.ErrorCode = "FIXTURE_INVALID";
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<SqlNotReadyException>(() => SqlTaskService.Payload(db, fixture.Spec.Id, fixture.Profile.Id, true, default));
    }

    private static SqlTaskService.SqlPayloadSnapshot Snapshot()
    {
        var dataset = new SqlDatasetVersion { DatasetId = Guid.NewGuid(), Version = 1,
            DefinitionJson = "{\"tables\":[]}", SeedJson = "{}" };
        dataset.ContentHash = SqlContentKeys.Dataset(dataset);
        var profile = new SqlEngineProfile { Key = "mysql", DisplayName = "MySQL", Engine = "mysql", EngineVersion = "8.4.0",
            RuntimeDigest = "sha256:" + new string('a', 64), AdapterVersion = "1.0.0" };
        profile.Fingerprint = SqlContentKeys.Profile(profile);
        var spec = new SqlAssignmentSpecVersion { AssignmentId = Guid.NewGuid(), Version = 1,
            DatasetVersionId = dataset.Id, ReferenceSql = "SELECT 1" };
        var target = new SqlAssignmentEngineTarget { SpecVersionId = spec.Id, EngineProfileId = profile.Id,
            ReferenceSqlOverride = "SELECT 2" };
        spec.SpecHash = SqlContentKeys.Spec(spec, [target]);
        var expected = new SqlExpectedArtifact { EngineTargetId = target.Id, Status = "valid", ExpectedJson = "{\"rows\":[]}",
            ContentHash = new string('b', 64), ByteLength = 11, ValidatedAt = DateTimeOffset.UtcNow,
            ArtifactKey = SqlContentKeys.Expected(spec, target, dataset, profile) };
        return new SqlTaskService.SqlPayloadSnapshot(spec, target, dataset, profile, expected, true);
    }

    private sealed class ReaderCounter : DbCommandInterceptor
    {
        internal int Reads;
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        { Reads++; return ValueTask.FromResult(result); }
    }
}
