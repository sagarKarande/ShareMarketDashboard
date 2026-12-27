using ShareMarketApp.Models;

namespace ShareMarketApp.Services;

public static class IndicatorService
{
    public static List<decimal> Ema(IReadOnlyList<decimal> values, int period)
    {
        var result = new List<decimal>(values.Count);
        if (values.Count == 0) return result;
        var k = 2m / (period + 1m);
        decimal prev = values[0];
        result.Add(prev);
        for (int i = 1; i < values.Count; i++)
        {
            prev = values[i] * k + prev * (1m - k);
            result.Add(prev);
        }
        return result;
    }

    public static List<decimal?> Sma(IReadOnlyList<decimal> values, int period)
    {
        var result = new List<decimal?>(values.Count);
        decimal sum = 0m;
        for (int i = 0; i < values.Count; i++)
        {
            sum += values[i];
            if (i >= period) sum -= values[i - period];
            result.Add(i >= period - 1 ? sum / period : null);
        }
        return result;
    }

    public static List<decimal> Rsi(IReadOnlyList<decimal> closes, int period = 14)
    {
        var result = Enumerable.Repeat(50m, closes.Count).ToList();
        if (closes.Count <= period) return result;

        decimal avgGain = 0m, avgLoss = 0m;
        for (int i = 1; i <= period; i++)
        {
            var diff = closes[i] - closes[i - 1];
            if (diff > 0) avgGain += diff;
            else avgLoss += -diff;
        }
        avgGain /= period;
        avgLoss /= period;

        result[period] = avgLoss == 0 ? 100m : 100m - (100m / (1m + avgGain / avgLoss));

        for (int i = period + 1; i < closes.Count; i++)
        {
            var diff = closes[i] - closes[i - 1];
            var gain = diff > 0 ? diff : 0m;
            var loss = diff < 0 ? -diff : 0m;
            avgGain = (avgGain * (period - 1) + gain) / period;
            avgLoss = (avgLoss * (period - 1) + loss) / period;
            result[i] = avgLoss == 0 ? 100m : 100m - (100m / (1m + avgGain / avgLoss));
        }
        return result;
    }

    public static List<decimal> Atr(IReadOnlyList<Candle> candles, int period = 14)
    {
        var result = new List<decimal>(candles.Count);
        if (candles.Count == 0) return result;

        var trs = new List<decimal>(candles.Count) { candles[0].High - candles[0].Low };
        for (int i = 1; i < candles.Count; i++)
        {
            var prevClose = candles[i - 1].Close;
            var tr = Math.Max(candles[i].High - candles[i].Low,
                Math.Max(Math.Abs(candles[i].High - prevClose), Math.Abs(candles[i].Low - prevClose)));
            trs.Add(tr);
        }

        decimal atr = trs[0];
        result.Add(atr);
        for (int i = 1; i < trs.Count; i++)
        {
            atr = (atr * (period - 1) + trs[i]) / period;
            result.Add(atr);
        }
        return result;
    }

    public static (List<decimal> MacdLine, List<decimal> SignalLine, List<decimal> Histogram) Macd(IReadOnlyList<decimal> closes)
    {
        var ema12 = Ema(closes, 12);
        var ema26 = Ema(closes, 26);
        var macdLine = ema12.Zip(ema26, (a, b) => a - b).ToList();
        var signal = Ema(macdLine, 9);
        var hist = macdLine.Zip(signal, (m, s) => m - s).ToList();
        return (macdLine, signal, hist);
    }

    public static decimal LatestAdx(IReadOnlyList<Candle> candles, int period = 14)
    {
        if (candles.Count < period * 2) return 15m;
        var plusDm = new List<decimal> { 0m };
        var minusDm = new List<decimal> { 0m };
        var trs = new List<decimal> { candles[0].High - candles[0].Low };

        for (int i = 1; i < candles.Count; i++)
        {
            var up = candles[i].High - candles[i - 1].High;
            var down = candles[i - 1].Low - candles[i].Low;
            plusDm.Add(up > down && up > 0 ? up : 0m);
            minusDm.Add(down > up && down > 0 ? down : 0m);
            var pc = candles[i - 1].Close;
            trs.Add(Math.Max(candles[i].High - candles[i].Low, Math.Max(Math.Abs(candles[i].High - pc), Math.Abs(candles[i].Low - pc))));
        }

        var alpha = 1m / period;
        decimal sTr = trs[0], sPlus = plusDm[0], sMinus = minusDm[0];
        var dxs = new List<decimal>();
        for (int i = 1; i < candles.Count; i++)
        {
            sTr = alpha * trs[i] + (1 - alpha) * sTr;
            sPlus = alpha * plusDm[i] + (1 - alpha) * sPlus;
            sMinus = alpha * minusDm[i] + (1 - alpha) * sMinus;
            if (sTr <= 0) { dxs.Add(0m); continue; }
            var pdi = 100m * sPlus / sTr;
            var ndi = 100m * sMinus / sTr;
            var sum = pdi + ndi;
            dxs.Add(sum > 0 ? 100m * Math.Abs(pdi - ndi) / sum : 0m);
        }

        decimal adx = dxs[0];
        for (int i = 1; i < dxs.Count; i++)
            adx = alpha * dxs[i] + (1 - alpha) * adx;
        return Math.Round(adx, 2);
    }

