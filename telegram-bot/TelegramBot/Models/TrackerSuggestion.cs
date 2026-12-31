namespace TelegramBot.Models;

// One line of the daily review of the X accounts (xmajor-sidecar/review.cjs): what it suggests for an account, and what the admin
// decided. DecidedAt null = still waiting; the counts in the Telegram message and the box in the Trackers tab are just these rows.
public class TrackerSuggestion
{
    public int Id { get; set; }
    public string Handle { get; set; } = string.Empty;
    public DateTime Round { get; set; }                      // the day of the review
    public string Kind { get; set; } = string.Empty;         // why it was picked: deployer, pushes new coins...
    public string Verdict { get; set; } = "remove";          // remove, mute (no alerts on new coins) or unmute
    public string Text { get; set; } = string.Empty;
    public bool Muted { get; set; }                          // new coins were already muted by the review itself
    public string? Decision { get; set; }                    // remove, mute, unmute or keep
    public DateTime? DecidedAt { get; set; }
}
