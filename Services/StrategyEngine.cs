using ShareMarketApp.Data;
using ShareMarketApp.Models;

namespace ShareMarketApp.Services;

public sealed class StrategyEngine
{
    public sealed record SymbolFeatures(
        string Symbol,
        DateOnly TradeDate,
        decimal PrevClose,
        decimal Open,
        decimal CurrentPrice,
        decimal GapPct,
        decimal DayChangePct,
        decimal FromOpenPct,
        decimal M5Pct,
        decimal M15Pct,
        decimal M30Pct,
        decimal Rvol,
        decimal Vwap,
        decimal VwapDistPct,
        decimal OrbHigh,
        decimal OrbLow,
        decimal OrbRangePct,
        bool OrbComplete,
        decimal Ema9,
        decimal Ema20,
        decimal Ema50,
        decimal Atr,
        decimal AtrPct,
        decimal Rsi9,
        decimal Rsi14,
        string? BullPattern,
        string? BearPattern,
        int DayBarCount,
        decimal OrbRvol = 1.0m,
        decimal OrbClose = 0m,
        bool IsNr4 = false,
        bool IsNr7 = false,
        bool IsInsideDay = false,
        decimal PrevDayHigh = 0m,
        decimal PrevDayLow = 0m,
        decimal DailyAtr14 = 0m);

    public SymbolFeatures? ComputeFeatures(string symbol, IReadOnlyList<Candle> candles5m, int orbMinutes, DateOnly? targetDate = null)
    {
        if (candles5m.Count < 45) return null;

        var tradeDate = targetDate ?? DateOnly.FromDateTime(candles5m[^1].TimestampIst);
        var scoped = candles5m.Where(c => DateOnly.FromDateTime(c.TimestampIst) <= tradeDate).ToList();
        var todayBars = scoped.Where(c => DateOnly.FromDateTime(c.TimestampIst) == tradeDate).ToList();
        var priorBars = scoped.Where(c => DateOnly.FromDateTime(c.TimestampIst) < tradeDate).ToList();

        if (todayBars.Count < 3 || priorBars.Count < 30) return null;

        var closes = scoped.Select(c => c.Close).ToList();
        var ema9List = IndicatorService.Ema(closes, 9);
        var ema20List = IndicatorService.Ema(closes, 20);
        var ema50List = IndicatorService.Ema(closes, 50);
        var atrList = IndicatorService.Atr(scoped, 14);
        var rsi9List = IndicatorService.Rsi(closes, 9);
        var rsi14List = IndicatorService.Rsi(closes, 14);

        var p = todayBars[^1].Close;
        var op = todayBars[0].Open;
        var prev = priorBars[^1].Close;
        if (p <= 0 || prev <= 0) return null;

        var orbBarCount = Math.Clamp(orbMinutes / 5, 2, 12);
        var orbSlice = todayBars.Take(Math.Min(orbBarCount, todayBars.Count)).ToList();
        var orbHigh = orbSlice.Max(c => c.High);
        var orbLow = orbSlice.Min(c => c.Low);
        var orbRangePct = IndicatorService.Pct(orbHigh, orbLow);
        var orbComplete = todayBars.Count > orbBarCount;

        var vwap = IndicatorService.SessionVwap(todayBars);
        var vwapDist = IndicatorService.Pct(p, vwap);
        var cutoffTime = todayBars[^1].TimestampIst.TimeOfDay;
        var rvol = IndicatorService.RelativeVolume(scoped, tradeDate, cutoffTime, 15);
        var orbEndTime = new TimeSpan(9, 15, 0).Add(TimeSpan.FromMinutes(Math.Clamp(orbMinutes, 5, 60)));
        var orbRvol = IndicatorService.OpeningRangeRelativeVolume(scoped, tradeDate, orbEndTime, 14);
        var orbClose = orbSlice[^1].Close;
        var priorDaily = IndicatorService.DailyBarsFromIntraday(priorBars);
        var dailyCtx = IndicatorService.ComputeDailyContext(priorDaily);
        var atr = atrList[^1];
        var atrPct = p > 0 ? (atr / p) * 100m : 0m;
        var (bullPat, bearPat) = IndicatorService.DetectCandlestickPattern(todayBars);

        return new SymbolFeatures(
            symbol,
            tradeDate,
            prev,
            op,
            p,
            Math.Round(IndicatorService.Pct(op, prev), 2),
            Math.Round(IndicatorService.Pct(p, prev), 2),
            Math.Round(IndicatorService.Pct(p, op), 2),
            todayBars.Count >= 2 ? Math.Round(IndicatorService.Pct(p, todayBars[^2].Close), 2) : 0m,
            todayBars.Count >= 4 ? Math.Round(IndicatorService.Pct(p, todayBars[^4].Close), 2) : 0m,
            todayBars.Count >= 7 ? Math.Round(IndicatorService.Pct(p, todayBars[^7].Close), 2) : 0m,
            rvol,
            Math.Round(vwap, 2),
            Math.Round(vwapDist, 2),
            Math.Round(orbHigh, 2),
            Math.Round(orbLow, 2),
            Math.Round(orbRangePct, 2),
            orbComplete,
            Math.Round(ema9List[^1], 2),
            Math.Round(ema20List[^1], 2),
            Math.Round(ema50List[^1], 2),
            Math.Round(atr, 2),
            Math.Round(atrPct, 2),
            Math.Round(rsi9List[^1], 1),
            Math.Round(rsi14List[^1], 1),
            bullPat,
            bearPat,
            todayBars.Count,
            orbRvol,
            Math.Round(orbClose, 2),
            dailyCtx.IsNr4,
            dailyCtx.IsNr7,
            dailyCtx.IsInsideDay,
            dailyCtx.PrevDayHigh,
            dailyCtx.PrevDayLow,
            dailyCtx.DailyAtr14);
    }

