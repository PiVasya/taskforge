using System.Text.Json;
using Microsoft.Extensions.Configuration;
using TaskForge.Observability.Api.Services.Cluster;
using Xunit;

namespace TaskForge.Observability.Api.Tests;

public sealed class KubernetesClusterTests
{
    [Fact]
    public void UpdaterAddsMissingAgentCredentialWithoutAdoptingAnotherSecret()
    {
        using var missing = JsonDocument.Parse("""{"containers":[{"name":"observability-api"}]}""");
        using var valid = JsonDocument.Parse("""{"containers":[{"name":"observability-api","volumeMounts":[{"name":"host-node-metrics-token","mountPath":"/var/run/secrets/taskforge-host-node","readOnly":true}]}],"volumes":[{"name":"host-node-metrics-token","secret":{"secretName":"taskforge-host-node-metrics","optional":true,"items":[{"key":"token","path":"token"}]}}]}""");
        using var foreign = JsonDocument.Parse("""{"containers":[{"name":"observability-api"}],"volumes":[{"name":"host-node-metrics-token","secret":{"secretName":"other","optional":true}}]}""");
        Assert.True(KubernetesClusterService.ObservabilityNeedsNodeAgentToken(missing.RootElement));
        Assert.False(KubernetesClusterService.ObservabilityNeedsNodeAgentToken(valid.RootElement));
        Assert.Throws<InvalidOperationException>(() => KubernetesClusterService.ObservabilityNeedsNodeAgentToken(foreign.RootElement));
    }

