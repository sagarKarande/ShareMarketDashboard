using System.Collections.Concurrent;
using System.Diagnostics;
using ShareMarketApp.Data;
using ShareMarketApp.Models;

namespace ShareMarketApp.Services;

public sealed class BacktestEngine
{
    private readonly DatabaseService _db;
    private readonly MarketDataService _marketData;
    private readonly UniverseService _universe;
    private readonly StrategyEngine _strategy;
    private readonly ILogger<BacktestEngine> _log;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public bool IsRunning { get; private set; }
    public int ProgressDone { get; private set; }
    public int ProgressTotal { get; private set; }
    public string StatusMessage { get; private set; } = "Idle";

    public BacktestEngine(
        DatabaseService db,
        MarketDataService marketData,
        UniverseService universe,
        StrategyEngine strategy,
        ILogger<BacktestEngine> log)
    {
        _db = db;
        _marketData = marketData;
        _universe = universe;
        _strategy = strategy;
        _log = log;
    }

    public async Task<object> RunBacktestAsync(
        int tradingDays = 22,
        string? universeMode = null,
        string signalTime = "10:15",
        bool multiScan = false,
        CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        var sw = Stopwatch.StartNew();
        IsRunning = true;
        try
        {
            tradingDays = Math.Clamp(tradingDays, 3, 45);
            var settings = await _db.GetSettingsAsync();
            var mode = string.IsNullOrWhiteSpace(universeMode) ? settings.UniverseMode : universeMode.ToUpperInvariant();
            var symbols = await _universe.GetSymbolsAsync(mode, ct);
            var cutoff = TimeSpan.TryParse(signalTime, out var parsed) ? parsed : new TimeSpan(10, 15, 0);
            var entryCutoff = TimeSpan.TryParse(settings.EntryCutoffTime, out var ec) ? ec : new TimeSpan(11, 30, 0);
            var sqOffTime = TimeSpan.TryParse(settings.SquareOffTime, out var sq) ? sq : new TimeSpan(15, 15, 0);
            var effectiveEntryCutoff = entryCutoff > cutoff ? entryCutoff : cutoff;
            var orbEnd = new TimeSpan(9, 15, 0).Add(TimeSpan.FromMinutes(settings.OrbMinutes));

            ProgressDone = 0;
            ProgressTotal = symbols.Count;
            StatusMessage = $"Downloading 60d 5m candles: 0/{symbols.Count} ({mode})…";

            // Fetch Nifty 50 60d 5m bars for regime per day
            var niftyBars = await _marketData.GetCandlesAsync("^NSEI", "5m", "60d", ct);
            var niftyByDay = niftyBars
                .GroupBy(c => DateOnly.FromDateTime(c.TimestampIst))
                .OrderBy(g => g.Key)
                .ToDictionary(g => g.Key, g => g.OrderBy(c => c.TimestampIst).ToList());

            // Download 60d 5m candles once per symbol in controlled parallelism
            var barMap = new ConcurrentDictionary<string, List<Candle>>(StringComparer.OrdinalIgnoreCase);
            int fetchedCount = 0;
            using (var sem = new SemaphoreSlim(symbols.Count > 100 ? 12 : 8))
            {
                var tasks = symbols.Select(async sym =>
                {
                    await sem.WaitAsync(ct);
                    try
                    {
                        var bars = await _marketData.GetCandlesAsync(sym, "5m", "60d", ct);
                        if (bars.Count >= 120) barMap[sym] = bars;
                    }
                    catch { /* ignore individual symbol failure */ }
                    finally
                    {
                        var d = Interlocked.Increment(ref fetchedCount);
                        ProgressDone = d;
                        if (d % 20 == 0 || d == symbols.Count)
                            StatusMessage = $"Downloading 60d 5m candles: {d}/{symbols.Count} ({mode})…";
                        sem.Release();
                    }
                });
                await Task.WhenAll(tasks);
            }

            if (barMap.IsEmpty)
            {
                StatusMessage = "No 60d 5m candle data returned from Yahoo Finance.";
                return new { ok = false, message = StatusMessage };
            }

            // Determine all available NSE trading days (need >= 3 prior sessions for indicator warmup)
            var allDates = barMap.Values
                .SelectMany(list => list.Select(c => DateOnly.FromDateTime(c.TimestampIst)))
                .Distinct()
                .OrderBy(d => d)
                .ToList();

            if (allDates.Count <= 3)
            {
                StatusMessage = "Insufficient historical trading days returned.";
                return new { ok = false, message = StatusMessage };
            }

            var testDates = allDates.Skip(Math.Max(3, allDates.Count - tradingDays)).ToList();

            // Pre-index each symbol's candles by date for fast O(1) slice lookups
            var symbolDayIndex = new Dictionary<string, Dictionary<DateOnly, List<Candle>>>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in barMap)
            {
                symbolDayIndex[kv.Key] = kv.Value
                    .GroupBy(c => DateOnly.FromDateTime(c.TimestampIst))
                    .ToDictionary(g => g.Key, g => g.OrderBy(c => c.TimestampIst).ToList());
            }

            var allTrades = new List<BacktestTrade>();
            // Strictly walk-forward rolling trade history per base strategy for ADAPTIVE_BRAIN weights
            var rollingHist = StrategyNames.BaseIntradayStrategies.ToDictionary(
                s => s, _ => new Queue<decimal>(), StringComparer.OrdinalIgnoreCase);
            Dictionary<string, decimal> CurrentWeights()
            {
                var w = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in rollingHist)
                {
                    if (kv.Value.Count < 6) w[kv.Key] = 1.0m;
                    else w[kv.Key] = Math.Clamp(1.0m + kv.Value.Average() / 500m, 0.2m, 2.0m);
                }
                return w;
            }
            int dayIdx = 0;

