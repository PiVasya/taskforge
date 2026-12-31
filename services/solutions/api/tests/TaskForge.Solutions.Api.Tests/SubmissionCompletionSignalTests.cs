using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;
using TaskForge.Solutions.Api.Services.Results;
using TaskForge.Testing;
using Xunit;

namespace TaskForge.Solutions.Api.Tests;

public sealed class SubmissionCompletionSignalTests
{
    private static SubmissionCompletionSignal Signal(IServiceProvider services, string ns = "test") =>
        new(services, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Cluster:Namespace"] = ns }).Build(), NullLogger<SubmissionCompletionSignal>.Instance);

    [Fact]
    public async Task RemoteCommitAheadOfLocalRowTriggersBoundedRereadsOnlyForTheNotifiedSubmission()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        using var signal = Signal(services);
        var id = Guid.NewGuid();
        using var reader = signal.Observe(id);
        using var unrelated = signal.Observe(Guid.NewGuid());
        var normal = TimeSpan.FromSeconds(5);
        Assert.Equal(normal, reader.NextWait(normal));
        signal.Publish(id);
        Assert.True(await reader.WaitAsync(normal, CancellationToken.None));
        Assert.Equal(TimeSpan.FromMilliseconds(10), reader.NextWait(TimeSpan.FromMilliseconds(10)));
        Assert.Equal(normal, unrelated.NextWait(normal));
        foreach (var delay in new[] { 50, 150, 400, 1000 })
        {
            Assert.Equal(TimeSpan.FromMilliseconds(delay), reader.NextWait(normal));
            Assert.False(await reader.WaitAsync(TimeSpan.FromMilliseconds(1), CancellationToken.None));
        }
        Assert.Equal(normal, reader.NextWait(normal));
    }

    [Fact]
    public async Task CommitBetweenReadAndWaitIsRetainedAndDuplicateNotificationsAreCoalesced()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        using var signal = Signal(services);
        var id = Guid.NewGuid();
        using var observation = signal.Observe(id);
        for (var i = 0; i < 1000; i++) signal.Publish(id);
        Assert.True(await observation.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.False(await observation.WaitAsync(TimeSpan.FromMilliseconds(20), CancellationToken.None));
    }

    [Fact]
    public async Task EachActiveReaderWakesButOtherSubmissionsDoNot()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        using var signal = Signal(services);
        var id = Guid.NewGuid();
        using var a = signal.Observe(id);
        using var b = signal.Observe(id);
        using var other = signal.Observe(Guid.NewGuid());
        var first = a.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        var second = b.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        signal.Publish(id);
        Assert.True(await first.WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.True(await second.WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.False(await other.WaitAsync(TimeSpan.FromMilliseconds(20), CancellationToken.None));
    }

    [Fact]
    public async Task DisposedReaderDoesNotRetainACompletionForFutureRequests()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        using var signal = Signal(services);
        var id = Guid.NewGuid();
        var old = signal.Observe(id);
        old.Dispose();
        old.Dispose();
        signal.Publish(id);
        using var fresh = signal.Observe(id);
        Assert.False(await fresh.WaitAsync(TimeSpan.FromMilliseconds(20), CancellationToken.None));
        signal.Publish(id);
        Assert.True(await fresh.WaitAsync(TimeSpan.FromSeconds(1), CancellationToken.None));
    }

    [Fact]
    public async Task RequestCancellationStopsTheWait()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        using var signal = Signal(services);
        using var observation = signal.Observe(Guid.NewGuid());
        using var canceled = new CancellationTokenSource();
        var wait = observation.WaitAsync(TimeSpan.FromSeconds(5), canceled.Token);
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
    }

    [RedisFact]
    [Trait("Category", "Redis")]
    public async Task CommittedVerdictWakesAReaderOnAnotherReplicaWithoutPolling()
    {
        using var connectionA = await ConnectionMultiplexer.ConnectAsync(RedisFactAttribute.ConnectionString());
        using var connectionB = await ConnectionMultiplexer.ConnectAsync(RedisFactAttribute.ConnectionString());
        using var servicesA = new ServiceCollection().AddSingleton<IConnectionMultiplexer>(connectionA).BuildServiceProvider();
        using var servicesB = new ServiceCollection().AddSingleton<IConnectionMultiplexer>(connectionB).BuildServiceProvider();
        var ns = Guid.NewGuid().ToString("N");
        using var a = Signal(servicesA, ns);
        using var b = Signal(servicesB, ns);
        using var isolated = Signal(servicesB, ns + "-other");
        await a.StartAsync(CancellationToken.None);
        await b.StartAsync(CancellationToken.None);
        await isolated.StartAsync(CancellationToken.None);
        try
        {
            for (var i = 0; i < 100 && (a.RecoveryInterval.TotalSeconds < 5 || b.RecoveryInterval.TotalSeconds < 5 || isolated.RecoveryInterval.TotalSeconds < 5); i++)
                await Task.Delay(20);
            Assert.Equal(TimeSpan.FromSeconds(5), a.RecoveryInterval);
            Assert.Equal(TimeSpan.FromSeconds(5), b.RecoveryInterval);
            Assert.Equal(TimeSpan.FromSeconds(5), isolated.RecoveryInterval);
            var id = Guid.NewGuid();
            using var remote = b.Observe(id);
            using var otherEnvironment = isolated.Observe(id);
            var received = remote.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            a.Publish(id);
            Assert.True(await received.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.False(await otherEnvironment.WaitAsync(TimeSpan.FromMilliseconds(50), CancellationToken.None));
        }
        finally
        {
            await a.StopAsync(CancellationToken.None);
            await b.StopAsync(CancellationToken.None);
            await isolated.StopAsync(CancellationToken.None);
        }
    }
}
