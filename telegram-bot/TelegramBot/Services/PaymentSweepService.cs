using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Solnet.Wallet;
using TelegramBot.Data;
using TelegramBot.Models;

namespace TelegramBot.Services;

public sealed record SweepWalletResult(string Wallet, string Currency, decimal Usdc, decimal Sol, string? Signature, string? Error, string Mode);
public sealed record SweepOutcome(int Swept, int AlreadyEmpty, List<SweepWalletResult> Results, string GasWallet, decimal GasSol, bool GasFunded);

// Dashboard "Sweep All": moves every confirmed payment wallet's USDC and SOL to the treasury with ONE transaction per wallet, the app's
// gas wallet paying fees and rent (see SweepTransaction). With no usable gas wallet it falls back to the old self-paid SOL transfer for
// wallets that hold only SOL, and tells the owner to fund the gas wallet for the ones holding USDC. Never runs twice at once.
public sealed class PaymentSweepService
{
    private const int RpcBatchSize = 100;
    private const int ConfirmWaitSeconds = 40;
    private const int MaxTokenAccountsPerTx = 4;
    // An address at or under this holds only the leftovers of the old self-paid sweep (it costs more to move than it is worth).
    private const long DustLamports = 2 * SweepTransaction.FeeLamportsPerSignature;
    private static readonly SemaphoreSlim RunLock = new(1, 1);

    private readonly AppDbContext _db;
    private readonly AppConfigService _config;
    private readonly HttpClient _http;
    private readonly ILogger<PaymentSweepService> _logger;

    public PaymentSweepService(AppDbContext db, AppConfigService config, IHttpClientFactory http, ILogger<PaymentSweepService> logger)
    {
        _db = db; _config = config; _logger = logger;
        _http = http.CreateClient();
        _http.Timeout = TimeSpan.FromSeconds(15);
    }

    // The gas wallet's address and SOL balance (null balance = the RPC did not answer). Creates the wallet on first use.
    public async Task<(string Address, long? Lamports)> GasWalletAsync()
    {
        var address = await _config.GetOrCreateSweepFeePayerAddressAsync();
        try { return (address, await SolanaPayments.GetBalanceAsync(_http, address)); }
        catch (Exception ex) { _logger.LogWarning(ex, "Gas wallet balance lookup failed"); return (address, null); }
    }

    private async Task<Dictionary<string, long>> LamportsAsync(IEnumerable<string> addresses)
    {
        var map = new Dictionary<string, long>();
        foreach (var batch in addresses.Distinct().Chunk(RpcBatchSize))
        {
            using var doc = await SolanaPayments.RpcAsync(_http, "getMultipleAccounts",
                new object[] { batch, new { commitment = "confirmed", encoding = "base64", dataSlice = new { offset = 0, length = 0 } } });
            var i = 0;
            foreach (var v in doc.RootElement.GetProperty("result").GetProperty("value").EnumerateArray())
                map[batch[i++]] = v.ValueKind == JsonValueKind.Null ? 0 : v.GetProperty("lamports").GetInt64();
        }
        return map;
    }

