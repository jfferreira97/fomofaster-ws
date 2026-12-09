using System.Globalization;
using System.Text.Json;

namespace TelegramBot.Services;

// Read-only Solana RPC helpers shared by the payment poller, the dashboard ledger and the sweep.
public static class SolanaPayments
{
    public const string RpcUrl = "https://api.mainnet-beta.solana.com";
    public const long LamportsPerSol = 1_000_000_000;
    // USDC on Solana: the official Circle mint, 6 decimals, classic SPL Token program.
    public const string UsdcMint = "EPjFWdd5AufqSSqeM2qN1xzybapC8G4wEGGkZwyTDt1v";
    public const int UsdcDecimals = 6;
    public const long UsdcUnit = 1_000_000;

    public sealed record TokenAccount(string Address, ulong Raw);

    public static ulong ToRawUsdc(decimal usdc) => (ulong)Math.Ceiling(usdc * UsdcUnit);
    public static decimal FromRawUsdc(ulong raw) => raw / (decimal)UsdcUnit;

    public static async Task<JsonDocument> RpcAsync(HttpClient http, string method, object[] args, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method, @params = args });
        using var content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json");
        using var resp = await http.PostAsync(RpcUrl, content, ct);
        resp.EnsureSuccessStatusCode();
        var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        if (doc.RootElement.TryGetProperty("error", out var err))
        {
            var msg = err.TryGetProperty("message", out var m) ? m.GetString() : err.ToString();
            doc.Dispose();
            throw new InvalidOperationException($"RPC {method} failed: {msg}");
        }
        return doc;
    }

    public static async Task<long> GetBalanceAsync(HttpClient http, string owner, CancellationToken ct = default)
    {
        using var doc = await RpcAsync(http, "getBalance", new object[] { owner }, ct);
        return doc.RootElement.GetProperty("result").GetProperty("value").GetInt64();
    }

    // Every USDC token account the wallet owns (normally just its associated account) with its raw amount.
    public static async Task<List<TokenAccount>> GetUsdcAccountsAsync(HttpClient http, string owner, CancellationToken ct = default)
    {
        using var doc = await RpcAsync(http, "getTokenAccountsByOwner",
            new object[] { owner, new { mint = UsdcMint }, new { encoding = "jsonParsed", commitment = "confirmed" } }, ct);
        var list = new List<TokenAccount>();
        foreach (var v in doc.RootElement.GetProperty("result").GetProperty("value").EnumerateArray())
        {
            var info = v.GetProperty("account").GetProperty("data").GetProperty("parsed").GetProperty("info");
            var raw = ulong.Parse(info.GetProperty("tokenAmount").GetProperty("amount").GetString()!, CultureInfo.InvariantCulture);
            list.Add(new TokenAccount(v.GetProperty("pubkey").GetString()!, raw));
        }
        return list;
    }

    // Lamports of an account, or null when it does not exist.
    public static async Task<long?> GetAccountLamportsAsync(HttpClient http, string address, CancellationToken ct = default)
    {
        using var doc = await RpcAsync(http, "getAccountInfo", new object[] { address, new { encoding = "base64", dataSlice = new { offset = 0, length = 0 }, commitment = "confirmed" } }, ct);
        var value = doc.RootElement.GetProperty("result").GetProperty("value");
        return value.ValueKind == JsonValueKind.Null ? null : value.GetProperty("lamports").GetInt64();
    }
}
