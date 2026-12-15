using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace TaskForge.Shared.Messaging;

internal enum OperationCommitResult { Committed, Busy, Unavailable, Rejected }

// The owner DB remains authoritative. Queue messages contain only the operation ID.
// A transaction-scoped lock uses the same key as the worker's existing session
// lock. A consumer cannot conclude that the row is absent before admission commits.
internal sealed class OperationDispatch(IConfiguration cfg, ILogger<OperationDispatch> logger)
{
    internal const string GraphMetadata = "taskforge.operations.graph.metadata.v1";
    internal const string GraphContent = "taskforge.operations.graph.content.v1";
    internal const string AccountLifecycle = "taskforge.operations.account.lifecycle.v1";
    internal const string AccountAnalysis = "taskforge.operations.account.analysis.v1";
    internal static string GraphQueue(string lane) => lane == "metadata" ? GraphMetadata : GraphContent;

    internal async Task<OperationCommitResult> CommitAsync(DbContext db, string queue, string lockName, Guid id,
        CancellationToken ct, Func<CancellationToken, Task<bool>>? prepare = null)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await TryAcquireAdmissionLockAsync(db, tx, lockName, ct)) return OperationCommitResult.Busy;
        if (prepare is not null && !await prepare(ct)) return OperationCommitResult.Rejected;
        await db.SaveChangesAsync(ct);

        // Confirm a persistent routed message BEFORE committing the row. If
        // publication fails, disposing the transaction rolls back admission.
        // If commit fails after confirmation, the consumer sees no new row once
        // the transaction lock is released, or sees the committed row and runs it.
        using (var budget = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            budget.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                await using var connection = await ConnectAsync(budget.Token);
                await using var channel = await ConfirmedChannelAsync(connection, budget.Token);
                await DeclareAsync(channel, queue, budget.Token);
                await PublishAsync(channel, queue, id, budget.Token);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("OPERATION_DISPATCH_UNAVAILABLE Queue={Queue} ErrorType={ErrorType}", queue, ex.GetType().Name);
                return OperationCommitResult.Unavailable;
            }
        }
        await tx.CommitAsync(ct);
        return OperationCommitResult.Committed;
    }

    internal static async Task<bool> TryAcquireAdmissionLockAsync(DbContext db, IDbContextTransaction tx,
        string lockName, CancellationToken ct)
    {
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = tx.GetDbTransaction();
        command.CommandText = "SELECT pg_try_advisory_xact_lock(@key)";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "key";
        parameter.Value = BinaryPrimitives.ReadInt64LittleEndian(SHA256.HashData(Encoding.UTF8.GetBytes(lockName)));
        command.Parameters.Add(parameter);
        return await command.ExecuteScalarAsync(ct) is true;
    }

    // Reconcile pending owner rows once per broker session (startup/reconnect),
    // not on a timer. Normal idle operation blocks on the pushed deliveries.
    // The existing per-operation advisory lock and durable terminal state fence
    // duplicate deliveries and ensure another replica can resume after failure.
    internal async Task ConsumeAsync(string queue, Func<CancellationToken, Task<Guid[]>> recover,
        Func<Guid, CancellationToken, Task<bool>> run, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var session = CancellationTokenSource.CreateLinkedTokenSource(stop);
                await using var connection = await ConnectAsync(session.Token);
                await using var channel = await ConfirmedChannelAsync(connection, session.Token);
                var mailbox = System.Threading.Channels.Channel.CreateBounded<(ulong Tag, Guid Id)>(1);
                void EndSession()
                {
                    mailbox.Writer.TryComplete();
                    session.Cancel();
                }
                connection.ConnectionShutdownAsync += (_, _) => { EndSession(); return Task.CompletedTask; };
                channel.ChannelShutdownAsync += (_, _) => { EndSession(); return Task.CompletedTask; };
                await DeclareAsync(channel, queue, session.Token);
                var ids = await recover(session.Token);
                foreach (var id in ids)
                    await PublishAsync(channel, queue, id, session.Token);
                logger.LogInformation("OPERATION_DISPATCH_RECOVER Queue={Queue} Pending={Count}", queue, ids.Length);
                await channel.BasicQosAsync(0, 1, false, session.Token);
                var consumer = new AsyncEventingBasicConsumer(channel);
                consumer.UnregisteredAsync += (_, _) => { EndSession(); return Task.CompletedTask; };
                consumer.ReceivedAsync += (_, delivery) =>
                {
                    // Copy only the 16-byte ID before the callback returns.
                    var id = delivery.Body.Length == 16 ? new Guid(delivery.Body.Span) : Guid.Empty;
                    if (!mailbox.Writer.TryWrite((delivery.DeliveryTag, id))) EndSession();
                    return Task.CompletedTask;
                };
                await channel.BasicConsumeAsync(queue, false, consumer, session.Token);
                logger.LogInformation("OPERATION_DISPATCH_SUBSCRIBED Queue={Queue}", queue);
                await foreach (var delivery in mailbox.Reader.ReadAllAsync(session.Token))
                {
                    if (delivery.Id == Guid.Empty)
                    {
                        logger.LogWarning("OPERATION_DISPATCH_INVALID Queue={Queue}", queue);
                        await channel.BasicRejectAsync(delivery.Tag, false, session.Token);
                        continue;
                    }
                    bool done;
                    // Losing the broker must not cancel an already running owner
                    // operation. A redelivery is fenced by its existing lock.
                    try { done = await run(delivery.Id, stop); }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        logger.LogWarning("OPERATION_DISPATCH_RETRY Queue={Queue} ErrorType={ErrorType}", queue, ex.GetType().Name);
                        done = false;
                    }
                    session.Token.ThrowIfCancellationRequested();
                    if (done)
                        await channel.BasicAckAsync(delivery.Tag, false, session.Token);
                    else
                    {
                        // Only an actual outstanding message is retried. Never
                        // query the owner DB merely to discover an empty queue.
                        await Task.Delay(TimeSpan.FromSeconds(3), session.Token);
                        await channel.BasicRejectAsync(delivery.Tag, true, session.Token);
                    }
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogWarning("OPERATION_DISPATCH_RECONNECT Queue={Queue} ErrorType={ErrorType}", queue, ex.GetType().Name); }
            try { await Task.Delay(TimeSpan.FromSeconds(3), stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
        }
    }

    private async Task<IConnection> ConnectAsync(CancellationToken ct)
    {
        var factory = new ConnectionFactory
        {
            HostName = cfg["RabbitMq:Host"] ?? "rabbitmq",
            Port = cfg.GetValue("RabbitMq:Port", 5672),
            VirtualHost = cfg["RabbitMq:VirtualHost"] ?? "/",
            UserName = cfg["RabbitMq:UserName"] ?? "taskforge",
            Password = cfg["RabbitMq:Password"] ?? throw new InvalidOperationException("RabbitMQ password required"),
            AutomaticRecoveryEnabled = false,
            RequestedHeartbeat = TimeSpan.FromSeconds(15),
            RequestedConnectionTimeout = TimeSpan.FromSeconds(5)
        };
        var hosts = (cfg["RabbitMq:Hosts"] ?? factory.HostName).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return await factory.CreateConnectionAsync(hosts, cancellationToken: ct);
    }

    private static Task<IChannel> ConfirmedChannelAsync(IConnection connection, CancellationToken ct) =>
        connection.CreateChannelAsync(new CreateChannelOptions(publisherConfirmationsEnabled: true,
            publisherConfirmationTrackingEnabled: true, outstandingPublisherConfirmationsRateLimiter: null), ct);

    private static async Task DeclareAsync(IChannel channel, string queue, CancellationToken ct) =>
        await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?>
            {
                ["x-queue-type"] = "classic",
                // Graph operations may run for up to four hours. Keep the
                // delivery unacknowledged until owner-side terminal state.
                ["x-consumer-timeout"] = 21600000
            }, cancellationToken: ct);

    private static async Task PublishAsync(IChannel channel, string queue, Guid id, CancellationToken ct) =>
        await channel.BasicPublishAsync("", queue, mandatory: true,
            basicProperties: new BasicProperties { Persistent = true, ContentType = "application/octet-stream", MessageId = id.ToString("D") },
            body: id.ToByteArray(), cancellationToken: ct);
}
