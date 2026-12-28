using System.Collections.Concurrent;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TelegramBot.Data;
using TelegramBot.Models;
using TelegramBot.Services;

namespace TelegramBot.Controllers;

// The X Major Interaction tab of /feed, for users with the "xmajor" feature flag (the owner always has it). Lives under
// /api/manage/ so it shares the /manage session cookie and the public path list. A user can hide an account from their own
// tab (dismiss); the owner can also remove an account for everyone, which untracks it at the source (xmajor-sidecar).
[ApiController]
[Route("api/manage/xmajor")]
public class XMajorController : ControllerBase
{
    public const string Feature = "xmajor";
    public const string HttpClientName = "xmajor-sidecar";

    private readonly AppDbContext _db;
    private readonly WebSessionService _sessions;
    private readonly TelegramSettings _telegram;
    private readonly IHttpClientFactory _http;
    private readonly IConfiguration _config;
    private readonly ILogger<XMajorController> _logger;
    private readonly CandleClient _candles;

    public XMajorController(AppDbContext db, WebSessionService sessions, IOptions<TelegramSettings> telegram, IHttpClientFactory http, IConfiguration config, ILogger<XMajorController> logger, CandleClient candles)
    {
        _db = db; _sessions = sessions; _telegram = telegram.Value; _http = http; _config = config; _logger = logger; _candles = candles;
    }

    // Full access = the owner, or the same rule every other alert kind uses (lifetime, paid and unexpired, or a running trial).
    private static bool IsFull(User u, bool admin) => admin || FeedService.HasFullAccess(u);

    private bool PublicOpen => !string.Equals(_config["XMajor:Public"], "false", StringComparison.OrdinalIgnoreCase);