    public List<ScanSignal> EvaluateIntradayStrategies(
        long scanRunId,
        IReadOnlyList<SymbolFeatures> features,
        decimal niftyChangePct,
        AppSettings settings,
        IReadOnlyDictionary<string, decimal>? strategyWeights = null)
    {
        var nowIst = DatabaseService.NowIst().ToString("yyyy-MM-dd HH:mm:ss");
        var allSignals = new List<ScanSignal>();
        var active = new HashSet<string>(settings.ActiveStrategies, StringComparer.OrdinalIgnoreCase);

        if (active.Contains(StrategyNames.UnifiedPro))
            allSignals.AddRange(RunUnifiedPro(scanRunId, nowIst, features, niftyChangePct, settings));
        if (active.Contains(StrategyNames.ChatGptV2))
            allSignals.AddRange(RunChatGptV2(scanRunId, nowIst, features, settings));
        if (active.Contains(StrategyNames.ClaudeTop5))
            allSignals.AddRange(RunClaudeTop5(scanRunId, nowIst, features, settings));
        if (active.Contains(StrategyNames.OrbVwapPro))
            allSignals.AddRange(RunOrbVwapPro(scanRunId, nowIst, features, settings));
        if (active.Contains(StrategyNames.OrbSipCrabel))
            allSignals.AddRange(RunOrbSipCrabel(scanRunId, nowIst, features, niftyChangePct, settings));

        if (active.Contains(StrategyNames.AdaptiveBrain))
        {
            // Gather broader internal votes (up to 5 per base strategy) so consensus can see true agreement
            var voteSettings = new AppSettings
            {
                TotalCapital = settings.TotalCapital,
                RiskPerTradePct = settings.RiskPerTradePct,
                MaxAllocationPct = settings.MaxAllocationPct,
                IntradayLeverage = settings.IntradayLeverage,
                MaxOpenPositionsPerStrategy = 5,
                OrbMinutes = settings.OrbMinutes,
                MinRvol = settings.MinRvol,
                MinOrbRangePct = settings.MinOrbRangePct,
                MaxOrbRangePct = settings.MaxOrbRangePct,
                AllowLong = settings.AllowLong,
                AllowShort = settings.AllowShort
            };
            var votes = new List<ScanSignal>();
            votes.AddRange(RunUnifiedPro(scanRunId, nowIst, features, niftyChangePct, voteSettings));
            votes.AddRange(RunChatGptV2(scanRunId, nowIst, features, voteSettings));
            votes.AddRange(RunClaudeTop5(scanRunId, nowIst, features, voteSettings));
            votes.AddRange(RunOrbVwapPro(scanRunId, nowIst, features, voteSettings));
            allSignals.AddRange(RunAdaptiveBrain(scanRunId, nowIst, features, votes, strategyWeights, settings));
        }

        return allSignals;
    }

