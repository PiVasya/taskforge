using System.Text.Json;
using System.Threading.Channels;
using TaskForge.Cluster;

namespace TaskForge.Solutions.Api.Services.Results;

internal sealed record SubmissionLiveProgressRequest(
    string Kind,
    string? NodeCode = null,
    bool[]? Tests = null,
    string? Status = null,
    int? Score = null,
    bool? PassedAllTests = null,
    int? TestIndex = null,
    bool? Passed = null,
    Guid? OwnerUserId = null);

internal sealed record SubmissionLiveEvent(
    long Sequence,
    string Kind,
    string? NodeCode = null,
    int? TestIndex = null,
    bool? Passed = null,
    string? Status = null,
    int? Score = null,
    bool? PassedAllTests = null);

internal sealed class SubmissionLiveProgress
{
    private const string Topic = "code-submission-live-progress";
    private const int MaxSubmissions = 4096;
    private const int MaxEventsPerSubmission = 512;
    private static readonly TimeSpan Retention = TimeSpan.FromMinutes(10);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly object gate = new();
    private readonly Dictionary<Guid, State> states = new();
    private readonly NodeEventFanout? fanout;

    private sealed class State
    {
        internal long Sequence;
        internal Guid? OwnerUserId;
        internal DateTimeOffset UpdatedAt = DateTimeOffset.UtcNow;
        internal readonly Queue<SubmissionLiveEvent> Events = new();
        internal readonly HashSet<Subscription> Subscribers = new();
    }

    public SubmissionLiveProgress(IServiceProvider services, IConfiguration configuration)
    {
        if (configuration.GetValue("Cluster:NodeLocalRedis", false))
        {
            fanout = services.GetService<NodeEventFanout>();
            fanout?.Register(Topic, ReceiveFanoutAsync);
        }
    }

    internal void Publish(Guid submissionId, SubmissionLiveProgressRequest request)
    {
        if (submissionId == Guid.Empty) return;
        SetOwner(submissionId, request.OwnerUserId);
        AddRequest(submissionId, request);
        fanout?.Publish(Topic, new Envelope(submissionId, request));
    }

    internal bool? IsOwner(Guid submissionId, Guid userId)
    {
        lock (gate)
        {
            Prune(DateTimeOffset.UtcNow);
            return states.TryGetValue(submissionId, out var state) && state.OwnerUserId.HasValue
                ? state.OwnerUserId.Value == userId
                : null;
        }
    }

    internal bool HasFinished(Guid submissionId)
    {
        lock (gate)
        {
            Prune(DateTimeOffset.UtcNow);
            return states.TryGetValue(submissionId, out var state)
                && state.Events.Any(x => string.Equals(x.Kind, "finished", StringComparison.Ordinal));
        }
    }

    internal Subscription Observe(Guid submissionId, long afterSequence)
    {
        var subscription = new Subscription(this, submissionId);
        lock (gate)
        {
            Prune(DateTimeOffset.UtcNow);
            if (!states.TryGetValue(submissionId, out var state)) states[submissionId] = state = new State();
            state.Subscribers.Add(subscription);
            foreach (var evt in state.Events)
                if (evt.Sequence > afterSequence) subscription.TryWrite(evt);
        }
        return subscription;
    }

