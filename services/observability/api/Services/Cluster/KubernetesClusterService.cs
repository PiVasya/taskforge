using System.IO.Compression;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TaskForge.Observability.Api.Services.Cluster;

// Kubernetes API client with read access to the configured app/database
// namespaces and one explicit, app-namespace-only rollout patch permission.
// No host mounts, exec, secret listing, Docker socket or user-supplied URLs.
// The projected account is scoped to ONE Kubernetes cluster.
internal sealed class KubernetesClusterService(IHttpClientFactory clients, ILogger<KubernetesClusterService> logger, IConfiguration configuration)
{
    internal const string ClientName = "taskforge-kubernetes-api";
    internal const string CredentialDirectory = "/var/run/secrets/taskforge-kube-api";
    internal const string AppNamespace = "taskforge-k3s-lab";
    internal const string DbNamespace = "taskforge-k3s-lab-db";
    private readonly string[] _namespaces = ReadNamespaceConfiguration(configuration);
    private readonly string _clusterName = configuration["KubernetesTelemetry:ClusterName"] ?? string.Empty;
    private readonly string _databaseEngine = ReadDatabaseEngine(configuration);
    internal const int PerLogBytes = 2 * 1024 * 1024;
    internal const int TotalLogBytes = 256 * 1024 * 1024;
    private readonly SemaphoreSlim _archiveGate = new(1, 1);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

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

    internal sealed record Container(string Name, string Image, bool Ready, int Restarts, string State, string? Reason, bool Init);
    internal sealed record Pod(string Namespace, string Name, string? NodeName, string Phase, bool Ready, string? OwnerKind, string? OwnerName,
        string? CreatedAt, string? DeletionTimestamp, Container[] Containers);
    internal sealed record Node(string Id, bool Ready, string? KubeletVersion, string? OsImage, string? Architecture, string? CpuCapacity,
        string? MemoryCapacity, string? CpuAllocatable, string? MemoryAllocatable, string? CreatedAt, string[] Warnings);
    internal sealed record Workload(string Namespace, string Kind, string Name, int Desired, int Ready, int Available);
    internal sealed record Event(string Namespace, string? Type, string? Reason, string? Object, string? Message, string? At, int Count);
    internal sealed record DatabaseCluster(string Namespace, string Name, string Phase, int Instances, int ReadyInstances,
        string? CurrentPrimary, bool Ready);
    internal sealed record VolumeClaim(string Namespace, string Name, string? NodeId, string Phase, string? Capacity,
        string? StorageClass, string[] PodNames);
    internal sealed record Snapshot(string Mode, DateTimeOffset GeneratedAt, Node[] Nodes, Pod[] Pods, Workload[] Workloads, Event[] Events,
        string AppNamespace, string DatabaseNamespace, string DatabaseEngine, DatabaseCluster[] DatabaseClusters,
        VolumeClaim[] VolumeClaims, string StorageNote);
    internal sealed record LogResult(string Path, string Status, int Bytes, bool MayBeTruncated);
    internal sealed record RolloutStart(string UpdateId, string Namespace, int WorkloadCount, string[] Workloads);
    internal sealed class RolloutStartException(string updateId, int started, string workload, int? statusCode)
        : Exception("A managed workload rejected its rollout request.")
    {
        internal string UpdateId { get; } = updateId;
        internal int Started { get; } = started;
        internal string Workload { get; } = workload;
        internal int? StatusCode { get; } = statusCode;
    }

