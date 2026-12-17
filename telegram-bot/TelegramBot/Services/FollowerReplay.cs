namespace TelegramBot.Services;

public readonly record struct PriceBar(long T, double O, double H, double L, double C);

// EntryMode: "1s" = entered 2 s after the call on 1-second bars, "1m" = entered at the open of the first 1-minute bar.
// PriceAtCall / AtCall: only with 1-second data: the price at the call second, and the same replay entered at that price.
public record ReplayResult(
    double EntryPrice,
    double R1h, double R24h,
    double Pk15m, double Pk1h, double Pk24h,
    double MinutesToPeak,
    bool Sl30,
    double EvQuick, double EvScalp, double EvFlip, double EvRunner,
    string EntryMode = "1m",
    double? PriceAtCall = null,
    ReplayResult? AtCall = null);

// A call's 1-second bars (trade seconds only), built from the live trade capture: they run up to ToMs; FromMs is the capture's call time.
public record FinePage(long FromMs, long ToMs, List<PriceBar> Bars)
{
    public bool Covers(long callMs) => Math.Abs(callMs - FromMs) <= 3000;

    // The capture's points (chain timestamp ms, price) as 1-second bars: trades sharing a timestamp make one bar (first = open,
    // last = close), which is what a 1-second candle holds. No wick clamp: these are real trades, not candle prints.
    public static FinePage? FromPoints(long callMs, IEnumerable<(long T, double P)> points)
    {
        var bars = new List<PriceBar>();
        foreach (var (t, p) in points.Where(x => x.P > 0).OrderBy(x => x.T))
        {
            if (bars.Count > 0 && bars[^1].T == t)
            {
                var b = bars[^1];
                bars[^1] = b with { H = Math.Max(b.H, p), L = Math.Min(b.L, p), C = p };
            }
            else bars.Add(new PriceBar(t, p, p, p, p));
        }
        return bars.Count == 0 ? null : new FinePage(callMs, bars[^1].T + 1000, bars);
    }
}

// A follower acting on an alert, replayed over candles. Where a live trade capture covers the call (10 minutes of trades from just
// after it, see EntryCapture), the follower buys at the last traded price 2 s after the call, which is when an alert reaches a
// real follower, and the path is the 1-second bars of the capture, then 1-minute bars (5-minute ones after the first ~5 hours: only times are used, so mixed sizes work;
// a stop and a target inside one bar count as the stop). The same path is also replayed from the price at the call second, so
// "what the trader got" and "what a follower got" can be compared. Without 1-second bars: entry at the open of the first 1-minute
// bar after the post. C# port of the research scripts (scripts/trader-audit/lib.js cleanBars, analyze.js simulate) so the live
// ratings mean the same thing as the audit report.
public static class FollowerReplay
{
    public const double Cost = 0.03; // round-trip fees + slippage on small caps
    private const long Min = 60_000, Hour = 60 * Min;

    // The candle service occasionally serves impossible prints on EVM tokens: a single 1m high
    // of 1e28x, or the series switching price units mid-way. Against a rolling median of the
    // last 5 closes: clamp wicks to 6x, and end the series at the first bar whose close is 30x
    // away (memecoins do run 20-30x in a day, but not within one minute).
    public static List<PriceBar> Clean(IEnumerable<PriceBar> bars)
    {
        var output = new List<PriceBar>();
        var last = new List<double>();
        foreach (var b in bars)
        {
            if (!(b.O > 0 && b.C > 0)) continue;
            if (last.Count > 0)
            {
                var sorted = last.OrderBy(x => x).ToList();
                var r = sorted[sorted.Count >> 1];
                if (b.C > r * 30 || b.C < r / 30 || b.O > r * 30 || b.O < r / 30) break;
                output.Add(b with
                {
                    H = Math.Min(b.H, Math.Max(Math.Max(b.O, b.C), r) * 6),
                    L = Math.Max(b.L, Math.Min(Math.Min(b.O, b.C), r) / 6)
                });
            }
            else
            {
                output.Add(b with { H = Math.Min(b.H, Math.Max(b.O, b.C) * 6), L = Math.Max(b.L, Math.Min(b.O, b.C) / 6) });
            }
            last.Add(b.C);
            if (last.Count > 5) last.RemoveAt(0);
        }
        return output;
    }

