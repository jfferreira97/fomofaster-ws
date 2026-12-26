using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using TelegramBot.Data;
using TelegramBot.Models;

namespace TelegramBot.Services;

// What a perps alert is about, for the message, the per-user filter and the feed's row.
public record PerpFacts(
    int EventId, string Coin, string Kind, string Side, decimal? Leverage, double Price, double ChangeUsd, double PositionUsd, double PeakUsd,
    double? PnlUsd, double? PnlPct, long? HeldSeconds, bool Everyone, bool AtLeast = false)   // AtLeast: only part of the order was seen
{
    // "xyz:NVDA" is the NVDA market of the exchange called xyz: people know it as NVDA.
    public string Symbol => PerpService.SymbolOf(Coin);
    public string Url => PerpService.UrlOf(Coin);
}

// Perps of the followed traders, on their own path: a perp has no contract and no market cap, so the coin alerts' rules do not fit it.
// Both sites trade on Hyperliquid and their events reach us through the same two sidecars as everything else, raw. This service reads them,
// merges the fills of one order, keeps each trader's position per market and decides what is worth an alert:
//   opened, closed, flipped and liquidated always; added and cut only when the position moved by half since the last alert.
// It also fires the perps' own trending: several traders newly on the same side of a market.
public class PerpService : BackgroundService
{
    public const string ModeKey = "PerpAlerts";          // off | owner (the owner and users with the "perps" feature) | on
    public const string Feature = "perps";

    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(300);    // an order's fills arrive in one burst: wait for this much silence
    private static readonly TimeSpan MaxSettle = TimeSpan.FromSeconds(6);        // and this long at most for the trader's position after it
    private static readonly TimeSpan TooOld = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ChangeCooldown = TimeSpan.FromMinutes(2);
    private const double ChangeStep = 0.5;

    private static readonly TimeSpan TrendWindow = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan TrendMemory = TimeSpan.FromHours(6);
    private const int TrendMin = 3;
    private const int TrendMore = 2;                     // traders on top of the last alert before it is said again
    private const double TrendMinUsd = 1000;

    private sealed record Incoming(Platform Platform, long RecvAtMs, JsonElement Payload);

    // One order, as its fills come in.
    private sealed class Order
    {
        public required string Key; public required Platform Platform; public required string Trader; public required string Coin;
        public string? Face, Image;
        public bool IsBuy;
        public readonly List<double> After = new();      // the position after some of its fills, as the events said
        public string? Change;                           // FOMO names the change itself: opened | increased | reduced | closed
        public string? Side;
        public double? Left;                             // and what is left of the position after it
        public string? FirstKind;                        // pump.fun: open | add | reduce | close, true on an order's first event only
        public int Events;
        public bool Checked; public Held? Now;           // pump.fun: the position after the order, read from the trader's profile
        public double Size, Applied, Pnl, AppliedPnl, Price;
        public bool HasPnl;
        public decimal? Leverage; public double? PnlPct;
        public bool Liquidated;
        public DateTime At, FirstSeen, LastSeen, RecvAt;
        public bool Dirty;
    }

    private sealed record Held(double Size, decimal? Leverage, double? Realized, DateTime? OpenedAt);

    private sealed class Position
    {
        public double Size, Told, PeakUsd, Pnl, ClosedEntryUsd;
        public bool HasPnl, NoPct;                       // NoPct: part of the result was made before we were watching, so there is no margin to set it against
        public DateTime? OpenedAt, ToldAt; public decimal? Leverage;
    }

    private sealed record Entry(string Who, Platform Platform, string Trader, string Side, double Usd, decimal? Leverage, double Price, DateTime At);

    private readonly Channel<Incoming> _channel = Channel.CreateUnbounded<Incoming>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Dictionary<string, Order> _orders = new();
    private readonly Dictionary<string, Position> _positions = new();
    private readonly Dictionary<string, DateTime> _gone = new();                       // when a position was last seen closed
    private readonly Dictionary<string, List<Entry>> _entries = new();                 // market -> who went in lately
    private readonly Dictionary<string, (int Count, DateTime At)> _trended = new();    // market|side -> the last trending alert
    private readonly ConcurrentDictionary<string, string> _images = new();             // market -> its picture, as pump.fun's callouts carry it

    private readonly ITelegramService _telegram;
    private readonly AppConfigService _config;
    private readonly IServiceProvider _services;
    private readonly ILogger<PerpService> _logger;
    private (string Mode, DateTime At) _mode = ("off", DateTime.MinValue);

