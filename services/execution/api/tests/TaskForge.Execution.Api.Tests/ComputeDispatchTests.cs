using TaskForge.Execution.Api.Domain;
using TaskForge.Execution.Api.Services.Compute;
using TaskForge.Sql;
using Xunit;

namespace TaskForge.Execution.Api.Tests;

public sealed class ComputeDispatchTests
{
    [Fact]
    public void ConfirmedAndUnconfirmedDispatchUseSameGenerationButRunningCannotBeClaimedAgain()
    {
        var job = new ExecutionJob { AttemptCount = 1, Status = "queued" };
        Assert.True(ComputeDispatch.CanClaim(job, 1, 3));
        job.Status = ComputeDispatch.Dispatched;
        Assert.True(ComputeDispatch.CanClaim(job, 1, 3));
        Assert.Equal("queued", ComputeDispatch.PublicStatus(job.Status));
        Assert.False(SqlWire.IsTerminal(job.Status));
        job.Status = "running";
        job.AttemptCount++;
        Assert.False(ComputeDispatch.CanClaim(job, 1, 3));
        Assert.False(ComputeDispatch.CanClaim(job, 2, 3));
        job.Status = "queued";
        Assert.False(ComputeDispatch.CanClaim(job, 1, 3));
        Assert.True(ComputeDispatch.CanClaim(job, 2, 3));
        Assert.False(ComputeDispatch.CanClaim(job, 2, 2));
        job.CompletedAt = DateTimeOffset.UtcNow;
        Assert.False(ComputeDispatch.CanClaim(job, 2, 3));
    }

    [Fact]
    public void ExactSqlProfilesHaveDifferentQueuesAndNeverFallBackToCode()
    {
        var first = new string('a', 64);
        var second = new string('b', 64);
        var job = new ExecutionJob { Kind = ExecutionJobKinds.SqlCheck, Target = first };
        Assert.Equal(ComputeDispatch.SqlPrefix + first, ComputeDispatch.Queue(job));
        job.Kind = ExecutionJobKinds.SqlMaterialize;
        job.Target = second;
        Assert.Equal(ComputeDispatch.SqlPrefix + second, ComputeDispatch.Queue(job));
        job.Target = "invalid";
        Assert.Null(ComputeDispatch.Queue(job));
        job.Kind = ExecutionJobKinds.Legacy;
        Assert.Equal(ComputeDispatch.CodeQueue, ComputeDispatch.Queue(job));
    }
}
