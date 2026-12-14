using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;

// Diagnostics only: never serialize EF event payloads, SQL, connection strings,
// metric tags, Redis keys, URLs, exception messages or request/response bodies.
internal static class TaskForgeLatency
{
    private static readonly AsyncLocal<Request?> Current = new();
    private static readonly Lazy<Observers> Listeners = new(() => new Observers());

    internal static void Start() => _ = Listeners.Value;

    internal static Request Begin(ILogger logger, string service, string trace)
        => new(logger, service, trace);

    internal static void Record(string kind, string detail, long started, string outcome = "ok",
        string operation = "-", string peer = "-", string child = "-")
        => Current.Value?.Record(kind, detail, Stopwatch.GetElapsedTime(started), outcome, operation, peer, child);

    internal static async Task<T> MeasureAsync<T>(string kind, string detail, Func<Task<T>> action)
    {
        if (Current.Value is null) return await action();
        var started = Stopwatch.GetTimestamp();
        var outcome = "ok";
        try { return await action(); }
        catch (OperationCanceledException) { outcome = "canceled"; throw; }
        catch { outcome = "error"; throw; }
        finally { Record(kind, detail, started, outcome); }
    }

    internal static async Task MeasureAsync(string kind, string detail, Func<Task> action)
    {
        if (Current.Value is null) { await action(); return; }
        var started = Stopwatch.GetTimestamp();
        var outcome = "ok";
        try { await action(); }
        catch (OperationCanceledException) { outcome = "canceled"; throw; }
        catch { outcome = "error"; throw; }
        finally { Record(kind, detail, started, outcome); }
    }

    internal static T Measure<T>(string kind, string detail, Func<T> action)
    {
        if (Current.Value is null) return action();
        var started = Stopwatch.GetTimestamp();
        var outcome = "ok";
        try { return action(); }
        catch (OperationCanceledException) { outcome = "canceled"; throw; }
        catch { outcome = "error"; throw; }
        finally { Record(kind, detail, started, outcome); }
    }

