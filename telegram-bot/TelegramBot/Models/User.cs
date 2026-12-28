namespace TelegramBot.Models;

public class User
{
    public int Id { get; set; }
    public long ChatId { get; set; }
    public string? Username { get; set; }
    public string? FirstName { get; set; }
    public DateTime JoinedAt { get; set; }
    public bool IsActive { get; set; }

    // Touched on every inbound message/button tap (see TelegramBotPollingService.HandleUpdateAsync).
    // IsActive only tells you Telegram-confirmed-unreachable (blocked/deleted); this is the only
    // signal for "still reachable but hasn't touched the bot in months."
    public DateTime? LastActiveAt { get; set; }

    // Auto-follow: whether newly-discovered traders on each platform get auto-followed.
    // AutoFollowFomoTraders was formerly the single global AutoFollowNewTraders column —
    // renamed (not a new column) so existing users' preference carries over as their FOMO
    // setting. AutoFollowPumpTraders is genuinely new and defaults off (see migration).
    public bool AutoFollowFomoTraders { get; set; }
    public bool AutoFollowPumpTraders { get; set; }

    // Notification-type preferences. FOMO's Buy and Sell are deliberately one combined
    // toggle, not two — they're the same "trade activity" concern to a subscriber.
    public bool NotifyFomoBuySell { get; set; } = true;
    public bool NotifyFomoThesis { get; set; } = true;

    // Covers Callout, Repost, AND Reply — bundled under one toggle by design, since to a
    // subscriber they're all just "pump activity from people you follow."
    public bool NotifyPumpCallouts { get; set; } = true;

    // Pump's counterpart to NotifyFomoBuySell: buys/sells by pump.fun traders the user follows.
    // Existing users were seeded from NotifyPumpCallouts (see the AddNotifyPumpBuySell migration),
    // i.e. anyone who already gets pump activity gets pump transactions by default.
    public bool NotifyPumpBuySell { get; set; } = true;

    public bool NotifyTrending { get; set; } = true;

    // Lock alerts: a new Streamflow lock on a Solana token (StreamflowLockService), with this user's own limits. Null = no
    // limit. Paid and trial users get the full alert, free users the hidden one, like every other alert.
    public bool NotifyLocks { get; set; } = true;
    // X Major Interaction alerts in Telegram (a big X account touching an existing project); the user's own mutes are XMajorDismissals.
    public bool NotifyXMajor { get; set; } = true;
    // Perps alerts (PerpService): positions of the traders the user follows, from the position size they set, and several traders on
    // the same side of a market. Separate from the coin settings: a perp has no market cap and no contract.
    public bool NotifyPerps { get; set; } = true;
    public bool NotifyPerpTrending { get; set; } = true;
    public decimal PerpMinUsd { get; set; } = 1000m;
    // First setup (SetupService): 0 = done, 1 = not done but alerts keep coming, 2 = not done and nothing is sent yet.
    public int SetupState { get; set; }
    // While SetupState is 2: when the alerts start by themselves with what is on in the menu (null = only when they save), and what
    // they have switched on so far, comma separated (null = nothing touched, the defaults).
    public DateTime? SetupDueAt { get; set; }
    public string? SetupDraft { get; set; }
    // Features being tried before everyone gets them, comma separated ("xmajor"). The owner always has every one.
    public string? Features { get; set; }
    public decimal? LockMinPercent { get; set; } = 2m;        // % of the token's supply locked (default raised from 1 on 2026-11-15)
    public int? LockMinDays { get; set; } = 30;               // how long until it is fully unlocked (default raised from 7)
    public decimal? LockMinMarketCap { get; set; }
    public decimal? LockMaxMarketCap { get; set; }
    public int? LockMaxTokenAgeHours { get; set; }

    public int RepeatWindowMinutes { get; set; } = 0;
    public bool IsRegisteredNurse { get; set; }
    public bool IsRN4L { get; set; }
    public DateTime? RNExpiresAt { get; set; }

    // Minimum age of a token, in minutes, for an alert to reach this user (0 = no minimum). A per-chain value in UserChainSetting
    // overrides it for that chain. A token DexScreener has no pair for yet counts as brand new.
    public int MinTokenAgeMinutes { get; set; }

    // Set the moment this chat sends anything to the NEW bot (the GROUPCHAT relaunch,
    // migrating off the old bot token). Same ChatId either way — Telegram private-chat
    // ids are per-user, not per-bot — so this is purely a routing flag: false = still
    // only reachable via the deprecated bot, true = message via the new bot instead.
    public bool IsOnNewBot { get; set; }

    // One-shot free trial, on the NEW bot only: a brand-new user's starts when their alerts do (SetupService), an old-bot
    // user migrating over gets it on their first /start (TelegramBotPollingService). Null = never granted. Non-null and in the future = full
    // (non-obfuscated) alerts, same as an active subscription — see TelegramService's
    // HasFullAccess. Non-null and in the past = trial used up; never re-granted since the
    // grant check requires this to still be null.
    public DateTime? TrialExpiresAt { get; set; }

    // Flips true once PaymentPollerService has sent the "your trial ended" notice for this
    // expiry, so that one-time message doesn't re-fire on every subsequent poll tick.
    public bool TrialExpiryNotified { get; set; }

    // The referral code this user came in with (link or /ref): the first one wins and it is never replaced. Null = none.
    public string? ReferredByCode { get; set; }
    public DateTime? ReferredAt { get; set; }
}
