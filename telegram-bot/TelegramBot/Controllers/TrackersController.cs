using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;

namespace TelegramBot.Controllers;

// The Trackers tab of the dashboard: the X accounts xmajor-sidecar watches. The lists live with the sidecar; this only passes the
// calls on. Under api/dashboard, so it answers this machine and the private network only (Program.cs).
[ApiController]
[Route("api/dashboard/trackers")]
public class TrackersController : ControllerBase
{
    private readonly IHttpClientFactory _http;
    private readonly IConfiguration _config;
    private readonly ILogger<TrackersController> _logger;

    public TrackersController(IHttpClientFactory http, IConfiguration config, ILogger<TrackersController> logger)
    {
        _http = http;
        _config = config;
        _logger = logger;
    }

    public record NoNewIn(string? Handle, bool On);
    public record HandleIn(string? Handle);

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
        Clean(body.Handle) is { } h ? await PassAsync(c => c.PostAsJsonAsync(At("/nonew"), new { handle = h, on = body.On })) : BadRequest();

    // off every list, marked as removed by hand: never added again by itself
    [HttpPost("remove")]
    public async Task<IActionResult> Remove([FromBody] HandleIn body) =>
        Clean(body.Handle) is { } h ? await PassAsync(c => c.PostAsJsonAsync(At("/untrack"), new { handle = h, by = "dashboard" })) : BadRequest();

    // takes that mark away: the account may be added again by itself
    [HttpPost("allow")]
    public async Task<IActionResult> Allow([FromBody] HandleIn body) =>
        Clean(body.Handle) is { } h ? await PassAsync(c => c.PostAsJsonAsync(At("/allow"), new { handle = h })) : BadRequest();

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
