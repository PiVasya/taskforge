using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TaskForge.Observability.Api.Domain;

namespace TaskForge.Observability.Api.Services.Cluster;

internal sealed record ClusterNodeConfig(string Id, bool FullApi, bool Compute, bool Database, bool Enabled,
    bool Draining, int Priority, string? OriginIp, string AgentTokenHash, long Generation,
    Dictionary<string, int>? ComputeReplicas = null, Dictionary<string, string>? ComputeRestarts = null);
internal sealed record ClusterNodeUpdate(long ExpectedRevision, bool FullApi, bool Compute, bool Database,
    bool Enabled, bool Draining, int Priority, string? OriginIp, bool RotateToken = false,
    Dictionary<string, int>? ComputeReplicas = null);
internal sealed record ClusterControllerUpdate(long ExpectedRevision, string ControllerNodeId);
internal sealed record ClusterDnsModeUpdate(long ExpectedRevision, string Mode);
internal sealed record ClusterComputeUpdate(long ExpectedRevision, int Replicas);
internal sealed record ClusterComputeRestart(long ExpectedRevision);
internal sealed record AgentWorkload(string Name, string Namespace, string Kind, string ResourceVersion,
    int Desired, int Ready, bool Current, string? Base = null, bool Editable = false);
internal sealed record WireGuardPeerReport(string Endpoint, string[] AllowedIps, long LatestHandshake,
    long ReceiveBytes, long TransmitBytes);
internal sealed record HostReport(double? CpuPercent, long? CpuCount, long? MemoryUsed, long? MemoryTotal,
    long? DiskUsed, long? DiskTotal, long? UptimeSeconds, double? TemperatureC, DateTimeOffset? MetricsAt,
    string? Error);
internal sealed record NetworkReport(string? Hostname, string? Kernel, string? InternalIp, string? VpnAddress,
    string? VpnInterface, string? Firewall, WireGuardPeerReport[]? WireGuardPeers, DateTimeOffset? HostReportedAt,
    string? Error);
internal sealed record SpockChannelReport(string Name, string Status, string ProviderNode,
    double? LagSeconds, long? LagBytes);
internal sealed record DatabaseReport(string NodeName, string Version, string Database, bool Primary,
    int NodeCount, SpockChannelReport[] Channels, DateTimeOffset ObservedAt, string? Error);
internal sealed record AgentReport(string Health, bool NodeReady, bool FullApiWorkloadsReady,
    Dictionary<string, string>? Capacity, Dictionary<string, string>? Allocatable, AgentWorkload[]? Workloads,
    long AppliedGeneration = 0, bool FullApiDesired = false, bool FullApiApplied = false,
    HostReport? Host = null, NetworkReport? Network = null, string? ControlError = null,
    DateTimeOffset? ObservedAt = null);