    // Only the deployment's known internal API hosts may supply a child ID.
    // Do not accept an inbound/client trace header as a parent or log arbitrary hosts.
    private static readonly HashSet<string> ApiNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "ai-api", "education-api", "execution-api", "files-api", "identity-api",
        "notifications-api", "observability-api", "solutions-api", "support-api", "tasks-api"
    };

    internal static string Peer(Uri? uri)
    {
        if (uri is null || !uri.IsAbsoluteUri || uri.Scheme != "http" || uri.Port != 8080) return "other";
        var host = uri.IdnHost.ToLowerInvariant();
        if (ApiNames.Contains(host)) return host;
        foreach (var suffix in new[] { ".taskforge-v2.svc.cluster.local", ".taskforge-k3s-lab.svc.cluster.local" })
            if (host.EndsWith(suffix, StringComparison.Ordinal) && ApiNames.Contains(host[..^suffix.Length]))
                return host[..^suffix.Length];
        return "other";
    }

    internal static string ChildTrace(string peer, HttpResponseMessage response)
    {
        // Check the final request URI as well, in case the HTTP handler followed a redirect.
        if (!ApiNames.Contains(peer) || Peer(response.RequestMessage?.RequestUri) != peer ||
            !response.Headers.TryGetValues("X-TaskForge-Trace-Id", out var values)) return "-";
        using var e = values.GetEnumerator();
        if (!e.MoveNext()) return "-";
        var value = e.Current;
        return value.Length == 32 && Guid.TryParseExact(value, "N", out _) && !e.MoveNext()
            ? value.ToLowerInvariant() : "-";
    }

    internal sealed class Request : IDisposable
    {
        private readonly ILogger _logger;
        private readonly string _service, _trace;
        private readonly long _started = Stopwatch.GetTimestamp();
        private readonly Request? _previous;
        private readonly object _gate = new();
        private readonly Dictionary<string, (int Count, double Ms)> _totals = new(StringComparer.Ordinal);
        private readonly List<(double Start, double End)> _intervals = new();
        private bool _overflow, _finished;
        private const int IntervalLimit = 4096;

        internal Request(ILogger logger, string service, string trace)
        {
            _logger = logger; _service = service; _trace = trace;
            _previous = Current.Value;
            Current.Value = this;
        }

        internal void Record(string kind, string detail, TimeSpan duration, string outcome = "ok",
            string operation = "-", string peer = "-", string child = "-")
        {
            var end = Stopwatch.GetElapsedTime(_started).TotalMilliseconds;
            var ms = System.Math.Max(0, duration.TotalMilliseconds);
            lock (_gate)
            {
                if (_finished) return;
                var old = _totals.GetValueOrDefault(kind);
                _totals[kind] = (old.Count + 1, old.Ms + ms);
                // Physical opens are nested in logical opens. The interval union
                // (not a sum of category totals) avoids counting overlaps twice.
                if (_intervals.Count < IntervalLimit) _intervals.Add((System.Math.Max(0, end - ms), end));
                else _overflow = true;
                _logger.LogInformation("{Latency}", FormattableString.Invariant(
                    $"TFPERF OP trace={_trace} service={_service} kind={kind} detail={detail} op={operation} peer={peer} child={child} outcome={outcome} endMs={end:F3} durationMs={ms:F3}"));
            }
        }

        internal void ObserverError(string type)
        {
            lock (_gate)
            {
                if (!_finished) _logger.LogWarning("TFPERF OBSERVER ERROR trace={Trace} service={Service} exceptionType={Type}", _trace, _service, type);
            }
        }

        internal void PoolSnapshot(int used, int idle, int max, int samples)
        {
            lock (_gate)
            {
                if (_finished) return;
                _logger.LogInformation("TFPERF POOL trace={Trace} service={Service} used={Used} idle={Idle} max={Max} stateSamples={Samples}",
                    _trace, _service, used, idle, max, samples);
            }
        }

        internal void Complete(string method, string route, int status)
        {
            var elapsed = Stopwatch.GetElapsedTime(_started).TotalMilliseconds;
            lock (_gate)
            {
                if (_finished) return;
                _finished = true;
                double covered = 0, right = 0;
                foreach (var interval in _intervals.OrderBy(x => x.Start))
                {
                    var end = System.Math.Min(elapsed, interval.End);
                    covered += System.Math.Max(0, end - System.Math.Max(right, interval.Start));
                    right = System.Math.Max(right, end);
                }
                string Total(string label, string kind)
                {
                    var v = _totals.GetValueOrDefault(kind);
                    return FormattableString.Invariant($"{label}Count={v.Count} {label}Ms={v.Ms:F3}");
                }
                _logger.LogInformation("{Latency}", FormattableString.Invariant(
                    $"TFPERF SUMMARY trace={_trace} service={_service} method={method} route={route} status={status} durationMs={elapsed:F3} {Total("dbOpen", "db.open")} {Total("dbPhysical", "db.physical")} {Total("dbClose", "db.close")} {Total("dbError", "db.connection.error")} {Total("sql", "sql.execute")} {Total("reader", "sql.reader")} {Total("tx", "sql.transaction")} {Total("redis", "redis")} {Total("cache", "cache")} {Total("http", "http.headers")} {Total("httpSend", "http.send")} {Total("httpRead", "http.read")} {Total("wait", "wait")} coveredMs={covered:F3} unmeasuredMs={System.Math.Max(0, elapsed - covered):F3} intervalsComplete={!_overflow}"));
            }
        }

        public void Dispose()
        {
            lock (_gate) _finished = true;
            Current.Value = _previous;
        }
    }

    private sealed class Observer<T>(Action<T> onNext) : IObserver<T>
    {
        public void OnNext(T value) => onNext(value);
        public void OnError(Exception error) { }
        public void OnCompleted() { }
    }

    // EF Core emits these events independently of its text logger. Preserve the
    // existing privacy filters. Keep one subscription per process, not per DbContext.
    private sealed class Observers
    {
        private readonly IDisposable _efSubscription;
        private readonly ActivityListener _npgsql;
        private readonly MeterListener _meter;
        private readonly object _poolGate = new();
        private long _lastSample;
        private int _used, _idle, _max, _samples;
        private static readonly HashSet<string> EfEvents = new(StringComparer.Ordinal)
        {
            RelationalEventId.ConnectionOpening.Name!, RelationalEventId.ConnectionOpened.Name!,
            RelationalEventId.ConnectionError.Name!, RelationalEventId.ConnectionCanceled.Name!,
            RelationalEventId.ConnectionClosed.Name!, RelationalEventId.CommandExecuted.Name!,
            RelationalEventId.CommandError.Name!, RelationalEventId.CommandCanceled.Name!,
            RelationalEventId.DataReaderDisposing.Name!, RelationalEventId.TransactionStarted.Name!,
            RelationalEventId.TransactionCommitted.Name!, RelationalEventId.TransactionRolledBack.Name!,
            RelationalEventId.TransactionError.Name!
        };

        internal Observers()
        {
            _meter = new MeterListener();
            _meter.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == "Npgsql" && instrument.Name is "db.client.connection.count" or "db.client.connection.max")
                    listener.EnableMeasurementEvents(instrument);
            };
            _meter.SetMeasurementEventCallback<int>((i, value, tags, _) => PoolValue(i, value, tags));
            _meter.SetMeasurementEventCallback<long>((i, value, tags, _) => PoolValue(i, (int)System.Math.Clamp(value, 0, int.MaxValue), tags));
            _meter.Start();

            // Npgsql 10 emits CONNECT spans for physical opens. PropagationData
            // requests no SQL text, tags, payload or exception detail.
            _npgsql = new ActivityListener
            {
                ShouldListenTo = source => source.Name == "Npgsql",
                Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                    Current.Value is not null && options.Name.StartsWith("CONNECT ", StringComparison.Ordinal)
                        ? ActivitySamplingResult.PropagationData : ActivitySamplingResult.None,
                SampleUsingParentId = (ref ActivityCreationOptions<string> options) =>
                    Current.Value is not null && options.Name.StartsWith("CONNECT ", StringComparison.Ordinal)
                        ? ActivitySamplingResult.PropagationData : ActivitySamplingResult.None,
                ActivityStarted = a =>
                {
                    if (a.OperationName.StartsWith("CONNECT ", StringComparison.Ordinal))
                        a.SetCustomProperty("tf.latency.request", Current.Value);
                },
                ActivityStopped = a =>
                {
                    if (a.GetCustomProperty("tf.latency.request") is Request request)
                        request.Record("db.physical", "connect", a.Duration,
                            a.Status == ActivityStatusCode.Error ? "error" : "ok");
                }
            };
            ActivitySource.AddActivityListener(_npgsql);
            _efSubscription = DiagnosticListener.AllListeners.Subscribe(new Observer<DiagnosticListener>(listener =>
            {
                if (listener.Name == "Microsoft.EntityFrameworkCore")
                    listener.Subscribe(new Observer<KeyValuePair<string, object?>>(entry =>
                    {
                        // Diagnostics must not change success/failure of the underlying EF operation.
                        try { OnEf(entry); }
                        catch (Exception ex) { Current.Value?.ObserverError(ex.GetType().Name); }
                    }), name => EfEvents.Contains(name));
            }));
        }

        private void PoolValue(Instrument instrument, int value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            if (instrument.Name == "db.client.connection.max") { _max += value; return; }
            foreach (var tag in tags)
            {
                if (tag.Key != "state") continue;
                if (tag.Value is "used") { _used += value; _samples++; }
                if (tag.Value is "idle") { _idle += value; _samples++; }
            }
        }

        private void SamplePool(Request request)
        {
            // Process-wide aggregate over all Npgsql pools. Sample before an
            // open, at most once per 2s; never record pool-name tags (may contain
            // connection-string material). This is evidence, not exact pool wait.
            lock (_poolGate)
            {
                var now = Stopwatch.GetTimestamp();
                if (_lastSample != 0 && Stopwatch.GetElapsedTime(_lastSample, now).TotalSeconds < 2) return;
                _lastSample = now;
                _used = _idle = _max = _samples = 0;
                _meter.RecordObservableInstruments();
                if (_samples > 0) request.PoolSnapshot(_used, _idle, _max, _samples);
            }
        }

        private void OnEf(KeyValuePair<string, object?> entry)
        {
            var request = Current.Value;
            if (request is null) return;
            var name = entry.Key;
            var outcome = name == RelationalEventId.CommandError.Name || name == RelationalEventId.ConnectionError.Name ||
                name == RelationalEventId.TransactionError.Name ? "error" :
                name == RelationalEventId.CommandCanceled.Name || name == RelationalEventId.ConnectionCanceled.Name ? "canceled" : "ok";
            switch (entry.Value)
            {
                case CommandEndEventData command:
                    request.Record("sql.execute", command.CommandSource.ToString() + "." + command.ExecuteMethod.ToString(), command.Duration, outcome, command.CommandId.ToString("N"));
                    break;
                case DataReaderDisposingEventData reader:
                    request.Record("sql.reader", "dispose", reader.Duration, "observed", reader.CommandId.ToString("N"));
                    break;
                case ConnectionEndEventData connection:
                    var kind = name == RelationalEventId.ConnectionClosed.Name ? "db.close" :
                        name == RelationalEventId.ConnectionError.Name ? "db.connection.error" : "db.open";
                    request.Record(kind, "connection", connection.Duration, outcome, connection.ConnectionId.ToString("N"));
                    break;
                case TransactionEndEventData transaction:
                    var operation = name == RelationalEventId.TransactionStarted.Name ? "begin" :
                        name == RelationalEventId.TransactionCommitted.Name ? "commit" :
                        name == RelationalEventId.TransactionRolledBack.Name ? "rollback" : "error";
                    request.Record("sql.transaction", operation, transaction.Duration, outcome, transaction.TransactionId.ToString("N"));
                    break;
                default:
                    if (name == RelationalEventId.ConnectionOpening.Name) SamplePool(request);
                    break;
            }
        }
    }
}
