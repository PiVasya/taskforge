using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TaskForge.Identity.Api.Data;
using TaskForge.Identity.Api.Domain;
using TaskForge.Identity.Api.Services.Security;
using TaskForge.Testing;
using Xunit;

namespace TaskForge.Identity.Api.Tests;

public sealed class BrowserSessionSnapshotTests
{
    [PostgresFact]
    [Trait("Category", "Postgres")]
    public async Task SessionReadsRolesBlockAndSettingsInOneCommandWithoutCreatingDefaults()
    {
        var counter = new ReaderCounter();
        await using var db = new IdentityDbContext(new DbContextOptionsBuilder<IdentityDbContext>()
            .UseNpgsql(PostgresFactAttribute.ConnectionString()).AddInterceptors(counter).Options);
        await using var schema = await DisposablePostgresSchema.CreateAsync(db);
        var user = new IdentityUser { Login = "snapshot", Role = "User" };
        db.Users.Add(user);
        db.UserFeatureRoles.Add(new UserFeatureRole { UserId = user.Id, Code = "Editor" });
        await db.SaveChangesAsync();
        counter.Reads = 0;
        var snapshot = await BrowserSessionSnapshot.LoadAsync(db, user.Id, default);
        Assert.NotNull(snapshot);
        Assert.Equal(1, counter.Reads);
        Assert.Contains("Editor", snapshot.Roles);
        Assert.False(snapshot.IsBlocked(DateTimeOffset.UtcNow));
        Assert.Contains("colorTheme", snapshot.UiSettingsJson);
        Assert.False(await db.UiSettings.AnyAsync());
        db.UiSettings.Add(new UserUiSettings { UserId = user.Id, DataJson = "{\"mode\":\"dark\"}" });
        db.BlockedAccounts.Add(new BlockedAccount { UserId = user.Id, BlockedByUserId = Guid.NewGuid() });
        await db.SaveChangesAsync();
        counter.Reads = 0;
        var blocked = await BrowserSessionSnapshot.LoadAsync(db, user.Id, default);
        Assert.NotNull(blocked);
        Assert.Equal(1, counter.Reads);
        Assert.True(blocked.IsBlocked(DateTimeOffset.UtcNow));
        Assert.Equal("{\"mode\":\"dark\"}", blocked.UiSettingsJson);
        Assert.Null(await BrowserSessionSnapshot.LoadAsync(db, Guid.NewGuid(), default));
    }

    private sealed class ReaderCounter : DbCommandInterceptor
    {
        internal int Reads;
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        { Reads++; return ValueTask.FromResult(result); }
    }
}