            foreach (var day in testDates)
            {
                dayIdx++;
                StatusMessage = $"Simulating day {dayIdx}/{testDates.Count}: {day:yyyy-MM-dd}…";

                if (multiScan)
                {
                    // Full-day candle-by-candle replay: scan every 5m bar from ORB completion through EntryCutoffTime
                    var scanTimes = symbolDayIndex.Values
                        .Where(d => d.ContainsKey(day))
                        .SelectMany(d => d[day].Select(b => b.TimestampIst.TimeOfDay))
                        .Where(t => t >= orbEnd && t <= entryCutoff)
                        .Distinct()
                        .OrderBy(t => t)
                        .ToList();

                    var takenByStrat = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
                    var countByStrat = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    var prevNiftyKey = niftyByDay.Keys.Where(k => k < day).DefaultIfEmpty().Max();
                    var prevNiftyClose = (prevNiftyKey != default && niftyByDay.TryGetValue(prevNiftyKey, out var nPrevList) && nPrevList.Count > 0)
                        ? nPrevList[^1].Close : 0m;

                    foreach (var tScan in scanTimes)
                    {
                        decimal nChg = 0m;
                        if (prevNiftyClose > 0 && niftyByDay.TryGetValue(day, out var nToday))
                        {
                            var nAt = nToday.LastOrDefault(c => c.TimestampIst.TimeOfDay <= tScan);
                            if (nAt != null) nChg = Math.Round(IndicatorService.Pct(nAt.Close, prevNiftyClose), 2);
                        }

                        var features = new List<StrategyEngine.SymbolFeatures>();
                        foreach (var kv in symbolDayIndex)
                        {
                            if (!kv.Value.TryGetValue(day, out var todayBars)) continue;
                            var upTo = todayBars.Where(c => c.TimestampIst.TimeOfDay <= tScan).ToList();
                            if (upTo.Count < 4) continue;
                            var priorDays = kv.Value.Keys.Where(d => d < day).OrderByDescending(d => d).Take(15).OrderBy(d => d);
                            var scoped = new List<Candle>(15 * 75 + upTo.Count);
                            foreach (var pd in priorDays) scoped.AddRange(kv.Value[pd]);
                            scoped.AddRange(upTo);
                            var f = _strategy.ComputeFeatures(kv.Key, scoped, settings.OrbMinutes, day);
                            if (f != null) features.Add(f);
                        }
                        if (features.Count == 0) continue;

                        var daySignals = _strategy.EvaluateIntradayStrategies(0, features, nChg, settings, CurrentWeights());
                        foreach (var sig in daySignals.Where(s => s.SuggestedQty > 0))
                        {
                            if (!takenByStrat.TryGetValue(sig.Strategy, out var taken))
                                takenByStrat[sig.Strategy] = taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            if (taken.Contains(sig.Symbol)) continue;
                            countByStrat.TryGetValue(sig.Strategy, out var takenCount);
                            if (takenCount >= settings.MaxOpenPositionsPerStrategy) continue;

                            if (!symbolDayIndex.TryGetValue(sig.Symbol, out var sDays) || !sDays.TryGetValue(day, out var dayBars))
                                continue;
                            var afterBars = dayBars.Where(c => c.TimestampIst.TimeOfDay > tScan).ToList();
                            if (afterBars.Count == 0) continue;

                            taken.Add(sig.Symbol);
                            countByStrat[sig.Strategy] = takenCount + 1;
                            var bt = SimulateSingle(sig, afterBars, entryCutoff, sqOffTime, settings);
                            allTrades.Add(bt);
                            if (bt.Status.StartsWith("CLOSED_", StringComparison.Ordinal) && rollingHist.TryGetValue(bt.Strategy, out var mq))
                            {
                                mq.Enqueue(bt.NetPnl);
                                while (mq.Count > 20) mq.Dequeue();
                            }
                        }
                    }
                    continue;
                }

                // Single-scan mode at signalTime (zero look-ahead)
                decimal nChgSingle = 0m;
                if (niftyByDay.TryGetValue(day, out var nTodaySingle))
                {
                    var prevDayKey = niftyByDay.Keys.Where(k => k < day).DefaultIfEmpty().Max();
                    if (prevDayKey != default && niftyByDay.TryGetValue(prevDayKey, out var nPrev) && nPrev.Count > 0)
                    {
                        var nAtCutoff = nTodaySingle.LastOrDefault(c => c.TimestampIst.TimeOfDay <= cutoff);
                        if (nAtCutoff != null) nChgSingle = Math.Round(IndicatorService.Pct(nAtCutoff.Close, nPrev[^1].Close), 2);
                    }
                }

                var featuresSingle = new List<StrategyEngine.SymbolFeatures>();
                foreach (var kv in symbolDayIndex)
                {
                    if (!kv.Value.TryGetValue(day, out var todayBars)) continue;
                    var upToCutoff = todayBars.Where(c => c.TimestampIst.TimeOfDay <= cutoff).ToList();
                    if (upToCutoff.Count < 3) continue;

                    // Keep only last 15 prior days + today's bars up to cutoff for speed & zero look-ahead
                    var priorDays = kv.Value.Keys.Where(d => d < day).OrderByDescending(d => d).Take(15).OrderBy(d => d);
                    var scoped = new List<Candle>(15 * 75 + upToCutoff.Count);
                    foreach (var pd in priorDays) scoped.AddRange(kv.Value[pd]);
                    scoped.AddRange(upToCutoff);

                    var f = _strategy.ComputeFeatures(kv.Key, scoped, settings.OrbMinutes, day);
                    if (f != null) featuresSingle.Add(f);
                }

                if (featuresSingle.Count == 0) continue;

                var signalsSingle = _strategy.EvaluateIntradayStrategies(0, featuresSingle, nChgSingle, settings, CurrentWeights());
                var dayResults = new List<BacktestTrade>();
                foreach (var sig in signalsSingle.Where(s => s.SuggestedQty > 0))
                {
                    if (!symbolDayIndex.TryGetValue(sig.Symbol, out var sDays) || !sDays.TryGetValue(day, out var dayBars))
                        continue;

                    var afterBars = dayBars.Where(c => c.TimestampIst.TimeOfDay > cutoff).ToList();
                    if (afterBars.Count == 0) continue;

                    var bt = SimulateSingle(sig, afterBars, effectiveEntryCutoff, sqOffTime, settings);
                    allTrades.Add(bt);
                    dayResults.Add(bt);
                }
                // Update walk-forward weights strictly AFTER day closes (zero look-ahead)
                foreach (var tr in dayResults.Where(t => t.Status.StartsWith("CLOSED_", StringComparison.Ordinal)))
                {
                    if (rollingHist.TryGetValue(tr.Strategy, out var q))
                    {
                        q.Enqueue(tr.NetPnl);
                        while (q.Count > 20) q.Dequeue();
                    }
                }
            }

