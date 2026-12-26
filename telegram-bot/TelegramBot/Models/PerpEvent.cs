namespace TelegramBot.Models;

// One change of a perpetual futures position by a trader we read, on either platform (both sit on Hyperliquid). Written by PerpService
// after it merged the fills of one order into one line; the last row of a trader's market is also the state it starts from after a restart.
public class PerpEvent
{
    public int Id { get; set; }
    public Platform Platform { get; set; }
    public string Trader { get; set; } = string.Empty;
    public string Coin { get; set; } = string.Empty;     // the market's own name: "BTC", or "xyz:NVDA" for a stock market
    public string Kind { get; set; } = string.Empty;     // open | add | reduce | close | flip | liquidated | trending
    public string Side { get; set; } = string.Empty;     // long | short: the position's side (after a flip, the new one)
    public decimal? Leverage { get; set; }
    public double Price { get; set; }
    public double ChangeUsd { get; set; }                // what this order moved
    public double PositionUsd { get; set; }              // what is left after it
    public double PeakUsd { get; set; }                  // the most the position was worth since it was opened
    public double? PnlUsd { get; set; }                  // realized since it was opened (this row's order included)
    public double? PnlPct { get; set; }                  // on the margin, only when the leverage is known
    public DateTime? OpenedAt { get; set; }              // null: it was open before we saw it
    public DateTime At { get; set; }
    public DateTime ReceivedAt { get; set; }

    // Bookkeeping for a restart.
    public string OrderKey { get; set; } = string.Empty; // fills of one order can come in over minutes: more rows with the same key
    public bool IsBuy { get; set; }
    public double OrderSize { get; set; }                // the order's size so far, in coins
    public double OrderPnl { get; set; }
    public double Size { get; set; }                     // the position after it, in coins, negative = short
    public double ToldSize { get; set; }                 // the position's size the last alert spoke of
    public DateTime? ToldAt { get; set; }
    public int TraderCount { get; set; }                 // trending rows only
    public bool Alerted { get; set; }
}
