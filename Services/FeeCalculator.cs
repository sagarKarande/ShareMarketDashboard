namespace ShareMarketApp.Services;

public sealed record ChargeBreakdown(decimal TotalFees, decimal Brokerage, decimal Stt, decimal ExchangeTxn, decimal Sebi, decimal StampDuty, decimal Gst);

public static class FeeCalculator
{
    /// <summary>
    /// Computes NSE Equity Intraday (MIS) statutory charges & brokerage.
    /// Correctly handles LONG (buy then sell) and SHORT (sell then buy).
    /// </summary>
    public static ChargeBreakdown CalculateIntradayCharges(decimal entryPrice, decimal exitPrice, int qty, string direction)
    {
        if (qty <= 0 || entryPrice <= 0 || exitPrice <= 0)
            return new ChargeBreakdown(0, 0, 0, 0, 0, 0, 0);

        decimal buyTurnover, sellTurnover;
        if (string.Equals(direction, "SHORT", StringComparison.OrdinalIgnoreCase))
        {
            sellTurnover = entryPrice * qty;
            buyTurnover = exitPrice * qty;
        }
        else
        {
            buyTurnover = entryPrice * qty;
            sellTurnover = exitPrice * qty;
        }

        var totalTurnover = buyTurnover + sellTurnover;

        // Typical discount broker intraday equity: min(₹20, 0.03%) per executed order
        var brokerage = Math.Min(20m, buyTurnover * 0.0003m) + Math.Min(20m, sellTurnover * 0.0003m);
        // STT on intraday equity: 0.025% on sell side only
        var stt = sellTurnover * 0.00025m;
        // NSE Exchange transaction charge: ~0.00307% (rounded conservatively to match prior scripts)
        var exchangeTxn = totalTurnover * 0.0000307m;
        // SEBI turnover fee: ₹10 per crore (0.0001%)
        var sebi = totalTurnover * 0.000001m;
        // Stamp duty: 0.003% on buy side only
        var stampDuty = buyTurnover * 0.00003m;
        // GST: 18% on brokerage + exchange txn + SEBI charges
        var gst = (brokerage + exchangeTxn + sebi) * 0.18m;

        var total = brokerage + stt + exchangeTxn + sebi + stampDuty + gst;
        return new ChargeBreakdown(
            Math.Round(total, 2),
            Math.Round(brokerage, 2),
            Math.Round(stt, 2),
            Math.Round(exchangeTxn, 2),
            Math.Round(sebi, 2),
            Math.Round(stampDuty, 2),
            Math.Round(gst, 2));
    }

    /// <summary>
    /// Computes fees for a single executed leg (entry or exit) so partial exits never double-count entry brokerage cap.
    /// </summary>
    public static decimal CalculateLegCharges(decimal price, int qty, bool isSellSide)
    {
        if (qty <= 0 || price <= 0) return 0m;
        var turnover = price * qty;
        var brokerage = Math.Min(20m, turnover * 0.0003m);
        var stt = isSellSide ? turnover * 0.00025m : 0m;
        var exchangeTxn = turnover * 0.0000307m;
        var sebi = turnover * 0.000001m;
        var stampDuty = isSellSide ? 0m : turnover * 0.00003m;
        var gst = (brokerage + exchangeTxn + sebi) * 0.18m;
        return Math.Round(brokerage + stt + exchangeTxn + sebi + stampDuty + gst, 2);
    }

    /// <summary>
    /// Fee- and slippage-adjusted breakeven price for moving a stop-loss after partial T1 booking.
    /// </summary>
    public static decimal BreakevenExitPrice(decimal entryPrice, string direction, int qty, decimal slippagePct)
    {
        if (entryPrice <= 0 || qty <= 0) return Math.Round(entryPrice, 2);
        var fees = CalculateIntradayCharges(entryPrice, entryPrice, qty, direction).TotalFees;
        var feePerShare = fees / qty;
        var slipMult = Math.Max(0m, slippagePct) / 100m;
        // Account for exit slippage plus round-trip fees on this leg
        var rawTarget = string.Equals(direction, "SHORT", StringComparison.OrdinalIgnoreCase)
            ? (entryPrice - feePerShare) / (1m + slipMult)
            : (entryPrice + feePerShare) / (1m - slipMult);
        return Math.Round(Math.Max(0.05m, rawTarget), 2);
    }

    public static decimal ApplyEntrySlippage(decimal rawPrice, string direction, decimal slippagePct)
    {
        if (slippagePct <= 0) return Math.Round(rawPrice, 2);
        var mult = slippagePct / 100m;
        // Long pays slightly higher, Short sells slightly lower
        var adjusted = string.Equals(direction, "SHORT", StringComparison.OrdinalIgnoreCase)
            ? rawPrice * (1m - mult)
            : rawPrice * (1m + mult);
        return Math.Round(Math.Max(0.05m, adjusted), 2);
    }

    public static decimal ApplyExitSlippage(decimal rawPrice, string direction, decimal slippagePct)
    {
        if (slippagePct <= 0) return Math.Round(rawPrice, 2);
        var mult = slippagePct / 100m;
        // Long sells slightly lower, Short buys back slightly higher
        var adjusted = string.Equals(direction, "SHORT", StringComparison.OrdinalIgnoreCase)
            ? rawPrice * (1m + mult)
            : rawPrice * (1m - mult);
        return Math.Round(Math.Max(0.05m, adjusted), 2);
    }
}
