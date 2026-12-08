using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace TaskForge.Execution.Api.Services.Interactive;

/// <summary>
/// Discovers runner Pods once for a new session and reserves their existing
/// one-job gate over the same TCP connection that will carry that session.
/// DNS supplies endpoints; there is no worker registry, health polling or lease
/// that could expire while a user process still owns the sandbox.
/// </summary>
internal sealed class InteractiveRunnerPool
{
    private const int RunnerPort = 9090;
    private const int MaximumCandidates = 64;
    private const int MaximumReplyBytes = 256;
    private static readonly byte[] ReserveMessage = "{\"type\":\"reserve\"}\n"u8.ToArray();
    private readonly string _serviceSuffix;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolve;
    private readonly Func<IPAddress, CancellationToken, Task<TcpClient>> _connect;
    private readonly Action<IPAddress[]> _shuffle;
    private readonly TimeSpan _attemptTimeout;
    private readonly TimeSpan _totalTimeout;
    private readonly TimeProvider _timeProvider;

    internal InteractiveRunnerPool(IConfiguration configuration)
        : this(configuration, (name, token) => Dns.GetHostAddressesAsync(name, token),
            ConnectPodAsync, addresses => Random.Shared.Shuffle(addresses)) { }

    internal InteractiveRunnerPool(
        IConfiguration configuration,
        Func<string, CancellationToken, Task<IPAddress[]>> resolve,
        Func<IPAddress, CancellationToken, Task<TcpClient>> connect,
        Action<IPAddress[]> shuffle,
        TimeProvider? timeProvider = null)
    {
        // This is a fixed Kubernetes Service suffix, not a URL supplied by a
        // browser or a list of arbitrary hosts stored in a session payload.
        _serviceSuffix = configuration["InteractiveSessions:PoolServiceSuffix"] ?? "-pool";
        if (_serviceSuffix is not "" and not "-pool")
            throw new InvalidOperationException("Unsupported interactive runner pool suffix.");
        _resolve = resolve;
        _connect = connect;
        _shuffle = shuffle;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _attemptTimeout = TimeSpan.FromMilliseconds(Math.Clamp(
            configuration.GetValue("InteractiveSessions:ConnectTimeoutMs", 1500), 100, 5000));
        _totalTimeout = TimeSpan.FromMilliseconds(Math.Clamp(
            configuration.GetValue("InteractiveSessions:PoolTimeoutMs", 8000), 500, 30000));
    }

    internal async Task<TcpClient> ReserveAsync(string runnerService, CancellationToken cancellationToken)
    {
        if (runnerService is not "cpp-runner" and not "csharp-runner" and not "java-runner"
            and not "python-runner" and not "pascal-runner")
            throw new InvalidOperationException("Unsupported interactive runner service.");

        using var totalDeadline = new CancellationTokenSource(_totalTimeout, _timeProvider);
        using var total = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, totalDeadline.Token);
        var busy = 0;
        var unavailable = 0;
        try
        {
            var addresses = (await _resolve(runnerService + _serviceSuffix, total.Token))
                .Select(address => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address)
                .Distinct().ToArray();
            if (addresses.Length == 0 || addresses.Any(address => !IsPrivateAddress(address)))
                throw new InteractiveRunnerPoolException(false);
            _shuffle(addresses);
            // A bounded scan cannot claim that an unvisited part of a large
            // pool is busy. Report temporary unavailability in that case.
            if (addresses.Length > MaximumCandidates) unavailable++;
            foreach (var address in addresses.Take(MaximumCandidates))
            {
                total.Token.ThrowIfCancellationRequested();
                using var attemptDeadline = new CancellationTokenSource(_attemptTimeout, _timeProvider);
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(total.Token, attemptDeadline.Token);
                TcpClient? client = null;
                try
                {
                    client = await _connect(address, attempt.Token);
                    var stream = client.GetStream();
                    await stream.WriteAsync(ReserveMessage, attempt.Token);
                    var reply = await ReadReplyAsync(stream, attempt.Token);
                    if (reply == "reserved")
                    {
                        var reserved = client;
                        client = null;
                        return reserved;
                    }
                    if (reply == "busy") busy++;
                    else unavailable++;
                }
                catch (Exception ex) when (ex is SocketException or IOException or JsonException or OperationCanceledException)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    unavailable++;
                }
                finally
                {
                    // Closing a failed reservation releases that Pod's gate.
                    client?.Dispose();
                }
            }
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            unavailable++;
        }
        throw new InteractiveRunnerPoolException(busy > 0 && unavailable == 0);
    }

    private static async Task<TcpClient> ConnectPodAsync(IPAddress address, CancellationToken cancellationToken)
    {
        var client = new TcpClient(address.AddressFamily) { NoDelay = true };
        try
        {
            await client.ConnectAsync(address, RunnerPort, cancellationToken);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static async Task<string?> ReadReplyAsync(Stream stream, CancellationToken cancellationToken)
    {
        // Do not buffer beyond the reservation line: the same connection is
        // subsequently handed to the normal terminal relay.
        var buffer = new byte[MaximumReplyBytes];
        for (var length = 0; length < buffer.Length; length++)
        {
            if (await stream.ReadAsync(buffer.AsMemory(length, 1), cancellationToken) != 1)
                return null;
            if (buffer[length] != (byte)'\n') continue;
            using var document = JsonDocument.Parse(buffer.AsMemory(0, length));
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
                    ? type.GetString() : null;
        }
        return null;
    }

    private static bool IsPrivateAddress(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return address.AddressFamily switch
        {
            AddressFamily.InterNetwork => bytes[0] == 10
                || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
                || (bytes[0] == 192 && bytes[1] == 168),
            AddressFamily.InterNetworkV6 => (bytes[0] & 0xfe) == 0xfc,
            _ => false
        };
    }
}

internal sealed class InteractiveRunnerPoolException(bool busy) : IOException("Interactive runner pool unavailable.")
{
    internal bool Busy { get; } = busy;
}
