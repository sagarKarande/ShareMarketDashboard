using System.Diagnostics;
using ShareMarketApp.Data;
using ShareMarketApp.Models;

namespace ShareMarketApp.Services;

public sealed class PaperTradingEngine
{
    private readonly DatabaseService _db;
    private readonly MarketDataService _marketData;
    private readonly UniverseService _universe;
    private readonly StrategyEngine _strategy;
    private readonly NewsRiskService _newsRisk;
    private readonly ILogger<PaperTradingEngine> _log;
    private readonly SemaphoreSlim _scanLock = new(1, 1);

    public string? LastScanTimeIst { get; private set; }
    public string? LastMonitorTimeIst { get; private set; }
    public string? LastMessage { get; private set; }
    public decimal NiftyPrice { get; private set; }
    public decimal NiftyChangePct { get; private set; }
    public string MarketRegime { get; private set; } = "NEUTRAL";
    public int ScanProgressDone { get; private set; }
    public int ScanProgressTotal { get; private set; }
    public bool IsScanning { get; private set; }

    public PaperTradingEngine(
        DatabaseService db,
        MarketDataService marketData,
        UniverseService universe,
        StrategyEngine strategy,
        NewsRiskService newsRisk,
        ILogger<PaperTradingEngine> log)
    {
        _db = db;
        _marketData = marketData;
        _universe = universe;
        _strategy = strategy;
        _newsRisk = newsRisk;
        _log = log;
    }

    public static bool IsMarketOpenIst(DateTime nowIst)
    {
        if (nowIst.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) return false;
        var t = nowIst.TimeOfDay;
        return t >= new TimeSpan(9, 15, 0) && t <= new TimeSpan(15, 30, 0);
    }

    public async Task<ScanRun> RunScanAsync(string mode = "MANUAL", bool includeSwing = false, CancellationToken ct = default)
    {
        await _scanLock.WaitAsync(ct);
        var sw = Stopwatch.StartNew();
        try
        {
            var settings = await _db.GetSettingsAsync();
            var nowIst = DatabaseService.NowIst();
            var symbols = await _universe.GetSymbolsAsync(settings.UniverseMode, ct);

            // Fetch Nifty 50 benchmark
            var nifty = await _marketData.GetNiftyBenchmarkAsync(settings, ct);
            if (nifty != null)
            {
                NiftyPrice = nifty.LastPrice;
                NiftyChangePct = nifty.ChangePct;
                MarketRegime = nifty.ChangePct > 0.25m ? "BULLISH" : nifty.ChangePct < -0.25m ? "BEARISH" : "SIDEWAYS";
            }

            // Fetch 5m candles in controlled parallelism (scales smoothly to Nifty 500)
            var barSets = new System.Collections.Concurrent.ConcurrentBag<StockBarSet>();
            int done = 0;
            ScanProgressDone = 0;
            ScanProgressTotal = symbols.Count;
            IsScanning = true;
            LastMessage = $"Scanning 0/{symbols.Count} ({settings.UniverseMode})…";

            using (var sem = new SemaphoreSlim(symbols.Count > 100 ? 12 : 8))
            {
                var tasks = symbols.Select(async sym =>
                {
                    await sem.WaitAsync(ct);
                    try
                    {
                        var bs = await _marketData.GetStockBarSetAsync(sym, settings, includeSwing, ct);
                        if (bs.Candles5m.Count >= 45 || bs.CandlesDaily.Count >= 210)
                            barSets.Add(bs);
                    }
                    catch { /* ignore individual symbol failure */ }
                    finally
                    {
                        var d = Interlocked.Increment(ref done);
                        ScanProgressDone = d;
                        if (d % 25 == 0 || d == symbols.Count)
                            LastMessage = $"Scanning {d}/{symbols.Count} ({settings.UniverseMode})…";
                        sem.Release();
                    }
                });
                await Task.WhenAll(tasks);
            }
            var barList = barSets.ToList();

            var features = new List<StrategyEngine.SymbolFeatures>();
            foreach (var bs in barList)
            {
                var f = _strategy.ComputeFeatures(bs.Symbol, bs.Candles5m, settings.OrbMinutes);
                if (f != null) features.Add(f);
            }

            var tradeDate = features.Count > 0
                ? features.Max(f => f.TradeDate).ToString("yyyy-MM-dd")
                : nowIst.ToString("yyyy-MM-dd");

            var run = new ScanRun
            {
                RunTimeIst = nowIst.ToString("yyyy-MM-dd HH:mm:ss"),
                TradeDate = tradeDate,
                DataSource = _marketData.ActiveSourceLabel,
                NiftyChangePct = NiftyChangePct,
                MarketRegime = MarketRegime,
                SymbolsScanned = barList.Count,
                SignalsGenerated = 0,
                DurationMs = 0,
                Mode = mode
            };

            var runId = await _db.InsertScanRunAsync(run);
            run.Id = runId;

            var weights = await ComputeLiveStrategyWeightsAsync();
            var signals = _strategy.EvaluateIntradayStrategies(runId, features, NiftyChangePct, settings, weights);
            await AttachNewsRiskAsync(signals, ct);
            if (includeSwing)
            {
                var niftyDaily = await _marketData.GetCandlesAsync("^NSEI", "1d", "1y", ct);
                signals.AddRange(_strategy.EvaluateSwingSignals(runId, barList, niftyDaily));
            }

            var savedSignals = await _db.InsertSignalsAsync(signals);
            run.SignalsGenerated = savedSignals.Count;
            sw.Stop();
            run.DurationMs = sw.ElapsedMilliseconds;

            // Queue paper trades automatically only AFTER ORB finishes and before entry cutoff on live days
            var orbDone = new TimeSpan(9, 15, 0).Add(TimeSpan.FromMinutes(settings.OrbMinutes));
            var cutoff = ParseTime(settings.EntryCutoffTime, new TimeSpan(11, 30, 0));
            var allowQueueing = IsMarketOpenIst(nowIst) && nowIst.TimeOfDay >= orbDone && nowIst.TimeOfDay <= cutoff;
            if (allowQueueing)
            {
                await QueueTradesFromSignalsAsync(savedSignals.Where(s => !s.IsSwing), settings, isDemo: false);
            }

            LastScanTimeIst = run.RunTimeIst;
            LastMessage = $"Scanned {barList.Count}/{symbols.Count} ({settings.UniverseMode}) in {run.DurationMs} ms → {signals.Count} signals ({_marketData.ActiveSourceLabel})";
            _log.LogInformation("{Msg}", LastMessage);
            return run;
        }
        finally
        {
            IsScanning = false;
            _scanLock.Release();
        }
    }

