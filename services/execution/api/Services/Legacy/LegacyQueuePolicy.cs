using TaskForge.Execution.Api.Domain;

namespace TaskForge.Execution.Api.Services.Legacy;

internal enum LegacyExpirationAction { None, Requeue, Fail }

internal static class LegacyQueuePolicy
{
    internal static LegacyExpirationAction Expiration(
        ExecutionJob job, DateTimeOffset now, int maxAttempts, TimeSpan runningTimeout, TimeSpan queuedTimeout)
    {
        if (job.Kind != ExecutionJobKinds.Legacy || job.CompletedAt.HasValue)
            return LegacyExpirationAction.None;

        if (job.Status == "running")
        {
            // The old timestamp fallback is only for rows claimed before the
            // lease rollout. StartedAt is not a heartbeat for leased jobs.
            if (job.LeaseExpiresAt.HasValue
                ? job.LeaseExpiresAt.Value > now
                : (job.StartedAt ?? job.CreatedAt) > now - runningTimeout)
                return LegacyExpirationAction.None;
            return job.AttemptCount >= maxAttempts
                ? LegacyExpirationAction.Fail
                : LegacyExpirationAction.Requeue;
        }

        if ((job.Status is "queued" or "dispatched") &&
            (job.AttemptCount >= maxAttempts || job.CreatedAt <= now - queuedTimeout))
            return LegacyExpirationAction.Fail;

        return LegacyExpirationAction.None;
    }
}