    [Fact]
    public async Task HostNodeMetricsTokenCanAppearAfterApiStartup()
    {
        var directory = Path.Combine(Path.GetTempPath(), "taskforge-host-metrics-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "token");
        const string token = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        try
        {
            Assert.Null(await KubernetesClusterService.ReadHostNodeMetricsTokenAsync(path, null, CancellationToken.None));
            await File.WriteAllTextAsync(path, token + "\n");
            Assert.Equal(token, await KubernetesClusterService.ReadHostNodeMetricsTokenAsync(path, null, CancellationToken.None));
            await File.WriteAllTextAsync(path, "not-a-token\n");
            Assert.Null(await KubernetesClusterService.ReadHostNodeMetricsTokenAsync(path, null, CancellationToken.None));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void HostNodeMetricsUsesOnlyPrivateInternalNodeAddresses()
    {
        using var a = JsonDocument.Parse("""{"metadata":{"name":"one","labels":{"taskforge.io/host-node":"true"}},"status":{"addresses":[{"type":"ExternalIP","address":"10.80.0.4"},{"type":"InternalIP","address":"10.80.0.1"}]}}""");
        using var b = JsonDocument.Parse("""{"metadata":{"name":"two","labels":{"taskforge.io/host-node":"true"}},"status":{"addresses":[{"type":"InternalIP","address":"8.8.8.8"}]}}""");
        using var c = JsonDocument.Parse("""{"metadata":{"name":"three","labels":{"taskforge.io/host-node":"true"}},"status":{"addresses":[{"type":"InternalIP","address":"127.0.0.1"},{"type":"InternalIP","address":"192.168.10.2"}]}}""");
        using var d = JsonDocument.Parse("""{"metadata":{"name":"not-enrolled"},"status":{"addresses":[{"type":"InternalIP","address":"10.80.0.5"}]}}""");
        var addresses = KubernetesClusterService.ReadHostNodeAddresses([a.RootElement, b.RootElement, c.RootElement, d.RootElement]);
        Assert.Equal("10.80.0.1", addresses["one"]);
        Assert.False(addresses.ContainsKey("two"));
        Assert.False(addresses.ContainsKey("not-enrolled"));
        Assert.Equal("192.168.10.2", addresses["three"]);
    }

    [Fact]
    public void HostNodeReportsMemoryDiskAndUptime()
    {
        const string metrics = """
            node_cpu_seconds_total{cpu="0",mode="idle"} 10
            node_memory_MemTotal_bytes 102400
            node_memory_MemAvailable_bytes 51200
            node_filesystem_size_bytes{mountpoint="/"} 500000
            node_filesystem_free_bytes{mountpoint="/"} 300000
            taskforge_node_uptime_seconds 120.5
            """;
        var parsed = KubernetesClusterService.ParseNodeExporterMetrics(metrics);
        Assert.NotNull(parsed);
        Assert.Equal(102400, parsed.MemoryTotalBytes);
        Assert.Equal(51200, parsed.MemoryAvailableBytes);
        Assert.Equal(500000, parsed.DiskTotalBytes);
        Assert.Equal(300000, parsed.DiskFreeBytes);
        Assert.Equal(120.5, parsed.UptimeSeconds);
    }

    [Fact]
    public void NodeCapacityQuantitiesAreConvertedToHostUnits()
    {
        Assert.Equal(0.5, KubernetesClusterService.ParseCpuCapacity("500m"));
        Assert.Equal(12, KubernetesClusterService.ParseCpuCapacity("12"));
        Assert.Equal(32_768_000L * 1024, KubernetesClusterService.ParseMemoryQuantity("32768000Ki"));
        Assert.Equal(16L * 1024 * 1024 * 1024, KubernetesClusterService.ParseMemoryQuantity("16Gi"));
        Assert.Null(KubernetesClusterService.ParseMemoryQuantity("unknown"));
    }

    [Fact]
    public void SingleNodeUsesActualReadinessAndCapacity()
    {
        using var json = JsonDocument.Parse("""
            {"metadata":{"name":"fedora"},"status":{"nodeInfo":{"kubeletVersion":"v1.34.0+k3s1"},
             "capacity":{"cpu":"12","memory":"32768000Ki"},"allocatable":{"cpu":"10","memory":"30000000Ki"},
             "conditions":[{"type":"Ready","status":"True"},{"type":"DiskPressure","status":"True"},{"type":"MemoryPressure","status":"False"}]}}
            """);
        var node = KubernetesClusterService.ParseNode(json.RootElement);
        Assert.Equal("fedora", node.Id);
        Assert.True(node.Ready);
        Assert.Equal("12", node.CpuCapacity);
        Assert.Equal("10", node.CpuAllocatable);
        Assert.Equal("DiskPressure", Assert.Single(node.Warnings));
    }

    [Fact]
    public void ContainerFailureAndInitLogsRemainVisible()
    {
        using var json = JsonDocument.Parse("""
            {"metadata":{"namespace":"taskforge-k3s-lab","name":"identity-pod"},"spec":{"nodeName":"fedora",
            "containers":[{"name":"api","image":"local:lab"}],"initContainers":[{"name":"init","image":"local:init"}]},
            "status":{"phase":"Running","conditions":[{"type":"Ready","status":"False"}],"containerStatuses":[{"name":"api","ready":false,"restartCount":4,"state":{"waiting":{"reason":"CrashLoopBackOff"}}}],
            "initContainerStatuses":[{"name":"init","restartCount":1,"state":{"terminated":{"reason":"Completed"}}}]}}
            """);
        var pod = KubernetesClusterService.ParsePod(json.RootElement);
        Assert.False(pod.Ready);
        Assert.Equal(2, pod.Containers.Length);
        Assert.Equal("CrashLoopBackOff", pod.Containers[0].Reason);
        Assert.Equal(4, pod.Containers[0].Restarts);
        Assert.True(pod.Containers[1].Init);
        Assert.Equal("terminated", pod.Containers[1].State);
    }

    [Fact]
    public void ScaledDownDeploymentIsNotInventedAsHealthyReplica()
    {
        using var json = JsonDocument.Parse("""{"metadata":{"name":"solutions-api"},"spec":{"replicas":0},"status":{}}""");
        var workload = KubernetesClusterService.ParseWorkload(json.RootElement, "Deployment");
        Assert.Equal(0, workload.Desired);
        Assert.Equal(0, workload.Ready);
        Assert.Equal(0, workload.Available);
    }

    [Fact]
    public void FullApiDaemonSetShowsMissingNodeInsteadOfOneHealthyReplica()
    {
        using var json = JsonDocument.Parse("""
            {"metadata":{"namespace":"taskforge-v2","name":"identity-api"},"spec":{},
             "status":{"desiredNumberScheduled":3,"updatedNumberScheduled":3,"numberReady":2,"numberAvailable":1}}
            """);
        var workload = KubernetesClusterService.ParseWorkload(json.RootElement, "DaemonSet");
        Assert.Equal(3, workload.Desired);
        Assert.Equal(2, workload.Ready);
        Assert.Equal(1, workload.Available);
    }

    [Fact]
    public void NodeExporterMetricsExposeCpuStealAndPreferCpuTemperatureSensors()
    {
        const string metrics = """
            node_cpu_seconds_total{cpu="0",mode="user"} 10
            node_cpu_seconds_total{cpu="0",mode="idle"} 100
            node_cpu_seconds_total{cpu="0",mode="steal"} 2
            node_cpu_seconds_total{cpu="1",mode="user"} 12
            node_cpu_seconds_total{cpu="1",mode="idle"} 108
            node_cpu_seconds_total{cpu="1",mode="steal"} 4
            node_hwmon_temp_celsius{chip="nvme",sensor="temp1",label="Composite"} 63
            node_hwmon_temp_celsius{chip="coretemp",sensor="temp1",label="Package id 0"} 48.5
            """;
        var parsed = KubernetesClusterService.ParseNodeExporterMetrics(metrics);
        Assert.NotNull(parsed);
        Assert.Equal(236, parsed.TotalCpuSeconds);
        Assert.Equal(208, parsed.IdleCpuSeconds);
        Assert.Equal(6, parsed.StealCpuSeconds);
        Assert.Equal(48.5, parsed.TemperatureC);
        Assert.Equal("Package id 0", parsed.TemperatureLabel);
    }

    [Fact]
    public void HostCpuUsageAndStealAreCalculatedAgainstAvailableVcpuTime()
    {
        var rates = KubernetesClusterService.CalculateHostCpuPercent(19, 10, 2, 5, 4);
        Assert.Equal(35, rates.CpuPercent);
        Assert.Equal(10, rates.CpuStealPercent);

        var invalid = KubernetesClusterService.CalculateHostCpuPercent(12, 14, 1, 5, 4);
        Assert.Null(invalid.CpuPercent);
        Assert.Null(invalid.CpuStealPercent);
    }

    [Fact]
    public void HostCpuUsageTreatsIoWaitAsIdleAndReportsStealSeparately()
    {
        const string metrics = "node_cpu_seconds_total{cpu=\"0\",mode=\"user\"} 10\n" +
            "node_cpu_seconds_total{cpu=\"0\",mode=\"idle\"} 80\n" +
            "node_cpu_seconds_total{cpu=\"0\",mode=\"iowait\"} 5\n" +
            "node_cpu_seconds_total{cpu=\"0\",mode=\"steal\"} 5\n";
        var parsed = KubernetesClusterService.ParseNodeExporterMetrics(metrics);
        Assert.NotNull(parsed);
        Assert.Equal(85, parsed.IdleCpuSeconds);
        Assert.Equal(5, parsed.StealCpuSeconds);
        var rates = KubernetesClusterService.CalculateHostCpuPercent(100, parsed.IdleCpuSeconds!.Value, parsed.StealCpuSeconds!.Value, 100, 1);
        Assert.Equal(10, rates.CpuPercent);
        Assert.Equal(5, rates.CpuStealPercent);
    }

    [Fact]
    public void NodeExporterMetricsWithoutCountersOrSensorsAreUnavailable()
    {
        Assert.Null(KubernetesClusterService.ParseNodeExporterMetrics("# HELP node_exporter_build_info build info\n"));
    }

    [Fact]
    public void NodeExporterReadsThermalZoneTemperature()
    {
        var parsed = KubernetesClusterService.ParseNodeExporterMetrics("node_thermalzone_temp_celsius{type=\"x86_pkg_temp\"} 44\n");
        Assert.Equal(44, parsed?.TemperatureC);
        Assert.Equal("x86_pkg_temp", parsed?.TemperatureLabel);
    }

    [Fact]
    public void UnscheduledDaemonSetDoesNotInventCapacity()
    {
        using var json = JsonDocument.Parse("""{"metadata":{"name":"identity-api"},"status":{}}""");
        var workload = KubernetesClusterService.ParseWorkload(json.RootElement, "DaemonSet");
        Assert.Equal(0, workload.Desired);
        Assert.Equal(0, workload.Ready);
        Assert.Equal(0, workload.Available);
    }

    [Theory]
    [InlineData("Deployment", """{"metadata":{"generation":4},"spec":{"replicas":2},"status":{"observedGeneration":4,"updatedReplicas":2,"readyReplicas":2,"availableReplicas":2}}""", true, 2)]
    [InlineData("Deployment", """{"metadata":{"generation":4},"spec":{"replicas":2},"status":{"observedGeneration":3,"updatedReplicas":2,"readyReplicas":2,"availableReplicas":2}}""", false, 2)]
    [InlineData("Deployment", """{"metadata":{"generation":4},"spec":{"replicas":2},"status":{"observedGeneration":4,"updatedReplicas":2,"readyReplicas":2,"availableReplicas":1}}""", false, 2)]
    [InlineData("DaemonSet", """{"metadata":{"generation":3},"status":{"observedGeneration":3,"desiredNumberScheduled":3,"updatedNumberScheduled":2,"numberReady":3,"numberAvailable":3}}""", false, 3)]
    [InlineData("StatefulSet", """{"metadata":{"generation":2},"spec":{"replicas":3},"status":{"observedGeneration":2,"updatedReplicas":3,"readyReplicas":3}}""", true, 3)]
    public void RolloutWaitRequiresTheCurrentGenerationAndUpdatedReadyReplicas(string kind, string source, bool expected, int expectedDesired)
    {
        using var json = JsonDocument.Parse(source);
        var ready = KubernetesClusterService.IsWorkloadReady(json.RootElement, kind, out var desired);
        Assert.Equal(expected, ready);
        Assert.Equal(expectedDesired, desired);
    }

    [Fact]
    public void SingleClusterUsesBothConfiguredNamespaces()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["KubernetesTelemetry:Namespace"] = "taskforge-v2",
            ["KubernetesTelemetry:DatabaseNamespace"] = "taskforge-v2-db"
        }).Build();
        Assert.Equal(new[] { "taskforge-v2", "taskforge-v2-db" }, KubernetesClusterService.ReadNamespaceConfiguration(config));
    }

