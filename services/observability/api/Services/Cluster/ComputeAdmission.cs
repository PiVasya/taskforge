using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TaskForge.Observability.Api.Services.Cluster;

internal sealed record WorkerAccess(string Workload, string WorkerId, string PodIp, bool Subscribe = false);

internal sealed partial class KubernetesClusterService
{
    internal static string ComputeName(string workload, string node)
    {
        var name = workload + "--" + node;
        return name.Length <= 63 ? name : workload + "--" +
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(node)))[..12];
    }

    // Only the execution API supplies the socket peer. Never rely on the display
    // code, a forwarded address, or a worker's self-reported node alone.
    internal async Task<bool> CanAcceptWorkAsync(WorkerAccess access, IReadOnlyList<ClusterNodeConfig> registry, CancellationToken ct)
    {
        if (access.Workload is not ("sql-worker" or "execution-worker") ||
            !IPAddress.TryParse(access.PodIp, out var address) || address.ToString() != access.PodIp ||
            string.IsNullOrEmpty(access.WorkerId) || access.WorkerId.Length > 160 || string.IsNullOrEmpty(_clusterId)) return false;
        var ns = Uri.EscapeDataString(_namespaces[0]);
        var pods = await ListAsync($"api/v1/namespaces/{ns}/pods", ct, "status.podIP=" + access.PodIp);
        if (pods.Length != 1) return false;
        var pod = pods[0];
        var nodeId = Text(Field(pod, "spec"), "nodeName");
        if (!ClusterControlModel.ValidId(nodeId)) return false;
        var desired = registry.SingleOrDefault(x => x.Id == nodeId);
        // Before the first control-plane registration the rendered K3s resources
        // are authoritative. Once populated, a missing member is never eligible.
        if (registry.Count > 0 && !WantsWork(desired, access.Workload)) return false;
        var name = ComputeName(access.Workload, nodeId!);
        var node = GetObjectAsync("api/v1/nodes/" + Uri.EscapeDataString(nodeId!), ct);
        var deployment = GetObjectAsync($"apis/apps/v1/namespaces/{ns}/deployments/{name}", ct);
        try { await Task.WhenAll(node, deployment); }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return false; }
        return IsLiveWorker(access, _clusterId, pod, await node, await deployment);
    }

    internal static bool WantsWork(ClusterNodeConfig? desired, string workload) =>
        desired is { Enabled: true, Compute: true, Draining: false } &&
        (desired.ComputeReplicas?.GetValueOrDefault(workload, 1) ?? 1) > 0;

    internal static bool IsLiveWorker(WorkerAccess access, string clusterId, JsonElement pod, JsonElement node, JsonElement deployment)
    {
        var meta = Field(pod, "metadata");
        var labels = Field(meta, "labels");
        var status = Field(pod, "status");
        var host = Field(node, "metadata");
        var nodeId = Text(host, "name");
        var roles = Field(host, "labels");
        var spec = Field(deployment, "spec");
        var owner = Field(deployment, "metadata");
        var template = Field(Field(Field(spec, "template"), "metadata"), "labels");
        if (string.IsNullOrEmpty(nodeId) || Text(Field(pod, "spec"), "nodeName") != nodeId ||
            Text(roles, "taskforge.io/cluster-id") != clusterId || Text(roles, "taskforge.io/member") != "true" ||
            Text(roles, "taskforge.io/compute") != "true" || Bool(Field(node, "spec"), "unschedulable") ||
            !Condition(Field(node, "status"), "Ready") || Text(host, "deletionTimestamp") != null ||
            Text(meta, "deletionTimestamp") != null || Text(owner, "deletionTimestamp") != null ||
            Text(status, "phase") != "Running" || Text(status, "podIP") != access.PodIp ||
            (!access.Subscribe && !Condition(status, "Ready")) || Int(spec, "replicas") <= 0 ||
            Text(labels, "app") != access.Workload || Text(labels, "taskforge.io/node") != nodeId ||
            Text(Field(owner, "labels"), "taskforge.io/node") != nodeId ||
            Text(template, "taskforge.io/node") != nodeId || Text(template, "app") != access.Workload)
            return false;
        var name = ComputeName(access.Workload, nodeId);
        if (Text(owner, "name") != name || Text(labels, "taskforge.io/workload") != name) return false;
        var uid = Text(meta, "uid");
        if (!Guid.TryParseExact(uid, "D", out _)) return false;
        if (access.Workload == "sql-worker") return access.WorkerId == "sql-" + uid;
        var podName = Text(meta, "name");
        if (access.Workload != "execution-worker" || string.IsNullOrEmpty(podName)) return false;
        var parts = access.WorkerId.Split('/');
        return parts.Length == 3 && parts[0] == (nodeId.Length <= 32 ? nodeId : "unlabeled") &&
            parts[1] == podName[..Math.Min(40, podName.Length)] && Guid.TryParseExact(parts[2], "N", out _);
    }
}
