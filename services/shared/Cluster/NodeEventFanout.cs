using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace TaskForge.Cluster;

// Ephemeral notifications, not a second source of truth. Every API process
// receives its own copy. No Redis replication, no polling of application DBs.
internal sealed class NodeEventFanout(IConfiguration cfg, ILogger<NodeEventFanout> logger, string serviceName) : BackgroundService
{
    private sealed record Event(string Sender, string Topic, JsonElement Data);
    private readonly string sender = Guid.NewGuid().ToString("N");
    private readonly string exchange = $"tf.{cfg["Cluster:Namespace"]}.events.{serviceName}.v1";
    private readonly ConcurrentDictionary<string, Func<JsonElement, Task>> handlers = new();
    private readonly Channel<byte[]> outgoing = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(256)
        { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait });
    private volatile bool connected;
    internal bool Connected => connected;

    internal static void Add(IServiceCollection services, string serviceName)
    {
        services.AddSingleton(sp => new NodeEventFanout(sp.GetRequiredService<IConfiguration>(),
            sp.GetRequiredService<ILogger<NodeEventFanout>>(), serviceName));
        services.AddHostedService(sp => sp.GetRequiredService<NodeEventFanout>());
    }

    internal void Register(string topic, Func<JsonElement, Task> receive)
    {
        if (!handlers.TryAdd(topic, receive)) throw new InvalidOperationException("Duplicate event subscriber.");
    }
    internal void Publish<T>(string topic, T value)
    {
        // Bounded, nonblocking delivery: never turn a committed DB write into an
        // HTTP failure because a transient notification was not delivered.
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new Event(sender, topic, JsonSerializer.SerializeToElement(value)));
            if (!connected || bytes.Length > 1024 * 1024 || !outgoing.Writer.TryWrite(bytes))
                logger.LogWarning("NODE_EVENT_DROPPED Service={Service} Topic={Topic}", serviceName, topic);
        }
        catch (Exception ex) { logger.LogWarning("NODE_EVENT_SERIALIZE_FAILED Service={Service} ErrorType={ErrorType}", serviceName, ex.GetType().Name); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var session = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                var factory = new ConnectionFactory
                {
                    HostName = cfg["RabbitMq:Host"] ?? "rabbitmq", Port = cfg.GetValue("RabbitMq:Port", 5672),
                    VirtualHost = cfg["RabbitMq:VirtualHost"] ?? "/", UserName = cfg["RabbitMq:UserName"] ?? "taskforge",
                    Password = cfg["RabbitMq:Password"] ?? throw new InvalidOperationException("RabbitMQ password required"),
                    AutomaticRecoveryEnabled = false, RequestedHeartbeat = TimeSpan.FromSeconds(15),
                    RequestedConnectionTimeout = TimeSpan.FromSeconds(5)
                };
                var hosts = (cfg["RabbitMq:Hosts"] ?? factory.HostName).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                await using var connection = await factory.CreateConnectionAsync(hosts, cancellationToken: session.Token);
                await using var receive = await connection.CreateChannelAsync(cancellationToken: session.Token);
                await using var send = await connection.CreateChannelAsync(cancellationToken: session.Token);
                Task Shutdown(object _, ShutdownEventArgs __) { session.Cancel(); return Task.CompletedTask; }
                connection.ConnectionShutdownAsync += Shutdown;
                receive.ChannelShutdownAsync += Shutdown;
                send.ChannelShutdownAsync += Shutdown;
                await receive.ExchangeDeclareAsync(exchange, ExchangeType.Fanout, durable: true, autoDelete: false, cancellationToken: session.Token);
                var queue = await receive.QueueDeclareAsync(queue: "", durable: false, exclusive: true, autoDelete: true,
                    arguments: new Dictionary<string, object?> { ["x-message-ttl"] = 30000, ["x-max-length"] = 256 }, cancellationToken: session.Token);
                await receive.QueueBindAsync(queue.QueueName, exchange, "", cancellationToken: session.Token);
                var consumer = new AsyncEventingBasicConsumer(receive);
                consumer.ReceivedAsync += async (_, delivery) =>
                {
                    try
                    {
                        if (delivery.Body.Length > 1024 * 1024) return;
                        var msg = JsonSerializer.Deserialize<Event>(delivery.Body.Span);
                        if (msg is not null && msg.Sender != sender && handlers.TryGetValue(msg.Topic, out var handler))
                            await handler(msg.Data);
                    }
                    catch (Exception ex) { logger.LogWarning("NODE_EVENT_RECEIVE_FAILED Service={Service} ErrorType={ErrorType}", serviceName, ex.GetType().Name); }
                };
                await receive.BasicConsumeAsync(queue.QueueName, true, consumer, session.Token);
                connected = true;
                logger.LogInformation("NODE_EVENT_READY Service={Service}", serviceName);
                await foreach (var bytes in outgoing.Reader.ReadAllAsync(session.Token))
                    await send.BasicPublishAsync(exchange, "", mandatory: false,
                        basicProperties: new BasicProperties { ContentType = "application/json" }, body: bytes, cancellationToken: session.Token);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogWarning("NODE_EVENT_RECONNECT Service={Service} ErrorType={ErrorType}", serviceName, ex.GetType().Name); }
            finally
            {
                connected = false;
                while (outgoing.Reader.TryRead(out _)) { } // do not replay stale ephemeral messages
            }
            try { await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }
}