    [Fact]
    public void PgEdgeParsesCnpgAndSeaweedClaimWithoutInventingSyncHealth()
    {
        using var cluster = JsonDocument.Parse("""
            {"metadata":{"namespace":"taskforge-v2-db","name":"taskforge-pg-node-a"},"spec":{"instances":1},
             "status":{"phase":"Cluster in healthy state","readyInstances":1,"currentPrimary":"taskforge-pg-node-a-1"}}
            """);
        var parsed = KubernetesClusterService.ParseDatabaseCluster(cluster.RootElement);
        Assert.True(parsed.Ready);
        Assert.Equal("taskforge-pg-node-a-1", parsed.CurrentPrimary);

        using var claim = JsonDocument.Parse("""
            {"metadata":{"namespace":"taskforge-v2","name":"seaweedfs-data"},"spec":{"storageClassName":"local-path"},
             "status":{"phase":"Bound","capacity":{"storage":"20Gi"}}}
            """);
        using var pod = JsonDocument.Parse("""
            {"metadata":{"namespace":"taskforge-v2","name":"seaweedfs-abc"},"spec":{"nodeName":"node-a",
             "volumes":[{"persistentVolumeClaim":{"claimName":"seaweedfs-data"}}]}}
            """);
        var volume = KubernetesClusterService.ParseVolumeClaim(claim.RootElement, [pod.RootElement]);
        Assert.Equal("node-a", volume.NodeId);
        Assert.Equal("seaweedfs-abc", Assert.Single(volume.PodNames));
    }

