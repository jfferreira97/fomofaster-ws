using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using TelegramBot.Models;

namespace TelegramBot.Services;

// What the X Major Interaction tab shows about each alert, shaped for the reader's plan, plus how each coin performed since the alert.
//
// Gating (server side, the browser never sees what is not in the JSON): a reader without full access (free, expired trial, expired
// paid) gets alerts newer than HiddenFor with the coin cut out entirely: no symbol, name, address, chain, links, target, post copy,
// text, checks or absolute market cap, only the account, the kind of interaction and relative numbers (peak 4.2x, now 1.8x).
// Older alerts are the track record and show in full to everyone. Full-access readers see everything at any age.
public static class XMajorShape
{
    public static readonly TimeSpan HiddenFor = TimeSpan.FromHours(48);

    public static bool IsHidden(DateTime atUtc, bool full, DateTime nowUtc) => !full && nowUtc - atUtc < HiddenFor;

    // The market cap now, unless it is one nobody trades at that says the coin is higher than it was ever seen: an old empty pool keeps its
    // last price for years, and that must never read as a gain. In the alert's first 24 h, while the price now can still be its peak, someone must
    // have traded in the last hour; later, in the last day.
    public static double? Believable(XMajorAlert a, (double Mc, int Traded)? cur, DateTime nowUtc) =>
        cur is { } c && (c.Mc <= Math.Max(a.Mc, a.PeakMc ?? 0) || c.Traded >= ((nowUtc - DateTime.SpecifyKind(a.At, DateTimeKind.Utc)).TotalHours <= 24 ? 2 : 1)) ? c.Mc : null;

    public static double? R2(double? x) => x is { } v && !double.IsNaN(v) && !double.IsInfinity(v) ? Math.Round(v, 2) : null;

    // Relative performance of one alert. curMc = market cap now (DexScreener), null when unknown.
    public static Dictionary<string, object?> Perf(XMajorAlert a, double? curMc, DateTime nowUtc, (double PeakX, double? PeakMins, double? NowX)? chart = null)
    {
        if (chart is { } cp && a.Mc > 0)   // candles exist: the chart is the one truth
            return new Dictionary<string, object?> { ["peakX"] = R2(cp.PeakX), ["peakMins"] = cp.PeakMins is { } pm ? Math.Round(pm) : null, ["nowX"] = R2(cp.NowX), ["nowMc"] = null, ["src"] = "candles" };
        var at = DateTime.SpecifyKind(a.At, DateTimeKind.Utc);
        double? peakX = null, peakMins = null, nowX = null;
        if (a.Mc > 0)
        {
            if (a.PeakMc is > 0 and var pk && (a.PeakAt is not { } pa0 || (DateTime.SpecifyKind(pa0, DateTimeKind.Utc) - at).TotalHours <= 24)) { peakX = pk / a.Mc; peakMins = a.PeakAt is { } pa ? Math.Max(0, (DateTime.SpecifyKind(pa, DateTimeKind.Utc) - at).TotalMinutes) : null; }
            if (curMc is > 0 and var c) nowX = c / a.Mc;
            if (nowX is { } n && n > (peakX ?? 1) && (nowUtc - at).TotalHours <= 24) { peakX = n; peakMins = Math.Max(0, (nowUtc - at).TotalMinutes); }   // it is higher right now than the tracker last saw
            if (peakX is null && nowX is not null && (nowUtc - at).TotalHours <= 24) { peakX = 1; peakMins = 0; }   // never above the alert yet: its 24 h high so far is the alert itself
        }
        return new Dictionary<string, object?>
        {
            ["peakX"] = R2(peakX), ["peakMins"] = peakMins is { } m ? Math.Round(m) : null,
            ["nowX"] = R2(nowX),
            ["nowMc"] = null,   // filled for readers who may see absolute numbers
        };
    }

    public static Dictionary<string, object?> Shape(XMajorAlert a, bool hidden, double? curMc, DateTime nowUtc, Func<string?, string?, object?> links, (double PeakX, double? PeakMins, double? NowX)? chart = null)
    {
        var perf = Perf(a, curMc, nowUtc, chart);
        var d = new Dictionary<string, object?>
        {
            ["id"] = a.Id, ["at"] = DateTime.SpecifyKind(a.At, DateTimeKind.Utc), ["who"] = a.Who, ["whoFollowers"] = a.WhoFollowers,
            ["how"] = a.How, ["type"] = a.Type, ["act"] = a.Act, ["verb"] = a.Verb,
            ["hidden"] = hidden,
        };
        if (hidden)
        {
            // everything below would name or locate the coin; a flag says there were earlier major accounts on it, not who
            d["confl"] = string.IsNullOrWhiteSpace(a.Confluence) ? 0 : a.Confluence.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length;
        }
        else
        {
            d["why"] = a.Why; d["target"] = a.Target; d["chain"] = a.Chain; d["address"] = a.Address; d["symbol"] = a.Symbol; d["name"] = a.Name; d["mc"] = a.Mc; d["liq"] = a.Liq;
            d["link"] = a.Link; d["checks"] = a.Checks; d["text"] = a.Text; d["tweetId"] = a.TweetId; d["subHandle"] = a.SubHandle; d["subId"] = a.SubId;
            d["confluence"] = a.Confluence; d["card"] = a.CardJson; d["peakMc"] = a.PeakMc; d["peakAt"] = a.PeakAt is { } pa ? DateTime.SpecifyKind(pa, DateTimeKind.Utc) : (DateTime?)null;
            d["links"] = links(a.Chain, a.Address);
            perf["nowMc"] = perf.TryGetValue("src", out _) ? (perf["nowX"] is double nx ? Math.Round(nx * a.Mc) : null) : curMc is > 0 ? Math.Round(curMc.Value) : null;
        }
        d["perf"] = perf;
        return d;
    }
}

