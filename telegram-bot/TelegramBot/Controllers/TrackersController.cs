using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TelegramBot.Data;
using TelegramBot.Models;

namespace TelegramBot.Controllers;

// The Trackers tab of the dashboard: the X accounts xmajor-sidecar watches. The lists live with the sidecar; this only passes the
// calls on. Under api/dashboard, so it answers this machine and the private network only (Program.cs).
[ApiController]
[Route("api/dashboard/trackers")]
public class TrackersController : ControllerBase
{
    private const int QuietDays = 30;   // an account that was decided on is not suggested again for a month

    private readonly AppDbContext _db;
    private readonly IHttpClientFactory _http;
    private readonly IConfiguration _config;
    private readonly ILogger<TrackersController> _logger;

    public TrackersController(AppDbContext db, IHttpClientFactory http, IConfiguration config, ILogger<TrackersController> logger)
    {
        _db = db;
        _http = http;
        _config = config;
        _logger = logger;
    }

    public record NoNewIn(string? Handle, bool On);
    public record HandleIn(string? Handle);
    public record SuggestionIn(string? Handle, string? Kind, string? Verdict, string? Text, bool Muted);
    public record RoundIn(DateTime Round, List<SuggestionIn>? Items);
    public record DecideIn(int Id, string? Decision);

    private static string? Clean(string? h)
    {
        var x = (h ?? "").Trim().TrimStart('@').ToLowerInvariant();
        return Regex.IsMatch(x, "^[a-z0-9_]{1,15}$") ? x : null;
    }

    [HttpGet]
    public Task<IActionResult> List() => PassAsync(c => c.GetAsync(At("/trackers")));

    // the X profile for the hover card
    [HttpGet("profile")]
    public async Task<IActionResult> Profile([FromQuery] string? handle) =>
        Clean(handle) is { } h ? await PassAsync(c => c.GetAsync(At("/profile?handle=" + h))) : BadRequest();

    // no Telegram alert when this account touches a coin under 3 h old
    [HttpPost("nonew")]
    public async Task<IActionResult> NoNew([FromBody] NoNewIn body) =>
        Clean(body.Handle) is { } h ? await ApplyAsync(h, body.On ? "mute" : "unmute") : BadRequest();

    // off every list, marked as removed by hand: never added again by itself
    [HttpPost("remove")]
    public async Task<IActionResult> Remove([FromBody] HandleIn body) =>
        Clean(body.Handle) is { } h ? await ApplyAsync(h, "remove") : BadRequest();

    // takes that mark away: the account may be added again by itself
    [HttpPost("allow")]
    public async Task<IActionResult> Allow([FromBody] HandleIn body) =>
        Clean(body.Handle) is { } h ? await PassAsync(c => c.PostAsJsonAsync(At("/allow"), new { handle = h })) : BadRequest();

    // what the daily review suggests and nobody has decided yet, oldest day first; quiet = accounts it must leave alone for now
    [HttpGet("suggestions")]
    public async Task<IActionResult> Suggestions()
    {
        var since = DateTime.UtcNow.AddDays(-QuietDays);
        var all = await _db.TrackerSuggestions.AsNoTracking().Where(s => s.DecidedAt == null || s.DecidedAt > since).OrderBy(s => s.Round).ThenBy(s => s.Id).ToListAsync();
        return Ok(new
        {
            open = all.Where(s => s.DecidedAt == null).Select(s => new { s.Id, s.Handle, round = s.Round.ToString("yyyy-MM-dd"), s.Kind, s.Verdict, s.Text, s.Muted }),
            quiet = all.Where(s => s.DecidedAt != null).Select(s => new { s.Handle, s.Kind }),
        });
    }

    // a day's review (review.cjs). An account that is still waiting for a decision is not added twice
    [HttpPost("suggestions")]
    public async Task<IActionResult> AddSuggestions([FromBody] RoundIn body)
    {
        var waiting = (await _db.TrackerSuggestions.Where(s => s.DecidedAt == null).Select(s => s.Handle).ToListAsync()).ToHashSet();
        var added = 0;
        foreach (var i in body.Items ?? new())
        {
            if (Clean(i.Handle) is not { } h || i.Verdict is not ("remove" or "mute" or "unmute") || string.IsNullOrWhiteSpace(i.Text) || !waiting.Add(h)) continue;
            _db.TrackerSuggestions.Add(new TrackerSuggestion { Handle = h, Round = body.Round.Date, Kind = Cut(i.Kind ?? "", 30), Verdict = i.Verdict, Text = Cut(i.Text.Trim(), 600), Muted = i.Muted });
            added++;
        }
        await _db.SaveChangesAsync();
        return Ok(new { added });
    }

    // the admin's answer to one of them; "keep" changes nothing on the account
    [HttpPost("suggestions/decide")]
    public async Task<IActionResult> Decide([FromBody] DecideIn body)
    {
        if (body.Decision is not ("remove" or "mute" or "unmute" or "keep")) return BadRequest();
        var s = await _db.TrackerSuggestions.FirstOrDefaultAsync(x => x.Id == body.Id && x.DecidedAt == null);
        return s is null ? NotFound() : await ApplyAsync(s.Handle, body.Decision);
    }

    // does it at the sidecar and, once it worked, closes what was suggested for the account: also when it is changed from the list
    private async Task<IActionResult> ApplyAsync(string h, string decision)
    {
        var r = decision switch
        {
            "remove" => await PassAsync(c => c.PostAsJsonAsync(At("/untrack"), new { handle = h, by = "dashboard" })),
            "keep" => Ok(new { ok = true }),
            _ => await PassAsync(c => c.PostAsJsonAsync(At("/nonew"), new { handle = h, on = decision == "mute" })),
        };
        if (r is StatusCodeResult) return r;
        await _db.TrackerSuggestions.Where(s => s.Handle == h && s.DecidedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.Decision, decision).SetProperty(s => s.DecidedAt, DateTime.UtcNow));
        return r;
    }

    private static string Cut(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    private string At(string path) => (_config["Sidecars:XMajorControlUrl"] ?? "http://127.0.0.1:8143") + path;

    private async Task<IActionResult> PassAsync(Func<HttpClient, Task<HttpResponseMessage>> call)
    {
        try
        {
            using var r = await call(_http.CreateClient(XMajorController.HttpClientName));
            if (!r.IsSuccessStatusCode) return StatusCode((int)r.StatusCode);
            return Content(await r.Content.ReadAsStringAsync(), "application/json");
        }
        catch (Exception ex)
        {
            _logger.LogWarning("trackers: the X sidecar did not answer ({Message})", ex.Message);
            return StatusCode(502);
        }
    }
}
