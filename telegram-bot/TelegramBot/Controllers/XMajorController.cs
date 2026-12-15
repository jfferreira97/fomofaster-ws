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
        var flagged = admin || (u.Features ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Contains(Feature, StringComparer.OrdinalIgnoreCase);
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
        var hidden = await _db.XMajorDismissals.AsNoTracking().Where(d => d.UserId == user.Id).Select(d => d.Handle).ToListAsync();
        var rows = await _db.XMajorAlerts.AsNoTracking()
            .Where(a => a.At >= since && a.DeletedAt == null && !hidden.Contains(a.Who))
            .OrderByDescending(a => a.At).Take(300).ToListAsync();
        return Ok(new
        {
            admin,
            hidden,
            alerts = rows.Select(a => new
            {
                a.Id, At = Utc(a.At), a.Who, a.WhoFollowers, a.Why, a.How, a.Type, a.Act, a.Verb, a.Target, a.Chain, a.Address, a.Symbol, a.Name, a.Mc, a.Liq,
                a.Link, a.Text, a.TweetId, a.SubHandle, a.SubId, confluence = a.Confluence, card = a.CardJson, a.PeakMc, PeakAt = a.PeakAt is { } pa ? Utc(pa) : (DateTime?)null,
                links = Links(a.Chain, a.Address),
            }),
        });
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

    // POST api/manage/xmajor/dismiss {handle}: hide this account from my tab.
    [HttpPost("dismiss")]
    public async Task<IActionResult> Dismiss([FromBody] HandleIn body)
    {
        var (user, _) = await ViewerAsync();
        if (user is null) return NotFound();
        var h = CleanHandle(body.Handle); if (h is null) return BadRequest();
        if (!await _db.XMajorDismissals.AnyAsync(d => d.UserId == user.Id && d.Handle == h))
        {
            _db.XMajorDismissals.Add(new XMajorDismissal { UserId = user.Id, Handle = h, At = DateTime.UtcNow });
            await _db.SaveChangesAsync();
        }
        return Ok(new { ok = true });
    }

    // POST api/manage/xmajor/undismiss {handle}: show it again (the undo of dismiss).
    [HttpPost("undismiss")]
    public async Task<IActionResult> Undismiss([FromBody] HandleIn body)
    {
        var (user, _) = await ViewerAsync();
        if (user is null) return NotFound();
        var h = CleanHandle(body.Handle); if (h is null) return BadRequest();
        await _db.XMajorDismissals.Where(d => d.UserId == user.Id && d.Handle == h).ExecuteDeleteAsync();
        return Ok(new { ok = true });
    }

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
