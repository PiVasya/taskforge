using Xunit;

namespace TaskForge.Execution.Worker.Tests;

public sealed class ExecutionLeaseBudgetTests
{
    private sealed class Clock : TimeProvider
    {
        private long ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => ticks;
        public void Advance(int seconds) => ticks += TimeSpan.FromSeconds(seconds).Ticks;
    }

    [Fact]
    public void NetworkLatencyConsumesTheLeaseInsteadOfExtendingIt()
    {
        var clock = new Clock();
        var budget = new ExecutionLeaseBudget(clock);
        var sent = budget.Timestamp;
        clock.Advance(10);
        Assert.True(budget.Confirm(sent, 45));
        clock.Advance(29);
        Assert.True(budget.IsAlive);
        clock.Advance(1);
        Assert.False(budget.IsAlive);
    }

    [Fact]
    public void MissingRenewalCancelsBeforeTheServerLeaseExpires()
    {
        var clock = new Clock();
        var budget = new ExecutionLeaseBudget(clock);
        Assert.True(budget.Confirm(budget.Timestamp, 45));
        clock.Advance(40);
        Assert.False(budget.IsAlive);
        // The API may still think it has five seconds left, but this attempt
        // stops sending work/results before another consumer can claim it.
        Assert.False(budget.Confirm(budget.Timestamp, 45));
    }

    [Fact]
    public void DelayedSuccessCannotResurrectAnExpiredAttempt()
    {
        var clock = new Clock();
        var budget = new ExecutionLeaseBudget(clock);
        Assert.True(budget.Confirm(budget.Timestamp, 45));
        clock.Advance(30);
        var renewalSent = budget.Timestamp;
        clock.Advance(11);
        Assert.False(budget.Confirm(renewalSent, 45));
        Assert.False(budget.IsAlive);
    }

    [Fact]
    public void HealthyRenewalsKeepLongRunningJobsAlive()
    {
        var clock = new Clock();
        var budget = new ExecutionLeaseBudget(clock);
        Assert.True(budget.Confirm(budget.Timestamp, 45));
        for (var i = 0; i < 80; i++)
        {
            clock.Advance(15);
            Assert.True(budget.Confirm(budget.Timestamp, 45));
            Assert.True(budget.IsAlive);
        }
    }

    [Fact]
    public void OutOfOrderRenewalRepliesDoNotShortenTheLatestConfirmedLease()
    {
        var clock = new Clock();
        var budget = new ExecutionLeaseBudget(clock);
        Assert.True(budget.Confirm(budget.Timestamp, 45));
        clock.Advance(10);
        var older = budget.Timestamp;
        clock.Advance(5);
        Assert.True(budget.Confirm(budget.Timestamp, 45));
        Assert.True(budget.Confirm(older, 45));
        clock.Advance(36);
        Assert.True(budget.IsAlive);
        clock.Advance(4);
        Assert.False(budget.IsAlive);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(29)]
    [InlineData(301)]
    public void InvalidLeaseContractNeverStartsExecution(int seconds)
    {
        var budget = new ExecutionLeaseBudget(new Clock());
        Assert.False(budget.Confirm(budget.Timestamp, seconds));
        Assert.False(budget.IsAlive);
    }
}
