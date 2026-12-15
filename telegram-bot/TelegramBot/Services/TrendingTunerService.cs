using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TelegramBot.Models;

namespace TelegramBot.Services;

/// <summary>
/// Keeps TRENDING worth reading, by itself. Two things, both learned from the trades already stored:
///  - every day, which traders do not count towards it: each one is graded on what copying their buys over the last
///    21 days would have done, and the worst 30% are left out. They are graded again the next day like everyone else,
///    so a trader who gets better counts again. Their own alerts to their followers are not touched.
///  - every week, how many traders it takes (ConfluenceMinTraders): the number that would have sent about
///    TargetPerDay alerts a day over the last week with that list.
/// Grades come from each trader's own buys and not from the trending alerts they were in: in the backtest of
/// 2026-12-11 (Oct 20 to Dec 11) the first carried over from one month to the next and the second hardly did.
/// </summary>
public class TrendingTunerService : BackgroundService
{
    private const int LearnDays = 21;
    private const int ReplayDays = 7;
    private const int MinBuys = 20;            // fewer graded buys than this = not enough to judge, they count
    private const double DropShare = 0.30;
    private const int Shrink = 25;             // pulls a short record towards everyone's average
    private const int MinTradersLow = 5, MinTradersHigh = 10;
    private const int MinGradedTraders = 60;   // fewer than this means the data is broken: keep yesterday's list

    private const string ExcludedKey = "TrendingExcludedTraders";
    private const string RunAtKey = "TrendingTunedAt";
    private const string ThresholdAtKey = "TrendingThresholdSetAt";
    public const string EnabledKey = "TrendingAutoTune";
    public const string TargetKey = "TrendingTargetPerDay";

    private readonly AppConfigService _config;
    private readonly ILogger<TrendingTunerService> _logger;
    private readonly TaskCompletionSource _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile HashSet<string> _excluded = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _enabled = true;

    public TrendingTunerService(AppConfigService config, ILogger<TrendingTunerService> logger)
    {
        _config = config;
        _logger = logger;
    }

    /// <summary>Done once the saved list is in memory (right after startup).</summary>
    public Task Loaded => _loaded.Task;

    public bool Counts(Platform platform, string handle) => !_enabled || !_excluded.Contains(KeyOf(platform.ToString(), handle));

    private static string KeyOf(string platform, string handle) => $"{platform}|{handle}";

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try
        {
            var saved = await _config.GetAsync(ExcludedKey);
            if (!string.IsNullOrEmpty(saved))
                _excluded = new HashSet<string>(JsonSerializer.Deserialize<string[]>(saved) ?? [], StringComparer.OrdinalIgnoreCase);
            _enabled = await IsEnabledAsync();
        }
        catch (Exception ex) { _logger.LogError(ex, "Could not load the list of traders left out of trending"); }
        finally { _loaded.TrySetResult(); }

        try { await Task.Delay(TimeSpan.FromSeconds(20), ct); } catch (OperationCanceledException) { return; }

        while (!ct.IsCancellationRequested)
        {
            var wait = TimeSpan.FromMinutes(5);
            try
            {
                _enabled = await IsEnabledAsync();
                if (_enabled && await DueAsync(RunAtKey, TimeSpan.FromDays(1)))
                    await Task.Run(() => RunAsync(ct), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Trending tuning failed, keeping the current list");
                wait = TimeSpan.FromHours(1);
            }
            try { await Task.Delay(wait, ct); } catch (OperationCanceledException) { return; }
        }
    }

    private async Task<bool> IsEnabledAsync() =>
        !string.Equals(await _config.GetAsync(EnabledKey), "false", StringComparison.OrdinalIgnoreCase);

    private async Task<bool> DueAsync(string key, TimeSpan every) =>
        !DateTime.TryParse(await _config.GetAsync(key), CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var last)
        || DateTime.UtcNow - last >= every;

    private enum Kind : byte { Sell, Buy, Callout }
    private readonly record struct Ev(long T, string Trader, string Token, Kind Kind, double Price);

    private async Task RunAsync(CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        var events = Load(started.AddDays(-LearnDays), ct);
        var nowMs = new DateTimeOffset(started).ToUnixTimeMilliseconds();

        var grades = Grade(events, nowMs);
        if (grades.Count < MinGradedTraders)
        {
            _logger.LogWarning("Trending tuning: only {Count} traders could be graded, keeping the current list", grades.Count);
            await _config.SetAsync(RunAtKey, started.ToString("o"), "Set by the trending tuner after each daily run");
            return;
        }

        var worst = grades.OrderBy(g => g.Value).Take((int)(grades.Count * DropShare)).Select(g => g.Key).ToList();
        var next = new HashSet<string>(worst, StringComparer.OrdinalIgnoreCase);
        var before = _excluded;
        _excluded = next;
        await _config.SetAsync(ExcludedKey, JsonSerializer.Serialize(worst), "Traders left out of TRENDING today, worst first (set daily by the trending tuner)");
        _logger.LogInformation("Trending tuning: {Out} of {Graded} graded traders do not count ({New} new, {Back} count again)",
            worst.Count, grades.Count, worst.Count(k => !before.Contains(k)), before.Count(k => !next.Contains(k)));

        if (await DueAsync(ThresholdAtKey, TimeSpan.FromDays(7)))
            await SetThresholdAsync(events, next, nowMs, started);

        await _config.SetAsync(RunAtKey, started.ToString("o"), "Set by the trending tuner after each daily run");
        _logger.LogInformation("Trending tuning done in {Seconds:0.0}s over {Events} trades", (DateTime.UtcNow - started).TotalSeconds, events.Count);
    }

