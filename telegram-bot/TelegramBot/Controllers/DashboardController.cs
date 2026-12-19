using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TelegramBot.Data;
using TelegramBot.Models;
using TelegramBot.Services;

namespace TelegramBot.Controllers;

[ApiController]
[Route("api/[controller]")]
public partial class DashboardController : ControllerBase
{
    private readonly AppDbContext _dbContext;
    private readonly ILogger<DashboardController> _logger;
    private readonly ITelegramService _telegramService;
    private readonly AppConfigService _appConfig;
    private readonly MonitorStore _monitor;
    private readonly UserActivityService _activity;
    private readonly FeedService _feed;
    private readonly SourceWatchService _watch;

    public DashboardController(
        AppDbContext dbContext,
        ILogger<DashboardController> logger,
        ITelegramService telegramService,
        AppConfigService appConfig,
        MonitorStore monitor,
        UserActivityService activity,
        FeedService feed,
        SourceWatchService watch)
    {
        _watch = watch;
        _activity = activity;
        _feed = feed;
        _dbContext = dbContext;
        _logger = logger;
        _telegramService = telegramService;
        _appConfig = appConfig;
        _monitor = monitor;
    }

    // ---- Monitoring tab: is the app healthy? One call, read-only. ----
    private static string Ago(TimeSpan t) =>
        t.TotalSeconds < 90 ? $"{t.TotalSeconds:0}s ago" : t.TotalMinutes < 90 ? $"{t.TotalMinutes:0} min ago" : t.TotalHours < 48 ? $"{t.TotalHours:0.#} h ago" : $"{t.TotalDays:0} d ago";

    private static double? Pctl(List<double> v, double p)
    {
        if (v.Count == 0) return null;
        v.Sort();
        return v[(int)Math.Min(v.Count - 1, Math.Floor(p * (v.Count - 1)))];
    }

    private static object Tile(string label, string value) => new { l = label, v = value };

