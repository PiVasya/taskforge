using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using TaskForge.Observability.Api.Services.Cluster;
using Xunit;

namespace TaskForge.Observability.Api.Tests;

public sealed class MigrationPlanningTests
{
    private static readonly string[] Services = ["identity-api", "education-api", "tasks-api", "solutions-api", "execution-api", "ai-api", "support-api", "minecraft-api", "files-api", "notifications-api", "observability-api"];
    private const string OldSha = "1111111111111111111111111111111111111111";
    private const string NewSha = "2222222222222222222222222222222222222222";
    private static readonly string OldFingerprint = new('a', 64);
    private static readonly string NewFingerprint = new('b', 64);

    [Fact]
    public void UpdaterReceivesClusterIdentityAndMigrationFingerprints()
    {
        using var observer = JsonDocument.Parse("""{"spec":{"template":{"metadata":{},"spec":{"containers":[{"name":"observability-api","image":"old"}],"volumes":[{"name":"kube-api-access","emptyDir":{}}]}}}}""");
        var fake = new FakeApi();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            ["KubernetesTelemetry:Namespace"] = "taskforge-v2", ["KubernetesTelemetry:DatabaseNamespace"] = "taskforge-v2-db",
            ["KubernetesTelemetry:ClusterName"] = "taskforge", ["KubernetesTelemetry:ClusterId"] = "1dc4db4a-86bb-4515-b35a-daeac11771c4" }).Build();
        var api = new KubernetesClusterService(new Factory(fake), NullLogger<KubernetesClusterService>.Instance, config, _ => Task.FromResult("test-token"));
        var images = Services.ToDictionary(name => name, name => $"ghcr.io/pivasya/taskforge-k3s-lab/{name}:{NewSha}");
        var hashes = Services.ToDictionary(name => name, _ => OldFingerprint);
        var now = DateTimeOffset.UtcNow;
        var release = new KubernetesClusterService.ClusterImageRelease(1, "PiVasya/taskforge", "cluster-v2", NewSha, "1", now, images, hashes);
        var state = new KubernetesClusterService.ClusterUpdateState("1234567890abcdef1234567890abcdef", NewSha, "running", 0, 0, null, null, null, now, now);
        var job = api.BuildReleaseUpdateJob(observer.RootElement, release, state, "taskforge-cluster-update-test");
        var env = job["spec"]!["template"]!["spec"]!["containers"]![0]!["env"]!.AsArray();
        Assert.Equal("1dc4db4a-86bb-4515-b35a-daeac11771c4", env.Single(x => x!["name"]!.GetValue<string>() == "KubernetesTelemetry__ClusterId")!["value"]!.GetValue<string>());
        var encoded = env.Single(x => x!["name"]!.GetValue<string>() == "TASKFORGE_RELEASE_MANIFEST_B64")!["value"]!.GetValue<string>();
        using var manifest = JsonDocument.Parse(Convert.FromBase64String(encoded));
        Assert.Equal(OldFingerprint, manifest.RootElement.GetProperty("migrationFingerprints").GetProperty("identity-api").GetString());
    }

    [Fact]
    public async Task OnlyChangedOrUnprovenMigrationsRunAndSuccessfulEvidenceBecomesDurable()
    {
        var fake = new FakeApi();
        var service = Service(fake);
        var images = Services.ToDictionary(name => name, name => $"ghcr.io/pivasya/taskforge-k3s-lab/{name}:{NewSha}");
        var fingerprints = Services.ToDictionary(name => name, _ => OldFingerprint);
        fingerprints["education-api"] = NewFingerprint;

        var plans = await service.FindChangedMigrationJobsAsync(new(1, "PiVasya/taskforge", "cluster-v2", NewSha,
            "1", DateTimeOffset.UtcNow, images, fingerprints), "1234567890abcdef1234567890abcdef", CancellationToken.None);

        Assert.Equal(new[] { "education-api", "tasks-api" }, plans.Select(x => x.Service).Order().ToArray());
        Assert.All(plans, p => Assert.Equal(fingerprints[p.Service], p.Fingerprint));
        Assert.Equal(8, fake.Checkpoints.Count);
        Assert.DoesNotContain("support-api", fake.Checkpoints); // already checkpointed
        Assert.DoesNotContain("tasks-api", fake.Checkpoints); // its Job failed
        Assert.All(fake.CheckpointBodies, body => Assert.Contains(OldFingerprint, body));
    }

    [Fact]
    public async Task MissingMigrationTemplateStopsBeforeAnyCheckpoint()
    {
        var fake = new FakeApi { Omit = "identity-api" };
        var images = Services.ToDictionary(name => name, name => $"ghcr.io/pivasya/taskforge-k3s-lab/{name}:{NewSha}");
        var hashes = Services.ToDictionary(name => name, _ => OldFingerprint);
        await Assert.ThrowsAsync<KubernetesClusterService.RolloutConflictException>(() => Service(fake).FindChangedMigrationJobsAsync(
            new(1, "PiVasya/taskforge", "cluster-v2", NewSha, "1", DateTimeOffset.UtcNow, images, hashes),
            "1234567890abcdef1234567890abcdef", CancellationToken.None));
        Assert.Empty(fake.Checkpoints);
    }

    private static KubernetesClusterService Service(HttpMessageHandler handler) => new(new Factory(handler),
        NullLogger<KubernetesClusterService>.Instance,
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            ["KubernetesTelemetry:Namespace"] = "taskforge-v2", ["KubernetesTelemetry:DatabaseNamespace"] = "taskforge-v2-db",
            ["KubernetesTelemetry:ClusterName"] = "taskforge" }).Build(), _ => Task.FromResult("test-token"));

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, false) { BaseAddress = new Uri("https://kubernetes.default.svc/") };
    }

    private sealed class FakeApi : HttpMessageHandler
    {
        internal string? Omit { get; init; }
        internal List<string> Checkpoints { get; } = [];
        internal List<string> CheckpointBodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/jobs"))
            {
                var jobs = Services.Where(name => name != Omit).Select(name => new {
                    metadata = new { name = $"migrate-{name}-old", creationTimestamp = "2026-01-01T00:00:00Z",
                        labels = new Dictionary<string, string> { ["app"] = name, ["taskforge.io/cluster"] = "taskforge" },
                        annotations = name == "files-api" ? new Dictionary<string, string>() : new Dictionary<string, string> { ["taskforge.io/migration-fingerprint"] = OldFingerprint } },
                    spec = new { template = new { metadata = new { labels = new Dictionary<string, string> { ["taskforge.io/role"] = "migration" } },
                        spec = new { containers = new[] { new { name, image = $"ghcr.io/pivasya/taskforge-k3s-lab/{name}:{(name == "files-api" ? NewSha : OldSha)}" } } } } },
                    status = new { conditions = new[] { new { type = name == "tasks-api" ? "Failed" : "Complete", status = "True" } } }
                });
                return Reply(new { items = jobs, metadata = new { } });
            }
            var service = path.Split('/').Last();
            if (request.Method == HttpMethod.Get && path.Contains("/daemonsets/"))
                return Reply(new { metadata = new { name = service, resourceVersion = "10",
                    labels = new Dictionary<string, string> { ["taskforge.io/cluster"] = "taskforge" },
                    annotations = service == "support-api" ? new Dictionary<string, string> { ["taskforge.io/migration-fingerprint"] = OldFingerprint } : new() } });
            if (request.Method == HttpMethod.Patch && path.Contains("/daemonsets/"))
            {
                Checkpoints.Add(service);
                CheckpointBodies.Add(await request.Content!.ReadAsStringAsync(ct));
                return Reply(new JsonObject());
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
        private static HttpResponseMessage Reply(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
