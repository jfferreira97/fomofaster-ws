using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using TelegramBot.Data;
using TelegramBot.Models;

namespace TelegramBot.Services;

// Handles of the traders in the study right now, for the hot paths that must leave them out (TRENDING) or treat them apart (the
// first-buy capture). Filled by TraderStudyService at start and on every change.
public static class TraderStudyRoster
{
    private static readonly ConcurrentDictionary<string, byte> Handles = new(StringComparer.OrdinalIgnoreCase);
    private static string Key(Platform p, string h) => $"{p}|{h}";
    public static bool Contains(Platform platform, string? handle) => !string.IsNullOrEmpty(handle) && Handles.ContainsKey(Key(platform, handle));
    public static void Add(Platform platform, string handle) => Handles[Key(platform, handle)] = 0;
    public static void Remove(Platform platform, string handle) => Handles.TryRemove(Key(platform, handle), out _);
    public static void Reset(IEnumerable<(Platform, string)> all)
    {
        Handles.Clear();
        foreach (var (p, h) in all) Add(p, h);
    }
    public static int Count => Handles.Count;
}

// One of the two numbers a study trader is judged on: a follower who buys 2 s after the trader's first buy of a coin (A), or 2 s after
// their callout (B), on live 1-second captures only. What counts is the multiple: the highest price in the 24 h after that entry.
// Hit2x/3x/5x = share of the calls that got there, PeakMed = the median multiple.
public record StudyMetric(int N, double? Hit2x, double? Hit3x, double? Hit5x, double? PeakMed, double? JumpMed, int Days = 0)
{
    public bool Qualified => N >= TraderStudyService.MinCalls && Days >= TraderStudyService.MinDays;
    public bool Good => Qualified && Hit2x >= TraderStudyService.Pass2x && Hit3x >= TraderStudyService.Pass3x;
    public bool Bad => Qualified && Hit2x < TraderStudyService.Fail2x && Hit3x < TraderStudyService.Fail3x;
}

public record StudyTraderView(int Id, string Handle, string? State, DateTime? StartedAt, DateTime? EndedAt, string? Note,
    StudyMetric FirstBuy, StudyMetric Callout, int Pending, int LiveCallouts, int LiveTrades, int BuysCaptured, DateTime? LastEventAt);

// The trader study: finds pump.fun traders we do not track, follows them with our pump.fun account and measures them like the ratings
// do, but only from what a follower could really get: the price 2 s after the trader's first buy (A) and 2 s after their callout (B).
// Users see nothing of them (Trader.Study, a global query filter). After enough live calls a trader passes (becomes an ordinary trader,
// announced like a new one) or is dismissed (unfollowed, never picked again). A user adding one takes it out of the study at once.
//   - Fill, daily: candidates are the traders pump.fun lists as the best on the coins that ran (its PnL boards' coins, its top tokens,
//     and the coins of our own alerts that made 3x this week), counted by how many of those coins they were in. Filters: a pump.fun
//     username, not banned, not a dev shilling their own coin, callouts at a human pace (8+ in 30 days, 1+ this week, under 40 a day).
//     pump.fun's tail PnL and follower counts are not used: copiers in the same block make the trader's own numbers unreachable.
//   - Evaluate, daily inside the categorizer run (after the replays, before the rating), so a trader who passes is rated that same run.
public class TraderStudyService : BackgroundService
{
    // A verdict needs 30+ live calls spread over 4+ different days. With 15 calls and either mark enough, a simulated typical trader
    // passed about half the time by luck; with 30 and both marks, about one in five (2026-12-23).
    public const int MinCalls = 30;
    public const int MinDays = 4;
    private const int MinCallouts30 = 8;        // pump.fun activity to be picked at all (callouts in 30 days)
    // How many at once: bounded by the daily replay (each live call costs a candle fetch in the categorizer run, which is paced by
    // pump.fun's rate limit) and by what our one pump.fun account follows. A study trader makes ~5 calls a day; the
    // run replays ~230 calls an hour and starts 24 h after the last one ended, so at 250 a full cycle takes about 40 h.
    private const int Cap = 250;
    private const int DailyAdds = 30;
    private static readonly TimeSpan Cooldown = TimeSpan.FromDays(30);   // a dismissed trader can be picked again after this, from zero
    // Share of calls that reach 2x / 3x within 24 h of the +2 s entry. Our own traders with 15+ live calls (2026-12-22): typical 34% / 18%,
    // best quarter 39% / 23%, worst quarter 29% / 12%. Passing = like our best quarter on both; failing = clearly below typical on both.
    public const double Pass2x = 0.40, Pass3x = 0.25;
    public const double Fail2x = 0.30, Fail3x = 0.15;
    private static readonly TimeSpan MaxStudy = TimeSpan.FromDays(21);
    private static readonly TimeSpan Inactive = TimeSpan.FromDays(5);
    // After a week with fewer calls than this on either metric, 30 will not come within MaxStudy: the place goes to someone else.
    private static readonly TimeSpan SlowAfter = TimeSpan.FromDays(7);
    private const int SlowCalls = 7;
    private const string LastFillKey = "TraderStudyLastFillAt";
    private const string Api = "https://frontend-api-v3.pump.fun";
    private const string SolanaMain = "solana:5eykt4UsFv8P8NJdTREpY1vzqKqZKvdp";

