using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using TaskForge.Observability.Api.Services.Cluster;
using Xunit;

namespace TaskForge.Observability.Api.Tests;

public sealed class NodeRolePreservationTests
{
    [Fact]
    public async Task EnablingFullApiDoesNotChangeExistingWorkerReplicas()
    {
        var fake = new FakeApi();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            ["KubernetesTelemetry:Namespace"] = "taskforge-v2",
            ["KubernetesTelemetry:DatabaseNamespace"] = "taskforge-v2-db",
            ["KubernetesTelemetry:ClusterId"] = "1dc4db4a-86bb-4515-b35a-daeac11771c4" }).Build();
        var service = new KubernetesClusterService(new Factory(fake), NullLogger<KubernetesClusterService>.Instance,
            configuration, _ => Task.FromResult("test-token"));

        await service.ApplyClusterNodeRolesAsync("taskforge-244", true, true, true, false, null, CancellationToken.None);

        Assert.Equal(1, fake.NodePatches);
        Assert.Empty(fake.WorkerRequests);
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, false) { BaseAddress = new Uri("https://kubernetes.default.svc/") };
    }
    private sealed class FakeApi : HttpMessageHandler
    {
        internal int NodePatches { get; private set; }
        internal List<string> WorkerRequests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("/deployments/")) { WorkerRequests.Add(path); return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)); }
            if (path.EndsWith("/nodes") && request.Method == HttpMethod.Get)
                return Task.FromResult(Reply(new { items = new[] { Node() }, metadata = new { } }));
            if (path.EndsWith("/clusters") && request.Method == HttpMethod.Get)
                return Task.FromResult(Reply(new { items = new[] { new { metadata = new { name = "taskforge-pg-taskforge-244" }, spec = new { instances = 1 }, status = new { readyInstances = 1, phase = "Cluster in healthy state" } } }, metadata = new { } }));
            if (path.EndsWith("/nodes/taskforge-244") && request.Method == HttpMethod.Get) return Task.FromResult(Reply(Node()));
            if (path.EndsWith("/nodes/taskforge-244") && request.Method == HttpMethod.Patch) { NodePatches++; return Task.FromResult(Reply(new { })); }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
        private static object Node() => new { metadata = new { name = "taskforge-244", resourceVersion = "10", labels = new Dictionary<string, string> {
            ["taskforge.io/member"] = "true", ["taskforge.io/cluster-id"] = "1dc4db4a-86bb-4515-b35a-daeac11771c4",
            ["taskforge.io/full-api"] = "false", ["taskforge.io/compute"] = "true" } },
            status = new { conditions = new[] { new { type = "Ready", status = "True" } } }, spec = new { } };
        private static HttpResponseMessage Reply(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
