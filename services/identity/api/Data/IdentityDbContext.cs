using Microsoft.EntityFrameworkCore;
using TaskForge.Identity.Api.Domain;

namespace TaskForge.Identity.Api.Data;

public sealed class IdentityDbContext(DbContextOptions<IdentityDbContext> options) : DbContext(options)
{
    public DbSet<ServiceSchemaMarker> SchemaMarkers => Set<ServiceSchemaMarker>();
    public DbSet<IdentityUser> Users => Set<IdentityUser>();
    public DbSet<UserUiSettings> UiSettings => Set<UserUiSettings>();
    public DbSet<UserLoginLog> LoginLogs => Set<UserLoginLog>();
    public DbSet<FeatureRole> FeatureRoles => Set<FeatureRole>();
    public DbSet<UserFeatureRole> UserFeatureRoles => Set<UserFeatureRole>();
    public DbSet<TelegramLinkCode> TelegramLinkCodes => Set<TelegramLinkCode>();
    public DbSet<DiscordLinkCode> DiscordLinkCodes => Set<DiscordLinkCode>();
    public DbSet<BlockedAccount> BlockedAccounts => Set<BlockedAccount>();

    public DbSet<IdentityRateWindow> RateWindows => Set<IdentityRateWindow>();
    public DbSet<IdentityRecoveryRecord> RecoveryRecords => Set<IdentityRecoveryRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<IdentityRateWindow>(entity =>
        {
            entity.ToTable("IdentityRateWindows");
            entity.HasKey(x => x.Key);
            entity.Property(x => x.Key).HasMaxLength(256);
            entity.HasIndex(x => x.ExpiresAt);
        });
        modelBuilder.Entity<IdentityRecoveryRecord>(entity =>
        {
            entity.ToTable("IdentityRecoveryRecords");
            entity.HasKey(x => x.UserKey);
            entity.Property(x => x.UserKey).HasMaxLength(256);
            entity.Property(x => x.Key).HasMaxLength(256).IsRequired();
            entity.HasIndex(x => x.Key).IsUnique();
            entity.HasIndex(x => x.ExpiresAt);
        });
        modelBuilder.Entity<ServiceSchemaMarker>(entity =>
        {
            entity.ToTable("ServiceSchemaMarkers");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Name).HasMaxLength(160).IsRequired();
            entity.Property(x => x.Description).HasMaxLength(1000);
        });

        modelBuilder.Entity<IdentityUser>(entity =>
        {
            entity.ToTable("Users");
            entity.HasKey(x => x.Id);
            entity.HasIndex(x => x.Login).IsUnique();
            entity.HasIndex(x => x.Email).IsUnique();
            entity.Property(x => x.Login).HasMaxLength(64);
            entity.Property(x => x.Email).HasMaxLength(320);
            entity.Property(x => x.FirstName).HasMaxLength(120);
            entity.Property(x => x.LastName).HasMaxLength(120);
            entity.Property(x => x.PasswordSalt).HasMaxLength(256).IsRequired();
            entity.Property(x => x.PasswordHash).HasMaxLength(512).IsRequired();
            entity.Property(x => x.Role).HasMaxLength(80).IsRequired();
            entity.Property(x => x.AccountType).HasMaxLength(16).HasDefaultValue("human").IsRequired();
            entity.HasIndex(x => x.AccountType);
            entity.Property(x => x.PhoneNumber).HasMaxLength(40);
            entity.Property(x => x.ProfilePictureUrl).HasMaxLength(2048);
            entity.Property(x => x.AdditionalDataJson);
            entity.Property(x => x.AccountStatus).HasMaxLength(32).HasDefaultValue("active").IsRequired();
            entity.Property(x => x.DeletionReason).HasMaxLength(1000);
            entity.HasIndex(x => x.AccountStatus);
            entity.HasIndex(x => x.MergedIntoUserId);
            entity.HasIndex(x => x.TelegramChatId).IsUnique();
            entity.Property(x => x.TelegramUsername).HasMaxLength(80);
            entity.HasIndex(x => x.DiscordUserId).IsUnique();
            entity.Property(x => x.DiscordUserId).HasMaxLength(20);
            entity.Property(x => x.DiscordName).HasMaxLength(160);
            entity.Property(x => x.PrimaryMessenger).HasMaxLength(16);
        });


        modelBuilder.Entity<BlockedAccount>(entity =>
        {
            entity.ToTable("BlockedAccounts");
            entity.HasKey(x => x.UserId);
            entity.HasIndex(x => x.BlockedAtUtc);
            entity.HasIndex(x => x.ExpiresAtUtc);
            entity.Property(x => x.Reason).HasMaxLength(120).IsRequired();
            entity.Property(x => x.Note).HasMaxLength(2000);
        });

        modelBuilder.Entity<TelegramLinkCode>(entity =>
        {
            entity.ToTable("TelegramLinkCodes");
            entity.HasKey(x => x.Id);
            entity.HasIndex(x => x.UserId);
            entity.HasIndex(x => x.CodeHash).IsUnique();
            entity.Property(x => x.CodeHash).HasMaxLength(128).IsRequired();
        });

        modelBuilder.Entity<DiscordLinkCode>(entity =>
        {
            entity.ToTable("DiscordLinkCodes");
            entity.HasKey(x => x.Id);
            entity.HasIndex(x => x.UserId);
            entity.HasIndex(x => x.CodeHash).IsUnique();
            entity.Property(x => x.CodeHash).HasMaxLength(128).IsRequired();
        });

        modelBuilder.Entity<UserUiSettings>(entity =>
        {
            entity.ToTable("UserUiSettings");
            entity.HasKey(x => x.UserId);
        });

        modelBuilder.Entity<UserLoginLog>(entity =>
        {
            entity.ToTable("UserLoginLogs");
            entity.HasKey(x => x.Id);
            entity.HasIndex(x => new { x.UserId, x.LoginAt });
            entity.HasIndex(x => x.LoginAt);
            entity.Property(x => x.IpAddress).HasMaxLength(80);
            entity.Property(x => x.UserAgent).HasMaxLength(800);
            entity.Property(x => x.DeviceHash).HasMaxLength(128);
            entity.HasIndex(x => new { x.DeviceHash, x.LoginAt });
        });

        modelBuilder.Entity<FeatureRole>(entity =>
        {
            entity.ToTable("FeatureRoles", table =>
                table.HasCheckConstraint("CK_FeatureRoles_Rank_NonNegative", "\"Rank\" >= 0"));
            entity.HasKey(x => x.Id);
            entity.HasIndex(x => x.Code).IsUnique();
            entity.Property(x => x.Code).HasMaxLength(80).IsRequired();
            entity.Property(x => x.Title).HasMaxLength(180).IsRequired();
            entity.Property(x => x.Description).HasMaxLength(1000);
            entity.Property(x => x.Rank).HasDefaultValue(100).IsRequired();
            entity.Property(x => x.IsSystem).HasDefaultValue(false).IsRequired();
            entity.Property(x => x.IsAssignable).HasDefaultValue(true).IsRequired();
        });

        modelBuilder.Entity<UserFeatureRole>(entity =>
        {
            entity.ToTable("UserFeatureRoles");
            entity.HasKey(x => x.Id);
            entity.HasIndex(x => new { x.UserId, x.Code }).IsUnique();
            entity.Property(x => x.Code).HasMaxLength(80).IsRequired();
        });
    }
}