    // 1-second bars only get the wick clamp: a single second can legitimately jump 2x or more (that is the point of measuring it),
    // so the 30x cut that guards the 1-minute series against unit switches would only ever remove real moves.
    public static List<PriceBar> CleanFine(IEnumerable<PriceBar> bars)
    {
        var output = new List<PriceBar>();
        foreach (var b in bars)
            if (b.O > 0 && b.C > 0)
                output.Add(b with { H = Math.Min(b.H, Math.Max(b.O, b.C) * 6), L = Math.Max(b.L, Math.Min(b.O, b.C) / 6) });
        return output;
    }

    public const long FollowDelayMs = 2000;
    private const long FineLookbackMs = 60_000;

    // With 1-second bars covering the call: entry = last traded price at or before call + 2 s, path = later 1-second bars, then
    // the 1-minute bars from the first whole minute after the 1-second page ends. Otherwise: entry = open of the first bar at or
    // after the post, if one starts within 5 minutes. Returns null when there was no trading near the post (nothing a follower
    // could act on).
    // callPrice: the price the call itself carries (FOMO price, or a pump.fun callout's mcap / 1B supply), for the at-call view when
    // the capture has no trade at or before the call (we start listening only after the event reaches us).
    public static ReplayResult? Simulate(IReadOnlyList<PriceBar> bars, long postedAtMs, FinePage? fine = null, double? callPrice = null)
    {
        if (fine != null && fine.Covers(postedAtMs) && SimulateFine(bars, postedAtMs, fine, callPrice) is { } r) return r;

        var i0 = -1;
        for (var i = 0; i < bars.Count; i++)
            if (bars[i].T >= postedAtMs) { i0 = i; break; }
        if (i0 < 0 || bars[i0].T - postedAtMs > 5 * Min) return null;

        var e = bars[i0].O;
        if (!(e > 0)) return null;
        var path = new List<PriceBar>();
        for (var i = i0; i < bars.Count && bars[i].T <= bars[i0].T + 24 * Hour; i++) path.Add(bars[i]);
        return Run(e, bars[i0].T, path, "1m");
    }

    private static ReplayResult? SimulateFine(IReadOnlyList<PriceBar> bars, long t, FinePage fine, double? callPrice)
    {
        var f = fine.Bars;
        // last bar opening at or before the follower's buy, no older than a minute before the call
        var iE = -1;
        for (var i = 0; i < f.Count && f[i].T <= t + FollowDelayMs; i++)
            if (f[i].T >= t - FineLookbackMs) iE = i;
        var tail0 = new List<PriceBar>();
        var firstMin = (fine.ToMs + Min - 1) / Min * Min;
        foreach (var b in bars) if (b.T >= firstMin) tail0.Add(b);
        // The capture is in USD. If the 1-minute bars after it are on another scale (a different price unit), the two cannot be joined.
        if (tail0.Count > 0 && f.Count > 0 && (tail0[0].O > f[^1].C * 25 || tail0[0].O < f[^1].C / 25)) return null;
        if (iE < 0)
        {
            // We started listening after the follower's buy (the capture's first trade is later than call + 2 s): the first trade we
            // heard stands in for the entry, if it came within a minute of the call. No call-second price then.
            if (f.Count == 0 || f[0].T > t + FineLookbackMs || !(f[0].O > 0)) return null;
            var all = new List<PriceBar>(f);
            all.AddRange(tail0);
            var late = Run(f[0].O, f[0].T, all.Where(b => b.T <= f[0].T + 24 * Hour).ToList(), "1s");
            return callPrice > 0 && SameScale(callPrice.Value, f[0].O) ? late with { PriceAtCall = callPrice, AtCall = Run(callPrice.Value, t, all.Where(b => b.T <= t + 24 * Hour).ToList(), "1s") } : late;
        }
        if (!(f[iE].C > 0)) return null;
        var iC = -1;   // last bar at or before the call second
        for (var i = 0; i < f.Count && f[i].T <= t; i++)
            if (f[i].T >= t - FineLookbackMs) iC = i;

        var tail = new List<PriceBar>();
        var firstMinute = (fine.ToMs + Min - 1) / Min * Min;
        foreach (var b in bars) if (b.T >= firstMinute) tail.Add(b);

        List<PriceBar> PathAfter(int idx, long tEntry)
        {
            var p = new List<PriceBar>();
            for (var i = idx + 1; i < f.Count; i++) p.Add(f[i]);
            p.AddRange(tail);
            return p.Where(b => b.T <= tEntry + 24 * Hour).ToList();
        }

        var tF = t + FollowDelayMs;
        var follower = Run(f[iE].C, tF, PathAfter(iE, tF), "1s");
        if (iC < 0)
            return callPrice > 0 && SameScale(callPrice.Value, f[iE].C) ? follower with { PriceAtCall = callPrice, AtCall = Run(callPrice.Value, t, PathAfter(-1, t), "1s") } : follower;
        // the trader buys in the call's own second: that second's open is the price before the rush, its close is already after it
        var pC = f[iC].T == t / 1000 * 1000 ? f[iC].O : f[iC].C;
        return follower with { PriceAtCall = pC, AtCall = Run(pC, t, PathAfter(iC, t), "1s") };
    }

