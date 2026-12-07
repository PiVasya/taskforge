using Microsoft.EntityFrameworkCore;
using TaskForge.Ai.Api.Data;
using TaskForge.Shared.Import;
using TaskForge.Testing;
using Xunit;

namespace TaskForge.Ai.Api.Tests;

public sealed class AccountWorkerAdvisoryLockTests
{
    [PostgresFact]
    [Trait("Category", "Ysql")]
    public async Task OnlyOneReplicaCanOwnAnOperationAndDisposingReleasesItsLock()
    {
        // The YSQL gate supplies a disposable YugabyteDB connection. PostgreSQL
        // can also run this test, but does not prove YugabyteDB compatibility.
        // Advisory locks need no TaskForge schema objects.
        var connection = PostgresFactAttribute.ConnectionString();

        var options = new DbContextOptionsBuilder<AiDbContext>().UseNpgsql(connection).Options;
        await using var first = new AiDbContext(options);
        await using var second = new AiDbContext(options);
        var key = $"tf-account-worker-test:{Guid.NewGuid():N}";
        await using (var held = await PostgresImportLock.TryAcquireAsync(first, key, CancellationToken.None))
        {
            Assert.NotNull(held);
            await using var other = await PostgresImportLock.TryAcquireAsync(second, key, CancellationToken.None);
            Assert.Null(other);
        }

        // The second process can take over only after the original DB session
        // relinquishes the lock; no arbitrary TTL or recovery sweep is involved.
        await using var recovered = await PostgresImportLock.TryAcquireAsync(second, key, CancellationToken.None);
        Assert.NotNull(recovered);
    }
}
