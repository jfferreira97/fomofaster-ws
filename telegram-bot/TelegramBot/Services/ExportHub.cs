using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using TelegramBot.Models;

namespace TelegramBot.Services;

// Signals handed to programs outside this one (the paper trader, backtests) through api/internal/export: the same rows the history
// endpoints page through, pushed live to whoever holds the stream open. No trading logic lives here; this only says what happened.
public static class ExportHub
{
    private static readonly ConcurrentDictionary<Guid, (Channel<string> Ch, HashSet<string> Types)> Subs = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static int Listeners => Subs.Count;

    public static void Publish(string type, object payload)
    {
        if (Subs.IsEmpty) return;
        var line = $"event: {type}\ndata: {JsonSerializer.Serialize(payload, Json)}\n\n";
        foreach (var (_, s) in Subs)
            if (s.Types.Count == 0 || s.Types.Contains(type)) s.Ch.Writer.TryWrite(line);   // a slow reader loses its oldest lines, never blocks us
    }

    public static (Guid Id, ChannelReader<string> Reader) Subscribe(IEnumerable<string> types)
    {
        var ch = Channel.CreateBounded<string>(new BoundedChannelOptions(2000) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        var id = Guid.NewGuid();
        Subs[id] = (ch, new HashSet<string>(types, StringComparer.OrdinalIgnoreCase));
        return (id, ch.Reader);
    }

    public static void Unsubscribe(Guid id) { if (Subs.TryRemove(id, out var s)) s.Ch.Writer.TryComplete(); }

    // final: false = published as soon as the lock is read, before the market lookup and before it is saved (Id 0, no market cap,
    // pair or skip reason yet); the same lock comes again with final: true once saved. Key on Signature.
    public static object Lock(LockEvent e, bool final = true) => new
    {
        Final = final, e.Id, e.Signature, e.Mint, e.Symbol, e.Name, e.StreamAccount, e.Sender, e.Amount,
        PctSupply = e.PercentSupply, e.UsdValue, e.MarketCapUsd,
        StartAt = Utc(e.StartAt), CliffAt = Utc(e.CliffAt), EndAt = Utc(e.EndAt),
        LockDays = e.EndAt is { } end ? (end - e.CreatedAt).TotalDays : (double?)null,   // null = no fixed end (aligned, price-based unlock)
        CliffDays = e.CliffAt is { } cl ? (cl - e.CreatedAt).TotalDays : (double?)null,
        PairCreatedAt = Utc(e.PairCreatedAt),
        TokenAgeHours = e.PairCreatedAt is { } pc ? (e.CreatedAt - pc).TotalHours : (double?)null,   // at the moment of the lock
        BlockTime = Utc(e.CreatedAt), ReceivedAt = Utc(e.ReceivedAt),
        e.SkipReason, Alerted = final ? e.SkipReason == null : (bool?)null,
    };

    public static object XMajor(XMajorAlert a) => new
    {
        a.Id, a.Key, At = Utc(a.At), a.Who, a.WhoFollowers, a.Why, a.How, a.Type, a.Verb, a.Target,
        a.Chain, a.Address, a.Symbol, a.Name, a.Mc, a.Liq, a.Link, a.Text, a.TweetId, a.Confluence,
        a.PeakMc, PeakAt = Utc(a.PeakAt), DeletedAt = Utc(a.DeletedAt),
    };

    private static DateTime? Utc(DateTime? d) => d is { } v ? DateTime.SpecifyKind(v, DateTimeKind.Utc) : null;
    private static DateTime Utc(DateTime d) => DateTime.SpecifyKind(d, DateTimeKind.Utc);
}
