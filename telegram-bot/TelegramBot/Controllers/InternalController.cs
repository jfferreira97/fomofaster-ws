using System.Net;
using Telegram.Bot;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TelegramBot.Data;
using TelegramBot.Models;
using TelegramBot.Services;

namespace TelegramBot.Controllers;

// Read-only endpoints for internal tools on this machine (x-scout's win watcher reads the lock and trending alerts we sent).
// Only answered for requests made straight to the backend from this machine: anything that came through Caddy or the
// Cloudflare tunnel carries forwarding headers and gets a 404, as if the route did not exist.
[ApiController]
[Route("api/internal")]
public class InternalController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly ITelegramService _telegram;
    private readonly FeedService _feed;

    public InternalController(AppDbContext db, ITelegramService telegram, FeedService feed) { _db = db; _telegram = telegram; _feed = feed; }

    private bool Local()
    {
        var remote = HttpContext.Connection.RemoteIpAddress;
        if (remote is null || !IPAddress.IsLoopback(remote)) return false;
        foreach (var h in new[] { "X-Forwarded-For", "X-Forwarded-Host", "X-Real-IP", "CF-Connecting-IP", "Forwarded" })
            if (Request.Headers.ContainsKey(h)) return false;
        return true;
    }

    // POST api/internal/setup/broadcast?chatId=<one chat>|all=true[&dry=true]
    // The one-off setup menu ("pick whose alerts you get") to users whose setup is pending and whose alerts keep coming meanwhile
    // (SetupState 1, active). chatId sends it to that one chat whatever its state (a preview); all=true sends it to every such user.
    [HttpPost("setup/broadcast")]
    public async Task<IActionResult> SetupBroadcast([FromQuery] long? chatId, [FromQuery] bool all, [FromQuery] bool dry,
        [FromServices] SetupService setup, [FromServices] WebSessionService sessions, [FromServices] Telegram.Bot.ITelegramBotClient bot,
        [FromServices] IUserService users)
    {
        if (!Local()) return NotFound();
        if (chatId == null && !all) return BadRequest(new { error = "chatId or all=true" });
        var targets = chatId != null
            ? await _db.Users.AsNoTracking().Where(u => u.ChatId == chatId).ToListAsync()
            : await _db.Users.AsNoTracking().Where(u => u.IsActive && u.SetupState == SetupStates.Pending).ToListAsync();
        if (dry) return Ok(new { count = targets.Count });
        int sent = 0, failed = 0;
        foreach (var u in targets)
        {
            try
            {
                var token = await sessions.CreateLoginLinkTokenAsync(u.ChatId);
                var link = $"https://groupchat-bot.tech/manage?t={Uri.EscapeDataString(token).Replace("_", "%5F")}";
                await bot.SendTextMessageAsync(u.ChatId, setup.MenuText('e', u, link),
                    parseMode: Telegram.Bot.Types.Enums.ParseMode.Markdown, disableWebPagePreview: true,
                    replyMarkup: setup.MenuKeyboard('e', new HashSet<string>(SetupService.Defaults)));
                sent++;
            }
            catch (Telegram.Bot.Exceptions.ApiRequestException ex) when (ex.Message.Contains("bot was blocked by the user") || ex.Message.Contains("user is deactivated") || ex.Message.Contains("chat not found"))
            {
                failed++; await users.DeactivateUserAsync(u.ChatId);
            }
            catch (Exception) { failed++; }
            await Task.Delay(120);
        }
        return Ok(new { sent, failed });
    }

    // GET api/internal/alerts?sinceMinutes=360&types=CUSTOM_Lock,CUSTOM_Trending
    // The alerts as they went out (text, contract, market cap at the time), oldest first, at most 2000.
    [HttpGet("alerts")]
    public async Task<IActionResult> Alerts([FromQuery] int sinceMinutes = 360, [FromQuery] string types = "CUSTOM_Lock,CUSTOM_Trending")
    {
        if (!Local()) return NotFound();
        var since = DateTime.UtcNow.AddMinutes(-Math.Clamp(sinceMinutes, 1, 7 * 24 * 60));
        var wanted = types.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(t => Enum.TryParse<NotificationType>(t, out var v) ? v : (NotificationType?)null)
            .Where(v => v is not null).Select(v => v!.Value).ToList();
        if (wanted.Count == 0) return BadRequest(new { error = "no known types" });

        var rows = await _db.Notifications.AsNoTracking()
            .Where(n => n.SentAt >= since && wanted.Contains(n.Type))
            .OrderBy(n => n.Id).Take(2000)
            .Select(n => new { n.Id, type = n.Type.ToString(), n.Message, n.Ticker, n.ContractAddress, chain = n.Chain.ToString(), n.SentAt, n.MarketCapAtNotification })
            .ToListAsync();
        return Ok(new { serverTime = DateTime.UtcNow, alerts = rows });
    }

    public record EntryPointIn(long T, double P, double? Mc);
    public record EntryCaptureIn(string Mint, long CallMs, string? Key, long FirstTradeMs, EntryPointIn[] Trades);

    // POST api/internal/entry-capture: the price path after one call, from pump-ws-sidecar's live trade capture (see EntryCapture).
    [HttpPost("entry-capture")]
    public async Task<IActionResult> EntryCapture([FromBody] EntryCaptureIn c)
    {
        if (!Local()) return NotFound();
        if (string.IsNullOrWhiteSpace(c.Mint) || c.Mint.Length > 64 || c.Trades is not { Length: > 0 and <= 1000 } || c.CallMs <= 0) return BadRequest();
        var key = c.Key is { Length: > 64 } ? c.Key[..64] : c.Key;
        if (key != null && await _db.EntryCaptures.AnyAsync(x => x.Mint == c.Mint && x.CallMs == c.CallMs && x.Key == key)) return Ok(new { ok = true, dup = true });
        var pts = c.Trades.Where(t => t.P > 0).OrderBy(t => t.T).Select(t => new object?[] { t.T, t.P, t.Mc }).ToList();
        if (pts.Count == 0) return BadRequest();
        _db.EntryCaptures.Add(new EntryCapture
        {
            Mint = c.Mint, NetworkId = 1399811149, CallMs = c.CallMs, Key = key, CapturedAt = DateTime.UtcNow,
            PathJson = System.Text.Json.JsonSerializer.Serialize(new { first = c.FirstTradeMs, pts }),
        });
        await _db.SaveChangesAsync();
        return Ok(new { ok = true });
    }

    // ---------- X Major Interaction (xmajor-sidecar on this machine) ----------

    public record XMajorIn(string Key, DateTime At, string Who, int? WhoFollowers, string? Why, string How, string? Type, string? Act, string? Verb,
        string? Target, string Chain, string Address, string? Symbol, string? Name, double Mc, double Liq, string? Link, string? Text,
        string? TweetId, string? SubHandle, string? SubId, string[]? Confluence, System.Text.Json.JsonElement? Card, string[]? Checks = null);

    // POST api/internal/xmajor/alert: one alert as it went out, with a copy of its post. Sent again with the same key = ignored.
    [HttpPost("xmajor/alert")]
    public async Task<IActionResult> XMajorAlert([FromBody] XMajorIn a)
    {
        if (!Local()) return NotFound();
        if (string.IsNullOrWhiteSpace(a.Key) || a.Key.Length > 32 || string.IsNullOrWhiteSpace(a.Who) || string.IsNullOrWhiteSpace(a.Address)) return BadRequest();
        if (await _db.XMajorAlerts.AnyAsync(x => x.Key == a.Key)) return Ok(new { ok = true, dup = true });
        string? Cut(string? v, int n) => v is null ? null : v.Length <= n ? v : v[..n];
        var stored = new XMajorAlert
        {
            Key = a.Key, At = DateTime.SpecifyKind(a.At.ToUniversalTime(), DateTimeKind.Utc), Who = Cut(a.Who.ToLowerInvariant().TrimStart('@'), 20)!, WhoFollowers = a.WhoFollowers,
            Why = Cut(a.Why, 120), How = Cut(a.How, 30)!, Type = Cut(a.Type, 12), Act = Cut(a.Act, 30), Verb = Cut(a.Verb, 60), Target = Cut(a.Target, 120),
            Chain = Cut(a.Chain, 20)!, Address = Cut(a.Address, 64)!, Symbol = Cut(a.Symbol, 40), Name = Cut(a.Name, 80), Mc = a.Mc, Liq = a.Liq,
            Link = Cut(a.Link, 400), Checks = a.Checks is { Length: > 0 } ? Cut(string.Join("\n", a.Checks.Where(l => !string.IsNullOrWhiteSpace(l))), 2000) : null, Text = Cut(a.Text, 1000), TweetId = Cut(a.TweetId, 30), SubHandle = Cut(a.SubHandle, 20), SubId = Cut(a.SubId, 30),
            Confluence = a.Confluence is { Length: > 0 } ? Cut(string.Join(",", a.Confluence), 200) : null,
            CardJson = a.Card is { ValueKind: System.Text.Json.JsonValueKind.Object } c ? Cut(c.GetRawText(), 20000) : null,
        };
        _db.XMajorAlerts.Add(stored);
        await _db.SaveChangesAsync();
        ExportHub.Publish("xmajor", ExportHub.XMajor(stored));
        _ = Task.Run(() => _telegram.SendXMajorAlertAsync(stored));   // to the users on Telegram, in the background: the sidecar gets its answer now
        _feed.PingXMajor();   // open feeds reload the X Major tab now, not at their next 2-minute refresh
        return Ok(new { ok = true });
    }

    public record XMajorCardIn(string Key, System.Text.Json.JsonElement Card);

    // POST api/internal/xmajor/card: the post's card when it came after the alert (the sidecar no longer holds the alert for it).
    [HttpPost("xmajor/card")]
    public async Task<IActionResult> XMajorCard([FromBody] XMajorCardIn c)
    {
        if (!Local()) return NotFound();
        if (c.Card.ValueKind != System.Text.Json.JsonValueKind.Object) return BadRequest();
        var a = await _db.XMajorAlerts.FirstOrDefaultAsync(x => x.Key == c.Key);
        if (a is null) return NotFound();
        var raw = c.Card.GetRawText();
        if (raw.Length > 20000) return Ok(new { ok = false, tooBig = true });
        a.CardJson = raw;
        await _db.SaveChangesAsync();
        _feed.PingXMajor();
        return Ok(new { ok = true });
    }

    public record XMajorPeakIn(string Key, double PeakMc, DateTime At);

    // POST api/internal/xmajor/peak: the highest market cap the coin reached after the alert (the sidecar sends it as it climbs).
    [HttpPost("xmajor/peak")]
    public async Task<IActionResult> XMajorPeak([FromBody] XMajorPeakIn p)
    {
        if (!Local()) return NotFound();
        var a = await _db.XMajorAlerts.FirstOrDefaultAsync(x => x.Key == p.Key);
        if (a is null) return NotFound();
        if (p.PeakMc > (a.PeakMc ?? 0)) { a.PeakMc = p.PeakMc; a.PeakAt = DateTime.SpecifyKind(p.At.ToUniversalTime(), DateTimeKind.Utc); await _db.SaveChangesAsync(); }
        return Ok(new { ok = true });
    }

    // GET api/internal/xmajor/removed?address=: whether the admin removed this coin for everyone. The sidecar asks before an alert
    // and drops it whole, the admin copy included (it used to reach the admin bot anyway: REROLL, 2026-12-16).
    [HttpGet("xmajor/removed")]
    public async Task<IActionResult> XMajorRemoved([FromQuery] string? address)
    {
        if (!Local()) return NotFound();
        var a = XMajorTelegram.NormalizeAddress((address ?? "").Trim());
        return Ok(new { removed = a.Length > 0 && await _db.XMajorDismissals.AnyAsync(d => d.UserId == 0 && d.Kind == "token" && d.Address == a) });
    }

    // GET api/internal/xmajor/wins?sinceMinutes=1440&minX=3: alerts whose coin went at least minX times its market cap at the
    // alert. minX=0 lists every alert of the window, peak or not: x-scout's win watcher follows those itself and makes the win posts.
    // Accounts the admin removed are left out.
    [HttpGet("xmajor/wins")]
    public async Task<IActionResult> XMajorWins([FromQuery] int sinceMinutes = 1440, [FromQuery] double minX = 3)
    {
        if (!Local()) return NotFound();
        var since = DateTime.UtcNow.AddMinutes(-Math.Clamp(sinceMinutes, 1, 14 * 24 * 60));
        var rows = await _db.XMajorAlerts.AsNoTracking()
            .Where(a => a.At >= since && a.DeletedAt == null && a.Mc > 0 && (minX <= 0 || a.PeakMc != null))
            .OrderBy(a => a.Id).Take(500).ToListAsync();
        var wins = rows.Where(a => minX <= 0 || (a.PeakMc ?? 0) / a.Mc >= minX).Select(a => new
        {
            a.Id, a.Key, At = DateTime.SpecifyKind(a.At, DateTimeKind.Utc), a.Who, a.WhoFollowers, a.How, a.Type, a.Verb, a.Target, a.Chain, a.Address, a.Symbol, a.Name, a.Mc, a.PeakMc, PeakAt = a.PeakAt is { } pa ? DateTime.SpecifyKind(pa, DateTimeKind.Utc) : (DateTime?)null,
            x = a.PeakMc is { } pk ? Math.Round(pk / a.Mc, 2) : (double?)null, a.Act, a.TweetId, a.SubHandle, a.SubId,
        });
        return Ok(new { serverTime = DateTime.UtcNow, wins });
    }
}
