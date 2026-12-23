using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using TaskForge.Observability.Api.Services.Cluster;
using Xunit;

namespace TaskForge.Observability.Api.Tests;

public sealed class KubernetesRolloutTests
{
    [Fact]
    public async Task FakeClusterRolloutWaitsForEachWorkloadAndReusesTheActiveUpdate()
    {
        var fake = new FakeKubernetesApi();
        var factory = new FakeClientFactory(fake);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["KubernetesTelemetry:Namespace"] = "taskforge-v2",
            ["KubernetesTelemetry:DatabaseNamespace"] = "taskforge-v2-db",
            ["KubernetesTelemetry:ClusterName"] = "test-cluster"
        }).Build();
        var service = new KubernetesClusterService(factory, NullLogger<KubernetesClusterService>.Instance,
            configuration, _ => Task.FromResult("fake-token"));

        var first = await service.StartApplicationRolloutAsync(CancellationToken.None);
        var duplicate = await service.StartApplicationRolloutAsync(CancellationToken.None);

        Assert.Equal("running", first.Phase);
        Assert.Equal(first.UpdateId, duplicate.UpdateId);
        Assert.Equal(2, first.WorkloadCount);

        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        KubernetesClusterService.RolloutView? result = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            result = await service.ReadApplicationRolloutAsync(first.UpdateId, CancellationToken.None);
            if (result?.Phase != "running") break;
            await Task.Delay(100);
        }

        Assert.NotNull(result);
        Assert.Equal("succeeded", result.Phase);
        Assert.Equal(2, result.Completed);
        Assert.Equal(new[] { "api-a", "api-b" }, fake.RolloutOrder);
        Assert.DoesNotContain("observability-api", fake.RolloutOrder);
        Assert.Equal(2, fake.RolloutCount);
    }

    private sealed class FakeClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false)
        {
            BaseAddress = new Uri("https://kubernetes.default.svc/")
        };
    }

    private sealed class FakeKubernetesApi : HttpMessageHandler
    {
        private readonly object gate = new();
        private readonly Dictionary<string, JsonObject> objects = new(StringComparer.Ordinal)
        {
            ["deployments/api-a"] = Deployment("api-a"),
            ["deployments/api-b"] = Deployment("api-b"),
            ["daemonsets/observability-api"] = DaemonSet("observability-api")
        };
        private readonly List<string> rolloutOrder = [];

        internal string[] RolloutOrder { get { lock (gate) return rolloutOrder.ToArray(); } }
        internal int RolloutCount { get { lock (gate) return rolloutOrder.Count; } }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var resource = request.Method == HttpMethod.Get && request.RequestUri.Query.Length > 0 ? segments[^1] : segments[^2];
            var name = segments[^1];
            if (request.Method == HttpMethod.Get && request.RequestUri.Query.Length > 0)
            {
                lock (gate)
                {
                    var prefix = $"{resource}/";
                    var items = objects.Where(x => x.Key.StartsWith(prefix, StringComparison.Ordinal))
                        .Select(x => x.Value.DeepClone()).ToArray();
                    return Json(new { items });
                }
            }

            var key = $"{resource}/{name}";
            if (request.Method == HttpMethod.Get)
            {
                lock (gate)
                {
                    if (!objects.TryGetValue(key, out var item)) return new HttpResponseMessage(HttpStatusCode.NotFound);
                    if (item["pendingReady"]?.GetValue<bool>() == true)
                    {
                        var reads = item["pendingReads"]?.GetValue<int>() ?? 0;
                        item["pendingReads"] = reads + 1;
                        if (reads > 0)
                        {
                            var generation = item["metadata"]!["generation"]!.GetValue<int>();
                            item["status"]!["observedGeneration"] = generation;
                            if (resource == "deployments")
                            {
                                item["status"]!["updatedReplicas"] = 1;
                                item["status"]!["readyReplicas"] = 1;
                                item["status"]!["availableReplicas"] = 1;
                            }
                            item["pendingReady"] = false;
                        }
                    }
                    return Json(item.DeepClone());
                }
            }

            if (request.Method == HttpMethod.Patch)
            {
                var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                lock (gate)
                {
                    if (!objects.TryGetValue(key, out var item)) return new HttpResponseMessage(HttpStatusCode.NotFound);
                    if (request.Content.Headers.ContentType?.MediaType == "application/json-patch+json")
                    {
                        var operations = JsonNode.Parse(body)!.AsArray();
                        var expected = operations[0]!["value"]!.GetValue<string>();
                        if (item["metadata"]!["resourceVersion"]!.GetValue<string>() != expected)
                            return new HttpResponseMessage(HttpStatusCode.Conflict);
                        item["metadata"]!["annotations"] = operations[1]!["value"]!.DeepClone();
                    }
                    else
                    {
                        var previous = rolloutOrder.LastOrDefault();
                        if (previous is not null)
                        {
                            Assert.True(IsReady(objects[$"deployments/{previous}"]),
                                $"{name} was patched before {previous} became Ready.");
                        }
                        rolloutOrder.Add(name);
                        var patch = JsonNode.Parse(body)!;
                        item["spec"]!["template"]!["metadata"]!["annotations"] ??= new JsonObject();
                        item["spec"]!["template"]!["metadata"]!["annotations"]!["taskforge.io/rollout-requested"] =
                            patch["spec"]!["template"]!["metadata"]!["annotations"]!["taskforge.io/rollout-requested"]!.GetValue<string>();
                        var generation = item["metadata"]!["generation"]!.GetValue<int>() + 1;
                        item["metadata"]!["generation"] = generation;
                        item["status"]!["updatedReplicas"] = 0;
                        item["status"]!["readyReplicas"] = 0;
                        item["status"]!["availableReplicas"] = 0;
                        item["pendingReady"] = true;
                        item["pendingReads"] = 0;
                    }
                    var resourceVersion = long.Parse(item["metadata"]!["resourceVersion"]!.GetValue<string>()) + 1;
                    item["metadata"]!["resourceVersion"] = resourceVersion.ToString();
                    return Json(item.DeepClone());
                }
            }

            return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
        }

        private static bool IsReady(JsonObject item) =>
            (item["status"]!["observedGeneration"]?.GetValue<int>() ?? 0) >= item["metadata"]!["generation"]!.GetValue<int>() &&
            (item["status"]!["readyReplicas"]?.GetValue<int>() ?? 0) >= 1;

        private static JsonObject Deployment(string name) => new()
        {
            ["apiVersion"] = "apps/v1",
            ["kind"] = "Deployment",
            ["metadata"] = new JsonObject
            {
                ["namespace"] = "taskforge-v2",
                ["name"] = name,
                ["resourceVersion"] = "1",
                ["generation"] = 1,
                ["labels"] = new JsonObject { ["taskforge.io/cluster"] = "test-cluster" },
                ["annotations"] = new JsonObject()
            },
            ["spec"] = new JsonObject
            {
                ["replicas"] = 1,
                ["template"] = new JsonObject { ["metadata"] = new JsonObject { ["annotations"] = new JsonObject() } }
            },
            ["status"] = new JsonObject
            {
                ["observedGeneration"] = 1,
                ["updatedReplicas"] = 1,
                ["readyReplicas"] = 1,
                ["availableReplicas"] = 1
            }
        };

        private static JsonObject DaemonSet(string name) => new()
        {
            ["apiVersion"] = "apps/v1",
            ["kind"] = "DaemonSet",
            ["metadata"] = new JsonObject
            {
                ["namespace"] = "taskforge-v2",
                ["name"] = name,
                ["resourceVersion"] = "1",
                ["generation"] = 1,
                ["labels"] = new JsonObject { ["taskforge.io/cluster"] = "test-cluster" }
            },
            ["spec"] = new JsonObject { ["template"] = new JsonObject { ["metadata"] = new JsonObject() } },
            ["status"] = new JsonObject
            {
                ["observedGeneration"] = 1,
                ["desiredNumberScheduled"] = 1,
                ["updatedNumberScheduled"] = 1,
                ["numberReady"] = 1,
                ["numberAvailable"] = 1
            }
        };

        private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
        };
    }
}