    public async Task QueueTradesFromSignalsAsync(IEnumerable<ScanSignal> signals, AppSettings settings, bool isDemo)
    {
        foreach (var sig in signals.Where(s => s.SuggestedQty > 0 && !s.IsSwing))
        {
            if (await _db.TradeExistsForDayAsync(sig.TradeDate, sig.Strategy, sig.Symbol))
                continue;

            var existingToday = await _db.GetTradesAsync(sig.TradeDate, sig.TradeDate, sig.Strategy);
            var activeCount = existingToday.Count(t => t.Status is "PENDING_TRIGGER" or "OPEN" or "PARTIAL_OPEN");
            if (activeCount >= settings.MaxOpenPositionsPerStrategy) continue;

            var deployed = existingToday
                .Where(t => t.Status is "PENDING_TRIGGER" or "OPEN" or "PARTIAL_OPEN")
                .Sum(t => t.CapitalAllocated);

            if (deployed >= settings.TotalCapital) continue;
            var affordableQty = (int)Math.Floor((settings.TotalCapital - deployed) / sig.TriggerPrice);
            var qty = Math.Min(sig.SuggestedQty, affordableQty);
            if (qty <= 0) continue;

            var exitModel = sig.Strategy == StrategyNames.ClaudeTop5 ? "PARTIAL_CHANDELIER" : "FIXED_TARGET";
            var trade = new PaperTrade
            {
                SignalId = sig.Id > 0 ? sig.Id : null,
                TradeDate = sig.TradeDate,
                Strategy = sig.Strategy,
                Symbol = sig.Symbol,
                Direction = sig.Direction,
                Status = "PENDING_TRIGGER",
                TriggerPrice = sig.TriggerPrice,
                InitialStopLoss = sig.StopLoss,
                CurrentStopLoss = sig.StopLoss,
                Target1 = sig.Target1,
                Target2 = sig.Target2,
                InitialQty = qty,
                RemainingQty = qty,
                Atr = sig.Atr,
                CapitalAllocated = Math.Round(qty * sig.TriggerPrice, 2),
                ExitModel = exitModel,
                DataSource = _marketData.ActiveSourceLabel,
                IsDemo = isDemo
            };
            await _db.InsertTradeAsync(trade);
        }
    }

