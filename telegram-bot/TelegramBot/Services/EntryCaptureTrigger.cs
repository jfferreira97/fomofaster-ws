using System.Collections.Concurrent;
using System.Net.Http.Json;

namespace TelegramBot.Services;

// Asks pump-ws-sidecar (127.0.0.1:8142) to record a coin's trades for 10 minutes after a tracked FOMO trader's thesis or first buy, so the
// trader ratings can replay a follower who buys 1.5 s later (see EntryCapture). Fire-and-forget: never waits, never throws, short timeout.
// One request per trader, coin and kind per 24 h, so add-on buys do not start more watches.
public static class EntryCaptureTrigger
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(3) };
    private static readonly ConcurrentDictionary<string, DateTime> Sent = new();
    private const int SolanaNetworkId = 1399811149;

    public static void Watch(string trader, string wsType, int networkId, string mint, DateTime? createdAtUtc, string wsId)
    {
        try
        {
            if (networkId != SolanaNetworkId || string.IsNullOrEmpty(mint) || string.IsNullOrEmpty(trader)) return;
            if (wsType is not ("thesis" or "swap_buy")) return;
            var now = DateTime.UtcNow;
            var key = $"{trader.ToLowerInvariant()}|{mint}|{(wsType == "thesis" ? "t" : "b")}";
            if (Sent.TryGetValue(key, out var at) && now - at < TimeSpan.FromHours(24)) return;
            Sent[key] = now;
            if (Sent.Count > 5000)
                foreach (var k in Sent.Where(x => now - x.Value > TimeSpan.FromHours(24)).Select(x => x.Key).ToList()) Sent.TryRemove(k, out _);

            var created = createdAtUtc is { } c ? DateTime.SpecifyKind(c, DateTimeKind.Utc) : now;
            var callMs = new DateTimeOffset(created).ToUnixTimeMilliseconds();
            var body = new { mint, callMs, key = ("fomo:" + wsId).Length <= 64 ? "fomo:" + wsId : ("fomo:" + wsId)[..64] };
            _ = Task.Run(async () =>
            {
                try { using var _ = await Http.PostAsJsonAsync("http://127.0.0.1:8142/watch", body); }
                catch { /* the sidecar is down or busy: this call just has no 1-second path */ }
            });
        }
        catch { /* never in the way of the alert */ }
    }

    // A pump.fun trader in the trader study bought a coin: record its trades from the buy, so the study can replay a follower who buys
    // 2 s after the trader's first buy (metric A). First buy per trader and coin per 24 h; at most 400 a day, since each one becomes a
    // replay with a candle fetch in the next categorizer run. Key "pb:" + the transaction, which the categorizer joins on.
    private static int _studyDay = -1, _studyToday;
    public static void WatchStudyBuy(string trader, string mint, DateTime createdAtUtc, string tx)
    {
        try
        {
            if (string.IsNullOrEmpty(mint) || string.IsNullOrEmpty(trader) || string.IsNullOrEmpty(tx)) return;
            var now = DateTime.UtcNow;
            var key = $"pb|{trader.ToLowerInvariant()}|{mint}";
            if (Sent.TryGetValue(key, out var at) && now - at < TimeSpan.FromHours(24)) return;
            lock (Sent)
            {
                if (_studyDay != now.DayOfYear) { _studyDay = now.DayOfYear; _studyToday = 0; }
                if (_studyToday >= 400) return;
                _studyToday++;
            }
            Sent[key] = now;
            var callMs = new DateTimeOffset(DateTime.SpecifyKind(createdAtUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
            var body = new { mint, callMs, key = StudyKey(tx) };
            _ = Task.Run(async () =>
            {
                try { using var _ = await Http.PostAsJsonAsync("http://127.0.0.1:8142/watch", body); }
                catch { /* the sidecar is down or busy: this buy just has no 1-second path */ }
            });
        }
        catch { /* never in the way of the alert */ }
    }

    public static string StudyKey(string tx) => "pb:" + (tx.Length > 61 ? tx[..61] : tx);
}