// The market cap of a coin right now, from DexScreener, for the performance numbers. Server side only (the browser must never get
// a hidden alert's address). One call carries up to 30 addresses of a chain; a result is kept 60 s (a coin DexScreener does not know,
// 10 minutes), a 429 or an error rests the source for a minute, and stale numbers beat none.
public static class XMajorPrices
{
    private const double MinVol = 500;
    private static readonly HttpClient Http = Make();
    private static readonly ConcurrentDictionary<string, (DateTime At, double? Mc, int Traded)> Cache = new();
    private static readonly SemaphoreSlim Gate = new(2);
    private static DateTime _restUntil = DateTime.MinValue;

    private static HttpClient Make()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0");
        h.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        return h;
    }

    private static string Key(string slug, string addr) => slug + "|" + (addr.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? addr.ToLowerInvariant() : addr);

    public static string? SlugOf(string? chain)
    {
        if (string.IsNullOrWhiteSpace(chain)) return null;
        return ChainInfo.FromAlias(chain.Trim().ToLowerInvariant()) is { } c ? ChainInfo.DexScreenerSlug(c) : null;
    }

    // (chain alias, address) -> market cap now, and when its pool last traded: 2 in the last hour, 1 in the last day, 0 longer ago. Missing = unknown.
    public static async Task<Dictionary<(string Chain, string Address), (double Mc, int Traded)>> CurrentMcAsync(IEnumerable<(string Chain, string Address)> tokens, ILogger? log = null)
    {
        var want = tokens.Where(t => !string.IsNullOrEmpty(t.Address)).Select(t => (t.Chain, t.Address, Slug: SlugOf(t.Chain))).Where(t => t.Slug != null).Distinct().ToList();
        var now = DateTime.UtcNow;
        var stale = want.Where(t => !Cache.TryGetValue(Key(t.Slug!, t.Address), out var c) || now - c.At > (c.Mc is null ? TimeSpan.FromMinutes(10) : TimeSpan.FromSeconds(60))).ToList();
        if (stale.Count > 0 && now >= _restUntil)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(9));
            try
            {
                foreach (var grp in stale.GroupBy(t => t.Slug!))
                    foreach (var chunk in grp.Select(t => t.Address).Distinct().Chunk(30))
                        await FetchAsync(grp.Key, chunk, log, cts.Token);
            }
            catch (Exception ex) { log?.LogDebug("xmajor prices: {Error}", ex.Message); }
            if (Cache.Count > 5000) foreach (var k in Cache.Where(x => now - x.Value.At > TimeSpan.FromHours(1)).Select(x => x.Key).ToList()) Cache.TryRemove(k, out _);
        }
        var res = new Dictionary<(string, string), (double, int)>();
        foreach (var t in want)
            if (Cache.TryGetValue(Key(t.Slug!, t.Address), out var c) && c.Mc is > 0 and var mc) res[(t.Chain, t.Address)] = (mc, c.Traded);
        return res;
    }

    private static async Task FetchAsync(string slug, string[] addrs, ILogger? log, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            using var r = await Http.GetAsync($"https://api.dexscreener.com/tokens/v1/{slug}/{string.Join(',', addrs.Select(Uri.EscapeDataString))}", ct);
            if (r.StatusCode == System.Net.HttpStatusCode.TooManyRequests || (int)r.StatusCode >= 500) { _restUntil = DateTime.UtcNow.AddMinutes(1); return; }
            if (!r.IsSuccessStatusCode) return;
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(ct));
            var best = new Dictionary<string, (double Liq, double Mc, int Traded)>(StringComparer.OrdinalIgnoreCase);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
                foreach (var p in doc.RootElement.EnumerateArray())
                {
                    if (!p.TryGetProperty("baseToken", out var bt) || bt.GetProperty("address").GetString() is not { } ba) continue;
                    var mc = Num(p, "marketCap") ?? Num(p, "fdv") ?? 0;
                    if (mc <= 0) continue;
                    var liq = p.TryGetProperty("liquidity", out var l) ? Num(l, "usd") ?? 0 : 0;
                    // the pool that traded most recently goes first; among equals, the most liquidity
                    var traded = !p.TryGetProperty("volume", out var vol) ? 0 : (Num(vol, "h1") ?? 0) >= MinVol ? 2 : (Num(vol, "h24") ?? 0) >= MinVol ? 1 : 0;
                    if (!best.TryGetValue(ba, out var o) || (traded != o.Traded ? traded > o.Traded : liq > o.Liq)) best[ba] = (liq, mc, traded);
                }
            var now = DateTime.UtcNow;
            foreach (var a in addrs)
                Cache[Key(slug, a)] = best.TryGetValue(a, out var b) ? (now, b.Mc, b.Traded) : (now, null, 0);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { _restUntil = DateTime.UtcNow.AddSeconds(30); log?.LogDebug("xmajor prices {Slug}: {Error}", slug, ex.Message); }
        finally { Gate.Release(); }
    }

    private static double? Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) ? v.ValueKind == JsonValueKind.Number ? v.GetDouble() : double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null : null;
}
