using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using TaskForge.Observability.Api.Services.Cluster;
using Xunit;

namespace TaskForge.Observability.Api.Tests;

public sealed class ComputeAdmissionTests
{
    private const string Cluster = "1dc4db4a-86bb-4515-b35a-daeac11771c4";
    private const string Uid = "fcccebb4-f820-4cc7-a510-eaa3f1cd0a81";
    private const string Ip = "10.52.0.25";
    private static readonly ClusterNodeConfig Desired = new("fedora", false, true, false, true, false, 1, null, "", 1);

    private sealed class Inventory(string app) : HttpMessageHandler, IHttpClientFactory
    {
        public readonly JsonNode Node = JsonSerializer.SerializeToNode(new {
            metadata = new { name = "fedora", labels = new Dictionary<string, string>{
                ["taskforge.io/cluster-id"] = Cluster, ["taskforge.io/member"] = "true", ["taskforge.io/compute"] = "true" } },
            spec = new { }, status = new { conditions = Conditions() }
        })!;
        public readonly JsonNode Pod = JsonSerializer.SerializeToNode(new {
            metadata = new { name = app + "--fedora-abc", uid = Uid, labels = Labels(app) },
            spec = new { nodeName = "fedora" }, status = new { phase = "Running", podIP = Ip, conditions = Conditions() }
        })!;
        public readonly JsonNode Deployment = JsonSerializer.SerializeToNode(new {
            metadata = new { name = app + "--fedora", labels = Labels(app), generation = 9 },
            spec = new { replicas = 1, template = new { metadata = new { labels = Labels(app) } } },
            status = new { observedGeneration = 8, readyReplicas = 1 }
        })!;
        private static Dictionary<string, string> Labels(string workload) => new() {
            ["app"] = workload, ["taskforge.io/node"] = "fedora", ["taskforge.io/workload"] = workload + "--fedora",
            ["taskforge.io/component"] = workload };
        private static object[] Conditions() => [new { type = "Ready", status = "True" }];
        public bool MissingNode;
        public bool MissingPod;
        internal WorkerAccess Access => new(app, app == "sql-worker" ? "sql-" + Uid :
            "fedora/" + app + "--fedora-abc/" + Guid.Parse(Uid).ToString("N"), Ip);
        public HttpClient CreateClient(string name) => new(this, false) { BaseAddress = new Uri("https://kubernetes.default.svc/") };
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/api/v1/namespaces/tf/pods")
            {
                Assert.Contains("fieldSelector=status.podIP=" + Ip, Uri.UnescapeDataString(req.RequestUri.Query));
                return Task.FromResult(Reply(new { items = MissingPod ? Array.Empty<JsonNode>() : new[] { Pod } }));
            }
            if (path == "/api/v1/nodes/fedora" && !MissingNode) return Task.FromResult(Reply(Node));
            if (path == "/apis/apps/v1/namespaces/tf/deployments/" + app + "--fedora") return Task.FromResult(Reply(Deployment));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
        private static HttpResponseMessage Reply(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
        internal Task<bool> Allowed(WorkerAccess? access = null, ClusterNodeConfig? desired = null)
        {
            var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
                ["KubernetesTelemetry:Namespace"] = "tf", ["KubernetesTelemetry:DatabaseNamespace"] = "tf-db",
                ["KubernetesTelemetry:ClusterId"] = Cluster }).Build();
            var service = new KubernetesClusterService(this, NullLogger<KubernetesClusterService>.Instance,
                cfg, _ => Task.FromResult("test-token"));
            return service.CanAcceptWorkAsync(access ?? Access, [desired ?? Desired], CancellationToken.None);
        }
    }

    [Theory]
    [InlineData("execution-worker")]
    [InlineData("sql-worker")]
    public async Task OnlyAssignedLiveWorkersMayClaim(string name)
    {
        using var api = new Inventory(name);
        Assert.True(await api.Allowed());
        Assert.False(await api.Allowed(api.Access with { WorkerId = "sql-" + Guid.NewGuid() }));
        Assert.False(await api.Allowed(desired: Desired with { Id = "other" }));
        Assert.False(await api.Allowed(desired: Desired with { Enabled = false }));
        Assert.False(await api.Allowed(desired: Desired with { Compute = false }));
        Assert.False(await api.Allowed(desired: Desired with { Draining = true }));
        Assert.False(await api.Allowed(desired: Desired with { ComputeReplicas = new() { [name] = 0 } }));
        api.MissingPod = true;
        Assert.False(await api.Allowed());
        api.MissingPod = false;
        api.MissingNode = true;
        Assert.False(await api.Allowed());
        api.MissingNode = false;
        api.Node["spec"]!["unschedulable"] = true;
        Assert.False(await api.Allowed());
        api.Node["spec"]!["unschedulable"] = false;
        api.Node["status"]!["conditions"]![0]!["status"] = "Unknown";
        Assert.False(await api.Allowed());
        api.Node["status"]!["conditions"]![0]!["status"] = "True";
        api.Deployment["spec"]!["replicas"] = 0;
        Assert.False(await api.Allowed());
        api.Deployment["spec"]!["replicas"] = 1;
        api.Pod["status"]!["conditions"]![0]!["status"] = "False";
        Assert.False(await api.Allowed());
        Assert.True(await api.Allowed(api.Access with { Subscribe = true }));
        api.Pod["status"]!["conditions"]![0]!["status"] = "True";
        api.Pod["metadata"]!["deletionTimestamp"] = "2026-12-31T02:00:00Z";
        Assert.False(await api.Allowed());
        Assert.False(await api.Allowed(api.Access with { Subscribe = true }));
    }

    [Theory]
    [InlineData("sql-worker")]
    [InlineData("sql-mysql")]
    [InlineData("sql-postgres")]
    public void SnapshotShowsUnobservedDeploymentAndPodOwner(string name)
    {
        using var api = new Inventory(name);
        var workload = KubernetesClusterService.ParseWorkload(JsonSerializer.SerializeToElement(api.Deployment), "Deployment");
        Assert.False(workload.Current);
        Assert.Equal("fedora", workload.NodeId);
        Assert.Equal(name, workload.ComputeBase);
        Assert.Equal(workload.Name, KubernetesClusterService.ParsePod(JsonSerializer.SerializeToElement(api.Pod)).WorkloadName);
        api.Deployment["status"]!["observedGeneration"] = 9;
        Assert.True(KubernetesClusterService.ParseWorkload(JsonSerializer.SerializeToElement(api.Deployment), "Deployment").Current);
    }
}
