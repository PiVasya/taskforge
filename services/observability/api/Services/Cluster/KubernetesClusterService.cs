using System.IO.Compression;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TaskForge.Observability.Api.Services.Cluster;

// Kubernetes API client with read access to cluster Pod metadata/logs, the
// configured app/database namespaces, and one explicit rollout patch permission.
// No host mounts, exec, secret listing, Docker socket or user-supplied URLs.
// The projected account is scoped to ONE Kubernetes cluster.
internal sealed partial class KubernetesClusterService
{
    internal const string ClientName = "taskforge-kubernetes-api";
    internal const string HostMetricsClientName = "taskforge-node-exporter";
    internal const string NodeControlClientName = "taskforge-node-control";
    internal const string CredentialDirectory = "/var/run/secrets/taskforge-kube-api";
    internal const string HostMetricsTokenFile = "/var/run/secrets/taskforge-host-node/token";
    internal const string AppNamespace = "taskforge-k3s-lab";
    internal const string DbNamespace = "taskforge-k3s-lab-db";
    private readonly IHttpClientFactory clients;
    private readonly ILogger<KubernetesClusterService> logger;
    private readonly Func<CancellationToken, Task<string>> readToken;
    private readonly string[] _namespaces;
    private readonly string _clusterName;
    private readonly string _clusterId;
    private readonly string _databaseClusterPrefix;
    private readonly string _databaseEngine;
    private readonly string? _hostNodeMetricsToken;
    private readonly string _hostNodeMetricsTokenFile;
    private readonly object _hostMetricsGate = new();
    private readonly Dictionary<string, HostCpuCounterSample> _hostCpuCounters = new(StringComparer.Ordinal);

    public KubernetesClusterService(IHttpClientFactory clients, ILogger<KubernetesClusterService> logger, IConfiguration configuration)
        : this(clients, logger, configuration, ct => File.ReadAllTextAsync(Path.Combine(CredentialDirectory, "token"), ct)) { }

    internal KubernetesClusterService(IHttpClientFactory clients, ILogger<KubernetesClusterService> logger,
        IConfiguration configuration, Func<CancellationToken, Task<string>> readToken)
    {
        this.clients = clients;
        this.logger = logger;
        this.readToken = readToken;
        _namespaces = ReadNamespaceConfiguration(configuration);
        _clusterName = configuration["KubernetesTelemetry:ClusterName"] ?? string.Empty;
        _clusterId = configuration["KubernetesTelemetry:ClusterId"] ?? string.Empty;
        _databaseClusterPrefix = configuration["KubernetesTelemetry:DatabaseClusterPrefix"] ?? "taskforge-pg";
        _databaseEngine = ReadDatabaseEngine(configuration);
        var hostMetricsToken = configuration["KubernetesTelemetry:HostNodeMetricsToken"]?.Trim();
        _hostNodeMetricsToken = hostMetricsToken is not null && Regex.IsMatch(hostMetricsToken, @"\A[a-f0-9]{64}\z", RegexOptions.CultureInvariant) ? hostMetricsToken : null;
        _hostNodeMetricsTokenFile = configuration["KubernetesTelemetry:HostNodeMetricsTokenFile"] ?? HostMetricsTokenFile;
        if (!Path.IsPathFullyQualified(_hostNodeMetricsTokenFile))
            throw new InvalidOperationException("KubernetesTelemetry:HostNodeMetricsTokenFile must be an absolute path.");
    }

    internal const int PerLogBytes = 2 * 1024 * 1024;
    internal const int TotalLogBytes = 256 * 1024 * 1024;
    private readonly SemaphoreSlim _archiveGate = new(1, 1);
    private readonly object _metricHistoryGate = new();
    private readonly Dictionary<string, List<NodeMetricSample>> _metricHistory = new(StringComparer.Ordinal);
    private static readonly TimeSpan MetricHistoryRetention = TimeSpan.FromHours(1);
    private const int MetricHistoryMaxSamplesPerNode = 720;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly JsonSerializerOptions CompactJsonOptions = new(JsonSerializerDefaults.Web);

    internal static string[] ReadNamespaceConfiguration(IConfiguration configuration)
    {
        var app = configuration["KubernetesTelemetry:Namespace"];
        var database = configuration["KubernetesTelemetry:DatabaseNamespace"];
        // Keep the explicit single-node development fixture compatible. A partial
        // override must never mix namespaces from different database topologies.
        if (app is null && database is null) return [AppNamespace, DbNamespace];
        static bool Valid(string? value) => value is not null &&
            Regex.IsMatch(value, @"\A[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\z", RegexOptions.CultureInvariant);
        if (!Valid(app) || !Valid(database) || app == database)
            throw new InvalidOperationException("Configure two distinct Kubernetes telemetry namespaces.");
        return [app!, database!];
    }

    internal static string ReadDatabaseEngine(IConfiguration configuration)
    {
        var engine = configuration["KubernetesTelemetry:DatabaseEngine"] ?? "pgedge";
        if (engine is not "pgedge")
            throw new InvalidOperationException("KubernetesTelemetry:DatabaseEngine must be pgedge.");
        return engine;
    }

    internal static async Task<string?> ReadHostNodeMetricsTokenAsync(string path, string? fallback, CancellationToken ct)
    {
        try
        {
            var token = (await File.ReadAllTextAsync(path, ct)).Trim();
            if (Regex.IsMatch(token, @"\A[a-f0-9]{64}\z", RegexOptions.CultureInvariant)) return token;
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (UnauthorizedAccessException) { }
        catch (IOException) { }
        return fallback is not null && Regex.IsMatch(fallback, @"\A[a-f0-9]{64}\z", RegexOptions.CultureInvariant) ? fallback : null;
    }

    internal static HttpClientHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        ServerCertificateCustomValidationCallback = (_, certificate, peerChain, errors) =>
        {
            // Honor hostname validation, replacing only the trust roots with the
            // actual Kubernetes CA. Never accept any certificate unconditionally.
            if (certificate == null || (errors & (SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateNotAvailable)) != 0)
                return false;
            using var chain = new X509Chain();
            var roots = new X509Certificate2Collection();
            try
            {
                roots.ImportFromPemFile(Path.Combine(CredentialDirectory, "ca.crt"));
                chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.AddRange(roots);
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                chain.ChainPolicy.DisableCertificateDownloads = true;
                if (peerChain != null)
                    foreach (var element in peerChain.ChainElements.Cast<X509ChainElement>().Skip(1))
                        chain.ChainPolicy.ExtraStore.Add(element.Certificate);
                return chain.Build(certificate);
            }
            finally { foreach (var root in roots) root.Dispose(); }
        }
    };

    internal sealed record Container(string Name, string Image, bool Ready, int Restarts, string State, string? Reason, bool Init, bool Ephemeral = false);
    internal sealed record NodeMetricSample(DateTimeOffset At, double? CpuPercent, double? CpuStealPercent, long? MemoryUsedBytes, long? MemoryTotalBytes);
    internal sealed record ClusterNodeRoleSnapshot(string Id, bool FullApi, bool Compute, bool Database,
        bool DatabaseReady, bool Ready, bool Schedulable, string? OriginIp);
    internal sealed record NodeExporterMetricSample(double? TotalCpuSeconds, double? IdleCpuSeconds, double? StealCpuSeconds, double? TemperatureC, string? TemperatureLabel,
        long? MemoryTotalBytes = null, long? MemoryAvailableBytes = null, long? DiskTotalBytes = null, long? DiskFreeBytes = null, double? UptimeSeconds = null);
    private sealed record HostCpuCounterSample(DateTimeOffset At, double TotalCpuSeconds, double IdleCpuSeconds, double StealCpuSeconds);
    internal sealed record Pod(string Namespace, string Name, string? NodeName, string Phase, bool Ready, string? OwnerKind, string? OwnerName,
        string? CreatedAt, string? DeletionTimestamp, Container[] Containers, string? WorkloadName = null);
    internal sealed record Node(string Id, bool Ready, string? KubeletVersion, string? OsImage, string? Architecture, string? CpuCapacity,
        string? MemoryCapacity, string? CpuAllocatable, string? MemoryAllocatable, string? CreatedAt, string[] Warnings,
        double? CpuPercent = null, long? MemoryUsedBytes = null, long? MemoryTotalBytes = null,
        long? DiskUsedBytes = null, long? DiskTotalBytes = null, string? StartedAt = null,
        DateTimeOffset? MetricsAt = null, string? MetricsError = null, NodeMetricSample[]? History = null,
        double? CpuStealPercent = null, double? TemperatureC = null, string? TemperatureLabel = null, DateTimeOffset? HostMetricsAt = null);
    internal sealed record Workload(string Namespace, string Kind, string Name, int Desired, int Ready, int Available,
        bool Current = false, string? ComputeBase = null, string? NodeId = null);
    internal sealed record Event(string Namespace, string? Type, string? Reason, string? Object, string? Message, string? At, int Count);
    internal sealed record DatabaseCluster(string Namespace, string Name, string Phase, int Instances, int ReadyInstances,
        string? CurrentPrimary, bool Ready);
    internal sealed record VolumeClaim(string Namespace, string Name, string? NodeId, string Phase, string? Capacity,
        string? StorageClass, string[] PodNames);
    internal sealed record Snapshot(string Mode, DateTimeOffset GeneratedAt, Node[] Nodes, Pod[] Pods, Workload[] Workloads, Event[] Events,
        string AppNamespace, string DatabaseNamespace, string DatabaseEngine, DatabaseCluster[] DatabaseClusters,
        VolumeClaim[] VolumeClaims, string StorageNote);
    internal sealed record LogResult(string Path, string Status, int Bytes, bool MayBeTruncated);
    internal sealed record RolloutTarget(string Resource, string Kind, string Name);
    internal sealed record RolloutState(string UpdateId, string Phase, int Completed, int WorkloadCount,
        string? CurrentWorkload, string? FailedWorkload, string? Error, DateTimeOffset StartedAt,
        DateTimeOffset UpdatedAt, RolloutTarget[] Targets);
    internal sealed record RolloutView(string UpdateId, string Namespace, string Phase, int Completed,
        int WorkloadCount, string? CurrentWorkload, string? FailedWorkload, string? Error,
        DateTimeOffset StartedAt, DateTimeOffset UpdatedAt, string? ReleaseCommit = null);
    internal sealed record ClusterImageRelease(int SchemaVersion, string Repository, string Branch, string Commit,
        string WorkflowRunId, DateTimeOffset CreatedAt, Dictionary<string, string> Images,
        Dictionary<string, string>? MigrationFingerprints = null);
    internal sealed record ClusterUpdateState(string UpdateId, string ReleaseCommit, string Phase, int Completed,
        int WorkloadCount, string? CurrentWorkload, string? FailedWorkload, string? Error,
        DateTimeOffset StartedAt, DateTimeOffset UpdatedAt);
    internal sealed class RolloutConflictException(string message)
        : Exception(message)
    { }

    internal async Task<ClusterNodeRoleSnapshot[]> ReadClusterNodeRolesAsync(CancellationToken ct)
    {
        if (!Regex.IsMatch(_clusterId, @"\A[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}\z", RegexOptions.CultureInvariant) ||
            !Regex.IsMatch(_databaseClusterPrefix, @"\A[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\z", RegexOptions.CultureInvariant))
            throw new InvalidOperationException("Cluster role reconciliation is not configured for this cluster.");

        var nodeItems = await ListAsync("api/v1/nodes", ct);
        var databaseItems = await ListAsync($"apis/postgresql.cnpg.io/v1/namespaces/{Uri.EscapeDataString(_namespaces[1])}/clusters", ct);
        var databases = databaseItems.Select(item =>
        {
            var metadata = Field(item, "metadata");
            var name = Text(metadata, "name") ?? string.Empty;
            var nodeId = name.StartsWith(_databaseClusterPrefix + "-", StringComparison.Ordinal)
                ? name[(_databaseClusterPrefix.Length + 1)..] : string.Empty;
            var desired = Int(Field(item, "spec"), "instances", 1);
            var ready = Int(Field(item, "status"), "readyInstances");
            var phase = Text(Field(item, "status"), "phase") ?? string.Empty;
            return (NodeId: nodeId, Ready: desired > 0 && ready >= desired &&
                phase.Contains("healthy", StringComparison.OrdinalIgnoreCase));
        }).Where(x => x.NodeId.Length > 0).ToDictionary(x => x.NodeId, StringComparer.Ordinal);

        var result = new List<ClusterNodeRoleSnapshot>();
        foreach (var item in nodeItems)
        {
            var metadata = Field(item, "metadata");
            var id = Text(metadata, "name");
            var labels = Field(metadata, "labels");
            if (id is null || Text(labels, "taskforge.io/member") != "true" ||
                Text(labels, "taskforge.io/cluster-id") != _clusterId) continue;
            var database = databases.TryGetValue(id, out var databaseState);
            var status = Field(item, "status");
            var ready = Items(status, "conditions").Any(condition => Text(condition, "type") == "Ready" &&
                Text(condition, "status") == "True");
            var schedulable = !Bool(Field(item, "spec"), "unschedulable");
            var address = Items(status, "addresses").FirstOrDefault(candidate => Text(candidate, "type") == "ExternalIP");
            var origin = Text(address, "address");
            result.Add(new(id, Text(labels, "taskforge.io/full-api") == "true",
                Text(labels, "taskforge.io/compute") == "true", database,
                database && databaseState.Ready, ready, schedulable, origin));
        }
        return result.OrderBy(x => x.Id, StringComparer.Ordinal).ToArray();
    }