    internal async Task<Snapshot> ReadSnapshotAsync(CancellationToken ct)
    {
        var nodeTask = ListAsync("api/v1/nodes", ct);
        var podsTask = ReadNamespacesAsync("api/v1", "pods", ct);
        var deploymentTask = ReadNamespacesAsync("apis/apps/v1", "deployments", ct);
        var statefulTask = ReadNamespacesAsync("apis/apps/v1", "statefulsets", ct);
        var daemonTask = ReadNamespacesAsync("apis/apps/v1", "daemonsets", ct);
        var eventTask = ReadNamespacesAsync("api/v1", "events", ct);
        var claimTask = ReadNamespacesAsync("api/v1", "persistentvolumeclaims", ct);
        var clusterTask = _databaseEngine == "pgedge"
            ? ListAsync($"apis/postgresql.cnpg.io/v1/namespaces/{_namespaces[1]}/clusters", ct)
            : Task.FromResult<JsonElement[]>([]);
        await Task.WhenAll(nodeTask, podsTask, deploymentTask, statefulTask, daemonTask, eventTask, claimTask, clusterTask);
        var podItems = await podsTask;
        var pods = podItems.Select(ParsePod).OrderBy(p => p.Namespace).ThenBy(p => p.Name).ToArray();
        return new Snapshot("kubernetes", DateTimeOffset.UtcNow,
            (await nodeTask).Select(ParseNode).OrderBy(n => n.Id).ToArray(), pods,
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

    // This is an explicit rolling restart of the already-rendered application
    // workloads. It does not change image references, the K3s control plane or
    // PostgreSQL resources in the separate database namespace.
    internal async Task<RolloutStart> StartApplicationRolloutAsync(CancellationToken ct)
    {
        if (!Regex.IsMatch(_clusterName, @"\A[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\z", RegexOptions.CultureInvariant))
            throw new InvalidOperationException("Kubernetes cluster name is not configured.");

        var updateId = Guid.NewGuid().ToString("N");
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

        var targets = new List<(string Resource, string Kind, string Name)>();
        foreach (var item in listed)
        {
            var metadata = Field(item.Item, "metadata");
            var labels = Field(metadata, "labels");
            if (Text(labels, "taskforge.io/cluster") != _clusterName) continue;
            var name = Text(metadata, "name");
            if (!string.IsNullOrWhiteSpace(name)) targets.Add((item.Resource, item.Kind, name));
        }

        var requested = new List<string>();
        foreach (var target in targets)
        {
            var (resource, kind, name) = target;
            var workload = $"{kind}/{name}";
            try
            {
                var patch = JsonContent.Create(new
                {
                    spec = new
                    {
                        template = new
                        {
                            metadata = new
                            {
                                annotations = new Dictionary<string, string>
                                {
                                    ["taskforge.io/rollout-requested"] = updateId
                                }
                            }
                        }
                    }
                }, mediaType: new MediaTypeHeaderValue("application/merge-patch+json"));
                using var client = clients.CreateClient(ClientName);
                using var request = await RequestAsync(
                    $"apis/apps/v1/namespaces/{Uri.EscapeDataString(_namespaces[0])}/{resource}/{Uri.EscapeDataString(name)}",
                    ct, HttpMethod.Patch, patch);
                using var response = await TaskForgeLatency.MeasureAsync("http.send", "send", () => client.SendAsync(request, ct));
                if (!response.IsSuccessStatusCode)
                    throw new RolloutStartException(updateId, requested.Count, workload, (int)response.StatusCode);
                requested.Add(workload);
            }
            catch (RolloutStartException) { throw; }
            catch (Exception ex) when (!ct.IsCancellationRequested &&
                (ex is HttpRequestException or InvalidOperationException or IOException or OperationCanceledException))
            {
                throw new RolloutStartException(updateId, requested.Count, workload, null);
            }
        }

        logger.LogInformation("[TFK8S] ROLLOUT_REQUESTED updateId={UpdateId} cluster={Cluster} namespace={Namespace} workloadCount={WorkloadCount}",
            updateId, _clusterName, _namespaces[0], requested.Count);
        return new RolloutStart(updateId, _namespaces[0], requested.Count, requested.ToArray());
    }

    private async Task<JsonElement[]> ReadNamespacesAsync(string prefix, string resource, CancellationToken ct)
    {
        var pages = await Task.WhenAll(_namespaces.Select(ns => ListAsync($"{prefix}/namespaces/{ns}/{resource}", ct)));
        return pages.SelectMany(x => x).ToArray();
    }

    private async Task<JsonElement[]> ListAsync(string path, CancellationToken ct)
    {
        var items = new List<JsonElement>();
        string? next = null;
        do
        {
            using var client = clients.CreateClient(ClientName);
            using var request = await RequestAsync(path + "?limit=500" + (next == null ? "" : "&continue=" + Uri.EscapeDataString(next)), ct);
            using var response = await TaskForgeLatency.MeasureAsync("http.send", "send", () => client.SendAsync(request, ct));
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"Kubernetes inventory request returned HTTP {(int)response.StatusCode}.", null, response.StatusCode);
            }
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            items.AddRange(Items(document.RootElement, "items").Select(x => x.Clone()));
            next = Text(Field(document.RootElement, "metadata"), "continue");
            if (items.Count > 10_000) throw new InvalidOperationException("Kubernetes inventory exceeds the configured bound.");
        } while (!string.IsNullOrEmpty(next));
        return items.ToArray();
    }

