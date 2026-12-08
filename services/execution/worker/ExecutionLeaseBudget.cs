namespace TaskForge.Execution.Worker;

// Measure a confirmed server lease from request START, not response arrival.
// This is conservative under latency and does not depend on host wall clocks.
// Once expired, a delayed renewal cannot resurrect this attempt locally.
internal sealed class ExecutionLeaseBudget(TimeProvider? timeProvider = null)
{
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly object gate = new();
    private long confirmedRequest;
    private TimeSpan safeDuration;
    private bool initialized;
    private bool expired;

    internal long Timestamp => clock.GetTimestamp();

    internal bool Confirm(long requestStarted, int leaseSeconds)
    {
        lock (gate)
        {
            if (expired || leaseSeconds is < 30 or > 300) return false;
            var now = clock.GetTimestamp();
            if (initialized && clock.GetElapsedTime(confirmedRequest, now) >= safeDuration)
            {
                expired = true;
                return false;
            }
            var duration = TimeSpan.FromSeconds(leaseSeconds - 5);
            var elapsed = clock.GetElapsedTime(requestStarted, now);
            if (elapsed < TimeSpan.Zero || elapsed >= duration)
            {
                expired = true;
                return false;
            }
            // Concurrent final confirmation and periodic renewal may arrive
            // out of order. An older response must not shorten the budget.
            if (!initialized || requestStarted >= confirmedRequest)
            {
                confirmedRequest = requestStarted;
                safeDuration = duration;
                initialized = true;
            }
            return true;
        }
    }

    internal bool IsAlive
    {
        get
        {
            lock (gate)
            {
                if (!initialized || expired) return false;
                if (clock.GetElapsedTime(confirmedRequest, clock.GetTimestamp()) < safeDuration) return true;
                expired = true;
                return false;
            }
        }
    }
}
