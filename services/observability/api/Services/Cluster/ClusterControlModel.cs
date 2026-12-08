using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TaskForge.Observability.Api.Domain;

namespace TaskForge.Observability.Api.Services.Cluster;

internal sealed record ClusterNodeConfig(string Id, bool FullApi, bool Compute, bool Database, bool Enabled,
    bool Draining, int Priority, string? OriginIp, string AgentTokenHash, long Generation);
internal sealed record ClusterNodeUpdate(long ExpectedRevision, bool FullApi, bool Compute, bool Database,
    bool Enabled, bool Draining, int Priority, string? OriginIp, bool RotateToken = false);
internal sealed record ClusterControllerUpdate(long ExpectedRevision, string ControllerNodeId);
internal sealed record ClusterDnsModeUpdate(long ExpectedRevision, string Mode);
internal sealed record AgentWorkload(string Name, string Namespace, string Kind, string ResourceVersion, int Desired, int Ready, bool Current);
internal sealed record AgentReport(string Health, bool NodeReady, bool FullApiWorkloadsReady,
    Dictionary<string, string>? Capacity, Dictionary<string, string>? Allocatable, AgentWorkload[]? Workloads);

internal static partial class ClusterControlModel
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal static readonly TimeSpan ReportFreshness = TimeSpan.FromSeconds(45);
    internal static readonly TimeSpan HealthyWindow = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan UnhealthyWindow = TimeSpan.FromSeconds(15);
    [GeneratedRegex("^[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?$")]
    private static partial Regex NodeIdRegex();
    [GeneratedRegex("^[a-zA-Z0-9_.-]{1,253}$")]
    private static partial Regex MetadataRegex();
    [GeneratedRegex("^[0-9A-Za-z.+-]{1,32}$")]
    private static partial Regex QuantityRegex();
    internal static bool ValidId(string? value) => value is not null && NodeIdRegex().IsMatch(value);
    internal static List<ClusterNodeConfig> Nodes(ClusterControlState? state) =>
        state is null ? [] : JsonSerializer.Deserialize<List<ClusterNodeConfig>>(state.NodesJson, Json) ?? throw new InvalidOperationException("Invalid cluster registry");
    internal static string HashToken(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    internal static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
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
    internal static bool ValidNode(string id, ClusterNodeUpdate request, IReadOnlyList<ClusterNodeConfig> nodes)
        => ValidId(id) && request.ExpectedRevision >= 0 && request.Priority is >= 0 and <= 10000
            && (request.FullApi || request.Compute || request.Database)
            && (request.FullApi ? ValidOrigin(request.OriginIp) : string.IsNullOrEmpty(request.OriginIp))
            && (!request.FullApi || !nodes.Any(x => x.Id != id && x.OriginIp == request.OriginIp));
    internal static bool ValidReport(AgentReport report)
    {
        if (report.Health is not ("Healthy" or "Unhealthy" or "Unknown")
            || (report.Health == "Healthy" && (!report.NodeReady || !report.FullApiWorkloadsReady))
            || report.Workloads is null || report.Workloads.Length > 256) return false;
        if (!ValidCapacity(report.Capacity) || !ValidCapacity(report.Allocatable)) return false;
        return report.Workloads.All(w => w is not null && ValidMetadata(w.Name) && ValidMetadata(w.Namespace)
            && (w.Kind is "deployments" or "statefulsets") && ValidMetadata(w.ResourceVersion)
            && w.Desired is >= 0 and <= 10000 && w.Ready is >= 0 and <= 10000);
    }
    private static bool ValidMetadata(string? value) => value is not null && MetadataRegex().IsMatch(value);
    private static bool ValidCapacity(Dictionary<string, string>? values) => values is not null && values.Count <= 4
        && values.All(x => (x.Key is "cpu" or "memory" or "ephemeral-storage" or "pods") && x.Value is not null && QuantityRegex().IsMatch(x.Value));
    internal static void Record(ClusterNodeObservation observation, AgentReport report, long generation, DateTimeOffset now)
    {
        if (observation.ConfigGeneration != generation || observation.Health != report.Health || observation.ReportedAt > now || now - observation.ReportedAt > ReportFreshness)
            observation.StableSince = now;
        observation.ConfigGeneration = generation;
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
}
