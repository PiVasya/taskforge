using TaskForge.Observability.Api.Domain;
using TaskForge.Observability.Api.Services.Cluster;
using Xunit;

namespace TaskForge.Observability.Api.Tests;

public sealed class ClusterControlModelTests
{
    private static AgentReport Report(string health, long generation = 1) => new(health, true, health == "Healthy", new(), new(), [],
        AppliedGeneration: generation, FullApiDesired: true);

    [Fact]
    public void ReadinessRequiresContinuousFreshEvidenceAndCurrentConfiguration()
    {
        var now = DateTimeOffset.UtcNow;
        var row = new ClusterNodeObservation { NodeId = "a" };
        ClusterControlModel.Record(row, Report("Healthy"), now);
        Assert.Equal("Unknown", ClusterControlModel.Health(row, 1, now));
        ClusterControlModel.Record(row, Report("Healthy"), now.AddSeconds(30));
        ClusterControlModel.Record(row, Report("Healthy"), now.AddSeconds(60));
        Assert.Equal("Healthy", ClusterControlModel.Health(row, 1, now.AddSeconds(60)));
        Assert.Equal("Unknown", ClusterControlModel.Health(row, 2, now.AddSeconds(60)));
        Assert.Equal("Unknown", ClusterControlModel.Health(row, 1, now.AddSeconds(106)));
        ClusterControlModel.Record(row, Report("Unhealthy"), now.AddSeconds(65));
        Assert.Equal("Unknown", ClusterControlModel.Health(row, 1, now.AddSeconds(65)));
        ClusterControlModel.Record(row, Report("Unhealthy"), now.AddSeconds(80));
        Assert.Equal("Unhealthy", ClusterControlModel.Health(row, 1, now.AddSeconds(80)));
        ClusterControlModel.Record(row, Report("Healthy", 2), now.AddSeconds(81));
        Assert.Equal("Unknown", ClusterControlModel.Health(row, 2, now.AddSeconds(81)));
    }

    [Fact]
    public void TelemetryValidationRejectsNullCollectionsAndOutOfRangeValues()
    {
        var network = new NetworkReport("node-a", "kernel", "10.0.0.1", "10.66.0.1", "wg0", "Status: active",
            [new("[10.0.0.2]:51820", ["10.66.0.2/32"], 123, 100, 200)], DateTimeOffset.UtcNow, null);
        var report = Report("Healthy") with
        {
            Host = new(12.5, 8, 1024, 4096, 100, 1000, 60, 42.5, DateTimeOffset.UtcNow, null),
            Network = network,
            Workloads = [new("sql-worker--node-a", "app", "deployments", "7", 2, 2, true, "sql-worker", true)]
        };
        Assert.True(ClusterControlModel.ValidReport(report));
        Assert.False(ClusterControlModel.ValidReport(report with { Network = network with { WireGuardPeers = [new("endpoint", null!, 0, 0, 0)] } }));
        Assert.False(ClusterControlModel.ValidReport(report with { Host = report.Host! with { CpuPercent = 101 } }));
        Assert.False(ClusterControlModel.ValidReport(report with { Workloads = [report.Workloads[0] with { Base = "not-allowed" }] }));
    }

    [Fact]
    public void DatabaseHealthUsesFreshPrimaryAndBothSpockChannels()
    {
        var now = DateTimeOffset.UtcNow;
        var nodes = new HashSet<string> { "node-a", "node-b", "node-c" };
        var report = new DatabaseReport("node-a", "18.1", "taskforge_k3s_observability", true, 3,
            [new("a-b", "replicating", "node-b", 0.1, 0), new("a-c", "replicating", "node-c", null, null)], now, null);
        var row = new ClusterDatabaseObservation { NodeId = "node-a", ReportedAt = now,
            ReportJson = System.Text.Json.JsonSerializer.Serialize(report, ClusterControlModel.Json) };
        Assert.Equal("Healthy", ClusterControlModel.DatabaseHealth(row, now, nodes));
        Assert.Equal("Unknown", ClusterControlModel.DatabaseHealth(row, now.AddSeconds(46), nodes));
        var pair = report with { NodeCount = 2, Channels = [report.Channels[0]] };
        row.ReportJson = System.Text.Json.JsonSerializer.Serialize(pair, ClusterControlModel.Json);
        Assert.Equal("Healthy", ClusterControlModel.DatabaseHealth(row, now, new HashSet<string> { "node-a", "node-b" }));
        Assert.Equal("Unhealthy", ClusterControlModel.DatabaseHealth(row, now, nodes));
        Assert.Equal("Unhealthy", ClusterControlModel.DatabaseHealth(row, now, new HashSet<string> { "node-a", "node-c" }));
        var duplicate = report with { Channels = [report.Channels[0], report.Channels[0]] };
        row.ReportJson = System.Text.Json.JsonSerializer.Serialize(duplicate, ClusterControlModel.Json);
        Assert.Equal("Unhealthy", ClusterControlModel.DatabaseHealth(row, now, nodes));
        var down = report with { Channels = [report.Channels[0], report.Channels[1] with { Status = "down" }] };
        row.ReportJson = System.Text.Json.JsonSerializer.Serialize(down, ClusterControlModel.Json);
        Assert.Equal("Unhealthy", ClusterControlModel.DatabaseHealth(row, now, nodes));
    }

    [Fact]
    public void DatabaseErrorsExposeOnlyExceptionTypeMetadata()
    {
        var text = ClusterControlModel.SafeError(new InvalidOperationException("Host=db;Password=secret;Username=app"));
        Assert.Equal(nameof(InvalidOperationException), text);
        Assert.DoesNotContain("secret", text);
        Assert.DoesNotContain("Password", text);
        Assert.DoesNotContain("Host=", text);
    }

    [Fact]
    public void NodeCredentialsAreDistinctAndOriginsCannotBeShared()
    {
        var token = ClusterControlModel.NewToken();
        var a = new ClusterNodeConfig("a", true, true, true, true, false, 1, "192.0.2.1", ClusterControlModel.HashToken(token), 1);
        Assert.True(ClusterControlModel.Authenticated(a, token));
        Assert.False(ClusterControlModel.Authenticated(a, ClusterControlModel.NewToken()));
        var config = new ClusterNodeUpdate(1, true, true, true, true, false, 2, "192.0.2.1");
        Assert.False(ClusterControlModel.ValidNode("b", config, [a]));
        Assert.False(ClusterControlModel.ValidNode("b", config with { OriginIp = "10.0.0.1" }, [a]));
        Assert.True(ClusterControlModel.ValidNode("b", config with { OriginIp = "192.0.2.2" }, [a]));
        Assert.True(ClusterControlModel.ValidNode("b", config with { FullApi = false, Database = false, OriginIp = null }, [a]));
    }
}