    public async Task<int> MonitorOpenTradesAsync(CancellationToken ct = default)
    {
        var settings = await _db.GetSettingsAsync();
        var nowIst = DatabaseService.NowIst();
        var squareOff = ParseTime(settings.SquareOffTime, new TimeSpan(15, 15, 0));
        var active = await _db.GetTradesAsync(activeOnly: true);
        if (active.Count == 0)
        {
            LastMonitorTimeIst = nowIst.ToString("yyyy-MM-dd HH:mm:ss");
            return 0;
        }

        var symbols = active.Select(t => t.Symbol).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var quotes = await _marketData.GetLiveQuotesAsync(symbols, settings, ct);
        int updated = 0;

        foreach (var t in active)
        {
            if (!quotes.TryGetValue(t.Symbol, out var q) || q.LastPrice <= 0) continue;
            var price = q.LastPrice;
            t.LastPrice = price;

            // Auto square-off past configured time for today's trades
            var isSquareOffDue = t.TradeDate == nowIst.ToString("yyyy-MM-dd") && nowIst.TimeOfDay >= squareOff;

            if (t.Status == "PENDING_TRIGGER")
            {
                if (isSquareOffDue)
                {
                    t.Status = "EXPIRED";
                    t.ExitTimeIst = nowIst.ToString("yyyy-MM-dd HH:mm:ss");
                    t.ExitReason = "Unfilled before square-off cutoff";
                    await _db.UpdateTradeAsync(t);
                    updated++;
                    continue;
                }

                bool triggered = t.Direction == "LONG" ? price >= t.TriggerPrice : price <= t.TriggerPrice;
                if (triggered)
                {
                    var slipPct = settings.IncludeCharges ? settings.SlippagePct : 0m;
                    var rawEntry = t.Direction == "LONG" ? Math.Max(t.TriggerPrice, price) : Math.Min(t.TriggerPrice, price);
                    var fill = FeeCalculator.ApplyEntrySlippage(rawEntry, t.Direction, slipPct);
                    t.EntryPrice = fill;
                    t.EntryTimeIst = nowIst.ToString("yyyy-MM-dd HH:mm:ss");
                    t.RunningExtreme = fill;
                    t.CapitalAllocated = Math.Round(fill * t.InitialQty, 2);
                    t.Status = "OPEN";
                    await _db.UpdateTradeAsync(t);
                    updated++;
                }
                continue;
            }

            if (t.EntryPrice == null) continue;
            var isLong = t.Direction == "LONG";
            var entry = t.EntryPrice.Value;

            // Update unrealized P&L
            t.UnrealizedPnl = Math.Round((isLong ? price - entry : entry - price) * t.RemainingQty, 2);

            if (isSquareOffDue)
            {
                CloseTrade(t, price, nowIst.ToString("yyyy-MM-dd HH:mm:ss"), "CLOSED_EOD", $"Auto Square-Off ({settings.SquareOffTime} IST)", settings);
                await _db.UpdateTradeAsync(t);
                updated++;
                continue;
            }

            if (t.Status == "OPEN")
            {
                t.RunningExtreme = isLong ? Math.Max(t.RunningExtreme ?? entry, price) : Math.Min(t.RunningExtreme ?? entry, price);

                bool hitSl = isLong ? price <= t.CurrentStopLoss : price >= t.CurrentStopLoss;
                bool hitT1 = isLong ? price >= t.Target1 : price <= t.Target1;

                if (hitSl)
                {
                    // Realistic live fill: exit at actual market price (worse on gaps), not optimistic SL level
                    var rawSlFill = isLong ? Math.Min(t.CurrentStopLoss, price) : Math.Max(t.CurrentStopLoss, price);
                    CloseTrade(t, rawSlFill, nowIst.ToString("yyyy-MM-dd HH:mm:ss"), "CLOSED_SL", "Stop-Loss hit", settings);
                }
                else if (hitT1)
                {
                    if (t.ExitModel == "FIXED_TARGET" || t.InitialQty <= 1)
                    {
                        var rawT1Fill = isLong ? Math.Max(t.Target1, price) : Math.Min(t.Target1, price);
                        CloseTrade(t, rawT1Fill, nowIst.ToString("yyyy-MM-dd HH:mm:ss"), "CLOSED_TARGET", "Target hit", settings);
                    }
                    else
                    {
                        var rawT1Fill = isLong ? Math.Max(t.Target1, price) : Math.Min(t.Target1, price);
                        BookPartialT1(t, rawT1Fill, nowIst.ToString("yyyy-MM-dd HH:mm:ss"), settings);
                    }
                }
            }
            else if (t.Status == "PARTIAL_OPEN")
            {
                t.RunningExtreme = isLong ? Math.Max(t.RunningExtreme ?? entry, price) : Math.Min(t.RunningExtreme ?? entry, price);
                decimal trailCandidate = isLong
                    ? Math.Round(t.RunningExtreme.Value - 3m * t.Atr, 2)
                    : Math.Round(t.RunningExtreme.Value + 3m * t.Atr, 2);

                t.CurrentStopLoss = isLong
                    ? Math.Max(t.CurrentStopLoss, trailCandidate)
                    : Math.Min(t.CurrentStopLoss, trailCandidate);

                bool hitTrail = isLong ? price <= t.CurrentStopLoss : price >= t.CurrentStopLoss;
                if (hitTrail)
                {
                    var rawTrailFill = isLong ? Math.Min(t.CurrentStopLoss, price) : Math.Max(t.CurrentStopLoss, price);
                    CloseTrade(t, rawTrailFill, nowIst.ToString("yyyy-MM-dd HH:mm:ss"), "CLOSED_TRAIL", "Chandelier trailing stop hit", settings);
                }
            }

            await _db.UpdateTradeAsync(t);
            updated++;
        }

        LastMonitorTimeIst = nowIst.ToString("yyyy-MM-dd HH:mm:ss");
        return updated;
    }

