using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TaskForge.Execution.Api.Services.Compute;
using Xunit;

namespace TaskForge.Execution.Api.Tests;

public sealed class WorkerAdmissionTests
{
    private sealed class Probe(int status) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, false);
        public bool Called;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Called = true;
            Assert.Equal("http://observability-api:8080/api/internal/cluster/worker-access", request.RequestUri!.ToString());
            Assert.Equal("test-key", request.Headers.GetValues("X-Internal-Key").Single());
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Assert.Equal("10.52.2.26", json.RootElement.GetProperty("podIp").GetString());
            Assert.False(json.RootElement.GetProperty("subscribe").GetBoolean());
            if (status == 0) throw new HttpRequestException();
            return new HttpResponseMessage((HttpStatusCode)status);
        }
    }

    [Theory]
    [InlineData(204, null)]
    [InlineData(409, 409)]
    [InlineData(404, 503)]
    [InlineData(200, 503)]
    [InlineData(500, 503)]
    [InlineData(0, 503)]
    public async Task OnlyExplicitAdmissionForSocketPeerAllowsClaim(int status, int? expected)
    {
        using var probe = new Probe(status);
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            ["Cluster:MultiNode"] = "true", ["InternalApi:Key"] = "test-key" }).Build();
        using var services = new ServiceCollection().AddSingleton<IConfiguration>(cfg)
            .AddSingleton<IHttpClientFactory>(probe).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:10.52.2.26");
        context.Request.Headers["X-Forwarded-For"] = "10.52.1.96";
        var refusal = await WorkerAdmission.RefusalAsync(context, "execution-worker", "worker", CancellationToken.None);
        Assert.True(probe.Called);
        if (expected is null) Assert.Null(refusal);
        else Assert.Equal(expected, Assert.IsAssignableFrom<IStatusCodeHttpResult>(refusal).StatusCode);
    }
}