    /// <summary>
    /// Rule-based Meta-Controller (Consensus voting + walk-forward past-performance weighting + conflict veto).
    /// Zero look-ahead: weights strictly come from past closed trades supplied by the caller.
    /// </summary>
    private List<ScanSignal> RunAdaptiveBrain(
        long runId,
        string nowIst,
        IReadOnlyList<SymbolFeatures> features,
        IReadOnlyList<ScanSignal> baseVotes,
        IReadOnlyDictionary<string, decimal>? strategyWeights,
        AppSettings s)
    {
        var fMap = features.ToDictionary(f => f.Symbol, StringComparer.OrdinalIgnoreCase);
        decimal GetW(string strat) =>
            strategyWeights != null && strategyWeights.TryGetValue(strat, out var w) ? Math.Clamp(w, 0.2m, 2.0m) : 1.0m;

        var candidates = new List<ScanSignal>();
        foreach (var grp in baseVotes.GroupBy(v => v.Symbol, StringComparer.OrdinalIgnoreCase))
        {
            if (!fMap.TryGetValue(grp.Key, out var f) || !f.OrbComplete) continue;
            var arr = grp.ToList();
            decimal longScore = arr.Where(v => v.Direction == "LONG").Sum(v => GetW(v.Strategy) * (0.5m + v.Score / 100m));
            decimal shortScore = arr.Where(v => v.Direction == "SHORT").Sum(v => GetW(v.Strategy) * (0.5m + v.Score / 100m));

            // Veto conflicting directions across strategies
            if (longScore > 0m && shortScore > 0m) continue;

            bool isLong = longScore > shortScore;
            if ((isLong && !s.AllowLong) || (!isLong && !s.AllowShort)) continue;

            bool hasOrb = arr.Any(v => v.Strategy == StrategyNames.OrbVwapPro);
            if (arr.Count < 2 && !hasOrb) continue;

            string dir = isLong ? "LONG" : "SHORT";
            decimal orbMid = (f.OrbHigh + f.OrbLow) / 2m;
            decimal trigger = isLong
                ? Math.Round(Math.Max(f.OrbHigh * 1.0005m, f.CurrentPrice * 1.0005m), 2)
                : Math.Round(Math.Min(f.OrbLow * 0.9995m, f.CurrentPrice * 0.9995m), 2);
            decimal slRaw = isLong ? Math.Min(orbMid, f.Vwap) : Math.Max(orbMid, f.Vwap);
            decimal riskDist = Math.Clamp(Math.Abs(trigger - slRaw), trigger * 0.0125m, trigger * 0.025m);
            decimal sl = isLong ? Math.Round(trigger - riskDist, 2) : Math.Round(trigger + riskDist, 2);
            decimal t1 = isLong ? Math.Round(trigger + 2.5m * riskDist, 2) : Math.Round(Math.Max(0.05m, trigger - 2.5m * riskDist), 2);

            decimal rawW = isLong ? longScore : shortScore;
            decimal normScore = Math.Clamp(Math.Round(rawW * 22m, 2), 0m, 100m);
            var (qty, alloc) = SizePosition(s, trigger, riskDist, equalSplit: false);
            var voters = string.Join("+", arr.Select(v => v.Strategy switch
            {
                StrategyNames.OrbVwapPro => $"ORB({GetW(v.Strategy):F1}x)",
                StrategyNames.UnifiedPro => $"UNI({GetW(v.Strategy):F1}x)",
                StrategyNames.ChatGptV2 => $"GPT({GetW(v.Strategy):F1}x)",
                StrategyNames.ClaudeTop5 => $"CLD({GetW(v.Strategy):F1}x)",
                _ => v.Strategy
            }));
            candidates.Add(NewSignal(runId, nowIst, StrategyNames.AdaptiveBrain, f, dir, normScore,
                $"CONSENSUS_{arr.Count}", trigger, sl, t1, t1, 0m, qty, alloc,
                $"Votes {arr.Count}: {voters} | SL>=1.25% | 2.5R/EOD"));
        }

        return candidates.OrderByDescending(c => c.Score).ThenByDescending(c => c.Rvol).Take(s.MaxOpenPositionsPerStrategy).ToList();
    }

    private List<ScanSignal> RunUnifiedPro(long runId, string nowIst, IReadOnlyList<SymbolFeatures> items, decimal niftyChg, AppSettings s)
    {
        var candidates = new List<ScanSignal>();
        foreach (var f in items)
        {
            if (!f.OrbComplete) continue;
            var isLong = f.CurrentPrice >= f.Vwap && f.Ema9 >= f.Ema20;
            var isShort = f.CurrentPrice < f.Vwap && f.Ema9 < f.Ema20;

            // Evaluate best allowed side
            if (isLong && s.AllowLong)
            {
                var sig = BuildUnifiedSignal(runId, nowIst, f, "LONG", niftyChg, s);
                if (sig != null) candidates.Add(sig);
            }
            else if (isShort && s.AllowShort)
            {
                var sig = BuildUnifiedSignal(runId, nowIst, f, "SHORT", niftyChg, s);
                if (sig != null) candidates.Add(sig);
            }
        }

        // Prioritize fresh breakouts with strong RVOL; never force CHASE_AVOID or low-quality fallbacks
        var eligible = candidates.Where(c => c.EntryQuality != "CHASE_AVOID" && c.Score >= 55).ToList();
        return eligible
            .OrderByDescending(c => c.Score)
            .ThenByDescending(c => c.Rvol)
            .Take(s.MaxOpenPositionsPerStrategy)
            .ToList();
    }