    public async Task<int> ForceSquareOffAllAsync(CancellationToken ct = default)
    {
        var settings = await _db.GetSettingsAsync();
        var active = await _db.GetTradesAsync(activeOnly: true);
        if (active.Count == 0) return 0;

        var quotes = await _marketData.GetLiveQuotesAsync(active.Select(t => t.Symbol).Distinct().ToList(), settings, ct);
        var nowStr = DatabaseService.NowIst().ToString("yyyy-MM-dd HH:mm:ss");
        int count = 0;

        foreach (var t in active)
        {
            if (t.Status == "PENDING_TRIGGER")
            {
                t.Status = "CANCELLED";
                t.ExitTimeIst = nowStr;
                t.ExitReason = "Manual square-off / cancel";
            }
            else
            {
                var px = quotes.TryGetValue(t.Symbol, out var q) && q.LastPrice > 0
                    ? q.LastPrice
                    : (t.LastPrice ?? t.EntryPrice ?? t.TriggerPrice);
                CloseTrade(t, px, nowStr, "CLOSED_EOD", "Manual Square-Off", settings);
            }
            await _db.UpdateTradeAsync(t);
            count++;
        }
        LastMessage = $"Squared off / cancelled {count} active position(s).";
        return count;
    }

    /// <summary>
    /// Replays the latest completed NSE trading session chronologically (5m candles)
    /// across all active strategies so the user can test and verify EOD, Weekly, and
    /// Monthly reports even on weekends or after market close.
    /// </summary>
    public async Task<object> RunLatestDayReplayAsync(CancellationToken ct = default)
    {
        var settings = await _db.GetSettingsAsync();
        var symbols = await _universe.GetSymbolsAsync(settings.UniverseMode, ct);
        var barSets = new System.Collections.Concurrent.ConcurrentBag<StockBarSet>();
        int done = 0;
        ScanProgressDone = 0;
        ScanProgressTotal = symbols.Count;
        IsScanning = true;
        LastMessage = $"Replaying 0/{symbols.Count} ({settings.UniverseMode})…";

        try
        {
            using var sem = new SemaphoreSlim(symbols.Count > 100 ? 12 : 8);
            var tasks = symbols.Select(async sym =>
            {
                await sem.WaitAsync(ct);
                try
                {
                    var bs = await _marketData.GetStockBarSetAsync(sym, settings, includeDaily: false, ct);
                    if (bs.Candles5m.Count >= 60) barSets.Add(bs);
                }
                catch { /* ignore single symbol miss */ }
                finally
                {
                    var d = Interlocked.Increment(ref done);
                    ScanProgressDone = d;
                    if (d % 25 == 0 || d == symbols.Count)
                        LastMessage = $"Replaying {d}/{symbols.Count} ({settings.UniverseMode})…";
                    sem.Release();
                }
            });
            await Task.WhenAll(tasks);
        }
        finally
        {
            IsScanning = false;
        }

        if (barSets.IsEmpty)
            return new { ok = false, message = "No 5m market data available from free feed." };

        var replayDate = barSets
            .SelectMany(b => b.Candles5m)
            .Max(c => DateOnly.FromDateTime(c.TimestampIst));

        var replayDateStr = replayDate.ToString("yyyy-MM-dd");
        await _db.DeleteDemoTradesAsync(replayDateStr);

        // Build features using ONLY candles up to 10:15 AM IST (zero look-ahead bias!)
        var signalCutoff = new TimeSpan(10, 15, 0);
        var featuresAt1015 = new List<StrategyEngine.SymbolFeatures>();
        var dayCandlesMap = new Dictionary<string, List<Candle>>(StringComparer.OrdinalIgnoreCase);

        foreach (var bs in barSets)
        {
            var upTo1015 = bs.Candles5m
                .Where(c => DateOnly.FromDateTime(c.TimestampIst) < replayDate ||
                            (DateOnly.FromDateTime(c.TimestampIst) == replayDate && c.TimestampIst.TimeOfDay <= signalCutoff))
                .ToList();

            var f = _strategy.ComputeFeatures(bs.Symbol, upTo1015, settings.OrbMinutes, replayDate);
            if (f != null) featuresAt1015.Add(f);

            var after1015 = bs.Candles5m
                .Where(c => DateOnly.FromDateTime(c.TimestampIst) == replayDate && c.TimestampIst.TimeOfDay > signalCutoff)
                .OrderBy(c => c.TimestampIst)
                .ToList();
            if (after1015.Count > 0) dayCandlesMap[bs.Symbol] = after1015;
        }

        // Compute Nifty regime for replay day
        var niftyBars = await _marketData.GetCandlesAsync("^NSEI", "5m", "15d", ct);
        var nPrior = niftyBars.Where(c => DateOnly.FromDateTime(c.TimestampIst) < replayDate).ToList();
        var nAt1015 = niftyBars.Where(c => DateOnly.FromDateTime(c.TimestampIst) == replayDate && c.TimestampIst.TimeOfDay <= signalCutoff).ToList();
        decimal nChg = (nPrior.Count > 0 && nAt1015.Count > 0) ? Math.Round(IndicatorService.Pct(nAt1015[^1].Close, nPrior[^1].Close), 2) : 0m;

        var run = new ScanRun
        {
            RunTimeIst = $"{replayDateStr} 10:15:00",
            TradeDate = replayDateStr,
            DataSource = "YAHOO_5M_REPLAY",
            NiftyChangePct = nChg,
            MarketRegime = nChg > 0.25m ? "BULLISH" : nChg < -0.25m ? "BEARISH" : "SIDEWAYS",
            SymbolsScanned = barSets.Count,
            SignalsGenerated = 0,
            DurationMs = 0,
            Mode = "REPLAY"
        };
        var runId = await _db.InsertScanRunAsync(run);

        var weights = await ComputeLiveStrategyWeightsAsync();
        var signals = _strategy.EvaluateIntradayStrategies(runId, featuresAt1015, nChg, settings, weights);
        await AttachNewsRiskAsync(signals, ct);
        foreach (var s in signals) s.SignalTimeIst = $"{replayDateStr} 10:15:00";
        var savedSignals = await _db.InsertSignalsAsync(signals);
        var entryCutoffTime = ParseTime(settings.EntryCutoffTime, new TimeSpan(11, 30, 0));
        var sqOffTime = ParseTime(settings.SquareOffTime, new TimeSpan(15, 15, 0));

        int simulatedCount = 0;
        decimal totalNet = 0m;
        foreach (var sig in savedSignals.Where(s => s.SuggestedQty > 0))
        {
            if (!dayCandlesMap.TryGetValue(sig.Symbol, out var bars) || bars.Count == 0) continue;

            var t = new PaperTrade
            {
                SignalId = sig.Id,
                TradeDate = replayDateStr,
                Strategy = sig.Strategy,
                Symbol = sig.Symbol,
                Direction = sig.Direction,
                Status = "PENDING_TRIGGER",
                TriggerPrice = sig.TriggerPrice,
                InitialStopLoss = sig.StopLoss,
                CurrentStopLoss = sig.StopLoss,
                Target1 = sig.Target1,
                Target2 = sig.Target2,
                InitialQty = sig.SuggestedQty,
                RemainingQty = sig.SuggestedQty,
                Atr = sig.Atr,
                CapitalAllocated = sig.Allocation,
                ExitModel = sig.Strategy == StrategyNames.ClaudeTop5 ? "PARTIAL_CHANDELIER" : "FIXED_TARGET",
                DataSource = "YAHOO_5M_REPLAY",
                IsDemo = true
            };

            SimulateTradeOnCandles(t, bars, entryCutoffTime, sqOffTime, settings);
            await _db.InsertTradeAsync(t);
            simulatedCount++;
            totalNet += t.NetPnl;
        }

        LastScanTimeIst = DatabaseService.NowIst().ToString("yyyy-MM-dd HH:mm:ss");
        LastMessage = $"Replayed {replayDateStr}: {savedSignals.Count} signals, {simulatedCount} trades simulated, Net P&L ₹{totalNet:N2}";
        return new
        {
            ok = true,
            replayDate = replayDateStr,
            symbolsScanned = barSets.Count,
            signalsGenerated = savedSignals.Count,
            tradesSimulated = simulatedCount,
            totalNetPnl = Math.Round(totalNet, 2),
            message = LastMessage
        };
    }