    private static readonly Regex DevBio = new(@"\$[A-Za-z]{2,}|\bdev\b|founder|\bceo\b|creator|building|launch|my (coin|token)|ca:|pump\.fun/coin", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly IServiceProvider _services;
    private readonly IHttpClientFactory _http;
    private readonly AppConfigService _config;
    private readonly ILogger<TraderStudyService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private long _lastCall;

    // the last fill's and the last verdicts' summaries, kept in AppConfig so a restart does not lose them
    private const string LastFillResultKey = "TraderStudyLastFillResult", LastEvaluateResultKey = "TraderStudyLastEvaluateResult";
    private string? _lastFill, _lastEvaluate;
    public string? LastFill { get => _lastFill; private set { _lastFill = value; Persist(LastFillResultKey, value); } }
    public string? LastEvaluate { get => _lastEvaluate; private set { _lastEvaluate = value; Persist(LastEvaluateResultKey, value); } }
    private void Persist(string key, string? value)
    {
        if (value == null) return;
        _ = Task.Run(async () => { try { await _config.SetAsync(key, value.Length > 1500 ? value[..1500] : value, "Set by the trader study"); } catch { /* display only */ } });
    }
    public bool Filling { get; private set; }

    public TraderStudyService(IServiceProvider services, IHttpClientFactory http, AppConfigService config, ILogger<TraderStudyService> logger)
    {
        _services = services;
        _http = http;
        _config = config;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try { _lastFill = await _config.GetAsync(LastFillResultKey); _lastEvaluate = await _config.GetAsync(LastEvaluateResultKey); } catch { /* display only */ }
        try { await LoadRosterAsync(ct); }
        catch (Exception ex) { _logger.LogError(ex, "Trader study: could not load the roster"); }
        try { await Task.Delay(TimeSpan.FromMinutes(2), ct); } catch (OperationCanceledException) { return; }

        while (!ct.IsCancellationRequested)
        {
            var wait = TimeSpan.FromMinutes(30);
            try
            {
                if (await DueAsync(TimeSpan.FromHours(23))) LastFill = await FillAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Trader study fill failed");
                LastFill = "failed: " + ex.Message;
                wait = TimeSpan.FromHours(2);
            }
            try { await Task.Delay(wait, ct); } catch (OperationCanceledException) { return; }
        }
    }

    private async Task<bool> DueAsync(TimeSpan every) =>
        !DateTime.TryParse(await _config.GetAsync(LastFillKey), CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var last)
        || DateTime.UtcNow - last >= every;

    private async Task LoadRosterAsync(CancellationToken ct)
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var rows = await db.Traders.IgnoreQueryFilters().AsNoTracking().Where(t => t.Study == TraderStudyStates.Study)
            .Select(t => new { t.Platform, t.Handle }).ToListAsync(ct);
        TraderStudyRoster.Reset(rows.Select(r => (r.Platform, r.Handle)));
        _logger.LogInformation("Trader study: {Count} traders in study", rows.Count);
    }

