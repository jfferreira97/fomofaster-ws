using Microsoft.EntityFrameworkCore;
using TelegramBot.Data;
using TelegramBot.Models;

namespace TelegramBot.Services;

public class AppConfigService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<AppConfigService> _logger;

    private static readonly Dictionary<string, string> Defaults = new()
    {
        ["TreasuryWalletAddress"]  = "",
        ["SubscriptionPriceSol"]   = "0.3",
        ["SubscriptionDays"]       = "30",
        ["NewBotTrialHours"]       = "12",
        ["ConfluenceEnabled"]                  = "true",
        ["ConfluenceMinTraders"]               = "3",
        ["ConfluenceWindowMinutes"]            = "30",
        ["ConfluenceRolloverEnabled"]          = "true",
        ["ConfluenceRolloverSteps"]            = "15,15",
        ["ConfluenceRealertDebounceSeconds"]   = "60",
        ["TraderCategorizerIntervalHours"]     = "24",
        ["FomoRealizedPnlStartDate"]           = "2026-08-01",
        // Rollout switch for pump transactions: off | owner (canary: a sample goes to PumpTradeCanaryChatId only) | on (everyone who follows the trader and has the setting on)
        ["PumpTradeAlerts"]                    = "owner",
        ["PumpTradeCanaryChatId"]              = "",
    };

    public AppConfigService(IServiceProvider serviceProvider, ILogger<AppConfigService> logger)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    public async Task<string?> GetAsync(string key)
    {
        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var config = await db.AppConfigs.FirstOrDefaultAsync(c => c.Key == key);
        return config?.Value;
    }

    public async Task SetAsync(string key, string value, string? description = null)
    {
        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var config = await db.AppConfigs.FirstOrDefaultAsync(c => c.Key == key);

        if (config == null)
        {
            config = new AppConfig { Key = key, Description = description };
            db.AppConfigs.Add(config);
        }

        config.Value = value;
        config.UpdatedAt = DateTime.UtcNow;
        if (description != null) config.Description = description;

        await db.SaveChangesAsync();
        _logger.LogInformation("Config updated: {Key}", key);
    }

    public async Task<List<AppConfig>> GetAllAsync()
    {
        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.AppConfigs.OrderBy(c => c.Key).ToListAsync();
    }

    public async Task SeedDefaultsAsync()
    {
        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        foreach (var (key, defaultValue) in Defaults)
        {
            if (!await db.AppConfigs.AnyAsync(c => c.Key == key))
            {
                db.AppConfigs.Add(new AppConfig
                {
                    Key = key,
                    Value = defaultValue,
                    Description = key switch
                    {
                        "TreasuryWalletAddress" => "Solana wallet address to sweep payments into",
                        "SubscriptionPriceSol"  => "SOL required for one subscription period (its length is SubscriptionDays)",
                        "SubscriptionDays"      => "Days of full access one payment (or a dashboard grant) buys; renewals stack on top of the time left",
                        "NewBotTrialHours"      => "Hours of free full-detail alerts granted once, on a user's first /start on the new bot (only if not already subscribed)",
                        "ConfluenceEnabled"                => "Enable TRENDING confluence alerts (multiple followed traders buying the same token)",
                        "ConfluenceMinTraders"             => "Minimum distinct traders buying the same token to trigger a TRENDING alert",
                        "ConfluenceWindowMinutes"          => "Initial confluence window length in minutes",
                        "ConfluenceRolloverEnabled"        => "If true, each NEW trader buying extends the window (sells never extend)",
                        "ConfluenceRolloverSteps"          => "Comma-separated extension minutes per new trader after the first (last value repeats). Empty = extend by full window length",
                        "ConfluenceRealertDebounceSeconds" => "Minimum seconds between re-alerts for the same token",
                        "FomoRealizedPnlStartDate"         => "FOMO traders' PnL counts only their trades from this date (yyyy-MM-dd), or from when they were added if later. Applied on the next re-rate",
                        "PumpTradeAlerts"                  => "Pump transactions rollout: off | owner (canary sample to PumpTradeCanaryChatId only) | on (all followers with the setting enabled)",
                        "PumpTradeCanaryChatId"            => "Telegram chat id that receives the pump-transaction canary sample while PumpTradeAlerts=owner",
                        "TraderCategorizerIntervalHours"   => "Hours between trader re-categorization runs (replays the last 30 days of theses/callouts/buys). 0 = off; the dashboard's Run now still works",
                        _ => null
                    },
                    UpdatedAt = DateTime.UtcNow
                });
            }
        }

        await db.SaveChangesAsync();
    }

    public async Task<string?> GetTreasuryWalletAsync() => await GetAsync("TreasuryWalletAddress");

    public async Task<decimal> GetSubscriptionPriceSolAsync()
    {
        var raw = await GetAsync("SubscriptionPriceSol");
        return decimal.TryParse(raw, out var val) ? val : 0.3m;
    }

    public async Task<int> GetSubscriptionDaysAsync()
    {
        var raw = await GetAsync("SubscriptionDays");
        return int.TryParse(raw, out var val) && val > 0 ? val : 30;
    }

    public async Task<int> GetNewBotTrialHoursAsync()
    {
        var raw = await GetAsync("NewBotTrialHours");
        return int.TryParse(raw, out var val) && val > 0 ? val : 12;
    }

    // Signing key for the manage-page session cookie (HMAC over "chatId|expiry"). Generated
    // once on first use and persisted — not a static Default because it must be random per
    // deployment, not a shared hardcoded value.
    public async Task<byte[]> GetOrCreateWebSessionSecretAsync()
    {
        var existing = await GetAsync("WebSessionSecret");
        if (!string.IsNullOrEmpty(existing))
            return Convert.FromBase64String(existing);

        var secret = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        await SetAsync("WebSessionSecret", Convert.ToBase64String(secret), "Signing key for manage-page session cookies (auto-generated, do not share)");
        return secret;
    }
}