    // ---- data -------------------------------------------------------------------------------------------------------

    private static List<Ev> Load(DateTime since, CancellationToken ct)
    {
        var list = new List<Ev>(500_000);
        var from = since.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        using var con = new SqliteConnection("Data Source=fomofaster_ws.db;Mode=ReadOnly");
        con.Open();

        using (var cmd = con.CreateCommand())
        {
            cmd.CommandTimeout = 120;
            cmd.CommandText = """
                SELECT ActorHandle, CoinMint, ReceivedAt, CreatedAt, Kind,
                       json_extract(RawJson, '$.trade.isBuy'), json_extract(RawJson, '$.trade.priceUsd')
                FROM PumpEvents
                WHERE ReceivedAt >= $from AND Kind IN ('trade', 'callout') AND ActorHandle IS NOT NULL AND CoinMint IS NOT NULL
                """;
            cmd.Parameters.AddWithValue("$from", from);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                ct.ThrowIfCancellationRequested();
                var t = Ms(r.GetString(2));
                if (!r.IsDBNull(3) && t - Ms(r.GetString(3)) > 120_000) continue;   // caught up late: never was a live alert
                var callout = r.GetString(4) == "callout";
                if (!callout && r.IsDBNull(5)) continue;
                list.Add(new Ev(t, KeyOf(nameof(Platform.Pump), r.GetString(0)), r.GetString(1),
                    callout ? Kind.Callout : r.GetInt64(5) != 0 ? Kind.Buy : Kind.Sell,
                    callout || r.IsDBNull(6) ? 0 : r.GetDouble(6)));
            }
        }

