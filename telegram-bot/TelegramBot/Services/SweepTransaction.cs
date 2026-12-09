using Solnet.Programs;
using Solnet.Rpc.Builders;
using Solnet.Rpc.Models;
using Solnet.Wallet;

namespace TelegramBot.Services;

// Builds the one transaction that sweeps a payment wallet into the treasury. Pure: no network, no database.
//   fee payer = the gas wallet (signs), the payment wallet signs as the owner of the funds.
//   1. USDC (only when the wallet holds a USDC token account):
//        create the treasury's USDC associated token account if missing (idempotent, rent paid by the gas wallet),
//        TransferChecked every USDC token account's full balance to it (6 decimals),
//        CloseAccount every USDC token account, the rent going to the gas wallet.
//   2. SOL: transfer ALL lamports of the payment wallet to the treasury (the gas wallet pays the fee, nothing is left behind).
public static class SweepTransaction
{
    public const long FeeLamportsPerSignature = 5000;
    // The gas wallet must hold this much to run a sweep (2 signatures = 10,000 lamports, plus headroom for the wallet to stay rent exempt).
    public const long GasMinLamports = 3_000_000;
    // Rent of a token account (165 bytes): needed up front when the treasury's USDC account has to be created.
    public const long TokenAccountRentLamports = 2_039_280;

    private static readonly PublicKey UsdcMintKey = new(SolanaPayments.UsdcMint);

    public static PublicKey TreasuryUsdcAccount(PublicKey treasury) =>
        AssociatedTokenAccountProgram.DeriveAssociatedTokenAccount(treasury, UsdcMintKey);

    // "Create associated token account, idempotent" (instruction 1 of the associated token program): succeeds when it already exists.
    public static TransactionInstruction CreateAtaIdempotent(PublicKey payer, PublicKey owner, PublicKey mint)
    {
        var ata = AssociatedTokenAccountProgram.DeriveAssociatedTokenAccount(owner, mint);
        return new TransactionInstruction
        {
            ProgramId = AssociatedTokenAccountProgram.ProgramIdKey.KeyBytes,
            Keys = new List<AccountMeta>
            {
                AccountMeta.Writable(payer, true),
                AccountMeta.Writable(ata, false),
                AccountMeta.ReadOnly(owner, false),
                AccountMeta.ReadOnly(mint, false),
                AccountMeta.ReadOnly(SystemProgram.ProgramIdKey, false),
                AccountMeta.ReadOnly(TokenProgram.ProgramIdKey, false),
            },
            Data = new byte[] { 1 }
        };
    }

    public static List<TransactionInstruction> Instructions(PublicKey gas, PublicKey payer, PublicKey treasury,
        IReadOnlyList<SolanaPayments.TokenAccount> usdcAccounts, long lamports, bool closeTokenAccounts = true)
    {
        var ix = new List<TransactionInstruction>();
        if (usdcAccounts.Count > 0)
        {
            var treasuryAta = TreasuryUsdcAccount(treasury);
            if (usdcAccounts.Any(a => a.Raw > 0))
                ix.Add(CreateAtaIdempotent(gas, treasury, UsdcMintKey));
            foreach (var a in usdcAccounts)
            {
                var src = new PublicKey(a.Address);
                if (a.Raw > 0)
                    ix.Add(TokenProgram.TransferChecked(src, treasuryAta, a.Raw, SolanaPayments.UsdcDecimals, payer, UsdcMintKey, null));
                if (closeTokenAccounts)
                    ix.Add(TokenProgram.CloseAccount(src, gas, payer, TokenProgram.ProgramIdKey, null));
            }
        }
        if (lamports > 0)
            ix.Add(SystemProgram.Transfer(payer, treasury, (ulong)lamports));
        return ix;
    }

    // The signed, serialized transaction (signature order: gas wallet = fee payer, then the payment wallet).
    public static byte[] Build(Account gas, Account payer, PublicKey treasury, IReadOnlyList<SolanaPayments.TokenAccount> usdcAccounts, long lamports, string recentBlockhash, bool closeTokenAccounts = true)
    {
        var b = new TransactionBuilder().SetRecentBlockHash(recentBlockhash).SetFeePayer(gas.PublicKey);
        foreach (var i in Instructions(gas.PublicKey, payer.PublicKey, treasury, usdcAccounts, lamports, closeTokenAccounts)) b.AddInstruction(i);
        return b.Build(new List<Account> { gas, payer });
    }

    // Today's fallback when the gas wallet is empty: SOL only, the payment wallet pays its own fee and signs alone.
    public static byte[] BuildSelfPaidSol(Account payer, PublicKey treasury, long lamportsToSend, string recentBlockhash) =>
        new TransactionBuilder().SetRecentBlockHash(recentBlockhash).SetFeePayer(payer.PublicKey)
            .AddInstruction(SystemProgram.Transfer(payer.PublicKey, treasury, (ulong)lamportsToSend))
            .Build(payer);
}
