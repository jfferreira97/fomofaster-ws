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

    public XMajorController(AppDbContext db, WebSessionService sessions, IOptions<TelegramSettings> telegram, IHttpClientFactory http, IConfiguration config, ILogger<XMajorController> logger)
    {
        _db = db; _sessions = sessions; _telegram = telegram.Value; _http = http; _config = config; _logger = logger;
    }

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
        if (user is null) return NotFound();
        var since = DateTime.UtcNow.AddDays(-Math.Clamp(days, 1, 14));
        var all = await _db.XMajorDismissals.AsNoTracking().Where(d => d.UserId == user.Id || (d.UserId == 0 && d.Kind == "token")).ToListAsync();
        var hidden = all.Where(d => d.UserId == user.Id && d.Kind == "account").Select(d => d.Handle).ToList();
        var tokens = all.Where(d => d.Kind == "token").Select(d => d.Address).ToList();
        var pairs = all.Where(d => d.Kind == "pair").Select(d => d.Handle + "|" + d.Address).ToList();
        var rows = await _db.XMajorAlerts.AsNoTracking()
            .Where(a => a.At >= since && a.DeletedAt == null && !hidden.Contains(a.Who)
                && (a.Address == null || !tokens.Contains(a.Address)) && !pairs.Contains(a.Who + "|" + (a.Address ?? "")))
            .OrderByDescending(a => a.At).Take(300).ToListAsync();
        return Ok(new
        {
            admin,
            hidden,
            mutes = await MyMutesAsync(user.Id),
            alerts = rows.Select(a => new
            {
                a.Id, At = Utc(a.At), a.Who, a.WhoFollowers, a.Why, a.How, a.Type, a.Act, a.Verb, a.Target, a.Chain, a.Address, a.Symbol, a.Name, a.Mc, a.Liq,
                a.Link, a.Checks, a.Text, a.TweetId, a.SubHandle, a.SubId, confluence = a.Confluence, card = a.CardJson, a.PeakMc, PeakAt = a.PeakAt is { } pa ? Utc(pa) : (DateTime?)null,
                links = Links(a.Chain, a.Address),
            }),
        });
    }

    // This user's own mutes (newest first), each coin with the symbol its alerts carried.
    private async Task<object> MyMutesAsync(int userId)
    {
        var mine = await _db.XMajorDismissals.AsNoTracking().Where(d => d.UserId == userId).OrderByDescending(d => d.At).ToListAsync();
        var addrs = mine.Where(d => d.Address != "").Select(d => d.Address).Distinct().ToList();
        var syms = addrs.Count == 0 ? new Dictionary<string, string?>() : (await _db.XMajorAlerts.AsNoTracking().Where(a => a.Address != null && addrs.Contains(a.Address))
            .OrderByDescending(a => a.At).Select(a => new { a.Address, a.Symbol }).ToListAsync())
            .GroupBy(a => a.Address!).ToDictionary(g => g.Key, g => g.Select(a => a.Symbol).FirstOrDefault(s => !string.IsNullOrEmpty(s)));
        return mine.Select(d => new { kind = d.Kind, handle = d.Handle, address = d.Address, symbol = syms.TryGetValue(d.Address, out var sy) ? sy : null }).ToList();
    }

    // GET api/manage/xmajor/mutes: just the signed-in user's mutes, for the Manage page.
    [HttpGet("mutes")]
    public async Task<IActionResult> Mutes()
    {
        var (user, _) = await ViewerAsync();
        if (user is null) return NotFound();
        return Ok(new { mutes = await MyMutesAsync(user.Id) });
    }

    // The same chart links the feed rows carry, so the reader's "open coins in" choice works on this tab too.
    private static object? Links(string? chainName, string? ca)
    {
        if (string.IsNullOrEmpty(ca) || string.IsNullOrEmpty(chainName) || ChainInfo.FromAlias(chainName) is not { } chain) return null;
        return new
        {
            axiom = ChainInfo.AxiomUrl(chain, ca), padre = ChainInfo.PadreUrl(chain, ca), dex = ChainInfo.DexScreenerUrl(chain, ca),
            gmgn = chain == Chain.SOL ? $"https://gmgn.ai/sol/token/{ca}" : null,
            photon = chain == Chain.SOL ? $"https://photon-sol.tinyastro.io/en/lp/{ca}" : null,
        };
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