    public static decimal SessionVwap(IReadOnlyList<Candle> dayCandles)
    {
        decimal cumVolPrice = 0m;
        long cumVol = 0;
        foreach (var c in dayCandles)
        {
            var typical = (c.High + c.Low + c.Close) / 3m;
            cumVolPrice += typical * c.Volume;
            cumVol += c.Volume;
        }
        return cumVol > 0 ? cumVolPrice / cumVol : (dayCandles.LastOrDefault()?.Close ?? 0m);
    }

    public static decimal RelativeVolume(
        IReadOnlyList<Candle> allCandles,
        DateOnly sessionDate,
        TimeSpan cutoffTime,
        int lookbackDays = 15)
    {
        // Single-pass time-of-day aligned volume aggregation (O(N), zero missing-bar drift)
        decimal todayVol = 0m;
        var priorVolByDay = new Dictionary<DateOnly, decimal>();
        for (int i = 0; i < allCandles.Count; i++)
        {
            var c = allCandles[i];
            if (c.TimestampIst.TimeOfDay > cutoffTime) continue;
            var d = DateOnly.FromDateTime(c.TimestampIst);
            if (d == sessionDate)
            {
                todayVol += c.Volume;
            }
            else if (d < sessionDate)
            {
                priorVolByDay[d] = priorVolByDay.TryGetValue(d, out var v) ? v + c.Volume : c.Volume;
            }
        }
        if (todayVol <= 0 || priorVolByDay.Count == 0) return 1.0m;

        var baseline = priorVolByDay
            .Where(kv => kv.Value > 0)
            .OrderByDescending(kv => kv.Key)
            .Take(lookbackDays)
            .Select(kv => kv.Value)
            .OrderBy(v => v)
            .ToList();
        if (baseline.Count == 0) return 1.0m;

        // Median avoids distortion from a single block-deal volume spike in the lookback window
        var mid = baseline.Count / 2;
        var med = baseline.Count % 2 == 1 ? baseline[mid] : (baseline[mid - 1] + baseline[mid]) / 2m;
        return med > 0 ? Math.Round(todayVol / med, 2) : 1.0m;
    }

    /// <summary>
    /// Detects bullish/bearish reversal candlestick patterns WITH prior-trend context
    /// to eliminate the noisy context-free hammers/stars found in the legacy script.
    /// </summary>
    public static (string? Bullish, string? Bearish) DetectCandlestickPattern(IReadOnlyList<Candle> candles)
    {
        if (candles.Count < 5) return (null, null);
        var c = candles[^1];
        var p = candles[^2];
        var p2 = candles[^3];

        static decimal Body(Candle x) => Math.Abs(x.Close - x.Open);
        static bool Bull(Candle x) => x.Close > x.Open;
        static bool Bear(Candle x) => x.Close < x.Open;
        static decimal UpperWick(Candle x) => x.High - Math.Max(x.Close, x.Open);
        static decimal LowerWick(Candle x) => Math.Min(x.Close, x.Open) - x.Low;

        // Simple prior-3-bar trend check
        var priorDown = candles[^2].Close < candles[^5].Close;
        var priorUp = candles[^2].Close > candles[^5].Close;

        string? bull = null, bear = null;
        if (priorDown && Bear(p) && Bull(c) && c.Open <= p.Close && c.Close >= p.Open && Body(c) > Body(p))
            bull = "Bullish Engulfing";
        else if (priorDown && Body(c) > 0 && LowerWick(c) >= 2m * Body(c) && UpperWick(c) <= 0.35m * Body(c))
            bull = "Hammer";
        else if (priorDown && Bear(p2) && Body(p2) > 0 && Body(p) < 0.5m * Body(p2) && Bull(c) && c.Close > (p2.Open + p2.Close) / 2m)
            bull = "Morning Star";

        if (priorUp && Bull(p) && Bear(c) && c.Open >= p.Close && c.Close <= p.Open && Body(c) > Body(p))
            bear = "Bearish Engulfing";
        else if (priorUp && Body(c) > 0 && UpperWick(c) >= 2m * Body(c) && LowerWick(c) <= 0.35m * Body(c))
            bear = "Shooting Star";
        else if (priorUp && Bull(p2) && Body(p2) > 0 && Body(p) < 0.5m * Body(p2) && Bear(c) && c.Close < (p2.Open + p2.Close) / 2m)
            bear = "Evening Star";

        return (bull, bear);
    }

    public static decimal Pct(decimal current, decimal reference) =>
        reference != 0 ? (current / reference - 1m) * 100m : 0m;
}