    private static void SimulateTradeOnCandles(PaperTrade t, List<Candle> bars, TimeSpan entryCutoffTime, TimeSpan sqOffTime, AppSettings settings)
    {
        bool isLong = t.Direction == "LONG";
        var slipPct = settings.IncludeCharges ? settings.SlippagePct : 0m;
        int entryBarIdx = -1;
        decimal rawEntry = 0m;

        for (int i = 0; i < bars.Count; i++)
        {
            var b = bars[i];
            var tod = b.TimestampIst.TimeOfDay;
            if (tod > entryCutoffTime || tod >= sqOffTime) break;
            bool hit = isLong ? b.High >= t.TriggerPrice : b.Low <= t.TriggerPrice;
            if (hit)
            {
                rawEntry = isLong ? Math.Max(t.TriggerPrice, b.Open) : Math.Min(t.TriggerPrice, b.Open);
                t.EntryPrice = FeeCalculator.ApplyEntrySlippage(rawEntry, t.Direction, slipPct);
                t.EntryTimeIst = b.TimestampIst.ToString("yyyy-MM-dd HH:mm:ss");
                t.RunningExtreme = rawEntry;
                t.CapitalAllocated = Math.Round(t.EntryPrice.Value * t.InitialQty, 2);
                t.Status = "OPEN";
                entryBarIdx = i;
                break;
            }
        }

        if (entryBarIdx < 0)
        {
            t.Status = "EXPIRED";
            t.ExitReason = $"Trigger not hit before {entryCutoffTime:hh\\:mm}";
            return;
        }

        // Conservative entry-bar check: exit immediately if entry bar also breached SL
        {
            var eb = bars[entryBarIdx];
            bool hitSlOnEntry = isLong ? eb.Low <= t.CurrentStopLoss : eb.High >= t.CurrentStopLoss;
            if (hitSlOnEntry)
            {
                CloseTrade(t, t.CurrentStopLoss, eb.TimestampIst.ToString("yyyy-MM-dd HH:mm:ss"), "CLOSED_SL", "Stop-Loss hit (entry bar)", settings);
                return;
            }
            t.RunningExtreme = isLong ? Math.Max(rawEntry, eb.High) : Math.Min(rawEntry, eb.Low);
        }

        for (int i = entryBarIdx + 1; i < bars.Count; i++)
        {
            var b = bars[i];
            var ts = b.TimestampIst.ToString("yyyy-MM-dd HH:mm:ss");
            t.LastPrice = b.Close;

            if (b.TimestampIst.TimeOfDay >= sqOffTime)
            {
                CloseTrade(t, b.Close, ts, "CLOSED_EOD", $"Auto Square-Off ({settings.SquareOffTime} IST)", settings);
                return;
            }

            if (t.Status == "OPEN")
            {
                // Conservative: always check Stop-Loss before Target inside the same candle
                bool hitSl = isLong ? b.Low <= t.CurrentStopLoss : b.High >= t.CurrentStopLoss;
                bool hitT1 = isLong ? b.High >= t.Target1 : b.Low <= t.Target1;

                if (hitSl)
                {
                    var rawSlFill = isLong ? Math.Min(t.CurrentStopLoss, b.Open) : Math.Max(t.CurrentStopLoss, b.Open);
                    CloseTrade(t, rawSlFill, ts, "CLOSED_SL", "Stop-Loss hit", settings);
                    return;
                }
                if (hitT1)
                {
                    var rawT1Fill = isLong ? Math.Max(t.Target1, b.Open) : Math.Min(t.Target1, b.Open);
                    if (t.ExitModel == "FIXED_TARGET" || t.InitialQty <= 1)
                    {
                        CloseTrade(t, rawT1Fill, ts, "CLOSED_TARGET", "Target hit (1.8R)", settings);
                        return;
                    }
                    BookPartialT1(t, rawT1Fill, ts, settings);
                    bool reversed = isLong ? b.Close <= t.CurrentStopLoss : b.Close >= t.CurrentStopLoss;
                    if (reversed)
                    {
                        CloseTrade(t, b.Close, ts, "CLOSED_TRAIL", "BE stop hit (T1 bar reversal)", settings);
                        return;
                    }
                    t.RunningExtreme = isLong ? Math.Max(t.RunningExtreme ?? b.High, b.High) : Math.Min(t.RunningExtreme ?? b.Low, b.Low);
                    continue;
                }
                t.RunningExtreme = isLong ? Math.Max(t.RunningExtreme ?? b.High, b.High) : Math.Min(t.RunningExtreme ?? b.Low, b.Low);
            }
            else if (t.Status == "PARTIAL_OPEN")
            {
                t.RunningExtreme = isLong ? Math.Max(t.RunningExtreme ?? b.High, b.High) : Math.Min(t.RunningExtreme ?? b.Low, b.Low);
                decimal trail = isLong
                    ? Math.Round(t.RunningExtreme.Value - 3m * t.Atr, 2)
                    : Math.Round(t.RunningExtreme.Value + 3m * t.Atr, 2);
                t.CurrentStopLoss = isLong ? Math.Max(t.CurrentStopLoss, trail) : Math.Min(t.CurrentStopLoss, trail);

                bool hitTrail = isLong ? b.Low <= t.CurrentStopLoss : b.High >= t.CurrentStopLoss;
                if (hitTrail)
                {
                    var rawTrailFill = isLong ? Math.Min(t.CurrentStopLoss, b.Open) : Math.Max(t.CurrentStopLoss, b.Open);
                    CloseTrade(t, rawTrailFill, ts, "CLOSED_TRAIL", "Chandelier trailing stop hit", settings);
                    return;
                }
            }
        }

        // Fallback EOD close at final candle
        var last = bars[^1];
        CloseTrade(t, last.Close, last.TimestampIst.ToString("yyyy-MM-dd HH:mm:ss"), "CLOSED_EOD", "Session close", settings);
    }