    private static async Task<HttpRequestMessage> RequestAsync(string path, CancellationToken ct, HttpMethod? method = null, HttpContent? content = null)
    {
        var token = (await File.ReadAllTextAsync(Path.Combine(CredentialDirectory, "token"), ct)).Trim();
        if (token.Length == 0) throw new InvalidOperationException("Kubernetes service account token is empty.");
        var request = new HttpRequestMessage(method ?? HttpMethod.Get, path) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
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
                foreach (var pod in snapshot.Pods)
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
    private static bool Bool(JsonElement x, string name) => Field(x, name).ValueKind == JsonValueKind.True;
    private static JsonElement[] Items(JsonElement x, string name) => Field(x, name) is { ValueKind: JsonValueKind.Array } y ? y.EnumerateArray().ToArray() : [];
    private static bool Condition(JsonElement status, string type) => Items(status, "conditions").Any(x => Text(x, "type") == type && Text(x, "status") == "True");

    internal static Node ParseNode(JsonElement x)
    {
        var meta = Field(x, "metadata"); var status = Field(x, "status"); var info = Field(status, "nodeInfo");
        var capacity = Field(status, "capacity"); var allocatable = Field(status, "allocatable");
        return new Node(Text(meta, "name") ?? "unknown", Condition(status, "Ready"), Text(info, "kubeletVersion"), Text(info, "osImage"), Text(info, "architecture"),
            Text(capacity, "cpu"), Text(capacity, "memory"), Text(allocatable, "cpu"), Text(allocatable, "memory"), Text(meta, "creationTimestamp"),
            Items(status, "conditions").Where(c => Text(c, "type") != "Ready" && Text(c, "status") == "True")
                .Select(c => Text(c, "type") ?? "Unknown").ToArray());
    }

    internal static Pod ParsePod(JsonElement x)
    {
        var meta = Field(x, "metadata"); var status = Field(x, "status"); var spec = Field(x, "spec");
        var owners = Items(meta, "ownerReferences"); var owner = owners.FirstOrDefault(o => Bool(o, "controller"));
        if (owner.ValueKind == JsonValueKind.Undefined) owner = owners.FirstOrDefault();
        Container[] Containers(string field, string statuses, bool init)
        {
            var byName = Items(status, statuses).Where(c => Text(c, "name") != null).ToDictionary(c => Text(c, "name")!);
            return Items(spec, field).Select(c =>
            {
                var name = Text(c, "name") ?? "unknown";
                var s = byName.GetValueOrDefault(name);
                var state = Field(s, "state");
                var phase = new[] { "running", "waiting", "terminated" }.FirstOrDefault(p => Field(state, p).ValueKind == JsonValueKind.Object) ?? "unknown";
                var reason = Text(Field(state, phase), "reason");
                return new Container(name, Text(s, "image") ?? Text(c, "image") ?? "", Bool(s, "ready"), Int(s, "restartCount"), phase, reason, init);
            }).ToArray();
        }
        return new Pod(Text(meta, "namespace") ?? "", Text(meta, "name") ?? "unknown", Text(spec, "nodeName"), Text(status, "phase") ?? "Unknown",
            Condition(status, "Ready"), Text(owner, "kind"), Text(owner, "name"), Text(meta, "creationTimestamp"), Text(meta, "deletionTimestamp"),
            Containers("containers", "containerStatuses", false).Concat(Containers("initContainers", "initContainerStatuses", true)).ToArray());
    }

    internal static Workload ParseWorkload(JsonElement x, string kind)
    {
        var meta = Field(x, "metadata"); var spec = Field(x, "spec"); var status = Field(x, "status");
        if (kind == "DaemonSet")
            return new Workload(Text(meta, "namespace") ?? "", kind, Text(meta, "name") ?? "unknown",
                Int(status, "desiredNumberScheduled"), Int(status, "numberReady"), Int(status, "numberAvailable"));
        return new Workload(Text(meta, "namespace") ?? "", kind, Text(meta, "name") ?? "unknown", Int(spec, "replicas", 1), Int(status, "readyReplicas"),
            Int(status, "availableReplicas", Int(status, "readyReplicas")));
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