    private async Task<(User? User, bool Admin)> ViewerAsync()
    {
        var chatId = await _sessions.ValidateTokenAsync(Request.Cookies[WebSessionService.CookieName]);
        if (chatId is null) return (null, false);
        var u = await _db.Users.AsNoTracking().FirstOrDefaultAsync(x => x.ChatId == chatId.Value);
        if (u is null) return (null, false);
        var admin = u.Id == _telegram.OwnerUserId;
        // open to every signed-in user since 2026-12-16 (owner); XMajor:Public=false in appsettings puts it back behind the flag
        var open = !string.Equals(_config["XMajor:Public"], "false", StringComparison.OrdinalIgnoreCase);
        var flagged = admin || open || (u.Features ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Contains(Feature, StringComparer.OrdinalIgnoreCase);
        return flagged ? (u, admin) : (null, false);
    }

    // GET api/manage/xmajor: the last week of alerts (newest first), without the accounts this user hid.
    // A user without the flag gets 404, so the page shows no tab.
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] int days = 7)
    {
        var (user, admin) = await ViewerAsync();
        // signed out: the same list a free reader gets (recent coins hidden by the server, older ones open), no mutes (owner, 12-17)
        var anon = user is null;
        if (anon && !PublicOpen) return NotFound();
        var uid = user?.Id ?? -1;
        var since = DateTime.UtcNow.AddDays(-Math.Clamp(days, 1, 14));
        var all = await _db.XMajorDismissals.AsNoTracking().Where(d => d.UserId == uid || (d.UserId == 0 && d.Kind == "token")).ToListAsync();
        var hidden = all.Where(d => d.UserId == uid && d.Kind == "account").Select(d => d.Handle).ToList();
        var tokens = all.Where(d => d.Kind == "token").Select(d => d.Address).ToList();
        var pairs = all.Where(d => d.Kind == "pair").Select(d => d.Handle + "|" + d.Address).ToList();
        var rows = await _db.XMajorAlerts.AsNoTracking()
            .Where(a => a.At >= since && a.DeletedAt == null && !hidden.Contains(a.Who)
                && (a.Address == null || !tokens.Contains(a.Address)) && !pairs.Contains(a.Who + "|" + (a.Address ?? "")))
            .OrderByDescending(a => a.At).Take(300).ToListAsync();
        var full = !anon && IsFull(user!, admin);
        var now = DateTime.UtcNow;
        StartWarm(HttpContext.RequestServices.GetRequiredService<IServiceScopeFactory>(), _candles, _logger);
        // current market caps for the performance numbers: fetched here, so a hidden alert's address never goes to the browser
        var cur = await XMajorPrices.CurrentMcAsync(rows.Where(x => x.Mc > 0 && x.Address != "").Select(x => (x.Chain, x.Address)), _logger);
        return Ok(new
        {
            admin,
            full,
            anon,
            hidden,
            mutes = anon ? new List<object>() : await MyMutesAsync(uid, full),
            alerts = rows.Select(x => XMajorShape.Shape(x, XMajorShape.IsHidden(Utc(x.At), full, now),
                cur.TryGetValue((x.Chain, x.Address), out var c) ? XMajorShape.Believable(x, c, now) : null, now, Links, CachedPerf(x.Id, now))),
        });
    }

    // This user's own mutes (newest first), each coin with the symbol its alerts carried.
    private async Task<object> MyMutesAsync(int userId, bool full)
    {
        var mine = await _db.XMajorDismissals.AsNoTracking().Where(d => d.UserId == userId).OrderByDescending(d => d.At).ToListAsync();
        var addrs = mine.Where(d => d.Address != "").Select(d => d.Address).Distinct().ToList();
        var syms = addrs.Count == 0 ? new Dictionary<string, string?>() : (await _db.XMajorAlerts.AsNoTracking().Where(a => a.Address != null && addrs.Contains(a.Address))
            .OrderByDescending(a => a.At).Select(a => new { a.Address, a.Symbol, a.At }).ToListAsync())
            // a reader without full access never gets the symbol of a coin whose alerts are still hidden from them
            .GroupBy(a => a.Address!).ToDictionary(g => g.Key, g => full || !XMajorShape.IsHidden(Utc(g.Max(a => a.At)), false, DateTime.UtcNow) ? g.Select(a => a.Symbol).FirstOrDefault(s => !string.IsNullOrEmpty(s)) : null);
        return mine.Select(d => new { kind = d.Kind, handle = d.Handle, address = d.Address, symbol = syms.TryGetValue(d.Address, out var sy) ? sy : null }).ToList();
    }

    // GET api/manage/xmajor/mutes: just the signed-in user's mutes, for the Manage page.
    [HttpGet("mutes")]
    public async Task<IActionResult> Mutes()
    {
        var (user, admin) = await ViewerAsync();
        if (user is null) return NotFound();
        return Ok(new { mutes = await MyMutesAsync(user.Id, IsFull(user, admin)) });
    }

    // The same chart links the feed rows carry, so the reader's "open coins in" choice works on this tab too.
    private static object? Links(string? chainName, string? ca)
    {
        if (string.IsNullOrEmpty(ca) || string.IsNullOrEmpty(chainName) || ChainInfo.FromAlias(chainName) is not { } chain) return null;
        return new
        {
            axiom = ChainInfo.AxiomUrl(chain, ca), padre = ChainInfo.PadreUrl(chain, ca), dex = ChainInfo.DexScreenerUrl(chain, ca), pump = ChainInfo.PumpUrl(chain, ca),
            gmgn = chain == Chain.SOL ? $"https://gmgn.ai/sol/token/{ca}" : null,
            photon = chain == Chain.SOL ? $"https://photon-sol.tinyastro.io/en/lp/{ca}" : null,
        };
    }

    // ---- performance chart: the move since the alert, normalized (minutes since the alert, multiple of the price at the alert) ----
    // Only normalized numbers leave here, so the same answer serves a hidden alert; the readers who may see absolute numbers also get
    // the market cap at the alert (mc0) to turn a multiple into a cap. Source: pump.fun's candles through CandleClient (the local
    // candle service) for the chains it serves; no other candle source is called. Where there are no candles (other chains, the source
    // down or over its budget) the curve is drawn from the stored peak and the current cap and flagged approx.
    // One truth per alert: when candles exist, the list, the numbers line and the chart all use the same candle-derived peak (highest
    // high of the bars that start at or after the alert) and now (last close), relative to the price at the alert (the close of the last
    // bar that ended before it). A background warm-up keeps those charts cached, so the list can use them and a chart opens at once.
    internal static readonly ConcurrentDictionary<int, (DateTime Until, ChartOut Out)> ChartCache = new();
    private static readonly SemaphoreSlim ChartGate = new(2);
    private static readonly ConcurrentQueue<DateTime> ChartBudget = new();   // uncached candle fetches in the last 10 minutes
    private const int ChartBudgetPer10Min = 40;
    internal sealed record ChartOut(List<double[]> Points, bool Approx, string Res, double? PeakX, double? PeakMins, double? NowX, double? NowMins);

    private static TimeSpan ChartTtl(TimeSpan age, bool approx) =>
        approx ? TimeSpan.FromSeconds(45) : age < TimeSpan.FromHours(6) ? TimeSpan.FromMinutes(5) : age < TimeSpan.FromHours(26) ? TimeSpan.FromMinutes(15) : TimeSpan.FromHours(3);   // past 24 h the 24 h high is fixed; only "now" moves

    // A candle-based chart kept for this alert (even a little stale: the warm-up refreshes it), as the numbers the list should show.
    internal static (double PeakX, double? PeakMins, double? NowX)? CachedPerf(int id, DateTime now)
    {
        if (!ChartCache.TryGetValue(id, out var h) || h.Out.Approx || h.Out.PeakX is not { } p || now - h.Until > TimeSpan.FromHours(2)) return null;
        return (p, h.Out.PeakMins, h.Out.NowX);
    }

    // GET api/manage/xmajor/{id}/chart
    [HttpGet("{id:int}/chart")]
    public async Task<IActionResult> Chart(int id)
    {
        var (user, admin) = await ViewerAsync();
        if (user is null && !PublicOpen) return NotFound();
        var a = await _db.XMajorAlerts.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id && x.DeletedAt == null);
        if (a is null || a.Mc <= 0) return NotFound();
        var full = user is not null && IsFull(user, admin);
        var now = DateTime.UtcNow;
        var hidden = XMajorShape.IsHidden(Utc(a.At), full, now);
        Response.Headers.CacheControl = "private, max-age=30";
        StartWarm(HttpContext.RequestServices.GetRequiredService<IServiceScopeFactory>(), _candles, _logger);
        var c = (await ChartFor(a, now, _candles, _logger, false))!;
        return Ok(new
        {
            hidden, approx = c.Approx, res = c.Res, points = c.Points,
            peakX = c.PeakX, peakMins = c.PeakMins, nowX = c.NowX, nowMins = c.NowMins,
            mc0 = a.Mc,   // owner decision: the cap ruler is shown on hidden rows too (the list still hides the cap)
        });
    }

    // The cached chart of an alert, or a fresh one. warm = background: no approximate curve, nothing when over the candle budget.
    private static async Task<ChartOut?> ChartFor(XMajorAlert a, DateTime now, CandleClient candles, ILogger log, bool warm)
    {
        if (ChartCache.TryGetValue(a.Id, out var hit) && hit.Until >= now) return hit.Out;
        var o = await BuildChartAsync(a, now, candles, log, warm);
        if (o is null) return null;
        ChartCache[a.Id] = (now + ChartTtl(now - Utc(a.At), o.Approx), o);
        if (ChartCache.Count > 1500) foreach (var k in ChartCache.Where(x => x.Value.Until < now - TimeSpan.FromHours(3)).Select(x => x.Key).ToList()) ChartCache.TryRemove(k, out _);
        return o;
    }

    // Background warm-up: every ~90 s the alerts of the last 48 h whose chart is missing or expired get one, newest first, gently
    // (the shared 40-per-10-minutes budget and 2-at-a-time gate apply). Started by the first request, so it needs no registration.
    private static int _warmStarted;
    private static void StartWarm(IServiceScopeFactory scopes, CandleClient candles, ILogger log)
    {
        if (Interlocked.Exchange(ref _warmStarted, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(3));
            while (true)
            {
                try
                {
                    using var scope = scopes.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    var since = DateTime.UtcNow.AddDays(-8);   // every alert the tab lists, so older rows get their 24 h high from candles too
                    var rows = await db.XMajorAlerts.AsNoTracking().Where(x => x.At >= since && x.DeletedAt == null && x.Mc > 0 && x.Address != "").OrderByDescending(x => x.At).Take(80).ToListAsync();
                    foreach (var a in rows)
                    {
                        var now = DateTime.UtcNow;
                        if (ChartCache.TryGetValue(a.Id, out var h) && h.Until >= now && !h.Out.Approx) continue;
                        if (BudgetFull(now)) break;
                        await ChartFor(a, now, candles, log, true);
                        await Task.Delay(1500);
                    }
                }
                catch (Exception ex) { log.LogDebug("xmajor chart warm-up: {Error}", ex.Message); }
                await Task.Delay(TimeSpan.FromSeconds(90));
            }
        });
    }

    private static bool BudgetFull(DateTime now)
    {
        while (ChartBudget.TryPeek(out var t) && now - t > TimeSpan.FromMinutes(10)) ChartBudget.TryDequeue(out _);
        return ChartBudget.Count >= ChartBudgetPer10Min;
    }

    private static async Task<ChartOut?> BuildChartAsync(XMajorAlert a, DateTime now, CandleClient candles, ILogger log, bool warm)
    {
        var at = Utc(a.At);
        var chain = string.IsNullOrWhiteSpace(a.Chain) ? (Chain?)null : ChainInfo.FromAlias(a.Chain.Trim().ToLowerInvariant());
        var served = chain is { } ch && CandleClient.IsServed(ChainInfo.NetworkIdOf(ch)) && a.Address != "";
        if (served && BudgetFull(now)) { if (warm) return null; served = false; }   // gentle on the candle service: past the budget, the approximate curve
        if (!served && warm) return null;
        if (served)
        {
            try
            {
                ChartBudget.Enqueue(now);
                var age = now - at;
                var (res, step) = age.TotalHours <= 5 ? ("1m", 60) : age.TotalHours <= 24 ? ("5m", 300) : age.TotalDays <= 3 ? ("15m", 900) : ("1h", 3600);
                var lead = LeadMins(age);   // candles from a little before the alert too, so the drawn line does not start on the alert
                var pages = (int)Math.Min(5, Math.Ceiling((age.TotalSeconds + lead * 60 + 600) / step / 300.0));
                await ChartGate.WaitAsync();
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                    var startMs = new DateTimeOffset(at).ToUnixTimeMilliseconds() - step * 1000L - (long)(lead * 60_000);
                    var got = await candles.FetchChartAsync(ChainInfo.NetworkIdOf(chain!.Value), a.Address, startMs, new DateTimeOffset(now).ToUnixTimeMilliseconds(), res, pages, cts.Token);
                    if (got is { Bars.Count: > 1 } && FromBars(at, now, got.Bars, step, res, lead) is { } o) return o;
                }
                finally { ChartGate.Release(); }
            }
            catch (Exception ex) { log.LogDebug("xmajor chart {Id}: {Error}", a.Id, ex.Message); }
            if (warm) return null;
        }
        return await ApproxAsync(a, at, now, log);
    }

    // Candles -> normalized curve. Price at the alert = close of the last bar that ended at or before it, else the open of the bar that
    // contains it, else the open of the first bar. The curve and the peak only use bars that start at or after the alert, so a wick
    // from before it can never count. Peak = highest high; now = last close; both against that one price.
    // The lead-in before the alert: about 12% of the time since it, at least 10 minutes and at most 12 hours.
    internal static double LeadMins(TimeSpan age) => Math.Clamp(age.TotalMinutes * 0.12, 10, 720);

    internal static ChartOut? FromBars(DateTime at, DateTime now, List<ChartBar> bars, int step, string res, double leadMin = 0)
    {
        bars = bars.OrderBy(b => b.T).ToList();
        var atS = new DateTimeOffset(at).ToUnixTimeSeconds();
        double basePx;
        var before = bars.LastOrDefault(b => b.T + step <= atS);
        var within = bars.FirstOrDefault(b => b.T <= atS && atS < b.T + step);
        if (before is not null) basePx = before.C;
        else if (within is not null) basePx = within.O;
        else if (bars.FirstOrDefault(b => b.T >= atS) is { } nx) basePx = nx.O;
        else return null;
        if (basePx <= 0) return null;
        var after = bars.Where(b => b.T >= atS).ToList();
        if (after.Count == 0) return null;
        var pts = new List<double[]> { new[] { 0d, 1d } };
        // before the alert: closes of the bars that ended before it, against the same price (negative minutes). They never feed the peak or now.
        if (leadMin > 0)
        {
            // where the lead-in starts: the close of the last bar that ended by then, carried forward (a coin that trades rarely has no bar in it)
            if (bars.LastOrDefault(b => b.T + step <= atS - leadMin * 60) is { } first)
                pts.Add(new[] { -Math.Round(leadMin, 1), Math.Round(first.C / basePx, 3) });
            foreach (var b in bars.Where(b => b.T + step <= atS && b.T + step > atS - leadMin * 60))
                pts.Add(new[] { Math.Round((b.T + step - atS) / 60.0, 1), Math.Round(b.C / basePx, 3) });
        }
        double peakX = 0, peakMins = 0;
        var spanMin = Math.Max(1, (now - at).TotalMinutes);
        foreach (var b in after)
        {
            var lo = (b.T - atS) / 60.0;
            if (lo < 24 * 60 && b.H / basePx > peakX) { peakX = b.H / basePx; peakMins = Math.Max(1, lo + step / 120.0); }   // the peak is the highest in the 24 h after the alert (owner, 12-17)   // the middle of the bar: its high came somewhere in it
            pts.Add(new[] { Math.Round(Math.Min(spanMin, Math.Max(0.5, lo + step / 60.0)), 1), Math.Round(b.C / basePx, 3) });
        }
        var nowX = after[^1].C / basePx;
        if (nowX > peakX && spanMin <= 24 * 60) { peakX = nowX; peakMins = pts[^1][0]; }
        // no trade since the last bar: the price is still its close, so the line runs on to now
        if (pts[^1][0] < Math.Round(spanMin, 1) - step / 60.0) pts.Add(new[] { Math.Round(spanMin, 1), Math.Round(nowX, 3) });
        if (peakX < 1) { peakX = 1; peakMins = 0; }   // never above the alert price: peak is the alert itself
        var peakPt = new[] { Math.Round(Math.Min(spanMin, peakMins), 1), Math.Round(peakX, 3) };
        if (peakX > 1) pts.Add(peakPt);   // the drawn line passes through the peak, so its label is the peak line's number
        pts = pts.GroupBy(p => p[0]).Select(g => g.OrderByDescending(p => p[1]).First()).OrderBy(p => p[0]).ToList();
        if (pts.Count < 3) return null;
        if (pts.Count > 180)
        {
            var n = (int)Math.Ceiling(pts.Count / 170.0);
            var hi = pts.IndexOf(pts.MaxBy(p => p[1])!);
            pts = pts.Where((p, i) => i % n == 0 || i == hi || i == pts.Count - 1).ToList();
        }
        return new ChartOut(pts, false, res, XMajorShape.R2(peakX), Math.Round(peakMins), XMajorShape.R2(nowX), Math.Round(pts[^1][0]));
    }

    private static async Task<ChartOut> ApproxAsync(XMajorAlert a, DateTime at, DateTime now, ILogger log)
    {
        var cur = (await XMajorPrices.CurrentMcAsync(new[] { (a.Chain, a.Address) }, log)).TryGetValue((a.Chain, a.Address), out var c) ? XMajorShape.Believable(a, c, now) : null;
        var perf = XMajorShape.Perf(a, cur, now);
        var ageMin = Math.Max(1, (now - at).TotalMinutes);
        var pts = new List<double[]> { new[] { 0d, 1d } };
        var peakX = perf["peakX"] as double?; var peakMins = perf["peakMins"] as double?; var nowX = perf["nowX"] as double?;
        if (peakX is > 1 && peakMins is { } pm && pm < ageMin - 1) pts.Add(new[] { Math.Max(1, pm), peakX.Value });
        if (nowX is { } nx) pts.Add(new[] { Math.Round(ageMin, 1), nx });
        else if (peakX is > 1 && pts.Count == 1) pts.Add(new[] { Math.Round(ageMin, 1), peakX.Value });
        return new ChartOut(pts, true, "", peakX, peakMins, nowX, nowX is null ? null : Math.Round(ageMin));
    }

    private static DateTime Utc(DateTime d) => DateTime.SpecifyKind(d, DateTimeKind.Utc);   // SQLite hands dates back without their kind

    public record HandleIn(string Handle);
    private static string? CleanHandle(string? h) { var x = (h ?? "").Trim().TrimStart('@').ToLowerInvariant(); return System.Text.RegularExpressions.Regex.IsMatch(x, "^[a-z0-9_]{1,15}$") ? x : null; }

    // GET api/manage/xmajor/profile?handle=h: the X profile behind an account's name, for the tab's hover card (read by the sidecar
    // as a logged-out guest and cached there). A viewer's own X session can't be used from this site, so no "followed by" line.
    [HttpGet("profile")]
    public async Task<IActionResult> Profile([FromQuery] string handle)
    {
        var (user, _) = await ViewerAsync();
        if (user is null) return NotFound();
        var h = CleanHandle(handle); if (h is null) return BadRequest();
        try
        {
            var url = (_config["Sidecars:XMajorControlUrl"] ?? "http://127.0.0.1:8143") + "/profile?handle=" + h;
            var r = await _http.CreateClient(HttpClientName).GetAsync(url);
            if (!r.IsSuccessStatusCode) return NotFound();
            Response.Headers.CacheControl = "private, max-age=3600";
            return Content(await r.Content.ReadAsStringAsync(), "application/json");
        }
        catch (Exception ex) { _logger.LogDebug(ex, "xmajor profile {Handle}", h); return NotFound(); }
    }

    public record MuteIn(string? Kind, string? Handle, string? Address);

    // Solana base58 (32-44 chars, case kept) or an EVM address (0x + 40 hex, lower-cased).
    private static string? CleanAddress(string? a)
    {
        var x = (a ?? "").Trim();
        if (System.Text.RegularExpressions.Regex.IsMatch(x, "^0x[0-9a-fA-F]{40}$")) return x.ToLowerInvariant();
        return System.Text.RegularExpressions.Regex.IsMatch(x, "^[1-9A-HJ-NP-Za-km-z]{32,44}$") ? x : null;
    }

    // Normalizes a mute request to (kind, handle, address) using the storage convention: token -> handle "", account -> address "".
    private static (string Kind, string Handle, string Address)? Key(MuteIn b)
    {
        var kind = (b.Kind ?? "account").Trim().ToLowerInvariant();
        var h = CleanHandle(b.Handle); var a = CleanAddress(b.Address);
        return kind switch
        {
            "account" when h is not null => ("account", h, ""),
            "token" when a is not null => ("token", "", a),
            "pair" when h is not null && a is not null => ("pair", h, a),
            _ => null,
        };
    }

    private async Task<IActionResult> AddMute(int userId, MuteIn body)
    {
        var k = Key(body); if (k is null) return BadRequest();
        var (kind, h, a) = k.Value;
        if (!await _db.XMajorDismissals.AnyAsync(d => d.UserId == userId && d.Kind == kind && d.Handle == h && d.Address == a))
        {
            _db.XMajorDismissals.Add(new XMajorDismissal { UserId = userId, Kind = kind, Handle = h, Address = a, At = DateTime.UtcNow });
            await _db.SaveChangesAsync();
        }
        return Ok(new { ok = true });
    }

    // POST api/manage/xmajor/mute {kind: account|token|pair, handle?, address?}: hide that from my tab only.
    [HttpPost("mute")]
    public async Task<IActionResult> Mute([FromBody] MuteIn body)
    {
        var (user, _) = await ViewerAsync();
        if (user is null) return NotFound();
        return await AddMute(user.Id, body);
    }

    // POST api/manage/xmajor/unmute {kind, handle?, address?}: show it again.
    [HttpPost("unmute")]
    public async Task<IActionResult> Unmute([FromBody] MuteIn body)
    {
        var (user, _) = await ViewerAsync();
        if (user is null) return NotFound();
        var k = Key(body); if (k is null) return BadRequest();
        var (kind, h, a) = k.Value;
        await _db.XMajorDismissals.Where(d => d.UserId == user.Id && d.Kind == kind && d.Handle == h && d.Address == a).ExecuteDeleteAsync();
        return Ok(new { ok = true });
    }

    // POST api/manage/xmajor/deletetoken {address} (owner only): hide this token's alerts for everyone (a UserId 0 token entry).
    [HttpPost("deletetoken")]
    public async Task<IActionResult> DeleteToken([FromBody] MuteIn body)
    {
        var (user, admin) = await ViewerAsync();
        if (user is null || !admin) return NotFound();
        return await AddMute(0, new MuteIn("token", null, body.Address));
    }

    // The old page's dismiss / undismiss {handle}: aliases for an account mute (a cached page may still call them).
    [HttpPost("dismiss")]
    public Task<IActionResult> Dismiss([FromBody] HandleIn body) => Mute(new MuteIn("account", body.Handle, null));

    [HttpPost("undismiss")]
    public Task<IActionResult> Undismiss([FromBody] HandleIn body) => Unmute(new MuteIn("account", body.Handle, null));

    // POST api/manage/xmajor/delete {handle} (owner only): untrack the account at the source and hide its alerts for everyone.
    [HttpPost("delete")]
    public async Task<IActionResult> Delete([FromBody] HandleIn body)
    {
        var (user, admin) = await ViewerAsync();
        if (user is null || !admin) return NotFound();
        var h = CleanHandle(body.Handle); if (h is null) return BadRequest();
        string[] removedOn = Array.Empty<string>(); var untracked = false;
        try
        {
            var url = (_config["Sidecars:XMajorControlUrl"] ?? "http://127.0.0.1:8143") + "/untrack";
            var r = await _http.CreateClient(HttpClientName).PostAsJsonAsync(url, new { handle = h });
            untracked = r.IsSuccessStatusCode;
            if (untracked) { var j = await r.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(); if (j.TryGetProperty("removedOn", out var ro) && ro.ValueKind == System.Text.Json.JsonValueKind.Array) removedOn = ro.EnumerateArray().Select(x => x.ToString()).ToArray(); }
        }
        catch (Exception ex) { _logger.LogWarning(ex, "xmajor untrack of {Handle} failed", h); }
        var now = DateTime.UtcNow;
        var n = await _db.XMajorAlerts.Where(a => a.Who == h && a.DeletedAt == null).ExecuteUpdateAsync(s => s.SetProperty(a => a.DeletedAt, now));
        _logger.LogInformation("xmajor: owner removed @{Handle} ({Alerts} alerts hidden, untracked={Untracked})", h, n, untracked);
        return Ok(new { ok = true, untracked, removedOn, hiddenAlerts = n });
    }
}