    // ---------- fill ----------

    private sealed class Cand
    {
        public string UserId = "", Wallet = "", Username = "";
        public HashSet<string> Mints = new();
        public int Callouts30, Callouts7;
    }

    public async Task<string> FillAsync(CancellationToken ct)
    {
        if (!await _gate.WaitAsync(0, ct)) return "already running";
        Filling = true;
        var reqs = 0;
        try
        {
            using var scope = _services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var inStudy = await db.Traders.IgnoreQueryFilters().CountAsync(t => t.Study == TraderStudyStates.Study, ct);
            var room = Math.Min(DailyAdds, Cap - inStudy);
            if (room <= 0)
            {
                await _config.SetAsync(LastFillKey, DateTime.UtcNow.ToString("o"), "Set by the trader study after each daily fill");
                return LastFill = $"{DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC: full ({inStudy} in study)";
            }

            async Task<JsonDocument?> Get(string path, object? body = null) { reqs++; return await CallAsync(path, body, ct); }

            // 1. coins that ran: our own 3x alerts this week first, then pump.fun's boards and top tokens
            var mints = new List<string>();
            void AddMint(string? m)
            {
                if (string.IsNullOrEmpty(m) || m.StartsWith("0x") || m.Length < 32 || m.Length > 44 || m.StartsWith("So1111") || mints.Contains(m)) return;
                mints.Add(m);
            }
            var weekAgo = DateTime.UtcNow.AddDays(-8);
            foreach (var m in await db.CallOutcomes.AsNoTracking()
                         .Where(c => c.NetworkId == 1399811149 && c.CalledAt >= weekAgo && c.Pk24h >= 3)
                         .OrderByDescending(c => c.Pk24h).Select(c => c.TokenAddress).Take(80).ToListAsync(ct))
                AddMint(m);
            var ours = mints.Count;
            foreach (var period in new[] { "daily", "weekly", "monthly" })
            {
                using var doc = await Get($"/pnl-leaderboard?period={period}");
                if (doc?.RootElement.TryGetProperty("entries", out var entries) == true && entries.ValueKind == JsonValueKind.Array)
                    foreach (var e in entries.EnumerateArray())
                        if (e.TryGetProperty("topPositions", out var tp) && tp.ValueKind == JsonValueKind.Array)
                            foreach (var p in tp.EnumerateArray()) AddMint(Str(p, "mint"));
            }
            using (var doc = await Get("/coins/top-tokens/mints?withChains=true"))
                if (doc?.RootElement.TryGetProperty("mints", out var arr) == true && arr.ValueKind == JsonValueKind.Array)
                    foreach (var m in arr.EnumerateArray().Take(150)) AddMint(m.GetString());
            if (mints.Count > 300) mints = mints.Take(300).ToList();

            // 2. who pump.fun lists as the best traders on each
            var cands = new Dictionary<string, Cand>();
            foreach (var mint in mints)
            {
                using var doc = await Get($"/pnl-leaderboard/top-trader-trades/{mint}");
                if (doc?.RootElement.TryGetProperty("traders", out var trs) != true || trs.ValueKind != JsonValueKind.Array) continue;
                foreach (var t in trs.EnumerateArray())
                {
                    var uid = Str(t, "userId");
                    var name = Str(t, "username");
                    if (uid == null || name == null) continue;
                    if (!cands.TryGetValue(uid, out var c)) cands[uid] = c = new Cand { UserId = uid, Wallet = Str(t, "walletAddress") ?? "", Username = name };
                    c.Mints.Add(mint);
                }
            }

            // 3. not tracked, never studied (every Traders row counts, hidden or not)
            // every Traders row counts as known, except a trader the study dismissed more than Cooldown ago: they may be picked again
            var retryBefore = DateTime.UtcNow - Cooldown;
            var allPump = await db.Traders.IgnoreQueryFilters().AsNoTracking().Where(t => t.Platform == Platform.Pump)
                .Select(t => new { t.Id, t.Handle, t.PumpUserId, t.Wallet, t.Study, t.StudyEndedAt }).ToListAsync(ct);
            var retry = allPump.Where(t => t.Study == TraderStudyStates.Dismissed && t.StudyEndedAt < retryBefore).ToList();
            var retryIds = retry.GroupBy(t => t.Handle.ToLowerInvariant()).ToDictionary(g => g.Key, g => g.First().Id);
            var known = allPump.Where(t => !retry.Contains(t)).ToList();
            var knownH = known.Select(k => k.Handle.ToLowerInvariant()).ToHashSet();
            var knownU = known.Where(k => k.PumpUserId != null).Select(k => k.PumpUserId!).ToHashSet();
            var knownW = known.Where(k => k.Wallet != null).Select(k => k.Wallet!).ToHashSet();
            var fresh = cands.Values
                .Where(c => !knownH.Contains(c.Username.ToLowerInvariant()) && !knownU.Contains(c.UserId) && !knownW.Contains(c.Wallet))
                .OrderByDescending(c => c.Mints.Count).ThenBy(c => c.Username)
                .Take(Math.Max(60, room * 8)).ToList();

            // 4. profiles: a username, not banned, not a dev
            var profiles = new Dictionary<string, JsonElement>();
            foreach (var chunk in fresh.Select(c => c.Wallet).Where(w => w.Length > 0).Chunk(50))
            {
                using var doc = await Get("/users/batch", new { addresses = chunk });
                if (doc?.RootElement.ValueKind == JsonValueKind.Array)
                    foreach (var u in doc.RootElement.EnumerateArray())
                        if (Str(u, "address") is { } a) profiles[a] = u.Clone();
            }

            var picked = new List<(Cand C, string Why)>();
            int banned = 0, dev = 0, slow = 0, bot = 0;
            foreach (var c in fresh)
            {
                if (picked.Count >= room) break;
                if (!profiles.TryGetValue(c.Wallet, out var u)) continue;
                if (Bool(u, "is_banned") || !Bool(u, "is_pump_user") || Str(u, "username") is not { } uname) { banned++; continue; }
                c.Username = uname;
                if (DevBio.IsMatch(Str(u, "bio") ?? "")) { dev++; continue; }
                // 5. callouts at a human pace (the B metric needs callouts; under 40 a day is not a bot)
                using var cs = await Get($"/users/{c.Wallet}/callout-stats");
                if (cs == null) continue;
                c.Callouts30 = (int)(Num(cs.RootElement, "monthly", "calloutsCreated") ?? 0);
                c.Callouts7 = (int)(Num(cs.RootElement, "weekly", "calloutsCreated") ?? 0);
                if (c.Callouts30 < MinCallouts30 || c.Callouts7 < 1) { slow++; continue; }
                if (c.Callouts30 / 30.0 >= 40 || c.Callouts7 / 7.0 >= 40) { bot++; continue; }
                picked.Add((c, $"top trader on {c.Mints.Count} coins that ran; {c.Callouts30} callouts in 30 d, {c.Callouts7} this week"));
            }

            // 6. into the study: the row first (hidden), then our pump.fun account follows them
            var follow = scope.ServiceProvider.GetRequiredService<SidecarFollowClient>();
            var added = new List<string>();
            foreach (var (c, why) in picked)
            {
                var now = DateTime.UtcNow;
                if (retryIds.TryGetValue(c.Username.ToLowerInvariant(), out var oldId) && await db.Traders.IgnoreQueryFilters().FirstOrDefaultAsync(x => x.Id == oldId, ct) is { } old)
                {
                    var r0 = await follow.FollowAsync(Platform.Pump, old.Handle, ct);
                    if (!r0.Ok) continue;
                    var n0 = $"{old.StudyNote} | picked again {now:yyyy-MM-dd} (counts from zero): {why}";
                    old.StudyNote = n0.Length > 1000 ? n0[^1000..] : n0;
                    old.Study = TraderStudyStates.Study; old.StudyStartedAt = now; old.StudyEndedAt = null;
                    await db.SaveChangesAsync(ct);
                    TraderStudyRoster.Add(Platform.Pump, old.Handle);
                    added.Add(old.Handle + " (again)");
                    continue;
                }
                var t = new Trader
                {
                    Handle = c.Username, Platform = Platform.Pump, FirstSeenAt = now, LastSeenAt = now,
                    Wallet = c.Wallet, PumpUserId = c.UserId,
                    Study = TraderStudyStates.Study, StudyStartedAt = now, StudyNote = $"picked {now:yyyy-MM-dd}: {why}",
                };
                db.Traders.Add(t);
                try { await db.SaveChangesAsync(ct); }
                catch (DbUpdateException) { db.Entry(t).State = EntityState.Detached; continue; }   // created by an event meanwhile
                var r = await follow.FollowAsync(Platform.Pump, c.Username, ct);
                if (!r.Ok)
                {
                    db.Traders.Remove(t);
                    await db.SaveChangesAsync(ct);
                    _logger.LogWarning("Trader study: could not follow {Handle} ({Code}), not added", c.Username, r.Code);
                    continue;
                }
                TraderStudyRoster.Add(Platform.Pump, t.Handle);
                added.Add(t.Handle);
            }

            await _config.SetAsync(LastFillKey, DateTime.UtcNow.ToString("o"), "Set by the trader study after each daily fill");
            var result = $"{DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC: {mints.Count} coins ({ours} from our 3x alerts), {cands.Count} traders, {fresh.Count} new looked at; " +
                         $"left out: {banned} banned/no username, {dev} devs, {slow} too few callouts, {bot} bot pace; added {added.Count}: {string.Join(", ", added)}; {reqs} pump.fun requests";
            _logger.LogInformation("Trader study fill: {Result}", result);
            return LastFill = result;
        }
        finally
        {
            Filling = false;
            _gate.Release();
        }
    }

