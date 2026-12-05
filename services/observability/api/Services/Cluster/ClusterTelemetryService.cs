using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TaskForge.Observability.Api.Services.Cluster;

public sealed partial class ClusterTelemetryService(
    IHttpClientFactory httpClientFactory,
    IConfiguration configuration,
    ILogger<ClusterTelemetryService> logger,
    ClusterDiagnosticsArchiveStore diagnosticsArchiveStore) : BackgroundService
{
    // Stable member accessors are also used by the partial admin-control implementation.
    private IHttpClientFactory ClusterHttpClientFactory => httpClientFactory;
    private IConfiguration ClusterConfiguration => configuration;
    private ILogger<ClusterTelemetryService> ClusterLogger => logger;
    private ClusterDiagnosticsArchiveStore DiagnosticsArchiveStore => diagnosticsArchiveStore;

    private sealed record AgentState(
        string NodeId,
        string Url,
        JsonObject? Payload,
        DateTimeOffset LastTelemetrySuccessUtc,
        DateTimeOffset LastLiveSuccessUtc,
        string? Error);

    private readonly ConcurrentDictionary<string, AgentState> _agents = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastTelemetryAttemptUtc = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _seenEventIds = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _seenEventOrder = new();
    private readonly ConcurrentQueue<JsonObject> _controlEvents = new();
    private readonly ConcurrentDictionary<string, bool> _availability = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _everLive = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _recentSemanticEvents = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _suppressedUnavailable = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _semanticEventLock = new();
    private readonly object _primaryTransitionLock = new();
    private string? _observedPrimary;
    private DateTimeOffset _primaryTransitionUntilUtc = DateTimeOffset.MinValue;
    private const int MaxSeenEventIds = 20_000;
    private const int MaxControlEvents = 500;
    private readonly HashSet<string> _seededNodes = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _seedLock = new();
    private readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);
    private volatile string? _localNodeId;
    private volatile string? _localAgentUrl;

    private string[] AgentUrls => (configuration["ClusterTelemetry:AgentUrls"] ?? string.Empty)
        .Split(new[] { ';', ',', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(x => x.TrimEnd('/'))
        .Where(x => Uri.TryCreate(x, UriKind.Absolute, out _))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();

    // Lightweight liveness stays frequent. Heavy /ha/telemetry is sampled much
    // less often and never decides whether a node is online.
    private int PollSeconds => Math.Clamp(configuration.GetValue("ClusterTelemetry:PollSeconds", 5), 2, 60);
    private int TelemetryPollSeconds => Math.Clamp(configuration.GetValue("ClusterTelemetry:TelemetryPollSeconds", 10), 10, 300);
    private int DownAfterSeconds => Math.Clamp(configuration.GetValue("ClusterTelemetry:DownAfterSeconds", 60), 30, 600);
    private int LiveTimeoutSeconds => Math.Clamp(configuration.GetValue("ClusterTelemetry:LiveTimeoutSeconds", 2), 1, 10);
    private int TelemetryTimeoutSeconds => Math.Clamp(configuration.GetValue("ClusterTelemetry:TelemetryTimeoutSeconds", 8), 3, 30);

    private string LocalTelemetryPath => configuration["ClusterTelemetry:LocalTelemetryPath"] ?? string.Empty;

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
        => Task.WhenAll(RunTelemetryLoopAsync(stoppingToken), RunDiagnosticsArchiveLoopAsync(stoppingToken));

    private async Task RunTelemetryLoopAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PollAllAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Cluster telemetry polling iteration failed.");
            }

            await Task.Delay(TimeSpan.FromSeconds(PollSeconds), stoppingToken);
        }
    }

    private async Task PollAllAsync(CancellationToken ct)
    {
        await PollLocalTelemetryAsync(ct);
        var urls = AgentUrls.Where(url => !IsLocalAgentUrl(url)).ToArray();
        if (urls.Length > 0)
        {
            // Remote availability is intentionally based on /ha/live. The local
            // node is observed from the host telemetry file because Docker -> own
            // WireGuard-IP hairpin traffic can time out on an otherwise healthy host.
            await Task.WhenAll(urls.Select(url => PollLiveAsync(url, ct)));

            var now = DateTimeOffset.UtcNow;
            var due = urls.Where(url => TelemetryPollDue(url, now)).ToArray();
            if (due.Length > 0)
                await Task.WhenAll(due.Select(url => PollTelemetryAsync(url, ct)));
        }
        TrackPrimaryTransition();
        TrackAvailability();
        await FlushControlNotificationsAsync(ct);
    }

    private async Task PollLocalTelemetryAsync(CancellationToken ct)
    {
        var path = LocalTelemetryPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        try
        {
            var payload = ClusterTelemetryNormalizer.Normalize(JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? throw new JsonException("local telemetry is not an object"));
            var nodeId = payload["node"]?["id"]?.GetValue<string>()?.Trim();
            if (string.IsNullOrWhiteSpace(nodeId)) return;

            var observedAt = ReadTelemetryTimestamp(payload) ?? File.GetLastWriteTimeUtc(path);
            _localNodeId = nodeId;
            _localAgentUrl = ResolveLocalAgentUrl(payload, nodeId);
            if (!string.IsNullOrWhiteSpace(_localAgentUrl))
                _agents.TryRemove("url:" + _localAgentUrl, out _);
            var previous = _agents.TryGetValue(nodeId, out var current) ? current : null;
            _agents[nodeId] = new AgentState(
                nodeId,
                "local-file",
                payload,
                observedAt,
                observedAt,
                previous?.Error);
            SeedExpectedAgents(payload, nodeId);
            await ProcessEventsAsync(nodeId, payload, ct);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Unable to read local TaskForge node telemetry file.");
        }
    }


    private static string? ResolveLocalAgentUrl(JsonObject payload, string nodeId)
    {
        var direct = ClusterTelemetryNormalizer.Text(payload["node"]?["agent_url"])?.TrimEnd('/');
        if (!string.IsNullOrWhiteSpace(direct) && Uri.TryCreate(direct, UriKind.Absolute, out _)) return direct;
        if (payload["topology"] is not JsonArray topology) return null;
        var local = topology.OfType<JsonObject>()
            .FirstOrDefault(x => string.Equals(ClusterTelemetryNormalizer.Text(x["id"]), nodeId, StringComparison.OrdinalIgnoreCase));
        if (local is null) return null;
        var configured = ClusterTelemetryNormalizer.Text(local["agent_url"])?.TrimEnd('/');
        if (!string.IsNullOrWhiteSpace(configured) && Uri.TryCreate(configured, UriKind.Absolute, out _)) return configured;
        var ip = ClusterTelemetryNormalizer.Text(local["wireguard"]?["ip"]) ?? ClusterTelemetryNormalizer.Text(local["wireguard_ip"]);
        var port = ClusterTelemetryNormalizer.Number(local["health_port"]);
        var agentPort = port.HasValue && port.Value >= 1 && port.Value <= 65535 ? (int)port.Value : 9187;
        return string.IsNullOrWhiteSpace(ip) ? null : $"http://{ip}:{agentPort}";
    }

    private bool IsLocalAgentUrl(string baseUrl)
    {
        var local = _localAgentUrl;
        if (string.IsNullOrWhiteSpace(local)) return false;
        if (string.Equals(baseUrl.TrimEnd('/'), local.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) return true;
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var candidate) || !Uri.TryCreate(local, UriKind.Absolute, out var expected)) return false;
        return string.Equals(candidate.Scheme, expected.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(candidate.Host, expected.Host, StringComparison.OrdinalIgnoreCase)
            && candidate.Port == expected.Port;
    }

    private static DateTimeOffset? ReadTelemetryTimestamp(JsonObject payload)
    {
        var raw = payload["generated_at"]?.GetValue<string>();
        if (!DateTimeOffset.TryParse(raw, out var generatedAt)) return null;
        var now = DateTimeOffset.UtcNow;
        if (generatedAt > now.AddSeconds(30)) return now;
        return generatedAt;
    }

    private void SeedExpectedAgents(JsonObject localPayload, string localNodeId)
    {
        if (localPayload["topology"] is not JsonArray topology) return;
        foreach (var entry in topology.OfType<JsonObject>())
        {
            var nodeId = entry["id"]?.GetValue<string>()?.Trim() ?? string.Empty;
            var url = entry["agent_url"]?.GetValue<string>()?.TrimEnd('/') ?? string.Empty;
            if (nodeId.Length == 0 || url.Length == 0 || string.Equals(nodeId, localNodeId, StringComparison.OrdinalIgnoreCase)) continue;
            _agents.TryAdd(nodeId, new AgentState(
                nodeId,
                url,
                null,
                DateTimeOffset.MinValue,
                DateTimeOffset.MinValue,
                "Node Agent ещё не ответил"));
        }
    }

    private async Task PollLiveAsync(string baseUrl, CancellationToken ct)
    {
        var client = httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(LiveTimeoutSeconds);
        try
        {
            using var response = await client.GetAsync(baseUrl + "/ha/live", ct);
            response.EnsureSuccessStatusCode();
            var raw = await response.Content.ReadAsStringAsync(ct);
            var nodeId = TryReadLiveNodeId(raw) ?? FindNodeIdByUrl(baseUrl);
            if (string.IsNullOrWhiteSpace(nodeId)) return;

            _agents.TryRemove("url:" + baseUrl, out _);
            var now = DateTimeOffset.UtcNow;
            if (_agents.TryGetValue(nodeId, out var current))
                _agents[nodeId] = current with { Url = baseUrl, LastLiveSuccessUtc = now, Error = null };
            else
                _agents[nodeId] = new AgentState(nodeId, baseUrl, null, DateTimeOffset.MinValue, now, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            RecordLiveFailure(baseUrl, "Node Agent live timeout");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            RecordLiveFailure(baseUrl, ex.Message);
        }
    }

    private static string? TryReadLiveNodeId(string raw)
    {
        try
        {
            var payload = JsonNode.Parse(raw) as JsonObject;
            if (payload?["node"] is JsonValue value && value.TryGetValue<string>(out var nodeId))
                return nodeId?.Trim();
            return payload?["node"]?["id"]?.GetValue<string>()?.Trim();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private bool TelemetryPollDue(string baseUrl, DateTimeOffset now)
    {
        if (_lastTelemetryAttemptUtc.TryGetValue(baseUrl, out var last)
            && now - last < TimeSpan.FromSeconds(TelemetryPollSeconds))
            return false;
        _lastTelemetryAttemptUtc[baseUrl] = now;
        return true;
    }

    private async Task PollTelemetryAsync(string baseUrl, CancellationToken ct)
    {
        var client = httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(TelemetryTimeoutSeconds);
        try
        {
            using var response = await client.GetAsync(baseUrl + "/ha/telemetry", ct);
            response.EnsureSuccessStatusCode();
            var raw = await response.Content.ReadAsStringAsync(ct);
            var payload = ClusterTelemetryNormalizer.Normalize(JsonNode.Parse(raw) as JsonObject ?? throw new JsonException("node agent returned a non-object payload"));
            var nodeId = payload["node"]?["id"]?.GetValue<string>()?.Trim();
            if (string.IsNullOrWhiteSpace(nodeId)) throw new JsonException("node agent payload has no node.id");
            _agents.TryRemove("url:" + baseUrl, out _);
            var now = DateTimeOffset.UtcNow;
            _agents[nodeId] = new AgentState(
                nodeId,
                baseUrl,
                payload,
                ReadTelemetryTimestamp(payload) ?? now,
                now,
                null);
            SeedExpectedAgents(payload, nodeId);
            await ProcessEventsAsync(nodeId, payload, ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogDebug("Node Agent telemetry timed out for {AgentUrl}; liveness is tracked separately.", baseUrl);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Node Agent telemetry failed for {AgentUrl}; liveness is tracked separately.", baseUrl);
        }
    }

    private void RecordLiveFailure(string baseUrl, string error)
    {
        var existing = _agents.FirstOrDefault(x => string.Equals(x.Value.Url, baseUrl, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrEmpty(existing.Key))
            _agents[existing.Key] = existing.Value with { Error = error };
        else
            _agents["url:" + baseUrl] = new AgentState(
                "url:" + baseUrl,
                baseUrl,
                null,
                DateTimeOffset.MinValue,
                DateTimeOffset.MinValue,
                error);
    }

    private string? FindNodeIdByUrl(string baseUrl)
    {
        var existing = _agents.FirstOrDefault(x => string.Equals(x.Value.Url, baseUrl, StringComparison.OrdinalIgnoreCase));
        return string.IsNullOrWhiteSpace(existing.Key) || existing.Key.StartsWith("url:", StringComparison.OrdinalIgnoreCase)
            ? null
            : existing.Key;
    }

    private void TrackPrimaryTransition()
    {
        var now = DateTimeOffset.UtcNow;
        var downAfter = TimeSpan.FromSeconds(DownAfterSeconds);
        var staleAfter = TimeSpan.FromSeconds(Math.Max(90, TelemetryPollSeconds * 3));
        var primary = _agents.Values
            .Where(x => x.Payload is not null
                && x.LastLiveSuccessUtc != DateTimeOffset.MinValue && now - x.LastLiveSuccessUtc <= downAfter
                && x.LastTelemetrySuccessUtc != DateTimeOffset.MinValue && now - x.LastTelemetrySuccessUtc <= staleAfter
                && IsPrimaryRole(ClusterTelemetryNormalizer.Text(x.Payload?["ha"]?["role"])))
            .Select(x => x.NodeId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (primary.Length != 1) return;

        lock (_primaryTransitionLock)
        {
            if (string.IsNullOrWhiteSpace(_observedPrimary))
            {
                _observedPrimary = primary[0];
                return;
            }
            if (string.Equals(_observedPrimary, primary[0], StringComparison.OrdinalIgnoreCase)) return;
            logger.LogInformation("Observed cluster Primary transition {From} -> {To}; suppressing transient availability Telegram noise.", _observedPrimary, primary[0]);
            _observedPrimary = primary[0];
            _primaryTransitionUntilUtc = now.AddSeconds(90);
        }
    }

    private void BeginPrimaryTransition(string from, string target)
    {
        lock (_primaryTransitionLock)
        {
            _observedPrimary = from;
            _primaryTransitionUntilUtc = DateTimeOffset.UtcNow.AddSeconds(120);
        }
        logger.LogInformation("Primary transition window opened for {From} -> {Target}.", from, target);
    }

    private bool PrimaryTransitionActive(DateTimeOffset now)
    {
        lock (_primaryTransitionLock) return now <= _primaryTransitionUntilUtc;
    }

    private void TrackAvailability()
    {
        var now = DateTimeOffset.UtcNow;
        var downAfter = TimeSpan.FromSeconds(DownAfterSeconds);
        var transition = PrimaryTransitionActive(now);
        foreach (var state in _agents.Values)
        {
            if (state.NodeId.StartsWith("url:", StringComparison.OrdinalIgnoreCase)) continue;
            var live = state.LastLiveSuccessUtc != DateTimeOffset.MinValue && now - state.LastLiveSuccessUtc <= downAfter;
            if (live)
            {
                _everLive.TryAdd(state.NodeId, 0);
                var wasSuppressed = _suppressedUnavailable.TryRemove(state.NodeId, out _);
                if (_availability.TryGetValue(state.NodeId, out var previous) && !previous && !wasSuppressed)
                    QueueControlEvent(state.NodeId, "cluster.node_recovered", "Нода снова доступна", $"Node Agent {state.NodeId} снова отвечает.", "success");
                _availability[state.NodeId] = true;
                continue;
            }

            // Never alert merely because observability-api has just started and a
            // configured peer has not answered yet. Alert only after that node
            // was observed healthy at least once in this process lifetime.
            if (!_everLive.ContainsKey(state.NodeId))
            {
                _availability.TryAdd(state.NodeId, false);
                continue;
            }

            var wasLive = _availability.TryGetValue(state.NodeId, out var previousLive) && previousLive;
            if (transition)
            {
                if (wasLive) _suppressedUnavailable.TryAdd(state.NodeId, now);
                _availability[state.NodeId] = false;
                continue;
            }

            if (_suppressedUnavailable.TryRemove(state.NodeId, out var suppressedAt))
            {
                QueueControlEvent(state.NodeId, "cluster.node_down", "Нода недоступна", $"Node Agent {state.NodeId} не отвечает после переключения Primary (с {suppressedAt:O}).", "error");
            }
            else if (wasLive)
            {
                QueueControlEvent(state.NodeId, "cluster.node_down", "Нода недоступна", $"Node Agent {state.NodeId} не отвечает более {DownAfterSeconds} с.", "error");
            }
            _availability[state.NodeId] = false;
        }
    }

    private void QueueControlEvent(string nodeId, string kind, string title, string message, string severity)
    {
        var evt = new JsonObject
        {
            ["id"] = $"control-{kind}-{nodeId}-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}",
            ["at"] = DateTimeOffset.UtcNow.ToString("O"),
            ["node"] = nodeId,
            ["kind"] = kind,
            ["severity"] = severity,
            ["title"] = title,
            ["message"] = message,
        };
        _controlEvents.Enqueue(evt);
        while (_controlEvents.Count > MaxControlEvents) _controlEvents.TryDequeue(out _);
    }

    private async Task FlushControlNotificationsAsync(CancellationToken ct)
    {
        foreach (var evt in _controlEvents)
        {
            var id = evt["id"]?.GetValue<string>() ?? string.Empty;
            if (id.Length == 0 || _seenEventIds.ContainsKey(id)) continue;
            var kind = evt["kind"]?.GetValue<string>() ?? string.Empty;
            var severity = evt["severity"]?.GetValue<string>() ?? "info";
            if (!ShouldNotify(kind, severity) || await NotifySupportBotAsync(evt, ct)) MarkEventSeen(id);
        }
    }

    private async Task ProcessEventsAsync(string nodeId, JsonObject payload, CancellationToken ct)
    {
        if (payload["events"] is not JsonArray events) return;
        bool seeded;
        lock (_seedLock)
        {
            seeded = _seededNodes.Contains(nodeId);
            if (!seeded) _seededNodes.Add(nodeId);
        }

        foreach (var source in events.OfType<JsonObject>())
        {
            // r57 Agent events intentionally have no id. Give them a deterministic
            // id here instead of silently dropping every HA/edge notification.
            var id = StableEventId(nodeId, source);
            if (_seenEventIds.ContainsKey(id)) continue;
            if (!seeded && !IsRecentEvent(source, TimeSpan.FromMinutes(3)))
            {
                MarkEventSeen(id);
                continue;
            }

            var kind = source["kind"]?.GetValue<string>() ?? string.Empty;
            var severity = source["severity"]?.GetValue<string>() ?? "info";
            if (!ShouldNotify(kind, severity))
            {
                MarkEventSeen(id);
                continue;
            }

            var evt = (JsonObject)source.DeepClone();
            evt["id"] = id;
            evt["node"] ??= nodeId;
            evt["message"] ??= evt["detail"]?.DeepClone();

            var semanticKey = SemanticEventKey(nodeId, evt);
            if (!TryReserveSemanticEvent(semanticKey, DateTimeOffset.UtcNow))
            {
                MarkEventSeen(id);
                continue;
            }

            // Do not lose a notification just because support-bot is being replaced
            // by Watchtower at the same moment. Failed delivery is retried on the
            // next telemetry poll. support-bot also applies semantic de-duplication.
            if (await NotifySupportBotAsync(evt, ct))
            {
                MarkEventSeen(id);
            }
            else
            {
                ReleaseSemanticEvent(semanticKey);
            }
        }
    }

    private void MarkEventSeen(string id)
    {
        if (!_seenEventIds.TryAdd(id, 0)) return;
        _seenEventOrder.Enqueue(id);
        while (_seenEventIds.Count > MaxSeenEventIds && _seenEventOrder.TryDequeue(out var oldest))
            _seenEventIds.TryRemove(oldest, out _);
    }

    private static bool IsRecentEvent(JsonObject evt, TimeSpan window)
    {
        var raw = evt["at"]?.GetValue<string>();
        return DateTimeOffset.TryParse(raw, out var at) && DateTimeOffset.UtcNow - at <= window && at <= DateTimeOffset.UtcNow.AddSeconds(15);
    }

    private static bool ShouldNotify(string kind, string severity)
        // Old agents emit a new raw Compose tail every reconciliation pass.
        // Retain these in the UI, but never forward that repetitive output to TG.
        => kind is not ("ha.container_start_failed" or "ha.container_recreate_failed" or "ha.container_reconcile_failed") && ( kind is "update.activated" or "update.watchtower_failed" or "update.watchtower_recovered"
           or "cluster.primary_switch_requested" or "cluster.leader_changed" or "cluster.failback_requested"
           or "cluster.node_down" or "cluster.node_recovered" or "edge.public_ready"
           || kind.StartsWith("failover.", StringComparison.OrdinalIgnoreCase)
           || kind is "update.recovered" || severity is "error");

    private static string StableEventId(string? nodeId, JsonObject evt)
        => evt["id"]?.GetValue<string>()
            ?? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{nodeId}|{evt.ToJsonString()}")))[..24];

    private static string? SemanticEventKey(string nodeId, JsonObject evt)
    {
        var kind = evt["kind"]?.GetValue<string>() ?? string.Empty;
        var message = evt["message"]?.GetValue<string>() ?? evt["detail"]?.GetValue<string>() ?? string.Empty;
        if (kind == "cluster.leader_changed") return $"{kind}|{message.Trim().ToLowerInvariant()}";
        if (kind == "edge.public_ready") return $"{kind}|{nodeId.ToUpperInvariant()}";
        return null;
    }

    private bool TryReserveSemanticEvent(string? key, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(key)) return true;
        lock (_semanticEventLock)
        {
            foreach (var stale in _recentSemanticEvents.Where(x => now - x.Value > TimeSpan.FromMinutes(10)).Select(x => x.Key).ToArray())
                _recentSemanticEvents.Remove(stale);
            if (_recentSemanticEvents.TryGetValue(key, out var previous) && now - previous < TimeSpan.FromMinutes(2)) return false;
            _recentSemanticEvents[key] = now;
            return true;
        }
    }

    private void ReleaseSemanticEvent(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        lock (_semanticEventLock) _recentSemanticEvents.Remove(key);
    }

    private async Task<bool> NotifySupportBotAsync(JsonObject evt, CancellationToken ct)
    {
        if (!configuration.GetValue("ClusterTelemetry:NotificationsEnabled", true)) return true;
        var baseUrl = (configuration["ClusterTelemetry:SupportBotUrl"] ?? string.Empty).TrimEnd('/');
        var key = configuration["ClusterTelemetry:InternalKey"] ?? string.Empty;
        if (baseUrl.Length == 0 || key.Length == 0) return true;
        try
        {
            var client = httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(5);
            using var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/api/internal/cluster/events")
            {
                Content = JsonContent.Create(evt, options: _json)
            };
            req.Headers.TryAddWithoutValidation("X-Internal-Key", key);
            using var response = await client.SendAsync(req, ct);
            if (response.IsSuccessStatusCode) return true;
            logger.LogWarning("Support bot rejected cluster event with HTTP {Status}; it will be retried.", (int)response.StatusCode);
            return false;
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Support bot cluster-event delivery timed out; it will be retried.");
            return false;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Failed to forward cluster event to support bot; it will be retried.");
            return false;
        }
    }

    public object BuildPublicSnapshot()
    {
        var now = DateTimeOffset.UtcNow;
        var downAfter = TimeSpan.FromSeconds(DownAfterSeconds);
        var telemetryStaleAfter = TimeSpan.FromSeconds(Math.Max(90, TelemetryPollSeconds * 3));
        var states = _agents.Values.OrderBy(NodeSortKey, StringComparer.OrdinalIgnoreCase).ToList();
        var live = states.Where(x => x.Payload is not null && x.LastLiveSuccessUtc != DateTimeOffset.MinValue && now - x.LastLiveSuccessUtc <= downAfter && now - x.LastTelemetrySuccessUtc <= telemetryStaleAfter).ToList();
        var topologyMeta = ReadTopologyMeta(states.Where(x => x.Payload is not null).Select(x => x.Payload!));

        var primaryIds = live.Where(x => IsPrimaryRole(ClusterTelemetryNormalizer.Text(x.Payload?["ha"]?["role"])))
            .Select(x => x.NodeId).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        string? activeNode = primaryIds.Length == 1 ? primaryIds[0] : null;

        var referenceImages = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var reference = live.Select(x => x.Payload!).FirstOrDefault(x => string.Equals(x["node"]?["id"]?.GetValue<string>(), activeNode, StringComparison.OrdinalIgnoreCase))
            ?? live.Select(x => x.Payload!).FirstOrDefault(x => string.Equals(x["node"]?["app_profile"]?.GetValue<string>(), "full", StringComparison.OrdinalIgnoreCase));
        if (reference?["docker"]?["services"] is JsonArray referenceServices)
        {
            foreach (var svc in referenceServices.OfType<JsonObject>())
            {
                var name = svc["service"]?.GetValue<string>() ?? string.Empty;
                var fingerprint = svc["image_fingerprint"]?.GetValue<string>() ?? string.Empty;
                if (name.Length > 0 && fingerprint.Length > 0) referenceImages[name] = fingerprint;
            }
        }

        var sanitizedNodes = states.Select(state => BuildNode(state, now, downAfter, telemetryStaleAfter, activeNode, referenceImages, topologyMeta)).ToArray();
        var onlineCount = sanitizedNodes.Count(x => (bool)x["online"]!);
        var healthyCount = sanitizedNodes.Count(x => x.GetValueOrDefault("healthy") is true);
        var imageAssigned = 0;
        var imageSame = 0;
        var imageDifferent = 0;
        var imageMissing = 0;
        var imageUnknown = 0;
        var imageAvailable = 0;
        var containersTotal = 0;
        var containersRunning = 0;
        var containersIssues = 0;
        var containersMissing = 0;
        foreach (var node in sanitizedNodes)
        {
            if (node.GetValueOrDefault("docker") is { } dockerSummary)
            {
                var json = System.Text.Json.JsonSerializer.SerializeToNode(dockerSummary) as JsonObject;
                containersTotal += json?["containerCount"]?.GetValue<int>() ?? 0;
                containersRunning += json?["runningContainerCount"]?.GetValue<int>() ?? 0;
                containersIssues += json?["issueContainerCount"]?.GetValue<int>() ?? 0;
                containersMissing += json?["missingContainerCount"]?.GetValue<int>() ?? 0;
            }
            if (node["services"] is not object[] services) continue;
            foreach (var obj in services.OfType<Dictionary<string, object?>>())
            {
                var status = obj.GetValueOrDefault("imageStatus")?.ToString();
                if (status == "not-assigned") continue;
                imageAssigned++;
                if (obj.GetValueOrDefault("imageAvailable") is true) imageAvailable++;
                if (status == "same") imageSame++;
                else if (status == "different") imageDifferent++;
                else if (status == "missing") imageMissing++;
                else imageUnknown++;
            }
        }

        var events = live.SelectMany(x => ReadEvents(x.Payload!))
            .Concat(ReadControlEvents())
            .OrderByDescending(x => x["at"]?.ToString())
            .GroupBy(PublicEventDedupeKey, StringComparer.Ordinal)
            .Select(group => group.First())
            .Take(100)
            .ToArray();

        // A brief version skew while independent 5-minute updaters converge is
        // informational, not a cluster outage. Missing images / non-ready nodes
        // still make the cluster degraded because hot failover would be weaker.
        var imagesState = states.Count == 0 || onlineCount < states.Count || imageAssigned == 0
            ? "unknown"
            : imageMissing > 0 || imageDifferent > 0 ? "attention"
            : imageUnknown > 0 ? "unverified" : "synchronized";
        var overall = states.Count == 0 ? "unavailable" : primaryIds.Length == 1 && healthyCount == states.Count && imageMissing == 0 ? "healthy" : "degraded";
        return new Dictionary<string, object?>
        {
            ["schemaVersion"] = 2,
            ["telemetryStaleAfterSeconds"] = telemetryStaleAfter.TotalSeconds,
            ["cluster"] = live.Select(x => ClusterTelemetryNormalizer.Text(x.Payload?["cluster"])).FirstOrDefault(x => !string.IsNullOrEmpty(x)),
            ["status"] = overall,
            ["generatedAt"] = now,
            ["summary"] = new
            {
                activeNode,
                primaryConflict = primaryIds.Length > 1,
                primaryCandidates = primaryIds,
                quorumProof = "agent-liveness",
                nodesOnline = onlineCount,
                nodesHealthy = healthyCount,
                nodesTotal = states.Count,
                images = imagesState,
                imageSame,
                imageDifferent,
                imageMissing,
                imageUnknown,
                imageAvailable,
                imageAssigned,
                containersTotal,
                containersRunning,
                containersIssues,
                containersMissing,
                quorum = live.Count(x => x.Payload?["node"]?["dcs_voter"]?.GetValue<bool>() == true),
                quorumTotal = topologyMeta.Values.Count(x => x["dcs_voter"]?.GetValue<bool>() == true),
                mode = live.Select(x => x.Payload?["node"]?["deployment_mode"]?.GetValue<string>()).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)) ?? "unknown",
            },
            ["nodes"] = sanitizedNodes,
            ["events"] = events,
        };
    }

    private static Dictionary<string, object?> BuildNode(AgentState state, DateTimeOffset now, TimeSpan downAfter, TimeSpan telemetryStaleAfter, string? activeNode, Dictionary<string, string> referenceImages, Dictionary<string, JsonObject> topologyMeta)
    {
        var p = state.Payload;
        var online = state.LastLiveSuccessUtc != DateTimeOffset.MinValue && now - state.LastLiveSuccessUtc <= downAfter;
        var telemetryFresh = state.LastTelemetrySuccessUtc != DateTimeOffset.MinValue && now - state.LastTelemetrySuccessUtc <= telemetryStaleAfter;
        if (p is null)
        {
            topologyMeta.TryGetValue(state.NodeId, out var expected);
            return new Dictionary<string, object?>
            {
                ["id"] = state.NodeId,
                ["network"] = ClusterTelemetryNormalizer.Network(expected),
                ["healthReasons"] = new[] { "telemetry-unavailable" },
                ["online"] = online,
                ["healthy"] = false,
                ["lastSeenAt"] = state.LastLiveSuccessUtc == DateTimeOffset.MinValue ? null : state.LastLiveSuccessUtc,
                ["error"] = online ? "Node Agent доступен, свежая телеметрия ещё не получена" : state.Error ?? "Node Agent недоступен",
                ["voter"] = expected?["dcs_voter"]?.GetValue<bool>() == true,
                ["canBePrimary"] = expected?["can_be_primary"]?.GetValue<bool>() == true,
                ["appProfile"] = expected?["app_profile"]?.GetValue<string>() ?? "unknown",
                ["role"] = "unreachable",
                ["appMode"] = "off",
                ["trafficReady"] = false,
                ["hotStartReady"] = false,
                ["isActive"] = false,
                ["services"] = Array.Empty<object>(),
                ["containers"] = Array.Empty<object>(),
            };
        }

        var id = p["node"]?["id"]?.GetValue<string>() ?? "?";
        var services = new List<Dictionary<string, object?>>();
        if (p["docker"]?["services"] is JsonArray arr)
        {
            foreach (var svc in arr.OfType<JsonObject>())
            {
                var name = svc["service"]?.GetValue<string>() ?? string.Empty;
                var assigned = svc["assigned"]?.GetValue<bool>() == true;
                var fingerprint = svc["image_fingerprint"]?.GetValue<string>() ?? string.Empty;
                string imageStatus;
                if (!assigned) imageStatus = "not-assigned";
                else if (fingerprint.Length == 0) imageStatus = svc["image_available"]?.GetValue<bool>() == false ? "missing" : svc["image_available"]?.GetValue<bool>() == true ? "unverified" : "unknown";
                else if (!referenceImages.TryGetValue(name, out var reference) || reference.Length == 0) imageStatus = "unknown";
                else imageStatus = string.Equals(reference, fingerprint, StringComparison.Ordinal) ? "same" : "different";

                services.Add(new Dictionary<string, object?>
                {
                    ["service"] = name,
                    ["assigned"] = assigned,
                    ["desiredState"] = svc["desired_state"]?.GetValue<string>(),
                    ["containerState"] = svc["container_state"]?.GetValue<string>(),
                    ["health"] = svc["health"]?.GetValue<string>(),
                    ["imageStatus"] = imageStatus,
                    ["imageAvailable"] = fingerprint.Length > 0 ? true : svc["image_available"]?.GetValue<bool>(),
                });
            }
        }

        var containers = new List<Dictionary<string, object?>>();
        if (p["docker"]?["containers"] is JsonArray carr)
        {
            foreach (var c in carr.OfType<JsonObject>())
            {
                containers.Add(new Dictionary<string, object?>
                {
                    ["service"] = c["service"]?.GetValue<string>(),
                    ["name"] = c["name"]?.GetValue<string>(),
                    ["group"] = c["group"]?.GetValue<string>(),
                    ["state"] = c["state"]?.GetValue<string>(),
                    ["health"] = c["health"]?.GetValue<string>(),
                    ["expectedState"] = c["expected_state"]?.GetValue<string>(),
                    ["assigned"] = c["assigned"]?.GetValue<bool>(),
                    ["restartCount"] = c["restart_count"]?.GetValue<int>(),
                    ["oomKilled"] = c["oom"]?.GetValue<bool>(),
                    ["startedAt"] = c["started_at"]?.GetValue<string>(),
                    ["finishedAt"] = c["finished_at"]?.GetValue<string>(),
                    ["exitCode"] = c["exit_code"]?.GetValue<int>(),
                    ["error"] = c["error"]?.GetValue<string>(),
                    ["imageFingerprint"] = c["image_fingerprint"]?.GetValue<string>(),
                    ["cpu"] = c["cpu"]?.GetValue<string>(),
                    ["memory"] = c["memory"]?.GetValue<string>(),
                });
            }
        }

        var runningContainers = containers.Count(c => string.Equals(c.GetValueOrDefault("state")?.ToString(), "running", StringComparison.OrdinalIgnoreCase));
        var missingContainers = containers.Count(c => string.Equals(c.GetValueOrDefault("state")?.ToString(), "missing", StringComparison.OrdinalIgnoreCase));
        var unhealthyContainers = containers.Count(c => string.Equals(c.GetValueOrDefault("health")?.ToString(), "unhealthy", StringComparison.OrdinalIgnoreCase));
        var restartingContainers = containers.Count(c => string.Equals(c.GetValueOrDefault("state")?.ToString(), "restarting", StringComparison.OrdinalIgnoreCase));
        var issueContainers = containers.Count(c =>
        {
            var stateValue = c.GetValueOrDefault("state")?.ToString()?.ToLowerInvariant() ?? "unknown";
            var expected = c.GetValueOrDefault("expectedState")?.ToString()?.ToLowerInvariant() ?? string.Empty;
            var badState = stateValue is "dead" or "restarting" || c.GetValueOrDefault("oomKilled") is true
                || string.Equals(c.GetValueOrDefault("health")?.ToString(), "unhealthy", StringComparison.OrdinalIgnoreCase);
            if ((expected is "prepared" or "stopped" or "on-demand") && (stateValue is "created" or "exited" or "missing")) return false;
            if (badState) return true;
            if (stateValue == "missing") return expected is "running" or "prepared";
            if (expected == "running" && stateValue != "running") return true;
            return false;
        });

        var role = p["ha"]?["role"]?.GetValue<string>() ?? "unknown";
        var trafficReady = p["ha"]?["traffic_ready"]?.GetValue<bool>() == true;
        var hotStartReady = p["ha"]?["hot_start_ready"]?.GetValue<bool>() == true;
        var tlsReady = p["ha"]?["tls_ready"]?.GetValue<bool>() == true;
        var hotStartBlockers = p["ha"]?["hot_start_blockers"] is JsonArray blockers
            ? blockers.Select(x => x?.GetValue<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).ToArray()
            : Array.Empty<string?>();
        var appProfile = p["node"]?["app_profile"]?.GetValue<string>() ?? "unknown";
        var isActive = string.Equals(id, activeNode, StringComparison.OrdinalIgnoreCase);
        var firewallActive = string.Equals(p["firewall"]?["status"]?.GetValue<string>(), "active", StringComparison.OrdinalIgnoreCase);
        var storageReady = p["storage"]?["ready"]?.GetValue<bool>() == true;
        var postgresHealthy = p["postgres"]?["healthy"]?.GetValue<bool>() == true;
        var roleReachable = !string.Equals(role, "unreachable", StringComparison.OrdinalIgnoreCase);
        var watchtowerRunning = p["update"]?["watchtower_running"]?.GetValue<bool>() == true;
        var updaterRunning = p["update"]?["running"]?.GetValue<bool>() ?? watchtowerRunning;
        var updaterHasError = (ClusterTelemetryNormalizer.Number(p["update"]?["failed_count"]) ?? 0) > 0 || !string.IsNullOrWhiteSpace(p["update"]?["error"]?.GetValue<string>())
            || !string.IsNullOrWhiteSpace(p["update"]?["watchtower_error"]?.GetValue<string>());
        // A standby is only healthy for HA purposes when the application profile
        // assigned to it is actually hot-start ready. Otherwise the data node may
        // be alive, but failover capacity is degraded. A profile=none node is a
        // pure voter/data node and has no application readiness/updater requirement.
        var noAppProfile = string.Equals(appProfile, "none", StringComparison.OrdinalIgnoreCase);
        var applicationReady = isActive ? trafficReady : noAppProfile || hotStartReady;
        var updaterReady = noAppProfile || updaterRunning && !updaterHasError;
        var nodeHealthy = online && telemetryFresh && firewallActive && storageReady && postgresHealthy && roleReachable && applicationReady && updaterReady && (noAppProfile || !isActive || tlsReady);

        var reasons = new List<string>();
        if (!online) reasons.Add("agent-unavailable");
        if (!telemetryFresh) reasons.Add("telemetry-stale");
        if (!firewallActive) reasons.Add("firewall-unconfirmed");
        if (!storageReady) reasons.Add("storage-not-ready");
        if (!postgresHealthy) reasons.Add("postgres-not-ready");
        if (!roleReachable) reasons.Add("role-unconfirmed");
        if (!applicationReady) reasons.Add(isActive ? "traffic-not-ready" : "hot-start-not-ready");
        if (!updaterReady) reasons.Add("updater-not-ready");
        if (isActive && !noAppProfile && !tlsReady) reasons.Add("tls-not-ready");
        var bundleRevision = p["node"]?["bundle_revision"]?.GetValue<string>() ?? string.Empty;
        var agentRevision = int.TryParse(bundleRevision, out var parsedRevision) ? parsedRevision : -1;
        var diagnosticsAvailable = online && agentRevision >= DiagnosticsMinAgentRevision;
        var logCleanupAvailable = online && agentRevision >= LogCleanupMinAgentRevision;
        return new Dictionary<string, object?>
        {
            ["id"] = id,
            ["network"] = ClusterTelemetryNormalizer.Network(p["node"] as JsonObject),
            ["edge"] = ClusterTelemetryNormalizer.PublicEdge(p["edge"] as JsonObject),
            ["healthReasons"] = reasons.ToArray(),
            ["trafficBlockers"] = SanitizeNode(p["ha"]?["traffic_blockers"]),
            ["degradedServices"] = SanitizeNode(p["ha"]?["degraded_services"]),
            ["tlsAssetsReady"] = p["ha"]?["tls_assets_ready"]?.GetValue<bool>(),
            ["tlsLiveReady"] = p["ha"]?["tls_live_ready"]?.GetValue<bool>(),
            ["applicationsActive"] = p["ha"]?["applications_active"]?.GetValue<bool>(),
            ["reconciled"] = p["ha"]?["reconciled"]?.GetValue<bool>(),
            ["controlPlaneFenced"] = p["ha"]?["control_plane_fenced"]?.GetValue<bool>() == true,
            ["online"] = online,
            ["healthy"] = nodeHealthy,
            ["lastSeenAt"] = state.LastLiveSuccessUtc == DateTimeOffset.MinValue ? null : state.LastLiveSuccessUtc,
            ["telemetryAt"] = state.LastTelemetrySuccessUtc == DateTimeOffset.MinValue ? null : state.LastTelemetrySuccessUtc,
            ["telemetryFresh"] = telemetryFresh,
            ["error"] = !online ? state.Error ?? "Node Agent недоступен" : telemetryFresh ? null : "Телеметрия ноды временно устарела",
            ["priority"] = p["node"]?["priority"]?.GetValue<int>() ?? 0,
            ["preferred"] = p["node"]?["preferred"]?.GetValue<bool>() == true,
            ["voter"] = p["node"]?["dcs_voter"]?.GetValue<bool>() == true,
            ["canBePrimary"] = p["node"]?["can_be_primary"]?.GetValue<bool>() == true,
            ["appProfile"] = appProfile,
            ["deploymentMode"] = p["node"]?["deployment_mode"]?.GetValue<string>() ?? "unknown",
            ["bundleVersion"] = p["node"]?["bundle_version"]?.GetValue<string>() ?? string.Empty,
            ["bundleRevision"] = bundleRevision,
            ["diagnosticsAvailable"] = diagnosticsAvailable,
            ["logCleanupAvailable"] = logCleanupAvailable,
            ["role"] = role,
            ["leader"] = p["ha"]?["leader"]?.GetValue<string>() ?? string.Empty,
            ["appMode"] = p["ha"]?["app_mode"]?.GetValue<string>() ?? "off",
            ["trafficReady"] = trafficReady,
            ["hotStartReady"] = hotStartReady,
            ["hotStartBlockers"] = hotStartBlockers,
            ["tlsReady"] = tlsReady,
            ["isActive"] = isActive,
            ["host"] = SanitizeNode(p["host"]),
            ["firewall"] = SanitizeNode(p["firewall"]),
            ["wireguard"] = SanitizeNode(p["wireguard"]),
            ["postgres"] = SanitizeNode(p["postgres"]),
            ["storage"] = SanitizeNode(p["storage"]),
            ["update"] = BuildPublicUpdate(p["update"] as JsonObject),
            ["docker"] = new
            {
                containerCount = p["docker"]?["container_count"]?.GetValue<int>() ?? 0,
                assignedAppCount = p["docker"]?["assigned_app_count"]?.GetValue<int>() ?? 0,
                preparedAppCount = p["docker"]?["prepared_app_count"]?.GetValue<int>() ?? 0,
                imagesReady = p["docker"]?["images_ready"]?.GetValue<int>() ?? 0,
                imagesMissing = p["docker"]?["images_missing"]?.GetValue<int>() ?? 0,
                runningContainerCount = runningContainers,
                missingContainerCount = missingContainers,
                unhealthyContainerCount = unhealthyContainers,
                restartingContainerCount = restartingContainers,
                issueContainerCount = issueContainers,
            },
            ["services"] = services.ToArray(),
            ["containers"] = containers.ToArray(),
        };
    }

    private static Dictionary<string, JsonObject> ReadTopologyMeta(IEnumerable<JsonObject> payloads)
    {
        var result = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        foreach (var payload in payloads)
        {
            if (payload["topology"] is not JsonArray topology) continue;
            foreach (var entry in topology.OfType<JsonObject>())
            {
                var id = entry["id"]?.GetValue<string>()?.Trim();
                if (!string.IsNullOrWhiteSpace(id)) result[id] = entry;
            }
            if (result.Count > 0) break;
        }
        return result;
    }

    private static object? SanitizeNode(JsonNode? node)
        => node is null ? null : JsonSerializer.Deserialize<object>(node.ToJsonString());

    private static object? BuildPublicUpdate(JsonObject? update)
    {
        if (update is null) return null;
        var changed = update["changed_services"] is JsonArray services
            ? services.Select(x => x?.GetValue<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).ToArray()
            : Array.Empty<string?>();
        var hasError = (ClusterTelemetryNormalizer.Number(update["failed_count"]) ?? 0) > 0 || !string.IsNullOrWhiteSpace(update["error"]?.GetValue<string>())
            || !string.IsNullOrWhiteSpace(update["watchtower_error"]?.GetValue<string>());
        return new
        {
            mode = update["mode"]?.GetValue<string>() ?? "unknown",
            watchtowerRunning = update["watchtower_running"]?.GetValue<bool>() == true,
            running = update["running"]?.GetValue<bool>() ?? (update["watchtower_running"]?.GetValue<bool>() == true),
            currentService = ClusterTelemetryNormalizer.Text(update["current_service"]),
            lastScanAt = ClusterTelemetryNormalizer.Text(update["last_scan_at"]),
            nextScanAt = ClusterTelemetryNormalizer.Text(update["next_scan_at"]),
            heartbeatAt = ClusterTelemetryNormalizer.Text(update["heartbeat_at"]),
            failedCount = ClusterTelemetryNormalizer.Number(update["failed_count"]),
            pendingCount = ClusterTelemetryNormalizer.Number(update["pending_count"]),
            error = ClusterTelemetryNormalizer.Text(update["error"]),
            services = (update["services"] as JsonArray ?? new()).OfType<JsonObject>().Take(128).Select(row => new
            {
                service = ClusterTelemetryNormalizer.Text(row["service"]),
                status = ClusterTelemetryNormalizer.Text(row["status"]),
                desiredState = ClusterTelemetryNormalizer.Text(row["desired_state"]),
                currentImage = ClusterTelemetryNormalizer.Text(row["current_image"]),
                targetImage = ClusterTelemetryNormalizer.Text(row["target_image"]),
                lastGoodImage = ClusterTelemetryNormalizer.Text(row["last_good_image"]),
                error = ClusterTelemetryNormalizer.Text(row["error"]),
                pullError = ClusterTelemetryNormalizer.Text(row["pull_error"]),
                pullStatus = ClusterTelemetryNormalizer.Text(row["pull_status"]),
                lastCheckedAt = ClusterTelemetryNormalizer.Text(row["last_checked_at"]),
                retryInSeconds = ClusterTelemetryNormalizer.Number(row["retry_in_seconds"]),
            }).ToArray(),
            status = update["status"]?.GetValue<string>() ?? "unknown",
            startedAt = update["started_at"]?.GetValue<string>(),
            completedAt = update["completed_at"]?.GetValue<string>(),
            changedServices = changed,
            pollIntervalSeconds = update["poll_interval_seconds"]?.GetValue<int>() ?? 0,
            hasError,
        };
    }

    private static IEnumerable<Dictionary<string, object?>> ReadEvents(JsonObject p)
    {
        if (p["events"] is not JsonArray events) yield break;
        foreach (var e in events.OfType<JsonObject>()) yield return BuildPublicEvent(e, ClusterTelemetryNormalizer.Text(p["node"]?["id"]));
    }

    private IEnumerable<Dictionary<string, object?>> ReadControlEvents()
    {
        foreach (var e in _controlEvents) yield return BuildPublicEvent(e);
    }

    private static Dictionary<string, object?> BuildPublicEvent(JsonObject e, string? nodeId = null)
        => new()
        {
            ["id"] = StableEventId(nodeId, e),
            ["at"] = e["at"]?.GetValue<string>(),
            ["node"] = e["node"]?.GetValue<string>() ?? nodeId,
            ["kind"] = e["kind"]?.GetValue<string>(),
            ["severity"] = e["severity"]?.GetValue<string>(),
            ["title"] = e["title"]?.GetValue<string>(),
            ["message"] = e["message"]?.GetValue<string>() ?? e["detail"]?.GetValue<string>(),
        };

    private static string PublicEventDedupeKey(Dictionary<string, object?> evt)
    {
        var kind = evt.GetValueOrDefault("kind")?.ToString() ?? string.Empty;
        if (kind == "cluster.leader_changed")
            return $"{kind}|{evt.GetValueOrDefault("message")?.ToString()?.Trim().ToLowerInvariant()}";
        if (kind == "edge.public_ready")
            return $"{kind}|{evt.GetValueOrDefault("node")?.ToString()?.Trim().ToUpperInvariant()}";
        return evt.GetValueOrDefault("id")?.ToString() ?? Guid.NewGuid().ToString("N");
    }

    private static bool IsPrimaryRole(string? role)
        => role is not null && (role.Equals("primary", StringComparison.OrdinalIgnoreCase)
            || role.Equals("leader", StringComparison.OrdinalIgnoreCase)
            || role.Equals("master", StringComparison.OrdinalIgnoreCase));

    private static string NodeSortKey(AgentState state)
        => state.Payload?["node"]?["id"]?.GetValue<string>() ?? state.NodeId;
}
