using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace TelegramBot.Services;

// Trades are stored as the two feeds sent them, and only a few of those fields are ever read again. Once a trade is older than
// the cutoff its full text goes to a compressed file (one per table and month, one JSON line per trade) and the row keeps only the
// fields that are read. The rest of the row, and every callout, thesis, reply and repost, stay as they are.
// The rows are never compressed in place: the queries read the fields inside RawJson with json_extract.
public sealed class EventArchive
{
    private sealed record Source(string Table, string KindColumn, string[] Kinds, string FilePrefix, string[] Keep);

    // A field read from an old trade has to be in Keep. "a.b" is field b of object a.
    private static readonly Source[] Sources =
    {
        new("PumpEvents", "Kind", new[] { "trade" }, "pump-trades",
            new[] { "createdAt", "coinImage", "author.profileImage", "trade.isBuy", "trade.baseAmount", "trade.amountUsd", "trade.priceUsd", "trade.fillMarketCapUsd" }),
        new("WsEvents", "Type", new[] { "swap_buy", "swap_sell" }, "fomo-trades",
            new[] { "createdAt", "tokenImageUrl", "profilePictureLink" }),
    };

    private const int BatchSize = 500;
    private const string SlimMark = "{\"slim\":true";
    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // LastId: how far each table has been read. Lengths: how much of each file is complete; anything after it was cut short by a crash.
    private sealed class State
    {
        public Dictionary<string, long> LastId { get; set; } = new();
        public Dictionary<string, long> Lengths { get; set; } = new();
    }

    private readonly string _connectionString;
    private readonly string _dir;
    private readonly TimeSpan _pause;

    public EventArchive(string connectionString, string dir, TimeSpan pause)
    {
        _connectionString = connectionString;
        _dir = dir;
        _pause = pause;
    }

    public async Task<int> RunAsync(DateTime cutoffUtc, CancellationToken ct)
    {
        Directory.CreateDirectory(_dir);
        var state = LoadState();
        var cutoff = cutoffUtc.ToString("yyyy-MM-dd HH:mm:ss");
        await using var db = new SqliteConnection(_connectionString);
        await db.OpenAsync(ct);

        var total = 0;
        foreach (var source in Sources)
        {
            while (!ct.IsCancellationRequested)
            {
                var (archived, more) = await ArchiveBatchAsync(db, source, cutoff, state, ct);
                total += archived;
                if (!more) break;
                if (archived > 0) await Task.Delay(_pause, ct);
            }
        }
        return total;
    }

    private sealed record Row(long Id, string Kind, string ReceivedAt, string Raw);

    // Reads in Id order, which is also ReceivedAt order, and stops at the first row inside the window.
    private async Task<(int Archived, bool More)> ArchiveBatchAsync(SqliteConnection db, Source source, string cutoff, State state, CancellationToken ct)
    {
        var rows = new List<Row>(BatchSize);
        await using (var read = db.CreateCommand())
        {
            read.CommandText = $"SELECT Id, {source.KindColumn}, ReceivedAt, RawJson FROM {source.Table} WHERE Id > $last ORDER BY Id LIMIT {BatchSize}";
            read.Parameters.AddWithValue("$last", state.LastId.GetValueOrDefault(source.Table));
            await using var reader = await read.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                rows.Add(new Row(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
        }

        var old = rows.TakeWhile(r => string.CompareOrdinal(r.ReceivedAt, cutoff) < 0).ToList();
        if (old.Count == 0) return (0, false);

        var slimmed = new List<(Row Row, string Slim)>();
        foreach (var row in old)
            if (source.Kinds.Contains(row.Kind) && !row.Raw.StartsWith(SlimMark, StringComparison.Ordinal) && Slim(row.Raw, source.Keep) is { } slim)
                slimmed.Add((row, slim));

        if (slimmed.Count > 0)
        {
            foreach (var month in slimmed.GroupBy(s => s.Row.ReceivedAt[..7]))
                Append($"{source.FilePrefix}-{month.Key}.jsonl.gz", month.Select(s => s.Row), state);
            SaveState(state); // the originals are on disk before any row loses its own

            await using var tx = (SqliteTransaction)await db.BeginTransactionAsync(ct);
            await using var update = db.CreateCommand();
            update.Transaction = tx;
            update.CommandText = $"UPDATE {source.Table} SET RawJson = $raw WHERE Id = $id";
            var raw = update.Parameters.Add("$raw", SqliteType.Text);
            var id = update.Parameters.Add("$id", SqliteType.Integer);
            foreach (var (row, slim) in slimmed)
            {
                raw.Value = slim;
                id.Value = row.Id;
                await update.ExecuteNonQueryAsync(ct);
            }
            await tx.CommitAsync(ct);
        }

        state.LastId[source.Table] = old[^1].Id;
        SaveState(state);
        return (slimmed.Count, old.Count == rows.Count && rows.Count == BatchSize);
    }

    // The kept fields, copied as they were. Null when the text is not a JSON object: that row is left alone.
    private static string? Slim(string rawJson, string[] keep)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            using var buffer = new MemoryStream();
            using (var w = new Utf8JsonWriter(buffer, WriterOptions))
            {
                w.WriteStartObject();
                w.WriteBoolean("slim", true);
                foreach (var group in keep.GroupBy(k => k.Contains('.') ? k[..k.IndexOf('.')] : ""))
                {
                    var from = doc.RootElement;
                    if (group.Key != "" && (!from.TryGetProperty(group.Key, out from) || from.ValueKind != JsonValueKind.Object)) continue;
                    if (group.Key != "") w.WriteStartObject(group.Key);
                    foreach (var name in group.Select(k => k[(k.IndexOf('.') + 1)..]))
                        if (from.TryGetProperty(name, out var value))
                        {
                            w.WritePropertyName(name);
                            value.WriteTo(w);
                        }
                    if (group.Key != "") w.WriteEndObject();
                }
                w.WriteEndObject();
            }
            return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        }
        catch (JsonException) { return null; }
    }

    // Each batch is a gzip member of its own; members one after the other are a valid .gz file.
    private void Append(string fileName, IEnumerable<Row> rows, State state)
    {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.SmallestSize, leaveOpen: true))
        using (var text = new StreamWriter(gzip, new UTF8Encoding(false)))
            foreach (var r in rows)
                text.Write($"{{\"id\":{r.Id},\"receivedAt\":\"{r.ReceivedAt}\",\"raw\":{r.Raw.ReplaceLineEndings(" ")}}}\n");

        using var file = new FileStream(Path.Combine(_dir, fileName), FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
        var complete = state.Lengths.GetValueOrDefault(fileName);
        if (file.Length > complete && state.Lengths.ContainsKey(fileName)) file.SetLength(complete);
        file.Seek(0, SeekOrigin.End);
        buffer.WriteTo(file);
        file.Flush(flushToDisk: true);
        state.Lengths[fileName] = file.Length;
    }

    private string StatePath => Path.Combine(_dir, "state.json");

    private State LoadState() =>
        File.Exists(StatePath) ? JsonSerializer.Deserialize<State>(File.ReadAllText(StatePath)) ?? new State() : new State();

    private void SaveState(State state)
    {
        var temp = StatePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(state));
        // Windows refuses to replace a file somebody has open, if only for a moment to read it
        for (var attempt = 1; ; attempt++)
        {
            try { File.Move(temp, StatePath, overwrite: true); return; }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException && attempt < 20) { Thread.Sleep(100); }
        }
    }
}