    private static void BookPartialT1(PaperTrade t, decimal rawTargetPrice, string timeIst, AppSettings settings)
    {
        bool isLong = t.Direction == "LONG";
        var slipPct = settings.IncludeCharges ? settings.SlippagePct : 0m;
        int half = t.InitialQty / 2;
        if (half <= 0) return;

        decimal entryFill = t.EntryPrice ?? t.TriggerPrice;
        decimal slipMult = slipPct / 100m;
        decimal rawEntry = slipMult > 0 ? (isLong ? entryFill / (1m + slipMult) : entryFill / (1m - slipMult)) : entryFill;
        decimal exitFill = FeeCalculator.ApplyExitSlippage(rawTargetPrice, t.Direction, slipPct);

        decimal gross = (isLong ? rawTargetPrice - rawEntry : rawEntry - rawTargetPrice) * half;
        // Charge full entry leg fee once here + exit fee for this half
        decimal fees = settings.IncludeCharges
            ? FeeCalculator.CalculateLegCharges(entryFill, t.InitialQty, isSellSide: !isLong)
              + FeeCalculator.CalculateLegCharges(exitFill, half, isSellSide: isLong)
            : 0m;
        decimal entrySlip = settings.IncludeCharges ? Math.Abs(entryFill - rawEntry) * half : 0m;
        decimal exitSlip = settings.IncludeCharges ? Math.Abs(rawTargetPrice - exitFill) * half : 0m;

        t.T1BookedQty = half;
        t.RemainingQty = t.InitialQty - half;
        t.T1ExitPrice = exitFill;
        t.T1ExitTimeIst = timeIst;
        t.GrossPnl = Math.Round(t.GrossPnl + gross, 2);
        t.Fees = Math.Round(t.Fees + fees, 2);
        t.SlippageCost = Math.Round(t.SlippageCost + entrySlip + exitSlip, 2);
        t.NetPnl = Math.Round(t.GrossPnl - t.Fees - t.SlippageCost, 2);
        // Move stop to fee- and slippage-adjusted breakeven
        t.CurrentStopLoss = settings.IncludeCharges
            ? FeeCalculator.BreakevenExitPrice(entryFill, t.Direction, t.RemainingQty, slipPct)
            : Math.Round(rawEntry, 2);
        t.Status = "PARTIAL_OPEN";
    }