    public PerpService(ITelegramService telegram, AppConfigService config, IServiceProvider services, ILogger<PerpService> logger)
    {
        _telegram = telegram; _config = config; _services = services; _logger = logger;
    }

    public void Enqueue(Platform platform, long recvAtMs, JsonElement payload) => _channel.Writer.TryWrite(new Incoming(platform, recvAtMs, payload));

    // ---- names, numbers and texts, shared with the callouts of perps ----

    public static bool IsPerpMarket(int chainId, string? mint) =>
        chainId == 0 && !string.IsNullOrEmpty(mint) && mint.Length <= 24 && !mint.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
    public static string SymbolOf(string coin) => coin.Contains(':') ? coin[(coin.LastIndexOf(':') + 1)..] : coin;
    public static string UrlOf(string coin) => $"https://app.hyperliquid.xyz/trade/{Uri.EscapeDataString(coin).Replace("%3A", ":")}";
    public string? ImageOf(string coin) => _images.TryGetValue(coin, out var i) ? i : null;
    public void RememberImage(string coin, string? url)
    {
        if (url != null && url.StartsWith("https://images.pump.fun/", StringComparison.Ordinal) && _images.Count < 2000) _images[coin] = url;
    }

    // What a perps callout says about the position, from the feed's row (the live event has none of it): "LONG 25x, entry $140.24".
    public static (string? Position, double? Usd) CalloutPosition(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return (null, null);
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if ((Get(doc.RootElement, "perp") ?? Get(doc.RootElement, "callout", "perp")) is not { } p || Str(p, "side") is not { } side) return (null, null);
            var lev = Num(p, "leverageBps") is double b && b > 0 ? (decimal?)(b / 10_000) : null;
            return (side.ToUpperInvariant() + LeverageText(lev) + (Num(p, "entryPx") is double e && e > 0 ? $", entry {PriceText(e)}" : ""),
                Num(p, "positionValueUsd") is double v ? Math.Abs(v) : null);
        }
        catch (JsonException) { return (null, null); }
    }

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    public static string Money(double v)
    {
        var a = Math.Abs(v);
        return "$" + (a >= 999_950 ? (a / 1_000_000).ToString("0.##", Inv) + "m" : a >= 10_000 ? (a / 1000).ToString("0.#", Inv) + "k"
            : a >= 1000 ? (a / 1000).ToString("0.##", Inv) + "k" : a.ToString(a >= 100 ? "0" : "0.##", Inv));
    }
    public static string Signed(double v) => (v < 0 ? "-" : "+") + Money(v);
    public static string PriceText(double p)
    {
        if (p >= 1000) return "$" + p.ToString("#,0.##", Inv);
        if (p >= 1) return "$" + p.ToString("0.####", Inv);
        if (p <= 0) return "$0";
        var digits = Math.Min(12, 3 - (int)Math.Floor(Math.Log10(p)));   // four digits that count
        return "$" + Math.Round(p, digits).ToString("0." + new string('#', digits), Inv);
    }
    public static string LeverageText(decimal? lev) => lev is decimal l && l > 0 ? " " + l.ToString("0.#", Inv) + "x" : "";
    private static string HeldText(long s) => s < 3600 ? $"{Math.Max(1, s / 60)}m" : s < 86_400 ? $"{s / 3600}h" : $"{s / 86_400}d {s % 86_400 / 3600}h";

    // "BTC PERP at $49,495 🟢 name opened LONG 25x $37.5k"
    public static string Text(PerpFacts f, string trader)
    {
        var side = f.Side.ToUpperInvariant();
        var other = f.Side == "long" ? "SHORT" : "LONG";
        var lev = LeverageText(f.Leverage);
        var pct = f.PnlPct is double pc ? $"{(pc < 0 ? "" : "+")}{pc.ToString("0.#", Inv)}%" : null;
        var pnl = f.AtLeast ? (pct != null ? $", P&L {pct}" : "") : f.PnlUsd is double p ? $", P&L {Signed(p)}" + (pct != null ? $" ({pct})" : "") : "";
        var more = f.AtLeast ? "+" : "";
        var held = f.HeldSeconds is long h ? $", held {HeldText(h)}" : "";
        var ball = f.Side == "long" ? "🟢" : "🔴";
        var head = $"{f.Symbol} PERP at {PriceText(f.Price)}";
        return f.Kind switch
        {
            "open"       => $"{head} {ball} {trader} opened {side}{lev} {Money(f.PositionUsd)}{more}",
            "add"        => $"{head} {ball} {trader} added {Money(f.ChangeUsd)}{more} to {side}{lev}, now {Money(f.PositionUsd)}{more}",
            "reduce"     => $"{head} ⚪ {trader} cut {side}{lev} by {Money(f.ChangeUsd)}{more}, {Money(f.PositionUsd)} left{pnl}",
            "flip"       => $"{head} 🔄 {trader} flipped {other} to {side}{lev} {Money(f.PositionUsd)}{more}{pnl}",
            "liquidated" => $"{head} 💥 {trader} got LIQUIDATED on {side}{lev} {Money(f.PeakUsd)}{more}{pnl}{held}",
            _            => $"{head} ⚪ {trader} closed {side}{lev} {Money(f.PeakUsd)}{more}{pnl}{held}",
        };
    }

    // ---- the loop ----

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try { await RebuildAsync(ct); }
        catch (Exception ex) { _logger.LogError(ex, "Perps: could not read the last positions, starting from nothing"); }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var wait = _orders.Values.Any(o => o.Dirty) ? TimeSpan.FromMilliseconds(200) : TimeSpan.FromSeconds(30);
                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    cts.CancelAfter(wait);
                    try { await _channel.Reader.WaitToReadAsync(cts.Token); } catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                }
                while (_channel.Reader.TryRead(out var ev))
                {
                    try { Take(ev); }
                    catch (Exception ex) { _logger.LogWarning(ex, "Perps: unreadable {Platform} event", ev.Platform); }
                }
                var now = DateTime.UtcNow;
                foreach (var o in _orders.Values.Where(o => o.Dirty && (o.Platform == Platform.Fomo || o.Checked && now - o.LastSeen >= Settle || now - o.FirstSeen >= MaxSettle)).OrderBy(o => o.At).ToList())
                {
                    try { await ApplyAsync(o, now, ct); }
                    catch (Exception ex) { _logger.LogError(ex, "Perps: order of {Trader} on {Coin} failed", o.Trader, o.Coin); }
                    o.Dirty = false;
                }
                if (_orders.Count > 3000)
                    foreach (var k in _orders.Where(x => now - x.Value.LastSeen > TimeSpan.FromHours(24)).Select(x => x.Key).ToList()) _orders.Remove(k);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { _logger.LogError(ex, "Perps loop error"); await Task.Delay(1000, ct); }
        }
    }

    // ---- reading ----

    private static JsonElement? Get(JsonElement e, params string[] path)
    {
        foreach (var p in path)
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(p, out e)) return null;
        return e.ValueKind == JsonValueKind.Null ? null : e;
    }
    private static string? Str(JsonElement e, params string[] path) => Get(e, path) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
    private static double? Num(JsonElement e, params string[] path) => Get(e, path) switch
    {
        { ValueKind: JsonValueKind.Number } v => v.GetDouble(),
        { ValueKind: JsonValueKind.String } v when double.TryParse(v.GetString(), NumberStyles.Float, Inv, out var d) => d,
        _ => null
    };
    private static bool Bool(JsonElement e, params string[] path) => Get(e, path) is { ValueKind: JsonValueKind.True };
    private static DateTime? Time(JsonElement e, params string[] path) => Get(e, path) switch
    {
        { ValueKind: JsonValueKind.String } v when DateTime.TryParse(v.GetString(), Inv, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) => d,
        { ValueKind: JsonValueKind.Number } v => DateTimeOffset.FromUnixTimeMilliseconds((long)v.GetDouble()).UtcDateTime,
        _ => null
    };

    private void Take(Incoming ev)
    {
        if (ev.Platform == Platform.Pump && Str(ev.Payload, "kind") == "position") { TakePosition(ev.Payload); return; }
        var o = ev.Platform == Platform.Pump ? TakePump(ev.Payload) : TakeFomo(ev.Payload);
        if (o == null) return;
        var now = DateTime.UtcNow;
        if (!o.Dirty) { o.Dirty = true; o.FirstSeen = now; o.RecvAt = DateTimeOffset.FromUnixTimeMilliseconds(ev.RecvAtMs).UtcDateTime; }
        o.LastSeen = now;
    }

    // The trader's position after an order, as their pump.fun profile shows it (the sidecar reads it once the order is in there).
    // ok=false: it could not be read, and the order is settled from its own events alone.
    private void TakePosition(JsonElement p)
    {
        if (Str(p, "orderKey") is not { } id || !_orders.TryGetValue("pump:" + id, out var o)) return;
        o.Checked = true; o.Now = null;
        if (!Bool(p, "ok")) return;
        if (Get(p, "position") is not { } at) o.Now = new Held(0, null, null, null);   // not listed any more: closed
        else if (Num(at, "amountHeld") is double held && Str(at, "perp", "side") is { } side)
            o.Now = new Held(Math.Abs(held) * (side == "short" ? -1 : 1), Num(at, "perp", "leverageBps") is double bps && bps > 0 ? (decimal)(bps / 10_000) : null,
                Num(at, "perp", "realizedSinceOpen"), Time(at, "perp", "openedAt"));
    }

    // pump.fun sends several events per order, each with the order's running totals (size, value, P&L). The largest is the order. The rest
    // of those later events cannot be trusted: a sell can come back as "buy, add", and sizeAfter is the position after one fill somewhere in
    // the order, not after the order. And it stops at 6 events, so an order of more fills comes out smaller than it was (half of them do).
    // So: the direction from the first event, the totals from the largest, and the position from the trader's profile; ApplyAsync puts
    // them together. Checked against Hyperliquid's public fills, 2026-12-26.
    private const int EventsPerOrder = 6;
    private Order? TakePump(JsonElement p)
    {
        var coin = Str(p, "coin", "mint"); var trader = Str(p, "author", "userName");
        if (coin == null || trader == null || Get(p, "trade", "perp") is not { } perp) return null;
        var key = "pump:" + (Str(perp, "orderKey") ?? Str(p, "id") ?? Guid.NewGuid().ToString("N"));
        if (key.Length > 190) key = key[..190];
        var size = Math.Abs(Num(perp, "size") ?? 0); var price = Num(perp, "price") ?? Num(p, "trade", "priceUsd") ?? 0;
        if (size <= 0 || price <= 0) return null;
        if (!_orders.TryGetValue(key, out var o))
            _orders[key] = o = new Order { Key = key, Platform = Platform.Pump, Trader = trader, Coin = coin, IsBuy = Bool(p, "trade", "isBuy"), At = Time(p, "createdAt") ?? DateTime.UtcNow };
        o.Face ??= Str(p, "author", "profileImage");
        o.FirstKind ??= Str(perp, "eventKind");
        if (!o.Dirty) { o.After.Clear(); o.Events = 0; o.Checked = false; o.Now = null; }
        o.Events++;
        if (Num(perp, "sizeAfter") is double after) o.After.Add(after);
        if (size > o.Size) { o.Size = size; o.Price = price; if (Num(perp, "closedPnlUsd") is double pnl) { o.Pnl = pnl; o.HasPnl = true; } }
        if (Num(perp, "leverageBps") is double bps && bps > 0) o.Leverage = (decimal)(bps / 10_000);
        o.Liquidated |= Bool(perp, "liquidated");
        return o;
    }

    // FOMO sends one event per order (sometimes a few seconds of them together): size and notionalUsd are what this order changed,
    // currentPositionSize what is left after it, and realizedPnlUsd and its percentage (on margin) are the running result of the whole position,
    // fees included, so an opening already shows its fee as a loss. Checked on 125 events of 2026-12-25 and 26.
    private Order? TakeFomo(JsonElement p)
    {
        if (Get(p, "body") is not { } b) return null;
        var coin = Str(b, "coin"); var trader = Str(b, "userHandle") ?? Str(p, "userHandle");
        var closed = Str(p, "type") == "perp_position_closed";
        var change = closed ? "closed" : Str(b, "changeType");
        var side = (Str(b, "positionSide") ?? Str(b, "side"))?.ToLowerInvariant();
        var usd = Math.Abs(Num(b, "notionalUsd") ?? 0); var price = Num(b, "priceUsd") ?? 0;
        if (coin == null || trader == null || change == null || side is not ("long" or "short") || usd <= 0 || price <= 0) return null;
        var key = "fomo:" + (Str(p, "id") ?? Guid.NewGuid().ToString("N"));
        if (_orders.ContainsKey(key)) return null;   // the same event again
        var o = new Order
        {
            Key = key, Platform = Platform.Fomo, Trader = trader, Coin = coin, Change = change, Side = side, Face = Str(b, "userImageUrl"),
            IsBuy = (side == "long") == (change is "opened" or "increased"), Size = usd / price, Price = price,
            Left = closed ? 0 : Num(b, "currentPositionSize") is double left ? Math.Abs(left) : null,
            At = Time(p, "createdAt") ?? DateTime.UtcNow, Liquidated = Bool(b, "isLiquidation")
        };
        if (Num(b, "leverage") is double lev && lev > 0) o.Leverage = (decimal)lev;
        if (change is "reduced" or "closed" && Num(b, "realizedPnlUsd") is double pnl) { o.Pnl = pnl; o.HasPnl = true; o.PnlPct = Num(b, "realizedPnlPercentage"); }
        return _orders[key] = o;
    }

    private static string PosKey(Platform p, string trader, string coin) => $"{p}|{trader.ToLowerInvariant()}|{coin}";
    private static bool Near(double a, double b, double scale) => Math.Abs(a - b) <= Math.Max(1e-9, Math.Abs(scale) * 0.002);

    // The position before the order. What we remember of the trader counts first, as long as it agrees with what the events said; without it
    // (they were in before we saw them) the events' own positions tell: every one of them lies between the start and the end.
    private static double StartOf(double? known, double dir, double total, List<double> after)
    {
        if (known is double k && after.All(a => (a - k) * dir >= -total * 0.002 && (a - k - dir * total) * dir <= total * 0.002)) return k;
        if (after.Count == 0) return known ?? 0;
        var end = dir > 0 ? after.Max() : after.Min();          // as far as the order was seen to go
        if (end * dir > 0)                                       // on the order's own side: it opened, added or flipped
            return after.Any(a => a * dir < 0) ? end - dir * total : dir * Math.Max(0, Math.Abs(end) - total);
        // Against the position: closed when a fill left nothing, or when no fill was seen leaving as much as the order took.
        var most = after.Max(Math.Abs);
        return after.Any(a => Near(a, 0, total)) || most < total ? -dir * total : end - dir * total;
    }

    // ---- one settled order ----

    private async Task ApplyAsync(Order o, DateTime now, CancellationToken ct)
    {
        var delta = o.Size - o.Applied;
        if (delta <= o.Size * 1e-6) return;
        var key = PosKey(o.Platform, o.Trader, o.Coin);
        _positions.TryGetValue(key, out var pos);
        var dir = o.IsBuy ? 1d : -1d;

        double before, after;
        var partial = o.Platform == Platform.Pump && o.Events >= EventsPerOrder;   // there may have been more of it than we were told
        var seen = delta;
        if (o.Now is Held held0)
        {
            after = held0.Size;
            var opened = after * dir > 0 && held0.OpenedAt is DateTime since && since >= o.At.AddMilliseconds(-1);
            // Orders placed together: the first one read already took the position to where it is now.
            if (after != 0 ? pos != null && Near(pos.Size, after, after) : pos == null && _gone.TryGetValue(key, out var gone) && gone >= o.At)
            {
                o.Applied = o.Size; o.AppliedPnl = o.Pnl;
                return;
            }
            before = after - dir * delta;
            if (opened && o.Applied == 0) before = pos != null && pos.Size * dir < 0 && o.FirstKind is not ("open" or "add") ? pos.Size : 0;                    // new, or turned around
            else if (partial && pos != null && (after - pos.Size) * dir >= delta * 0.98) before = pos.Size;             // all of it, from what we knew
            else if (partial && after == 0 && o.After.Count > 0) before = -dir * Math.Max(delta, o.After.Max(Math.Abs));
            if (partial && (before == 0 || pos != null && before == pos.Size)) partial = false;
            if (Near(before, 0, delta)) before = 0;
            delta = Math.Abs(after - before);
        }
        else if (o.Platform == Platform.Pump)
        {
            before = o.Applied > 0 && pos != null ? pos.Size : StartOf(pos?.Size, dir, delta, o.After);
            after = before + dir * delta;
            if (Near(after, 0, delta)) after = 0;
        }
        else
        {
            // FOMO says what happened and what is left; without that the sizes follow from what we remember.
            var held = o.Side == "long" ? 1d : -1d;
            var had = pos != null && pos.Size * held > 0 ? Math.Abs(pos.Size) : 0;
            (before, after) = o.Change switch
            {
                "opened"    => (0d, held * (o.Left is double l and > 0 ? l : o.Size)),
                "increased" when o.Left is double l => (held * Math.Max(0, l - o.Size), held * l),
                "reduced" when o.Left is double l   => (held * (l + o.Size), held * l),
                "increased" => (held * had, held * (had + o.Size)),
                "closed"    => (held * Math.Max(had, o.Size), 0d),
                _           => had > o.Size * 1.002 ? (held * had, held * (had - o.Size)) : (held * o.Size * 2, held * o.Size),   // cut, and we never saw the size
            };
        }
        o.Applied = o.Size;
        // A small order FOMO did not show is still the same position.
        if (o.Platform == Platform.Fomo && before != 0 && pos != null && pos.Size * before > 0 && Math.Abs(pos.Size - before) <= Math.Abs(before) * 0.1) pos.Size = before;

        var fresh = pos == null || before == 0 || !Near(pos.Size, before, before);
        if (fresh)
        {
            pos = new Position { Size = before, Told = Math.Abs(before), PeakUsd = Math.Abs(before) * o.Price, OpenedAt = before == 0 ? o.At : null };
            _positions[key] = pos;
        }
        var pnl = o.Pnl - o.AppliedPnl; o.AppliedPnl = o.Pnl;
        if (o.Platform == Platform.Pump && seen > 0 && delta > seen) pnl *= delta / seen;   // the result of the fills we were told of, for the whole order
        var side = after != 0 ? (after > 0 ? "long" : "short") : before > 0 ? "long" : "short";
        var flipped = before * after < 0;
        var kind = o.Liquidated ? "liquidated" : after == 0 ? "close" : flipped ? "flip" : before == 0 ? "open" : Math.Abs(after) > Math.Abs(before) ? "add" : "reduce";

        if (o.HasPnl)
        {
            var closed = flipped || after == 0 ? Math.Abs(before) : Math.Max(0, Math.Abs(before) - Math.Abs(after));
            pos!.Pnl = o.Platform == Platform.Fomo ? o.Pnl : pos.Pnl + pnl; pos.HasPnl = true;
            if (o.Now?.Realized is double realized && after != 0 && !flipped)
            {
                if (Math.Abs(realized - pos.Pnl) > Math.Max(1, Math.Abs(realized) * 0.05)) pos.NoPct = true;
                pos.Pnl = realized;
            }
            pos.ClosedEntryUsd += Math.Max(0, closed * o.Price - (before > 0 ? 1 : -1) * pnl);   // what the closed part cost to enter
        }
        pos!.Leverage = o.Now?.Leverage ?? o.Leverage ?? pos.Leverage;
        if (!flipped) pos.OpenedAt = o.Now?.OpenedAt ?? pos.OpenedAt;
        pos.Size = after;
        var usd = Math.Abs(after) * o.Price;
        pos.PeakUsd = Math.Max(pos.PeakUsd, usd);
        double? pct = o.PnlPct ?? (pos.HasPnl && !pos.NoPct && pos.Leverage is decimal lev && pos.ClosedEntryUsd > 0 ? pos.Pnl / (pos.ClosedEntryUsd / (double)lev) * 100 : null);

        // Worth an alert? An order still filling after its alert is an add or a cut like any other.
        var told = pos.Told;
        var moved = told <= 0 ? 1 : Math.Abs(Math.Abs(after) - told) / told;
        var tell = kind is "open" or "close" or "flip" or "liquidated"
            || moved >= ChangeStep && (pos.ToldAt is not DateTime t || now - t >= ChangeCooldown);
        if (now - o.At > TooOld) tell = false;
        // The alert speaks of everything since the last one, not only of this order.
        var changeUsd = (kind is "add" or "reduce" ? Math.Abs(Math.Abs(after) - told) : delta) * o.Price;
        var peak = flipped ? usd : pos.PeakUsd;

        var row = new PerpEvent
        {
            Platform = o.Platform, Trader = o.Trader, Coin = o.Coin, Kind = kind, Side = side, Leverage = pos.Leverage, Price = o.Price, ChangeUsd = changeUsd, PositionUsd = usd,
            PeakUsd = peak, PnlUsd = pos.HasPnl && !partial ? pos.Pnl : null, PnlPct = pos.HasPnl ? pct : null, OpenedAt = pos.OpenedAt, At = o.At, ReceivedAt = o.RecvAt,
            OrderKey = o.Key, IsBuy = o.IsBuy, OrderSize = o.Size, OrderPnl = o.Pnl, Size = after
        };
        if (tell) { pos.Told = Math.Abs(after); pos.ToldAt = now; }
        row.ToldSize = pos.Told; row.ToldAt = pos.ToldAt;

        var mode = await ModeAsync();
        row.Alerted = tell && mode != "off";
        await SaveAsync(row, ct);

        if (after == 0) { _positions.Remove(key); _gone[key] = now; }
        else if (flipped) _positions[key] = new Position { Size = after, Told = Math.Abs(after), ToldAt = now, PeakUsd = usd, OpenedAt = o.At, Leverage = o.Now?.Leverage ?? pos.Leverage };

        if (row.Alerted)
        {
            long? held = kind is "close" or "liquidated" && pos.OpenedAt is DateTime opened ? (long)Math.Max(0, (o.At - opened).TotalSeconds) : null;
            var facts = new PerpFacts(row.Id, o.Coin, kind, side, pos.Leverage, o.Price, changeUsd, usd, peak, row.PnlUsd, row.PnlPct, held, mode == "on", partial);
            Send(facts, o.Trader, o.Platform, o.Face, new AlertTrace("perp", Ms(o.At), Ms(o.RecvAt), Ms(now)));
        }
        if (kind is "open" or "add" or "flip" && now - o.At <= TooOld) await TrendAsync(o, side, kind == "add" ? delta * o.Price : usd, mode, now, ct);
        if (kind is "close" or "liquidated" or "flip") Left(o, kind == "flip" ? side : null);
    }

    private static long Ms(DateTime d) => new DateTimeOffset(DateTime.SpecifyKind(d, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

    private void Send(PerpFacts f, string trader, Platform platform, string? face, AlertTrace trace)
    {
        var text = Text(f, trader);
        _logger.LogInformation("PERP {Platform}: {Text}", platform, text);
        // Off the loop: a fan-out takes seconds and the next order must not wait for it.
        _ = Task.Run(async () =>
        {
            try
            {
                await _telegram.SendNotificationToAllUsersAsync(new NotificationRequest { Message = text }, traderHandle: trader, ticker: f.Symbol,
                    notificationType: NotificationType.CUSTOM_Perp, platform: platform, tokenImage: ImageOf(f.Coin), traderImage: face, trace: trace,
                    feedUsd: f.Kind is "open" or "add" or "reduce" or "flip" ? f.PositionUsd : f.PeakUsd, perp: f);
            }
            catch (Exception ex) { _logger.LogError(ex, "Perp alert failed"); }
        });
    }

    // ---- several traders on the same side ----

    private void Left(Order o, string? nowSide)
    {
        if (_entries.TryGetValue(o.Coin, out var list)) list.RemoveAll(e => e.Who == PosKey(o.Platform, o.Trader, "") && e.Side != nowSide);
    }

    private async Task TrendAsync(Order o, string side, double usd, string mode, DateTime now, CancellationToken ct)
    {
        if (usd < TrendMinUsd || TraderStudyRoster.Contains(o.Platform, o.Trader)) return;   // traders in the study are invisible to users
        if (!_entries.TryGetValue(o.Coin, out var list)) _entries[o.Coin] = list = new();
        var who = PosKey(o.Platform, o.Trader, "");
        var before = list.LastOrDefault(e => e.Who == who && e.Side == side && now - e.At < TrendWindow);
        list.RemoveAll(e => e.Who == who || now - e.At >= TrendWindow);
        list.Add(new Entry(who, o.Platform, o.Trader, side, usd + (before?.Usd ?? 0), o.Leverage ?? before?.Leverage, before?.Price ?? o.Price, before?.At ?? o.At));

        var same = list.Where(e => e.Side == side).OrderByDescending(e => e.Usd).ToList();
        if (same.Count < TrendMin || same.Count < 2 * (list.Count - same.Count)) return;
        var tk = $"{o.Coin}|{side}";
        if (_trended.TryGetValue(tk, out var last) && now - last.At < TrendMemory && same.Count < last.Count + TrendMore) return;
        _trended[tk] = (same.Count, now);

        var row = new PerpEvent
        {
            Platform = o.Platform, Trader = "", Coin = o.Coin, Kind = "trending", Side = side, Price = o.Price, PositionUsd = same.Sum(e => e.Usd), PeakUsd = same.Sum(e => e.Usd),
            At = now, ReceivedAt = now, OrderKey = "trend:" + tk + ":" + Ms(now), TraderCount = same.Count, Alerted = mode != "off"
        };
        await SaveAsync(row, ct);
        if (mode == "off") return;

        var facts = new PerpFacts(row.Id, o.Coin, "trending", side, null, o.Price, 0, row.PositionUsd, row.PeakUsd, null, null, null, mode == "on");
        var text = $"🔥 {facts.Symbol} PERP is TRENDING {side.ToUpperInvariant()} ({same.Count} traders) - {PriceText(o.Price)}\n"
            + string.Join(" | ", same.Take(12).Select(e => $"{e.Trader} {(side == "long" ? "🟢" : "🔴")} {Money(e.Usd)}{LeverageText(e.Leverage)} @ {PriceText(e.Price)}"));
        _logger.LogInformation("PERP TRENDING: {Text}", text);
        _ = Task.Run(async () =>
        {
            try
            {
                await _telegram.SendNotificationToAllUsersAsync(new NotificationRequest { Message = text }, ticker: facts.Symbol,
                    notificationType: NotificationType.CUSTOM_PerpTrending, platform: o.Platform, tokenImage: ImageOf(o.Coin), perp: facts);
            }
            catch (Exception ex) { _logger.LogError(ex, "Perp trending alert failed"); }
        });
    }

    // ---- state ----

    private async Task<string> ModeAsync()
    {
        if (DateTime.UtcNow - _mode.At > TimeSpan.FromSeconds(30))
            _mode = ((await _config.GetAsync(ModeKey))?.Trim().ToLowerInvariant() switch { "on" => "on", "owner" => "owner", _ => "off" }, DateTime.UtcNow);
        return _mode.Mode;
    }

    private async Task SaveAsync(PerpEvent row, CancellationToken ct)
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.PerpEvents.Add(row);
        await db.SaveChangesAsync(ct);
    }

    private async Task RebuildAsync(CancellationToken ct)
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTime.UtcNow;
        var since = now.AddDays(-45);
        var rows = await db.PerpEvents.AsNoTracking().Where(e => e.At >= since).OrderBy(e => e.Id).ToListAsync(ct);
        foreach (var e in rows)
        {
            if (e.Kind == "trending") { if (now - e.At < TrendMemory) _trended[$"{e.Coin}|{e.Side}"] = (e.TraderCount, e.At); continue; }
            var key = PosKey(e.Platform, e.Trader, e.Coin);
            if (e.Size == 0) _positions.Remove(key);
            else _positions[key] = new Position
            {
                Size = e.Size, Told = e.ToldSize, ToldAt = e.ToldAt, PeakUsd = e.PeakUsd, OpenedAt = e.Kind == "flip" ? e.At : e.OpenedAt, Leverage = e.Leverage,
                Pnl = e.Kind == "flip" ? 0 : e.PnlUsd ?? 0, HasPnl = e.Kind != "flip" && e.PnlUsd != null, NoPct = e.Kind != "flip" && e.PnlUsd != null && e.PnlPct == null,
                ClosedEntryUsd = e.Kind != "flip" && e.PnlUsd is double p && e.PnlPct is double pc && pc != 0 && e.Leverage is decimal l ? p / (pc / 100) * (double)l : 0
            };
            if (now - e.ReceivedAt < TimeSpan.FromHours(24))
                _orders[e.OrderKey] = new Order
                {
                    Key = e.OrderKey, Platform = e.Platform, Trader = e.Trader, Coin = e.Coin, IsBuy = e.IsBuy, Size = e.OrderSize, Applied = e.OrderSize,
                    Pnl = e.OrderPnl, AppliedPnl = e.OrderPnl, Price = e.Price, At = e.At, LastSeen = e.ReceivedAt
                };
            if (e.Kind is "open" or "add" or "flip" && now - e.At < TrendWindow && !TraderStudyRoster.Contains(e.Platform, e.Trader) && e.ChangeUsd >= TrendMinUsd)
            {
                var who = PosKey(e.Platform, e.Trader, "");
                if (!_entries.TryGetValue(e.Coin, out var list)) _entries[e.Coin] = list = new();
                list.RemoveAll(x => x.Who == who);
                list.Add(new Entry(who, e.Platform, e.Trader, e.Side, e.PositionUsd, e.Leverage, e.Price, e.At));
            }
            else if (e.Kind is "close" or "liquidated" && _entries.TryGetValue(e.Coin, out var l2)) l2.RemoveAll(x => x.Who == PosKey(e.Platform, e.Trader, ""));
        }
        _logger.LogInformation("Perps: {Positions} open position(s) remembered", _positions.Count);
    }

    // The markets' pictures, as the perps callouts of the last weeks carried them. The feed asks for them before it rebuilds its history.
    public async Task LoadImagesAsync()
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var from = DateTime.UtcNow.AddDays(-14);
        foreach (var raw in await db.PumpEvents.AsNoTracking().Where(e => e.ReceivedAt >= from && e.ChainId == 0 && e.Kind != "trade").Select(e => new { e.CoinMint, e.RawJson }).ToListAsync())
            if (raw.CoinMint != null && raw.RawJson != null && IsPerpMarket(0, raw.CoinMint))
                try { using var doc = JsonDocument.Parse(raw.RawJson); RememberImage(raw.CoinMint, Str(doc.RootElement, "coinImage")); } catch (JsonException) { }
    }
}
