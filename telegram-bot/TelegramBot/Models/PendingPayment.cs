namespace TelegramBot.Models;

public class PendingPayment
{
    public int Id { get; set; }
    public long ChatId { get; set; }
    public string WalletPublicKey { get; set; } = string.Empty;
    public string WalletPrivateKey { get; set; } = string.Empty;
    public decimal AmountSol { get; set; } = 0.2m;
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public bool IsConfirmed { get; set; }
    public DateTime? ConfirmedAt { get; set; }

    // The referral code whose first-month price this address was created at (AmountSol already carries it). Null = full price.
    public string? ReferralCode { get; set; }

    // SOL/USD when the payment was confirmed (filled later from past prices when the fetch failed). Null = not known yet.
    public decimal? SolPriceUsd { get; set; }

    // USDC (Solana, 6 decimals) this address accepts as an alternative to AmountSol. Null = SOL only (old rows, or no USD price set).
    public decimal? AmountUsdc { get; set; }

    // What actually paid it: "SOL" or "USDC", and how much of that currency. Null while unpaid and for rows confirmed before USDC existed (those were SOL).
    public string? PaidCurrency { get; set; }
    public decimal? PaidAmount { get; set; }

    // When the dashboard sweep moved the funds to the treasury, and that transaction's signature.
    public DateTime? SweptAt { get; set; }
    public string? SweepSignature { get; set; }
}