    private ScanSignal? BuildUnifiedSignal(long runId, string nowIst, SymbolFeatures f, string dir, decimal niftyChg, AppSettings s)
    {
        bool isLong = dir == "LONG";
        var reasons = new List<string>();
        decimal breakoutDist = isLong
            ? IndicatorService.Pct(f.CurrentPrice, f.OrbHigh)
            : IndicatorService.Pct(f.OrbLow, f.CurrentPrice);
        decimal vwapDistDir = isLong ? f.VwapDistPct : -f.VwapDistPct;
        decimal moveFromOpen = isLong ? f.FromOpenPct : -f.FromOpenPct;
        decimal m5 = isLong ? f.M5Pct : -f.M5Pct;
        decimal m15 = isLong ? f.M15Pct : -f.M15Pct;
        decimal m30 = isLong ? f.M30Pct : -f.M30Pct;

        bool trendFull = isLong ? (f.Ema9 > f.Ema20 && f.Ema20 > f.Ema50) : (f.Ema9 < f.Ema20 && f.Ema20 < f.Ema50);
        bool freshBreakout = breakoutDist >= 0m && breakoutDist <= 1.25m;
        bool chased = breakoutDist > 1.25m || vwapDistDir > 2.2m;

        decimal mom = Math.Clamp(50m + m15 * 11m + m30 * 5m + m5 * 4m, 0m, 100m);
        decimal vol = f.Rvol >= 3m ? 100m : f.Rvol >= 2m ? 88m : f.Rvol >= 1.5m ? 74m : f.Rvol >= s.MinRvol ? 58m : 25m;
        decimal trend = trendFull ? 100m : 55m;
        decimal brk = freshBreakout ? 100m : (breakoutDist >= 0 ? 70m : (breakoutDist >= -0.35m ? 55m : 30m));
        decimal riskScore = f.AtrPct <= 1.4m ? 100m : f.AtrPct <= 2.3m ? 75m : 45m;
        decimal regimeBonus = (isLong && niftyChg > 0.15m) || (!isLong && niftyChg < -0.15m) ? 8m : 0m;
        decimal candleBonus = (isLong && f.BullPattern != null) || (!isLong && f.BearPattern != null) ? 6m : 0m;

        decimal orbWidthPenalty = (f.OrbRangePct < s.MinOrbRangePct || f.OrbRangePct > s.MaxOrbRangePct) ? 10m : 0m;
        decimal chasePen = Math.Max(0m, vwapDistDir - 1.8m) * 6m + Math.Max(0m, breakoutDist - 1.25m) * 7m + Math.Max(0m, moveFromOpen - 6.5m) * 3m;

        decimal score = Math.Clamp(0.24m * mom + 0.22m * vol + 0.16m * trend + 0.22m * brk + 0.08m * riskScore + 0.08m * 60m + regimeBonus + candleBonus - chasePen - orbWidthPenalty, 0m, 100m);

        if (freshBreakout) reasons.Add(isLong ? "Fresh ORB breakout" : "Fresh ORB breakdown");
        if (f.Rvol >= 1.5m) reasons.Add($"RVOL {f.Rvol:F2}x");
        if (trendFull) reasons.Add(isLong ? "EMA 9>20>50 aligned" : "EMA 9<20<50 aligned");
        reasons.Add(isLong ? $"Above VWAP (+{f.VwapDistPct:F2}%)" : $"Below VWAP ({f.VwapDistPct:F2}%)");
        if (regimeBonus > 0) reasons.Add("With Nifty regime");
        if (isLong && f.BullPattern != null) reasons.Add(f.BullPattern);
        if (!isLong && f.BearPattern != null) reasons.Add(f.BearPattern);
        if (orbWidthPenalty > 0) reasons.Add($"ORB width {f.OrbRangePct:F2}% (outside sweet spot)");

        string quality = chased ? "CHASE_AVOID" : (freshBreakout ? "FRESH_BREAKOUT" : "WAIT_BREAKOUT");
        // Friction-safe SL floor: keep round-trip cost (~0.21%) <= ~17% of 1R
        decimal trigger = isLong ? Math.Round(Math.Max(f.OrbHigh, f.CurrentPrice * 1.0005m), 2) : Math.Round(Math.Min(f.OrbLow, f.CurrentPrice * 0.9995m), 2);
        decimal minRisk = Math.Max(f.Atr * 1.25m, trigger * 0.0125m);
        decimal sl = isLong ? Math.Round(Math.Max(0.05m, trigger - minRisk), 2) : Math.Round(trigger + minRisk, 2);
        decimal riskPerShare = Math.Abs(trigger - sl);
        if (riskPerShare <= 0) return null;
        decimal t1 = isLong ? Math.Round(trigger + riskPerShare * 2.5m, 2) : Math.Round(Math.Max(0.05m, trigger - riskPerShare * 2.5m), 2);
        decimal t2 = t1;

        var (qty, alloc) = SizePosition(s, trigger, riskPerShare, equalSplit: false);
        return NewSignal(runId, nowIst, StrategyNames.UnifiedPro, f, dir, Math.Round(score, 2), quality, trigger, sl, t1, t2, Math.Round(chasePen, 2), qty, alloc, string.Join(" | ", reasons));
    }

