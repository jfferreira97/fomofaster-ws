using Microsoft.EntityFrameworkCore;
using TelegramBot.Models;

namespace TelegramBot.Data;

public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options)
    {
    }

    public DbSet<User> Users { get; set; }
    public DbSet<Trader> Traders { get; set; }
    public DbSet<UserTrader> UserTraders { get; set; }
    public DbSet<TraderFollowExclusion> TraderFollowExclusions { get; set; }
    public DbSet<UserChainSetting> UserChainSettings { get; set; }
    public DbSet<Notification> Notifications { get; set; }
    public DbSet<SentMessage> SentMessages { get; set; }
    public DbSet<PendingPayment> PendingPayments { get; set; }
    public DbSet<AppConfig> AppConfigs { get; set; }
    public DbSet<WsEvent> WsEvents { get; set; }
    public DbSet<ConfluenceAlert> ConfluenceAlerts { get; set; }
    public DbSet<PumpEvent> PumpEvents { get; set; }
    public DbSet<SuggestedTrader> SuggestedTraders { get; set; }
    public DbSet<CallOutcome> CallOutcomes { get; set; }
    public DbSet<TraderRating> TraderRatings { get; set; }
    public DbSet<UserCategoryFollow> UserCategoryFollows { get; set; }
    public DbSet<ReferralCode> ReferralCodes { get; set; }
    public DbSet<ReferralPayout> ReferralPayouts { get; set; }
    public DbSet<LockEvent> LockEvents { get; set; }
    public DbSet<XMajorAlert> XMajorAlerts { get; set; }
    public DbSet<XMajorDismissal> XMajorDismissals { get; set; }
    public DbSet<TrackerSuggestion> TrackerSuggestions { get; set; }
    public DbSet<EntryCapture> EntryCaptures { get; set; }
    public DbSet<PerpEvent> PerpEvents { get; set; }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<User>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.ChatId).IsUnique();
            entity.HasIndex(e => e.TrialExpiresAt).HasFilter("\"TrialExpiresAt\" IS NOT NULL");
            entity.HasIndex(e => e.ReferredByCode).HasFilter("\"ReferredByCode\" IS NOT NULL");
            entity.Property(e => e.ReferredByCode).HasMaxLength(16);
            entity.Property(e => e.ChatId).IsRequired();
            entity.Property(e => e.JoinedAt).IsRequired();
            entity.Property(e => e.IsActive).IsRequired();
        });

        modelBuilder.Entity<XMajorAlert>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.Key).IsUnique();
            entity.HasIndex(e => e.At);
            entity.Property(e => e.Key).IsRequired().HasMaxLength(32);
            entity.Property(e => e.Who).IsRequired().HasMaxLength(20);
        });

        modelBuilder.Entity<PerpEvent>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.At);
            entity.HasIndex(e => e.OrderKey);
            entity.HasIndex(e => new { e.Platform, e.Trader, e.Coin });
            entity.Property(e => e.Platform).HasConversion<string>();
            entity.Property(e => e.Trader).IsRequired().HasMaxLength(100);
            entity.Property(e => e.Coin).IsRequired().HasMaxLength(40);
            entity.Property(e => e.Kind).IsRequired().HasMaxLength(12);
            entity.Property(e => e.Side).IsRequired().HasMaxLength(5);
            entity.Property(e => e.OrderKey).IsRequired().HasMaxLength(200);
        });

        modelBuilder.Entity<EntryCapture>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.Mint, e.CallMs });
            entity.Property(e => e.Mint).IsRequired().HasMaxLength(64);
            entity.Property(e => e.Key).HasMaxLength(64);
        });

        modelBuilder.Entity<XMajorDismissal>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.UserId, e.Kind, e.Handle, e.Address }).IsUnique();
            entity.Property(e => e.Handle).IsRequired().HasMaxLength(20);
            entity.Property(e => e.Kind).IsRequired().HasMaxLength(10).HasDefaultValue("account");
            entity.Property(e => e.Address).IsRequired().HasMaxLength(100).HasDefaultValue("");
        });

        modelBuilder.Entity<TrackerSuggestion>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Handle).IsRequired().HasMaxLength(20);
            entity.Property(e => e.Kind).IsRequired().HasMaxLength(30);
            entity.Property(e => e.Verdict).IsRequired().HasMaxLength(10);
            entity.Property(e => e.Text).IsRequired().HasMaxLength(600);
            entity.Property(e => e.Decision).HasMaxLength(10);
        });

        modelBuilder.Entity<ReferralCode>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.Code).IsUnique();
            entity.HasIndex(e => e.StatsToken).IsUnique();
            entity.Property(e => e.Code).IsRequired().HasMaxLength(16);
            entity.Property(e => e.Label).IsRequired().HasMaxLength(80);
            entity.Property(e => e.StatsToken).IsRequired().HasMaxLength(64);
        });

        modelBuilder.Entity<ReferralPayout>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.ReferralCodeId);
            entity.Property(e => e.Note).HasMaxLength(200);
        });

        modelBuilder.Entity<Trader>(entity =>
        {
            entity.HasKey(e => e.Id);
            // Handle is only unique per platform: a FOMO trader and a Pump
            // trader can legitimately share the same handle since they're
            // unrelated identities on unrelated platforms.
            entity.HasIndex(e => new { e.Handle, e.Platform }).IsUnique();
            entity.Property(e => e.Handle).IsRequired().HasMaxLength(100);
            entity.Property(e => e.Platform).IsRequired().HasConversion<string>();
            entity.Property(e => e.FirstSeenAt).IsRequired();
            entity.Property(e => e.LastSeenAt).IsRequired();
            entity.Property(e => e.Category).HasMaxLength(20);
            // Backs the per-alert "who follows this trader's category" lookup's join side.
            entity.HasIndex(e => e.Category);
            entity.Property(e => e.Study).HasMaxLength(10);
            entity.Property(e => e.StudyNote).HasMaxLength(1000);
            // Traders in the study (or dismissed by it) do not exist for anything users see; see Trader.Study.
            entity.HasQueryFilter(e => e.Study == null || e.Study == TraderStudyStates.Passed || e.Study == TraderStudyStates.User);
        });

        modelBuilder.Entity<CallOutcome>(entity =>
        {
            entity.HasKey(e => e.Id);
            // First post per trader per token per kind: the categorizer's dedup key.
            entity.HasIndex(e => new { e.TraderId, e.Kind, e.NetworkId, e.TokenAddress }).IsUnique();
            entity.HasIndex(e => new { e.Status, e.CalledAt });
            entity.HasIndex(e => e.CalledAt);
            entity.Property(e => e.Kind).IsRequired().HasMaxLength(10);
            entity.Property(e => e.TokenAddress).IsRequired().HasMaxLength(100);
            entity.Property(e => e.Ticker).HasMaxLength(50);
            entity.Property(e => e.Status).IsRequired().HasMaxLength(10);
            entity.Property(e => e.Source).HasMaxLength(10);
            entity.Property(e => e.EntryMode).HasMaxLength(4);

            entity.HasOne<Trader>()
                .WithMany()
                .HasForeignKey(e => e.TraderId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TraderRating>(entity =>
        {
            entity.HasKey(e => e.TraderId);
            entity.Property(e => e.AutoCategory).IsRequired().HasMaxLength(20);
            entity.Property(e => e.Basis).HasMaxLength(10);
            entity.Property(e => e.Cut).HasMaxLength(10);
            entity.Property(e => e.StatsJson).IsRequired();

            entity.HasOne(e => e.Trader)
                .WithOne()
                .HasForeignKey<TraderRating>(e => e.TraderId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<LockEvent>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.Signature).IsUnique();
            entity.HasIndex(e => e.Mint);
            entity.Property(e => e.Signature).IsRequired().HasMaxLength(100);
            entity.Property(e => e.Mint).IsRequired().HasMaxLength(64);
            entity.Property(e => e.Amount).HasColumnType("decimal(38,9)");
            entity.Property(e => e.PercentSupply).HasColumnType("decimal(18,6)");
            entity.Property(e => e.UsdValue).HasColumnType("decimal(18,2)");
            entity.Property(e => e.MarketCapUsd).HasColumnType("decimal(18,2)");
        });

        modelBuilder.Entity<UserCategoryFollow>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.UserId, e.Category }).IsUnique();
            entity.HasIndex(e => e.Category);
            entity.Property(e => e.Category).IsRequired().HasMaxLength(20);

            entity.HasOne<User>()
                .WithMany()
                .HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<UserTrader>(entity =>
        {
            entity.HasKey(e => e.Id);

            // Composite index for fast lookups: O(log n)
            entity.HasIndex(e => new { e.UserId, e.TraderId }).IsUnique();

            // Index for trader -> users lookup: O(log n)
            entity.HasIndex(e => e.TraderId);

            entity.Property(e => e.UserId).IsRequired();
            entity.Property(e => e.TraderId).IsRequired();
            entity.Property(e => e.FollowedAt).IsRequired();
            entity.Property(e => e.MinValueUsd).HasColumnType("decimal(18,2)");
            entity.Property(e => e.MinMarketCap).HasColumnType("decimal(18,2)");

            // Configure relationships
            entity.HasOne(e => e.User)
                .WithMany()
                .HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.Trader)
                .WithMany()
                .HasForeignKey(e => e.TraderId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TraderFollowExclusion>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.UserId, e.TraderId }).IsUnique();
            entity.Property(e => e.UserId).IsRequired();
            entity.Property(e => e.TraderId).IsRequired();
            entity.Property(e => e.ExcludedAt).IsRequired();

            entity.HasOne<User>()
                .WithMany()
                .HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne<Trader>()
                .WithMany()
                .HasForeignKey(e => e.TraderId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<UserChainSetting>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.UserId, e.Chain }).IsUnique();
            entity.Property(e => e.UserId).IsRequired();
            entity.Property(e => e.Chain).IsRequired().HasConversion<string>();
            entity.Property(e => e.IsDisabled).IsRequired();
            entity.Property(e => e.MinMarketCap).HasColumnType("decimal(18,2)");
            entity.Property(e => e.MinValueUsd).HasColumnType("decimal(18,2)");
            entity.Property(e => e.TrendingDisabled).IsRequired();

            entity.HasOne(e => e.User)
                .WithMany()
                .HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Notification>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Message).IsRequired();
            entity.Property(e => e.Ticker).HasMaxLength(50);
            entity.Property(e => e.Trader).HasMaxLength(100);
            entity.Property(e => e.ContractAddress).HasMaxLength(100);
            entity.Property(e => e.Chain).HasConversion<string>();
            entity.Property(e => e.Type).HasConversion<string>();
            entity.Property(e => e.Platform).IsRequired().HasConversion<string>();
            entity.Property(e => e.SentAt).IsRequired();

            entity.Property(e => e.FK_WsEvent_WsId).HasMaxLength(100);
            entity.HasIndex(e => e.FK_WsEvent_WsId).HasFilter("\"FK_WsEvent_WsId\" IS NOT NULL");

            // Index for cleanup queries (delete old notifications)
            entity.HasIndex(e => e.SentAt);

            // Index for the repeat-window throttle lookup (trader+contract+side)
            entity.HasIndex(e => new { e.Trader, e.ContractAddress, e.Type });
        });

        modelBuilder.Entity<SentMessage>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.NotificationId).IsRequired();
            entity.Property(e => e.ChatId).IsRequired();
            entity.Property(e => e.MessageId).IsRequired();
            entity.Property(e => e.SentAt).IsRequired();
            entity.Property(e => e.IsManuallyEdited).IsRequired();
            entity.Property(e => e.IsSystemEdited).IsRequired();

            // Index for finding messages by NotificationId (for editing)
            entity.HasIndex(e => e.NotificationId);

            // Configure relationship
            entity.HasOne(e => e.Notification)
                .WithMany()
                .HasForeignKey(e => e.NotificationId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SuggestedTrader>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Handle).IsRequired().HasMaxLength(100);
            entity.Property(e => e.Platform).IsRequired().HasConversion<string>();
            entity.Property(e => e.CreatedAt).IsRequired();
            // Backs the rate-limit lookup: "how many has this user made in the last 24h".
            entity.HasIndex(e => new { e.UserId, e.CreatedAt });

            entity.HasOne<User>()
                .WithMany()
                .HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AppConfig>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.Key).IsUnique();
            entity.Property(e => e.Key).IsRequired().HasMaxLength(100);
            entity.Property(e => e.Value).IsRequired();
            entity.Property(e => e.UpdatedAt).IsRequired();
        });

        modelBuilder.Entity<WsEvent>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.WsId).IsRequired().HasMaxLength(100);
            entity.HasIndex(e => e.WsId).IsUnique();
            entity.Property(e => e.Type).IsRequired().HasMaxLength(50);
            entity.Property(e => e.TradeId).HasMaxLength(100);
            entity.HasIndex(e => e.TradeId);
            entity.HasIndex(e => e.Type);
            entity.Property(e => e.ReceivedAt).IsRequired();
        });

        modelBuilder.Entity<PumpEvent>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.ExternalId).IsRequired().HasMaxLength(100);
            entity.HasIndex(e => e.ExternalId).IsUnique();
            entity.Property(e => e.Kind).IsRequired().HasMaxLength(20);
            entity.HasIndex(e => e.Kind);
            entity.Property(e => e.ReceivedAt).IsRequired();
        });

        modelBuilder.Entity<ConfluenceAlert>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.TokenAddress).IsRequired().HasMaxLength(100);
            entity.Property(e => e.Ticker).HasMaxLength(50);
            entity.Property(e => e.WindowStartedAt).IsRequired();
            entity.Property(e => e.FiredAt).IsRequired();
            entity.HasIndex(e => new { e.TokenAddress, e.FiredAt });
        });

        modelBuilder.Entity<PendingPayment>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.WalletPublicKey);
            entity.HasIndex(e => new { e.IsConfirmed, e.ExpiresAt });
            entity.Property(e => e.ChatId).IsRequired();
            entity.Property(e => e.WalletPublicKey).IsRequired().HasMaxLength(100);
            entity.Property(e => e.WalletPrivateKey).IsRequired().HasMaxLength(200);
            entity.Property(e => e.AmountSol).IsRequired();
            entity.Property(e => e.SolPriceUsd).HasColumnType("decimal(18,4)");
            entity.Property(e => e.AmountUsdc).HasColumnType("decimal(18,2)");
            entity.Property(e => e.PaidCurrency).HasMaxLength(10);
            entity.Property(e => e.PaidAmount).HasColumnType("decimal(28,9)");
            entity.Property(e => e.SweepSignature).HasMaxLength(120);
            entity.Property(e => e.CreatedAt).IsRequired();
            entity.Property(e => e.ExpiresAt).IsRequired();
            entity.Property(e => e.IsConfirmed).IsRequired();
        });
    }
}