    // One pump.fun frontend API call, at most one a second; null on any failure (429 waits and retries).
    private async Task<JsonDocument?> CallAsync(string path, object? body, CancellationToken ct)
    {
        var http = _http.CreateClient(PumpProfileClient.HttpClientName);
        http.Timeout = TimeSpan.FromSeconds(25);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var wait = 1100 - (Environment.TickCount64 - _lastCall);
            if (wait > 0) await Task.Delay((int)wait, ct);
            _lastCall = Environment.TickCount64;
            try
            {
                using var req = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, Api + path);
                req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");
                req.Headers.TryAddWithoutValidation("Accept", "application/json");
                if (body != null) req.Content = JsonContent.Create(body);
                using var res = await http.SendAsync(req, ct);
                if (res.StatusCode == HttpStatusCode.OK) return JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
                if (res.StatusCode == HttpStatusCode.TooManyRequests) { await Task.Delay(10_000 * (attempt + 1), ct); continue; }
                return null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { await Task.Delay(2000, ct); }
        }
        return null;
    }

    // ---------- evaluate ----------

    public static StudyMetric Metric(IEnumerable<CallOutcome> rows)
    {
        var live = rows.Where(c => c.Status == CallOutcomeStatus.Ok && c.EntryMode == "1s" && c.Pk24h != null).ToList();
        if (live.Count == 0) return new StudyMetric(0, null, null, null, null, null);
        double Hit(double x) => live.Count(c => c.Pk24h >= x) / (double)live.Count;
        double? Median(IEnumerable<double> v) { var s = v.OrderBy(x => x).ToList(); return s.Count > 0 ? s[(s.Count - 1) / 2] : null; }
        return new StudyMetric(live.Count, Hit(2), Hit(3), Hit(5), Median(live.Select(c => c.Pk24h!.Value)),
            Median(live.Where(c => c.FollowGap != null).Select(c => c.FollowGap!.Value)),
            live.Select(c => c.CalledAt.Date).Distinct().Count());
    }

    // Calls that count or still can: on Solana (the only chain with live captures), waiting or replayed on one.
    private static int Usable(List<CallOutcome> rows, string kind) =>
        rows.Count(c => c.Kind == kind && c.NetworkId == 1399811149 && (c.Status == CallOutcomeStatus.Pending || c.EntryMode == "1s"));

    private static string Fmt(StudyMetric m) => m.N == 0 ? "0 live calls"
        : string.Create(CultureInfo.InvariantCulture, $"{m.N} live calls over {m.Days} d, within 24 h: 2x {m.Hit2x * 100:0}%, 3x {m.Hit3x * 100:0}%, 5x {m.Hit5x * 100:0}%, median peak {m.PeakMed:0.0}x, jump in 2 s {m.JumpMed * 100:0}%");

    // Pass or dismiss each study trader on what was replayed so far. Runs inside the categorizer's run, on its context.
    public async Task<string> EvaluateAsync(AppDbContext db, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var study = await db.Traders.IgnoreQueryFilters().Where(t => t.Study == TraderStudyStates.Study).ToListAsync(ct);
        if (study.Count == 0) return LastEvaluate = $"{now:yyyy-MM-dd HH:mm} UTC: nobody in study";
        var ids = study.Select(t => t.Id).ToList();
        var outcomes = (await db.CallOutcomes.AsNoTracking().Where(c => ids.Contains(c.TraderId)).ToListAsync(ct)).ToLookup(c => c.TraderId);

        var passed = new List<Trader>();
        var dismissed = new List<Trader>();
        foreach (var t in study)
        {
            var mine = outcomes[t.Id].Where(c => c.CalledAt >= (t.StudyStartedAt ?? t.FirstSeenAt).AddMinutes(-5)).ToList();
            var a = Metric(mine.Where(c => c.Kind == "buy"));
            var b = Metric(mine.Where(c => c.Kind == "callout"));
            var qualified = new[] { a, b }.Where(m => m.Qualified).ToList();
            var age = now - (t.StudyStartedAt ?? t.FirstSeenAt);
            string? verdict = null;
            if (qualified.Any(m => m.Good) && !qualified.Any(m => m.Bad))
                verdict = TraderStudyStates.Passed;
            else if (qualified.Count > 0 && qualified.All(m => m.Bad))
                verdict = TraderStudyStates.Dismissed;
            else if (age >= MaxStudy)
                verdict = TraderStudyStates.Dismissed;   // three weeks without enough live calls, in between, or a split verdict that never resolved
            else if (age >= Inactive && mine.Count == 0)
                verdict = TraderStudyStates.Dismissed;   // nothing at all from them in five days
            else if (age >= SlowAfter && qualified.Count == 0 && Math.Max(Usable(mine, "buy"), Usable(mine, "callout")) < SlowCalls)
                verdict = TraderStudyStates.Dismissed;   // too few calls to ever reach a verdict
            if (verdict == null) continue;

            var why = $"{verdict} {now:yyyy-MM-dd}: A (2 s after first buy) {Fmt(a)}; B (2 s after callout) {Fmt(b)}";
            var note = $"{t.StudyNote} | {why}";
            t.StudyNote = note.Length > 1000 ? note[^1000..] : note;
            t.Study = verdict;
            t.StudyEndedAt = now;
            (verdict == TraderStudyStates.Passed ? passed : dismissed).Add(t);
        }
        await db.SaveChangesAsync(ct);

        var follow = _services.GetRequiredService<SidecarFollowClient>();
        foreach (var t in dismissed)
        {
            TraderStudyRoster.Remove(t.Platform, t.Handle);
            try { await follow.UnfollowAsync(t.Platform, t.Handle, ct); } catch (Exception ex) { _logger.LogWarning(ex, "Trader study: unfollow {Handle} failed", t.Handle); }
        }
        foreach (var t in passed)
        {
            TraderStudyRoster.Remove(t.Platform, t.Handle);
            var id = t.Id;
            _ = Task.Run(async () =>
            {
                try
                {
                    using var scope = _services.CreateScope();
                    var svc = (TraderService)scope.ServiceProvider.GetRequiredService<ITraderService>();
                    if (await svc.GetTraderByIdAsync(id) is { } tr) await svc.BroadcastNewTraderMessageAsync(tr, new HashSet<int>());
                }
                catch (Exception ex) { _logger.LogError(ex, "Trader study: announcing trader {TraderId} failed", id); }
            });
        }

        var result = $"{now:yyyy-MM-dd HH:mm} UTC: {study.Count} in study; passed {passed.Count}{(passed.Count > 0 ? " (" + string.Join(", ", passed.Select(t => t.Handle)) + ")" : "")}, " +
                     $"dismissed {dismissed.Count}{(dismissed.Count > 0 ? " (" + string.Join(", ", dismissed.Select(t => t.Handle)) + ")" : "")}";
        _logger.LogInformation("Trader study evaluate: {Result}", result);
        return LastEvaluate = result;
    }

    // Everyone the study has touched, newest first, with both numbers as they stand.
    public async Task<List<StudyTraderView>> ViewAsync(CancellationToken ct)
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var traders = await db.Traders.IgnoreQueryFilters().AsNoTracking().Where(t => t.StudyStartedAt != null)
            .OrderByDescending(t => t.StudyStartedAt).ToListAsync(ct);
        var ids = traders.Select(t => t.Id).ToList();
        var outcomes = (await db.CallOutcomes.AsNoTracking().Where(c => ids.Contains(c.TraderId)).ToListAsync(ct)).ToLookup(c => c.TraderId);

        // live, before any replay: what pump.fun sent us from each since they joined, and the first buys captured second by second
        var since = traders.Count > 0 ? traders.Min(t => t.StudyStartedAt!.Value) : DateTime.UtcNow;
        var handles = traders.Select(t => t.Handle).ToList();
        var events = await db.PumpEvents.AsNoTracking()
            .Where(e => e.ActorHandle != null && handles.Contains(e.ActorHandle) && e.ReceivedAt >= since)
            .Select(e => new { e.ActorHandle, e.Kind, e.ExternalId, e.ReceivedAt }).ToListAsync(ct);
        var sinceMs = new DateTimeOffset(DateTime.SpecifyKind(since, DateTimeKind.Utc)).ToUnixTimeMilliseconds() - 60_000;
        var captured = (await db.EntryCaptures.AsNoTracking().Where(e => e.Key != null && e.Key.StartsWith("pb:") && e.CallMs >= sinceMs)
            .Select(e => e.Key!).ToListAsync(ct)).ToHashSet();
        var byHandle = events.ToLookup(e => e.ActorHandle!.ToLowerInvariant());

        return traders.Select(t =>
        {
            var mine = outcomes[t.Id].Where(c => c.CalledAt >= t.StudyStartedAt!.Value.AddMinutes(-5)).ToList();
            var ev = byHandle[t.Handle.ToLowerInvariant()].Where(e => e.ReceivedAt >= t.StudyStartedAt).ToList();
            return new StudyTraderView(t.Id, t.Handle, t.Study, t.StudyStartedAt, t.StudyEndedAt, t.StudyNote,
                Metric(mine.Where(c => c.Kind == "buy")), Metric(mine.Where(c => c.Kind == "callout")),
                mine.Count(c => c.Status == CallOutcomeStatus.Pending),
                ev.Count(e => e.Kind == "callout"), ev.Count(e => e.Kind == "trade"),
                ev.Count(e => e.Kind == "trade" && captured.Contains(EntryCaptureTrigger.StudyKey(e.ExternalId))),
                ev.Count > 0 ? ev.Max(e => e.ReceivedAt) : null);
        }).ToList();
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(v.GetString()) ? v.GetString() : null;

    private static bool Bool(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static double? Num(JsonElement e, string obj, string name) =>
        e.TryGetProperty(obj, out var o) && o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
}