    private List<ScanSignal> RunChatGptV2(long runId, string nowIst, IReadOnlyList<SymbolFeatures> items, AppSettings s)
    {
        var list = new List<ScanSignal>();
        foreach (var f in items)
        {
            if (!f.OrbComplete) continue;
            string? dir = f.CurrentPrice >= f.Vwap && s.AllowLong ? "LONG"
                : f.CurrentPrice < f.Vwap && s.AllowShort ? "SHORT" : null;
            if (dir == null) continue;
            bool isLong = dir == "LONG";

            decimal brk = isLong ? IndicatorService.Pct(f.CurrentPrice, f.OrbHigh) : IndicatorService.Pct(f.OrbLow, f.CurrentPrice);
            decimal vdist = isLong ? f.VwapDistPct : -f.VwapDistPct;
            decimal fromOpen = isLong ? f.FromOpenPct : -f.FromOpenPct;
            decimal mom = Math.Clamp(50m + (isLong ? 1 : -1) * (f.M15Pct * 12m + f.M30Pct * 5m + f.M5Pct * 4m), 0m, 100m);
            decimal vol = f.Rvol >= 3m ? 100m : f.Rvol >= 2m ? 88m : f.Rvol >= 1.5m ? 72m : f.Rvol >= 1.2m ? 55m : 25m;
            bool trendFull = isLong ? (f.Ema9 > f.Ema20 && f.Ema20 > f.Ema50) : (f.Ema9 < f.Ema20 && f.Ema20 < f.Ema50);
            decimal tr = trendFull ? 100m : ((isLong ? f.Ema9 > f.Ema20 : f.Ema9 < f.Ema20) ? 45m : 20m);
            bool fresh = brk >= 0m && brk <= 1.25m;
            decimal br = fresh ? 100m : (brk >= 0 ? 72m : 45m);
            decimal riskScore = f.AtrPct < 1.5m ? 100m : f.AtrPct < 2.5m ? 75m : 45m;
            decimal chasePen = Math.Max(0m, vdist - 2m) * 6m + Math.Max(0m, brk - 1.25m) * 7m + Math.Max(0m, fromOpen - 7m) * 3m;
            decimal score = Math.Clamp(0.25m * mom + 0.20m * vol + 0.15m * tr + 0.20m * br + 0.10m * riskScore + 0.10m * 60m - chasePen, 0m, 100m);

            string quality = brk > 1.25m ? "CHASE_AVOID" : (brk >= 0 ? "FRESH_BREAKOUT" : "WAIT_BREAKOUT");
            if (quality == "CHASE_AVOID" || f.Rvol < s.MinRvol) continue;

            decimal trigger = isLong ? Math.Round(Math.Max(f.OrbHigh, f.CurrentPrice * 1.001m), 2) : Math.Round(Math.Min(f.OrbLow, f.CurrentPrice * 0.999m), 2);
            // Friction-safe SL floor: keep round-trip cost (~0.21%) <= ~17% of 1R
            decimal riskDist = Math.Max(f.Atr, trigger * 0.0125m);
            decimal sl = isLong ? Math.Round(Math.Max(0.05m, trigger - riskDist), 2) : Math.Round(trigger + riskDist, 2);
            decimal t1 = isLong ? Math.Round(trigger + 2.0m * riskDist, 2) : Math.Round(Math.Max(0.05m, trigger - 2.0m * riskDist), 2);
            var (qty, alloc) = SizePosition(s, trigger, riskDist, equalSplit: false);

            list.Add(NewSignal(runId, nowIst, StrategyNames.ChatGptV2, f, dir, Math.Round(score, 2), quality, trigger, sl, t1, t1, Math.Round(chasePen, 2), qty, alloc,
                $"{quality} | RVOL {f.Rvol:F2}x | Target 2.0R | ChasePen {chasePen:F1}"));
        }

        return list.OrderByDescending(x => x.Score).ThenByDescending(x => x.Rvol).Take(s.MaxOpenPositionsPerStrategy).ToList();
    }

    private List<ScanSignal> RunClaudeTop5(long runId, string nowIst, IReadOnlyList<SymbolFeatures> items, AppSettings s)
    {
        var list = new List<ScanSignal>();
        foreach (var f in items)
        {
            if (!f.OrbComplete) continue;
            string? dir = f.CurrentPrice > f.Vwap && s.AllowLong ? "LONG"
                : f.CurrentPrice < f.Vwap && s.AllowShort ? "SHORT" : null;
            if (dir == null) continue;
            bool isLong = dir == "LONG";

            int score = 0;
            var reasons = new List<string>();
            if (isLong ? f.CurrentPrice > f.Vwap : f.CurrentPrice < f.Vwap) { score += 20; reasons.Add(isLong ? "Above VWAP" : "Below VWAP"); }
            if (f.Rvol >= 1.5m) { score += 20; reasons.Add($"RVOL {f.Rvol:F2}x"); }
            if (isLong ? (f.CurrentPrice > f.OrbHigh && f.OrbComplete) : (f.CurrentPrice < f.OrbLow && f.OrbComplete)) { score += 20; reasons.Add("ORB break"); }
            if (isLong ? f.Ema9 > f.Ema20 : f.Ema9 < f.Ema20) { score += 20; reasons.Add("EMA 9/20"); }
            if (isLong ? f.GapPct > 0.3m : f.GapPct < -0.3m) { score += 10; reasons.Add($"Gap {f.GapPct:+0.0;-0.0}%"); }
            if (isLong ? (f.Rsi9 >= 50m && f.Rsi9 <= 75m) : (f.Rsi9 >= 25m && f.Rsi9 <= 50m)) { score += 10; reasons.Add($"RSI9 {f.Rsi9:F1}"); }

            if (score < 60) continue;

            decimal trigger = isLong ? Math.Round(f.CurrentPrice * 1.002m, 2) : Math.Round(f.CurrentPrice * 0.998m, 2);
            decimal fallbackFloor = Math.Max(0.3m * f.Atr, trigger * 0.004m);
            decimal sl = isLong ? Math.Round(Math.Min(f.OrbLow, trigger - fallbackFloor), 2) : Math.Round(Math.Max(f.OrbHigh, trigger + fallbackFloor), 2);
            decimal riskDist = Math.Abs(trigger - sl);
            if (riskDist <= 0) continue;
            decimal t1 = isLong ? Math.Round(trigger + riskDist, 2) : Math.Round(Math.Max(0.05m, trigger - riskDist), 2);
            decimal t2 = isLong ? Math.Round(trigger + 2.5m * riskDist, 2) : Math.Round(Math.Max(0.05m, trigger - 2.5m * riskDist), 2);
            var (qty, alloc) = SizePosition(s, trigger, riskDist, equalSplit: true);

            // Fix legacy tie-breaking issue using RVOL and intraday momentum
            list.Add(NewSignal(runId, nowIst, StrategyNames.ClaudeTop5, f, dir, score, "EQUAL_WEIGHT_ORB", trigger, sl, t1, t2, 0m, qty, alloc, string.Join(" | ", reasons)));
        }

        return list.OrderByDescending(x => x.Score).ThenByDescending(x => x.Rvol).ThenByDescending(x => Math.Abs(x.OrbHigh - x.OrbLow)).Take(s.MaxOpenPositionsPerStrategy).ToList();
    }

