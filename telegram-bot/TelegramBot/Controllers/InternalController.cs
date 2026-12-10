using System.Net;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TelegramBot.Data;
using TelegramBot.Models;

namespace TelegramBot.Controllers;

// Read-only endpoints for internal tools on this machine (x-scout's win watcher reads the lock and trending alerts we sent).
// Only answered for requests made straight to the backend from this machine: anything that came through Caddy or the
// Cloudflare tunnel carries forwarding headers and gets a 404, as if the route did not exist.
[ApiController]
[Route("api/internal")]
public class InternalController : ControllerBase
{
    private readonly AppDbContext _db;

    public InternalController(AppDbContext db) => _db = db;

    private bool Local()
    {
        var remote = HttpContext.Connection.RemoteIpAddress;
        if (remote is null || !IPAddress.IsLoopback(remote)) return false;
        foreach (var h in new[] { "X-Forwarded-For", "X-Forwarded-Host", "X-Real-IP", "CF-Connecting-IP", "Forwarded" })
            if (Request.Headers.ContainsKey(h)) return false;
        return true;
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
}
