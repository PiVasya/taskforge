using Microsoft.EntityFrameworkCore;
using TaskForge.Execution.Api.Data;
using TaskForge.Execution.Api.Domain;

namespace TaskForge.Execution.Api.Services.Compute;

// Code jobs use the same persisted lease columns as SQL jobs. The lease is
// independent of execution time: a healthy long-running job keeps renewing it.
internal static class CodeExecutionLease
{
    internal static int DurationSeconds(IConfiguration configuration)
        => Math.Clamp(configuration.GetValue("ExecutionQueue:LeaseSeconds", 45), 30, 300);

    // All API replicas arbitrate ownership against the database clock. Their
    // host clocks must not shorten or resurrect another replica's active lease.
    internal static Task<DateTimeOffset> DatabaseNow(ExecutionDbContext db, CancellationToken ct)
        => db.Database.SqlQueryRaw<DateTimeOffset>("SELECT clock_timestamp() AS \"Value\"").SingleAsync(ct);

    internal static bool ValidWorker(string? worker)
        => !string.IsNullOrWhiteSpace(worker) && worker.Length <= 120
            && worker.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':' or '/');

    internal static bool TryClaim(ExecutionJob job, int generation, int maxAttempts,
        string worker, DateTimeOffset now, int leaseSeconds)
    {
        if (job.Kind != ExecutionJobKinds.Legacy || !ValidWorker(worker)
            || !ComputeDispatch.CanClaim(job, generation, maxAttempts)) return false;
        job.Status = "running";
        job.StartedAt = now;
        job.AttemptCount++;
        job.ClaimedByWorkerId = worker;
        job.LeaseToken = Guid.NewGuid();
        job.LeaseExpiresAt = now.AddSeconds(leaseSeconds);
        return true;
    }

    internal static bool Matches(ExecutionJob job, int? attempt, Guid? token, string worker)
        => job.Kind == ExecutionJobKinds.Legacy && attempt is > 0 && token.HasValue && token != Guid.Empty
            && job.AttemptCount == attempt && job.LeaseToken == token && job.ClaimedByWorkerId == worker;

    internal static bool Active(ExecutionJob job, int? attempt, Guid? token, string worker, DateTimeOffset now)
        => Matches(job, attempt, token, worker) && job.Status == "running"
            && job.CompletedAt is null && job.LeaseExpiresAt > now;

    internal static bool TryRenew(ExecutionJob job, int attempt, Guid? token, string worker,
        DateTimeOffset now, int leaseSeconds)
    {
        if (!Active(job, attempt, token, worker, now)) return false;
        job.LeaseExpiresAt = now.AddSeconds(leaseSeconds);
        return true;
    }

    internal static bool IsCompletionReplay(ExecutionJob job, int? attempt, Guid? token, string worker)
        => Matches(job, attempt, token, worker) && job.CompletedAt.HasValue && job.Status != "running";

    internal static void Clear(ExecutionJob job)
    {
        job.ClaimedByWorkerId = null;
        job.LeaseToken = null;
        job.LeaseExpiresAt = null;
    }
}
