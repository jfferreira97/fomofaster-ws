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
        ["SubscriptionPriceUsd"]   = "",
        ["SubscriptionDays"]       = "30",
        ["NewBotTrialHours"]       = "12",
        ["ConfluenceEnabled"]                  = "true",
        ["ConfluenceMinTraders"]               = "3",
        ["ConfluenceWindowMinutes"]            = "30",
        ["ConfluenceRolloverEnabled"]          = "true",
        ["ConfluenceRolloverSteps"]            = "15,15",
        ["ConfluenceRealertDebounceSeconds"]   = "60",
        [TrendingTunerService.EnabledKey]      = "true",
        [TrendingTunerService.TargetKey]       = "25",
        ["TraderCategorizerIntervalHours"]     = "24",
        ["FomoRealizedPnlStartDate"]           = "2026-08-01",
        // Rollout switch for pump transactions: off | owner (canary: a sample goes to PumpTradeCanaryChatId only) | on (everyone who follows the trader and has the setting on)
        ["PumpTradeAlerts"]                    = "owner",
        ["PumpTradeCanaryChatId"]              = "",
        // Rollout switch for perps alerts: off | owner (the owner and users with the "perps" feature) | on
        [PerpService.ModeKey]                  = "off",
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
                        "SubscriptionPriceSol"  => PriceSolDescription,
                        "SubscriptionPriceUsd"  => PriceUsdDescription,
                        "SubscriptionDays"      => "Days of full access one payment (or a dashboard grant) buys; renewals stack on top of the time left",
                        "NewBotTrialHours"      => "Hours of free full-detail alerts granted once, on a user's first /start on the new bot (only if not already subscribed)",
                        "ConfluenceEnabled"                => "Enable TRENDING confluence alerts (multiple followed traders buying the same token)",
                        "ConfluenceMinTraders"             => "Minimum distinct traders buying the same token to trigger a TRENDING alert",
                        "ConfluenceWindowMinutes"          => "Initial confluence window length in minutes",
                        "ConfluenceRolloverEnabled"        => "If true, each NEW trader buying extends the window (sells never extend)",
                        "ConfluenceRolloverSteps"          => "Comma-separated extension minutes per new trader after the first (last value repeats). Empty = extend by full window length",
                        TrendingTunerService.EnabledKey    => "If true, the worst-graded traders do not count towards TRENDING (updated daily) and ConfluenceMinTraders is set weekly to send about TrendingTargetPerDay alerts",
                        TrendingTunerService.TargetKey     => "TRENDING alerts a day the weekly threshold aims for (an average: busy days send more)",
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

    public const string PriceSolDescription = "SOL required for one subscription period (its length is SubscriptionDays). Overwritten every minute while SubscriptionPriceUsd is set";
    public const string PriceUsdDescription = "Price in USD for one subscription period. When set above 0, SubscriptionPriceSol is recalculated every minute from it at the live SOL price, rounded down to 0.01 SOL. Empty or 0 = the price is fixed in SOL";

    // The USD price, or null when the price is fixed in SOL.
    public async Task<decimal?> GetSubscriptionPriceUsdAsync()
    {
        var raw = await GetAsync("SubscriptionPriceUsd");
        return decimal.TryParse(raw, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var val) && val > 0 ? val : null;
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

    // Config values that must never leave the server: the dashboard's config list masks them and refuses to overwrite them.
    public const string SweepFeePayerPrivateKeyKey = "SweepFeePayerPrivateKey";
    public const string SweepFeePayerAddressKey = "SweepFeePayerAddress";
    public static readonly HashSet<string> SecretKeys = new(StringComparer.OrdinalIgnoreCase) { "WebSessionSecret", SweepFeePayerPrivateKeyKey };

    private readonly SemaphoreSlim _feePayerLock = new(1, 1);

    // The gas wallet ("fee payer"): a hot wallet the app owns, funded by the owner with a little SOL, that pays the fees and the
    // token-account rent for sweeps, so payment wallets need no SOL of their own. Generated on first use and kept here, like the
    // web session secret. An existing key is never replaced.
    public async Task<Solnet.Wallet.Account> GetOrCreateSweepFeePayerAsync()
    {
        await _feePayerLock.WaitAsync();
        try
        {
            var existing = await GetAsync(SweepFeePayerPrivateKeyKey);
            var address = await GetAsync(SweepFeePayerAddressKey);
            if (!string.IsNullOrEmpty(existing) && !string.IsNullOrEmpty(address))
                return new Solnet.Wallet.Account(Convert.FromBase64String(existing), new Solnet.Wallet.PublicKey(address).KeyBytes);

            if (!string.IsNullOrEmpty(existing))
                throw new InvalidOperationException("SweepFeePayerPrivateKey is set but SweepFeePayerAddress is missing; refusing to generate a new wallet over it");

            var (pub, priv) = SubscriptionService.GenerateSolanaKeypair();
            await SetAsync(SweepFeePayerPrivateKeyKey, priv, "Private key of the gas wallet that pays sweep fees and rent (auto-generated, do not share)");
            await SetAsync(SweepFeePayerAddressKey, pub, "Address of the gas wallet: send it a little SOL (about 0.05) so sweeps can pay their fees");
            _logger.LogInformation("Generated the sweep gas wallet {Address}", pub);
            return new Solnet.Wallet.Account(Convert.FromBase64String(priv), new Solnet.Wallet.PublicKey(pub).KeyBytes);
        }
        finally { _feePayerLock.Release(); }
    }

    public async Task<string> GetOrCreateSweepFeePayerAddressAsync() => (await GetOrCreateSweepFeePayerAsync()).PublicKey.Key;
}