    private static void CloseTrade(PaperTrade t, decimal rawExitPrice, string timeIst, string status, string reason, AppSettings settings)
    {
        bool isLong = t.Direction == "LONG";
        var slipPct = settings.IncludeCharges ? settings.SlippagePct : 0m;
        decimal entryFill = t.EntryPrice ?? t.TriggerPrice;
        decimal slipMult = slipPct / 100m;
        decimal rawEntry = slipMult > 0 ? (isLong ? entryFill / (1m + slipMult) : entryFill / (1m - slipMult)) : entryFill;
        decimal exitFill = FeeCalculator.ApplyExitSlippage(rawExitPrice, t.Direction, slipPct);
        int qty = Math.Max(0, t.RemainingQty);

        decimal legGross = (isLong ? rawExitPrice - rawEntry : rawEntry - rawExitPrice) * qty;
        decimal entryFee = (t.T1BookedQty == 0 && settings.IncludeCharges)
            ? FeeCalculator.CalculateLegCharges(entryFill, t.InitialQty, isSellSide: !isLong)
            : 0m;
        decimal exitFee = settings.IncludeCharges
            ? FeeCalculator.CalculateLegCharges(exitFill, qty, isSellSide: isLong)
            : 0m;
        decimal legEntrySlip = settings.IncludeCharges ? Math.Abs(entryFill - rawEntry) * qty : 0m;
        decimal legExitSlip = settings.IncludeCharges ? Math.Abs(rawExitPrice - exitFill) * qty : 0m;

        t.GrossPnl = Math.Round(t.GrossPnl + legGross, 2);
        t.Fees = Math.Round(t.Fees + entryFee + exitFee, 2);
        t.SlippageCost = Math.Round(t.SlippageCost + legEntrySlip + legExitSlip, 2);
        t.NetPnl = Math.Round(t.GrossPnl - t.Fees - t.SlippageCost, 2);
        t.UnrealizedPnl = 0m;
        t.RemainingQty = 0;
        t.ExitPrice = exitFill;
        t.LastPrice = exitFill;
        t.ExitTimeIst = timeIst;
        t.Status = status;
        t.ExitReason = reason;

        var riskTotal = Math.Abs(rawEntry - t.InitialStopLoss) * t.InitialQty;
        t.RMultiple = riskTotal > 0 ? Math.Round(t.NetPnl / riskTotal, 2) : 0m;
    }