    // The call's own price (FOMO price, or mcap / 1B on pump.fun) can be on another scale than the capture (another supply or quote):
    // one gap of a million times wrecked a trader's average (NEURANOVA9, 12-15). More than 25x apart = not the same price.
    private static bool SameScale(double a, double b) => a > 0 && b > 0 && a < b * 25 && a > b / 25;

    // The replay itself: buy at e at time tE, then walk the bars (oldest first, all after the entry).
    private static ReplayResult Run(double e, long tE, List<PriceBar> path, string mode)
    {
        double CloseAt(long t)
        {
            var p = e;
            foreach (var b in path) { if (b.T > t) break; p = b.C; }
            return p / e - 1;
        }
        double PeakWithin(long dt)
        {
            var m = e;
            foreach (var b in path) { if (b.T > tE + dt) break; m = Math.Max(m, b.H); }
            return m / e;
        }
        // take-profit / stop / time-stop; when one bar spans both, assume the stop hit first
        double Strat(double tp, double sl, long maxT)
        {
            foreach (var b in path)
            {
                if (b.T > tE + maxT) break;
                if (b.L / e - 1 <= -sl) return -sl - Cost;
                if (b.H / e - 1 >= tp) return tp - Cost;
            }
            return CloseAt(tE + maxT) - Cost;
        }

        double peak = e;
        long tPeak = tE;
        foreach (var b in path)
            if (b.H > peak) { peak = b.H; tPeak = b.T; }

        return new ReplayResult(
            EntryPrice: e,
            R1h: CloseAt(tE + Hour),
            R24h: CloseAt(tE + 24 * Hour),
            Pk15m: PeakWithin(15 * Min),
            Pk1h: PeakWithin(Hour),
            Pk24h: peak / e,
            MinutesToPeak: (tPeak - tE) / (double)Min,
            Sl30: path.Any(b => b.T <= tE + 4 * Hour && b.L / e - 1 <= -0.3),
            EvQuick: Strat(0.3, 0.2, 15 * Min),
            EvScalp: Strat(0.5, 0.3, Hour),
            EvFlip: Strat(1.0, 0.3, 4 * Hour),
            EvRunner: Strat(2.0, 0.4, 24 * Hour),
            EntryMode: mode);
    }

    // Where no candle source served the token: a price path from every trade and callout price
    // captured for it, from any trader. Sparse (highs and lows between prints are missed), so it
    // needs 5+ prints in the 24h after the post to be used at all.
    public static List<PriceBar>? TapeBars(IEnumerable<(long T, double P)> points, long postedAtMs)
    {
        var pts = points.Where(x => x.T > postedAtMs && x.T <= postedAtMs + 24 * Hour).OrderBy(x => x.T).ToList();
        return pts.Count >= 5 ? pts.Select(x => new PriceBar(x.T, x.P, x.P, x.P, x.P)).ToList() : null;
    }
}
