using System.Text.Json;
using TaskForge.Observability.Api.Services.Cluster;
using Xunit;

namespace TaskForge.Observability.Api.Tests;

public sealed class KubernetesClusterTests
{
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
}