    public static List<StrategySummary> BuildStrategySummaries(IReadOnlyList<PaperTrade> trades, decimal capital)
    {
        var strategies = StrategyNames.IntradayStrategies
            .Concat(trades.Select(t => t.Strategy))
            .Distinct()
            .ToList();

        var summaries = new List<StrategySummary>();
        foreach (var strat in strategies)
        {
            var group = trades.Where(t => t.Strategy == strat).ToList();
            var closed = group.Where(t => t.Status.StartsWith("CLOSED_", StringComparison.Ordinal)).ToList();
            var open = group.Where(t => t.Status is "OPEN" or "PARTIAL_OPEN").ToList();
            var pending = group.Where(t => t.Status == "PENDING_TRIGGER").ToList();

            var wins = closed.Count(t => t.NetPnl > 0);
            var losses = closed.Count(t => t.NetPnl <= 0);
            var sumWin = closed.Where(t => t.NetPnl > 0).Sum(t => t.NetPnl);
            var sumLoss = Math.Abs(closed.Where(t => t.NetPnl < 0).Sum(t => t.NetPnl));
            var deployed = open.Concat(pending).Sum(t => t.CapitalAllocated);

            summaries.Add(new StrategySummary
            {
                Strategy = strat,
                DisplayName = StrategyNames.DisplayName(strat),
                TotalTrades = group.Count,
                ClosedTrades = closed.Count,
                OpenTrades = open.Count,
                PendingTrades = pending.Count,
                Wins = wins,
                Losses = losses,
                LongTrades = group.Count(t => t.Direction == "LONG"),
                ShortTrades = group.Count(t => t.Direction == "SHORT"),
                WinRatePct = closed.Count > 0 ? Math.Round(wins * 100m / closed.Count, 1) : 0m,
                GrossPnl = Math.Round(closed.Sum(t => t.GrossPnl), 2),
                TotalFees = Math.Round(closed.Sum(t => t.Fees), 2),
                TotalSlippage = Math.Round(closed.Sum(t => t.SlippageCost), 2),
                NetPnl = Math.Round(closed.Sum(t => t.NetPnl), 2),
                AvgR = closed.Count > 0 ? Math.Round(closed.Average(t => t.RMultiple), 2) : 0m,
                ProfitFactor = sumLoss > 0 ? Math.Round(sumWin / sumLoss, 2) : (sumWin > 0 ? 99.9m : 0m),
                Expectancy = closed.Count > 0 ? Math.Round(closed.Average(t => t.NetPnl), 2) : 0m,
                DeployedCapital = Math.Round(deployed, 2),
                AvailableCapital = Math.Round(Math.Max(0m, capital - deployed), 2)
            });
        }
        return summaries;
    }

    public static List<DailyPnlPoint> BuildDailyEquityCurve(IReadOnlyList<PaperTrade> trades)
    {
        var closed = trades.Where(t => t.Status.StartsWith("CLOSED_", StringComparison.Ordinal)).ToList();
        var grouped = closed.GroupBy(t => t.TradeDate).OrderBy(g => g.Key);
        decimal cum = 0m;
        var points = new List<DailyPnlPoint>();
        foreach (var g in grouped)
        {
            var net = Math.Round(g.Sum(t => t.NetPnl), 2);
            cum = Math.Round(cum + net, 2);
            points.Add(new DailyPnlPoint
            {
                TradeDate = g.Key,
                Trades = g.Count(),
                Wins = g.Count(t => t.NetPnl > 0),
                Losses = g.Count(t => t.NetPnl <= 0),
                GrossPnl = Math.Round(g.Sum(t => t.GrossPnl), 2),
                Fees = Math.Round(g.Sum(t => t.Fees), 2),
                NetPnl = net,
                CumulativeNetPnl = cum
            });
        }
        return points;
    }

    private async Task<Dictionary<string, decimal>> ComputeLiveStrategyWeightsAsync()
    {
        var weights = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var trades = await _db.GetTradesAsync();
        foreach (var strat in StrategyNames.BaseIntradayStrategies)
        {
            var recent = trades
                .Where(t => t.Strategy == strat && t.Status.StartsWith("CLOSED_", StringComparison.Ordinal))
                .OrderByDescending(t => t.ExitTimeIst ?? t.TradeDate)
                .Take(20)
                .ToList();
            weights[strat] = recent.Count < 6
                ? 1.0m
                : Math.Clamp(1.0m + recent.Average(t => t.NetPnl) / 500m, 0.2m, 2.0m);
        }
        return weights;
    }

    private async Task AttachNewsRiskAsync(List<ScanSignal> signals, CancellationToken ct)
    {
        try
        {
            var syms = signals.Where(s => !s.IsSwing).Select(s => s.Symbol).Distinct(StringComparer.OrdinalIgnoreCase).Take(12).ToList();
            if (syms.Count == 0) return;
            var map = await _newsRisk.CheckBatchAsync(syms, ct);
            foreach (var s in signals.Where(x => !x.IsSwing))
            {
                if (map.TryGetValue(s.Symbol, out var nr))
                {
                    s.NewsRisk = nr.RiskLevel;
                    s.NewsSummary = nr.Summary;
                    s.NewsUrl = nr.TopUrl;
                }
            }
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "Live news risk tagging skipped.");
        }
    }

    private static TimeSpan ParseTime(string hhmm, TimeSpan fallback) =>
        TimeSpan.TryParse(hhmm, out var ts) ? ts : fallback;
}
