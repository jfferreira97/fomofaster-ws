using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TelegramBot.Models;
using TelegramBot.Services;

namespace TelegramBot.Controllers;

// The Payments tab's ledger: one row per payment address, a "what to look at" list, monthly stats and a per-user view.
// Everything here is read-only. Every number the tab uses as a threshold or a name is defined below and sent to the page in
// the "config" object, so the page holds no magic values of its own. The private keys are never selected.
public partial class DashboardController
{
    // ---- Named values (sent to the page as "config") ----
    private const string StatusPaid = "paid", StatusOpen = "open", StatusExpired = "expired";
    private const string KindFirst = "first", KindRenewal = "renewal";
    private const long LamportsPerSol = 1_000_000_000;
    // The sweep leaves SweepFeeLamports on an address to pay its fee; an address at or under the dust line is counted as empty.
    private const long SweepFeeLamports = 5000;
    private const long LedgerDustLamports = 2 * SweepFeeLamports;
    private const int ExpiredLookbackDays = 7;        // "subs expired recently" and "asked but never paid" look this far back
    private const int MonthsShown = 12;
    private const int RpcBatchSize = 100;             // getMultipleAccounts accepts at most 100 keys
    private const int RpcTimeoutSeconds = 10;
    private const int RpcCacheSeconds = 60;
    private const int AttentionMaxChatIds = 300;
    private const int UserPageRecentActivity = 10;
    private const int UserPageTraderList = 20;
    private const string LedgerRpcUrl = "https://api.mainnet-beta.solana.com"; // same RPC the PaymentPollerService uses

    private static readonly HttpClient LedgerHttp = new() { Timeout = TimeSpan.FromSeconds(RpcTimeoutSeconds) };
    private static readonly Dictionary<string, (long Lamports, DateTime At)> LedgerBalances = new();
    private static readonly Dictionary<string, (ulong Raw, DateTime At)> LedgerUsdc = new();   // wallet -> raw USDC in its associated token account
    private const decimal GasWalletLowSol = 0.01m;   // "gas wallet low" below this
    private static DateTime LedgerFailedAt = DateTime.MinValue; // after a failed lookup, do not retry for RpcRetryAfterSeconds
    private const int RpcRetryAfterSeconds = 30;
    private static readonly SemaphoreSlim LedgerLock = new(1, 1);

    private static decimal DustSol => LedgerDustLamports / (decimal)LamportsPerSol;

    // The gas wallet that pays sweep fees and rent: address (created on first use) and its SOL balance (null = unknown). Never the key.
    private async Task<(string Address, decimal? Sol)> GasWalletAsync()
    {
        var address = await _appConfig.GetOrCreateSweepFeePayerAddressAsync();
        var (bal, _) = await GetLedgerBalancesAsync(new[] { address });
        return (address, bal.TryGetValue(address, out var b) ? b.Lamports / (decimal)LamportsPerSol : null);
    }

    private async Task<object> LedgerConfigAsync(int subDays)
    {
        var gas = await GasWalletAsync();
        return new
        {
        gasWallet = new { address = gas.Address, sol = gas.Sol, lowBelowSol = GasWalletLowSol, low = gas.Sol != null && gas.Sol < GasWalletLowSol },
        usdcMint = SolanaPayments.UsdcMint,
        priceSol = await _appConfig.GetSubscriptionPriceSolAsync(),
        priceUsdSetting = await _appConfig.GetSubscriptionPriceUsdAsync(), // null = price fixed in SOL
        subscriptionDays = subDays,
        dustSol = DustSol,
        expiringSoonDays = PaymentPollerService.RenewalReminderDays,
        lookbackDays = ExpiredLookbackDays,
        monthsShown = MonthsShown,
        balanceCacheSeconds = RpcCacheSeconds,
        usdAvailable = true, // each confirmed payment stores the SOL/USD price of its confirmation (SolPriceUsd)
        solUsdNow = await HttpContext.RequestServices.GetRequiredService<SolPriceService>().GetNowAsync(),
        statuses = new { paid = StatusPaid, open = StatusOpen, expired = StatusExpired },
        kinds = new { first = KindFirst, renewal = KindRenewal }
        };
    }

    private static DateTime Utc(DateTime d) => DateTime.SpecifyKind(d, DateTimeKind.Utc);
    private static DateTime? Utc(DateTime? d) => d == null ? null : DateTime.SpecifyKind(d.Value, DateTimeKind.Utc);
    private static string MonthKey(DateTime d) => d.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    private static double? Median(List<double> v)
    {
        if (v.Count == 0) return null;
        v.Sort();
        var m = v.Count / 2;
        return Math.Round(v.Count % 2 == 1 ? v[m] : (v[m - 1] + v[m]) / 2, 1);
    }

