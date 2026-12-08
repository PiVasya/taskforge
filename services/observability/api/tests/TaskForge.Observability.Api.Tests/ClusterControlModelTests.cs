using TaskForge.Observability.Api.Domain;
using TaskForge.Observability.Api.Services.Cluster;
using Xunit;

namespace TaskForge.Observability.Api.Tests;

public sealed class ClusterControlModelTests
{
    private static AgentReport Report(string health) => new(health, true, health == "Healthy", new(), new(), []);

    [Fact]
    public void ReadinessRequiresContinuousFreshEvidenceAndCurrentConfiguration()
    {
        var now = DateTimeOffset.UtcNow;
        var row = new ClusterNodeObservation { NodeId = "a" };
        ClusterControlModel.Record(row, Report("Healthy"), 1, now);
        Assert.Equal("Unknown", ClusterControlModel.Health(row, 1, now));
        ClusterControlModel.Record(row, Report("Healthy"), 1, now.AddSeconds(30));
        ClusterControlModel.Record(row, Report("Healthy"), 1, now.AddSeconds(60));
        Assert.Equal("Healthy", ClusterControlModel.Health(row, 1, now.AddSeconds(60)));
        Assert.Equal("Unknown", ClusterControlModel.Health(row, 2, now.AddSeconds(60)));
        Assert.Equal("Unknown", ClusterControlModel.Health(row, 1, now.AddSeconds(106)));
        ClusterControlModel.Record(row, Report("Unhealthy"), 1, now.AddSeconds(65));
        Assert.Equal("Unknown", ClusterControlModel.Health(row, 1, now.AddSeconds(65)));
        ClusterControlModel.Record(row, Report("Unhealthy"), 1, now.AddSeconds(80));
        Assert.Equal("Unhealthy", ClusterControlModel.Health(row, 1, now.AddSeconds(80)));
        ClusterControlModel.Record(row, Report("Healthy"), 2, now.AddSeconds(81));
        Assert.Equal("Unknown", ClusterControlModel.Health(row, 2, now.AddSeconds(81)));
    }

    [Fact]
    public void NodeCredentialsAreDistinctAndOriginsCannotBeShared()
    {
        var token = ClusterControlModel.NewToken();
        var a = new ClusterNodeConfig("a", true, true, true, true, false, 1, "192.0.2.1", ClusterControlModel.HashToken(token), 1);
        Assert.True(ClusterControlModel.Authenticated(a, token));
        Assert.False(ClusterControlModel.Authenticated(a, ClusterControlModel.NewToken()));
        var config = new ClusterNodeUpdate(1, true, true, false, true, false, 2, "192.0.2.1");
        Assert.False(ClusterControlModel.ValidNode("b", config, [a]));
        Assert.False(ClusterControlModel.ValidNode("b", config with { OriginIp = "10.0.0.1" }, [a]));
        Assert.True(ClusterControlModel.ValidNode("b", config with { OriginIp = "192.0.2.2" }, [a]));
        Assert.True(ClusterControlModel.ValidNode("b", config with { FullApi = false, OriginIp = null }, [a]));
    }
}
