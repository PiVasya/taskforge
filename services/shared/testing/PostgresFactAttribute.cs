using Xunit;

namespace TaskForge.Testing;

public sealed class PostgresFactAttribute : FactAttribute
{
    public PostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TASKFORGE_TEST_POSTGRES")))
            Skip = "Requires a disposable YSQL/PostgreSQL test database: set TASKFORGE_TEST_POSTGRES.";
    }

    public static string ConnectionString() =>
        Environment.GetEnvironmentVariable("TASKFORGE_TEST_POSTGRES") is { Length: > 0 } connection
            && !string.IsNullOrWhiteSpace(connection) ? connection
                : throw new InvalidOperationException("TASKFORGE_TEST_POSTGRES must point to a disposable test database.");
}