    private sealed record Balance(long Lamports, ulong? UsdcRaw);

    // wallet -> SOL lamports and (for wallets that were offered USDC) the USDC in its associated token account, raw 6-decimal units.
    // Only values older than RpcCacheSeconds are fetched, with getMultipleAccounts, RpcBatchSize keys per call: one pass over the
    // wallets for lamports, one over their derived USDC accounts (jsonParsed). A failed batch leaves the old cached value (if any) and
    // flips Ok to false; it never throws. UsdcRaw is null when it was not asked for or could not be read.
    private async Task<(Dictionary<string, Balance> Balances, bool Ok)> GetLedgerBalancesAsync(IReadOnlyCollection<string> addresses, IReadOnlyCollection<string>? usdcWallets = null)
    {
        await LedgerLock.WaitAsync();
        try
        {
            var now = DateTime.UtcNow;
            var ok = true;
            var blocked = (now - LedgerFailedAt).TotalSeconds < RpcRetryAfterSeconds;

            async Task<bool> FetchAsync(List<string> keys, object options, Action<string, JsonElement> store)
            {
                foreach (var batch in keys.Chunk(RpcBatchSize))
                {
                    try
                    {
                        var payload = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "getMultipleAccounts", @params = new object[] { batch, options } });
                        using var content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json");
                        using var resp = await LedgerHttp.PostAsync(LedgerRpcUrl, content);
                        resp.EnsureSuccessStatusCode();
                        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                        var i = 0;
                        foreach (var v in doc.RootElement.GetProperty("result").GetProperty("value").EnumerateArray())
                            store(batch[i++], v);
                    }
                    catch (Exception ex)
                    {
                        LedgerFailedAt = DateTime.UtcNow;
                        _logger.LogWarning(ex, "Payments ledger: balance lookup failed for a batch of {N} addresses", batch.Length);
                        return false; // the RPC is down or slow: stop here so the request waits at most one timeout
                    }
                }
                return true;
            }

            var stale = addresses.Distinct().Where(a => !LedgerBalances.TryGetValue(a, out var c) || (now - c.At).TotalSeconds > RpcCacheSeconds).ToList();
            if (stale.Count > 0 && blocked) { ok = false; stale.Clear(); }
            if (stale.Count > 0 && !await FetchAsync(stale, new { commitment = "confirmed", encoding = "base64", dataSlice = new { offset = 0, length = 0 } },
                    (key, v) => LedgerBalances[key] = (v.ValueKind == JsonValueKind.Null ? 0 : v.GetProperty("lamports").GetInt64(), now))) ok = false;

            // USDC: the associated token account of each wallet (where wallet apps send it).
            var ataOf = new Dictionary<string, string>();   // ata -> wallet
            foreach (var w in usdcWallets ?? Array.Empty<string>())
            {
                try { ataOf[Solnet.Programs.AssociatedTokenAccountProgram.DeriveAssociatedTokenAccount(new Solnet.Wallet.PublicKey(w), new Solnet.Wallet.PublicKey(SolanaPayments.UsdcMint)).Key] = w; }
                catch { /* not a valid address: no USDC reading for it */ }
            }
            var staleAta = ataOf.Where(kv => !LedgerUsdc.TryGetValue(kv.Value, out var c) || (now - c.At).TotalSeconds > RpcCacheSeconds).Select(kv => kv.Key).ToList();
            if (staleAta.Count > 0 && ((now - LedgerFailedAt).TotalSeconds < RpcRetryAfterSeconds || !ok)) { ok = false; staleAta.Clear(); }
            if (staleAta.Count > 0 && !await FetchAsync(staleAta, new { commitment = "confirmed", encoding = "jsonParsed" },
                    (ata, v) =>
                    {
                        ulong raw = 0;
                        if (v.ValueKind != JsonValueKind.Null && v.GetProperty("data").ValueKind == JsonValueKind.Object)
                            raw = ulong.Parse(v.GetProperty("data").GetProperty("parsed").GetProperty("info").GetProperty("tokenAmount").GetProperty("amount").GetString()!, CultureInfo.InvariantCulture);
                        LedgerUsdc[ataOf[ata]] = (raw, now);
                    })) ok = false;