            sw.Stop();
            var closed = allTrades.Where(t => t.Status.StartsWith("CLOSED_", StringComparison.Ordinal)).ToList();
            var run = new BacktestRun
            {
                CreatedAtIst = DatabaseService.NowIst().ToString("yyyy-MM-dd HH:mm:ss"),
                DaysRequested = tradingDays,
                TradingDaysTested = testDates.Count,
                StartDate = testDates.First().ToString("yyyy-MM-dd"),
                EndDate = testDates.Last().ToString("yyyy-MM-dd"),
                UniverseMode = mode,
                SymbolsScanned = barMap.Count,
                SignalTimeIst = multiScan ? $"{orbEnd:hh\\:mm}-{entryCutoff:hh\\:mm}*" : signalTime,
                Capital = settings.TotalCapital,
                IncludeCharges = settings.IncludeCharges,
                SlippagePct = settings.SlippagePct,
                TotalTrades = allTrades.Count,
                TotalNetPnl = Math.Round(closed.Sum(t => t.NetPnl), 2),
                DurationMs = sw.ElapsedMilliseconds,
                Notes = multiScan
                    ? $"MULTI-SCAN ({orbEnd:hh\\:mm}–{entryCutoff:hh\\:mm}), Lev {settings.IntradayLeverage:0.#}x (risk {settings.RiskPerTradePct:0.#}%). Honest gap-through fills, fee-adjusted BE, Net=Gross-Fees-Slip."
                    : $"SINGLE-SCAN ({signalTime}, cutoff {effectiveEntryCutoff:hh\\:mm}), Lev {settings.IntradayLeverage:0.#}x (risk {settings.RiskPerTradePct:0.#}%). Gap-through fills, entry-bar SL check, fee-adjusted BE, Net=Gross-Fees-Slip."
            };

