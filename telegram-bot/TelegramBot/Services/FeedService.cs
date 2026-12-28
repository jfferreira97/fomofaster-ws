using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using TelegramBot.Data;
using TelegramBot.Models;

namespace TelegramBot.Services;

// The web twin of the Telegram alert stream, served at /feed. TelegramService publishes every
// alert here the moment its recipient list is settled, before the Telegram fan-out starts, so the
// page never waits on the Telegram API or the send rate limiter.
//
// Parity with Telegram: a logged-in viewer (the /manage session cookie) only receives alerts they
// would have been sent (their follows, chain and type settings), and sees the full version only
// with full access; everyone else gets the redacted version, same as the bot's free tier. The
// anyone without full access (logged out, or logged in on the free plan) gets the stream in real time, hidden exactly the way the
// Telegram bot hides it for free users: coin name -> "coin", contract address removed, the amount of a buy hidden. The server builds
// a separate payload for them, so nothing hidden is ever sent to the browser. The trader name stays, as on Telegram.
public class FeedService
{
    private const int RingSize = 400;
    private const int Backlog = 80;
    private const int MaxAnonymousClients = 400;
    private const int MaxClientsPerUser = 4;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record Entry(long Id, long Ts, IReadOnlySet<long> Recipients, string Full, string Rated, string Free);

    // Trader score percentile (the pill on /manage), shown only to paying members. Refreshed in
    // the background so the publish path never waits on the DB.
    private sealed record Score(int Rank, bool Weak);
    private volatile Dictionary<string, Score> _scores = new();
    private DateTime _scoresAt = DateTime.MinValue;
    private int _scoresLoading;
    private const int ConfidentCalls = 20; // same threshold manage.html fades scores under
    // Contract -> coin picture, learned from every alert that carries one.
    private readonly ConcurrentDictionary<string, string> _tokenImages = new();

