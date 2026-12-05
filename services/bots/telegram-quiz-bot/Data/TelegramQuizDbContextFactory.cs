using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace TelegramQuizBot.Data;

public sealed class TelegramQuizDbContextFactory : IDesignTimeDbContextFactory<TelegramQuizDbContext>
{
    public TelegramQuizDbContext CreateDbContext(string[] args)
    {
        var connectionString =
            Environment.GetEnvironmentVariable("ConnectionStrings__TelegramQuizDb") ??
            Environment.GetEnvironmentVariable("TELEGRAM_QUIZ_MIGRATION_CONNECTION") ??
            "Host=127.0.0.1;Port=1;Database=taskforge_telegram_quiz_design;Username=design;Password=unused;Timeout=1";

        var options = new DbContextOptionsBuilder<TelegramQuizDbContext>()
            .UseNpgsql(connectionString)
            .Options;

        return new TelegramQuizDbContext(options);
    }
}