    public async Task<SweepOutcome?> SweepAsync(string treasury, CancellationToken ct = default)
    {
        if (!await RunLock.WaitAsync(0, ct)) return null;
        try
        {
            var treasuryKey = new PublicKey(treasury);
            var gas = await _config.GetOrCreateSweepFeePayerAsync();
            var results = new List<SweepWalletResult>();
            var alreadyEmpty = 0;

            var confirmed = await _db.PendingPayments.Where(p => p.IsConfirmed).ToListAsync(ct);
            var gasLamports = await TryGetBalanceAsync(gas.PublicKey.Key);
            if (confirmed.Count == 0)
                return new SweepOutcome(0, 0, results, gas.PublicKey.Key, (gasLamports ?? 0) / (decimal)SolanaPayments.LamportsPerSol, (gasLamports ?? 0) >= SweepTransaction.GasMinLamports);

            var sol = await LamportsAsync(confirmed.Select(p => p.WalletPublicKey));
            var rpc = Solnet.Rpc.ClientFactory.GetClient(SolanaPayments.RpcUrl);
            var treasuryAta = SweepTransaction.TreasuryUsdcAccount(treasuryKey);
            var treasuryAtaExists = false;
            var recentCutoff = DateTime.UtcNow.AddDays(-30);
            var swept = 0;

            foreach (var p in confirmed)
            {
                var label = p.WalletPublicKey[..8];
                try
                {
                    var lamports = sol.TryGetValue(p.WalletPublicKey, out var l) ? l : 0;
                    // USDC can only be on addresses that were offered it; look at those not yet collected, and at recent ones for a late transfer.
                    var usdc = p.AmountUsdc != null && (p.SweptAt == null || p.ConfirmedAt > recentCutoff)
                        ? await SolanaPayments.GetUsdcAccountsAsync(_http, p.WalletPublicKey, ct)
                        : new List<SolanaPayments.TokenAccount>();
                    // Anyone can open extra token accounts owned by a payment wallet, which would blow the transaction size limit: biggest first, a few per run.
                    var allUsdcCount = usdc.Count;
                    usdc = usdc.OrderByDescending(a => a.Raw).Take(MaxTokenAccountsPerTx).ToList();
                    var usdcRaw = usdc.Aggregate(0UL, (s, a) => s + a.Raw);
                    var hasWork = usdc.Count > 0 || lamports > DustLamports;
                    if (!hasWork)
                    {
                        if (p.SweptAt == null) { p.SweptAt = DateTime.UtcNow; await _db.SaveChangesAsync(ct); }   // found empty: nothing left to collect
                        alreadyEmpty++;
                        continue;
                    }

                    var currency = usdcRaw > 0 ? (lamports > DustLamports ? "USDC+SOL" : "USDC") : "SOL";
                    var usdcAmount = SolanaPayments.FromRawUsdc(usdcRaw);
                    var solAmount = lamports / (decimal)SolanaPayments.LamportsPerSol;

                    var needsAta = usdcRaw > 0 && !treasuryAtaExists;
                    if (needsAta)
                    {
                        treasuryAtaExists = await SolanaPayments.GetAccountLamportsAsync(_http, treasuryAta.Key, ct) != null;
                        needsAta = !treasuryAtaExists;
                    }
                    gasLamports = await TryGetBalanceAsync(gas.PublicKey.Key);
                    var gasOk = gasLamports >= SweepTransaction.GasMinLamports + (needsAta ? SweepTransaction.TokenAccountRentLamports : 0);

                    var payer = new Account(Convert.FromBase64String(p.WalletPrivateKey), new PublicKey(p.WalletPublicKey).KeyBytes);
                    byte[] tx;
                    string mode;
                    if (gasOk)
                    {
                        mode = "gas";
                        var bh = await rpc.GetLatestBlockHashAsync();
                        if (!bh.WasSuccessful) { results.Add(new(label, currency, usdcAmount, solAmount, null, "no blockhash: " + bh.Reason, mode)); continue; }
                        tx = SweepTransaction.Build(gas, payer, treasuryKey, usdc, lamports, bh.Result.Value.Blockhash);
                    }
                    else if (usdc.Count == 0 && lamports > SweepTransaction.FeeLamportsPerSignature)
                    {
                        // No gas wallet to lean on: the old way, the payment wallet pays its own fee out of what it holds.
                        mode = "self";
                        var bh = await rpc.GetLatestBlockHashAsync();
                        if (!bh.WasSuccessful) { results.Add(new(label, currency, usdcAmount, solAmount, null, "no blockhash: " + bh.Reason, mode)); continue; }
                        tx = SweepTransaction.BuildSelfPaidSol(payer, treasuryKey, lamports - SweepTransaction.FeeLamportsPerSignature, bh.Result.Value.Blockhash);
                    }
                    else
                    {
                        results.Add(new(label, currency, usdcAmount, solAmount, null, "fund the gas wallet first: " + gas.PublicKey.Key, "gas"));
                        continue;
                    }

                    var send = await rpc.SendTransactionAsync(tx, commitment: Solnet.Rpc.Types.Commitment.Confirmed);
                    if (!send.WasSuccessful && mode == "gas" && usdc.Count > 0)
                    {
                        // A token account can have a close authority other than its owner (the close then fails and takes the whole transaction with it): move the funds anyway, leave the account open.
                        _logger.LogWarning("Sweep of {Wallet} rejected ({Reason}); retrying without closing the token account", p.WalletPublicKey, send.Reason);
                        var bh2 = await rpc.GetLatestBlockHashAsync();
                        if (bh2.WasSuccessful)
                            send = await rpc.SendTransactionAsync(SweepTransaction.Build(gas, payer, treasuryKey, usdc, lamports, bh2.Result.Value.Blockhash, closeTokenAccounts: false), commitment: Solnet.Rpc.Types.Commitment.Confirmed);
                    }
                    if (!send.WasSuccessful)
                    {
                        results.Add(new(label, currency, usdcAmount, solAmount, null, send.Reason, mode));
                        _logger.LogWarning("Sweep of {Wallet} failed to send: {Reason}", p.WalletPublicKey, send.Reason);
                        continue;
                    }
                    var sig = send.Result;
                    p.SweepSignature = sig;
                    var (confirmedOk, chainError) = await WaitForConfirmationAsync(sig, ct);
                    if (chainError != null)
                    {
                        results.Add(new(label, currency, usdcAmount, solAmount, sig, "failed on chain: " + chainError, mode));
                        _logger.LogWarning("Sweep of {Wallet} failed on chain: {Err} sig={Sig}", p.WalletPublicKey, chainError, sig);
                    }
                    else
                    {
                        if (confirmedOk) { if (allUsdcCount <= MaxTokenAccountsPerTx) p.SweptAt = DateTime.UtcNow; swept++; if (usdcRaw > 0) treasuryAtaExists = true; }
                        results.Add(new(label, currency, usdcAmount, solAmount, sig, confirmedOk ? null : "sent, not confirmed yet; check the signature", mode));
                        _logger.LogInformation("Swept {Wallet} ({Mode}): {Usdc} USDC + {Sol} SOL -> {Treasury}, sig={Sig}, confirmed={Confirmed}",
                            p.WalletPublicKey, mode, usdcAmount, solAmount, treasury, sig, confirmedOk);
                    }
                    await _db.SaveChangesAsync(ct);
                }
                catch (Exception ex)
                {
                    results.Add(new(label, "?", 0, 0, null, ex.Message, "?"));
                    _logger.LogWarning(ex, "Sweep of {Wallet} failed", p.WalletPublicKey);
                }
            }

            gasLamports = await TryGetBalanceAsync(gas.PublicKey.Key);
            return new SweepOutcome(swept, alreadyEmpty, results, gas.PublicKey.Key, (gasLamports ?? 0) / (decimal)SolanaPayments.LamportsPerSol,
                (gasLamports ?? 0) >= SweepTransaction.GasMinLamports);
        }
        finally { RunLock.Release(); }
    }

    private async Task<long?> TryGetBalanceAsync(string address)
    {
        try { return await SolanaPayments.GetBalanceAsync(_http, address); }
        catch (Exception ex) { _logger.LogWarning(ex, "Balance lookup failed for {Address}", address); return null; }
    }

    // (confirmed, error): error is set when the transaction landed but failed; confirmed false with no error = not seen in time.
    private async Task<(bool Confirmed, string? Error)> WaitForConfirmationAsync(string signature, CancellationToken ct)
    {
        for (var i = 0; i < ConfirmWaitSeconds; i++)
        {
            await Task.Delay(1000, ct);
            try
            {
                using var doc = await SolanaPayments.RpcAsync(_http, "getSignatureStatuses", new object[] { new[] { signature } }, ct);
                var v = doc.RootElement.GetProperty("result").GetProperty("value")[0];
                if (v.ValueKind == JsonValueKind.Null) continue;
                if (v.TryGetProperty("err", out var err) && err.ValueKind != JsonValueKind.Null) return (false, err.ToString());
                var status = v.TryGetProperty("confirmationStatus", out var cs) ? cs.GetString() : null;
                if (status is "confirmed" or "finalized") return (true, null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "getSignatureStatuses failed"); }
        }
        return (false, null);
    }
}