    private List<ScanSignal> RunOrbVwapPro(long runId, string nowIst, IReadOnlyList<SymbolFeatures> items, AppSettings s)
    {
        var list = new List<ScanSignal>();
        foreach (var f in items)
        {
            if (!f.OrbComplete) continue;
            // Research-backed sweet spot: ignore too-narrow or too-wide opening ranges
            if (f.OrbRangePct < s.MinOrbRangePct || f.OrbRangePct > s.MaxOrbRangePct) continue;
            if (f.Rvol < s.MinRvol) continue;

            bool longSetup = s.AllowLong && f.CurrentPrice > f.Vwap && f.CurrentPrice >= f.OrbHigh * 0.999m && f.CurrentPrice <= f.OrbHigh * 1.015m;
            bool shortSetup = s.AllowShort && f.CurrentPrice < f.Vwap && f.CurrentPrice <= f.OrbLow * 1.001m && f.CurrentPrice >= f.OrbLow * 0.985m;
            if (!longSetup && !shortSetup) continue;

            string dir = longSetup ? "LONG" : "SHORT";
            bool isLong = dir == "LONG";
            decimal orbMid = (f.OrbHigh + f.OrbLow) / 2m;
            // Honest stop-entry trigger: NEVER better than current market price when already broken out
            decimal trigger = isLong
                ? Math.Round(Math.Max(f.OrbHigh * 1.0005m, f.CurrentPrice * 1.0005m), 2)
                : Math.Round(Math.Min(f.OrbLow * 0.9995m, f.CurrentPrice * 0.9995m), 2);
            // Hybrid SL: midpoint of ORB or behind VWAP, friction-safe floor (1.25%–2.5%)
            decimal slRaw = isLong ? Math.Min(orbMid, f.Vwap) : Math.Max(orbMid, f.Vwap);
            decimal riskDist = Math.Clamp(Math.Abs(trigger - slRaw), trigger * 0.0125m, trigger * 0.025m);
            decimal sl = isLong ? Math.Round(trigger - riskDist, 2) : Math.Round(trigger + riskDist, 2);
            // Ride cleanly to 2.5R or 15:15 EOD square-off (avoids premature partial-exit chop)
            decimal t1 = isLong ? Math.Round(trigger + 2.5m * riskDist, 2) : Math.Round(Math.Max(0.05m, trigger - 2.5m * riskDist), 2);
            decimal t2 = t1;

            decimal score = Math.Clamp(60m + (f.Rvol - 1m) * 18m + (f.OrbRangePct <= 1.8m ? 10m : 0m) +
                ((isLong && f.BullPattern != null) || (!isLong && f.BearPattern != null) ? 8m : 0m), 0m, 100m);

            var (qty, alloc) = SizePosition(s, trigger, riskDist, equalSplit: false);
            list.Add(NewSignal(runId, nowIst, StrategyNames.OrbVwapPro, f, dir, Math.Round(score, 2), "ORB_VWAP_ALIGNED", trigger, sl, t1, t2, 0m, qty, alloc,
                $"{s.OrbMinutes}m ORB ({f.OrbRangePct:F2}%) | VWAP side | RVOL {f.Rvol:F2}x | SL>=1.25% | 2.5R/EOD"));
        }

        return list.OrderByDescending(x => x.Score).ThenByDescending(x => x.Rvol).Take(s.MaxOpenPositionsPerStrategy).ToList();
    }

