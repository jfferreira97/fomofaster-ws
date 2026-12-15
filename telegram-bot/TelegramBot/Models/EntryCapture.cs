namespace TelegramBot.Models;

// A coin's price path right after a call, recorded by pump-ws-sidecar from pump.fun's live trade stream (10 minutes from the call).
// PathJson: {"first": ms of the first trade heard, "pts": [[chain timestamp ms, price usd, market cap usd | null], ...]}, trades that set a
// new high or low, one per 5 s, and the first of each of the first 5 seconds. The categorizer's replay turns it into 1-second bars.
public class EntryCapture
{
    public int Id { get; set; }
    public string Mint { get; set; } = string.Empty;
    public int NetworkId { get; set; }
    public long CallMs { get; set; }
    public string? Key { get; set; }
    public string PathJson { get; set; } = "{}";
    public DateTime CapturedAt { get; set; }
}
