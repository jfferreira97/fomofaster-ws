namespace TelegramBot.Models;

public class Trader
{
    public int Id { get; set; }
    public string Handle { get; set; } = string.Empty; // e.g., "frankdegods"
    public Platform Platform { get; set; } = Platform.Fomo;
    public DateTime FirstSeenAt { get; set; }
    public DateTime LastSeenAt { get; set; }

    // Effective category (see TraderCategories): what /manage shows and what category followers
    // are routed by. Set by TraderCategorizerService from the trader's own record unless an admin
    // moved them by hand (IsManuallyRecategorized), in which case the job leaves it alone and only
    // refreshes TraderRating.AutoCategory. Null = never categorized, treated as "unrated".
    public string? Category { get; set; }
    public bool IsManuallyRecategorized { get; set; }
    public DateTime? CategorizedAt { get; set; }

    // Pump traders: public PnL re-pulled daily by TraderCategorizerService from pump.fun's own
    // per-wallet PnL leaderboard and portfolio APIs (their numbers, not ours).
    public string? Wallet { get; set; }
    public string? PumpUserId { get; set; }
    public double? Pnl30dUsd { get; set; }
    public double? Pnl7dUsd { get; set; }
    public int? PnlRank30d { get; set; }
    public double? PortfolioPnlUsd { get; set; }
    public DateTime? PnlUpdatedAt { get; set; }

    // FOMO traders: our own count, rebuilt daily from the buys and sells we've captured since
    // FirstSeenAt. Realized profit on positions they opened and closed since then; FOMO has no
    // public PnL we can read without a logged-in session.
    public double? OwnRealizedUsd { get; set; }
    public int? OwnClosedPositions { get; set; }
    public DateTime? OwnPnlSince { get; set; }   // first day counted: FomoRealizedPnlStartDate or FirstSeenAt, whichever is later

    // Trader study (TraderStudyService): null = an ordinary trader. "study" = picked by the study, followed by our pump.fun account and
    // measured (entry 2 s after their first buy and 2 s after their callout), but hidden from users: no alerts, lists, categories or
    // trending. "dismissed" = the study found no edge from +2 s, unfollowed and still hidden (kept so it is never picked again).
    // "passed" = the study promoted them; "user" = a user added or followed them while in study or dismissed. Both of those are ordinary.
    // The hiding is a global query filter (AppDbContext); the study, the categorizer and handle lookups use IgnoreQueryFilters.
    public string? Study { get; set; }
    public DateTime? StudyStartedAt { get; set; }
    public DateTime? StudyEndedAt { get; set; }
    public string? StudyNote { get; set; }   // why picked, then the A/B numbers behind the decision
}

public static class TraderStudyStates
{
    public const string Study = "study";
    public const string Dismissed = "dismissed";
    public const string Passed = "passed";
    public const string User = "user";
}