            var result = new Dictionary<string, Balance>();
            foreach (var a in addresses.Distinct())
                if (LedgerBalances.TryGetValue(a, out var c))
                    result[a] = new Balance(c.Lamports, ataOf.ContainsValue(a) && LedgerUsdc.TryGetValue(a, out var u) ? u.Raw : null);
            return (result, ok);
        }
        finally { LedgerLock.Release(); }
    }

    private sealed record PayRow(int Id, long ChatId, string Wallet, decimal AmountSol, string? Code, DateTime CreatedAt, DateTime ExpiresAt, bool Paid, DateTime? ConfirmedAt, decimal? SolUsd,
        decimal? AmountUsdc, string? PaidCurrencyRaw, decimal? PaidAmountRaw, DateTime? SweptAt, string? SweepSignature)
    {
        // What paid it: "USDC", or "SOL" (rows confirmed before USDC existed have no stored currency and were SOL). Null while unpaid.
        public string? Currency => !Paid ? null : string.Equals(PaidCurrencyRaw, "USDC", StringComparison.OrdinalIgnoreCase) ? "USDC" : "SOL";
        public bool IsUsdc => Currency == "USDC";
        // How much of that currency: the amount received for USDC, the amount asked for SOL (what the page always showed).
        public decimal? Received => !Paid ? null : IsUsdc ? PaidAmountRaw ?? AmountUsdc : AmountSol;
        // Dollars the payment was worth: the USDC received, or the SOL asked times the SOL price at confirmation; null when unpaid or not known yet.
        public decimal? Usd => !Paid ? null : IsUsdc ? (Received == null ? null : Math.Round(Received.Value, 2)) : SolUsd != null ? Math.Round(AmountSol * SolUsd.Value, 2) : null;
    }

    private async Task<List<PayRow>> LoadPayRowsAsync(long? chatId = null)
    {
        // Never select the private key.
        var q = _dbContext.PendingPayments.AsNoTracking().AsQueryable();
        if (chatId != null) q = q.Where(p => p.ChatId == chatId);
        var list = await q.Select(p => new { p.Id, p.ChatId, p.WalletPublicKey, p.AmountSol, p.ReferralCode, p.CreatedAt, p.ExpiresAt, p.IsConfirmed, p.ConfirmedAt, p.SolPriceUsd, p.AmountUsdc, p.PaidCurrency, p.PaidAmount, p.SweptAt, p.SweepSignature }).ToListAsync();
        return list.Select(p => new PayRow(p.Id, p.ChatId, p.WalletPublicKey, p.AmountSol, p.ReferralCode, Utc(p.CreatedAt), Utc(p.ExpiresAt), p.IsConfirmed, Utc(p.ConfirmedAt), p.SolPriceUsd,
            p.AmountUsdc, p.PaidCurrency, p.PaidAmount, Utc(p.SweptAt), p.SweepSignature)).ToList();
    }

    // The id of each user's earliest confirmed payment = their first payment; later ones are renewals.
    private static Dictionary<long, int> FirstPaymentIds(IEnumerable<PayRow> all) => all.Where(p => p.Paid)
        .GroupBy(p => p.ChatId).ToDictionary(g => g.Key, g => g.OrderBy(p => p.ConfirmedAt ?? p.CreatedAt).First().Id);

    private static string StatusOf(PayRow p, DateTime now) => p.Paid ? StatusPaid : p.ExpiresAt > now ? StatusOpen : StatusExpired;

    // ---------------------------------------------------------------- ledger
    [HttpGet("payments/ledger")]
    public async Task<IActionResult> GetPaymentsLedger()
    {
        try
        {
            var now = DateTime.UtcNow;
            var subDays = await _appConfig.GetSubscriptionDaysAsync();
            var payments = await LoadPayRowsAsync();
            var chatIds = payments.Select(p => p.ChatId).Distinct().ToList();
            var users = (await _dbContext.Users.AsNoTracking().Where(u => chatIds.Contains(u.ChatId))
                .Select(u => new { u.ChatId, u.Username, u.FirstName }).ToListAsync())
                .GroupBy(u => u.ChatId).ToDictionary(g => g.Key, g => g.First());

            var (bal, rpcOk) = await GetLedgerBalancesAsync(payments.Select(p => p.Wallet).ToList(), payments.Where(p => p.AmountUsdc != null).Select(p => p.Wallet).ToList());
            var firstIds = FirstPaymentIds(payments);
            var gas = await GasWalletAsync();

            var rows = payments.OrderByDescending(p => p.CreatedAt).ThenByDescending(p => p.Id).Select(p =>
            {
                users.TryGetValue(p.ChatId, out var u);
                var status = StatusOf(p, now);
                bal.TryGetValue(p.Wallet, out var b);
                long? lamports = b?.Lamports;
                // USDC only exists on addresses that were offered it; for the others it is a known zero.
                decimal? balanceUsdc = p.AmountUsdc == null ? (b == null ? null : 0m) : b?.UsdcRaw == null ? null : SolanaPayments.FromRawUsdc(b.UsdcRaw.Value);
                var known = lamports != null && balanceUsdc != null;
                var empty = known && lamports <= LedgerDustLamports && balanceUsdc == 0;
                // Collected: nothing left on the address; when the balance could not be read, the sweep's own record decides.
                var collected = !p.Paid ? (bool?)null : known ? empty : p.SweptAt != null ? true : (bool?)null;
                var stuck = !p.Paid && known && !empty;
                var balanceSol = lamports == null ? (decimal?)null : lamports.Value / (decimal)LamportsPerSol;
                return new
                {
                    id = p.Id,
                    chatId = p.ChatId,
                    username = u?.Username,
                    firstName = u?.FirstName,
                    wallet = p.Wallet,
                    amountSol = p.AmountSol,
                    amountUsdc = p.AmountUsdc,          // null = the address took SOL only
                    paidCurrency = p.Currency,          // "SOL" | "USDC" | null while unpaid
                    paidAmount = p.Received,            // in paidCurrency (SOL: the amount asked)
                    solPriceUsd = p.SolUsd,
                    amountUsd = p.Usd,
                    referralCode = p.Code,
                    createdAt = p.CreatedAt,
                    expiresAt = p.ExpiresAt,
                    confirmedAt = p.ConfirmedAt,
                    sweptAt = p.SweptAt,
                    sweepSignature = p.SweepSignature,
                    status,
                    minutesToPay = p.Paid && p.ConfirmedAt != null ? Math.Round((p.ConfirmedAt.Value - p.CreatedAt).TotalMinutes, 1) : (double?)null,
                    minutesLeft = status == StatusOpen ? Math.Round((p.ExpiresAt - now).TotalMinutes, 1) : (double?)null,
                    balanceSol,
                    balanceUsdc,
                    collected,      // paid and the address (SOL and USDC) is empty, or the sweep recorded it when the balance is unknown
                    stuck,          // not paid, but money sits on the address
                    underpaid = stuck && balanceSol < p.AmountSol && (p.AmountUsdc == null || balanceUsdc < p.AmountUsdc),
                    kind = p.Paid ? (firstIds.TryGetValue(p.ChatId, out var fid) && fid == p.Id ? KindFirst : KindRenewal) : null
                };
            }).ToList();

            var paidRows = rows.Where(r => r.status == StatusPaid).ToList();
            var stuckRows = rows.Where(r => r.stuck).ToList();
            var summary = new
            {
                paidCount = paidRows.Count,
                paidSol = paidRows.Where(r => r.paidCurrency != "USDC").Sum(r => r.amountSol),   // SOL-paid only
                paidSolCount = paidRows.Count(r => r.paidCurrency != "USDC"),
                paidUsdcCount = paidRows.Count(r => r.paidCurrency == "USDC"),
                paidUsdc = paidRows.Where(r => r.paidCurrency == "USDC").Sum(r => r.paidAmount ?? 0m),
                paidUsd = paidRows.Sum(r => r.amountUsd ?? 0m),
                paidUsdMissing = paidRows.Count(r => r.amountUsd == null),
                firstCount = paidRows.Count(r => r.kind == KindFirst),
                renewalCount = paidRows.Count(r => r.kind == KindRenewal),
                collectedCount = paidRows.Count(r => r.collected == true),
                collectedSol = paidRows.Where(r => r.collected == true && r.paidCurrency != "USDC").Sum(r => r.amountSol), // approximate: what was asked, not what arrived
                collectedUsdc = paidRows.Where(r => r.collected == true && r.paidCurrency == "USDC").Sum(r => r.paidAmount ?? 0m),
                waitingCount = paidRows.Count(r => r.collected == false),
                waitingSol = paidRows.Where(r => r.collected == false).Sum(r => r.balanceSol ?? 0m),
                waitingUsdc = paidRows.Where(r => r.collected == false).Sum(r => r.balanceUsdc ?? 0m),
                openCount = rows.Count(r => r.status == StatusOpen),
                expiredCount = rows.Count(r => r.status == StatusExpired),
                stuckCount = stuckRows.Count,
                stuckSol = stuckRows.Sum(r => r.balanceSol ?? 0m),
                stuckUsdc = stuckRows.Sum(r => r.balanceUsdc ?? 0m)
            };

            // ---- What to look at ----
            var soonEnd = now.AddDays(PaymentPollerService.RenewalReminderDays);
            var lookback = now.AddDays(-ExpiredLookbackDays);
            var subUsers = await _dbContext.Users.AsNoTracking().Where(u => !u.IsRN4L && u.RNExpiresAt != null)
                .Select(u => new { u.ChatId, u.RNExpiresAt }).ToListAsync();
            var expiringIds = subUsers.Where(u => u.RNExpiresAt > now && u.RNExpiresAt <= soonEnd).Select(u => u.ChatId).ToList();
            // Lapsed: the bot clears RNExpiresAt when it revokes an expired sub, so the end date is rebuilt from the payments
            // (each adds subDays, stacked on time still left), skipping anyone who has access again or has lifetime.
            var hasAccessNow = subUsers.Where(u => u.RNExpiresAt > now).Select(u => u.ChatId).ToHashSet();
            var lifetime = (await _dbContext.Users.AsNoTracking().Where(u => u.IsRN4L).Select(u => u.ChatId).ToListAsync()).ToHashSet();
            var lapsedIds = payments.Where(p => p.Paid && p.ConfirmedAt != null).GroupBy(p => p.ChatId)
                .Select(g =>
                {
                    DateTime? end = null;
                    foreach (var p in g.OrderBy(p => p.ConfirmedAt))
                        end = (end != null && end > p.ConfirmedAt ? end.Value : p.ConfirmedAt!.Value).AddDays(subDays);
                    return (Chat: g.Key, End: end!.Value);
                })
                .Where(x => x.End <= now && x.End >= lookback && !hasAccessNow.Contains(x.Chat) && !lifetime.Contains(x.Chat))
                .Select(x => x.Chat).ToList();
            var everPaid = payments.Where(p => p.Paid).Select(p => p.ChatId).ToHashSet();
            var neverPaidIds = payments.Where(p => p.CreatedAt >= lookback && !everPaid.Contains(p.ChatId)).Select(p => p.ChatId).Distinct().ToList();
            var underRows = rows.Where(r => r.underpaid).ToList();
            object Item(string key, string label, string hint, int count, decimal? sol, string filter, List<long>? ids = null, decimal? usdc = null) =>
                new { key, label, hint, count, sol, usdc, filter, chatIds = ids?.Take(AttentionMaxChatIds).ToList() };
            var attention = new List<object>();
            if (gas.Sol != null && gas.Sol < GasWalletLowSol)
                attention.Add(Item("gaslow", "Gas wallet low", $"Send a little SOL (about 0.05) to {gas.Address}. Sweeps of USDC need it to pay fees; with SOL only they fall back to the payment wallet's own SOL.", 1, gas.Sol, "gas"));
            attention.AddRange(new List<object>
            {
                Item("stuck", "Money on addresses the bot did not confirm", "Someone paid late or the wrong amount. Check the address and credit or refund by hand.", summary.stuckCount, summary.stuckSol, "stuck", null, summary.stuckUsdc),
                Item("underpaid", "Underpaid addresses", "Some SOL or USDC arrived but less than the price asked.", underRows.Count, underRows.Sum(r => r.balanceSol ?? 0m), "underpaid", null, underRows.Sum(r => r.balanceUsdc ?? 0m)),
                Item("waiting", "Paid, not collected yet", "Run Sweep All below to move it to the treasury.", summary.waitingCount, summary.waitingSol, "waiting", null, summary.waitingUsdc),
                Item("expiring", $"Subscriptions ending in the next {PaymentPollerService.RenewalReminderDays} days", "Not renewed yet.", expiringIds.Count, null, "users:expiring", expiringIds),
                Item("lapsed", $"Subscriptions that ended in the last {ExpiredLookbackDays} days", "Did not renew.", lapsedIds.Count, null, "users:lapsed", lapsedIds),
                Item("neverpaid", $"Asked for an address, never paid (last {ExpiredLookbackDays} days)", "Opened /subscribe and left.", neverPaidIds.Count, null, "users:neverpaid", neverPaidIds),
            });

            return Ok(new
            {
                status = "success",
                balancesOk = rpcOk,
                balancesAt = DateTime.UtcNow,
                config = await LedgerConfigAsync(subDays),
                summary,
                attention,
                rows
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error fetching payments ledger");
            return StatusCode(500, new { status = "error", message = "Failed to fetch payments ledger" });
        }
    }

    // ---------------------------------------------------------------- monthly
    // Paid money is counted in the month it was confirmed. Requests, conversion and median time to pay are by the month the
    // address was created. Subscription periods are rebuilt from the confirmed payments (each adds the configured days on top of
    // the time left), so manual grants are not in "churn" and "active". Discounts use each code's current percent.
    [HttpGet("payments/monthly")]
    public async Task<IActionResult> GetPaymentsMonthly()
    {
        try
        {
            var now = DateTime.UtcNow;
            var subDays = await _appConfig.GetSubscriptionDaysAsync();
            var payments = await LoadPayRowsAsync();
            var firstIds = FirstPaymentIds(payments);
            var codes = (await _dbContext.ReferralCodes.AsNoTracking().Select(c => new { c.Code, c.DiscountPercent }).ToListAsync())
                .GroupBy(c => c.Code.ToLowerInvariant()).ToDictionary(g => g.Key, g => g.First().DiscountPercent);

            // Subscription chains per user: (start, end) merged when a payment lands before the previous one ran out.
            var chainEnds = new List<DateTime>();                 // every chain's final end (a lapse, or still running)
            var periods = new List<(long Chat, DateTime Start, DateTime End)>();
            foreach (var g in payments.Where(p => p.Paid && p.ConfirmedAt != null).GroupBy(p => p.ChatId))
            {
                DateTime? chainEnd = null;
                foreach (var p in g.OrderBy(p => p.ConfirmedAt))
                {
                    var at = p.ConfirmedAt!.Value;
                    var start = chainEnd != null && chainEnd > at ? chainEnd.Value : at;
                    if (chainEnd != null && chainEnd <= at) chainEnds.Add(chainEnd.Value);
                    chainEnd = start.AddDays(subDays);
                    periods.Add((g.Key, at, chainEnd.Value));
                }
                if (chainEnd != null) chainEnds.Add(chainEnd.Value);
            }

            var months = new List<object>();
            var first = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
            for (var i = 0; i < MonthsShown; i++)
            {
                var from = first.AddMonths(-i);
                var to = from.AddMonths(1);
                var key = MonthKey(from);
                var partial = i == 0;
                var paid = payments.Where(p => p.Paid && p.ConfirmedAt >= from && p.ConfirmedAt < to).ToList();
                var asked = payments.Where(p => p.CreatedAt >= from && p.CreatedAt < to).ToList();
                var askedPaid = asked.Where(p => p.Paid && p.ConfirmedAt != null).ToList();
                var withCode = paid.Where(p => !string.IsNullOrEmpty(p.Code)).ToList();
                decimal discount = 0;
                foreach (var p in withCode)
                    if (codes.TryGetValue(p.Code!.ToLowerInvariant(), out var pct) && pct > 0 && pct < 100)
                        discount += p.AmountSol / (1 - pct / 100m) - p.AmountSol;
                var at = partial ? now : to.AddTicks(-1);
                var churned = chainEnds.Count(e => e >= from && e < to && e <= now);
                var active = periods.Where(x => x.Start <= at && x.End > at).Select(x => x.Chat).Distinct().Count();
                months.Add(new
                {
                    month = key,
                    partial,
                    paidCount = paid.Count,
                    paidSol = paid.Where(p => !p.IsUsdc).Sum(p => p.AmountSol),   // SOL-paid only
                    paidSolCount = paid.Count(p => !p.IsUsdc),
                    paidUsdcCount = paid.Count(p => p.IsUsdc),
                    paidUsdc = paid.Where(p => p.IsUsdc).Sum(p => p.Received ?? 0m),
                    paidUsd = paid.Sum(p => p.Usd ?? 0m),
                    paidUsdMissing = paid.Count(p => p.Usd == null),
                    newPayers = paid.Count(p => firstIds.TryGetValue(p.ChatId, out var fid) && fid == p.Id),
                    renewals = paid.Count(p => !(firstIds.TryGetValue(p.ChatId, out var fid) && fid == p.Id)),
                    referralCount = withCode.Count,
                    referralSol = withCode.Sum(p => p.AmountSol),
                    discountSol = Math.Round(discount, 4),
                    requests = asked.Count,
                    conversionPct = asked.Count == 0 ? (double?)null : Math.Round(100.0 * askedPaid.Count / asked.Count, 1),
                    medianMinutesToPay = Median(askedPaid.Select(p => (p.ConfirmedAt!.Value - p.CreatedAt).TotalMinutes).ToList()),
                    churned,
                    activeAtEnd = active
                });
            }

            return Ok(new { status = "success", config = await LedgerConfigAsync(subDays), months });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error fetching monthly payment stats");
            return StatusCode(500, new { status = "error", message = "Failed to fetch monthly payment stats" });
        }
    }

    // ---------------------------------------------------------------- one user
    [HttpGet("payments/user/{chatId:long}")]
    public async Task<IActionResult> GetPaymentsUser(long chatId)
    {
        try
        {
            var now = DateTime.UtcNow;
            var subDays = await _appConfig.GetSubscriptionDaysAsync();
            var u = await _dbContext.Users.AsNoTracking().FirstOrDefaultAsync(x => x.ChatId == chatId);
            var payments = (await LoadPayRowsAsync(chatId)).OrderByDescending(p => p.CreatedAt).ToList();
            if (u == null && payments.Count == 0) return NotFound(new { status = "error", message = "Unknown user" });

            var (bal, rpcOk) = await GetLedgerBalancesAsync(payments.Select(p => p.Wallet).ToList(), payments.Where(p => p.AmountUsdc != null).Select(p => p.Wallet).ToList());
            var firstId = FirstPaymentIds(payments).TryGetValue(chatId, out var f) ? f : -1;
            var pays = payments.Select(p =>
            {
                bal.TryGetValue(p.Wallet, out var b);
                long? lamports = b?.Lamports;
                decimal? balanceUsdc = p.AmountUsdc == null ? (b == null ? null : 0m) : b?.UsdcRaw == null ? null : SolanaPayments.FromRawUsdc(b.UsdcRaw.Value);
                return new
                {
                    id = p.Id, wallet = p.Wallet, amountSol = p.AmountSol, amountUsdc = p.AmountUsdc, paidCurrency = p.Currency, paidAmount = p.Received,
                    solPriceUsd = p.SolUsd, amountUsd = p.Usd, referralCode = p.Code, sweptAt = p.SweptAt, balanceUsdc,
                    createdAt = p.CreatedAt, expiresAt = p.ExpiresAt, confirmedAt = p.ConfirmedAt,
                    status = StatusOf(p, now),
                    minutesToPay = p.Paid && p.ConfirmedAt != null ? Math.Round((p.ConfirmedAt.Value - p.CreatedAt).TotalMinutes, 1) : (double?)null,
                    balanceSol = lamports == null ? (decimal?)null : lamports.Value / (decimal)LamportsPerSol,
                    kind = p.Paid ? (p.Id == firstId ? KindFirst : KindRenewal) : null
                };
            }).ToList();
            var paidOnes = payments.Where(p => p.Paid).ToList();
            var lastPaid = paidOnes.Select(p => p.ConfirmedAt ?? p.CreatedAt).OrderByDescending(d => d).Cast<DateTime?>().FirstOrDefault();

            // Access right now
            object? access = null;
            if (u != null)
            {
                var exp = Utc(u.RNExpiresAt);
                if (exp == null && !u.IsRN4L && paidOnes.Count > 0)
                {
                    // Revoked subs have RNExpiresAt cleared: rebuild when the paid time ran out from the payments.
                    DateTime? end = null;
                    foreach (var p in paidOnes.Where(p => p.ConfirmedAt != null).OrderBy(p => p.ConfirmedAt))
                        end = (end != null && end > p.ConfirmedAt ? end.Value : p.ConfirmedAt!.Value).AddDays(subDays);
                    exp = end;
                }
                access = new
                {
                    state = u.IsRN4L ? "lifetime" : u.IsRegisteredNurse && exp > now ? "paid" : u.TrialExpiresAt > now ? "trial" : "none",
                    expiresAt = exp,
                    daysLeft = exp == null ? (double?)null : Math.Round((exp.Value - now).TotalDays, 1), // negative = days since it ended
                    isRN4L = u.IsRN4L,
                    trialExpiresAt = Utc(u.TrialExpiresAt)
                };
            }

            // Activity: the website's UserActivity history (kept 90 days) plus the Telegram "last active" stamp.
            object? activity = null;
            try
            {
                var d7 = (await _activity.SummaryAsync(7)).FirstOrDefault(a => a.ChatId == chatId);
                var d30 = (await _activity.SummaryAsync(30)).FirstOrDefault(a => a.ChatId == chatId);
                var recent = (await _activity.RecentAsync(chatId, UserPageRecentActivity))
                    .Select(a => new { at = a.At, kind = a.Kind, detail = a.Detail }).ToList();
                object Sum(ActivitySummary? s) => s == null ? new { feedOpens = 0, feedSeconds = 0, manageOpens = 0, actions = 0, clicks = 0 }
                    : new { feedOpens = s.FeedOpens, feedSeconds = s.FeedSeconds, manageOpens = s.ManageOpens, actions = s.Actions, clicks = s.Clicks };
                activity = new { last7 = Sum(d7), last30 = Sum(d30), lastWebAt = d30?.LastSeen, recent };
            }
            catch (Exception ex) { _logger.LogWarning(ex, "Payments user view: activity lookup failed for {ChatId}", chatId); }

            // Follows and chains
            object? follows = null;
            if (u != null)
            {
                var ft = await _dbContext.UserTraders.AsNoTracking().Where(x => x.UserId == u.Id)
                    .Select(x => new { x.Trader.Handle, x.Trader.Platform, x.FollowedAt }).ToListAsync();
                var disabled = (await _dbContext.UserChainSettings.AsNoTracking().Where(x => x.UserId == u.Id && x.IsDisabled).Select(x => x.Chain).ToListAsync())
                    .Select(c => c.ToString()).ToList();
                var chains = Enum.GetValues<Chain>().Select(c => c.ToString()).Where(c => !disabled.Contains(c)).ToList();
                follows = new
                {
                    count = ft.Count,
                    traders = ft.OrderByDescending(x => x.FollowedAt).Take(UserPageTraderList).Select(x => new { handle = x.Handle, platform = x.Platform.ToString() }).ToList(),
                    chainsEnabled = chains,
                    chainsDisabled = disabled
                };
            }

            // Referral: the code they came in with, and whether a code labelled with their name exists (codes have no owner column).
            object? referral = null;
            if (u != null)
            {
                var used = u.ReferredByCode;
                var usedInfo = used == null ? null : await _dbContext.ReferralCodes.AsNoTracking().Where(c => c.Code == used)
                    .Select(c => new { c.Label, c.DiscountPercent }).FirstOrDefaultAsync();
                var names = new[] { u.Username?.ToLower(), u.FirstName?.ToLower() }.Where(n => !string.IsNullOrEmpty(n)).ToList();
                var owned = (await _dbContext.ReferralCodes.AsNoTracking().Select(c => new { c.Code, c.Label }).ToListAsync())
                    .Where(c => names.Contains(c.Label.Trim().TrimStart('@').ToLower())).Select(c => c.Code).ToList();
                var brought = owned.Count == 0 ? 0 : await _dbContext.Users.CountAsync(x => x.ReferredByCode != null && owned.Contains(x.ReferredByCode));
                referral = new
                {
                    usedCode = used, usedLabel = usedInfo?.Label, usedDiscountPercent = usedInfo?.DiscountPercent, referredAt = Utc(u.ReferredAt),
                    ownCodes = owned, broughtUsers = brought, ownedMatchedByLabel = true
                };
            }

            return Ok(new
            {
                status = "success",
                balancesOk = rpcOk,
                config = await LedgerConfigAsync(subDays),
                user = new
                {
                    chatId,
                    username = u?.Username,
                    firstName = u?.FirstName,
                    firstSeenAt = Utc(u?.JoinedAt),
                    lastActiveAt = Utc(u?.LastActiveAt),
                    isActive = u?.IsActive,
                    isOnNewBot = u?.IsOnNewBot
                },
                access,
                activity,
                follows,
                referral,
                totals = new
                {
                    paidCount = paidOnes.Count,
                    paidSol = paidOnes.Where(p => !p.IsUsdc).Sum(p => p.AmountSol),
                    paidUsdc = paidOnes.Where(p => p.IsUsdc).Sum(p => p.Received ?? 0m),
                    paidUsd = paidOnes.Sum(p => p.Usd ?? 0m),
                    requests = payments.Count,
                    lastPaidAt = lastPaid,
                    lastPaidDaysAgo = lastPaid == null ? (double?)null : Math.Round((now - lastPaid.Value).TotalDays, 1)
                },
                payments = pays
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error fetching payments user view");
            return StatusCode(500, new { status = "error", message = "Failed to fetch the user" });
        }
    }
}
