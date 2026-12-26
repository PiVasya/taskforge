using System.Net;
using System.Security.Claims;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TaskForge.Observability.Api.Endpoints;
using TaskForge.Observability.Api.Services.Cluster;
using Xunit;

namespace TaskForge.Observability.Api.Tests;

public sealed class SystemStatusEndpointTests
{
    [Theory]
    [InlineData(null, HttpStatusCode.Forbidden, HttpStatusCode.Forbidden)]
    [InlineData("Admin", HttpStatusCode.Forbidden, HttpStatusCode.Forbidden)]
    [InlineData("SuperAdmin", HttpStatusCode.ServiceUnavailable, HttpStatusCode.NotFound)]
    public async Task Kubernetes_logs_require_super_admin(string? role, HttpStatusCode archiveStatus, HttpStatusCode containerStatus)
    {
        await using var fixture = await Fixture.StartAsync(true, role);
        using var archive = await fixture.Client.GetAsync("/api/admin/cluster/kubernetes/logs/download");
        using var container = await fixture.Client.GetAsync("/api/admin/cluster/kubernetes/namespaces/default/pods/BAD/containers/app/logs?previous=true");
        Assert.Equal(archiveStatus, archive.StatusCode);
        Assert.Equal(containerStatus, container.StatusCode);
        Assert.True(archive.Headers.CacheControl?.NoStore);
        Assert.True(container.Headers.CacheControl?.NoStore);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public async Task Missing_or_disabled_Kubernetes_reports_unavailable_without_legacy_fallback(bool? enabled)
    {
        await using var fixture = await Fixture.StartAsync(enabled);
        foreach (var path in new[]
        {
            "/api/admin/cluster",
            "/api/admin/system-status",
            "/api/admin/cluster/update/0123456789abcdef0123456789abcdef",
            "/api/admin/cluster/kubernetes/logs/download"
        })
        {
            using var response = await fixture.Client.GetAsync(path);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("kubernetes", json.RootElement.GetProperty("mode").GetString());
            Assert.Equal("KUBERNETES_TELEMETRY_DISABLED", json.RootElement.GetProperty("code").GetString());
        }
        using var health = await fixture.Client.GetAsync("/api/system-status");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Legacy_control_routes_are_absent_in_every_configuration(bool? enabled)
    {
        await using var fixture = await Fixture.StartAsync(enabled);
        foreach (var (method, path) in new[]
        {
            (HttpMethod.Post, "/api/admin/cluster/primary"),
            (HttpMethod.Post, "/api/admin/cluster/logs/cleanup"),
            (HttpMethod.Post, "/api/admin/cluster/diagnostics"),
            (HttpMethod.Get, "/api/admin/cluster/diagnostics/archives"),
            (HttpMethod.Get, "/api/admin/cluster/diagnostics/archives/old-archive/download"),
            (HttpMethod.Get, "/api/admin/cluster/diagnostics/old-node/old-job"),
            (HttpMethod.Get, "/api/admin/cluster/diagnostics/old-node/old-job/download")
        })
        {
            using var request = new HttpRequestMessage(method, path);
            using var response = await fixture.Client.SendAsync(request);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
    }

    // Exercise production endpoint registration over real loopback HTTP. The
    // normal auth middleware has its own tests; no database, Kubernetes token,
    // legacy service endpoint or live credentials are used by this fixture.
    private sealed class Fixture(WebApplication app, HttpClient client) : IAsyncDisposable
    {
        public HttpClient Client { get; } = client;

        public static async Task<Fixture> StartAsync(bool? enabled, string? role = null)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["KubernetesTelemetry:Enabled"] = enabled?.ToString(),
                // Old configuration must not revive the removed controllers.
                ["ClusterTelemetry:AgentUrls"] = "http://legacy.invalid:9090",
                ["ClusterTelemetry:LocalTelemetryPath"] = "/not-a-real-telemetry-file"
            });
            builder.Services.AddHttpClient();
            if (enabled == true) builder.Services.AddSingleton<KubernetesClusterService>();
            var app = builder.Build();
            if (role is not null)
            {
                // Stand in for the authenticated principal installed by the production middleware.
                var setVerified = typeof(TaskForgeRequestSecurity).GetMethod("SetVerifiedUser", BindingFlags.NonPublic | BindingFlags.Static)!;
                app.Use(async (context, next) =>
                {
                    var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, role)], "test"));
                    setVerified.Invoke(null, [context, principal]);
                    await next();
                });
            }
            app.MapSystemStatusEndpoints();
            try
            {
                await app.StartAsync();
                return new Fixture(app, new HttpClient { BaseAddress = new Uri(app.Urls.Single()), Timeout = TimeSpan.FromSeconds(5) });
            }
            catch
            {
                await app.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }
}
