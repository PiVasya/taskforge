using System.Threading.Channels;
using StackExchange.Redis;
using TaskForge.Cluster;

namespace TaskForge.Solutions.Api.Services.Results;

// Notifications only wake a reader; the committed Solutions row remains the
// source of truth. No result, submitted source or authorization data crosses Redis.
// Observe before reading the row so a commit between the read and wait is not lost.
internal sealed class SubmissionCompletionSignal(
    IServiceProvider services, IConfiguration configuration, ILogger<SubmissionCompletionSignal> logger) : BackgroundService
{
    private readonly object gate = new();
    private readonly Dictionary<Guid, HashSet<Subscription>> observers = new();
    private readonly RedisChannel channel = RedisChannel.Literal(
        TaskForgeCache.Key("solutions:completion:v1", configuration["Cluster:Namespace"] ?? "local"));
    private IConnectionMultiplexer? redis;
    private ISubscriber? subscriber;

    private NodeEventFanout? fanout;
    internal TimeSpan RecoveryInterval => fanout?.Connected == true || (redis?.IsConnected == true && subscriber is not null)
        ? TimeSpan.FromSeconds(5) : TimeSpan.FromMilliseconds(500);

    internal Subscription Observe(Guid submissionId)
    {
        var subscription = new Subscription(this, submissionId);
        lock (gate)
        {
            if (!observers.TryGetValue(submissionId, out var set))
                observers.Add(submissionId, set = []);
            set.Add(subscription);
        }
        return subscription;
    }

    internal void Publish(Guid submissionId)
    {
        Notify(submissionId);
        if (configuration.GetValue("Cluster:NodeLocalRedis", false)) { fanout?.Publish("submission-completed", submissionId); return; }
        try
        {
            // Best-effort wakeup, never part of the verdict transaction and never
            // a new reason to fail a committed result during a Redis interruption.
            subscriber?.Publish(channel, submissionId.ToString("N"), CommandFlags.FireAndForget);
        }
        catch (Exception ex) when (ex is RedisException or ObjectDisposedException)
        {
            logger.LogWarning("Submission completion notification unavailable: {ErrorType}", ex.GetType().Name);
        }
    }

    private void Notify(Guid submissionId)
    {
        lock (gate)
            if (observers.TryGetValue(submissionId, out var set))
                foreach (var subscription in set) subscription.Wake();
    }

    private void Remove(Subscription subscription)
    {
        lock (gate)
        {
            if (!observers.TryGetValue(subscription.Id, out var set)) return;
            set.Remove(subscription);
            if (set.Count == 0) observers.Remove(subscription.Id);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (configuration.GetValue("Cluster:NodeLocalRedis", false))
        {
            fanout = services.GetRequiredService<NodeEventFanout>();
            fanout.Register("submission-completed", data =>
            {
                if (data.TryGetGuid(out var id)) Notify(id);
                return Task.CompletedTask;
            });
            return;
        }
        Action<RedisChannel, RedisValue> receive = (_, value) =>
        {
            if (Guid.TryParseExact(value.ToString(), "N", out var id)) Notify(id);
        };
        while (!stoppingToken.IsCancellationRequested)
        {
            ISubscriber? active = null;
            try
            {
                redis = services.GetService<IConnectionMultiplexer>();
                if (redis is null) return; // Local wakeups and bounded DB rereads still work.
                active = redis.GetSubscriber();
                await active.SubscribeAsync(channel, receive).WaitAsync(stoppingToken);
                subscriber = active;
                // StackExchange.Redis re-establishes the subscription after reconnect.
                await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is RedisException or ObjectDisposedException)
            {
                logger.LogWarning("Submission completion subscription will retry: {ErrorType}", ex.GetType().Name);
            }
            finally
            {
                subscriber = null;
                if (active is not null)
                    try { await active.UnsubscribeAsync(channel, receive); }
                    catch (Exception ex) when (ex is RedisException or ObjectDisposedException) { }
            }
            try { await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    internal sealed class Subscription(SubmissionCompletionSignal owner, Guid id) : IDisposable
    {
        private readonly Channel<bool> pending = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
        {
            SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.DropWrite,
            AllowSynchronousContinuations = false
        });
        internal Guid Id => id;
        internal void Wake() => pending.Writer.TryWrite(true);

        // The publishing node committed, but another pgEdge primary can still
        // read Pending. Only readers that received the event and then observed
        // a stale row get a short, bounded retry sequence.
        private static readonly int[] ReplicaRetryMs = [50, 150, 400, 1000];
        private int replicaRetry = -1;

        internal TimeSpan NextWait(TimeSpan maximum)
        {
            if (replicaRetry < 0 || replicaRetry >= ReplicaRetryMs.Length) return maximum;
            var retry = TimeSpan.FromMilliseconds(ReplicaRetryMs[replicaRetry]);
            return retry < maximum ? retry : maximum;
        }

        internal async Task<bool> WaitAsync(TimeSpan recoveryInterval, CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(NextWait(recoveryInterval));
            try
            {
                await pending.Reader.ReadAsync(timeout.Token);
                if (replicaRetry < 0) replicaRetry = 0;
                return true;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                if (replicaRetry >= 0 && replicaRetry < ReplicaRetryMs.Length) replicaRetry++;
                return false;
            }
        }

        public void Dispose()
        {
            owner.Remove(this);
            pending.Writer.TryComplete();
        }
    }
}