    [Fact]
    public void CnpgTelemetryDefaultsToPgEdgeAndRejectsOtherEngines()
    {
        var pg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["KubernetesTelemetry:DatabaseEngine"] = "pgedge" }).Build();
        var defaults = new ConfigurationBuilder().Build();
        Assert.Equal("pgedge", KubernetesClusterService.ReadDatabaseEngine(pg));
        Assert.Equal("pgedge", KubernetesClusterService.ReadDatabaseEngine(defaults));
        var invalid = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["KubernetesTelemetry:DatabaseEngine"] = "postgres" }).Build();
        Assert.Throws<InvalidOperationException>(() => KubernetesClusterService.ReadDatabaseEngine(invalid));
    }

    [Theory]
    [InlineData("taskforge-v2", null)]
    [InlineData(null, "taskforge-v2-db")]
    [InlineData("taskforge-v2", "taskforge-v2")]
    [InlineData("../kube-system", "taskforge-v2-db")]
    [InlineData("", "taskforge-v2-db")]
    public void InvalidOrPartialNamespaceConfigurationFailsClosed(string? app, string? database)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["KubernetesTelemetry:Namespace"] = app,
            ["KubernetesTelemetry:DatabaseNamespace"] = database
        }).Build();
        Assert.Throws<InvalidOperationException>(() => KubernetesClusterService.ReadNamespaceConfiguration(config));
    }
}
