using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using TaskForge.Execution.Api.Services.Compute;
using Xunit;

namespace TaskForge.Execution.Api.Tests;

public sealed class SqlBrokerStatusTests
{
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(respond(request));
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static IConfiguration Config() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["RabbitMq:ManagementUrl"] = "http://broker.test:15672",
        ["RabbitMq:VirtualHost"] = "/",
        ["RabbitMq:UserName"] = "test",
        ["RabbitMq:Password"] = "test-only"
    }).Build();

    [Fact]
    public async Task ReportsUniqueSubscribedSqlTargetsFromConsumerList()
    {
        var first = new string('a', 64);
        var second = new string('b', 64);
        var body = JsonSerializer.Serialize(new object[]
        {
            new { queue = new { name = ComputeDispatch.SqlPrefix + first } },
            new { queue = new { name = ComputeDispatch.SqlPrefix + first } },
            new { queue = new { name = ComputeDispatch.SqlPrefix + second } },
            new { queue = new { name = ComputeDispatch.SqlPrefix + "invalid" } },
            new { queue = new { name = ComputeDispatch.CodeQueue } }
        });
        var handler = new Handler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/api/consumers/%2F", request.RequestUri!.AbsolutePath);
            Assert.Equal("Basic", request.Headers.Authorization?.Scheme);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        });
        var result = await SqlBrokerStatus.Targets(new Factory(handler), Config(), CancellationToken.None);
        Assert.NotNull(result);
        Assert.Equal(new[] { first, second }, result);
    }

    [Fact]
    public async Task BrokerFailureReturnsUnknownRatherThanClaimingNoConsumers()
    {
        var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        Assert.Null(await SqlBrokerStatus.Targets(new Factory(handler), Config(), CancellationToken.None));
    }
}
