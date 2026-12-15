using System.Security.Cryptography;
using System.Text;
using StackExchange.Redis;
using TaskForge.Solutions.Api.Contracts;

namespace TaskForge.Solutions.Api.Services.Energy;

// Node-local quota owner. Never reuse the shared Redis multiplexer (which
// still carries security state and cross-node notifications during transition).
internal sealed partial class NodeTopEnergy : IAsyncDisposable
{
    private static readonly string Script = LoadScript("TopEnergy");
    private static readonly string TaskScript = LoadScript("TaskEnergy");
    private static readonly string DueScript = LoadScript("TaskEnergyDue");
    private readonly ConfigurationOptions? options;
    private Lazy<Task<ConnectionMultiplexer>>? connection;
    private readonly IDatabase? suppliedDatabase;

    public NodeTopEnergy(IConfiguration cfg)
    {
        if (cfg.GetValue("Database:MigrationJobOnly", false)) return;
        if (cfg["Quotas:Top:Storage"] != "NodeRedis" || cfg["Quotas:Tasks:Storage"] != "NodeRedis")
            throw new InvalidOperationException("Both quota buckets require node-local Redis; database quota mode is retired.");
        var node = cfg["EnergyRedis:Node"];
        var password = cfg["EnergyRedis:Password"];
        if (string.IsNullOrWhiteSpace(node) || string.IsNullOrWhiteSpace(password))
            throw new InvalidOperationException("Node energy Redis configuration is incomplete.");
        options = new ConfigurationOptions
        {
            Password = password,
            AbortOnConnectFail = false,
            ConnectTimeout = 2000,
            SyncTimeout = 2000,
            AsyncTimeout = 2000,
            BacklogPolicy = BacklogPolicy.FailFast,
            ResolveDns = true
        };
        options.EndPoints.Add(ServiceName(node), 6379);
        connection = NewConnection();
    }

    // Internal dependency seam for integration tests against disposable Redis.
    // No runtime configuration can override the node-derived service address.
    internal NodeTopEnergy(IDatabase database) => suppliedDatabase = database;

    private Lazy<Task<ConnectionMultiplexer>> NewConnection() =>
        new(() => ConnectionMultiplexer.ConnectAsync(options!));

    internal static string ServiceName(string node) => "energy-redis-" +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(node))).ToLowerInvariant()[..16];

    private static string LoadScript(string name)
    {
        using var stream = typeof(NodeTopEnergy).Assembly.GetManifestResourceStream($"TaskForge.Solutions.{name}.lua")
            ?? throw new InvalidOperationException("Energy script is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    internal Task<QuotaMutationResult> ExecuteAsync(Guid user, string operation, int capacity,
        TimeSpan interval, int amount, Guid? view, TimeSpan viewTtl, CancellationToken ct)
    {
        return WithDatabaseAsync(db => ExecuteAsync(db, user, operation, capacity, interval, amount, view, viewTtl, ct), ct);
    }

    private async Task<T> WithDatabaseAsync<T>(Func<IDatabase, Task<T>> action, CancellationToken ct)
    {
        var current = Volatile.Read(ref connection);
        try
        {
            if (suppliedDatabase is not null) return await action(suppliedDatabase);
            if (current is null) throw new InvalidOperationException("Node energy Redis is not configured for this process.");
            var client = await current.Value.WaitAsync(ct);
            return await action(client.GetDatabase());
        }
        catch (RedisException ex)
        {
            // A connected multiplexer reconnects to the same Service itself.
            // A faulted initial connection must not poison the singleton forever.
            if (current is not null && current.IsValueCreated && current.Value.IsFaulted)
                Interlocked.CompareExchange(ref connection, NewConnection(), current);
            throw new NodeEnergyUnavailableException(ex);
        }
    }

    internal static async Task<QuotaMutationResult> ExecuteAsync(IDatabase database, Guid user, string operation,
        int capacity, TimeSpan interval, int amount, Guid? view, TimeSpan viewTtl, CancellationToken ct)
    {
        var key = $"energy:top:{user:N}";
        RedisKey[] keys = view.HasValue && view.Value != Guid.Empty
            ? [key, $"{key}:view:{view.Value:N}"] : [key];
        RedisValue[] args = [operation, capacity, (long)interval.TotalMilliseconds,
            System.Math.Clamp(amount, 1, capacity), (long)viewTtl.TotalMilliseconds];
        ct.ThrowIfCancellationRequested();
        var result = await TaskForgeLatency.MeasureAsync("redis", "energy.top", () =>
            database.ScriptEvaluateAsync(Script, keys, args).WaitAsync(ct));
        var values = (RedisResult[])result!;
        var remaining = (int)(long)values[1];
        return new QuotaMutationResult((long)values[0] == 1,
            new QuotaView("top", remaining, capacity, (int)(long)values[2],
                DateTimeOffset.FromUnixTimeMilliseconds((long)values[3]), remaining > 0));
    }

    public async ValueTask DisposeAsync()
    {
        if (connection?.IsValueCreated == true)
        {
            try { (await connection.Value).Dispose(); }
            catch (RedisException) { }
        }
    }
}

internal sealed class NodeEnergyUnavailableException(Exception inner) : Exception("Local energy Redis unavailable.", inner) { }