    /// <summary>
    /// Challenger strategy synthesizing:
    /// 1. Zarattini, Aziz &amp; Barbon (2024): "Stocks in Play" — Opening-window RVOL + Opening-range candle direction.
    /// 2. Toby Crabel (1990): NR4 / NR7 / Inside-Day volatility contraction + PDH/PDL breakout confluence.
    /// 3. Broad-index regime guard (^NSEI) to avoid fighting strong NIFTY 50 beta trends.
    /// Runs head-to-head against ORB_VWAP_PRO in forward paper trading &amp; backtests.
    /// </summary>
    private List<ScanSignal> RunOrbSipCrabel(long runId, string nowIst, IReadOnlyList<SymbolFeatures> items, decimal niftyChg, AppSettings s)
    {
        var list = new List<ScanSignal>();
        foreach (var f in items)
        {
            if (!f.OrbComplete) continue;
            if (f.OrbRangePct < s.MinOrbRangePct || f.OrbRangePct > s.MaxOrbRangePct) continue;

            // Opening-window Relative Volume ("Stocks in Play" institutional flow)
            if (f.OrbRvol < 1.15m) continue;

            // Zarattini et al. (2024): direction strictly follows the opening auction candle
            bool orbBullish = f.OrbClose > f.Open;
            bool orbBearish = f.OrbClose < f.Open;

            bool longSetup = s.AllowLong && orbBullish && niftyChg >= -0.50m &&
                f.CurrentPrice > f.Vwap && f.CurrentPrice >= f.OrbHigh * 0.999m && f.CurrentPrice <= f.OrbHigh * 1.015m;
            bool shortSetup = s.AllowShort && orbBearish && niftyChg <= 0.50m &&
                f.CurrentPrice < f.Vwap && f.CurrentPrice <= f.OrbLow * 1.001m && f.CurrentPrice >= f.OrbLow * 0.985m;
            if (!longSetup && !shortSetup) continue;

            string dir = longSetup ? "LONG" : "SHORT";
            bool isLong = dir == "LONG";

            // Honest stop-entry trigger (never better than current market price)
            decimal trigger = isLong
                ? Math.Round(Math.Max(f.OrbHigh * 1.0005m, f.CurrentPrice * 1.0005m), 2)
                : Math.Round(Math.Min(f.OrbLow * 0.9995m, f.CurrentPrice * 0.9995m), 2);

            // Volatility-calibrated stop using Daily ATR (25%) with friction-safe 1.25%-2.5% band
            decimal atrRef = f.DailyAtr14 > 0m ? f.DailyAtr14 * 0.25m : f.Atr * 1.25m;
            decimal riskDist = Math.Clamp(atrRef, trigger * 0.0125m, trigger * 0.025m);
            decimal sl = isLong ? Math.Round(trigger - riskDist, 2) : Math.Round(trigger + riskDist, 2);
            decimal t1 = isLong ? Math.Round(trigger + 2.5m * riskDist, 2) : Math.Round(Math.Max(0.05m, trigger - 2.5m * riskDist), 2);

            // Score: OrbRvol primary + Crabel contraction + PDH/PDL + NIFTY regime alignment
            decimal score = 52m + Math.Min(28m, (f.OrbRvol - 1m) * 16m);
            var tags = new List<string> { $"OrbRVOL {f.OrbRvol:F2}x", orbBullish ? "Bull ORB" : "Bear ORB" };
            if (f.IsNr7) { score += 12m; tags.Add("NR7"); }
            else if (f.IsNr4) { score += 7m; tags.Add("NR4"); }
            if (f.IsInsideDay) { score += 6m; tags.Add("InsideDay"); }
            if (isLong && f.PrevDayHigh > 0m && f.CurrentPrice >= f.PrevDayHigh) { score += 8m; tags.Add(">PDH"); }
            if (!isLong && f.PrevDayLow > 0m && f.CurrentPrice <= f.PrevDayLow) { score += 8m; tags.Add("<PDL"); }
            if ((isLong && niftyChg > 0.15m) || (!isLong && niftyChg < -0.15m)) { score += 6m; tags.Add("WithNifty"); }
            tags.Add("2.5R/EOD");

            var (qty, alloc) = SizePosition(s, trigger, riskDist, equalSplit: false);
            string quality = f.IsNr7 ? "SIP_NR7" : (f.IsNr4 ? "SIP_NR4" : "STOCKS_IN_PLAY");
            list.Add(NewSignal(runId, nowIst, StrategyNames.OrbSipCrabel, f, dir, Math.Clamp(Math.Round(score, 2), 0m, 100m),
                quality, trigger, sl, t1, t1, 0m, qty, alloc, string.Join(" | ", tags)));
        }

        return list.OrderByDescending(x => x.Score).ThenByDescending(x => x.Rvol).Take(s.MaxOpenPositionsPerStrategy).ToList();
    }

    public List<ScanSignal> EvaluateSwingSignals(long runId, IReadOnlyList<StockBarSet> barSets, IReadOnlyList<Candle> niftyDaily)
    {
        var nowIst = DatabaseService.NowIst().ToString("yyyy-MM-dd HH:mm:ss");
        var tradeDate = DatabaseService.NowIst().ToString("yyyy-MM-dd");
        var results = new List<ScanSignal>();

        decimal n1m = niftyDaily.Count > 22 ? IndicatorService.Pct(niftyDaily[^1].Close, niftyDaily[^22].Close) : 0m;
        decimal n3m = niftyDaily.Count > 64 ? IndicatorService.Pct(niftyDaily[^1].Close, niftyDaily[^64].Close) : 0m;

        foreach (var bs in barSets)
        {
            var d = bs.CandlesDaily;
            if (d.Count < 210) continue;
            var closes = d.Select(c => c.Close).ToList();
            var price = closes[^1];
            var sma50 = IndicatorService.Sma(closes, 50);
            var sma200 = IndicatorService.Sma(closes, 200);
            if (sma50[^1] == null || sma200[^1] == null) continue;

            var rsi14 = IndicatorService.Rsi(closes, 14)[^1];
            var (macdLine, sigLine, hist) = IndicatorService.Macd(closes);
            var adx14 = IndicatorService.LatestAdx(d, 14);
            var atr14 = IndicatorService.Atr(d, 14)[^1];
            var avgVol20 = d.Skip(Math.Max(0, d.Count - 21)).Take(20).Average(c => (decimal)c.Volume);
            var volRatio = avgVol20 > 0 ? d[^1].Volume / avgVol20 : 1m;
            var high52 = closes.TakeLast(252).Max();
            var s1m = d.Count > 22 ? IndicatorService.Pct(price, closes[^22]) : 0m;
            var s3m = d.Count > 64 ? IndicatorService.Pct(price, closes[^64]) : 0m;

            int score = 0;
            var reasons = new List<string>();
            if (price > sma50[^1] && sma50[^1] > sma200[^1]) { score += 15; reasons.Add("Price>50>200DMA"); }
            if (sma50[^1] > sma200[^1] && d.Count > 220 && sma50[^21] <= sma200[^21]) { score += 10; reasons.Add("Golden Cross"); }
            if (macdLine[^1] > sigLine[^1] && hist[^1] > hist[^2]) { score += 12; reasons.Add("MACD Bullish"); }
            if (rsi14 >= 40m && rsi14 <= 65m) { score += 12; reasons.Add($"RSI {rsi14:F1}"); }
            if (adx14 > 20m) { score += 12; reasons.Add($"ADX {adx14:F1}"); }
            if (volRatio >= 1.5m) { score += 13; reasons.Add($"Vol {volRatio:F2}x"); }
            if (s1m > n1m && s3m > n3m) { score += 16; reasons.Add("Outperforms Nifty 1M/3M"); }
            if (high52 > 0 && price >= 0.85m * high52) { score += 10; reasons.Add("Near 52W High"); }

            if (score < 45) continue;

            results.Add(new ScanSignal
            {
                ScanRunId = runId,
                TradeDate = tradeDate,
                SignalTimeIst = nowIst,
                Strategy = StrategyNames.LongTermSwing,
                Symbol = bs.Symbol,
                Direction = "LONG",
                Score = score,
                EntryQuality = score >= 75 ? "STRONG_SWING" : "WATCHLIST",
                CurrentPrice = price,
                TriggerPrice = price,
                StopLoss = Math.Round(price - 1.5m * atr14, 2),
                Target1 = Math.Round(price + 3.0m * atr14, 2),
                Target2 = Math.Round(price + 4.5m * atr14, 2),
                Rvol = Math.Round(volRatio, 2),
                Vwap = price,
                VwapDistPct = 0,
                OrbHigh = high52,
                OrbLow = Math.Round(sma50[^1]!.Value, 2),
                Atr = Math.Round(atr14, 2),
                AtrPct = Math.Round(price > 0 ? atr14 / price * 100m : 0m, 2),
                Rsi = Math.Round(rsi14, 1),
                EmaTrend = price > sma50[^1] && sma50[^1] > sma200[^1] ? "UP" : "MIXED",
                ChasePenalty = 0,
                SuggestedQty = 0,
                Allocation = 0,
                Status = "WATCHLIST",
                Reasons = string.Join(" | ", reasons),
                IsSwing = true,
                Pct1M = Math.Round(s1m, 2),
                Pct3M = Math.Round(s3m, 2)
            });
        }

        return results.OrderByDescending(r => r.Score).ThenByDescending(r => r.Pct3M ?? 0m).Take(25).ToList();
    }

