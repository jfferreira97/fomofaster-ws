namespace TelegramBot.Models;

public class UserChainSetting
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public Chain Chain { get; set; }

    // true = no notifications on this chain for this user at all, regardless of MinMarketCap.
    public bool IsDisabled { get; set; }

    // Only deliver Buy/Sell/Callout-style notifications on this chain when the token's
    // market cap at notification time is at or above this. Null = no minimum. Mirrors
    // UserTrader.MinValueUsd's semantics but keyed by chain instead of by trader. A trader's own MinMarketCap wins over this one.
    public decimal? MinMarketCap { get; set; }

    // Independent of IsDisabled: lets a user keep a chain fully on for Buy/Sell/Callout while
    // muting just its Trending signal (or vice versa isn't possible — IsDisabled always wins).
    public bool TrendingDisabled { get; set; }

    // Minimum token age in minutes for this chain only. Null = follow the user's own MinTokenAgeMinutes; 0 = no minimum here
    // even if the user has a general one.
    public int? MinTokenAgeMinutes { get; set; }

    // Minimum trade size in USD on this chain: Buy/Sell/Callout alerts with a known dollar amount under it are not sent. Null = no minimum.
    // Same rule as UserTrader.MinValueUsd, but for every trader on the chain at once. A trader's own MinValueUsd wins over this one.
    public decimal? MinValueUsd { get; set; }

    public User User { get; set; } = null!;
}
