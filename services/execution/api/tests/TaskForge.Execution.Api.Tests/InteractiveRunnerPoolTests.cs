using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using TaskForge.Execution.Api.Services.Interactive;
using Xunit;

namespace TaskForge.Execution.Api.Tests;

public sealed class InteractiveRunnerPoolTests
{
    [Fact]
    public async Task BusySandboxIsSkippedAndSourceUsesOnlyTheReservedConnection()
    {
        await using var first = new RunnerPeer(alwaysBusy: true);
        await using var second = new RunnerPeer();
        var pool = Pool(first, second);
        using var reserved = await pool.ReserveAsync("python-runner", CancellationToken.None);
        await reserved.GetStream().WriteAsync("{\"type\":\"start\",\"code\":\"fixture\"}\n"u8.ToArray());
        var start = await second.Start.Task.WaitAsync(TimeSpan.FromSeconds(3));
        using var document = JsonDocument.Parse(start);
        Assert.Equal("fixture", document.RootElement.GetProperty("code").GetString());
        Assert.Equal(0, first.StartMessages);
        Assert.Equal(1, second.Active);
    }

    [Fact]
    public async Task ConcurrentApiSessionsReserveDifferentSandboxesAndReleaseIndependently()
    {
        await using var first = new RunnerPeer();
        await using var second = new RunnerPeer();
        var pool = Pool(first, second);
        var clients = await Task.WhenAll(
            pool.ReserveAsync("python-runner", CancellationToken.None),
            Pool(first, second).ReserveAsync("python-runner", CancellationToken.None));
        try
        {
            Assert.Equal(1, first.Active);
            Assert.Equal(1, second.Active);
            Assert.Equal(1, first.MaximumActive);
            Assert.Equal(1, second.MaximumActive);
            clients[0].Dispose();
            await Task.WhenAny(first.Released.Task, second.Released.Task).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(1, first.Active + second.Active);
            using var replacement = await pool.ReserveAsync("python-runner", CancellationToken.None);
            Assert.Equal(1, first.Active);
            Assert.Equal(1, second.Active);
        }
        finally
        {
            foreach (var client in clients) client.Dispose();
        }
    }

    [Fact]
    public async Task EntirelyBusyPoolIsReportedWithoutSendingSource()
    {
        await using var first = new RunnerPeer(alwaysBusy: true);
        await using var second = new RunnerPeer(alwaysBusy: true);
        var error = await Assert.ThrowsAsync<InteractiveRunnerPoolException>(() =>
            Pool(first, second).ReserveAsync("python-runner", CancellationToken.None));
        Assert.True(error.Busy);
        Assert.Equal(0, first.StartMessages + second.StartMessages);
    }

    [Fact]
    public async Task UnresponsivePeerHasABoundedDeadlineAndConnectionIsClosed()
    {
        await using var peer = new RunnerPeer(silent: true);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["InteractiveSessions:ConnectTimeoutMs"] = "100",
            ["InteractiveSessions:PoolTimeoutMs"] = "500"
        }).Build();
        var error = await Assert.ThrowsAsync<InteractiveRunnerPoolException>(() =>
            Pool([peer], config).ReserveAsync("python-runner", CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.False(error.Busy);
        await peer.Released.Task.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task BrowserCannotChooseAnotherHostAndDnsCannotEscapeThePrivateNetwork()
    {
        var config = new ConfigurationBuilder().Build();
        var connected = false;
        var pool = new InteractiveRunnerPool(config,
            (host, _) => Task.FromResult(new[] { IPAddress.Parse("203.0.113.1") }),
            (_, _) => { connected = true; throw new InvalidOperationException(); }, _ => { });
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            pool.ReserveAsync("http://identity-api:8080", CancellationToken.None));
        await Assert.ThrowsAsync<InteractiveRunnerPoolException>(() =>
            pool.ReserveAsync("python-runner", CancellationToken.None));
        Assert.False(connected);
    }

    private static InteractiveRunnerPool Pool(params RunnerPeer[] peers) =>
        Pool(peers, new ConfigurationBuilder().Build());

    private static InteractiveRunnerPool Pool(RunnerPeer[] peers, IConfiguration configuration) =>
        new(configuration,
            (name, _) =>
            {
                Assert.Equal("python-runner-pool", name);
                return Task.FromResult(Enumerable.Range(1, peers.Length)
                    .Select(index => IPAddress.Parse($"10.42.0.{index}")).ToArray());
            },
            async (address, token) =>
            {
                var client = new TcpClient { NoDelay = true };
                try
                {
                    await client.ConnectAsync(IPAddress.Loopback,
                        peers[address.GetAddressBytes()[3] - 1].Port, token);
                    return client;
                }
                catch { client.Dispose(); throw; }
            }, _ => { });

    // These are actual TCP peers. They model only the reservation wire contract;
    // runner tests separately exercise the production sandbox admission gate.
    private sealed class RunnerPeer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly List<Task> _connections = [];
        private readonly bool _alwaysBusy;
        private readonly bool _silent;
        private readonly Task _loop;
        private int _active;
        private int _starts;
        internal int Active => Volatile.Read(ref _active);
        internal int MaximumActive { get; private set; }
        internal int StartMessages => Volatile.Read(ref _starts);
        internal int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        internal TaskCompletionSource<string> Start { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal RunnerPeer(bool alwaysBusy = false, bool silent = false)
        {
            _alwaysBusy = alwaysBusy;
            _silent = silent;
            _listener.Start();
            _loop = RunAsync();
        }

        private async Task RunAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    _connections.Add(HandleAsync(client));
                }
            }
            catch (OperationCanceledException) { }
        }

        private async Task HandleAsync(TcpClient client)
        {
            using var owner = client;
            using var reader = new StreamReader(client.GetStream());
            var entered = false;
            try
            {
                Assert.Equal("{\"type\":\"reserve\"}", await reader.ReadLineAsync(_stop.Token));
                if (_silent)
                {
                    await reader.ReadLineAsync(_stop.Token);
                    return;
                }
                entered = !_alwaysBusy && Interlocked.CompareExchange(ref _active, 1, 0) == 0;
                if (entered) MaximumActive = Math.Max(MaximumActive, Active);
                await client.GetStream().WriteAsync(Encoding.UTF8.GetBytes(
                    entered ? "{\"type\":\"reserved\"}\n" : "{\"type\":\"busy\"}\n"), _stop.Token);
                if (!entered) return;
                while (await reader.ReadLineAsync(_stop.Token) is { } line)
                {
                    Interlocked.Increment(ref _starts);
                    Start.TrySetResult(line);
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            finally
            {
                if (entered) Interlocked.Exchange(ref _active, 0);
                if (entered || _silent) Released.TrySetResult();
            }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            await _loop;
            await Task.WhenAll(_connections);
            _listener.Stop();
            _stop.Dispose();
        }
    }
}