    private static (int Qty, decimal Alloc) SizePosition(AppSettings s, decimal entryPrice, decimal riskPerShare, bool equalSplit)
    {
        if (entryPrice <= 0 || s.TotalCapital <= 0) return (0, 0m);
        decimal lev = Math.Clamp(s.IntradayLeverage, 1.0m, 5.0m);
        decimal slotCap = s.TotalCapital * (s.MaxAllocationPct / 100m) * lev;
        decimal maxRiskRs = s.TotalCapital * (s.RiskPerTradePct / 100m);
        int qtyByRisk = riskPerShare > 0 ? (int)Math.Floor(maxRiskRs / riskPerShare) : 0;

        if (equalSplit)
        {
            decimal eqCap = (s.TotalCapital / Math.Max(1, s.MaxOpenPositionsPerStrategy)) * lev;
            int eqQty = (int)Math.Floor(eqCap / entryPrice);
            // Guardrail: when MIS leverage (>1x) is enabled, never bypass the per-trade risk cap.
            if (lev > 1.0m && qtyByRisk > 0)
                eqQty = Math.Min(eqQty, qtyByRisk);
            eqQty = Math.Max(0, eqQty);
            return (eqQty, Math.Round(eqQty * entryPrice, 2));
        }

        int qtyByCap = (int)Math.Floor(slotCap / entryPrice);
        int qty = Math.Max(0, Math.Min(qtyByRisk, qtyByCap));
        return (qty, Math.Round(qty * entryPrice, 2));
    }

    private static ScanSignal NewSignal(
        long runId, string nowIst, string strategy, SymbolFeatures f, string dir, decimal score,
        string quality, decimal trigger, decimal sl, decimal t1, decimal t2, decimal chasePen,
        int qty, decimal alloc, string reasons) => new()
    {
        ScanRunId = runId,
        TradeDate = f.TradeDate.ToString("yyyy-MM-dd"),
        SignalTimeIst = nowIst,
        Strategy = strategy,
        Symbol = f.Symbol,
        Direction = dir,
        Score = score,
        EntryQuality = quality,
        CurrentPrice = f.CurrentPrice,
        TriggerPrice = trigger,
        StopLoss = sl,
        Target1 = t1,
        Target2 = t2,
        Rvol = f.Rvol,
        Vwap = f.Vwap,
        VwapDistPct = f.VwapDistPct,
        OrbHigh = f.OrbHigh,
        OrbLow = f.OrbLow,
        Atr = f.Atr,
        AtrPct = f.AtrPct,
        Rsi = f.Rsi9,
        EmaTrend = f.Ema9 > f.Ema20 && f.Ema20 > f.Ema50 ? "STRONG_UP"
            : f.Ema9 > f.Ema20 ? "UP"
            : f.Ema9 < f.Ema20 && f.Ema20 < f.Ema50 ? "STRONG_DOWN" : "DOWN",
        ChasePenalty = chasePen,
        SuggestedQty = qty,
        Allocation = alloc,
        Status = qty > 0 ? "PENDING" : "SKIPPED",
        Reasons = reasons,
        IsSwing = false
    };
}
