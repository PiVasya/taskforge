using TaskForge.Execution.Api.Domain;
using TaskForge.Execution.Api.Services.Compute;
using TaskForge.Execution.Api.Services.Legacy;
using Xunit;

namespace TaskForge.Execution.Api.Tests;

public sealed class CodeExecutionLeaseTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 8, 0, 0, TimeSpan.Zero);
    private const string FirstWorker = "local/worker-a/instance-a";
    private const string SecondWorker = "local/worker-b/instance-b";

    private static ExecutionJob Claim()
    {
        var job = new ExecutionJob { CreatedAt = Now, Status = ComputeDispatch.Dispatched };
        Assert.True(CodeExecutionLease.TryClaim(job, 0, 3, FirstWorker, Now, 45));
        return job;
    }

    [Fact]
    public void OneBrokerGenerationCanOnlyStartOneActiveAttempt()
    {
        var job = Claim();
        var token = job.LeaseToken;
        Assert.Equal(1, job.AttemptCount);
        Assert.NotNull(token);
        Assert.NotEqual(Guid.Empty, token);
        Assert.Equal(Now.AddSeconds(45), job.LeaseExpiresAt);
        Assert.False(CodeExecutionLease.TryClaim(job, 0, 3, SecondWorker, Now.AddSeconds(1), 45));
        Assert.False(CodeExecutionLease.TryClaim(job, 1, 3, SecondWorker, Now.AddSeconds(1), 45));
        Assert.Equal(token, job.LeaseToken);
        Assert.Equal(FirstWorker, job.ClaimedByWorkerId);
    }

    [Fact]
    public void ExpiredLeaseCannotRenewOrCompleteBeforeWatchdogRuns()
    {
        var job = Claim();
        var expiry = Now.AddSeconds(45);
        Assert.False(CodeExecutionLease.TryRenew(job, 1, job.LeaseToken, FirstWorker, expiry, 45));
        Assert.False(CodeExecutionLease.Active(job, 1, job.LeaseToken, FirstWorker, expiry));
        Assert.False(CodeExecutionLease.IsCompletionReplay(job, 1, job.LeaseToken, FirstWorker));
        Assert.Equal(LegacyExpirationAction.Requeue, LegacyQueuePolicy.Expiration(job, expiry, 3,
            TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30)));
    }

    [Fact]
    public void HealthyExecutionCanRenewForLongerThanTheOldRunningTimeout()
    {
        var job = Claim();
        for (var seconds = 15; seconds <= 600; seconds += 15)
        {
            var now = Now.AddSeconds(seconds);
            Assert.True(CodeExecutionLease.TryRenew(job, 1, job.LeaseToken, FirstWorker, now, 45));
            Assert.Equal(LegacyExpirationAction.None, LegacyQueuePolicy.Expiration(job, now, 3,
                TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30)));
        }
        Assert.Equal(Now, job.StartedAt);
        Assert.Equal(Now.AddSeconds(645), job.LeaseExpiresAt);
    }

    [Fact]
    public void ReassignmentFencesTheOldTokenAttemptAndWorker()
    {
        var job = Claim();
        var oldToken = job.LeaseToken;
        job.Status = "queued";
        job.StartedAt = null;
        CodeExecutionLease.Clear(job);
        Assert.False(CodeExecutionLease.Active(job, 1, oldToken, FirstWorker, Now.AddSeconds(46)));
        Assert.False(CodeExecutionLease.TryClaim(job, 0, 3, SecondWorker, Now.AddSeconds(46), 45));
        Assert.True(CodeExecutionLease.TryClaim(job, 1, 3, SecondWorker, Now.AddSeconds(46), 45));
        Assert.NotEqual(oldToken, job.LeaseToken);
        Assert.False(CodeExecutionLease.TryRenew(job, 1, oldToken, FirstWorker, Now.AddSeconds(47), 45));
        Assert.False(CodeExecutionLease.Active(job, 1, oldToken, FirstWorker, Now.AddSeconds(47)));
        Assert.False(CodeExecutionLease.Active(job, 2, oldToken, SecondWorker, Now.AddSeconds(47)));
        Assert.False(CodeExecutionLease.Active(job, 2, job.LeaseToken, FirstWorker, Now.AddSeconds(47)));
        Assert.True(CodeExecutionLease.Active(job, 2, job.LeaseToken, SecondWorker, Now.AddSeconds(47)));
    }

    [Fact]
    public void PersistedCompletionCanBeAcknowledgedAgainAfterLeaseExpiry()
    {
        var job = Claim();
        job.Status = "Accepted";
        job.CompletedAt = Now.AddSeconds(10);
        Assert.False(CodeExecutionLease.Active(job, 1, job.LeaseToken, FirstWorker, Now.AddSeconds(60)));
        Assert.True(CodeExecutionLease.IsCompletionReplay(job, 1, job.LeaseToken, FirstWorker));
        job.Status = "delivered";
        Assert.True(CodeExecutionLease.IsCompletionReplay(job, 1, job.LeaseToken, FirstWorker));
        Assert.False(CodeExecutionLease.IsCompletionReplay(job, 1, Guid.NewGuid(), FirstWorker));
        Assert.False(CodeExecutionLease.IsCompletionReplay(job, 2, job.LeaseToken, FirstWorker));
        Assert.False(CodeExecutionLease.IsCompletionReplay(job, 1, job.LeaseToken, SecondWorker));
    }

    [Fact]
    public void FinalAttemptExpiresAtItsLeaseInsteadOfWaitingFiveMinutes()
    {
        var job = Claim();
        job.AttemptCount = 3;
        Assert.Equal(LegacyExpirationAction.Fail, LegacyQueuePolicy.Expiration(job, Now.AddSeconds(46), 3,
            TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30)));
        job.Status = "queued";
        CodeExecutionLease.Clear(job);
        Assert.False(CodeExecutionLease.TryClaim(job, 3, 3, SecondWorker, Now.AddSeconds(47), 45));
    }

    [Fact]
    public void MissingTokenAndUnknownWorkerCannotUseTheLegacyFallbackForCompletion()
    {
        var job = Claim();
        Assert.False(CodeExecutionLease.Active(job, 1, null, FirstWorker, Now));
        Assert.False(CodeExecutionLease.Active(job, 1, Guid.Empty, FirstWorker, Now));
        Assert.False(CodeExecutionLease.Active(job, null, job.LeaseToken, FirstWorker, Now));
        Assert.False(CodeExecutionLease.ValidWorker(""));
        Assert.False(CodeExecutionLease.ValidWorker("worker\nforged"));
        Assert.False(CodeExecutionLease.ValidWorker(new string('a', 121)));
    }
}
