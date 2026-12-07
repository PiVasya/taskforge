using Xunit;

namespace TaskForge.Testing;

// Missing infrastructure is a visible skip, never a successful integration test.
public sealed class RedisFactAttribute : FactAttribute
{
    public RedisFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TASKFORGE_TEST_REDIS")))
            Skip = "Requires disposable Redis: set TASKFORGE_TEST_REDIS and run the Redis integration gate.";
    }

    public static string ConnectionString() =>
        Environment.GetEnvironmentVariable("TASKFORGE_TEST_REDIS") is { Length: > 0 } connection
            && !string.IsNullOrWhiteSpace(connection) ? connection
                : throw new InvalidOperationException("TASKFORGE_TEST_REDIS must point to a disposable test Redis.");
}