        using (var cmd = con.CreateCommand())
        {
            cmd.CommandTimeout = 120;
            cmd.CommandText = """
                SELECT UserHandle, TokenAddress, ReceivedAt, Type, CAST(Price AS REAL)
                FROM WsEvents
                WHERE ReceivedAt >= $from AND Type IN ('swap_buy', 'swap_sell') AND UserHandle IS NOT NULL AND TokenAddress IS NOT NULL
                """;
            cmd.Parameters.AddWithValue("$from", from);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                ct.ThrowIfCancellationRequested();
                list.Add(new Ev(Ms(r.GetString(2)), KeyOf(nameof(Platform.Fomo), r.GetString(0)), r.GetString(1),
                    r.GetString(3) == "swap_buy" ? Kind.Buy : Kind.Sell, r.IsDBNull(4) ? 0 : r.GetDouble(4)));
            }
        }

        list.Sort((a, b) => a.T.CompareTo(b.T));
        return list;
    }

    private static long Ms(string stored) => new DateTimeOffset(DateTime.Parse(stored, CultureInfo.InvariantCulture,
        DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal)).ToUnixTimeMilliseconds();

    // ---- which traders ----------------------------------------------------------------------------------------------

    // Average result of copying each trader's buys and callouts (first one per token per day), pulled towards everyone's average.
    private static Dictionary<string, double> Grade(List<Ev> events, long nowMs)
    {
        var tape = new Dictionary<string, List<(long T, double P)>>();
        foreach (var e in events)
        {
            if (e.Price <= 0) continue;
            if (!tape.TryGetValue(e.Token, out var l)) tape[e.Token] = l = new();
            l.Add((e.T, e.Price));
        }

        var last = new Dictionary<(string, string), long>();
        var sums = new Dictionary<string, (double Sum, int N)>(StringComparer.OrdinalIgnoreCase);
        double total = 0; var count = 0;
        foreach (var e in events)
        {
            if (e.Kind == Kind.Sell || e.T > nowMs - 3_600_000) continue;
            var key = (e.Trader, e.Token);
            if (last.TryGetValue(key, out var prev) && e.T - prev < 86_400_000) continue;
            last[key] = e.T;
            if (!tape.TryGetValue(e.Token, out var prices) || CopyResult(prices, e.T) is not { } result) continue;
            var s = sums.GetValueOrDefault(e.Trader);
            sums[e.Trader] = (s.Sum + result, s.N + 1);
            total += result; count++;
        }
        if (count == 0) return new();
        var mean = total / count;
        return sums.Where(s => s.Value.N >= MinBuys)
            .ToDictionary(s => s.Key, s => (s.Value.Sum + Shrink * mean) / (s.Value.N + Shrink), StringComparer.OrdinalIgnoreCase);
    }

    // Buy at the first trade at least 5 s later, then +50%, -40% or an hour, whichever comes first. Null = too little traded to tell.
    private static double? CopyResult(List<(long T, double P)> prices, long t)
    {
        int lo = 0, hi = prices.Count;
        while (lo < hi) { var mid = (lo + hi) / 2; if (prices[mid].T < t + 5_000) lo = mid + 1; else hi = mid; }
        if (lo >= prices.Count || prices[lo].T > t + 180_000) return null;
        var entry = prices[lo].P;
        var seen = 0; double end = 1; double? result = null;
        for (var i = lo + 1; i < prices.Count && prices[i].T < t + 3_600_000; i++)
        {
            var x = prices[i].P / entry;
            if (x > 30 || (x < .02 && seen < 1)) continue;   // a bad price, not a move
            seen++; end = x;
            if (result == null) { if (x >= 1.5) result = .5; else if (x <= .6) result = x - 1; }
        }
        return seen < 3 ? null : result ?? Math.Min(end, 1.5) - 1;
    }

    // ---- how many traders -------------------------------------------------------------------------------------------

    private async Task SetThresholdAsync(List<Ev> events, HashSet<string> excluded, long nowMs, DateTime started)
    {
        var target = double.TryParse(await _config.GetAsync(TargetKey), NumberStyles.Float, CultureInfo.InvariantCulture, out var tg) && tg > 0 ? tg : 25;
        var window = int.TryParse(await _config.GetAsync("ConfluenceWindowMinutes"), out var w) && w > 0 ? w : 30;
        var debounce = int.TryParse(await _config.GetAsync("ConfluenceRealertDebounceSeconds"), out var d) && d >= 0 ? d : 60;
        var rollover = !string.Equals(await _config.GetAsync("ConfluenceRolloverEnabled"), "false", StringComparison.OrdinalIgnoreCase);
        var steps = (await _config.GetAsync("ConfluenceRolloverSteps") ?? "").Split(',', StringSplitOptions.TrimEntries)
            .Select(s => int.TryParse(s, out var v) ? v : 0).Where(v => v > 0).ToArray();

        var perDay = new Dictionary<int, double>();
        for (var n = MinTradersLow; n <= MinTradersHigh; n++)
            perDay[n] = Replay(events, excluded, n, window, debounce, rollover, steps, nowMs - ReplayDays * 86_400_000L) / (double)ReplayDays;

        var best = perDay.OrderBy(p => Math.Abs(p.Value - target)).First().Key;
        var summary = string.Join(", ", perDay.Select(p => $"{p.Key}: {p.Value:0.0}"));
        await _config.SetAsync("ConfluenceMinTraders", best.ToString(), "Minimum distinct traders still holding the token to trigger a TRENDING alert (set weekly by the trending tuner while TrendingAutoTune is true)");
        await _config.SetAsync(ThresholdAtKey, started.ToString("o"), "Set by the trending tuner when it picks ConfluenceMinTraders (weekly)");
        _logger.LogInformation("Trending tuning: {Best} traders from now on (alerts a day at each number: {Summary}; target {Target})", best, summary, target);
    }

    private sealed class Window
    {
        public long Expires;
        public int Stage, Alerted;
        public long AlertedAt;
        public readonly HashSet<string> Seen = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> Holding = new(StringComparer.OrdinalIgnoreCase);
    }

    // The same rules as ConfluenceService, run over past trades: how many alerts it would have sent since countFrom.
    private static int Replay(List<Ev> events, HashSet<string> excluded, int minTraders, int windowMinutes, int debounceSeconds, bool rollover, int[] steps, long countFrom)
    {
        var open = new Dictionary<string, Window>();
        var fired = 0;
        foreach (var e in events)
        {
            if (e.T < countFrom - 6 * 3_600_000L) continue;
            if (open.TryGetValue(e.Token, out var w) && w.Expires <= e.T) { open.Remove(e.Token); w = null; }
            if (e.Kind == Kind.Sell) { w?.Holding.Remove(e.Trader); continue; }
            if (excluded.Contains(e.Trader)) continue;
            if (w == null) open[e.Token] = w = new Window { Expires = e.T + windowMinutes * 60_000L };
            if (w.Seen.Add(e.Trader) && w.Seen.Count > 1 && rollover)
            {
                var step = steps.Length == 0 ? windowMinutes : steps[Math.Min(w.Stage, steps.Length - 1)];
                w.Stage++;
                w.Expires = Math.Max(w.Expires, e.T + step * 60_000L);
            }
            w.Holding.Add(e.Trader);
            var n = w.Holding.Count;
            if (n < minTraders || n <= w.Alerted || (w.Alerted > 0 && e.T - w.AlertedAt < debounceSeconds * 1000L)) continue;
            w.Alerted = n; w.AlertedAt = e.T;
            if (e.T >= countFrom) fired++;
        }
        return fired;
    }
}
