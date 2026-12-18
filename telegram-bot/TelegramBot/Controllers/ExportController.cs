using System.Threading.Channels;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TelegramBot.Data;
using TelegramBot.Services;

namespace TelegramBot.Controllers;

// Read-only export of the signals for programs outside this backend (paper trading, backtests). Like the rest of api/internal it
// answers only this machine and the tailnet (the gate in Program.cs; Caddy never passes api/internal).
//   GET api/internal/export/locks?afterId=0&limit=1000    every Streamflow lock we saw, oldest first, skipped ones included
//   GET api/internal/export/xmajor?afterId=0&limit=1000   every X Major alert, oldest first
//   GET api/internal/export/stream?types=lock,xmajor      server-sent events, one per new row as it is saved
// Page with afterId = the last id you got, until a page comes back shorter than limit.
[ApiController]
[Route("api/internal/export")]
public class ExportController : ControllerBase
{
    private readonly AppDbContext _db;
    public ExportController(AppDbContext db) { _db = db; }

    [HttpGet("locks")]
    public async Task<IActionResult> Locks([FromQuery] int afterId = 0, [FromQuery] int limit = 1000)
    {
        limit = Math.Clamp(limit, 1, 5000);
        var rows = await _db.LockEvents.AsNoTracking().Where(e => e.Id > afterId).OrderBy(e => e.Id).Take(limit).ToListAsync();
        return Ok(new { count = rows.Count, lastId = rows.Count > 0 ? rows[^1].Id : afterId, rows = rows.Select(e => ExportHub.Lock(e)) });
    }

    [HttpGet("xmajor")]
    public async Task<IActionResult> XMajor([FromQuery] int afterId = 0, [FromQuery] int limit = 1000)
    {
        limit = Math.Clamp(limit, 1, 5000);
        var rows = await _db.XMajorAlerts.AsNoTracking().Where(a => a.Id > afterId).OrderBy(a => a.Id).Take(limit).ToListAsync();
        return Ok(new { count = rows.Count, lastId = rows.Count > 0 ? rows[^1].Id : afterId, rows = rows.Select(ExportHub.XMajor) });
    }

    [HttpGet("stream")]
    public async Task Stream([FromQuery] string? types, CancellationToken ct)
    {
        Response.Headers.ContentType = "text/event-stream";
        Response.Headers.CacheControl = "no-cache";
        Response.Headers["X-Accel-Buffering"] = "no";
        var (id, reader) = ExportHub.Subscribe((types ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        try
        {
            await Response.WriteAsync(": connected\n\n", ct);
            await Response.Body.FlushAsync(ct);
            while (!ct.IsCancellationRequested)
            {
                // a comment line every 15 s keeps the connection open and lets the reader notice a dead one
                using var beat = CancellationTokenSource.CreateLinkedTokenSource(ct);
                beat.CancelAfter(TimeSpan.FromSeconds(15));
                string? line = null;
                try { line = await reader.ReadAsync(beat.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                await Response.WriteAsync(line ?? ": ping\n\n", ct);
                await Response.Body.FlushAsync(ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (ChannelClosedException) { }
        finally { ExportHub.Unsubscribe(id); }
    }
}
