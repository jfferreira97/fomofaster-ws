using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TelegramBot.Data;

namespace TelegramBot.Services;

// SOL/USD price, so each payment keeps what it was worth in dollars when it was confirmed (PendingPayment.SolPriceUsd).
// Coinbase first (Binance refuses this server's location), CoinGecko as the fallback for the live price.
// Past prices come from Coinbase's 1-minute candles, used to fill payments confirmed before the price was stored.
public class SolPriceService
{
    public const string HttpClientName = "sol-price";
    private const string CoinbaseSpotUrl = "https://api.coinbase.com/v2/prices/SOL-USD/spot";
    private const string CoinGeckoUrl = "https://api.coingecko.com/api/v3/simple/price?ids=solana&vs_currencies=usd";
    private const string CoinbaseCandlesUrl = "https://api.exchange.coinbase.com/products/SOL-USD/candles";
    private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan BackfillEvery = TimeSpan.FromMinutes(10);
    private const int BackfillBatch = 20;

    private readonly IHttpClientFactory _http;
    private readonly ILogger<SolPriceService> _logger;
    private decimal? _cached;
    private DateTime _cachedAt = DateTime.MinValue;
    private DateTime _lastBackfill = DateTime.MinValue;

    public SolPriceService(IHttpClientFactory http, ILogger<SolPriceService> logger) { _http = http; _logger = logger; }

    private HttpClient Client()
    {
        var c = _http.CreateClient(HttpClientName);
        c.Timeout = TimeSpan.FromSeconds(6);
        if (!c.DefaultRequestHeaders.UserAgent.Any()) c.DefaultRequestHeaders.UserAgent.ParseAdd("groupchat-bot/1.0");
        return c;
    }

    // The live price, cached a minute. Null when every source fails.
    public async Task<decimal?> GetNowAsync()
    {
        if (_cached != null && DateTime.UtcNow - _cachedAt < CacheFor) return _cached;
        decimal? p = null;
        try
        {
            using var doc = JsonDocument.Parse(await Client().GetStringAsync(CoinbaseSpotUrl));
            p = decimal.Parse(doc.RootElement.GetProperty("data").GetProperty("amount").GetString()!, CultureInfo.InvariantCulture);
        }
        catch (Exception ex) { _logger.LogWarning("SOL price from Coinbase failed: {Msg}", ex.Message); }
        if (p == null)
        {
            try
            {
                using var doc = JsonDocument.Parse(await Client().GetStringAsync(CoinGeckoUrl));
                p = doc.RootElement.GetProperty("solana").GetProperty("usd").GetDecimal();
            }
            catch (Exception ex) { _logger.LogWarning("SOL price from CoinGecko failed: {Msg}", ex.Message); }
        }
        if (p is > 0) { _cached = p; _cachedAt = DateTime.UtcNow; }
        return p is > 0 ? p : _cached;
    }

    // The price at a past moment: close of the Coinbase 1-minute candle nearest to it (hourly candle if the minute is missing).
    public async Task<decimal?> GetAtAsync(DateTime atUtc)
    {
        foreach (var (gran, half) in new[] { (60, TimeSpan.FromMinutes(5)), (3600, TimeSpan.FromHours(3)) })
        {
            try
            {
                var url = $"{CoinbaseCandlesUrl}?granularity={gran}&start={(atUtc - half):yyyy-MM-ddTHH:mm:ssZ}&end={(atUtc + half):yyyy-MM-ddTHH:mm:ssZ}";
                using var doc = JsonDocument.Parse(await Client().GetStringAsync(url));
                var target = new DateTimeOffset(DateTime.SpecifyKind(atUtc, DateTimeKind.Utc)).ToUnixTimeSeconds();
                decimal? best = null; long bestGap = long.MaxValue;
                foreach (var c in doc.RootElement.EnumerateArray())   // [time, low, high, open, close, volume]
                {
                    var gap = Math.Abs(c[0].GetInt64() - target);
                    if (gap < bestGap) { bestGap = gap; best = c[4].GetDecimal(); }
                }
                if (best is > 0) return best;
            }
            catch (Exception ex) { _logger.LogWarning("Past SOL price ({At:u}) failed: {Msg}", atUtc, ex.Message); }
        }
        return null;
    }

    // Fills SolPriceUsd on confirmed payments that do not have it yet (older payments, or a price fetch that failed at
    // confirmation). Runs at most every BackfillEvery and a batch at a time, so a long outage cannot flood Coinbase.
    public async Task BackfillAsync(AppDbContext db)
    {
        if (DateTime.UtcNow - _lastBackfill < BackfillEvery) return;
        _lastBackfill = DateTime.UtcNow;
        var missing = await db.PendingPayments.Where(p => p.IsConfirmed && p.SolPriceUsd == null && p.ConfirmedAt != null)
            .Select(p => new { p.Id, p.ConfirmedAt }).Take(BackfillBatch).ToListAsync();
        foreach (var m in missing)
        {
            var price = await GetAtAsync(DateTime.SpecifyKind(m.ConfirmedAt!.Value, DateTimeKind.Utc));
            if (price == null) continue;
            await db.PendingPayments.Where(p => p.Id == m.Id && p.SolPriceUsd == null)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.SolPriceUsd, (decimal?)Math.Round(price.Value, 4)));
            _logger.LogInformation("Stored SOL price ${Price} on payment {Id} (confirmed {At:u})", price, m.Id, m.ConfirmedAt);
        }
    }
}