internal static partial class ClusterControlModel
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal static readonly TimeSpan ReportFreshness = TimeSpan.FromSeconds(45);
    internal static readonly TimeSpan HealthyWindow = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan UnhealthyWindow = TimeSpan.FromSeconds(15);
    internal static readonly HashSet<string> ComputeNames = new(StringComparer.Ordinal)
    {
        "execution-worker", "sql-worker", "code-analyzer", "image-analyzer", "cpp-runner", "csharp-runner",
        "java-runner", "python-runner", "pascal-runner", "javascript-runner"
    };
    [GeneratedRegex("^[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?$")]
    private static partial Regex NodeIdRegex();
    [GeneratedRegex("^[a-zA-Z0-9_.-]{1,253}$")]
    private static partial Regex MetadataRegex();
    [GeneratedRegex("^[0-9A-Za-z.+-]{1,32}$")]
    private static partial Regex QuantityRegex();
    [GeneratedRegex("^[a-f0-9]{32}$")]
    private static partial Regex RestartRegex();
    [GeneratedRegex("(?i)(password|pwd)\\s*=\\s*[^;\\s]+")]
    private static partial Regex PasswordRegex();
    internal static bool ValidId(string? value) => value is not null && NodeIdRegex().IsMatch(value);
    internal static List<ClusterNodeConfig> Nodes(ClusterControlState? state) =>
        state is null ? [] : JsonSerializer.Deserialize<List<ClusterNodeConfig>>(state.NodesJson, Json) ?? throw new InvalidOperationException("Invalid cluster registry");
    internal static string HashToken(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    internal static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
    internal static string NewRestartMarker() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    internal static string SafeError(Exception error) => PasswordRegex().Replace(error.ToString(), "$1=<redacted>") is { } text
        ? text[..Math.Min(text.Length, 8000)] : "Unknown database telemetry error";
    internal static bool Authenticated(ClusterNodeConfig? node, string? token)
    {
        if (node is null || token is null || token.Length != 64 || !token.All(char.IsAsciiHexDigit)) return false;
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(node.AgentTokenHash), Encoding.ASCII.GetBytes(HashToken(token)));
    }
    internal static bool ValidOrigin(string? input)
    {
        if (input is null || !IPAddress.TryParse(input, out var address) || address.AddressFamily != AddressFamily.InterNetwork || address.ToString() != input)
            return false;
        var b = address.GetAddressBytes();
        return b[0] is > 0 and < 224 and not 10 and not 127 && !(b[0] == 169 && b[1] == 254)
            && !(b[0] == 172 && b[1] is >= 16 and <= 31) && !(b[0] == 192 && b[1] == 168)
            && !(b[0] == 100 && b[1] is >= 64 and <= 127);
    }
    internal static bool ValidComputeReplicas(Dictionary<string, int>? values) => values is null ||
        values.Count <= ComputeNames.Count && values.All(x => ComputeNames.Contains(x.Key) && x.Value is >= 1 and <= 16);
    internal static bool ValidComputeRestarts(Dictionary<string, string>? values) => values is null ||
        values.Count <= ComputeNames.Count && values.All(x => ComputeNames.Contains(x.Key) && RestartRegex().IsMatch(x.Value));
    internal static bool ValidNode(string id, ClusterNodeUpdate request, IReadOnlyList<ClusterNodeConfig> nodes)
        => ValidId(id) && request.ExpectedRevision >= 0 && request.Priority is >= 0 and <= 10000
            && (request.FullApi || request.Compute || request.Database)
            && ValidComputeReplicas(request.ComputeReplicas)
            && (request.FullApi ? ValidOrigin(request.OriginIp) : string.IsNullOrEmpty(request.OriginIp))
            && (!request.FullApi || !nodes.Any(x => x.Id != id && x.OriginIp == request.OriginIp));
    private static bool Bounded(string? value, int max = 512) => value is null || value.Length <= max;
    private static bool ValidHost(HostReport? host) => host is null ||
        host.CpuPercent is null or >= 0 and <= 100 && host.CpuCount is null or >= 1 and <= 4096
        && host.MemoryUsed is null or >= 0 && host.MemoryTotal is null or > 0
        && host.DiskUsed is null or >= 0 && host.DiskTotal is null or > 0
        && host.UptimeSeconds is null or >= 0 && host.TemperatureC is null or >= -100 and <= 200
        && Bounded(host.Error, 4000);
    private static bool ValidNetwork(NetworkReport? network) => network is null ||
        Bounded(network.Hostname, 253) && Bounded(network.Kernel) && Bounded(network.InternalIp, 64)
        && Bounded(network.VpnAddress, 64) && Bounded(network.VpnInterface, 64) && Bounded(network.Firewall, 64)
        && Bounded(network.Error, 4000) && (network.WireGuardPeers is null || network.WireGuardPeers.Length <= 128
        && network.WireGuardPeers.All(p => p is not null && Bounded(p.Endpoint) && p.AllowedIps is not null && p.AllowedIps.Length <= 32
            && p.AllowedIps.All(x => Bounded(x, 64)) && p.LatestHandshake >= 0
            && p.ReceiveBytes >= 0 && p.TransmitBytes >= 0));
    internal static bool ValidReport(AgentReport report)
    {
        if (report.Health is not ("Healthy" or "Unhealthy" or "Unknown")
            || (report.Health == "Healthy" && (!report.NodeReady || report.FullApiDesired && !report.FullApiWorkloadsReady))
            || report.AppliedGeneration < 0 || !Bounded(report.ControlError, 4000)
            || !ValidHost(report.Host) || !ValidNetwork(report.Network)
            || report.Workloads is null || report.Workloads.Length > 256) return false;
        if (!ValidCapacity(report.Capacity) || !ValidCapacity(report.Allocatable)) return false;
        return report.Workloads.All(w => w is not null && ValidMetadata(w.Name) && ValidMetadata(w.Namespace)
            && (w.Kind is "deployments" or "statefulsets" or "daemonsets") && ValidMetadata(w.ResourceVersion)
            && w.Desired is >= 0 and <= 10000 && w.Ready is >= 0 and <= 10000
            && Bounded(w.Base, 64) && (!w.Editable || w.Base is not null && ComputeNames.Contains(w.Base)));
    }
    private static bool ValidMetadata(string? value) => value is not null && MetadataRegex().IsMatch(value);
    private static bool ValidCapacity(Dictionary<string, string>? values) => values is not null && values.Count <= 4
        && values.All(x => (x.Key is "cpu" or "memory" or "ephemeral-storage" or "pods") && x.Value is not null && QuantityRegex().IsMatch(x.Value));
    internal static void Record(ClusterNodeObservation observation, AgentReport report, DateTimeOffset now)
    {
        if (observation.ConfigGeneration != report.AppliedGeneration || observation.Health != report.Health || observation.ReportedAt > now || now - observation.ReportedAt > ReportFreshness)
            observation.StableSince = now;
        observation.ConfigGeneration = report.AppliedGeneration;
        observation.Health = report.Health;
        observation.ReportedAt = now;
        observation.Version++;
        observation.ReportJson = JsonSerializer.Serialize(report, Json);
    }
    internal static string Health(ClusterNodeObservation? observation, long generation, DateTimeOffset now)
    {
        if (observation is null || observation.ConfigGeneration != generation || observation.ReportedAt > now || now - observation.ReportedAt > ReportFreshness) return "Unknown";
        var stable = now - observation.StableSince;
        if (observation.Health == "Healthy" && stable >= HealthyWindow) return "Healthy";
        if (observation.Health == "Unhealthy" && stable >= UnhealthyWindow) return "Unhealthy";
        return "Unknown";
    }
    internal static string DatabaseHealth(ClusterDatabaseObservation? observation, DateTimeOffset now)
    {
        if (observation is null || observation.ReportedAt > now || now - observation.ReportedAt > ReportFreshness) return "Unknown";
        var report = JsonSerializer.Deserialize<DatabaseReport>(observation.ReportJson, Json);
        if (report is null || report.Error is not null || !report.Primary || report.NodeCount != 3 || report.Channels is null || report.Channels.Length != 2) return "Unhealthy";
        return report.Channels.All(x => x.Status == "replicating") ? "Healthy" : "Unhealthy";
    }
}