    internal async Task ApplyClusterNodeRolesAsync(string nodeId, bool fullApi, bool compute, bool enabled,
        bool draining, IReadOnlyDictionary<string, int>? computeReplicas, CancellationToken ct,
        bool applyComputeConfiguration = false)
    {
        var inventory = await ReadClusterNodeRolesAsync(ct);
        var node = inventory.SingleOrDefault(x => x.Id == nodeId)
            ?? throw new InvalidOperationException("The selected node is not a member of this TaskForge cluster.");
        if (node.Database != fullApi)
            throw new InvalidOperationException("PostgreSQL topology must be reconciled before changing this node's Full API role.");
        if (fullApi && !node.DatabaseReady)
            throw new InvalidOperationException("Full API requires a healthy local PostgreSQL primary on this node.");

        var effectiveFullApi = fullApi && enabled && !draining;
        var effectiveCompute = compute && enabled && !draining;
        // Changing Full API must not reset unrelated worker replica counts.
        if (effectiveCompute != node.Compute || applyComputeConfiguration)
            await ApplyComputeReplicasAsync(nodeId, effectiveCompute, computeReplicas, ct);

        var path = $"api/v1/nodes/{Uri.EscapeDataString(nodeId)}";
        var current = await GetObjectAsync(path, ct);
        var metadata = Field(current, "metadata");
        var labels = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["taskforge.io/full-api"] = effectiveFullApi ? "true" : "false",
            ["taskforge.io/compute"] = effectiveCompute ? "true" : "false",
            ["taskforge.io/database"] = node.Database ? "true" : "false"
        };
        var patch = JsonContent.Create(new
        {
            metadata = new { resourceVersion = Text(metadata, "resourceVersion"), labels },
            spec = new { unschedulable = !enabled || draining }
        }, mediaType: new MediaTypeHeaderValue("application/merge-patch+json"));
        using var client = clients.CreateClient(ClientName);
        using var request = await RequestAsync(path, ct, HttpMethod.Patch, patch);
        using var response = await TaskForgeLatency.MeasureAsync("http.send", "send", () => client.SendAsync(request, ct));
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Kubernetes rejected role changes with HTTP {(int)response.StatusCode}.", null, response.StatusCode);
    }

    internal async Task ApplyComputeReplicasAsync(string nodeId, string baseName, int replicas, CancellationToken ct)
    {
        if (!new[] { "execution-worker", "sql-worker", "code-analyzer", "image-analyzer", "cpp-runner", "csharp-runner", "java-runner", "python-runner", "pascal-runner", "javascript-runner", "sql-postgres", "sql-mysql" }.Contains(baseName, StringComparer.Ordinal) ||
            !Regex.IsMatch(nodeId, @"\A[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?\z", RegexOptions.CultureInvariant) || replicas < 0)
            throw new InvalidOperationException("Invalid compute workload request.");
        var path = $"apis/apps/v1/namespaces/{Uri.EscapeDataString(_namespaces[0])}/deployments/{Uri.EscapeDataString(ComputeName(baseName, nodeId))}";
        var workload = await GetObjectAsync(path, ct);
        var labels = Field(Field(workload, "metadata"), "labels");
        var templateLabels = Field(Field(Field(Field(workload, "spec"), "template"), "metadata"), "labels");
        if (Text(labels, "taskforge.io/node") != nodeId || Text(templateLabels, "taskforge.io/node") != nodeId || Text(templateLabels, "app") != baseName)
            throw new InvalidOperationException("Compute workload ownership does not match the selected node.");
        var patch = JsonContent.Create(new { spec = new { replicas } }, mediaType: new MediaTypeHeaderValue("application/merge-patch+json"));
        using var client = clients.CreateClient(ClientName);
        using var request = await RequestAsync(path, ct, HttpMethod.Patch, patch);
        using var response = await TaskForgeLatency.MeasureAsync("http.send", "send", () => client.SendAsync(request, ct));
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Kubernetes rejected the worker scale request with HTTP {(int)response.StatusCode}.", null, response.StatusCode);
    }

    internal async Task RestartComputeWorkloadAsync(string nodeId, string baseName, string restartMarker, CancellationToken ct)
    {
        if (!new[] { "execution-worker", "sql-worker", "code-analyzer", "image-analyzer", "cpp-runner", "csharp-runner", "java-runner", "python-runner", "pascal-runner", "javascript-runner", "sql-postgres", "sql-mysql" }.Contains(baseName, StringComparer.Ordinal) ||
            !Regex.IsMatch(nodeId, @"\A[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?\z", RegexOptions.CultureInvariant) ||
            !Regex.IsMatch(restartMarker, @"\A[a-f0-9]{32}\z", RegexOptions.CultureInvariant))
            throw new InvalidOperationException("Invalid compute restart request.");
        var path = $"apis/apps/v1/namespaces/{Uri.EscapeDataString(_namespaces[0])}/deployments/{Uri.EscapeDataString(ComputeName(baseName, nodeId))}";
        var workload = await GetObjectAsync(path, ct);
        var labels = Field(Field(workload, "metadata"), "labels");
        var templateLabels = Field(Field(Field(Field(workload, "spec"), "template"), "metadata"), "labels");
        if (Text(labels, "taskforge.io/node") != nodeId || Text(templateLabels, "taskforge.io/node") != nodeId || Text(templateLabels, "app") != baseName)
            throw new InvalidOperationException("Compute workload ownership does not match the selected node.");
        var patch = JsonContent.Create(new { spec = new { template = new { metadata = new { annotations = new Dictionary<string, string> { ["taskforge.io/restart-request"] = restartMarker } } } } },
            mediaType: new MediaTypeHeaderValue("application/merge-patch+json"));
        using var client = clients.CreateClient(ClientName);
        using var request = await RequestAsync(path, ct, HttpMethod.Patch, patch);
        using var response = await TaskForgeLatency.MeasureAsync("http.send", "send", () => client.SendAsync(request, ct));
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Kubernetes rejected the worker restart request with HTTP {(int)response.StatusCode}.", null, response.StatusCode);
    }

    private async Task ApplyComputeReplicasAsync(string nodeId, bool enabled, IReadOnlyDictionary<string, int>? configured,
        CancellationToken ct)
    {
        var pathPrefix = $"apis/apps/v1/namespaces/{Uri.EscapeDataString(_namespaces[0])}/deployments/";
        foreach (var baseName in new[] { "execution-worker", "sql-worker", "code-analyzer", "image-analyzer", "cpp-runner", "csharp-runner", "java-runner", "python-runner", "pascal-runner", "javascript-runner", "sql-postgres", "sql-mysql" })
        {
            var name = ComputeName(baseName, nodeId);
            JsonElement workload;
            try { workload = await GetObjectAsync(pathPrefix + Uri.EscapeDataString(name), ct); }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                if (!enabled) continue;
                throw new InvalidOperationException($"Compute workload {name} has not been installed by the current release.");
            }
            var metadata = Field(workload, "metadata");
            var templateMetadata = Field(Field(Field(workload, "spec"), "template"), "metadata");
            var templateLabels = Field(templateMetadata, "labels");
            if (Text(Field(metadata, "labels"), "taskforge.io/node") != nodeId ||
                Text(templateLabels, "taskforge.io/node") != nodeId || Text(templateLabels, "app") != baseName)
                throw new InvalidOperationException($"Compute workload {name} is not owned by the selected node.");
            var defaultReplicas = baseName == "image-analyzer" ? 0 : baseName is "cpp-runner" or "csharp-runner" or "java-runner" or "python-runner" or "pascal-runner" ? 2 : 1;
            var replicas = 0;
            if (enabled) replicas = configured is not null && configured.TryGetValue(baseName, out var saved) ? saved : defaultReplicas;
            var patch = JsonContent.Create(new { spec = new { replicas } },
                mediaType: new MediaTypeHeaderValue("application/merge-patch+json"));
            using var client = clients.CreateClient(ClientName);
            using var request = await RequestAsync(pathPrefix + Uri.EscapeDataString(name), ct, HttpMethod.Patch, patch);
            using var response = await TaskForgeLatency.MeasureAsync("http.send", "send", () => client.SendAsync(request, ct));
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"Kubernetes rejected compute role changes with HTTP {(int)response.StatusCode}.", null, response.StatusCode);
        }
    }

    private const string RolloutStateAnnotation = "taskforge.io/cluster-rollout";
    private static readonly TimeSpan RolloutHeartbeatExpiry = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan WorkloadRolloutTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan WorkloadPollInterval = TimeSpan.FromSeconds(2);
    private static readonly ConcurrentDictionary<string, byte> LocalRollouts = new(StringComparer.Ordinal);

    private const string ReleaseUpdateLabel = "taskforge.io/cluster-update";
    private const string MigrationFingerprintAnnotation = "taskforge.io/migration-fingerprint";
    private static readonly HashSet<string> MigrationServiceNames = new(StringComparer.Ordinal)
    {
        "identity-api", "education-api", "tasks-api", "solutions-api", "execution-api", "ai-api",
        "support-api", "minecraft-api", "files-api", "notifications-api", "observability-api"
    };
    private const string NodeAgentTemplateAnnotation = "taskforge.io/node-agent-template";
    private static readonly Lazy<string> NodeAgentTemplate = new(() =>
    {
        using var stream = typeof(KubernetesClusterService).Assembly.GetManifestResourceStream("TaskForge.Observability.Api.Services.Cluster.node-agent-pod.json")
            ?? throw new InvalidOperationException("Node agent release template is missing.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    });
    private static string NodeAgentTemplateRevision => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(NodeAgentTemplate.Value))).ToLowerInvariant();
    private const string ReleaseUpdateStateAnnotation = "taskforge.io/cluster-update-state";
    private static readonly HashSet<string> ReleaseImageNames = new(StringComparer.Ordinal)
    {
        "ai-api", "browser-api", "code-analyzer", "cpp-runner", "csharp-runner", "education-api",
        "execution-api", "execution-worker", "files-api", "front", "gateway", "identity-api",
        "image-analyzer", "java-runner", "javascript-runner", "minecraft-api", "node-agent",
        "notifications-api", "observability-api", "pascal-runner", "python-runner", "rating-worker",
        "solutions-api", "sql-worker", "support-api", "support-bot", "tasks-api"
    };

    // The browser downloads the latest successful CI manifest and submits it
    // here. This API validates provenance and immutable GHCR references, then
    // starts a separate updater Job so observability-api can update itself.
    internal async Task<RolloutView> StartReleaseUpdateAsync(string manifestJson, CancellationToken ct)
    {
        var release = ParseReleaseManifest(manifestJson);
        var active = await ReadActiveReleaseUpdateAsync(ct);
        if (active is not null) return active;

        var observer = await GetObjectAsync(
            $"apis/apps/v1/namespaces/{Uri.EscapeDataString(_namespaces[0])}/daemonsets/observability-api", ct);
        if (Text(Field(Field(observer, "metadata"), "labels"), "taskforge.io/cluster") != _clusterName ||
            !IsWorkloadReady(observer, "DaemonSet", out var desired) || desired == 0)
            throw new RolloutConflictException("observability-api должен быть готов до запуска обновления кластера.");

        var updateId = Guid.NewGuid().ToString("N");
        var jobName = $"taskforge-cluster-update-{updateId[..12]}";
        var now = DateTimeOffset.UtcNow;
        var state = new ClusterUpdateState(updateId, release.Commit, "running", 0, 0,
            "Подготовка release", null, null, now, now);
        var job = BuildReleaseUpdateJob(observer, release, state, jobName);
        await CreateJobAsync(job, ct);
        return ToView(state);
    }

    internal async Task<RolloutView?> ReadReleaseUpdateAsync(string updateId, CancellationToken ct)
    {
        if (!Regex.IsMatch(updateId, @"\A[a-f0-9]{32}\z", RegexOptions.CultureInvariant)) return null;
        return await ReadReleaseUpdateJobAsync($"taskforge-cluster-update-{updateId[..12]}", ct);
    }

    internal async Task<RolloutView?> ReadActiveReleaseUpdateAsync(CancellationToken ct)
    {
        var jobs = await ListAsync($"apis/batch/v1/namespaces/{Uri.EscapeDataString(_namespaces[0])}/jobs", ct);
        foreach (var job in jobs
            .Where(item => Text(Field(Field(item, "metadata"), "labels"), ReleaseUpdateLabel) == "true")
            .OrderByDescending(item => Text(Field(item, "metadata"), "creationTimestamp"), StringComparer.Ordinal))
        {
            var name = Text(Field(job, "metadata"), "name");
            if (string.IsNullOrWhiteSpace(name)) continue;
            var view = ReadReleaseUpdateState(job);
            if (view is { Phase: "running" }) return view;
        }
        return null;
    }

    // This entrypoint runs only inside the isolated updater Job, not in the
    // HTTP process. The Job survives the rolling restart of observability-api.
    internal async Task ExecuteReleaseUpdateAsync(string manifestJson, string updateId, string jobName, CancellationToken ct)
    {
        var release = ParseReleaseManifest(manifestJson);
        var current = new ClusterUpdateState(updateId, release.Commit, "running", 0, 0,
            "Проверка состава кластера", null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        try
        {
            var groups = new[]
            {
                (Resource: "deployments", Kind: "Deployment"),
                (Resource: "daemonsets", Kind: "DaemonSet"),
                (Resource: "statefulsets", Kind: "StatefulSet")
            };
            var workloads = new List<(string Resource, string Kind, JsonElement Item)>();
            foreach (var group in groups)
            {
                var path = $"apis/apps/v1/namespaces/{Uri.EscapeDataString(_namespaces[0])}/{group.Resource}";
                workloads.AddRange((await ListAsync(path, ct)).Select(item => (group.Resource, group.Kind, item)));
            }
            workloads = workloads
                .Where(item => Text(Field(Field(item.Item, "metadata"), "labels"), "taskforge.io/cluster") == _clusterName)
                .OrderBy(item => item.Kind == "DaemonSet" && Text(Field(item.Item, "metadata"), "name") == "observability-api" ? -1 : 0)
                .ThenBy(item => item.Kind, StringComparer.Ordinal)
                .ThenBy(item => Text(Field(item.Item, "metadata"), "name"), StringComparer.Ordinal)
                .ToList();

            var changedWorkloads = new List<(string Resource, string Kind, string Name, int Desired)>();
            foreach (var item in workloads)
            {
                var metadata = Field(item.Item, "metadata");
                var name = Text(metadata, "name") ?? throw new InvalidOperationException("Managed workload has no name.");
                if (!IsWorkloadReady(item.Item, item.Kind, out var desired) && desired > 0)
                    throw new RolloutConflictException($"{item.Kind}/{name} не готов; сначала восстановите его, затем повторите обновление.");
                var template = Field(Field(item.Item, "spec"), "template");
                if (PodImagesNeedUpdate(Field(template, "spec"), release.Images) ||
                    (item.Kind == "DaemonSet" && name == "node-exporter" && NodeAgentNeedsUpdate(template, release.Images)) ||
                    (item.Kind == "DaemonSet" && name == "observability-api" && ObservabilityNeedsNodeAgentToken(Field(template, "spec"))))
                    changedWorkloads.Add((item.Resource, item.Kind, name, desired));
            }

            if (workloads.Any(item => item.Kind == "DaemonSet" && Text(Field(item.Item, "metadata"), "name") == "node-exporter"))
            {
                await CheckNodeAgentPrerequisitesAsync(false, ct);
                await ReconcileNodeAgentEtcdEgressAsync(ct);
                await CheckNodeAgentPrerequisitesAsync(true, ct);
            }

            var migrationTargets = await FindChangedMigrationJobsAsync(release, updateId, ct);
            current = current with
            {
                WorkloadCount = migrationTargets.Count + changedWorkloads.Count,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            await SaveReleaseUpdateStateAsync(jobName, current, ct);

            foreach (var migration in migrationTargets)
            {
                var label = $"Миграция {migration.Service}";
                current = current with { CurrentWorkload = label, UpdatedAt = DateTimeOffset.UtcNow };
                await SaveReleaseUpdateStateAsync(jobName, current, ct);
                await CreateJobAsync(migration.Job, ct);
                await WaitForMigrationJobAsync(migration.Name, migration.Service, ct);
                if (migration.Fingerprint is not null)
                    await SaveMigrationCheckpointAsync(migration.Service, migration.Fingerprint, ct);
                current = current with { Completed = current.Completed + 1, CurrentWorkload = null, UpdatedAt = DateTimeOffset.UtcNow };
                await SaveReleaseUpdateStateAsync(jobName, current, ct);
            }

            foreach (var target in changedWorkloads)
            {
                var workloadName = $"{target.Kind}/{target.Name}";
                current = current with { CurrentWorkload = workloadName, UpdatedAt = DateTimeOffset.UtcNow };
                await SaveReleaseUpdateStateAsync(jobName, current, ct);
                var path = $"apis/apps/v1/namespaces/{Uri.EscapeDataString(_namespaces[0])}/{target.Resource}/{Uri.EscapeDataString(target.Name)}";
                var item = await GetObjectAsync(path, ct);
                await PatchWorkloadImagesAsync(path, item, release, ct);
                if (target.Desired > 0) await WaitForWorkloadReadyAsync(path, target.Kind, ct);
                current = current with { Completed = current.Completed + 1, CurrentWorkload = null, UpdatedAt = DateTimeOffset.UtcNow };
                await SaveReleaseUpdateStateAsync(jobName, current, ct);
            }

            current = current with { Phase = "succeeded", CurrentWorkload = null, Error = null, UpdatedAt = DateTimeOffset.UtcNow };
            await SaveReleaseUpdateStateAsync(jobName, current, ct);
            logger.LogInformation("[TFK8S] RELEASE_UPDATE_COMPLETED updateId={UpdateId} release={Release} workloads={Count}",
                updateId, release.Commit, current.WorkloadCount);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            current = current with
            {
                Phase = "failed",
                FailedWorkload = current.CurrentWorkload,
                CurrentWorkload = null,
                Error = ex is RolloutConflictException ? ex.Message : "Обновление остановлено; проверьте состояние workload и логи Job.",
                UpdatedAt = DateTimeOffset.UtcNow
            };
            try { await SaveReleaseUpdateStateAsync(jobName, current, CancellationToken.None); }
            catch (Exception stateError) { logger.LogError(stateError, "Could not persist failed image update updateId={UpdateId}", updateId); }
            logger.LogError(ex, "[TFK8S] RELEASE_UPDATE_FAILED updateId={UpdateId} release={Release}", updateId, release.Commit);
            throw;
        }
    }

    private static ClusterImageRelease ParseReleaseManifest(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 64 * 1024)
            throw new InvalidOperationException("CI release manifest is missing or too large.");
        ClusterImageRelease? release;
        try { release = JsonSerializer.Deserialize<ClusterImageRelease>(json, JsonOptions); }
        catch (JsonException) { release = null; }
        if (release is null || release.SchemaVersion != 1 || release.Repository != "PiVasya/taskforge" || release.Branch != "cluster-v2" ||
            !Regex.IsMatch(release.Commit ?? "", @"\A[0-9a-f]{40}\z", RegexOptions.CultureInvariant) ||
            release.Images is null || !ReleaseImageNames.SetEquals(release.Images.Keys))
            throw new InvalidOperationException("CI release manifest is incomplete or has unexpected provenance.");
        foreach (var (name, image) in release.Images)
        {
            var prefix = $"ghcr.io/pivasya/taskforge-k3s-lab/{name}:";
            if (image is null || !image.StartsWith(prefix, StringComparison.Ordinal) ||
                !Regex.IsMatch(image[prefix.Length..], @"\A[0-9a-f]{40}\z", RegexOptions.CultureInvariant))
                throw new InvalidOperationException($"CI release manifest has an invalid immutable image for {name}.");
        }
        if (release.MigrationFingerprints is not null &&
            (!MigrationServiceNames.SetEquals(release.MigrationFingerprints.Keys) ||
             release.MigrationFingerprints.Values.Any(value => value is null ||
                !Regex.IsMatch(value, @"\A[a-f0-9]{64}\z", RegexOptions.CultureInvariant))))
            throw new InvalidOperationException("CI release migration fingerprints are incomplete or invalid.");
        return release;
    }

    internal JsonObject BuildReleaseUpdateJob(JsonElement observer, ClusterImageRelease release, ClusterUpdateState state, string jobName)
    {
        var templateNode = JsonNode.Parse(Field(Field(observer, "spec"), "template").GetRawText()) as JsonObject
            ?? throw new InvalidOperationException("observability-api Pod template is invalid.");
        var templateMetadata = templateNode["metadata"] as JsonObject ?? new JsonObject();
        templateNode["metadata"] = templateMetadata;
        templateMetadata["labels"] = JsonSerializer.SerializeToNode(new Dictionary<string, string>
        {
            ["app"] = "cluster-update",
            ["taskforge.io/cluster"] = _clusterName,
            [ReleaseUpdateLabel] = "true"
        });
        templateMetadata["annotations"] = new JsonObject();
        var podSpec = templateNode["spec"] as JsonObject ?? throw new InvalidOperationException("observability-api Pod spec is missing.");
        var sourceContainers = podSpec["containers"] as JsonArray ?? throw new InvalidOperationException("observability-api container is missing.");
        var sourceContainer = sourceContainers.Select(node => node as JsonObject)
            .FirstOrDefault(node => node?["name"]?.GetValue<string>() == "observability-api")?.DeepClone() as JsonObject
            ?? throw new InvalidOperationException("observability-api container is missing.");
        var tokenVolume = (podSpec["volumes"] as JsonArray)?.Select(node => node as JsonObject)
            .FirstOrDefault(node => node?["name"]?.GetValue<string>() == "kube-api-access")?.DeepClone();
        if (tokenVolume is null) throw new InvalidOperationException("Kubernetes API token volume is missing.");

        sourceContainer["name"] = "cluster-update";
        // Run the updater from the requested release: its code must understand
        // that release's workload migrations before the observer is rolled.
        sourceContainer["image"] = release.Images["observability-api"];
        sourceContainer["imagePullPolicy"] = "IfNotPresent";
        sourceContainer["command"] = JsonSerializer.SerializeToNode(new[] { "dotnet" });
        sourceContainer["args"] = JsonSerializer.SerializeToNode(new[] { "TaskForge.Observability.Api.dll", "--taskforge-cluster-update" });
        sourceContainer["ports"] = null;
        sourceContainer["readinessProbe"] = null;
        sourceContainer["livenessProbe"] = null;
        sourceContainer["startupProbe"] = null;
        sourceContainer["envFrom"] = null;
        sourceContainer["volumeMounts"] = JsonSerializer.SerializeToNode(new[]
        {
            new { name = "kube-api-access", mountPath = CredentialDirectory, readOnly = true }
        });
        sourceContainer["env"] = JsonSerializer.SerializeToNode(new[]
        {
            new { name = "KubernetesTelemetry__Namespace", value = _namespaces[0] },
            new { name = "KubernetesTelemetry__DatabaseNamespace", value = _namespaces[1] },
            new { name = "KubernetesTelemetry__ClusterName", value = _clusterName },
            new { name = "KubernetesTelemetry__ClusterId", value = _clusterId },
            new { name = "TASKFORGE_UPDATE_ID", value = state.UpdateId },
            new { name = "TASKFORGE_UPDATE_JOB", value = jobName },
            new { name = "TASKFORGE_RELEASE_MANIFEST_B64", value = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(release, JsonOptions))) }
        });
        podSpec["containers"] = new JsonArray(sourceContainer);
        podSpec["volumes"] = new JsonArray(tokenVolume);
        podSpec["automountServiceAccountToken"] = false;
        podSpec["serviceAccountName"] = "taskforge-cluster-updater";
        podSpec["restartPolicy"] = "Never";

        return new JsonObject
        {
            ["apiVersion"] = "batch/v1",
            ["kind"] = "Job",
            ["metadata"] = new JsonObject
            {
                ["name"] = jobName,
                ["namespace"] = _namespaces[0],
                ["labels"] = JsonSerializer.SerializeToNode(new Dictionary<string, string>
                {
                    ["app"] = "cluster-update",
                    ["taskforge.io/cluster"] = _clusterName,
                    [ReleaseUpdateLabel] = "true",
                    ["taskforge.io/update-id"] = state.UpdateId
                }),
                ["annotations"] = JsonSerializer.SerializeToNode(new Dictionary<string, string>
                {
                    [ReleaseUpdateStateAnnotation] = JsonSerializer.Serialize(state, JsonOptions)
                })
            },
            ["spec"] = new JsonObject
            {
                ["backoffLimit"] = 0,
                ["activeDeadlineSeconds"] = 14400,
                ["ttlSecondsAfterFinished"] = 86400,
                ["template"] = templateNode
            }
        };
    }

    private async Task CreateJobAsync(JsonObject job, CancellationToken ct)
    {
        var name = job["metadata"]?["name"]?.GetValue<string>() ?? throw new InvalidOperationException("Kubernetes Job has no name.");
        var path = $"apis/batch/v1/namespaces/{Uri.EscapeDataString(_namespaces[0])}/jobs";
        using var content = JsonContent.Create(job, mediaType: new MediaTypeHeaderValue("application/json"));
        using var client = clients.CreateClient(ClientName);
        using var request = await RequestAsync(path, ct, HttpMethod.Post, content);
        using var response = await TaskForgeLatency.MeasureAsync("http.send", "send", () => client.SendAsync(request, ct));
        if (response.IsSuccessStatusCode) return;
        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            _ = await GetObjectAsync($"{path}/{Uri.EscapeDataString(name)}", ct);
            return;
        }
        throw new HttpRequestException($"Kubernetes rejected Job {name} with HTTP {(int)response.StatusCode}.", null, response.StatusCode);
    }

    internal async Task<List<(string Name, string Service, JsonObject Job, string? Fingerprint)>> FindChangedMigrationJobsAsync(
        ClusterImageRelease release, string updateId, CancellationToken ct)
    {
        var path = $"apis/batch/v1/namespaces/{Uri.EscapeDataString(_namespaces[0])}/jobs";
        var jobs = await ListAsync(path, ct);
        var templates = jobs
            .Where(job => Text(Field(Field(job, "metadata"), "labels"), "taskforge.io/cluster") == _clusterName)
            .Where(job => Text(Field(Field(Field(Field(job, "spec"), "template"), "metadata"), "labels"), "taskforge.io/role") == "migration")
            .ToArray();
        var results = new List<(string Name, string Service, JsonObject Job, string? Fingerprint)>();
        if (release.MigrationFingerprints is not null)
        {
            var available = templates.Select(job => Text(Field(Field(job, "metadata"), "labels"), "app"))
                .OfType<string>().ToHashSet(StringComparer.Ordinal);
            if (!MigrationServiceNames.IsSubsetOf(available))
                throw new RolloutConflictException("Не найдены шаблоны всех миграций; обновление остановлено.");
        }

        foreach (var group in templates
            .GroupBy(job => Text(Field(Field(job, "metadata"), "labels"), "app"), StringComparer.Ordinal)
            .Where(group => !string.IsNullOrWhiteSpace(group.Key) && ReleaseImageNames.Contains(group.Key!)))
        {
            var source = group.OrderByDescending(job => Text(Field(job, "metadata"), "creationTimestamp"), StringComparer.Ordinal).First();
            var service = group.Key!;
            string? fingerprint = null;
            if (release.MigrationFingerprints is not null && release.MigrationFingerprints.TryGetValue(service, out fingerprint))
            {
                var workload = await GetObjectAsync($"apis/apps/v1/namespaces/{Uri.EscapeDataString(_namespaces[0])}/daemonsets/{Uri.EscapeDataString(service)}", ct);
                if (Text(Field(Field(workload, "metadata"), "labels"), "taskforge.io/cluster") != _clusterName)
                    throw new RolloutConflictException($"Не найден управляемый сервис {service} для миграции.");
                var recorded = Text(Field(Field(workload, "metadata"), "annotations"), MigrationFingerprintAnnotation);
                if (recorded == fingerprint) continue;
                var completed = group.Any(job => HasSuccessfulMigrationEvidence(job, service, release.Images[service], fingerprint));
                if (completed)
                {
                    await SaveMigrationCheckpointAsync(service, fingerprint, ct);
                    continue;
                }
            }
            var sourceNode = JsonNode.Parse(source.GetRawText()) as JsonObject ?? throw new InvalidOperationException("Migration Job template is invalid.");
            var spec = sourceNode["spec"] as JsonObject ?? throw new InvalidOperationException("Migration Job spec is missing.");
            var pod = spec["template"]?["spec"] as JsonObject ?? throw new InvalidOperationException("Migration Pod spec is missing.");
            var imageChanged = ReplacePodImages(pod, release.Images);
            if (fingerprint is null && !imageChanged) continue;
            var name = $"migrate-{service}-{updateId[..8]}";
            spec.Remove("selector");
            spec.Remove("manualSelector");
            spec["ttlSecondsAfterFinished"] = 86400;
            var labels = new Dictionary<string, string>
            {
                ["app"] = service,
                ["taskforge.io/cluster"] = _clusterName,
                ["taskforge.io/release"] = release.Commit,
                ["taskforge.io/role"] = "migration"
            };
            sourceNode["metadata"] = JsonSerializer.SerializeToNode(new Dictionary<string, object?>
            {
                ["name"] = name,
                ["namespace"] = _namespaces[0],
                ["labels"] = labels,
                ["annotations"] = fingerprint is null ? null : new Dictionary<string, string> { [MigrationFingerprintAnnotation] = fingerprint }
            });
            sourceNode.Remove("status");
            var templateMetadata = (JsonObject)spec["template"]!["metadata"]!;
            templateMetadata["labels"] = JsonSerializer.SerializeToNode(new Dictionary<string, string>
            {
                ["app"] = service,
                ["taskforge.io/cluster"] = _clusterName,
                ["taskforge.io/role"] = "migration",
                ["taskforge.io/release"] = release.Commit
            });
            results.Add((name, service, sourceNode, fingerprint));
        }
        return results;
    }

    internal static bool HasSuccessfulMigrationEvidence(JsonElement job, string service, string targetImage, string fingerprint)
    {
        var status = Field(job, "status");
        if (!Condition(status, "Complete") || Condition(status, "Failed") || Condition(status, "FailureTarget")) return false;
        var recorded = Text(Field(Field(job, "metadata"), "annotations"), MigrationFingerprintAnnotation);
        if (recorded == fingerprint) return true;
        var pod = Field(Field(Field(job, "spec"), "template"), "spec");
        return Items(pod, "containers").Any(container => Text(container, "name") == service && Text(container, "image") == targetImage);
    }

    private async Task SaveMigrationCheckpointAsync(string service, string fingerprint, CancellationToken ct)
    {
        if (!MigrationServiceNames.Contains(service) || !Regex.IsMatch(fingerprint, @"\A[a-f0-9]{64}\z", RegexOptions.CultureInvariant))
            throw new InvalidOperationException("Invalid migration checkpoint.");
        var path = $"apis/apps/v1/namespaces/{Uri.EscapeDataString(_namespaces[0])}/daemonsets/{Uri.EscapeDataString(service)}";
        var workload = await GetObjectAsync(path, ct);
        var metadata = Field(workload, "metadata");
        if (Text(Field(metadata, "labels"), "taskforge.io/cluster") != _clusterName)
            throw new RolloutConflictException($"Сервис {service} не принадлежит кластеру.");
        var version = Text(metadata, "resourceVersion") ?? throw new InvalidOperationException("Missing workload resource version.");
        using var content = JsonContent.Create(new { metadata = new { resourceVersion = version,
            annotations = new Dictionary<string, string> { [MigrationFingerprintAnnotation] = fingerprint } } },
            mediaType: new MediaTypeHeaderValue("application/merge-patch+json"));
        using var client = clients.CreateClient(ClientName);
        using var request = await RequestAsync(path, ct, HttpMethod.Patch, content);
        using var response = await client.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Could not save migration checkpoint for {service}: HTTP {(int)response.StatusCode}.");
    }

    private async Task WaitForMigrationJobAsync(string name, string service, CancellationToken ct)
    {
        var path = $"apis/batch/v1/namespaces/{Uri.EscapeDataString(_namespaces[0])}/jobs/{Uri.EscapeDataString(name)}";
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(20);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var job = await GetObjectAsync(path, ct);
            var status = Field(job, "status");
            var failed = Items(status, "conditions").FirstOrDefault(condition =>
                Text(condition, "type") is "Failed" or "FailureTarget" && Text(condition, "status") == "True");
            if (failed.ValueKind == JsonValueKind.Object)
                throw new InvalidOperationException($"Миграция {service} завершилась с ошибкой.");
            if (Condition(status, "Complete")) return;
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }
        throw new TimeoutException($"Миграция {service} не завершилась за 20 минут.");
    }

    private async Task PatchWorkloadImagesAsync(string path, JsonElement item, ClusterImageRelease release, CancellationToken ct)
    {
        var template = Field(Field(item, "spec"), "template");
        var podSpec = Field(template, "spec");
        var patchSpec = new JsonObject();
        foreach (var collectionName in new[] { "containers", "initContainers" })
        {
            var updates = GetImagePatch(Field(podSpec, collectionName), release.Images);
            if (updates.Count > 0) patchSpec[collectionName] = updates;
        }
        var migrateNodeAgent = path.EndsWith("/daemonsets/node-exporter", StringComparison.Ordinal) &&
            NodeAgentNeedsUpdate(template, release.Images);
        var migrateObservability = path.EndsWith("/daemonsets/observability-api", StringComparison.Ordinal) &&
            ObservabilityNeedsNodeAgentToken(podSpec);
        if (migrateObservability)
        {
            patchSpec["volumes"] = new JsonArray(new JsonObject
            {
                ["name"] = "host-node-metrics-token",
                ["secret"] = new JsonObject { ["secretName"] = "taskforge-host-node-metrics", ["optional"] = true,
                    ["items"] = new JsonArray(new JsonObject { ["key"] = "token", ["path"] = "token" }) }
            });
            var containers = patchSpec["containers"] as JsonArray;
            if (containers is null) { containers = new JsonArray(); patchSpec["containers"] = containers; }
            var observability = containers.OfType<JsonObject>().FirstOrDefault(c => c["name"]?.GetValue<string>() == "observability-api");
            if (observability is null) { observability = new JsonObject { ["name"] = "observability-api" }; containers.Add(observability); }
            observability["volumeMounts"] = new JsonArray(new JsonObject { ["name"] = "host-node-metrics-token",
                ["mountPath"] = "/var/run/secrets/taskforge-host-node", ["readOnly"] = true });
        }
        if (migrateNodeAgent)
        {
            patchSpec = JsonNode.Parse(NodeAgentTemplate.Value) as JsonObject
                ?? throw new InvalidOperationException("Node agent release template is invalid.");
            foreach (var collectionName in new[] { "containers", "initContainers" })
            {
                if (patchSpec[collectionName] is not JsonArray containers) throw new InvalidOperationException("Node agent container template is missing.");
                foreach (var container in containers.OfType<JsonObject>()) container["image"] = release.Images["node-agent"];
            }
        }
        if (patchSpec.Count == 0) return;
        var patch = new JsonObject
        {
            ["spec"] = new JsonObject
            {
                ["template"] = new JsonObject
                {
                    ["metadata"] = new JsonObject
                    {
                        ["annotations"] = new JsonObject { ["taskforge.io/release-commit"] = release.Commit }
                    },
                    ["spec"] = patchSpec
                }
            }
        };
        if (migrateNodeAgent)
            patch["spec"]!["template"]!["metadata"]!["annotations"]![NodeAgentTemplateAnnotation] = NodeAgentTemplateRevision;
        using var content = JsonContent.Create(patch, mediaType: new MediaTypeHeaderValue("application/strategic-merge-patch+json"));
        using var client = clients.CreateClient(ClientName);
        using var request = await RequestAsync(path, ct, HttpMethod.Patch, content);
        using var response = await TaskForgeLatency.MeasureAsync("http.send", "send", () => client.SendAsync(request, ct));
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Kubernetes rejected image update with HTTP {(int)response.StatusCode}.", null, response.StatusCode);
    }

    private async Task CheckNodeAgentPrerequisitesAsync(bool requireEtcdEgress, CancellationToken ct)
    {
        var ns = Uri.EscapeDataString(_namespaces[0]);
        try
        {
            var account = await GetObjectAsync($"api/v1/namespaces/{ns}/serviceaccounts/taskforge-node-agent", ct);
            var role = await GetObjectAsync($"apis/rbac.authorization.k8s.io/v1/namespaces/{ns}/roles/taskforge-node-agent-etcd", ct);
            var binding = await GetObjectAsync($"apis/rbac.authorization.k8s.io/v1/namespaces/{ns}/rolebindings/taskforge-node-agent-etcd", ct);
            var nodesRole = await GetObjectAsync("apis/rbac.authorization.k8s.io/v1/clusterroles/taskforge-node-agent-nodes", ct);
            var nodesBinding = await GetObjectAsync("apis/rbac.authorization.k8s.io/v1/clusterrolebindings/taskforge-node-agent-nodes", ct);
            var lease = await GetObjectAsync($"apis/coordination.k8s.io/v1/namespaces/{ns}/leases/taskforge-etcd-operation", ct);
            var secret = await GetObjectAsync($"api/v1/namespaces/{ns}/secrets/taskforge-host-node-metrics", ct);
            var policy = await GetObjectAsync($"apis/networking.k8s.io/v1/namespaces/{ns}/networkpolicies/node-exporter-isolation", ct);
            foreach (var item in new[] { account, role, binding, nodesRole, nodesBinding, lease, policy })
                if (Text(Field(Field(item, "metadata"), "labels"), "taskforge.io/cluster") != _clusterName)
                    throw new InvalidOperationException("node-agent prerequisite ownership differs");
            if (Text(Field(Field(secret, "metadata"), "annotations"), "taskforge.io/cluster-id") != _clusterId)
                throw new InvalidOperationException("node-agent secret ownership differs");
            var encoded = Text(Field(secret, "data"), "token") ?? "";
            var token = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
            if (!Regex.IsMatch(token, @"\A[a-f0-9]{64}\z", RegexOptions.CultureInvariant))
                throw new InvalidOperationException("node-agent credential is invalid");
            if (Text(Field(binding, "roleRef"), "name") != "taskforge-node-agent-etcd" ||
                !Items(binding, "subjects").Any(subject => Text(subject, "kind") == "ServiceAccount" && Text(subject, "name") == "taskforge-node-agent" && Text(subject, "namespace") == _namespaces[0]))
                throw new InvalidOperationException("node-agent binding differs");
            if (Text(Field(nodesBinding, "roleRef"), "name") != "taskforge-node-agent-nodes" ||
                !Items(nodesBinding, "subjects").Any(subject => Text(subject, "kind") == "ServiceAccount" && Text(subject, "name") == "taskforge-node-agent" && Text(subject, "namespace") == _namespaces[0]))
                throw new InvalidOperationException("node-agent nodes binding differs");
            var rules = Items(role, "rules");
            bool RuleIs(JsonElement rule, string group, string resource, string name) =>
                Items(rule, "apiGroups").Select(x => x.GetString()).ToHashSet(StringComparer.Ordinal).SetEquals([group]) &&
                Items(rule, "resources").Select(x => x.GetString()).ToHashSet(StringComparer.Ordinal).SetEquals([resource]) &&
                Items(rule, "resourceNames").Select(x => x.GetString()).ToHashSet(StringComparer.Ordinal).SetEquals([name]) &&
                Items(rule, "verbs").Select(x => x.GetString()).ToHashSet(StringComparer.Ordinal).SetEquals(["get", "patch"]);
            if (rules.Length != 2 || !rules.Any(r => RuleIs(r, "coordination.k8s.io", "leases", "taskforge-etcd-operation")) ||
                !rules.Any(r => RuleIs(r, "networking.k8s.io", "networkpolicies", "node-exporter-isolation")))
                throw new InvalidOperationException("node-agent role differs");
            var nodeRules = Items(nodesRole, "rules");
            if (nodeRules.Length != 1 || !Items(nodeRules[0], "apiGroups").Select(x => x.GetString()).ToHashSet(StringComparer.Ordinal).SetEquals([""]) ||
                !Items(nodeRules[0], "resources").Select(x => x.GetString()).ToHashSet(StringComparer.Ordinal).SetEquals(["nodes"]) ||
                !Items(nodeRules[0], "verbs").Select(x => x.GetString()).ToHashSet(StringComparer.Ordinal).SetEquals(["get", "list"]))
                throw new InvalidOperationException("node-agent node read role differs");
            var policySpec = Field(policy, "spec");
            if (Text(Field(Field(policySpec, "podSelector"), "matchLabels"), "app") != "node-exporter")
                throw new InvalidOperationException("node-agent policy selector differs");
            var egress = Items(policySpec, "egress");
            bool Allows(string cidr, int port) => egress.Any(rule =>
                Items(rule, "to").Any(to => Text(Field(to, "ipBlock"), "cidr") == cidr) &&
                Items(rule, "ports").Any(p => Int(p, "port") == port && Text(p, "protocol") == "TCP"));
            if (!egress.Any(rule => Items(rule, "ports").Any(p => Int(p, "port") == 443 && Text(p, "protocol") == "TCP")) ||
                !egress.Any(rule => Items(rule, "ports").Any(p => Int(p, "port") == 53 && Text(p, "protocol") == "UDP")))
                throw new InvalidOperationException("node-agent API or DNS egress is missing");
            var nodes = await ListAsync("api/v1/nodes", ct);
            var controlNodes = nodes.Where(n => Field(Field(Field(n, "metadata"), "labels"), "node-role.kubernetes.io/etcd").ValueKind != JsonValueKind.Undefined).ToArray();
            if (controlNodes.Length == 0) throw new InvalidOperationException("no etcd members available");
            foreach (var node in controlNodes)
            {
                var ip = Items(Field(node, "status"), "addresses").FirstOrDefault(a => Text(a, "type") == "InternalIP");
                var address = Text(ip, "address");
                if (!IPAddress.TryParse(address, out var parsed) || parsed.AddressFamily != AddressFamily.InterNetwork ||
                    (requireEtcdEgress && !Allows($"{parsed}/32", 2379)))
                    throw new InvalidOperationException("node-agent policy does not allow every etcd node");
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or InvalidOperationException or FormatException or JsonException)
        {
            logger.LogWarning("Node agent preflight failed: {Type}", ex.GetType().Name);
            throw new RolloutConflictException("Узловой агент ещё не подготовлен: нужны его права, Lease, ключ и сетевая политика. Обновление остановлено до замены Pod.");
        }
    }

    private async Task ReconcileNodeAgentEtcdEgressAsync(CancellationToken ct)
    {
        var ns = Uri.EscapeDataString(_namespaces[0]);
        var path = $"apis/networking.k8s.io/v1/namespaces/{ns}/networkpolicies/node-exporter-isolation";
        var policy = await GetObjectAsync(path, ct);
        var metadata = Field(policy, "metadata");
        var resourceVersion = Text(metadata, "resourceVersion");
        if (string.IsNullOrWhiteSpace(resourceVersion) || Text(Field(metadata, "labels"), "taskforge.io/cluster") != _clusterName ||
            Text(Field(Field(Field(policy, "spec"), "podSelector"), "matchLabels"), "app") != "node-exporter")
            throw new RolloutConflictException("Сетевая политика агента не принадлежит кластеру.");
        var nodes = await ListAsync("api/v1/nodes", ct);
        var addresses = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var node in nodes.Where(n => Field(Field(Field(n, "metadata"), "labels"), "node-role.kubernetes.io/etcd").ValueKind != JsonValueKind.Undefined))
        {
            var raw = Text(Items(Field(node, "status"), "addresses").FirstOrDefault(a => Text(a, "type") == "InternalIP"), "address");
            if (!IPAddress.TryParse(raw, out var address) || address.AddressFamily != AddressFamily.InterNetwork)
                throw new RolloutConflictException("Не удалось определить VPN-адрес участника etcd.");
            var octets = address.GetAddressBytes();
            if (!(octets[0] == 10 || octets[0] == 172 && octets[1] >= 16 && octets[1] <= 31 || octets[0] == 192 && octets[1] == 168))
                throw new RolloutConflictException("Участник etcd имеет непредусмотренный адрес.");
            addresses.Add(address + "/32");
        }
        if (addresses.Count == 0) throw new RolloutConflictException("Не найдены узлы etcd для сетевой политики.");
        var previousAddresses = new HashSet<string>(StringComparer.Ordinal);
        var preserved = new List<JsonNode>();
        foreach (var rule in Items(Field(policy, "spec"), "egress"))
        {
            var ports = Items(rule, "ports");
            if (!ports.Any(p => Int(p, "port") == 2379))
            {
                preserved.Add(JsonNode.Parse(rule.GetRawText()) ?? throw new InvalidOperationException("Invalid network policy rule."));
                continue;
            }
            var destinations = Items(rule, "to");
            if (ports.Length != 1 || Text(ports[0], "protocol") != "TCP" || destinations.Length != 1 ||
                Field(ports[0], "endPort").ValueKind != JsonValueKind.Undefined ||
                Field(Field(destinations[0], "ipBlock"), "except").ValueKind != JsonValueKind.Undefined ||
                Text(Field(destinations[0], "ipBlock"), "cidr") is not { } cidr || !cidr.EndsWith("/32", StringComparison.Ordinal))
                throw new RolloutConflictException("Неожиданное правило etcd в политике агента; обновление остановлено.");
            previousAddresses.Add(cidr);
        }
        if (previousAddresses.SetEquals(addresses)) return;
        var egress = new JsonArray();
        foreach (var address in addresses)
            egress.Add(new JsonObject { ["to"] = new JsonArray(new JsonObject { ["ipBlock"] = new JsonObject { ["cidr"] = address } }),
                ["ports"] = new JsonArray(new JsonObject { ["protocol"] = "TCP", ["port"] = 2379 }) });
        foreach (var rule in preserved) egress.Add(rule);
        var patch = new JsonObject { ["metadata"] = new JsonObject { ["resourceVersion"] = resourceVersion },
            ["spec"] = new JsonObject { ["egress"] = egress } };
        using var content = JsonContent.Create(patch, mediaType: new MediaTypeHeaderValue("application/merge-patch+json"));
        using var client = clients.CreateClient(ClientName);
        using var request = await RequestAsync(path, ct, HttpMethod.Patch, content);
        using var response = await client.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"Node-agent network policy update returned HTTP {(int)response.StatusCode}.");
    }

    private static JsonArray GetImagePatch(JsonElement containers, IReadOnlyDictionary<string, string> images)
    {
        var result = new JsonArray();
        foreach (var container in ItemsFrom(containers))
        {
            var name = Text(container, "name");
            var image = Text(container, "image");
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(image)) continue;
            var key = ImageKey(image);
            if (key is null) continue;
            if (!images.TryGetValue(key, out var wanted)) throw new InvalidOperationException($"Release image {key} is missing.");
            if (wanted == image) continue;
            result.Add(new JsonObject { ["name"] = name, ["image"] = wanted });
        }
        return result;
    }

    private static bool PodImagesNeedUpdate(JsonElement podSpec, IReadOnlyDictionary<string, string> images) =>
        GetImagePatch(Field(podSpec, "containers"), images).Count > 0 ||
        GetImagePatch(Field(podSpec, "initContainers"), images).Count > 0;

    private static bool NodeAgentNeedsUpdate(JsonElement template, IReadOnlyDictionary<string, string> images)
    {
        var podSpec = Field(template, "spec");
        var allContainers = ItemsFrom(Field(podSpec, "containers")).ToArray();
        var matches = ItemsFrom(Field(podSpec, "containers")).Where(c => Text(c, "name") == "node-exporter").ToArray();
        if (allContainers.Length != 1 || matches.Length != 1 || !images.TryGetValue("node-agent", out var wanted))
            throw new InvalidOperationException("Не удалось определить контейнер узлового агента.");
        if (ItemsFrom(Field(podSpec, "initContainers")).Any(c => Text(c, "name") != "prepare-etcd-credentials"))
            throw new InvalidOperationException("У узлового агента обнаружен неизвестный init-контейнер.");
        var image = Text(matches[0], "image");
        const string previous = "docker.io/prom/node-exporter:v1.13.1@sha256:7296504d4ada44b7d7ab4431e27e9f9900d8488f8d55842f4b12ae2704e16dfe";
        if (image != previous && (image is null || ImageKey(image) != "node-agent"))
            throw new InvalidOperationException("Неизвестный образ node-exporter; автоматическая замена остановлена.");
        var args = ItemsFrom(Field(matches[0], "args")).Select(x => x.GetString()).ToArray();
        var revision = Text(Field(Field(template, "metadata"), "annotations"), NodeAgentTemplateAnnotation);
        return image != wanted || args.Length != 1 || args[0] != "host-metrics" || revision != NodeAgentTemplateRevision;
    }

    internal static bool ObservabilityNeedsNodeAgentToken(JsonElement podSpec)
    {
        var containers = ItemsFrom(Field(podSpec, "containers"))
            .Where(item => Text(item, "name") == "observability-api").ToArray();
        if (containers.Length != 1) throw new InvalidOperationException("Не удалось определить контейнер observability-api.");
        var volumes = ItemsFrom(Field(podSpec, "volumes"))
            .Where(item => Text(item, "name") == "host-node-metrics-token").ToArray();
        var mounts = ItemsFrom(Field(containers[0], "volumeMounts"))
            .Where(item => Text(item, "name") == "host-node-metrics-token").ToArray();
        if (volumes.Length > 1 || mounts.Length > 1) throw new InvalidOperationException("Повторяется подключение ключа агента.");
        if (volumes.Length == 1)
        {
            var secret = Field(volumes[0], "secret");
            if (Text(secret, "secretName") != "taskforge-host-node-metrics" ||
                Field(secret, "optional").ValueKind != JsonValueKind.True ||
                !Items(secret, "items").Any(item => Text(item, "key") == "token" && Text(item, "path") == "token"))
                throw new InvalidOperationException("Подключение ключа агента отличается от ожидаемого.");
        }
        if (mounts.Length == 1 && (Text(mounts[0], "mountPath") != "/var/run/secrets/taskforge-host-node" ||
            Field(mounts[0], "readOnly").ValueKind != JsonValueKind.True))
            throw new InvalidOperationException("Путь ключа агента отличается от ожидаемого.");
        return volumes.Length == 0 || mounts.Length == 0;
    }

    private static bool ReplacePodImages(JsonObject podSpec, IReadOnlyDictionary<string, string> images)
    {
        var changed = false;
        foreach (var collectionName in new[] { "containers", "initContainers" })
        {
            if (podSpec[collectionName] is not JsonArray containers) continue;
            foreach (var node in containers)
            {
                if (node is not JsonObject container || container["image"] is not JsonValue imageNode || !imageNode.TryGetValue<string>(out var image)) continue;
                var key = ImageKey(image);
                if (key is null) continue;
                if (!images.TryGetValue(key, out var wanted)) throw new InvalidOperationException($"Release image {key} is missing.");
                if (image == wanted) continue;
                container["image"] = wanted;
                changed = true;
            }
        }
        return changed;
    }

    private static string? ImageKey(string image)
    {
        const string prefix = "ghcr.io/pivasya/taskforge-k3s-lab/";
        if (!image.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var remaining = image[prefix.Length..];
        var end = remaining.IndexOfAny([':', '@']);
        if (end <= 0) throw new InvalidOperationException("Managed image reference is malformed.");
        var name = remaining[..end];
        if (!ReleaseImageNames.Contains(name)) throw new InvalidOperationException($"Unknown managed image {name}.");
        return name;
    }

    private static IEnumerable<JsonElement> ItemsFrom(JsonElement value) =>
        value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToArray() : [];

    private async Task SaveReleaseUpdateStateAsync(string jobName, ClusterUpdateState state, CancellationToken ct)
    {
        var patch = JsonSerializer.SerializeToNode(new
        {
            metadata = new { annotations = new Dictionary<string, string> { [ReleaseUpdateStateAnnotation] = JsonSerializer.Serialize(state, JsonOptions) } }
        });
        using var content = JsonContent.Create(patch, mediaType: new MediaTypeHeaderValue("application/merge-patch+json"));
        using var client = clients.CreateClient(ClientName);
        var path = $"apis/batch/v1/namespaces/{Uri.EscapeDataString(_namespaces[0])}/jobs/{Uri.EscapeDataString(jobName)}";
        using var request = await RequestAsync(path, ct, HttpMethod.Patch, content);
        using var response = await TaskForgeLatency.MeasureAsync("http.send", "send", () => client.SendAsync(request, ct));
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Could not save cluster update progress (HTTP {(int)response.StatusCode}).", null, response.StatusCode);
    }

    private async Task<RolloutView?> ReadReleaseUpdateJobAsync(string jobName, CancellationToken ct)
    {
        try { return ReadReleaseUpdateState(await GetObjectAsync(
            $"apis/batch/v1/namespaces/{Uri.EscapeDataString(_namespaces[0])}/jobs/{Uri.EscapeDataString(jobName)}", ct)); }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private RolloutView? ReadReleaseUpdateState(JsonElement job)
    {
        var metadata = Field(job, "metadata");
        if (Text(Field(metadata, "labels"), "taskforge.io/cluster") != _clusterName || Text(Field(metadata, "labels"), ReleaseUpdateLabel) != "true") return null;
        var raw = Text(Field(metadata, "annotations"), ReleaseUpdateStateAnnotation);
        if (string.IsNullOrWhiteSpace(raw)) return null;
        ClusterUpdateState? state;
        try { state = JsonSerializer.Deserialize<ClusterUpdateState>(raw, JsonOptions); }
        catch (JsonException) { return null; }
        if (state is null || !Regex.IsMatch(state.UpdateId, @"\A[a-f0-9]{32}\z", RegexOptions.CultureInvariant)) return null;
        var status = Field(job, "status");
        if (state.Phase == "running" && Condition(status, "Complete")) state = state with { Phase = "succeeded", CurrentWorkload = null };
        if (state.Phase == "running" && (Int(status, "failed") > 0 || Condition(status, "Failed")))
            state = state with { Phase = "failed", FailedWorkload = "Updater Job", CurrentWorkload = null, Error = "Updater Job не смог запуститься или завершился с ошибкой." };
        return ToView(state);
    }

    private RolloutView ToView(ClusterUpdateState state) => new(state.UpdateId, _namespaces[0], state.Phase,
        state.Completed, state.WorkloadCount, state.CurrentWorkload, state.FailedWorkload,
        state.Error, state.StartedAt, state.UpdatedAt, state.ReleaseCommit);

    internal async Task<Snapshot> ReadSnapshotAsync(CancellationToken ct)
    {
        var nodeTask = ListAsync("api/v1/nodes", ct);
        var podsTask = ListAsync("api/v1/pods", ct);
        var deploymentTask = ReadNamespacesAsync("apis/apps/v1", "deployments", ct);
        var statefulTask = ReadNamespacesAsync("apis/apps/v1", "statefulsets", ct);
        var daemonTask = ReadNamespacesAsync("apis/apps/v1", "daemonsets", ct);
        var eventTask = ReadNamespacesAsync("api/v1", "events", ct);
        var claimTask = ReadNamespacesAsync("api/v1", "persistentvolumeclaims", ct);
        var clusterTask = _databaseEngine == "pgedge"
            ? ListAsync($"apis/postgresql.cnpg.io/v1/namespaces/{_namespaces[1]}/clusters", ct)
            : Task.FromResult<JsonElement[]>([]);
        await Task.WhenAll(nodeTask, podsTask, deploymentTask, statefulTask, daemonTask, eventTask, claimTask, clusterTask);
        var rawNodes = await nodeTask;
        var parsedNodes = rawNodes.Select(ParseNode).ToArray();
        var hostNodeAddresses = ReadHostNodeAddresses(rawNodes);
        var hostMetricsToken = await ReadHostNodeMetricsTokenAsync(_hostNodeMetricsTokenFile, _hostNodeMetricsToken, ct);
        var podItems = await podsTask;
        var exporterPods = ReadNodeExporterPods(podItems, _namespaces[0]);
        var measuredNodes = await Task.WhenAll(parsedNodes.Select(node => ReadNodeMetricsAsync(node, exporterPods.GetValueOrDefault(node.Id), hostNodeAddresses.GetValueOrDefault(node.Id), hostMetricsToken, ct)));
        var nodesWithHistory = RecordMetricHistory(measuredNodes);
        var pods = podItems.Select(ParsePod).OrderBy(p => p.Namespace).ThenBy(p => p.Name).ToArray();
        return new Snapshot("kubernetes", DateTimeOffset.UtcNow,
            nodesWithHistory.OrderBy(n => n.Id).ToArray(), pods,
            (await deploymentTask).Select(x => ParseWorkload(x, "Deployment"))
                .Concat((await statefulTask).Select(x => ParseWorkload(x, "StatefulSet")))
                .Concat((await daemonTask).Select(x => ParseWorkload(x, "DaemonSet")))
                .OrderBy(x => x.Namespace).ThenBy(x => x.Name).ToArray(),
            (await eventTask).Select(ParseEvent).OrderByDescending(x => x.At, StringComparer.Ordinal).Take(100).ToArray(),
            _namespaces[0], _namespaces[1], _databaseEngine,
            (await clusterTask).Select(ParseDatabaseCluster).OrderBy(x => x.Name).ToArray(),
            (await claimTask).Select(x => ParseVolumeClaim(x, podItems)).OrderBy(x => x.Namespace).ThenBy(x => x.Name).ToArray(),
            "Готовность SeaweedFS Pod/PVC не доказывает побайтовую синхронизацию объектов. Проверяйте репликацию и audit отдельно.");
    }

    private Node[] RecordMetricHistory(Node[] nodes)
    {
        var now = DateTimeOffset.UtcNow;
        lock (_metricHistoryGate)
        {
            var result = new Node[nodes.Length];
            for (var index = 0; index < nodes.Length; index++)
            {
                var node = nodes[index];
                if (!_metricHistory.TryGetValue(node.Id, out var history))
                    _metricHistory[node.Id] = history = [];

                var at = node.MetricsAt ?? node.HostMetricsAt;
                if (at is { } measuredAt &&
                    (node.CpuPercent.HasValue || node.CpuStealPercent.HasValue || node.MemoryUsedBytes.HasValue) &&
                    (history.Count == 0 || measuredAt - history[^1].At >= TimeSpan.FromSeconds(5)))
                    history.Add(new NodeMetricSample(measuredAt, node.CpuPercent, node.CpuStealPercent, node.MemoryUsedBytes, node.MemoryTotalBytes));

                var cutoff = now - MetricHistoryRetention;
                history.RemoveAll(sample => sample.At < cutoff);
                if (history.Count > MetricHistoryMaxSamplesPerNode)
                    history.RemoveRange(0, history.Count - MetricHistoryMaxSamplesPerNode);
                result[index] = node with { History = history.ToArray() };
            }
            return result;
        }
    }

    // This restarts already-rendered application workloads in sequence and
    // persists progress on one managed workload's metadata. It never changes
    // image references or touches the K3s control plane/database namespace.
    internal async Task<RolloutView> StartApplicationRolloutAsync(CancellationToken ct)
    {
        if (!Regex.IsMatch(_clusterName, @"\A[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\z", RegexOptions.CultureInvariant))
            throw new InvalidOperationException("Kubernetes cluster name is not configured.");

        var groups = new[]
        {
            (Resource: "deployments", Kind: "Deployment"),
            (Resource: "daemonsets", Kind: "DaemonSet"),
            (Resource: "statefulsets", Kind: "StatefulSet")
        };
        var listed = new List<(string Resource, string Kind, JsonElement Item)>();
        foreach (var group in groups)
        {
            var path = $"apis/apps/v1/namespaces/{Uri.EscapeDataString(_namespaces[0])}/{group.Resource}";
            var items = await ListAsync(path, ct);
            foreach (var item in items)
                listed.Add((group.Resource, group.Kind, item));
        }

        var targets = new List<RolloutTarget>();
        foreach (var item in listed)
        {
            var metadata = Field(item.Item, "metadata");
            var labels = Field(metadata, "labels");
            if (Text(labels, "taskforge.io/cluster") != _clusterName) continue;
            var name = Text(metadata, "name");
            // This DaemonSet serves the request and owns the rollout coordinator.
            // Restarting it is unnecessary for current-image restarts and would
            // make the requesting connection depend on Kubernetes termination.
            if (string.IsNullOrWhiteSpace(name) || name == "observability-api") continue;
            _ = IsWorkloadReady(item.Item, item.Kind, out var desired);
            if (desired == 0) continue;
            targets.Add(new RolloutTarget(item.Resource, item.Kind, name));
        }
        targets = targets.OrderBy(x => x.Kind, StringComparer.Ordinal).ThenBy(x => x.Name, StringComparer.Ordinal).ToList();
        if (targets.Count == 0) throw new InvalidOperationException("No ready managed workloads were found for rollout.");

        var anchor = targets[0];
        var anchorPath = WorkloadPath(anchor);
        var anchorObject = await GetObjectAsync(anchorPath, ct);
        var oldState = ReadRolloutState(anchorObject);
        if (oldState is { Phase: "running" } && DateTimeOffset.UtcNow - oldState.UpdatedAt < RolloutHeartbeatExpiry)
            return ToView(oldState);

        RolloutState state;
        if (oldState is { Phase: "running" })
        {
            if (!oldState.Targets.SequenceEqual(targets))
                throw new RolloutConflictException("The workload inventory changed during an interrupted cluster update. Refresh the cluster and start a new update after it is healthy.");
            state = oldState with { UpdatedAt = DateTimeOffset.UtcNow };
        }
        else
        {
            foreach (var target in targets)
            {
                var item = await GetObjectAsync(WorkloadPath(target), ct);
                if (!IsWorkloadReady(item, target.Kind, out var desired) || desired == 0)
                    throw new RolloutConflictException($"{target.Kind}/{target.Name} is not healthy yet; no workloads were restarted.");
            }
            var now = DateTimeOffset.UtcNow;
            state = new RolloutState(Guid.NewGuid().ToString("N"), "running", 0, targets.Count,
                null, null, null, now, now, targets.ToArray());
        }

        if (!await WriteRolloutStateAsync(anchorPath, anchorObject, state, ct))
        {
            var latest = await GetObjectAsync(anchorPath, ct);
            var latestState = ReadRolloutState(latest);
            if (latestState is { Phase: "running" }) return ToView(latestState);
            throw new RolloutConflictException("Another cluster update changed the rollout state. Try again in a moment.");
        }

        StartBackgroundRollout(anchor, state);
        return ToView(state);
    }

    internal async Task<RolloutView?> ReadApplicationRolloutAsync(string updateId, CancellationToken ct)
    {
        if (!Regex.IsMatch(updateId, @"\A[a-f0-9]{32}\z", RegexOptions.CultureInvariant)) return null;
        var all = await ReadRolloutAnchorAsync(ct);
        return all is not null && all.UpdateId == updateId ? ToView(all) : null;
    }

    internal async Task<RolloutView?> ReadActiveApplicationRolloutAsync(CancellationToken ct)
    {
        var state = await ReadRolloutAnchorAsync(ct);
        return state is { Phase: "running" } && DateTimeOffset.UtcNow - state.UpdatedAt < RolloutHeartbeatExpiry
            ? ToView(state)
            : null;
    }

    private async Task<RolloutState?> ReadRolloutAnchorAsync(CancellationToken ct)
    {
        var listed = new List<(string Resource, string Kind, JsonElement Item)>();
        foreach (var group in new[] { ("deployments", "Deployment"), ("daemonsets", "DaemonSet"), ("statefulsets", "StatefulSet") })
        {
            var items = await ListAsync($"apis/apps/v1/namespaces/{Uri.EscapeDataString(_namespaces[0])}/{group.Item1}", ct);
            listed.AddRange(items.Select(item => (group.Item1, group.Item2, item)));
        }
        var anchor = listed
            .Where(x => Text(Field(Field(x.Item, "metadata"), "labels"), "taskforge.io/cluster") == _clusterName)
            .Where(x => Text(Field(x.Item, "metadata"), "name") is not null and not "observability-api")
            .Where(x => { _ = IsWorkloadReady(x.Item, x.Kind, out var desired); return desired > 0; })
            .Select(x => new RolloutTarget(x.Resource, x.Kind, Text(Field(x.Item, "metadata"), "name") ?? ""))
            .OrderBy(x => x.Kind, StringComparer.Ordinal).ThenBy(x => x.Name, StringComparer.Ordinal).FirstOrDefault();
        return anchor is null ? null : ReadRolloutState(await GetObjectAsync(WorkloadPath(anchor), ct));
    }

    private void StartBackgroundRollout(RolloutTarget anchor, RolloutState state)
    {
        if (!LocalRollouts.TryAdd(state.UpdateId, 0)) return;
        _ = Task.Run(async () =>
        {
            try { await ExecuteRolloutAsync(anchor, state); }
            catch (Exception ex)
            {
                logger.LogError(ex, "Kubernetes rollout worker crashed updateId={UpdateId}", state.UpdateId);
                try
                {
                    var item = await GetObjectAsync(WorkloadPath(anchor), CancellationToken.None);
                    var latest = ReadRolloutState(item);
                    if (latest?.UpdateId == state.UpdateId)
                        state = latest;
                    await SaveRolloutStateAsync(anchor, state with { Phase = "failed", Error = "Операция прервалась; проверьте состояние workload перед повтором.", UpdatedAt = DateTimeOffset.UtcNow }, CancellationToken.None);
                }
                catch (Exception saveError) { logger.LogError(saveError, "Could not persist failed Kubernetes rollout updateId={UpdateId}", state.UpdateId); }
            }
            finally { LocalRollouts.TryRemove(state.UpdateId, out _); }
        });
    }

    private async Task ExecuteRolloutAsync(RolloutTarget anchor, RolloutState state)
    {
        logger.LogInformation("[TFK8S] ROLLOUT_STARTED updateId={UpdateId} cluster={Cluster} namespace={Namespace} workloadCount={WorkloadCount}",
            state.UpdateId, _clusterName, _namespaces[0], state.WorkloadCount);
        var current = state;
        for (var index = state.Completed; index < state.Targets.Length; index++)
        {
            var target = state.Targets[index];
            var workloadName = $"{target.Kind}/{target.Name}";
            current = current with { CurrentWorkload = workloadName, UpdatedAt = DateTimeOffset.UtcNow };
            await SaveRolloutStateAsync(anchor, current, CancellationToken.None);
            var path = WorkloadPath(target);
            try
            {
                var item = await GetObjectAsync(path, CancellationToken.None);
                var annotations = Field(Field(Field(item, "spec"), "template"), "metadata");
                var currentId = Text(Field(annotations, "annotations"), "taskforge.io/rollout-requested");
                if (currentId != state.UpdateId)
                    await RequestWorkloadRolloutAsync(path, state.UpdateId, CancellationToken.None);
                await WaitForWorkloadReadyAsync(path, target.Kind, CancellationToken.None);
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or IOException or OperationCanceledException or TimeoutException)
            {
                var failed = current with { Phase = "failed", FailedWorkload = workloadName, Error = "Не удалось дождаться готовности; следующие workload не перезапускались.", UpdatedAt = DateTimeOffset.UtcNow };
                await SaveRolloutStateAsync(anchor, failed, CancellationToken.None);
                logger.LogWarning("[TFK8S] ROLLOUT_FAILED updateId={UpdateId} completed={Completed} failedWorkload={Workload} errorType={Type}",
                    state.UpdateId, current.Completed, workloadName, ex.GetType().Name);
                return;
            }

            current = current with { Completed = index + 1, CurrentWorkload = null, UpdatedAt = DateTimeOffset.UtcNow };
            await SaveRolloutStateAsync(anchor, current, CancellationToken.None);
        }

        var succeeded = current with { Phase = "succeeded", CurrentWorkload = null, Error = null, UpdatedAt = DateTimeOffset.UtcNow };
        await SaveRolloutStateAsync(anchor, succeeded, CancellationToken.None);
        logger.LogInformation("[TFK8S] ROLLOUT_COMPLETED updateId={UpdateId} cluster={Cluster} workloadCount={WorkloadCount}",
            succeeded.UpdateId, _clusterName, succeeded.WorkloadCount);
    }

    private async Task RequestWorkloadRolloutAsync(string path, string updateId, CancellationToken ct)
    {
        var patch = JsonContent.Create(new
        {
            spec = new
            {
                template = new
                {
                    metadata = new
                    {
                        annotations = new Dictionary<string, string> { ["taskforge.io/rollout-requested"] = updateId }
                    }
                }
            }
        }, mediaType: new MediaTypeHeaderValue("application/merge-patch+json"));
        using var client = clients.CreateClient(ClientName);
        using var request = await RequestAsync(path, ct, HttpMethod.Patch, patch);
        using var response = await TaskForgeLatency.MeasureAsync("http.send", "send", () => client.SendAsync(request, ct));
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Kubernetes rejected a rollout request with HTTP {(int)response.StatusCode}.", null, response.StatusCode);
    }

    private async Task WaitForWorkloadReadyAsync(string path, string kind, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + WorkloadRolloutTimeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var item = await GetObjectAsync(path, ct);
            if (IsWorkloadReady(item, kind, out _)) return;
            await Task.Delay(WorkloadPollInterval, ct);
        }
        throw new TimeoutException($"{kind} did not become ready before the rollout deadline.");
    }

    internal static bool IsWorkloadReady(JsonElement item, string kind, out int desired)
    {
        var spec = Field(item, "spec");
        var status = Field(item, "status");
        var metadata = Field(item, "metadata");
        var generation = Int(metadata, "generation", 0);
        var observed = Int(status, "observedGeneration", 0);
        if (kind == "DaemonSet")
        {
            desired = Int(status, "desiredNumberScheduled", 0);
            return observed >= generation && Int(status, "updatedNumberScheduled", 0) >= desired &&
                Int(status, "numberReady", 0) >= desired &&
                Int(status, "numberAvailable", 0) >= desired;
        }
        desired = Int(spec, "replicas", 1);
        if (kind == "StatefulSet")
            return observed >= generation && Int(status, "readyReplicas", 0) >= desired &&
                Int(status, "updatedReplicas", 0) >= desired;
        return observed >= generation && Int(status, "readyReplicas", 0) >= desired &&
            Int(status, "availableReplicas", 0) >= desired && Int(status, "updatedReplicas", 0) >= desired;
    }

    private async Task<JsonElement> GetObjectAsync(string path, CancellationToken ct)
    {
        using var client = clients.CreateClient(ClientName);
        using var request = await RequestAsync(path, ct);
        using var response = await TaskForgeLatency.MeasureAsync("http.send", "send", () => client.SendAsync(request, ct));
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Kubernetes object request returned HTTP {(int)response.StatusCode}.", null, response.StatusCode);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        return document.RootElement.Clone();
    }

    private async Task SaveRolloutStateAsync(RolloutTarget anchor, RolloutState state, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var item = await GetObjectAsync(WorkloadPath(anchor), ct);
            var latest = ReadRolloutState(item);
            if (latest is not null && latest.UpdateId != state.UpdateId)
                throw new InvalidOperationException("The cluster rollout lock was replaced by another operation.");
            if (await WriteRolloutStateAsync(WorkloadPath(anchor), item, state, ct)) return;
        }
        throw new InvalidOperationException("Could not save rollout progress after concurrent Kubernetes metadata changes.");
    }

    private async Task<bool> WriteRolloutStateAsync(string path, JsonElement item, RolloutState state, CancellationToken ct)
    {
        var metadata = Field(item, "metadata");
        var resourceVersion = Text(metadata, "resourceVersion");
        if (string.IsNullOrWhiteSpace(resourceVersion)) throw new InvalidOperationException("Rollout anchor has no resourceVersion.");
        var annotationsElement = Field(metadata, "annotations");
        var annotations = new Dictionary<string, string>(StringComparer.Ordinal);
        if (annotationsElement.ValueKind == JsonValueKind.Object)
            foreach (var property in annotationsElement.EnumerateObject())
                if (property.Value.ValueKind == JsonValueKind.String)
                    annotations[property.Name] = property.Value.GetString() ?? string.Empty;
        annotations[RolloutStateAnnotation] = JsonSerializer.Serialize(state, CompactJsonOptions);
        var patch = JsonContent.Create(new object[]
        {
            new { op = "test", path = "/metadata/resourceVersion", value = resourceVersion },
            new { op = "add", path = "/metadata/annotations", value = annotations }
        }, mediaType: new MediaTypeHeaderValue("application/json-patch+json"));
        using var client = clients.CreateClient(ClientName);
        using var request = await RequestAsync(path, ct, HttpMethod.Patch, patch);
        using var response = await TaskForgeLatency.MeasureAsync("http.send", "send", () => client.SendAsync(request, ct));
        if (response.IsSuccessStatusCode) return true;
        if (response.StatusCode is System.Net.HttpStatusCode.Conflict or System.Net.HttpStatusCode.UnprocessableEntity) return false;
        throw new HttpRequestException($"Kubernetes rollout-state update returned HTTP {(int)response.StatusCode}.", null, response.StatusCode);
    }

    private static RolloutState? ReadRolloutState(JsonElement item)
    {
        var value = Text(Field(Field(item, "metadata"), "annotations"), RolloutStateAnnotation);
        if (string.IsNullOrWhiteSpace(value)) return null;
        try
        {
            var state = JsonSerializer.Deserialize<RolloutState>(value, JsonOptions);
            return IsValidRolloutState(state) ? state : null;
        }
        catch (JsonException) { return null; }
    }

    private static bool IsValidRolloutState(RolloutState? state) =>
        state is not null && state.UpdateId is not null && Regex.IsMatch(state.UpdateId, @"\A[a-f0-9]{32}\z", RegexOptions.CultureInvariant) &&
        (state.Phase is "running" or "succeeded" or "failed") && state.Targets is { Length: > 0 } &&
        state.WorkloadCount == state.Targets.Length && state.Completed >= 0 && state.Completed <= state.WorkloadCount &&
        state.Targets.All(target => target is not null &&
            ((target.Resource, target.Kind) is ("deployments", "Deployment") or ("daemonsets", "DaemonSet") or ("statefulsets", "StatefulSet")) &&
            target.Name is not null && Regex.IsMatch(target.Name, @"\A[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\z", RegexOptions.CultureInvariant));

    private RolloutView ToView(RolloutState state) => new(state.UpdateId, _namespaces[0], state.Phase,
        state.Completed, state.WorkloadCount, state.CurrentWorkload, state.FailedWorkload,
        state.Error, state.StartedAt, state.UpdatedAt);

    private string WorkloadPath(RolloutTarget target) =>
        $"apis/apps/v1/namespaces/{Uri.EscapeDataString(_namespaces[0])}/{target.Resource}/{Uri.EscapeDataString(target.Name)}";

    private async Task<JsonElement[]> ReadNamespacesAsync(string prefix, string resource, CancellationToken ct)
    {
        var pages = await Task.WhenAll(_namespaces.Select(ns => ListAsync($"{prefix}/namespaces/{ns}/{resource}", ct)));
        return pages.SelectMany(x => x).ToArray();
    }

    private async Task<JsonElement[]> ListAsync(string path, CancellationToken ct, string? fieldSelector = null)
    {
        var items = new List<JsonElement>();
        var seenContinuations = new HashSet<string>(StringComparer.Ordinal);
        string? next = null;
        do
        {
            using var client = clients.CreateClient(ClientName);
            using var request = await RequestAsync(path + "?limit=500" + (fieldSelector == null ? "" : "&fieldSelector=" + Uri.EscapeDataString(fieldSelector)) + (next == null ? "" : "&continue=" + Uri.EscapeDataString(next)), ct);
            using var response = await TaskForgeLatency.MeasureAsync("http.send", "send", () => client.SendAsync(request, ct));
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"Kubernetes inventory request returned HTTP {(int)response.StatusCode}.", null, response.StatusCode);
            }
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            items.AddRange(Items(document.RootElement, "items").Select(x => x.Clone()));
            next = Text(Field(document.RootElement, "metadata"), "continue");
            if (!string.IsNullOrEmpty(next) && !seenContinuations.Add(next))
                throw new InvalidOperationException("Kubernetes inventory repeated a continuation token.");
        } while (!string.IsNullOrEmpty(next));
        return items.ToArray();
    }

    private async Task<HttpRequestMessage> RequestAsync(string path, CancellationToken ct, HttpMethod? method = null, HttpContent? content = null)
    {
        var token = (await readToken(ct)).Trim();
        if (token.Length == 0) throw new InvalidOperationException("Kubernetes service account token is empty.");
        var request = new HttpRequestMessage(method ?? HttpMethod.Get, path) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    internal async Task<IResult> ReadContainerLogsAsync(string ns, string pod, string container, bool previous, int tailLines, CancellationToken ct)
    {
        static bool ValidName(string value) => Regex.IsMatch(value, @"\A[a-z0-9](?:[a-z0-9.-]{0,251}[a-z0-9])?\z", RegexOptions.CultureInvariant);
        if (!ValidName(ns) || !ValidName(pod) || !ValidName(container))
            return Results.NotFound();

        JsonElement podObject;
        try
        {
            podObject = await GetObjectAsync($"api/v1/namespaces/{Uri.EscapeDataString(ns)}/pods/{Uri.EscapeDataString(pod)}", ct);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return Results.NotFound();
        }

        var spec = Field(podObject, "spec");
        var declared = Items(spec, "containers").Concat(Items(spec, "initContainers")).Concat(Items(spec, "ephemeralContainers"));
        if (!declared.Any(item => string.Equals(Text(item, "name"), container, StringComparison.Ordinal)))
            return Results.NotFound();

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        using var client = clients.CreateClient(ClientName);
        var boundedLines = Math.Clamp(tailLines, 1, 500);
        var path = $"api/v1/namespaces/{Uri.EscapeDataString(ns)}/pods/{Uri.EscapeDataString(pod)}/log" +
            $"?container={Uri.EscapeDataString(container)}&timestamps=true&tailLines={boundedLines}&limitBytes=524288&previous={previous.ToString().ToLowerInvariant()}";
        using var request = await RequestAsync(path, deadline.Token);
        using var response = await TaskForgeLatency.MeasureAsync("http.send", "send", () => client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token));
        if (!response.IsSuccessStatusCode)
            return Results.Json(new { code = "KUBERNETES_CONTAINER_LOG_UNAVAILABLE", message = $"Kubernetes вернул HTTP {(int)response.StatusCode} для лога контейнера." }, statusCode: (int)response.StatusCode);
        var text = await response.Content.ReadAsStringAsync(deadline.Token);
        return Results.Text(text, "text/plain; charset=utf-8");
    }

    internal async Task<IResult> DownloadLogsAsync(CancellationToken ct)
    {
        if (!await _archiveGate.WaitAsync(0, ct))
            return Results.Conflict(new { code = "KUBERNETES_LOG_EXPORT_BUSY", message = "Архив логов уже собирается." });
        FileStream? output = null;
        try
        {
            var snapshot = await ReadSnapshotAsync(ct);
            var path = Path.Combine(Path.GetTempPath(), $"taskforge-k3s-{Guid.NewGuid():N}.zip");
            var fileOptions = new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None, BufferSize = 65536,
                Options = FileOptions.Asynchronous | FileOptions.DeleteOnClose
            };
            if (!OperatingSystem.IsWindows()) fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            output = new FileStream(path, fileOptions);
            var manifest = new List<LogResult>();
            int remaining = TotalLogBytes;
            using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            {
                await WriteJsonAsync(zip, "snapshot.json", snapshot, ct);
                foreach (var pod in snapshot.Pods.Where(pod => _namespaces.Contains(pod.Namespace, StringComparer.Ordinal)))
                    foreach (var container in pod.Containers)
                        foreach (var previous in container.Restarts > 0 ? new[] { false, true } : new[] { false })
                        {
                            var name = $"logs/{Safe(pod.Namespace)}/{Safe(pod.Name)}/{Safe(container.Name)}{(previous ? ".previous" : "")}.log";
                            if (remaining <= 0)
                            {
                                manifest.Add(new LogResult(name, "archive-byte-limit", 0, true));
                                continue;
                            }
                            var result = await AddLogAsync(zip, pod, container, previous, name, Math.Min(remaining, PerLogBytes), ct);
                            remaining -= result.Bytes;
                            manifest.Add(result);
                        }
                await WriteJsonAsync(zip, "manifest.json", new
                {
                    snapshot.GeneratedAt, namespaces = _namespaces, perLogByteLimit = PerLogBytes, totalLogByteLimit = TotalLogBytes,
                    note = "Current and available previous container stdout/stderr. Includes init containers. No deleted pods, older rotations, host logs, secrets or exec. Each file is bounded; consult status and mayBeTruncated. Kubernetes may already have rotated logs.",
                    logs = manifest
                }, ct);
            }
            output.Position = 0;
            var resultFile = Results.File(output, "application/zip", $"taskforge-k3s-logs-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.zip");
            output = null; // File result owns and disposes the stream after response.
            return resultFile;
        }
        finally
        {
            if (output != null) await output.DisposeAsync();
            _archiveGate.Release();
        }
    }

    private async Task<LogResult> AddLogAsync(ZipArchive zip, Pod pod, Container container, bool previous, string name, int limit, CancellationToken ct)
    {
        var bytes = 0;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            using var client = clients.CreateClient(ClientName);
            using var request = await RequestAsync($"api/v1/namespaces/{Uri.EscapeDataString(pod.Namespace)}/pods/{Uri.EscapeDataString(pod.Name)}/log?container={Uri.EscapeDataString(container.Name)}&timestamps=true&limitBytes={limit}&previous={previous.ToString().ToLowerInvariant()}", deadline.Token);
            using var response = await TaskForgeLatency.MeasureAsync("http.send", "send", () => client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token));
            if (!response.IsSuccessStatusCode) return new LogResult(name, $"http-{(int)response.StatusCode}", 0, false);
            await using var input = await response.Content.ReadAsStreamAsync(deadline.Token);
            await using var target = zip.CreateEntry(name, CompressionLevel.Fastest).Open();
            var buffer = new byte[65536];
            while (bytes < limit)
            {
                var read = await input.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, limit - bytes)), deadline.Token);
                if (read == 0) break;
                await target.WriteAsync(buffer.AsMemory(0, read), deadline.Token);
                bytes += read;
            }
            return new LogResult(name, "ok", bytes, bytes >= limit);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && (ex is HttpRequestException or IOException or OperationCanceledException))
        {
            logger.LogWarning("Kubernetes log unavailable for {Namespace}/{Pod}/{Container}: {Type}", pod.Namespace, pod.Name, container.Name, ex.GetType().Name);
            return new LogResult(name, "read-failed", bytes, true);
        }
    }

    private static async Task WriteJsonAsync<T>(ZipArchive zip, string name, T value, CancellationToken ct)
    {
        await using var stream = zip.CreateEntry(name, CompressionLevel.Fastest).Open();
        await JsonSerializer.SerializeAsync(stream, value, JsonOptions, ct);
    }
    private static string Safe(string name) => string.Concat(name.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_'));
    private static JsonElement Field(JsonElement x, string name) => x.ValueKind == JsonValueKind.Object && x.TryGetProperty(name, out var value) ? value : default;
    private static string? Text(JsonElement x, string name) => Field(x, name) is { ValueKind: JsonValueKind.String } y ? y.GetString() : null;
    private static int Int(JsonElement x, string name, int fallback = 0) => Field(x, name) is { ValueKind: JsonValueKind.Number } y && y.TryGetInt32(out var n) ? n : fallback;
    private static long? Long(JsonElement x, string name) => Field(x, name) is { ValueKind: JsonValueKind.Number } y && y.TryGetInt64(out var n) ? n : null;
    private static bool Bool(JsonElement x, string name) => Field(x, name).ValueKind == JsonValueKind.True;
    private static JsonElement[] Items(JsonElement x, string name) => Field(x, name) is { ValueKind: JsonValueKind.Array } y ? y.EnumerateArray().ToArray() : [];
    private static bool Condition(JsonElement status, string type) => Items(status, "conditions").Any(x => Text(x, "type") == type && Text(x, "status") == "True");

    internal static Node ParseNode(JsonElement x)
    {
        var meta = Field(x, "metadata"); var status = Field(x, "status"); var info = Field(status, "nodeInfo");
        var capacity = Field(status, "capacity"); var allocatable = Field(status, "allocatable");
        return new Node(Text(meta, "name") ?? "unknown", Condition(status, "Ready"), Text(info, "kubeletVersion"), Text(info, "osImage"), Text(info, "architecture"),
            Text(capacity, "cpu"), Text(capacity, "memory"), Text(allocatable, "cpu"), Text(allocatable, "memory"), Text(meta, "creationTimestamp"),
            // EtcdIsVoter=True is an informational role condition on K3s
            // control-plane nodes, not a node-health warning.
            Items(status, "conditions").Where(c => Text(c, "type") != "Ready" &&
                Text(c, "type") != "EtcdIsVoter" && Text(c, "status") == "True")
                .Select(c => Text(c, "type") ?? "Unknown").ToArray());
    }

    // Only private Kubernetes InternalIP addresses are eligible; never trust a URL or a public node address.
    internal static Dictionary<string, string> ReadHostNodeAddresses(JsonElement[] nodes)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var node in nodes)
        {
            var metadata = Field(node, "metadata");
            var name = Text(metadata, "name");
            if (string.IsNullOrWhiteSpace(name) || Text(Field(metadata, "labels"), "taskforge.io/host-node") != "true") continue;
            foreach (var entry in Items(Field(node, "status"), "addresses"))
            {
                var raw = Text(entry, "address");
                if (Text(entry, "type") != "InternalIP" || !IPAddress.TryParse(raw, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork) continue;
                var bytes = ip.GetAddressBytes();
                if (!(bytes[0] == 10 || bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31 || bytes[0] == 192 && bytes[1] == 168)) continue;
                result[name] = ip.ToString();
                break;
            }
        }
        return result;
    }

    private static Dictionary<string, string> ReadNodeExporterPods(JsonElement[] items, string namespaceName)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            var metadata = Field(item, "metadata");
            var labels = Field(metadata, "labels");
            var status = Field(item, "status");
            var spec = Field(item, "spec");
            var node = Text(spec, "nodeName");
            var ip = Text(status, "podIP");
            if (Text(metadata, "namespace") != namespaceName || Text(labels, "app") != "node-exporter" ||
                Text(status, "phase") != "Running" || string.IsNullOrWhiteSpace(node) ||
                string.IsNullOrWhiteSpace(ip) || !IPAddress.TryParse(ip, out _) ||
                !Items(status, "conditions").Any(condition => Text(condition, "type") == "Ready" && Text(condition, "status") == "True"))
                continue;
            result[node] = ip;
        }
        return result;
    }

    internal async Task<JsonElement> EtcdAgentRequestAsync(string node, string? target, CancellationToken ct)
    {
        static bool ValidName(string value) => Regex.IsMatch(value, @"\A[a-z0-9](?:[a-z0-9.-]{0,251}[a-z0-9])?\z", RegexOptions.CultureInvariant) && !value.Contains("..", StringComparison.Ordinal);
        if (!ValidName(node) || (target is not null && !ValidName(target)))
            throw new InvalidOperationException("Некорректное имя узла или участника etcd.");
        var token = await ReadHostNodeMetricsTokenAsync(_hostNodeMetricsTokenFile, _hostNodeMetricsToken, ct);
        if (token is null) throw new InvalidOperationException("Ключ управления узлами не подготовлен.");
        var ns = Uri.EscapeDataString(_namespaces[0]);
        var daemon = await GetObjectAsync($"apis/apps/v1/namespaces/{ns}/daemonsets/node-exporter", ct);
        var daemonMeta = Field(daemon, "metadata");
        var uid = Text(daemonMeta, "uid");
        if (string.IsNullOrWhiteSpace(uid) || Text(Field(daemonMeta, "labels"), "taskforge.io/cluster") != _clusterName)
            throw new InvalidOperationException("Узловой агент не принадлежит этому кластеру.");
        var pods = await ListAsync($"api/v1/namespaces/{ns}/pods", ct);
        var owned = pods.Where(p => Items(Field(p, "metadata"), "ownerReferences").Any(o =>
            Text(o, "kind") == "DaemonSet" && Text(o, "name") == "node-exporter" && Text(o, "uid") == uid &&
            Field(o, "controller").ValueKind == JsonValueKind.True)).ToArray();
        var addresses = ReadNodeExporterPods(owned, _namespaces[0]);
        if (!addresses.TryGetValue(node, out var raw) || !IPAddress.TryParse(raw, out var address))
            throw new InvalidOperationException("Готовый агент выбранного узла не найден.");
        var host = address.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{address}]" : address.ToString();
        using var client = clients.CreateClient(NodeControlClientName);
        using var request = new HttpRequestMessage(target is null ? HttpMethod.Get : HttpMethod.Post,
            $"http://{host}:9100/etcd/{(target is null ? "status" : "transfer")}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (target is not null) request.Content = JsonContent.Create(new { target });
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.Conflict)
            throw new RolloutConflictException("Операция etcd отклонена или её результат не удалось подтвердить. Обновите состояние перед повтором.");
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"Агент узла вернул HTTP {(int)response.StatusCode}.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct);
            if (read == 0) break;
            if (output.Length + read > 1024 * 1024) throw new InvalidOperationException("Ответ агента слишком велик.");
            output.Write(buffer, 0, read);
        }
        output.Position = 0;
        using var document = await JsonDocument.ParseAsync(output, cancellationToken: ct);
        return document.RootElement.Clone();
    }

    internal static NodeExporterMetricSample? ParseNodeExporterMetrics(string text)
    {
        double totalCpu = 0;
        double idleCpu = 0;
        double stealCpu = 0;
        var hasCpu = false;
        var hasIdleCpu = false;
        long? memoryTotal = null, memoryAvailable = null, diskTotal = null, diskFree = null;
        double? uptimeSeconds = null;
        var temperatures = new List<(double Value, string Label)>();
        foreach (var rawLine in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#' || !TryParsePrometheusSample(line, out var name, out var labels, out var value))
                continue;
            if (name == "node_cpu_seconds_total")
            {
                totalCpu += value;
                hasCpu = true;
                var mode = PrometheusLabel(labels, "mode");
                if (mode == "steal") stealCpu += value;
                if (mode is "idle" or "iowait") { idleCpu += value; hasIdleCpu = true; }
                continue;
            }
            if (value >= 0 && value <= long.MaxValue)
            {
                if (name == "node_memory_MemTotal_bytes") { memoryTotal = (long)value; continue; }
                if (name == "node_memory_MemAvailable_bytes") { memoryAvailable = (long)value; continue; }
                if (name == "taskforge_node_uptime_seconds") { uptimeSeconds = value; continue; }
                if (PrometheusLabel(labels, "mountpoint") == "/")
                {
                    if (name == "node_filesystem_size_bytes") { diskTotal = (long)value; continue; }
                    if (name == "node_filesystem_free_bytes") { diskFree = (long)value; continue; }
                }
            }
            if (name is not ("node_hwmon_temp_celsius" or "node_thermalzone_temp_celsius") || value is < -100 or > 200)
                continue;
            var label = PrometheusLabel(labels, "label") ?? PrometheusLabel(labels, "type") ??
                PrometheusLabel(labels, "chip") ?? PrometheusLabel(labels, "zone") ?? "";
            if (label.Length == 0 && PrometheusLabel(labels, "sensor") is { } sensor) label = sensor;
            temperatures.Add((value, label));
        }
        var cpuTemps = temperatures.Where(item => Regex.IsMatch(item.Label, "cpu|core|package|tctl|tdie|x86_pkg", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)).ToArray();
        var selectedTemperature = (cpuTemps.Length > 0 ? cpuTemps.AsEnumerable() : temperatures.AsEnumerable())
            .OrderByDescending(item => item.Value).FirstOrDefault();
        var hasTemperature = temperatures.Count > 0;
        if (!hasCpu && !hasTemperature) return null;
        return new NodeExporterMetricSample(hasCpu && totalCpu > 0 ? totalCpu : null, hasIdleCpu ? idleCpu : null, hasCpu ? stealCpu : null,
            hasTemperature ? selectedTemperature.Value : null, hasTemperature ? selectedTemperature.Label : null,
            memoryTotal, memoryAvailable, diskTotal, diskFree, uptimeSeconds);
    }

    private static bool TryParsePrometheusSample(string line, out string name, out string labels, out double value)
    {
        name = "";
        labels = "";
        value = 0;
        var open = line.IndexOf('{');
        if (open < 0)
        {
            var separator = line.IndexOfAny([' ', '\t']);
            if (separator <= 0 || !double.TryParse(line.AsSpan(separator + 1).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) || !double.IsFinite(value)) return false;
            name = line[..separator];
            return true;
        }
        var close = open < 0 ? -1 : line.IndexOf('}', open + 1);
        if (open <= 0 || close <= open || !double.TryParse(line.AsSpan(close + 1).Trim(), NumberStyles.Float,
                CultureInfo.InvariantCulture, out value) || !double.IsFinite(value)) return false;
        name = line[..open];
        labels = line[(open + 1)..close];
        return true;
    }

    private static string? PrometheusLabel(string labels, string name)
    {
        var match = Regex.Match(labels, $"(?:^|,){Regex.Escape(name)}=\\\"((?:\\\\.|[^\\\"])*)\\\"", RegexOptions.CultureInvariant);
        return match.Success ? match.Groups[1].Value.Replace("\\\"", "\"").Replace("\\\\", "\\") : null;
    }

    private (double? CpuPercent, double? CpuStealPercent) RecordHostCpuPercent(string nodeId, NodeExporterMetricSample? sample, DateTimeOffset at, double? cpuCount)
    {
        if (sample?.TotalCpuSeconds is not { } total || sample.IdleCpuSeconds is not { } idle || sample.StealCpuSeconds is not { } steal)
            return (null, null);
        lock (_hostMetricsGate)
        {
            var previous = _hostCpuCounters.GetValueOrDefault(nodeId);
            if (previous is null)
            {
                _hostCpuCounters[nodeId] = new HostCpuCounterSample(at, total, idle, steal);
                return (null, null);
            }
            if (at <= previous.At) return (null, null);
            _hostCpuCounters[nodeId] = new HostCpuCounterSample(at, total, idle, steal);
            return CalculateHostCpuPercent(total - previous.TotalCpuSeconds, idle - previous.IdleCpuSeconds,
                steal - previous.StealCpuSeconds, (at - previous.At).TotalSeconds, cpuCount);
        }
    }

    internal static (double? CpuPercent, double? CpuStealPercent) CalculateHostCpuPercent(
        double totalDelta, double idleDelta, double stealDelta, double elapsedSeconds, double? cpuCount)
    {
        if (!double.IsFinite(totalDelta) || !double.IsFinite(idleDelta) || !double.IsFinite(stealDelta) ||
            !double.IsFinite(elapsedSeconds) || totalDelta <= 0 || elapsedSeconds <= 0 || idleDelta < 0 ||
            idleDelta > totalDelta || stealDelta < 0 || stealDelta > totalDelta - idleDelta)
            return (null, null);

        var capacitySeconds = cpuCount is > 0 ? elapsedSeconds * cpuCount.Value : totalDelta;
        if (capacitySeconds <= 0 || totalDelta > capacitySeconds * 1.25) return (null, null);
        return (Math.Clamp((totalDelta - idleDelta - stealDelta) / capacitySeconds * 100d, 0d, 100d),
            Math.Clamp(stealDelta / capacitySeconds * 100d, 0d, 100d));
    }

    private async Task<NodeExporterMetricSample?> ReadNodeExporterMetricsAsync(string? podIp, CancellationToken ct, string? bearerToken = null)
    {
        if (string.IsNullOrWhiteSpace(podIp) || !IPAddress.TryParse(podIp, out _)) return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            using var client = clients.CreateClient(HostMetricsClientName);
            var address = IPAddress.Parse(podIp);
            var host = address.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{address}]" : address.ToString();
            using var request = new HttpRequestMessage(HttpMethod.Get, $"http://{host}:9100/metrics");
            if (bearerToken is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength is long length && length > 4 * 1024 * 1024) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            using var output = new MemoryStream();
            var buffer = new byte[8192];
            while (true)
            {
                var read = await stream.ReadAsync(buffer, deadline.Token);
                if (read == 0) break;
                if (output.Length + read > 4 * 1024 * 1024) return null;
                output.Write(buffer, 0, read);
            }
            return ParseNodeExporterMetrics(System.Text.Encoding.UTF8.GetString(output.ToArray()));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (HttpRequestException) { return null; }
        catch (IOException) { return null; }
    }

    private async Task<Node> ReadNodeMetricsAsync(Node node, string? nodeExporterIp, string? hostNodeIp, string? hostMetricsToken, CancellationToken ct)
    {
        var cpuCores = ParseCpuCapacity(node.CpuCapacity);
        var hostNodeMetrics = hostMetricsToken is null ? null : await ReadNodeExporterMetricsAsync(hostNodeIp, ct, hostMetricsToken);
        var hostMetrics = hostNodeMetrics ?? await ReadNodeExporterMetricsAsync(nodeExporterIp, ct);
        var hostMetricsAt = hostMetrics is null ? (DateTimeOffset?)null : DateTimeOffset.UtcNow;
        var hostCpu = RecordHostCpuPercent(node.Id, hostMetrics, hostMetricsAt ?? DateTimeOffset.UtcNow, cpuCores);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var summary = await GetObjectAsync($"api/v1/nodes/{Uri.EscapeDataString(node.Id)}/proxy/stats/summary", deadline.Token);
            var statsNode = Field(summary, "node");
            var cpuNanoCores = Long(Field(statsNode, "cpu"), "usageNanoCores");
            var memory = Field(statsNode, "memory");
            var filesystem = Field(statsNode, "fs");
            var memoryUsed = hostMetrics?.MemoryTotalBytes is { } hostMem && hostMetrics.MemoryAvailableBytes is { } availableMem && availableMem <= hostMem
                ? hostMem - availableMem : Long(memory, "workingSetBytes") ?? Long(memory, "usageBytes");
            var memoryTotal = hostMetrics?.MemoryTotalBytes ?? Long(memory, "capacityBytes") ?? ParseMemoryQuantity(node.MemoryCapacity);
            var diskUsed = hostMetrics?.DiskTotalBytes is { } hostDisk && hostMetrics.DiskFreeBytes is { } freeDisk && freeDisk <= hostDisk
                ? hostDisk - freeDisk : Long(filesystem, "usedBytes");
            var startedAt = Text(statsNode, "startTime");
            return node with
            {
                CpuPercent = hostNodeMetrics is not null && hostCpu.CpuPercent is { } fromHost ? fromHost :
                    cpuNanoCores is { } nano && cpuCores is > 0 ? Math.Clamp(nano / (cpuCores.Value * 1_000_000_000d) * 100d, 0d, 100d) : hostCpu.CpuPercent,
                MemoryUsedBytes = memoryUsed,
                MemoryTotalBytes = memoryTotal,
                DiskUsedBytes = diskUsed,
                DiskTotalBytes = hostMetrics?.DiskTotalBytes ?? Long(filesystem, "capacityBytes"),
                StartedAt = hostMetrics?.UptimeSeconds is { } uptime && uptime <= DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                    ? DateTimeOffset.UtcNow.Subtract(TimeSpan.FromSeconds(uptime)).ToString("O")
                    : DateTimeOffset.TryParse(startedAt, out var parsedStart) ? parsedStart.ToString("O") : null,
                MetricsAt = DateTimeOffset.UtcNow,
                MetricsError = null,
                CpuStealPercent = hostCpu.CpuStealPercent,
                TemperatureC = hostMetrics?.TemperatureC,
                TemperatureLabel = hostMetrics?.TemperatureLabel,
                HostMetricsAt = hostMetricsAt
            };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Kubelet node metrics timed out for {Node}", node.Id);
            return NodeWithHostFallback(node, hostMetrics, hostCpu, hostMetricsAt, "Kubelet не ответил за 5 секунд.");
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning("Kubelet node metrics unavailable for {Node}: HTTP {StatusCode}", node.Id, (int?)ex.StatusCode);
            var status = ex.StatusCode is { } code ? $" HTTP {(int)code}." : "";
            return NodeWithHostFallback(node, hostMetrics, hostCpu, hostMetricsAt, $"Метрики Kubelet недоступны.{status}");
        }
        catch (JsonException)
        {
            logger.LogWarning("Kubelet node metrics response was invalid for {Node}", node.Id);
            return NodeWithHostFallback(node, hostMetrics, hostCpu, hostMetricsAt, "Kubelet вернул некорректный снимок метрик.");
        }
    }

    private static Node NodeWithHostFallback(Node node, NodeExporterMetricSample? metrics,
        (double? CpuPercent, double? CpuStealPercent) cpu, DateTimeOffset? at, string error)
    {
        var usedMemory = metrics?.MemoryTotalBytes is { } total && metrics.MemoryAvailableBytes is { } available && available <= total ? total - available : (long?)null;
        var usedDisk = metrics?.DiskTotalBytes is { } size && metrics.DiskFreeBytes is { } free && free <= size ? size - free : (long?)null;
        return node with { CpuPercent = cpu.CpuPercent, CpuStealPercent = cpu.CpuStealPercent,
            MemoryUsedBytes = usedMemory, MemoryTotalBytes = metrics?.MemoryTotalBytes,
            DiskUsedBytes = usedDisk, DiskTotalBytes = metrics?.DiskTotalBytes,
            StartedAt = metrics?.UptimeSeconds is { } uptime && uptime <= DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                ? DateTimeOffset.UtcNow.Subtract(TimeSpan.FromSeconds(uptime)).ToString("O") : null,
            TemperatureC = metrics?.TemperatureC, TemperatureLabel = metrics?.TemperatureLabel,
            HostMetricsAt = at, MetricsAt = at,
            MetricsError = usedMemory is not null && usedDisk is not null ? null : error };
    }

    internal static double? ParseCpuCapacity(string? quantity)
    {
        if (string.IsNullOrWhiteSpace(quantity)) return null;
        var value = quantity.Trim();
        var multiplier = value.EndsWith('m') ? 0.001d : 1d;
        if (multiplier != 1d) value = value[..^1];
        return double.TryParse(value, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var cores) && cores > 0
            ? cores * multiplier : null;
    }

    internal static long? ParseMemoryQuantity(string? quantity)
    {
        if (string.IsNullOrWhiteSpace(quantity)) return null;
        var suffixes = new Dictionary<string, decimal>(StringComparer.Ordinal)
        {
            ["Ki"] = 1024m, ["Mi"] = 1024m * 1024m, ["Gi"] = 1024m * 1024m * 1024m,
            ["Ti"] = 1024m * 1024m * 1024m * 1024m, ["Pi"] = 1024m * 1024m * 1024m * 1024m * 1024m,
            ["Ei"] = 1024m * 1024m * 1024m * 1024m * 1024m * 1024m,
            ["K"] = 1_000m, ["M"] = 1_000_000m, ["G"] = 1_000_000_000m,
            ["T"] = 1_000_000_000_000m, ["P"] = 1_000_000_000_000_000m,
            ["E"] = 1_000_000_000_000_000_000m
        };
        var number = quantity.Trim();
        var multiplier = 1m;
        foreach (var suffix in suffixes.Keys.OrderByDescending(s => s.Length))
        {
            if (!number.EndsWith(suffix, StringComparison.Ordinal)) continue;
            multiplier = suffixes[suffix];
            number = number[..^suffix.Length];
            break;
        }
        return decimal.TryParse(number, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var amount) && amount >= 0 &&
               amount <= long.MaxValue / multiplier
            ? (long)(amount * multiplier) : null;
    }

    internal static Pod ParsePod(JsonElement x)
    {
        var meta = Field(x, "metadata"); var status = Field(x, "status"); var spec = Field(x, "spec");
        var owners = Items(meta, "ownerReferences"); var owner = owners.FirstOrDefault(o => Bool(o, "controller"));
        if (owner.ValueKind == JsonValueKind.Undefined) owner = owners.FirstOrDefault();
        Container[] Containers(string field, string statuses, bool init, bool ephemeral = false)
        {
            var byName = Items(status, statuses).Where(c => Text(c, "name") != null).ToDictionary(c => Text(c, "name")!);
            return Items(spec, field).Select(c =>
            {
                var name = Text(c, "name") ?? "unknown";
                var s = byName.GetValueOrDefault(name);
                var state = Field(s, "state");
                var phase = new[] { "running", "waiting", "terminated" }.FirstOrDefault(p => Field(state, p).ValueKind == JsonValueKind.Object) ?? "unknown";
                var reason = Text(Field(state, phase), "reason");
                return new Container(name, Text(s, "image") ?? Text(c, "image") ?? "", Bool(s, "ready"), Int(s, "restartCount"), phase, reason, init, ephemeral);
            }).ToArray();
        }
        return new Pod(Text(meta, "namespace") ?? "", Text(meta, "name") ?? "unknown", Text(spec, "nodeName"), Text(status, "phase") ?? "Unknown",
            Condition(status, "Ready"), Text(owner, "kind"), Text(owner, "name"), Text(meta, "creationTimestamp"), Text(meta, "deletionTimestamp"),
            Containers("containers", "containerStatuses", false)
                .Concat(Containers("initContainers", "initContainerStatuses", true))
                .Concat(Containers("ephemeralContainers", "ephemeralContainerStatuses", false, true)).ToArray(),
            Text(Field(meta, "labels"), "taskforge.io/workload"));
    }

    internal static Workload ParseWorkload(JsonElement x, string kind)
    {
        var meta = Field(x, "metadata"); var spec = Field(x, "spec"); var status = Field(x, "status");
        var current = Long(meta, "generation") is long generation && Long(status, "observedGeneration") >= generation;
        var labels = Field(meta, "labels");
        if (kind == "DaemonSet")
            return new Workload(Text(meta, "namespace") ?? "", kind, Text(meta, "name") ?? "unknown",
                Int(status, "desiredNumberScheduled"), Int(status, "numberReady"), Int(status, "numberAvailable"), current);
        return new Workload(Text(meta, "namespace") ?? "", kind, Text(meta, "name") ?? "unknown", Int(spec, "replicas", 1), Int(status, "readyReplicas"),
            Int(status, "availableReplicas", Int(status, "readyReplicas")), current,
            Text(labels, "taskforge.io/component"), Text(labels, "taskforge.io/node"));
    }

    internal static DatabaseCluster ParseDatabaseCluster(JsonElement x)
    {
        var meta = Field(x, "metadata"); var spec = Field(x, "spec"); var status = Field(x, "status");
        var instances = Int(spec, "instances", 1); var ready = Int(status, "readyInstances");
        var phase = Text(status, "phase") ?? "Unknown";
        return new DatabaseCluster(Text(meta, "namespace") ?? "", Text(meta, "name") ?? "unknown", phase,
            instances, ready, Text(status, "currentPrimary"), instances > 0 && ready >= instances && phase.Contains("healthy", StringComparison.OrdinalIgnoreCase));
    }

    internal static VolumeClaim ParseVolumeClaim(JsonElement x, JsonElement[] pods)
    {
        var meta = Field(x, "metadata"); var spec = Field(x, "spec"); var status = Field(x, "status");
        var ns = Text(meta, "namespace") ?? ""; var name = Text(meta, "name") ?? "unknown";
        var users = pods.Where(p => Text(Field(p, "metadata"), "namespace") == ns && Items(Field(p, "spec"), "volumes")
            .Any(v => Text(Field(v, "persistentVolumeClaim"), "claimName") == name)).ToArray();
        var node = Text(Field(meta, "labels"), "taskforge.io/node") ?? users.Select(p => Text(Field(p, "spec"), "nodeName"))
            .FirstOrDefault(value => !string.IsNullOrEmpty(value));
        return new VolumeClaim(ns, name, node, Text(status, "phase") ?? "Unknown", Text(Field(status, "capacity"), "storage"),
            Text(spec, "storageClassName"), users.Select(p => Text(Field(p, "metadata"), "name") ?? "unknown").OrderBy(x => x, StringComparer.Ordinal).ToArray());
    }

    internal static Event ParseEvent(JsonElement x)
    {
        var meta = Field(x, "metadata"); var obj = Field(x, "involvedObject");
        return new Event(Text(meta, "namespace") ?? "", Text(x, "type"), Text(x, "reason"), Text(obj, "name"), Text(x, "message"),
            Text(x, "lastTimestamp") ?? Text(x, "eventTime") ?? Text(meta, "creationTimestamp"), Int(x, "count", 1));
    }
}