    // The first Id of the rows that came in after `since`, in a table whose Ids grow with ReceivedAt: bisection on the primary key.
    // receivedAtFrom(id) = ReceivedAt of the first row with Id >= id (null past the end). Returns maxId + 1 when no row is that recent.
    private static async Task<int> FirstIdAfterAsync(Func<int, Task<DateTime?>> receivedAtFrom, int? minId, int? maxId, DateTime since)
    {
        if (minId == null || maxId == null) return 0;
        int lo = minId.Value, hi = maxId.Value + 1;
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            var at = await receivedAtFrom(mid);
            if (at == null || at.Value > since) hi = mid; else lo = mid + 1;
        }
        return lo;
    }

    // ---- Accumulation tab: tokens the tracked traders keep buying over several days (not only on launch day). ----
    // Tickers of majors and tokenized assets that are not memecoins: hidden only when the token is old (or its age is unknown),
    // so a young memecoin that happens to be called BTC or ETH is not lost.
    private static readonly HashSet<string> MajorTickers = new(StringComparer.OrdinalIgnoreCase)
        { "BTC", "ETH", "BNB", "SOL", "WBTC", "CBBTC", "ZEC", "XMR", "DOGE", "LTC", "XRP", "ADA", "AVAX", "LINK", "TTWO", "DJT", "SPCX", "OPENAI", "ANTHRP" };

    // Lock alerts: what the Streamflow listener has heard, the last locks, and with ?sig= a dry run on a past creation
    // transaction (built exactly like a live one, but not saved and not sent).
    // send=owner also sends the owner both Telegram versions (full and free), marked as a preview, to check how they render.
    [HttpGet("locks")]
    public async Task<IActionResult> Locks([FromQuery] string? sig, [FromQuery] string? send, CancellationToken ct)
    {
        var svc = HttpContext.RequestServices.GetRequiredService<StreamflowLockService>();
        object? test = null;
        if (!string.IsNullOrWhiteSpace(sig))
        {
            var (ev, text) = await svc.TestAsync(sig.Trim(), ct);
            string? full = null, free = null, sent = null;
            if (ev != null && text != null && ev.SkipReason == null)
            {
                (full, free) = TelegramService.LockMessages(text, ev.Mint, Chain.SOL, ev.Symbol, StreamflowLockService.ExtraLinks(ev));
                if (send == "owner")
                {
                    var settings = HttpContext.RequestServices.GetRequiredService<Microsoft.Extensions.Options.IOptions<TelegramSettings>>().Value;
                    var owner = await _dbContext.Users.FindAsync(new object[] { settings.OwnerUserId }, ct);
                    if (owner != null)
                    {
                        await _telegramService.SendTestMessageAsync(owner.ChatId, "🧪 Preview of a lock alert, full version (paid/trial):\n\n" + full);
                        await _telegramService.SendTestMessageAsync(owner.ChatId, "🧪 Same lock, free version:\n\n" + free);
                        sent = "owner";
                    }
                }
            }
            test = new { lockEvent = ev, text, full, free, sent };
        }
        var recent = await _dbContext.LockEvents.AsNoTracking().OrderByDescending(e => e.Id).Take(20).ToListAsync(ct);
        return Ok(new { svc.Connected, svc.Heard, svc.Creates, svc.Alerted, svc.Skipped, svc.LastEventAt, svc.LastLockAt, test, recent });
    }

    [HttpGet("accumulation")]
    public async Task<IActionResult> GetAccumulation([FromServices] AccumulationService acc, [FromServices] TokenAgeService ages,
        [FromQuery] int days = 7, [FromQuery] int minDays = 2, [FromQuery] int minBuyers = 3, [FromQuery] int minBuyersPerDay = 2,
        [FromQuery] int minAgeHours = 0, [FromQuery] int maxAgeHours = 0, [FromQuery] string? chain = null, [FromQuery] int limit = 150)
    {
        days = Math.Clamp(days, 1, 30); minDays = Math.Clamp(minDays, 1, 30); minBuyers = Math.Clamp(minBuyers, 1, 100);
        minBuyersPerDay = Math.Clamp(minBuyersPerDay, 1, 20); minAgeHours = Math.Clamp(minAgeHours, 0, 24 * 3650); maxAgeHours = Math.Clamp(maxAgeHours, 0, 24 * 3650); limit = Math.Clamp(limit, 10, 400);
        var rows = await acc.GetAsync(days, minDays, minBuyers, minBuyersPerDay);
        if (!string.IsNullOrEmpty(chain)) rows = rows.Where(r => string.Equals(r.Chain, chain, StringComparison.OrdinalIgnoreCase)).ToList();

        // How old each token is: DexScreener's earliest pair (cached for good once known). A token it has no pair for yet gets a lower bound
        // instead: it is at least as old as our first tracked buy of it, so it is never shown as "new" while it has days of buying behind it.
        async Task<Dictionary<string, (double Minutes, bool Exact)>> AgesFor(IEnumerable<AccumulationRow> list)
        {
            var map = new Dictionary<string, (double, bool)>();
            using var gate = new SemaphoreSlim(8);
            await Task.WhenAll(list.Select(async r =>
            {
                if (!Enum.TryParse<Chain>(r.Chain, out var c)) return;
                await gate.WaitAsync();
                try
                {
                    var a = await ages.GetAgeAsync(c, r.Address, TimeSpan.FromSeconds(2));
                    var lower = r.FirstBuyAt != null && DateTime.TryParse(r.FirstBuyAt, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var fb)
                        ? Math.Max(0, (DateTime.UtcNow - fb).TotalMinutes) : 0;
                    lock (map) map[r.Chain + ":" + r.Address] = a?.CreatedAt is DateTime d ? (Math.Max(0, (DateTime.UtcNow - d).TotalMinutes), true) : (lower, false);
                }
                finally { gate.Release(); }
            }));
            return map;
        }

        // Filtering on age needs every candidate's age; without an age filter only the rows shown (plus the majors-looking ones) need it.
        var needAll = minAgeHours > 0 || maxAgeHours > 0;
        var pool = needAll ? rows.Take(500).ToList() : rows.Take(limit + 60).ToList();
        var ageMap = await AgesFor(pool);
        double? AgeOf(AccumulationRow r, out bool exact) { exact = false; if (!ageMap.TryGetValue(r.Chain + ":" + r.Address, out var v)) return null; exact = v.Exact; return v.Minutes; }

        var kept = new List<AccumulationRow>();
        foreach (var r in pool)
        {
            var age = AgeOf(r, out var exact);
            if (MajorTickers.Contains(r.Ticker) && (age is null || !exact || age.Value > 180 * 1440)) continue;
            if (minAgeHours > 0 && (age is null || age.Value < minAgeHours * 60.0)) continue;
            if (maxAgeHours > 0 && exact && age is double ag && ag > maxAgeHours * 60.0) continue;
            kept.Add(r);
        }
        // Without an age filter only part of the list was looked at (the rest is counted as matching, minus nothing it could not check).
        var total = needAll ? kept.Count : kept.Count + Math.Max(0, rows.Count - pool.Count);
        var today = DateTime.UtcNow.ToString("yyyy-MM-dd"); var yesterday = DateTime.UtcNow.AddDays(-1).ToString("yyyy-MM-dd");
        var shaped = kept.Take(limit).Select(r =>
        {
            var age = AgeOf(r, out var exact);
            double? pct = r.FirstPrice is > 0 && r.LastPrice is > 0 ? Math.Round((r.LastPrice.Value / r.FirstPrice.Value - 1) * 100, 1) : null;
            return new
            {
                r.Chain, r.Address, r.Ticker, days = r.SolidDays, r.BuyDays, r.Buyers, r.Sellers, r.Buys, r.Sells,
                buyUsd = Math.Round(r.BuyUsd), sellUsd = Math.Round(r.SellUsd), netUsd = Math.Round(r.BuyUsd - r.SellUsd),
                r.FirstBuyAt, r.LastBuyAt, pctSinceFirstBuy = pct, r.PerDay,
                buyersToday = r.PerDay.FirstOrDefault(d => d.Day == today)?.Buyers ?? 0, buyersYesterday = r.PerDay.FirstOrDefault(d => d.Day == yesterday)?.Buyers ?? 0,
                topBuyerPct = r.TopBuyerPct, ageMinutes = age, ageExact = exact, img = r.Img
            };
        }).ToList();

        return Ok(new
        {
            days, minDays, minBuyers, minBuyersPerDay, minAgeHours, maxAgeHours, total, shown = shaped.Count,
            note = "FOMO trades go back months; pump.fun trades only since 19 Oct. Days are whole UTC days, today included.",
            chains = Enum.GetNames<Chain>(),
            rows = shaped
        });
    }

    // Candles for one token's chart (price, per bar), one page of up to 300 bars ending before `before` (unix seconds; none = the
    // newest page), plus the supply to turn them into market cap.
    [HttpGet("accumulation/candles")]
    public async Task<IActionResult> GetAccumulationCandles([FromServices] AccumulationService acc, [FromServices] ChartCandleService candles,
        [FromQuery] string chain, [FromQuery] string address, [FromQuery] int days = 7, [FromQuery] int res = 5, [FromQuery] long? before = null)
    {
        if (string.IsNullOrWhiteSpace(address) || !Enum.TryParse<Chain>(chain, true, out var c)) return BadRequest(new { error = "chain and address are required" });
        res = res switch { <= 1 => 1, <= 5 => 5, <= 15 => 15, <= 60 => 60, _ => 240 };
        days = Math.Clamp(days, 1, 30);
        (List<TradePoint> Points, double? Supply)? trades = null;
        async Task<List<TradePoint>> Ours() { trades ??= await acc.TradesAsync(c, address.Trim(), days); return trades.Value.Points; }
        var got = await candles.PageAsync(c, address.Trim(), res, before, Ours);
        // pump.fun's own supply wins for the market cap; otherwise the one read from FOMO's figures
        var supply = got.Supply ?? (before is null ? (trades ??= await acc.TradesAsync(c, address.Trim(), days)).Supply : null);
        return Ok(new { chain = c.ToString(), address, days, res, before, source = got.Source, supply, createdMs = got.CreatedMs, hasOlder = got.HasOlder, bars = got.Bars });
    }

    // The trades behind one accumulation row, for the bubble chart.
    [HttpGet("accumulation/trades")]
    public async Task<IActionResult> GetAccumulationTrades([FromServices] AccumulationService acc, [FromQuery] string chain, [FromQuery] string address, [FromQuery] int days = 7)
    {
        if (string.IsNullOrWhiteSpace(address) || !Enum.TryParse<Chain>(chain, true, out var c)) return BadRequest(new { error = "chain and address are required" });
        var (points, supply) = await acc.TradesAsync(c, address.Trim(), days);
        return Ok(new { chain = c.ToString(), address, days, supply, count = points.Count, points });
    }

    // ---- Token age check (local dashboard only): what age is found for one token, plus the lookup counters. ----
    [HttpGet("token-age")]
    public async Task<IActionResult> GetTokenAge([FromServices] TokenAgeService ages, [FromQuery] string? chain, [FromQuery] string? address)
    {
        object? result = null;
        if (!string.IsNullOrEmpty(address) && Enum.TryParse<Chain>(chain, true, out var c))
        {
            var t0 = DateTime.UtcNow;
            var age = await ages.GetAgeAsync(c, address, TimeSpan.FromSeconds(3));
            result = new
            {
                answered = age != null,
                createdAt = age?.CreatedAt,
                ageMinutes = age?.CreatedAt is DateTime d ? Math.Round((DateTime.UtcNow - d).TotalMinutes, 1) : (double?)null,
                brandNew = age != null && age.CreatedAt == null,
                tookMs = (int)(DateTime.UtcNow - t0).TotalMilliseconds
            };
        }
        return Ok(new { result, cached = ages.Cached, hits = ages.Hits, misses = ages.Misses, lookups = ages.Looked, unknown = ages.Unknown, timedOut = ages.TimedOut, failed = ages.Failed });
    }

    // ---- Site activity tab: who uses the feed and the manage page, by name, what plan they are on, and what they did. ----
    private static string PlanOf(Models.User u)
    {
        var now = DateTime.UtcNow;
        return u.IsRN4L ? "lifetime" : u.IsRegisteredNurse && u.RNExpiresAt > now ? "paid" : u.TrialExpiresAt > now ? "trial" : "no access";
    }

    [HttpGet("activity")]
    public async Task<IActionResult> GetActivity([FromQuery] int days = 7)
    {
        days = Math.Clamp(days, 1, 90);
        var summary = await _activity.SummaryAsync(days);
        var lastAction = await _activity.LastActionsAsync(days);
        var live = _feed.LiveUsers();
        var ids = summary.Select(s => s.ChatId).Concat(live.Select(l => l.ChatId)).Distinct().ToList();
        var users = await _dbContext.Users.Where(u => ids.Contains(u.ChatId)).ToDictionaryAsync(u => u.ChatId);
        var now = DateTime.UtcNow;
        object Who(long id) => users.TryGetValue(id, out var u)
            ? new { chatId = id, username = u.Username, firstName = u.FirstName, plan = PlanOf(u), active = u.IsActive }
            : new { chatId = id, username = (string?)null, firstName = (string?)null, plan = "unknown", active = false };
        return Ok(new
        {
            days,
            onFeedNow = live.GroupBy(l => l.ChatId).Select(g => new { who = Who(g.Key), sinceSec = (int)(now - g.Min(x => x.Since)).TotalSeconds }),
            users = summary.Select(s => new
            {
                who = Who(s.ChatId), s.LastSeen, s.FeedOpens, s.FeedSeconds, s.ManageOpens, s.Actions, s.Clicks,
                lastAction = lastAction.TryGetValue(s.ChatId, out var a) ? new { a.At, a.Kind, a.Detail } : null
            })
        });
    }

    [HttpGet("activity/{chatId:long}")]
    public async Task<IActionResult> GetUserActivity(long chatId, [FromQuery] int limit = 200)
    {
        var rows = await _activity.RecentAsync(chatId, limit);
        // Actions name a trader by id: show the name, which is what a person wants to read.
        var idRx = new System.Text.RegularExpressions.Regex(@"""traderId"":(\d+)");
        var traderIds = rows.Select(r => r.Detail == null ? null : idRx.Match(r.Detail)).Where(m => m is { Success: true })
            .Select(m => int.Parse(m!.Groups[1].Value)).Distinct().ToList();
        var traders = await _dbContext.Traders.Where(t => traderIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id);
        string? Name(string? detail)
        {
            if (detail == null) return null;
            var m = idRx.Match(detail);
            return m.Success && traders.TryGetValue(int.Parse(m.Groups[1].Value), out var t) ? $"{t.Handle} ({t.Platform})" : null;
        }
        var user = await _dbContext.Users.FirstOrDefaultAsync(u => u.ChatId == chatId);
        return Ok(new
        {
            who = user == null ? null : new { chatId, username = user.Username, firstName = user.FirstName, plan = PlanOf(user) },
            rows = rows.Select(r => new { r.At, r.Kind, r.Detail, r.DurationSec, trader = Name(r.Detail) })
        });
    }

    // ---- Queue tab: alerts being sent right now, and the ones that just went out. In memory, cheap, polled every second. ----
    [HttpGet("queue")]
    public IActionResult GetQueue()
    {
        var live = _monitor.Live();
        var now = DateTime.UtcNow;
        double Sec(DateTime a, DateTime b) => Math.Round((b - a).TotalSeconds, 2);
        return Ok(new
        {
            pendingPaid = live.Sum(a => a.PaidTotal - a.PaidSent - a.PaidFailed),
            pendingFree = live.Sum(a => a.FreeTotal - a.FreeSent - a.FreeFailed),
            sending = live.Count(a => a.DoneAt == null && a.PaidTotal + a.FreeTotal > 0),
            alerts = live.Select(a => new
            {
                seq = a.Seq,
                at = a.StartedAt,
                ageSec = Sec(a.StartedAt, now),
                platform = a.Platform,
                type = a.Type,
                trader = a.Trader,
                ticker = a.Ticker,
                text = a.Text is { Length: > 160 } t ? t[..160] + "…" : a.Text,
                usd = a.UsdAmount,
                paid = new { total = a.PaidTotal, sent = a.PaidSent, failed = a.PaidFailed, doneSec = a.PaidDoneAt is { } d ? (double?)Sec(a.StartedAt, d) : null },
                free = new { total = a.FreeTotal, sent = a.FreeSent, failed = a.FreeFailed },
                doneSec = a.DoneAt is { } e ? (double?)Sec(a.StartedAt, e) : null,
            }),
        });
    }

    // The trader study: who is in it, who passed or was dismissed, and both numbers for each (A = entry 2 s after the first buy,
    // B = entry 2 s after the callout, live 1-second replays only).
    [HttpGet("study")]
    public async Task<IActionResult> GetStudy([FromServices] TraderStudyService study, CancellationToken ct)
    {
        var view = await study.ViewAsync(ct);
        return Ok(new
        {
            inStudy = view.Count(v => v.State == TraderStudyStates.Study),
            passed = view.Count(v => v.State == TraderStudyStates.Passed),
            dismissed = view.Count(v => v.State == TraderStudyStates.Dismissed),
            addedByUsers = view.Count(v => v.State == TraderStudyStates.User),
            minCalls = TraderStudyService.MinCalls,
            minDays = TraderStudyService.MinDays,
            study.Filling, study.LastFill, study.LastEvaluate,
            traders = view,
        });
    }

    [HttpPost("study/fill")]
    public IActionResult FillStudy([FromServices] TraderStudyService study)
    {
        if (study.Filling) return Ok(new { started = false, reason = "already running" });
        _ = Task.Run(async () => { try { await study.FillAsync(CancellationToken.None); } catch { /* logged inside */ } });
        return Ok(new { started = true });
    }

    [HttpGet("monitor")]
    public async Task<IActionResult> GetMonitor()
    {
        var now = DateTime.UtcNow;
        var hourAgo = now.AddHours(-1);
        var upSec = (now - _monitor.StartedAt).TotalSeconds;

        // The event tables have no index on ReceivedAt, so "the last hour" was a full scan (1-20 s, every 30 s while the dashboard
        // was open). Their Ids grow with time: the window's first Id is found by bisection on the primary key (~20 point lookups).
        var wsFrom = await FirstIdAfterAsync(
            id => _dbContext.WsEvents.AsNoTracking().Where(e => e.Id >= id).OrderBy(e => e.Id).Select(e => (DateTime?)e.ReceivedAt).FirstOrDefaultAsync(),
            await _dbContext.WsEvents.MinAsync(e => (int?)e.Id), await _dbContext.WsEvents.MaxAsync(e => (int?)e.Id), hourAgo);
        var pumpFrom = await FirstIdAfterAsync(
            id => _dbContext.PumpEvents.AsNoTracking().Where(e => e.Id >= id).OrderBy(e => e.Id).Select(e => (DateTime?)e.ReceivedAt).FirstOrDefaultAsync(),
            await _dbContext.PumpEvents.MinAsync(e => (int?)e.Id), await _dbContext.PumpEvents.MaxAsync(e => (int?)e.Id), hourAgo);
        var ws = await _dbContext.WsEvents.AsNoTracking().Where(e => e.Id >= wsFrom && e.ReceivedAt > hourAgo)
            .Select(e => new { e.ReceivedAt, e.CreatedAt }).ToListAsync();
        var pump = await _dbContext.PumpEvents.AsNoTracking().Where(e => e.Id >= pumpFrom && e.ReceivedAt > hourAgo)
            .Select(e => new { e.ReceivedAt, e.CreatedAt, e.Kind }).ToListAsync();
        var verdicts = (await _watch.EvaluateAsync(HttpContext.RequestAborted)).ToDictionary(v => v.Name);

        var components = new List<object>();

        // A sidecar's card: the watchdog's verdict (heartbeat, login, silence), then its numbers.
        object Sidecar(string name, string label, int events, List<double> lags, params object[] extraTiles)
        {
            var v = verdicts[name];
            double? age = v.LastBeat is DateTime lb ? (now - lb).TotalSeconds : null;
            var summary = v.Problem != null
                ? $"{v.Problem}" + (v.ProblemSince is DateTime ps ? $" · since {DateTime.SpecifyKind(ps, DateTimeKind.Utc).ToLocalTime():d MMM HH:mm}" : "")
                : age == null ? "waiting for the first heartbeat" : $"alive · last heartbeat {age:0}s ago";
            var med = Pctl(lags, 0.5);
            var p95 = Pctl(lags, 0.95);
            var tiles = new List<object>
            {
                Tile("Last event", v.LastEvent == null ? "—" : Ago(now - v.LastEvent.Value)),
                Tile("Events (1 h)", events.ToString()),
                Tile("Median delay", med == null ? "—" : $"{med / 1000.0:0.0} s"),
                Tile("Slowest 5%", p95 == null ? "—" : $"{p95 / 1000.0:0.0} s"),
                Tile(v.LoginEstimated ? "Login runs out (est.)" : "Login runs out", v.LoginExpiresAt is DateTime exp
                    ? exp <= now ? "already" : $"in {SourceWatchService.Left(exp - now)}" : "—"),
                Tile("Last heartbeat", age == null ? "—" : $"{age:0}s ago"),
            };
            tiles.AddRange(extraTiles);
            var info = new Dictionary<string, string>();
            if (v.LoginExpiresAt is DateTime e)
                info["Login"] = (v.LoginCookie != null ? $"cookie {v.LoginCookie}" : "30 days after the last login seen") + $" · until {DateTime.SpecifyKind(e, DateTimeKind.Utc).ToLocalTime():d MMM HH:mm}";
            return new { name, label, state = v.State == "held" ? "idle" : v.State, summary, fix = v.Fix, tiles, recent = Array.Empty<object>(), info };   // held = its sidecar is down (own card)
        }

        static List<double> Lags(IEnumerable<(DateTime rec, DateTime? cr)> xs) =>
            xs.Where(x => x.cr.HasValue).Select(x => Math.Max(0, (x.rec - x.cr!.Value).TotalMilliseconds)).ToList();

        components.Add(Sidecar("fomo", "👀 FOMO sidecar (account 2)", ws.Count, Lags(ws.Select(e => (e.ReceivedAt, e.CreatedAt)))));
        var pumpTrades = pump.Count(e => e.Kind == "trade");
        components.Add(Sidecar("pump", "💊 Pump sidecar", pump.Count, Lags(pump.Select(e => (e.ReceivedAt, e.CreatedAt))),
            Tile("Pump trades (1 h)", pumpTrades.ToString())));

        // Telegram delivery
        var alerts = _monitor.Alerts(TimeSpan.FromHours(1));
        var sent = alerts.Sum(a => a.Recipients);
        var failed = alerts.Sum(a => a.Failed);
        var failRate = sent + failed == 0 ? 0.0 : failed / (double)(sent + failed);
        var fan = alerts.Select(a => (double)a.FanOutMs).ToList();
        var lastAlert = alerts.Count == 0 ? (DateTime?)null : alerts.Max(a => a.At);
        var deliveryState = !_telegramService.IsConfigured() ? "down" : alerts.Count == 0 ? "idle" : failRate > 0.30 ? "down" : failRate > 0.05 ? "degraded" : "ok";
        var deliverySummary = !_telegramService.IsConfigured() ? "Telegram bot is not configured"
            : alerts.Count == 0 ? "no alert has gone out since the backend started (or in the last hour)"
            : $"{alerts.Count} alerts reached {sent} chats in the last hour" + (failed > 0 ? $", {failed} failed" : ", none failed");
        components.Add(new
        {
            name = "telegram", label = "✈️ Telegram delivery", state = deliveryState, summary = deliverySummary,
            tiles = new List<object>
            {
                Tile("Alerts (1 h)", alerts.Count.ToString()),
                Tile("Messages sent", sent.ToString()),
                Tile("Failed", failed.ToString()),
                Tile("Fan-out median", Pctl(fan.ToList(), 0.5) is double m ? $"{m / 1000.0:0.0} s" : "—"),
                Tile("Fan-out slowest", fan.Count == 0 ? "—" : $"{fan.Max() / 1000.0:0.0} s"),
                Tile("Last alert", lastAlert == null ? "—" : Ago(now - lastAlert.Value)),
            },
            recent = Array.Empty<object>(),
            info = new Dictionary<string, string> { ["Alerts since start"] = _monitor.Alerts(TimeSpan.FromHours(24)).Count.ToString() },
        });

        // ---- Alert speed, stage by stage. Every gap between two backend/sidecar stamps is exact (same PC clock);
        // only "from the source" uses the source's own clock, so it is shifted by the NTP offset and is good to ±0.5 s
        // (pump.fun and FOMO give whole seconds).
        var off = _monitor.ClockOffsetMs;   // positive = this PC is behind real time
        var a30 = _monitor.Alerts(TimeSpan.FromMinutes(30));
        object Stage(string label, string note, IEnumerable<double> values)
        {
            var l = values.Where(x => x >= -1000 && x < 900_000).Select(x => Math.Max(0, x)).ToList();
            return new { label, note, n = l.Count, p50 = Pctl(l.ToList(), 0.5), p90 = Pctl(l.ToList(), 0.9), max = l.Count == 0 ? (double?)null : l.Max() };
        }
        var trades = a30.Where(a => a.Platform == "Pump" && (a.Via == "stream" || a.Via == "rest") && a.SidecarRecvMs.HasValue && a.SourceCreatedMs.HasValue).ToList();
        var stages = new List<object>
        {
            Stage("1a · pump.fun → our sidecar, live stream", "pump.fun's own publish delay is in here; same data the website gets", trades.Where(a => a.Via == "stream").Select(a => (double)(a.SidecarRecvMs!.Value + off - a.SourceCreatedMs!.Value))),
            Stage("1b · pump.fun → our sidecar, slower poll", "trades the live stream did not deliver", trades.Where(a => a.Via == "rest").Select(a => (double)(a.SidecarRecvMs!.Value + off - a.SourceCreatedMs!.Value))),
            Stage("2 · sidecar → backend", "one local HTTP call", trades.Where(a => a.ArrivedMs > 0).Select(a => (double)(a.ArrivedMs - a.SidecarRecvMs!.Value))),
            Stage("3 · backend → web feed", "who gets it + database lookups, then the website /feed is fed", a30.Where(a => a.ArrivedMs > 0 && a.PublishedMs > 0).Select(a => (double)(a.PublishedMs - a.ArrivedMs))),
            Stage("4 · web feed → FIRST Telegram message", "Telegram accepted the first alert", a30.Where(a => a.PublishedMs > 0 && a.FirstAckMs.HasValue).Select(a => (double)(a.FirstAckMs!.Value - a.PublishedMs))),
            Stage("5 · web feed → last PAYING user", "paying and trial users go first", a30.Where(a => a.PublishedMs > 0 && a.PaidLastAckMs.HasValue).Select(a => (double)(a.PaidLastAckMs!.Value - a.PublishedMs))),
            Stage("6 · web feed → everybody", "the free tail, behind the 25 messages/s Telegram limit", a30.Where(a => a.PublishedMs > 0 && a.LastAckMs.HasValue).Select(a => (double)(a.LastAckMs!.Value - a.PublishedMs))),
            Stage("TOTAL · pump.fun → web feed", "clock-corrected, ±0.5 s", trades.Where(a => a.PublishedMs > 0).Select(a => (double)(a.PublishedMs + off - a.SourceCreatedMs!.Value))),
            Stage("TOTAL · pump.fun → first Telegram message", "clock-corrected, ±0.5 s: this is how fast an alert reaches a user", trades.Where(a => a.FirstAckMs.HasValue).Select(a => (double)(a.FirstAckMs!.Value + off - a.SourceCreatedMs!.Value))),
            Stage("TOTAL · pump.fun → last paying user", "clock-corrected, ±0.5 s", trades.Where(a => a.PaidLastAckMs.HasValue).Select(a => (double)(a.PaidLastAckMs!.Value + off - a.SourceCreatedMs!.Value))),
        };
        var viaStream = a30.Count(a => a.Platform == "Pump" && a.Via == "stream");
        var viaRest = a30.Count(a => a.Platform == "Pump" && a.Via == "rest");

        // Is pump.fun's live stream actually delivering? (It sat silent for hours once, and degraded again later.)
        var a10 = _monitor.Alerts(TimeSpan.FromMinutes(10)).Where(a => a.Platform == "Pump" && (a.Via == "stream" || a.Via == "rest")).ToList();
        var s10 = a10.Count(a => a.Via == "stream"); var r10 = a10.Count - s10;
        var lastStream = a10.Where(a => a.Via == "stream").Select(a => (DateTime?)a.At).DefaultIfEmpty(null).Max();
        var streamState = a10.Count < 5 ? "idle" : s10 == 0 ? "down" : s10 * 100 / a10.Count < 60 ? "degraded" : "ok";
        var streamSummary = a10.Count < 5 ? "too few trades in the last 10 minutes to judge"
            : s10 == 0 ? $"the live stream delivered nothing in 10 min; {r10} trades only came through the slower poll"
            : $"live stream delivered {s10 * 100 / a10.Count}% of the last {a10.Count} trades; {r10} came through the slower poll";
        components.Add(new
        {
            name = "stream", label = "⚡ Pump live stream (what makes alerts fast)", state = streamState, summary = streamSummary,
            tiles = new List<object> { Tile("Via stream (10 min)", s10.ToString()), Tile("Via slow poll (10 min)", r10.ToString()), Tile("Last stream trade", lastStream == null ? "—" : Ago(now - lastStream.Value)), Tile("Share in 30 min", viaStream + viaRest == 0 ? "—" : $"{100 * viaStream / (viaStream + viaRest)}%") },
            recent = Array.Empty<object>(), info = new Dictionary<string, string>(),
        });

        // Website: the real public path, and the local Caddy
        object Site(string name, string label, string probe, string what)
        {
            var ps = _monitor.Probes(probe);
            if (ps.Count == 0)
                return new { name, label, state = "idle", summary = "waiting for the first check", tiles = new List<object>(), recent = Array.Empty<object>(), info = new Dictionary<string, string>() };
            var last = ps[^1];
            bool Ok(ProbeRecord p) => p.Status is >= 200 and < 400;
            var state = Ok(last) ? "ok" : ps.TakeLast(3).All(p => !Ok(p)) && ps.Count >= 3 ? "down" : "degraded";
            var okMs = ps.Where(Ok).TakeLast(15).Select(p => (double)p.Ms).ToList();
            var summary = Ok(last) ? $"{what}: HTTP {last.Status} in {last.Ms} ms" : $"{what}: failing ({(last.Status == 0 ? last.Error : "HTTP " + last.Status)})";
            return new
            {
                name, label, state, summary,
                tiles = new List<object>
                {
                    Tile("Last check", Ago(now - last.At)),
                    Tile("Latency (median)", Pctl(okMs, 0.5) is double md ? $"{md:0} ms" : "—"),
                    Tile("Success (last " + ps.Count + ")", $"{100.0 * ps.Count(Ok) / ps.Count:0}%"),
                },
                recent = ps.Select(p => new { at = p.At, status = p.Status, ms = p.Ms }).ToArray(),
                info = new Dictionary<string, string>(),
            };
        }
        components.Add(Site("site-public", "🌐 Website, public path", "public", "internet → Cloudflare → tunnel → this PC"));
        components.Add(Site("site-local", "🏠 Website, local Caddy", "local", "127.0.0.1:8080"));

        // Users + database + machine
        var users = await _dbContext.Users.AsNoTracking().Where(u => u.IsActive)
            .Select(u => new { u.IsRN4L, u.IsRegisteredNurse, u.RNExpiresAt, u.TrialExpiresAt, u.NotifyPumpBuySell, u.NotifyPumpCallouts, u.NotifyFomoBuySell }).ToListAsync();
        var rn4l = users.Count(u => u.IsRN4L);
        var paid = users.Count(u => !u.IsRN4L && u.IsRegisteredNurse && u.RNExpiresAt > now);
        var trial = users.Count(u => !u.IsRN4L && !(u.IsRegisteredNurse && u.RNExpiresAt > now) && u.TrialExpiresAt > now);
        var free = users.Count - rn4l - paid - trial;

        double dbMb = 0; try { dbMb = new FileInfo("fomofaster_ws.db").Length / 1048576.0; } catch { }
        double freeGb = 0; try { freeGb = new DriveInfo(Path.GetPathRoot(Environment.CurrentDirectory)!).AvailableFreeSpace / 1073741824.0; } catch { }
        var proc = System.Diagnostics.Process.GetCurrentProcess();
        var memMb = proc.WorkingSet64 / 1048576.0;
        var clockKnown = _monitor.ClockCheckedAt.HasValue;
        var clockText = !clockKnown ? "not measured yet" : $"{Math.Abs(off) / 1000.0:0.0} s {(off >= 0 ? "behind" : "ahead")}";
        var sysState = freeGb < 3 ? "down" : freeGb < 10 || memMb > 2500 || (clockKnown && Math.Abs(off) > 1000) ? "degraded" : "ok";
        components.Add(new
        {
            name = "system", label = "🖥️ This machine and the database", state = sysState,
            summary = $"backend up {(upSec < 3600 ? (upSec / 60).ToString("0") + " min" : (upSec / 3600).ToString("0.#") + " h")} · {freeGb:0} GB free on disk · clock {clockText}" + (clockKnown && Math.Abs(off) > 1000 ? " (Windows time service is stopped: turn on Set time automatically and press Sync now)" : ""),
            tiles = new List<object>
            {
                Tile("PC clock vs real time", clockText),
                Tile("Backend uptime", upSec < 3600 ? $"{upSec / 60:0} min" : $"{upSec / 3600:0.#} h"),
                Tile("Backend memory", $"{memMb:0} MB"),
                Tile("Database", $"{dbMb:0} MB"),
                Tile("Free disk", $"{freeGb:0} GB"),
            },
            recent = Array.Empty<object>(),
            info = new Dictionary<string, string>(),
        });

        var live = components.Select(c => (dynamic)c).Where(c => (string)c.state != "idle").ToList();
        var bad = live.Where(c => (string)c.state != "ok").ToList();
        var overall = bad.Any(c => (string)c.state == "down") ? "down" : bad.Count > 0 ? "degraded" : "ok";
        var text = bad.Count == 0 ? "All systems healthy" : bad.Count == 1 ? $"1 thing needs attention: {(string)bad[0].label}" : $"{bad.Count} things need attention";

        var byType = await _dbContext.Notifications.AsNoTracking().Where(n => n.SentAt > hourAgo)
            .GroupBy(n => new { n.Platform, n.Type }).Select(g => new { platform = g.Key.Platform.ToString(), type = g.Key.Type.ToString(), n = g.Count() }).ToListAsync();

        return Ok(new
        {
            monitor = new { overall = new { state = overall, text }, uptimeSec = (int)upSec, components },
            alertsLastHour = byType.OrderByDescending(x => x.n),
            users = new { active = users.Count, rn4l, paid, trial, free, pumpTxOn = users.Count(u => u.NotifyPumpBuySell), pumpCalloutsOn = users.Count(u => u.NotifyPumpCallouts), fomoTxOn = users.Count(u => u.NotifyFomoBuySell) },
            rollout = new { pumpTradeAlerts = (await _appConfig.GetAsync("PumpTradeAlerts")) ?? "owner" },
            pipeline = new { windowMin = 30, alerts = a30.Count, pumpTrades = trades.Count, viaStream, viaRest, clockOffsetMs = off, clockCheckedAt = _monitor.ClockCheckedAt, stages },
            generatedAt = now,
        });
    }

    [HttpGet("notifications")]
    public async Task<IActionResult> GetRecentNotifications([FromQuery] int limit = 50, [FromQuery] int? id = null)
    {
        try
        {
            // Get total active users count (single query)
            var totalUsers = await _dbContext.Users.CountAsync(u => u.IsActive);

            // Get recent notifications (single query)
            var recentNotifications = id.HasValue
                ? await _dbContext.Notifications.Where(n => n.Id == id.Value).ToListAsync()
                : await _dbContext.Notifications
                    .OrderByDescending(n => n.SentAt)
                    .Take(limit)
                    .ToListAsync();

            var notificationIds = recentNotifications.Select(n => n.Id).ToList();

            // Get all sent messages for these notifications (single query)
            var sentMessagesData = await _dbContext.SentMessages
                .Where(sm => notificationIds.Contains(sm.NotificationId))
                .GroupBy(sm => sm.NotificationId)
                .Select(g => new
                {
                    NotificationId = g.Key,
                    RecipientCount = g.Count(),
                    IsManuallyEdited = g.Any(sm => sm.IsManuallyEdited),
                    IsSystemEdited = g.Any(sm => sm.IsSystemEdited),
                    EditedAt = g.Where(sm => (sm.IsManuallyEdited || sm.IsSystemEdited) && sm.EditedAt != null)
                                .Select(sm => sm.EditedAt)
                                .Max()
                })
                .ToListAsync();

            // Create lookup dictionary for O(1) access
            var sentMessagesLookup = sentMessagesData.ToDictionary(x => x.NotificationId);

            // Combine data in memory
            var notifications = recentNotifications
                .Select(n =>
                {
                    var sentData = sentMessagesLookup.GetValueOrDefault(n.Id);
                    return new
                    {
                        id = n.Id,
                        message = n.Message,
                        ticker = n.Ticker,
                        trader = n.Trader,
                        contractAddress = n.ContractAddress,
                        chain = n.Chain?.ToString(),
                        sentAt = n.SentAt,
                        recipientCount = sentData?.RecipientCount ?? 0,
                        totalUsers = totalUsers,
                        marketCapAtNotification = n.MarketCapAtNotification
                    };
                })
                .OrderBy(n => n.sentAt) // Chronological order
                .ToList();

            return Ok(new
            {
                status = "success",
                notifications
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error fetching dashboard notifications");
            return StatusCode(500, new
            {
                status = "error",
                message = "Failed to fetch notifications"
            });
        }
    }

    [HttpGet("notifications/{id}/recipients")]
    public async Task<IActionResult> GetNotificationRecipients(int id)
    {
        try
        {
            // Get all users who received this notification
            var recipients = await _dbContext.SentMessages
                .Where(sm => sm.NotificationId == id)
                .Join(_dbContext.Users,
                    sm => sm.ChatId,
                    u => u.ChatId,
                    (sm, u) => new
                    {
                        chatId = u.ChatId,
                        username = u.Username,
                        firstName = u.FirstName
                    })
                .ToListAsync();

            return Ok(new
            {
                status = "success",
                recipients
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error fetching notification recipients");
            return StatusCode(500, new
            {
                status = "error",
                message = "Failed to fetch recipients"
            });
        }
    }

    [HttpGet("payments")]
    public async Task<IActionResult> GetPayments()
    {
        try
        {
            var users = await _dbContext.Users.ToListAsync();
            var payments = await _dbContext.PendingPayments.ToListAsync();

            var now = DateTime.UtcNow;

            var rows = users
                .Where(u => payments.Any(p => p.ChatId == u.ChatId) || u.IsRegisteredNurse || u.IsRN4L)
                .Select(u =>
                {
                    var userPayments = payments.Where(p => p.ChatId == u.ChatId).ToList();
                    var latestPending = userPayments
                        .Where(p => !p.IsConfirmed && p.ExpiresAt > now)
                        .OrderByDescending(p => p.CreatedAt)
                        .FirstOrDefault();
                    var latestExpiredRequest = userPayments
                        .Where(p => !p.IsConfirmed && p.ExpiresAt <= now)
                        .OrderByDescending(p => p.ExpiresAt)
                        .FirstOrDefault();
                    var confirmed = userPayments.FirstOrDefault(p => p.IsConfirmed);

                    string status;
                    if (u.IsRN4L || u.IsRegisteredNurse)
                        status = "active";
                    else if (latestPending != null)
                        status = "pending";
                    else if (confirmed != null)
                        status = "expired_sub";
                    else if (latestExpiredRequest != null)
                        status = "expired_request";
                    else if (!u.IsActive && userPayments.Any())
                        status = "blocked";
                    else
                        status = "expired_request";

                    var relevantPayment = latestPending ?? confirmed ?? latestExpiredRequest;

                    return new
                    {
                        chatId = u.ChatId,
                        username = u.Username,
                        firstName = u.FirstName,
                        isRN4L = u.IsRN4L,
                        isRegisteredNurse = u.IsRegisteredNurse,
                        rnExpiresAt = u.RNExpiresAt,
                        isActive = u.IsActive,
                        isOnNewBot = u.IsOnNewBot,
                        status,
                        wallet = relevantPayment?.WalletPublicKey,
                        requestedAt = relevantPayment?.CreatedAt,
                        paymentDate = confirmed?.ConfirmedAt,
                        expiresAt = latestPending?.ExpiresAt
                    };
                })
                .ToList();

            return Ok(new { status = "success", payments = rows });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error fetching payments");
            return StatusCode(500, new { status = "error", message = "Failed to fetch payments" });
        }
    }

    [HttpPost("payments/grant")]
    public async Task<IActionResult> GrantAccess([FromBody] GrantAccessRequest request)
    {
        try
        {
            var user = await _dbContext.Users.FirstOrDefaultAsync(u => u.ChatId == request.ChatId);
            if (user == null)
                return NotFound(new { status = "error", message = "User not found" });

            var subDays = await _appConfig.GetSubscriptionDaysAsync();
            if (request.IsRN4L)
            {
                user.IsRN4L = true;
                user.IsRegisteredNurse = true;
                user.RNExpiresAt = null;
            }
            else
            {
                user.IsRegisteredNurse = true;
                user.RNExpiresAt = DateTime.UtcNow.AddDays(subDays);
            }

            await _dbContext.SaveChangesAsync();

            var msg = request.IsRN4L
                ? "✅ You've been granted lifetime access to GROUPCHAT. Welcome to the club."
                : $"✅ You've been granted {subDays} days of full access (until {user.RNExpiresAt:yyyy-MM-dd}). Enjoy.";

            await _telegramService.SendPlainMessageAsync(request.ChatId, msg);

            _logger.LogInformation("Manually granted {Type} to ChatId={ChatId}", request.IsRN4L ? "RN4L" : $"RN{subDays}d", request.ChatId);
            return Ok(new { status = "success" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error granting access");
            return StatusCode(500, new { status = "error", message = "Failed to grant access" });
        }
    }

    [HttpPost("payments/revoke")]
    public async Task<IActionResult> RevokeAccess([FromBody] RevokeAccessRequest request)
    {
        try
        {
            var user = await _dbContext.Users.FirstOrDefaultAsync(u => u.ChatId == request.ChatId);
            if (user == null)
                return NotFound(new { status = "error", message = "User not found" });

            user.IsRegisteredNurse = false;
            user.IsRN4L = false;
            user.RNExpiresAt = null;

            await _dbContext.SaveChangesAsync();
            await _telegramService.SendPlainMessageAsync(request.ChatId, "Your GROUPCHAT access has been revoked. Use /subscribe to resubscribe.");

            _logger.LogInformation("Manually revoked access for ChatId={ChatId}", request.ChatId);
            return Ok(new { status = "success" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error revoking access");
            return StatusCode(500, new { status = "error", message = "Failed to revoke access" });
        }
    }

    [HttpGet("config")]
    public async Task<IActionResult> GetConfig()
    {
        // Secrets (session signing key, gas wallet private key) never leave the server: the value is replaced by a mask.
        var configs = (await _appConfig.GetAllAsync()).Select(c => AppConfigService.SecretKeys.Contains(c.Key)
            ? new AppConfig { Id = c.Id, Key = c.Key, Value = string.IsNullOrEmpty(c.Value) ? "" : "(hidden)", Description = c.Description, UpdatedAt = c.UpdatedAt }
            : c).ToList();
        return Ok(new { status = "success", configs });
    }

    // Ranks Fomo handles seen trading in our own WsEvent history that we've never
    // added as tracked Traders. EV per handle = mean forward return of their buys,
    // where "forward return" is the token's peak MarketCap in the following window
    // (any trader's events on that token) vs. MarketCap at their buy — i.e. "what if
    // you bought the instant they did and sold at the local top". Optimistic upper
    // bound (no slippage/exact-timing), but a clean relative ranking signal since
    // MarketCap-at-trade is the platform's own number, not something we estimate.
    [HttpGet("trader-ev-suggestions")]
    public async Task<IActionResult> TraderEvSuggestions([FromQuery] int minBuys = 3, [FromQuery] int windowHours = 72, [FromQuery] int topN = 50)
    {
        var swapTypes = new[] { "swap_buy", "swap_sell" };
        var events = await _dbContext.WsEvents
            .Where(e => swapTypes.Contains(e.Type) && e.UserHandle != null && e.TokenAddress != null && e.MarketCap != null && e.CreatedAt != null)
            .Select(e => new { e.Type, Handle = e.UserHandle!, e.TokenAddress, MarketCap = e.MarketCap!.Value, CreatedAt = e.CreatedAt!.Value, e.Ticker })
            .ToListAsync();

        var trackedHandles = (await _dbContext.Traders.Select(t => t.Handle).ToListAsync())
            .Select(h => h.ToLowerInvariant()).ToHashSet();

        var byToken = events.GroupBy(e => e.TokenAddress)
            .ToDictionary(g => g.Key!, g => g.OrderBy(e => e.CreatedAt).ToList());

        var window = TimeSpan.FromHours(windowHours);
        var buyMultiples = new Dictionary<string, List<(double Multiple, string Ticker)>>(StringComparer.OrdinalIgnoreCase);

        foreach (var buy in events.Where(e => e.Type == "swap_buy"))
        {
            if (buy.MarketCap <= 0) continue;
            var timeline = byToken[buy.TokenAddress!];
            var peak = timeline
                .Where(e => e.CreatedAt > buy.CreatedAt && e.CreatedAt <= buy.CreatedAt + window)
                .Select(e => (decimal?)e.MarketCap)
                .DefaultIfEmpty(null)
                .Max();

            if (peak == null) continue;
            var multiple = (double)(peak.Value / buy.MarketCap);

            if (!buyMultiples.TryGetValue(buy.Handle, out var list))
                buyMultiples[buy.Handle] = list = new List<(double, string)>();
            list.Add((multiple, buy.Ticker ?? "?"));
        }

        var results = buyMultiples
            .Where(kv => !trackedHandles.Contains(kv.Key.ToLowerInvariant()) && kv.Value.Count >= minBuys)
            .Select(kv =>
            {
                var multiples = kv.Value.Select(x => x.Multiple).OrderBy(x => x).ToList();
                var winRate = multiples.Count(m => m >= 2.0) / (double)multiples.Count;
                var avgReturn = multiples.Average(m => m - 1.0);
                var median = multiples[multiples.Count / 2];
                var topTickers = kv.Value.OrderByDescending(x => x.Multiple).Take(5).Select(x => $"{x.Ticker} ({x.Multiple:0.0}x)");
                return new
                {
                    Handle = kv.Key,
                    Buys = multiples.Count,
                    WinRate = Math.Round(winRate * 100, 1),
                    AvgReturnPct = Math.Round(avgReturn * 100, 1),
                    MedianMultiple = Math.Round(median, 2),
                    TopCalls = topTickers,
                    ProfileUrl = $"https://fomo.family/profile/{kv.Key}"
                };
            })
            .OrderByDescending(r => r.AvgReturnPct)
            .Take(topN)
            .ToList();

        return Ok(new { status = "success", windowHours, minBuys, candidatesEvaluated = buyMultiples.Count, results });
    }

    [HttpPost("config")]
    public async Task<IActionResult> SetConfig([FromBody] SetConfigRequest request)
    {
        if (AppConfigService.SecretKeys.Contains(request.Key) || request.Key == AppConfigService.SweepFeePayerAddressKey)
            return BadRequest(new { status = "error", message = "This value is managed by the server and cannot be changed here." });
        try
        {
            await _appConfig.SetAsync(request.Key, request.Value, request.Description);
            return Ok(new { status = "success" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error setting config {Key}", request.Key);
            return StatusCode(500, new { status = "error", message = "Failed to save config" });
        }
    }

    // Sweeps every confirmed payment wallet to the treasury: USDC and SOL in one transaction per wallet, fees and rent paid by the
    // gas wallet (PaymentSweepService). Moves real money; the page asks for confirmation first.
    [HttpPost("payments/sweep")]
    public async Task<IActionResult> SweepPayments()
    {
        try
        {
            var treasury = await _appConfig.GetTreasuryWalletAsync();
            if (string.IsNullOrWhiteSpace(treasury))
                return BadRequest(new { status = "error", message = "Treasury wallet not configured. Set TreasuryWalletAddress in Config tab." });

            var sweeper = HttpContext.RequestServices.GetRequiredService<PaymentSweepService>();
            var outcome = await sweeper.SweepAsync(treasury.Trim(), CancellationToken.None); // not tied to the request: a dropped connection must not abandon a half-done sweep
            if (outcome == null)
                return Conflict(new { status = "error", message = "A sweep is already running." });

            var errors = outcome.Results.Where(r => r.Error != null).Select(r => $"{r.Wallet}: {r.Error}").ToList();
            return Ok(new
            {
                status = "success",
                swept = outcome.Swept,
                alreadyEmpty = outcome.AlreadyEmpty,
                errors,
                results = outcome.Results.Select(r => new { wallet = r.Wallet, currency = r.Currency, usdc = r.Usdc, sol = r.Sol, signature = r.Signature, error = r.Error, mode = r.Mode }),
                gasWallet = new { address = outcome.GasWallet, sol = outcome.GasSol, funded = outcome.GasFunded }
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error sweeping payments");
            return StatusCode(500, new { status = "error", message = ex.Message });
        }
    }
}

public record GrantAccessRequest(long ChatId, bool IsRN4L);
public record RevokeAccessRequest(long ChatId);
public record SetConfigRequest(string Key, string Value, string? Description);