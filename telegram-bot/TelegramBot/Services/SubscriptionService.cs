using System.Globalization;
using Microsoft.EntityFrameworkCore;
using TelegramBot.Data;
using TelegramBot.Models;

namespace TelegramBot.Services;

// What /subscribe (in the bot) and "Subscribe" (on the website) both ask for: the address a user pays to, and how much.
// One place decides the price, reuses an address that is still open and creates the wallet, so the two never drift apart.
// PaymentPollerService is unchanged: it confirms by reading the wallet's balance.
public sealed record PaymentQuote(
    string Status,            // "ok" | "active" (full access, nothing to buy yet) | "no_user"
    decimal Amount,
    string Address,
    DateTime ExpiresAt,
    bool Renewing,
    bool Reused,              // an address opened earlier and still valid
    bool Lifetime,
    DateTime? ActiveUntil,
    decimal? PriceUsd = null,  // what Amount is worth in dollars, for display (null when no SOL price is known)
    int Days = 30,             // how long one payment lasts (config)
    decimal? AmountUsdc = null) // USDC (Solana) the same address also accepts instead of Amount; null = SOL only
{
    // The wallet apps' payment link (Solana Pay): opens Phantom/Solflare on a phone with the amount filled in.
    public string SolanaPayUrl => $"solana:{Address}?amount={Amount.ToString("0.########", CultureInfo.InvariantCulture)}&label=GROUPCHAT&message=Full%20access%2C%20{Days}%20days";
}

public sealed class SubscriptionService
{
    private static readonly TimeSpan RenewWindow = TimeSpan.FromDays(PaymentPollerService.RenewalReminderDays);

    private readonly AppDbContext _db;
    private readonly AppConfigService _config;
    private readonly ReferralService _referrals;
    private readonly SolPriceService _solPrice;

    public SubscriptionService(AppDbContext db, AppConfigService config, ReferralService referrals, SolPriceService solPrice)
    {
        _db = db; _config = config; _referrals = referrals; _solPrice = solPrice;
    }

    // Adds the display price (dollars) and the period length. Dollars = the configured USD price scaled by amount / base SOL price,
    // so a discounted first payment shows its discounted dollars; with no USD price configured, amount at the live SOL price.
    public async Task<PaymentQuote> WithDisplayAsync(PaymentQuote q)
    {
        var days = await _config.GetSubscriptionDaysAsync();
        decimal? usd = null;
        if (q.Amount > 0)
        {
            var cfgUsd = await _config.GetSubscriptionPriceUsdAsync();
            var baseSol = await _config.GetSubscriptionPriceSolAsync();
            if (cfgUsd != null && baseSol > 0) usd = Math.Round(cfgUsd.Value * q.Amount / baseSol, 2);
            else
            {
                // Display only: never wait on the network for it (a price fetch can take up to 12 s when Coinbase and CoinGecko are down).
                // The fetch keeps running in the background and fills the cache for the next call.
                var fetch = _solPrice.GetNowAsync();
                if (await Task.WhenAny(fetch, Task.Delay(1500)) == fetch && fetch.IsCompletedSuccessfully && fetch.Result is > 0)
                    usd = Math.Round(q.Amount * fetch.Result!.Value, 2);
            }
        }
        return q with { PriceUsd = usd, Days = days };
    }

    public async Task<PaymentQuote> GetOrCreateAsync(long chatId) => await WithDisplayAsync(await BuildAsync(chatId));

    private async Task<PaymentQuote> BuildAsync(long chatId)
    {
        var user = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.ChatId == chatId);
        if (user == null) return new PaymentQuote("no_user", 0, "", default, false, false, false, null);

        // Active already: a renewal is only offered in the last RenewalReminderDays days (the new period is added on top of what is left).
        var hasAccess = user.IsRN4L || (user.IsRegisteredNurse && user.RNExpiresAt > DateTime.UtcNow);
        var renewing = false;
        if (hasAccess)
        {
            if (user.IsRN4L || user.RNExpiresAt!.Value - DateTime.UtcNow > RenewWindow)
                return new PaymentQuote("active", 0, "", default, false, false, user.IsRN4L, user.RNExpiresAt);
            renewing = true;
        }

        var existing = await _db.PendingPayments
            .Where(p => p.ChatId == chatId && !p.IsConfirmed && p.ExpiresAt > DateTime.UtcNow)
            .OrderByDescending(p => p.CreatedAt)
            .FirstOrDefaultAsync();
        if (existing != null)
        {
            var amount = existing.AmountSol > 0 ? existing.AmountSol : await _config.GetSubscriptionPriceSolAsync();
            return new PaymentQuote("ok", amount, existing.WalletPublicKey, existing.ExpiresAt, renewing, true, false, user.RNExpiresAt, AmountUsdc: existing.AmountUsdc);
        }

        // A person who came in with a referral code and has never paid gets the code's price for this first payment; it is
        // simply the amount, nothing says why.
        var baseSol = await _config.GetSubscriptionPriceSolAsync();
        var (price, referralCode) = await _referrals.PriceForAsync(chatId, baseSol);
        // The same address also takes USDC when a USD price is set: the USD price scaled by the discount exactly like the displayed
        // dollars (WithDisplayAsync), 2 decimals. No USD price = SOL only.
        decimal? amountUsdc = null;
        var cfgUsd = await _config.GetSubscriptionPriceUsdAsync();
        if (cfgUsd != null)
        {
            var scaled = Math.Round(baseSol > 0 ? cfgUsd.Value * price / baseSol : cfgUsd.Value, 2);
            if (scaled > 0) amountUsdc = scaled;
        }
        var keypair = GenerateSolanaKeypair();
        var pending = new PendingPayment
        {
            ChatId = chatId,
            WalletPublicKey = keypair.PublicKey,
            WalletPrivateKey = keypair.PrivateKey,
            AmountSol = price,
            AmountUsdc = amountUsdc,
            ReferralCode = referralCode,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddHours(1),
            IsConfirmed = false
        };
        _db.PendingPayments.Add(pending);
        await _db.SaveChangesAsync();
        return new PaymentQuote("ok", price, pending.WalletPublicKey, pending.ExpiresAt, renewing, false, false, user.RNExpiresAt, AmountUsdc: amountUsdc);
    }

    // The address a user is paying to right now, without creating one (what the website shows when it opens).
    public async Task<PaymentQuote?> GetOpenAsync(long chatId)
    {
        var open = await FindOpenAsync(chatId);
        return open == null ? null : await WithDisplayAsync(open);
    }

    private async Task<PaymentQuote?> FindOpenAsync(long chatId)
    {
        var existing = await _db.PendingPayments.AsNoTracking()
            .Where(p => p.ChatId == chatId && !p.IsConfirmed && p.ExpiresAt > DateTime.UtcNow)
            .OrderByDescending(p => p.CreatedAt)
            .FirstOrDefaultAsync();
        if (existing == null) return null;
        var amount = existing.AmountSol > 0 ? existing.AmountSol : await _config.GetSubscriptionPriceSolAsync();
        return new PaymentQuote("ok", amount, existing.WalletPublicKey, existing.ExpiresAt, false, true, false, null, AmountUsdc: existing.AmountUsdc);
    }

    public static (string PublicKey, string PrivateKey) GenerateSolanaKeypair()
    {
        var wallet = new Solnet.Wallet.Wallet(Solnet.Wallet.Bip39.WordCount.TwentyFour, Solnet.Wallet.Bip39.WordList.English);
        var account = wallet.Account;
        return (PublicKey: account.PublicKey.Key, PrivateKey: Convert.ToBase64String(account.PrivateKey.KeyBytes));
    }
}