    private void Add(Guid submissionId, SubmissionLiveEvent incoming)
    {
        lock (gate)
        {
            var now = DateTimeOffset.UtcNow;
            Prune(now);
            if (!states.TryGetValue(submissionId, out var state)) states[submissionId] = state = new State();
            if (state.Events.Any(x => string.Equals(x.Kind, "finished", StringComparison.Ordinal))) return;
            if (string.Equals(incoming.Kind, "test", StringComparison.Ordinal)
                && state.Events.Any(x => string.Equals(x.Kind, "test", StringComparison.Ordinal) && x.TestIndex == incoming.TestIndex)) return;
            var evt = incoming with { Sequence = ++state.Sequence };
            state.UpdatedAt = now;
            state.Events.Enqueue(evt);
            while (state.Events.Count > MaxEventsPerSubmission) state.Events.Dequeue();
            foreach (var subscriber in state.Subscribers) subscriber.TryWrite(evt);
        }
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var id in states.Where(x => x.Value.Subscribers.Count == 0 && now - x.Value.UpdatedAt > Retention)
                     .Select(x => x.Key).ToArray()) states.Remove(id);
        if (states.Count < MaxSubmissions) return;
        foreach (var id in states.Where(x => x.Value.Subscribers.Count == 0).OrderBy(x => x.Value.UpdatedAt)
                     .Take(states.Count - MaxSubmissions + 1).Select(x => x.Key).ToArray()) states.Remove(id);
    }

    private Task ReceiveFanoutAsync(JsonElement data)
    {
        try
        {
            var envelope = data.Deserialize<Envelope>(JsonOptions);
            if (envelope is null || envelope.SubmissionId == Guid.Empty) return Task.CompletedTask;
            SetOwner(envelope.SubmissionId, envelope.Request.OwnerUserId);
            AddRequest(envelope.SubmissionId, envelope.Request);
        }
        catch (JsonException) { }
        return Task.CompletedTask;
    }

    private void SetOwner(Guid submissionId, Guid? ownerUserId)
    {
        if (!ownerUserId.HasValue || ownerUserId.Value == Guid.Empty) return;
        lock (gate)
        {
            if (!states.TryGetValue(submissionId, out var state)) states[submissionId] = state = new State();
            state.OwnerUserId = ownerUserId;
            state.UpdatedAt = DateTimeOffset.UtcNow;
        }
    }

    private void AddRequest(Guid submissionId, SubmissionLiveProgressRequest request)
    {
        if (string.Equals(request.Kind, "finished", StringComparison.Ordinal))
        {
            if (!HasKind(submissionId, "claimed"))
                Add(submissionId, new SubmissionLiveEvent(0, "claimed", request.NodeCode));
            if (!HasKind(submissionId, "testing"))
                Add(submissionId, new SubmissionLiveEvent(0, "testing", request.NodeCode));
            if (request.Tests is { Length: > 0 }) AddTests(submissionId, request.NodeCode, request.Tests);
        }
        if (string.Equals(request.Kind, "tests", StringComparison.Ordinal)
            && request.TestIndex is >= 1 and <= MaxEventsPerSubmission && request.Passed.HasValue)
            Add(submissionId, new SubmissionLiveEvent(0, "test", request.NodeCode, request.TestIndex, request.Passed));
        Add(submissionId, new SubmissionLiveEvent(0, request.Kind, request.NodeCode,
            Status: request.Status, Score: request.Score, PassedAllTests: request.PassedAllTests));
        if (!string.Equals(request.Kind, "finished", StringComparison.Ordinal) && request.Tests is { Length: > 0 })
            AddTests(submissionId, request.NodeCode, request.Tests, request.TestIndex ?? 1);
    }

    private bool HasKind(Guid submissionId, string kind)
    {
        lock (gate) return states.TryGetValue(submissionId, out var state)
            && state.Events.Any(x => string.Equals(x.Kind, kind, StringComparison.Ordinal));
    }

    private void AddTests(Guid submissionId, string? nodeCode, bool[] tests, int firstTestIndex = 1)
    {
        for (var index = 0; index < Math.Min(tests.Length, MaxEventsPerSubmission); index++)
            Add(submissionId, new SubmissionLiveEvent(0, "test", nodeCode, firstTestIndex + index, tests[index]));
    }

    public sealed record Envelope(Guid SubmissionId, SubmissionLiveProgressRequest Request);

    internal sealed class Subscription(SubmissionLiveProgress owner, Guid submissionId) : IDisposable
    {
        private readonly Channel<SubmissionLiveEvent> events = Channel.CreateBounded<SubmissionLiveEvent>(
            new BoundedChannelOptions(MaxEventsPerSubmission)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest,
                AllowSynchronousContinuations = false
            });

        internal bool TryWrite(SubmissionLiveEvent evt) => events.Writer.TryWrite(evt);
        internal ValueTask<SubmissionLiveEvent> ReadAsync(CancellationToken ct) => events.Reader.ReadAsync(ct);
        public void Dispose()
        {
            lock (owner.gate)
                if (owner.states.TryGetValue(submissionId, out var state)) state.Subscribers.Remove(this);
            events.Writer.TryComplete();
        }
    }
}
