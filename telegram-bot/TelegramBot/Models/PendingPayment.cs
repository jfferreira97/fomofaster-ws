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
}