    // Pictures for the anonymous preview go through us: the real URLs give things away (FOMO coin image URLs contain the
    // contract address, pump profile image URLs contain the trader's user id), so the browser only ever sees an opaque id.
    private byte[] _imgSecret = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
    // id -> the picture's URL, a spare URL tried when the first fails, and when the id was last handed out (for trimming).
    private readonly ConcurrentDictionary<string, (string Url, string? Alt, long Seq)> _imgMap = new();
    private long _imgSeq;
    private readonly object _imgTrimLock = new();
    private const int ImgMapMax = 20_000;
    private readonly ConcurrentDictionary<string, (byte[] Data, string Type, DateTime At)> _imgCache = new();
    private readonly SemaphoreSlim _imgGate = new(6);
    private const int MaxImageBytes = 1_500_000;
    private static readonly HttpClient ImgHttp = new(new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(5) }) { Timeout = TimeSpan.FromSeconds(8) };
    private void RememberToken(string? ca, string? img)
    {
        if (string.IsNullOrEmpty(ca) || img is null) return;
        if (_tokenImages.Count > 3000) _tokenImages.Clear();
        _tokenImages[ca] = img;
    }

    // Lock alerts: the lock behind each one, for the row's details on the feed (amount, unlock dates, who locked it, links).
    // StreamflowLockService hands each lock over just before its alert goes out; SeedAsync reloads them after a restart.
    // Mint -> its last few locks, oldest first.
    private readonly ConcurrentDictionary<string, List<LockEvent>> _locks = new();
    public void RememberLock(LockEvent ev)
    {
        if (string.IsNullOrEmpty(ev.Mint)) return;
        if (_locks.Count > 2000) _locks.Clear();
        var list = _locks.GetOrAdd(ev.Mint, _ => new List<LockEvent>());
        lock (list) { list.Add(ev); if (list.Count > 5) list.RemoveAt(0); }
    }
    private LockEvent? LockFor(Notification n)
    {
        if (n.Type != NotificationType.CUSTOM_Lock || string.IsNullOrEmpty(n.ContractAddress) || !_locks.TryGetValue(n.ContractAddress, out var list)) return null;
        // A coin can get several locks within seconds (KET: four in 15 s on 2026-11-15), and an alert can go out after the next lock
        // was seen: each alert's own "2.27% of" picks its lock; the time only when no percentage matches.
        lock (list)
            return list.LastOrDefault(e => e.PercentSupply is decimal p && (n.Message ?? "").Contains(p.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + "% of"))
                ?? list.LastOrDefault(e => e.ReceivedAt <= n.SentAt.AddMinutes(1)) ?? list.LastOrDefault();
    }
    private static long? Ms(DateTime? t) => t is DateTime d ? new DateTimeOffset(DateTime.SpecifyKind(d, DateTimeKind.Utc)).ToUnixTimeMilliseconds() : null;
    // The free version keeps the shape of the lock (how much, how long) and leaves out what leads to the coin: the
    // transaction, the Streamflow contract, the wallet and the token amount.
    private static object LockDetail(LockEvent e, bool full) => new
    {
        tokens = full ? e.Amount : (decimal?)null, pct = e.PercentSupply,
        at = Ms(e.CreatedAt), start = Ms(e.StartAt), cliff = Ms(e.CliffAt), end = Ms(e.EndAt), born = Ms(e.PairCreatedAt),
        by = full ? e.Sender : null, tx = full ? e.Signature : null,
        sf = full && !string.IsNullOrEmpty(e.StreamAccount) ? e.StreamAccount : null,
    };

    // A perps row's own numbers. The free version keeps the side and the leverage and leaves out the market and every amount.
    private static object PerpDetail(PerpFacts p, bool full) => new
    {
        kind = p.Kind, side = p.Side, lev = p.Leverage, held = p.HeldSeconds,
        price = full ? p.Price : (double?)null, change = full ? p.ChangeUsd : (double?)null, pos = full ? p.PositionUsd : (double?)null, peak = full ? p.PeakUsd : (double?)null,
        pnl = full ? p.PnlUsd : null, pct = p.PnlPct, url = full ? p.Url : null, more = p.AtLeast ? true : (bool?)null,
    };

    private static string ScoreKey(Platform p, string handle) => $"{(int)p}:{handle.ToLowerInvariant()}";

    private sealed class Client
    {
        public long? ChatId;
        public readonly DateTime Since = DateTime.UtcNow;
        public readonly SemaphoreSlim Signal = new(0);
    }

    private readonly object _lock = new();
    private readonly List<Entry> _ring = new();
    private long _nextId;
    private readonly ConcurrentDictionary<Guid, Client> _clients = new();

    private readonly ActiveUserCache _activeUsers;
    private readonly IServiceProvider _services;
    private readonly ILogger<FeedService> _logger;
    private readonly TraderIntelService _intel;
    private readonly AppConfigService _appConfig;
    private readonly TelegramSettings _settings;

    public FeedService(ActiveUserCache activeUsers, IServiceProvider services, ILogger<FeedService> logger, TraderIntelService intel, AppConfigService appConfig, Microsoft.Extensions.Options.IOptions<TelegramSettings> settings)
    {
        _activeUsers = activeUsers;
        _services = services;
        _logger = logger;
        _intel = intel;
        _appConfig = appConfig;
        _settings = settings.Value;
    }

    // Same rule as TelegramService.HasFullAccess.
    public static bool HasFullAccess(User u) =>
        u.IsRN4L
        || (u.IsRegisteredNurse && u.RNExpiresAt > DateTime.UtcNow)
        || (u.TrialExpiresAt.HasValue && u.TrialExpiresAt.Value > DateTime.UtcNow);

    // Who has the Perps tab: everyone once perps are open, until then the owner and the users trying them.
    private async Task<bool> HasPerpsAsync(long? chatId)
    {
        var mode = (await _appConfig.GetAsync(PerpService.ModeKey))?.Trim().ToLowerInvariant();
        if (mode == "on") return true;
        if (mode != "owner" || chatId is not { } c || _activeUsers.GetActiveUsers().FirstOrDefault(u => u.ChatId == c) is not { } user) return false;
        return user.Id == _settings.OwnerUserId || TelegramService.HasFeature(user, PerpService.Feature);
    }

    public bool IsFull(long chatId) =>
        _activeUsers.GetActiveUsers().FirstOrDefault(u => u.ChatId == chatId) is { } u && HasFullAccess(u);

    // Same rule as ManageController.HasRatings: scores are for paying members only, not the trial.
    private bool IsRated(long chatId) =>
        _activeUsers.GetActiveUsers().FirstOrDefault(u => u.ChatId == chatId) is { } u && (u.IsRN4L || u.IsRegisteredNurse);

    private void RefreshScoresIfStale()
    {
        if (DateTime.UtcNow - _scoresAt < TimeSpan.FromMinutes(5)) return;
        if (Interlocked.Exchange(ref _scoresLoading, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try { await LoadScoresAsync(); }
            catch (Exception ex) { _logger.LogWarning(ex, "Feed score refresh failed"); }
            finally { _scoresAt = DateTime.UtcNow; Interlocked.Exchange(ref _scoresLoading, 0); }
        });
    }

    public async Task LoadScoresAsync()
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var rows = await db.TraderRatings.AsNoTracking()
            .Select(r => new { r.Trader.Handle, r.Trader.Platform, r.Simulated, r.StatsJson })
            .ToListAsync();
        var map = new Dictionary<string, Score>();
        foreach (var r in rows)
        {
            var rank = TraderCategorizerService.ParseStats(r.StatsJson).ScoreRank;
            if (rank is int rk) map[ScoreKey(r.Platform, r.Handle)] = new Score(rk, r.Simulated < ConfidentCalls);
        }
        _scores = map;
    }

    // X Major alerts live in their own table, read per user by api/manage/xmajor: the stream only says "there is a new one"
    private long _xmVersion;
    public void PingXMajor()
    {
        Interlocked.Increment(ref _xmVersion);
        foreach (var c in _clients.Values) c.Signal.Release();
    }

    public void Publish(Notification n, IEnumerable<long> recipientChatIds, double? usdAmount, string? tokenImage = null, string? traderImage = null, PerpFacts? perp = null)
    {
        try
        {
            RefreshScoresIfStale();
            RememberToken(n.ContractAddress, SafeImage(tokenImage));
            Entry entry;
            lock (_lock)
            {
                var id = ++_nextId;
                entry = Build(id, n, recipientChatIds.ToHashSet(), usdAmount, tokenImage, traderImage, perp);
                Add(entry);
            }
            foreach (var c in _clients.Values) c.Signal.Release();
        }
        catch (Exception ex)
        {
            // The feed must never be able to break the Telegram path.
            _logger.LogError(ex, "Feed publish failed");
        }
    }

    // Warm the ring after a restart so /feed has history immediately. Notifications only keep who
    // they were sent to in SentMessages, so recipients are rebuilt from there.
    public async Task SeedAsync()
    {
        try { _imgSecret = System.Security.Cryptography.HMACSHA256.HashData(await _appConfig.GetOrCreateWebSessionSecretAsync(), System.Text.Encoding.UTF8.GetBytes("feed-img")); }
        catch (Exception ex) { _logger.LogWarning(ex, "Feed image key load failed; using a per-process key"); }
        try { await LoadScoresAsync(); _scoresAt = DateTime.UtcNow; }
        catch (Exception ex) { _logger.LogWarning(ex, "Feed score load failed"); }

        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var notes = await db.Notifications.AsNoTracking()
            .OrderByDescending(n => n.Id).Take(RingSize).ToListAsync();
        if (notes.Count == 0) return;

        var ids = notes.Select(n => n.Id).ToList();
        var sent = await db.SentMessages.AsNoTracking()
            .Where(s => ids.Contains(s.NotificationId))
            .Select(s => new { s.NotificationId, s.ChatId })
            .ToListAsync();
        var byNote = sent.GroupBy(s => s.NotificationId).ToDictionary(g => g.Key, g => g.Select(s => s.ChatId).ToHashSet());

        // Pictures for history: FOMO from the stored WsEvent, Pump from the stored PumpEvent.
        var wsIds = notes.Where(n => n.FK_WsEvent_WsId != null).Select(n => n.FK_WsEvent_WsId!).Distinct().ToList();
        var wsRows = await db.WsEvents.AsNoTracking().Where(w => wsIds.Contains(w.WsId)).Select(w => new { w.WsId, w.RawJson }).ToListAsync();
        var wsImg = wsRows.GroupBy(w => w.WsId).ToDictionary(g => g.Key,
            g => (Tok: RawString(g.First().RawJson, "tokenImageUrl"), Face: RawString(g.First().RawJson, "profilePictureLink")));
        var since = notes.Min(n => n.SentAt).AddMinutes(-2);
        var pumpRows = await db.PumpEvents.AsNoTracking().Where(e => e.ReceivedAt >= since)
            .Select(e => new { e.ActorHandle, e.CoinMint, e.RawJson }).ToListAsync();
        var pumpImg = pumpRows.GroupBy(e => (e.ActorHandle ?? "").ToLowerInvariant() + "|" + e.CoinMint).ToDictionary(g => g.Key,
            g => (Tok: RawString(g.Last().RawJson, "coinImage"), Face: RawString(g.Last().RawJson, "author", "profileImage")));

        // The locks behind the lock alerts, for their details.
        var lockMints = notes.Where(n => n.Type == NotificationType.CUSTOM_Lock && n.ContractAddress != null).Select(n => n.ContractAddress!).Distinct().ToList();
        if (lockMints.Count > 0)
            foreach (var e in await db.LockEvents.AsNoTracking().Where(e => lockMints.Contains(e.Mint) && e.SkipReason == null).OrderBy(e => e.Id).ToListAsync())
                RememberLock(e);

        // The position changes behind the perps alerts, for their rows.
        var perpIds = notes.Where(n => n.PerpEventId != null).Select(n => n.PerpEventId!.Value).ToList();
        var perps = perpIds.Count == 0 ? new() : await db.PerpEvents.AsNoTracking().Where(e => perpIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id);
        var perpImages = _services.GetRequiredService<PerpService>();
        try { await perpImages.LoadImagesAsync(); } catch (Exception ex) { _logger.LogWarning(ex, "Perps pictures could not be read"); }

        lock (_lock)
        {
            foreach (var n in notes.OrderBy(n => n.Id))
            {
                if (n.PerpEventId is int pid && perps.TryGetValue(pid, out var pe))
                {
                    Add(Build(++_nextId, n, byNote.GetValueOrDefault(n.Id) ?? new HashSet<long>(), pe.Kind is "close" or "liquidated" ? pe.PeakUsd : pe.PositionUsd, perpImages.ImageOf(pe.Coin), null,
                        new PerpFacts(pe.Id, pe.Coin, pe.Kind, pe.Side, pe.Leverage, pe.Price, pe.ChangeUsd, pe.PositionUsd, pe.PeakUsd, pe.PnlUsd, pe.PnlPct,
                            pe.Kind is "close" or "liquidated" && pe.OpenedAt is DateTime op ? (long)Math.Max(0, (pe.At - op).TotalSeconds) : null, true)));
                    continue;
                }
                (string? Tok, string? Face) img = default;
                if (n.Platform == Platform.Pump)
                    pumpImg.TryGetValue((n.Trader ?? "").ToLowerInvariant() + "|" + n.ContractAddress, out img);
                else if (n.FK_WsEvent_WsId != null)
                    wsImg.TryGetValue(n.FK_WsEvent_WsId, out img);
                RememberToken(n.ContractAddress, SafeImage(img.Tok));
                Add(Build(++_nextId, n, byNote.GetValueOrDefault(n.Id) ?? new HashSet<long>(), SizeFromMessage(n), img.Tok, img.Face));
            }
        }
        _logger.LogInformation("Feed seeded with {Count} alert(s)", notes.Count);
    }

    // Who is on the feed right now (logged-in people only), and since when.
    public List<(long ChatId, DateTime Since)> LiveUsers() =>
        _clients.Values.Where(c => c.ChatId is not null).Select(c => (c.ChatId!.Value, c.Since)).ToList();

    // Streams to the response until the client leaves. chatId null = anonymous demo.
    public async Task StreamAsync(HttpResponse res, long? chatId, long lastEventId, CancellationToken ct)
    {
        if (chatId is null ? _clients.Values.Count(c => c.ChatId is null) >= MaxAnonymousClients
                           : _clients.Values.Count(c => c.ChatId == chatId) >= MaxClientsPerUser)
        {
            res.StatusCode = 429;
            return;
        }

        res.Headers.ContentType = "text/event-stream";
        res.Headers.CacheControl = "no-store";
        res.Headers["X-Accel-Buffering"] = "no";
        res.Headers.ContentEncoding = "identity"; // keeps Caddy's encode from buffering the stream

        var key = Guid.NewGuid();
        var client = new Client { ChatId = chatId };
        _clients[key] = client;
        try
        {
            var full = chatId is { } c && IsFull(c);
            var tier = chatId is null ? "demo" : full ? "full" : "free";
            await Write(res, null, "hello", JsonSerializer.Serialize(new { tier, delaySec = 0, perps = await HasPerpsAsync(chatId) }, Json), ct);

            var cursor = lastEventId;
            var first = true;
            var xmSeen = Interlocked.Read(ref _xmVersion);
            while (!ct.IsCancellationRequested)
            {
                List<Entry> batch;
                lock (_lock)
                {
                    IEnumerable<Entry> q = _ring.Where(e => e.Id > cursor);
                    if (chatId is { } me) q = q.Where(e => e.Recipients.Contains(me));
                    batch = q.ToList();
                    if (first && lastEventId == 0 && batch.Count > Backlog) batch = batch.Skip(batch.Count - Backlog).ToList();
                    // Advance past everything seen, including entries that were not meant for this client.
                    cursor = Math.Max(cursor, _ring.Count > 0 ? _ring[^1].Id : cursor);
                }

                var nowFull = chatId is { } cid && IsFull(cid);
                var nowRated = chatId is { } rid && IsRated(rid);
                foreach (var e in batch)
                    await Write(res, e.Id, first && lastEventId == 0 ? "backlog" : "alert",
                        nowRated ? e.Rated : nowFull ? e.Full : e.Free, ct);   // anyone without full access gets the same as the Telegram free tier
                first = false;
                var xv = Interlocked.Read(ref _xmVersion);
                if (xv != xmSeen) { xmSeen = xv; await Write(res, null, "xm", "{}", ct); }

                // Every client is woken by Publish; the timeout only drives the keepalive.
                await client.Signal.WaitAsync(TimeSpan.FromSeconds(15), ct);
                if (client.Signal.CurrentCount == 0)
                    await res.WriteAsync(": hb\n\n", ct); // keepalive through proxies
                while (client.Signal.CurrentCount > 0) await client.Signal.WaitAsync(0, ct);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            _clients.TryRemove(key, out _);
        }
    }

    private static async Task Write(HttpResponse res, long? id, string ev, string data, CancellationToken ct)
    {
        var s = (id is null ? "" : $"id: {id}\n") + $"event: {ev}\ndata: {data}\n\n";
        await res.WriteAsync(s, ct);
        await res.Body.FlushAsync(ct);
    }

    private void Add(Entry e)
    {
        _ring.Add(e);
        if (_ring.Count > RingSize) _ring.RemoveRange(0, _ring.Count - RingSize);
    }

    // History does not keep the dollar amount, but the message text has it.
    private static readonly Regex TradeSize = new(@"(?:bought|sold|withdrew|traded) \$([\d,]+(?:\.\d+)?)", RegexOptions.Compiled);
    private static readonly Regex PositionSize = new(@"position by [^\n]*?: \$([\d,]+(?:\.\d+)?)", RegexOptions.Compiled);
    private static double? SizeFromMessage(Notification n)
    {
        var rx = n.Type is NotificationType.Buy or NotificationType.Sell ? TradeSize
               : n.Type is NotificationType.Callout or NotificationType.Thesis ? PositionSize : null;
        var m = rx?.Match(n.Message ?? "");
        return m is { Success: true } && double.TryParse(m.Groups[1].Value.Replace(",", ""), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    private static string? RawString(string? raw, params string[] path)
    {
        if (string.IsNullOrEmpty(raw)) return null;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var el = doc.RootElement;
            foreach (var key in path)
                if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(key, out el)) return null;
            return el.ValueKind == JsonValueKind.String ? el.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    // Opaque, stable id for an upstream picture; the id -> URL map lives only here. `alt` is tried when `url` fails.
    private string? ProxyUrl(string? url, string? alt = null)
    {
        if (url is null) return null;
        var hash = System.Security.Cryptography.HMACSHA256.HashData(_imgSecret, System.Text.Encoding.UTF8.GetBytes(url));
        var id = Convert.ToBase64String(hash, 0, 12).Replace('+', '-').Replace('/', '_');
        _imgMap[id] = (url, alt == url ? null : alt, Interlocked.Increment(ref _imgSeq));
        if (_imgMap.Count > ImgMapMax) TrimImgMap();
        return "/api/feed/img/" + id;
    }

    // Forgets the ids handed out longest ago, a fifth at a time. It used to clear the whole map at 6000, which broke the picture of
    // every row already on people's screens (their ids were gone: a 404 and the "?" tile) until that coin alerted again.
    private void TrimImgMap()
    {
        lock (_imgTrimLock)
        {
            if (_imgMap.Count <= ImgMapMax) return;
            foreach (var k in _imgMap.OrderBy(x => x.Value.Seq).Take(_imgMap.Count - ImgMapMax + ImgMapMax / 5).Select(x => x.Key).ToList())
                _imgMap.TryRemove(k, out _);
        }
    }

    private static bool ImageHostOk(Uri u) =>
        u.Scheme == Uri.UriSchemeHttps
        && HostAllowed(u.Host);

    private static bool HostAllowed(string host) =>
        ImageHosts.Contains(host, StringComparer.OrdinalIgnoreCase)
        || host.EndsWith(".ipfs.dweb.link", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".myfilebase.com", StringComparison.OrdinalIgnoreCase);

    // Serves a picture for an opaque id. The upstream URL comes only from our own map (never from the request) and must
    // be on the allow-list, redirects are followed by hand and re-checked, and only small real images are returned.
    public async Task<(byte[] Data, string Type)?> GetImageAsync(string id)
    {
        if (!_imgMap.TryGetValue(id, out var entry)) return null;
        if (_imgCache.TryGetValue(id, out var hit) && DateTime.UtcNow - hit.At < (hit.Data.Length == 0 ? TimeSpan.FromMinutes(2) : TimeSpan.FromHours(6)))
            return hit.Data.Length == 0 ? null : (hit.Data, hit.Type);

        if (!await _imgGate.WaitAsync(TimeSpan.FromSeconds(3))) return null;
        try
        {
            (byte[] Data, string Type)? got = null;
            try { got = await FetchImageAsync(entry.Url); }
            catch (Exception ex) { _logger.LogDebug(ex, "Feed picture fetch failed"); }
            if (got is null && entry.Alt is { } alt)   // the spare (pump.fun's own picture, or the alert's own link)
            {
                try { got = await FetchImageAsync(alt); }
                catch (Exception ex) { _logger.LogDebug(ex, "Feed picture spare fetch failed"); }
            }
            if (_imgCache.Count > 150) foreach (var k in _imgCache.OrderBy(x => x.Value.At).Take(50).Select(x => x.Key).ToList()) _imgCache.TryRemove(k, out _);
            _imgCache[id] = got is { } g ? (g.Data, g.Type, DateTime.UtcNow) : (Array.Empty<byte>(), "", DateTime.UtcNow);
            return got;
        }
        finally { _imgGate.Release(); }
    }

    private static async Task<(byte[] Data, string Type)?> FetchImageAsync(string url)
    {
        var u = new Uri(url);
        for (var hop = 0; hop < 4; hop++)
        {
            if (!ImageHostOk(u)) return null;
            using var req = new HttpRequestMessage(HttpMethod.Get, u);
            req.Headers.UserAgent.ParseAdd("Mozilla/5.0");
            using var resp = await ImgHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
            if ((int)resp.StatusCode is >= 300 and < 400 && resp.Headers.Location is { } loc) { u = loc.IsAbsoluteUri ? loc : new Uri(u, loc); continue; }
            if (!resp.IsSuccessStatusCode) return null;
            var type = resp.Content.Headers.ContentType?.MediaType ?? "";
            if (type is not ("image/png" or "image/jpeg" or "image/webp" or "image/gif")) return null;   // never svg or html
            if (resp.Content.Headers.ContentLength is > MaxImageBytes) return null;
            await using var s = await resp.Content.ReadAsStreamAsync();
            var buf = new MemoryStream(); var chunk = new byte[16384]; int n;
            while ((n = await s.ReadAsync(chunk)) > 0) { buf.Write(chunk, 0, n); if (buf.Length > MaxImageBytes) return null; }
            return (buf.ToArray(), type);
        }
        return null;
    }

    // Images are hot-linked by the browser, so only https from the hosts the two feeds actually use.
    private static readonly string[] ImageHosts =
    {
        "prod-fomo-profile-pics.s3.amazonaws.com", "socialimages.pump.fun", "pump.mypinata.cloud",
        "ipfs.io", "token-media.defined.fi", "pbs.twimg.com",
        // what pump.fun's coinImage and FOMO's tokenImageUrl really carried over three days of alerts (2026-10-27): without these, every coin
        // whose launchpad keeps its pictures on Axiom's CDN, j7tracker, uxento... lost its picture. DexScreener's own is the last resort.
        "dd.dexscreener.com", "cdn.dexscreener.com", "images.pump.fun",
        "axiomtrading-v2.axiom-cdn.io", "axiom-bnb.axiom-cdn.io", "axiomtrading.sfo3.cdn.digitaloceanspaces.com",
        "metadata.j7tracker.io", "edge.uxento.io", "meta.notrandom.fun", "m.rapidlaunch.io", "image.solanatracker.io",
        "cf-ipfs.com", "fast-ipfs.com", "gateway.pinata.cloud", "gateway.irys.xyz", "ipfs.launchblitz.ai", "metadata.pumper.ink",
        "media.thegrid.id", "assets.coingecko.com", "static.coinpaprika.com", "assets.phantom.app", "metadata.mobula.io"
    };

    private static string? SafeImage(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || url.Length > 500) return null;
        url = url.Trim();
        if (BareCid.Match(url) is { Success: true } cid) url = IpfsGateway + cid.Groups[1].Value;   // some launchpads send the bare CID
        else if (DeadIpfsPath.Match(url) is { Success: true } p) url = IpfsGateway + p.Groups[1].Value;
        else if (DeadIpfsSubdomain.Match(url) is { Success: true } s) url = IpfsGateway + s.Groups[1].Value + s.Groups[2].Value;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps) return null;
        return HostAllowed(u.Host) ? u.AbsoluteUri : null;
    }

    private static readonly Regex BareCid = new(@"^(?:ipfs://(?:ipfs/)?)?(Qm[1-9A-HJ-NP-Za-km-z]{44}|baf[a-z0-9]{50,})$", RegexOptions.Compiled);
    // The public IPFS gateways the alerts link to now refuse us (ipfs.io, dweb.link, w3s.link, nftstorage.link: 403), are gone
    // (cf-ipfs.com, cloudflare-ipfs.com: no DNS; fast-ipfs.com: 404) or take 4-6 s (gateway.pinata.cloud), checked 2026-11-14.
    // The same file comes through pump.fun's own Pinata gateway, which answered for every CID tried, pump.fun or not.
    private const string IpfsGateway = "https://pump.mypinata.cloud/ipfs/";
    private static readonly Regex DeadIpfsPath = new(@"^https://(?:ipfs\.io|dweb\.link|w3s\.link|nftstorage\.link|cf-ipfs\.com|cloudflare-ipfs\.com|fast-ipfs\.com|gateway\.pinata\.cloud)/ipfs/(.+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DeadIpfsSubdomain = new(@"^https://([a-z0-9]{40,})\.ipfs\.(?:dweb\.link|w3s\.link|nftstorage\.link|cf-ipfs\.com)(/[^?#]*)?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // The picture DexScreener itself shows for a token: the last resort when the alert carried none (or one we do not trust).
    // pump.fun's own image host knows every coin it lists on any chain (an unknown mint gets its generic placeholder), so for the pump
    // feed it is the better last resort; DexScreener's static pictures are the one for FOMO's coins, which are not all on pump.fun.
    // FOMO's own picture host (Mobula): FOMO's events point at solana_solana_<mint>.webp / evm_<chainId>_<address>.webp there, so it has
    // the coins FOMO trades. It is the fallback when a FOMO alert went out without its picture (its event not stored yet when the alert
    // was built): 33 of the owner's 80 rows on 2026-11-15 fell through to DexScreener, which has pictures only for coins with a paid
    // profile; Mobula had all 33.
    private static string? MobulaImage(Chain? chain, string? ca)
    {
        if (chain is not { } c || string.IsNullOrEmpty(ca) || !Regex.IsMatch(ca, @"^[A-Za-z0-9]{20,64}$")) return null;
        if (c == Chain.SOL) return $"https://metadata.mobula.io/assets/logos/solana_solana_{ca}.webp";
        return ca.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? $"https://metadata.mobula.io/assets/logos/evm_{ChainInfo.NetworkIdOf(c)}_{ca.ToLowerInvariant()}.webp" : null;
    }

    private static string? FallbackImage(Chain? chain, string? ca, bool pump)
    {
        if (chain is not { } c || string.IsNullOrEmpty(ca) || !Regex.IsMatch(ca, @"^[A-Za-z0-9]{20,64}$")) return null;
        return pump ? $"https://images.pump.fun/coin-image/{ca}"
                    : ChainInfo.DexScreenerSlug(c) is { } slug ? $"https://dd.dexscreener.com/ds-data/tokens/{slug}/{ca}.png" : null;
    }

    private Entry Build(long id, Notification n, IReadOnlySet<long> recipients, double? usd, string? tokenImage = null, string? traderImage = null, PerpFacts? perp = null)
    {
        var ts = new DateTimeOffset(DateTime.SpecifyKind(n.SentAt, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
        var chain = n.Chain;
        var ca = n.ContractAddress;
        var mc = n.MarketCapAtNotification is { } m ? (double?)(double)m : null;
        var isFomo = n.Platform != Platform.Pump;

        string? profile = null;
        if (!string.IsNullOrEmpty(n.Trader) && Regex.IsMatch(n.Trader, @"^[A-Za-z0-9_.\-]+$"))
            profile = isFomo
                ? $"https://fomo.family/profile/{Uri.EscapeDataString(n.Trader)}"
                : $"https://pump.fun/profile/{Uri.EscapeDataString(n.Trader)}";

        object? links = null;
        if (!string.IsNullOrEmpty(ca) && chain.HasValue)
            links = new
            {
                axiom = ChainInfo.AxiomUrl(chain.Value, ca),
                padre = ChainInfo.PadreUrl(chain.Value, ca),
                dex = ChainInfo.DexScreenerUrl(chain.Value, ca),
                pump = ChainInfo.PumpUrl(chain.Value, ca),   // only when there is no DexScreener page
                gmgn = chain.Value == Chain.SOL ? $"https://gmgn.ai/sol/token/{ca}" : null,
                photon = chain.Value == Chain.SOL ? $"https://photon-sol.tinyastro.io/en/lp/{ca}" : null,
            };

        // Pictures. The coin image goes only into the full/rated versions: on the free and demo
        // feeds the coin is hidden, and its image would give it away. The trader's picture is
        // not secret (the name is shown there too), with the intel file as the fallback for
        // FOMO traders whose live events carry none.
        // pump.fun alerts take pump.fun's own picture first: it is always there (its links to IPFS often are not) and it is
        // a small resized copy (~17 KB against 90-150 KB originals). The alert's own picture is the spare, and the other way round.
        var ownImg = SafeImage(tokenImage)
            ?? (!string.IsNullOrEmpty(ca) && _tokenImages.TryGetValue(ca, out var known) ? known : null);
        // A lock alert's only picture is DexScreener's, which a coin without a DexScreener profile doesn't have (a 404: half of the
        // locks on 2026-11-15), and which is not kept across a restart. pump.fun's picture host had all of them, pump.fun coins or not.
        var platformImg = FallbackImage(chain, ca, pump: !isFomo || n.Type == NotificationType.CUSTOM_Lock);
        var mobulaImg = isFomo && n.Type != NotificationType.CUSTOM_Lock ? MobulaImage(chain, ca) : null;
        var coinImg = !isFomo && platformImg != null ? platformImg : ownImg ?? mobulaImg ?? platformImg;
        var coinAlt = coinImg == platformImg ? ownImg ?? mobulaImg : platformImg;
        var img2 = coinAlt != coinImg ? coinAlt : null;   // the browser tries it when the first picture fails
        var faceImg = SafeImage(traderImage)
            ?? (string.IsNullOrEmpty(n.Trader) ? null : SafeImage(_intel.Get(n.Platform, n.Trader)?.Avatar));

        var type = n.Type.ToString();
        // Lock alerts come from neither platform: the feed shows them under their own "lock" source, which can be filtered out.
        var plat = n.Type == NotificationType.CUSTOM_Lock ? "lock" : isFomo ? "fomo" : "pump";
        var lockEv = LockFor(n);
        var lk = lockEv == null ? null : LockDetail(lockEv, full: true);
        var pp = perp == null ? null : PerpDetail(perp, full: true);
        var fullObj = new
        {
            id, ts, type, platform = plat, chain = chain?.ToString(),
            trader = n.Trader, profile, ticker = n.Ticker, ca, mc, usd,
            msg = n.Message, links, locked = false, img = coinImg, img2, av = faceImg, lk, pp
        };

        // Same card as Full plus the score pill, for paying members only.
        var score = !string.IsNullOrEmpty(n.Trader) && _scores.TryGetValue(ScoreKey(n.Platform, n.Trader), out var sc) ? sc : null;
        var ratedObj = new
        {
            id, ts, type, platform = plat, chain = chain?.ToString(),
            trader = n.Trader, profile, ticker = n.Ticker, ca, mc, usd,
            msg = n.Message, links, locked = false, img = coinImg, img2, av = faceImg, lk, pp,
            rank = score?.Rank, weak = score?.Weak
        };

        // Free tier, same rules as the Telegram bot's free message (TelegramService.BuildObfuscatedText): the ticker becomes "coin",
        // the contract is left out, "bought $X" becomes "bought ****"; the "@" in front of the trader's name goes. Sizes of sells,
        // callouts and trending lines stay, as on Telegram. Pictures stay, through opaque links to this server (the real URLs
        // contain the contract address and the trader's user id).
        var freeMsg = n.Message ?? "";
        if (!string.IsNullOrEmpty(n.Trader))
            freeMsg = Regex.Replace(freeMsg, Regex.Escape($"@{n.Trader}"), n.Trader, RegexOptions.IgnoreCase);
        if (perp != null) freeMsg = TelegramService.HideAmounts(freeMsg);
        if (!string.IsNullOrEmpty(n.Ticker))
            freeMsg = Regex.Replace(freeMsg, @"(?<![A-Za-z0-9])" + Regex.Escape(n.Ticker) + @"(?![A-Za-z0-9])", "coin", RegexOptions.IgnoreCase);
        freeMsg = Regex.Replace(freeMsg, @"(?<=bought )\$[\d,]+\.?\d*", "****");
        freeMsg = Regex.Replace(freeMsg, @"(?<=sold )\$[\d,]+\.?\d*", "****");   // the feed hides the size of sells too (the Telegram free tier still shows it)

        var freeObj = new
        {
            id, ts, type, platform = plat, chain = chain?.ToString(),
            trader = n.Trader, profile, ticker = (string?)null, ca = (string?)null,
            mc, usd = perp != null || n.Type is NotificationType.Buy or NotificationType.Sell ? (double?)null : usd, msg = freeMsg, links = (object?)null, locked = true,
            img = ProxyUrl(coinImg, coinAlt), av = ProxyUrl(faceImg),
            lk = lockEv == null ? null : LockDetail(lockEv, full: false),
            pp = perp == null ? null : PerpDetail(perp, full: false)
        };

        return new Entry(id, ts, recipients, JsonSerializer.Serialize(fullObj, Json), JsonSerializer.Serialize(ratedObj, Json), JsonSerializer.Serialize(freeObj, Json));
    }
}