            var runId = await _db.InsertBacktestRunAsync(run, allTrades);
            StatusMessage = $"Done! Backtested {testDates.Count} days ({barMap.Count} symbols) → {allTrades.Count} trades in {sw.ElapsedMilliseconds / 1000.0:F1}s";
            _log.LogInformation("{Msg}", StatusMessage);

            var detail = await GetRunDetailAsync(runId);
            return new { ok = true, runId, message = StatusMessage, detail };
        }
        finally
        {
            IsRunning = false;
            _lock.Release();
        }
    }

    public async Task<object?> GetRunDetailAsync(long runId)
    {
        var run = await _db.GetBacktestRunByIdAsync(runId);
        if (run == null) return null;
        var trades = await _db.GetBacktestTradesAsync(runId);
        var summaries = BuildSummaries(trades, run.Capital, run.TradingDaysTested);
        return new { run, strategySummaries = summaries, trades };
    }

    private static List<BacktestStrategySummary> BuildSummaries(List<BacktestTrade> trades, decimal capital, int tradingDays)
    {
        var strats = StrategyNames.IntradayStrategies
            .Concat(trades.Select(t => t.Strategy))
            .Distinct()
            .ToList();

        var result = new List<BacktestStrategySummary>();
        foreach (var strat in strats)
        {
            var g = trades.Where(t => t.Strategy == strat).ToList();
            var closed = g.Where(t => t.Status.StartsWith("CLOSED_", StringComparison.Ordinal)).ToList();
            var wins = closed.Count(t => t.NetPnl > 0);
            var losses = closed.Count(t => t.NetPnl <= 0);
            var sumWin = closed.Where(t => t.NetPnl > 0).Sum(t => t.NetPnl);
            var sumLoss = Math.Abs(closed.Where(t => t.NetPnl < 0).Sum(t => t.NetPnl));
            var net = Math.Round(closed.Sum(t => t.NetPnl), 2);

            // Build daily equity curve + Max Drawdown
            var eq = new List<DailyPnlPoint>();
            decimal cum = 0m, peak = 0m, maxDd = 0m;
            foreach (var dayGroup in closed.GroupBy(t => t.TradeDate).OrderBy(x => x.Key))
            {
                var dNet = Math.Round(dayGroup.Sum(t => t.NetPnl), 2);
                cum = Math.Round(cum + dNet, 2);
                if (cum > peak) peak = cum;
                var dd = peak - cum;
                if (dd > maxDd) maxDd = dd;

                eq.Add(new DailyPnlPoint
                {
                    TradeDate = dayGroup.Key,
                    Trades = dayGroup.Count(),
                    Wins = dayGroup.Count(t => t.NetPnl > 0),
                    Losses = dayGroup.Count(t => t.NetPnl <= 0),
                    GrossPnl = Math.Round(dayGroup.Sum(t => t.GrossPnl), 2),
                    Fees = Math.Round(dayGroup.Sum(t => t.Fees), 2),
                    NetPnl = dNet,
                    CumulativeNetPnl = cum
                });
            }

            result.Add(new BacktestStrategySummary
            {
                Strategy = strat,
                DisplayName = StrategyNames.DisplayName(strat),
                TradingDays = tradingDays,
                TotalTrades = g.Count,
                ClosedTrades = closed.Count,
                ExpiredTrades = g.Count(t => t.Status == "EXPIRED"),
                LongTrades = closed.Count(t => t.Direction == "LONG"),
                ShortTrades = closed.Count(t => t.Direction == "SHORT"),
                Wins = wins,
                Losses = losses,
                WinRatePct = closed.Count > 0 ? Math.Round(wins * 100m / closed.Count, 1) : 0m,
                GrossPnl = Math.Round(closed.Sum(t => t.GrossPnl), 2),
                TotalFees = Math.Round(closed.Sum(t => t.Fees), 2),
                TotalSlippage = Math.Round(closed.Sum(t => t.SlippageCost), 2),
                NetPnl = net,
                RoiPct = capital > 0 ? Math.Round(net * 100m / capital, 2) : 0m,
                ProfitFactor = sumLoss > 0 ? Math.Round(sumWin / sumLoss, 2) : (sumWin > 0 ? 99.9m : 0m),
                AvgR = closed.Count > 0 ? Math.Round(closed.Average(t => t.RMultiple), 2) : 0m,
                Expectancy = closed.Count > 0 ? Math.Round(closed.Average(t => t.NetPnl), 2) : 0m,
                MaxDrawdownRs = Math.Round(maxDd, 2),
                EquityCurve = eq
            });
        }
        return result.OrderByDescending(s => s.NetPnl).ToList();
    }

    private static BacktestTrade SimulateSingle(ScanSignal sig, List<Candle> bars, TimeSpan entryCutoffTime, TimeSpan sqOffTime, AppSettings settings)
    {
        bool isLong = sig.Direction == "LONG";
        var slipPct = settings.IncludeCharges ? settings.SlippagePct : 0m;
        var exitModel = sig.Strategy == StrategyNames.ClaudeTop5 ? "PARTIAL_CHANDELIER" : "FIXED_TARGET";

        var bt = new BacktestTrade
        {
            TradeDate = sig.TradeDate,
            Strategy = sig.Strategy,
            Symbol = sig.Symbol,
            Direction = sig.Direction,
            Status = "EXPIRED",
            TriggerPrice = sig.TriggerPrice,
            SignalPrice = sig.CurrentPrice,
            StopLoss = sig.StopLoss,
            Target1 = sig.Target1,
            Rvol = sig.Rvol,
            Score = sig.Score,
            InitialQty = sig.SuggestedQty
        };

        int entryIdx = -1;
        decimal rawEntry = 0m;
        decimal entryFill = 0m;
        for (int i = 0; i < bars.Count; i++)
        {
            var b = bars[i];
            var tod = b.TimestampIst.TimeOfDay;
            if (tod > entryCutoffTime || tod >= sqOffTime) break;
            bool hit = isLong ? b.High >= sig.TriggerPrice : b.Low <= sig.TriggerPrice;
            if (hit)
            {
                // Realistic stop-market fill: if bar opened/gapped past trigger, fill at bar.Open
                rawEntry = isLong ? Math.Max(sig.TriggerPrice, b.Open) : Math.Min(sig.TriggerPrice, b.Open);
                entryFill = FeeCalculator.ApplyEntrySlippage(rawEntry, sig.Direction, slipPct);
                bt.EntryPrice = entryFill;
                bt.EntryTimeIst = b.TimestampIst.ToString("yyyy-MM-dd HH:mm:ss");
                bt.Status = "OPEN";
                entryIdx = i;
                break;
            }
        }

        if (entryIdx < 0)
        {
            bt.ExitReason = $"Trigger not hit before {entryCutoffTime:hh\\:mm}";
            return bt;
        }

        decimal currentSl = sig.StopLoss;
        decimal extreme = rawEntry;
        int remainingQty = sig.SuggestedQty;
        bool partialBooked = false;
        bool entryFeeCharged = false;
        decimal gross = 0m, fees = 0m, slip = settings.IncludeCharges ? Math.Abs(entryFill - rawEntry) * sig.SuggestedQty : 0m;

        void ChargeEntryFeeOnce()
        {
            if (entryFeeCharged || !settings.IncludeCharges) return;
            fees += FeeCalculator.CalculateLegCharges(entryFill, sig.SuggestedQty, isSellSide: !isLong);
            entryFeeCharged = true;
        }

        void CloseLeg(decimal rawExit, int qty, string ts, string status, string reason)
        {
            ChargeEntryFeeOnce();
            var fill = FeeCalculator.ApplyExitSlippage(rawExit, sig.Direction, slipPct);
            gross += (isLong ? rawExit - rawEntry : rawEntry - rawExit) * qty;
            if (settings.IncludeCharges)
            {
                fees += FeeCalculator.CalculateLegCharges(fill, qty, isSellSide: isLong);
                slip += Math.Abs(rawExit - fill) * qty;
            }
            bt.GrossPnl = Math.Round(gross, 2);
            bt.Fees = Math.Round(fees, 2);
            bt.SlippageCost = Math.Round(slip, 2);
            bt.NetPnl = Math.Round(gross - fees - slip, 2);
            bt.ExitPrice = fill;
            bt.ExitTimeIst = ts;
            bt.Status = status;
            bt.ExitReason = reason;
            var riskTotal = Math.Abs(rawEntry - sig.StopLoss) * sig.SuggestedQty;
            bt.RMultiple = riskTotal > 0 ? Math.Round(bt.NetPnl / riskTotal, 2) : 0m;
        }

        // Conservative entry-bar check: if the entry bar itself also breaches SL, exit immediately
        {
            var eb = bars[entryIdx];
            bool hitSlOnEntry = isLong ? eb.Low <= currentSl : eb.High >= currentSl;
            if (hitSlOnEntry)
            {
                CloseLeg(currentSl, remainingQty, eb.TimestampIst.ToString("yyyy-MM-dd HH:mm:ss"), "CLOSED_SL", "Stop-Loss hit (entry bar)");
                return bt;
            }
            extreme = isLong ? Math.Max(extreme, eb.High) : Math.Min(extreme, eb.Low);
        }

        for (int i = entryIdx + 1; i < bars.Count; i++)
        {
            var b = bars[i];
            var ts = b.TimestampIst.ToString("yyyy-MM-dd HH:mm:ss");
            if (b.TimestampIst.TimeOfDay >= sqOffTime)
            {
                CloseLeg(b.Close, remainingQty, ts, "CLOSED_EOD", $"Auto Square-Off ({settings.SquareOffTime})");
                return bt;
            }

            if (!partialBooked)
            {
                bool hitSl = isLong ? b.Low <= currentSl : b.High >= currentSl;
                bool hitT1 = isLong ? b.High >= sig.Target1 : b.Low <= sig.Target1;
                if (hitSl)
                {
                    // Realistic SL gap fill: if bar opened past SL, fill at bar.Open
                    var rawSlExit = isLong ? Math.Min(currentSl, b.Open) : Math.Max(currentSl, b.Open);
                    CloseLeg(rawSlExit, remainingQty, ts, "CLOSED_SL", "Stop-Loss hit");
                    return bt;
                }
                if (hitT1)
                {
                    if (exitModel == "FIXED_TARGET" || sig.SuggestedQty <= 1)
                    {
                        var rawT1 = isLong ? Math.Max(sig.Target1, b.Open) : Math.Min(sig.Target1, b.Open);
                        CloseLeg(rawT1, remainingQty, ts, "CLOSED_TARGET", "Target hit");
                        return bt;
                    }
                    int half = sig.SuggestedQty / 2;
                    ChargeEntryFeeOnce();
                    var rawT1Exit = isLong ? Math.Max(sig.Target1, b.Open) : Math.Min(sig.Target1, b.Open);
                    var fillT1 = FeeCalculator.ApplyExitSlippage(rawT1Exit, sig.Direction, slipPct);
                    gross += (isLong ? rawT1Exit - rawEntry : rawEntry - rawT1Exit) * half;
                    if (settings.IncludeCharges)
                    {
                        fees += FeeCalculator.CalculateLegCharges(fillT1, half, isSellSide: isLong);
                        slip += Math.Abs(rawT1Exit - fillT1) * half;
                    }
                    remainingQty -= half;
                    // True fee- and slippage-adjusted breakeven stop for remaining shares
                    currentSl = settings.IncludeCharges
                        ? FeeCalculator.BreakevenExitPrice(entryFill, sig.Direction, remainingQty, slipPct)
                        : rawEntry;
                    partialBooked = true;

                    // Conservative same-bar check: if bar closed back through breakeven SL after T1, stop out
                    bool reversed = isLong ? b.Close <= currentSl : b.Close >= currentSl;
                    if (reversed)
                    {
                        CloseLeg(b.Close, remainingQty, ts, "CLOSED_TRAIL", "BE stop hit (T1 bar reversal)");
                        return bt;
                    }
                    extreme = isLong ? Math.Max(extreme, b.High) : Math.Min(extreme, b.Low);
                    continue;
                }
                extreme = isLong ? Math.Max(extreme, b.High) : Math.Min(extreme, b.Low);
            }
            else
            {
                extreme = isLong ? Math.Max(extreme, b.High) : Math.Min(extreme, b.Low);
                var trail = isLong
                    ? Math.Round(extreme - 3m * sig.Atr, 2)
                    : Math.Round(extreme + 3m * sig.Atr, 2);
                currentSl = isLong ? Math.Max(currentSl, trail) : Math.Min(currentSl, trail);

                bool hitTrail = isLong ? b.Low <= currentSl : b.High >= currentSl;
                if (hitTrail)
                {
                    var rawTrailExit = isLong ? Math.Min(currentSl, b.Open) : Math.Max(currentSl, b.Open);
                    CloseLeg(rawTrailExit, remainingQty, ts, "CLOSED_TRAIL", "Chandelier trail hit");
                    return bt;
                }
            }
        }

        var last = bars[^1];
        CloseLeg(last.Close, remainingQty, last.TimestampIst.ToString("yyyy-MM-dd HH:mm:ss"), "CLOSED_EOD", "Session close");
        return bt;
    }
}
