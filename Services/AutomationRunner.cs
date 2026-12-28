using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using ShareMarketApp.Data;
using ShareMarketApp.Models;

namespace ShareMarketApp.Services;

/// <summary>
/// Headless CLI runner for GitHub Actions cron (10:15 scan, 10:45-14:45 checks, 15:20 EOD settle).
/// Reuses the exact same StrategyEngine, NewsRiskService, FeeCalculator & SQLite database as the web app.
/// Exports docs/data/dashboard.json + docs/data/trades.csv for the GitHub Pages mobile PWA dashboard.
/// </summary>
public sealed class AutomationRunner
{
    private readonly DatabaseService _db;
    private readonly MarketDataService _marketData;
    private readonly UniverseService _universe;
    private readonly StrategyEngine _strategy;
    private readonly PaperTradingEngine _engine;
    private readonly NewsRiskService _news;
    private readonly TelegramNotifier _telegram;
    private readonly BacktestEngine _backtest;
    private readonly ILogger<AutomationRunner> _log;

    private static readonly JsonSerializerOptions JsonOut = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    public AutomationRunner(
        DatabaseService db,
        MarketDataService marketData,
        UniverseService universe,
        StrategyEngine strategy,
        PaperTradingEngine engine,
        NewsRiskService news,
        TelegramNotifier telegram,
        BacktestEngine backtest,
        ILogger<AutomationRunner> log)
    {
        _db = db;
        _marketData = marketData;
        _universe = universe;
        _strategy = strategy;
        _engine = engine;
        _news = news;
        _telegram = telegram;
        _backtest = backtest;
        _log = log;
    }

    public async Task<int> RunAsync(string mode, CancellationToken ct = default)
    {
        var normalized = (mode ?? "export").Trim().ToLowerInvariant();
        var root = Directory.GetCurrentDirectory();
        var settings = await _db.GetSettingsAsync();
        var nowIst = DatabaseService.NowIst();
        var pagesUrl = Environment.GetEnvironmentVariable("PAGES_URL") ?? "";

        _log.LogInformation("AutomationRunner starting mode={Mode} at {NowIst:yyyy-MM-dd HH:mm:ss} IST (universe={Uni})",
            normalized, nowIst, settings.UniverseMode);

        try
        {
            switch (normalized)
            {
                case "scan":
                    await RunDailyScanAsync(settings, nowIst, pagesUrl, isSettleCatchup: false, ct);
                    break;
                case "check":
                    await RunDailyCheckAsync(settings, nowIst, pagesUrl, ct);
                    break;
                case "settle":
                    await RunDailySettleAsync(settings, nowIst, pagesUrl, ct);
                    break;
                case "export":
                    break;
                default:
                    _log.LogError("Unknown --auto-run mode '{Mode}'. Expected: scan | check | settle | export", mode);
                    return 2;
            }

            await ExportDashboardSnapshotAsync(root, settings, ct);
            await _db.CheckpointAsync();
            _log.LogInformation("AutomationRunner completed mode={Mode} cleanly.", normalized);
            return 0;
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "AutomationRunner failed in mode={Mode}", normalized);
            await _telegram.SendAsync($"⚠️ <b>ShareMarketApp ({TelegramNotifier.Esc(normalized)}) error:</b>\n{TelegramNotifier.Esc(ex.Message)}", ct);
            return 1;
        }
    }

    private async Task<DateOnly?> RunDailyScanAsync(AppSettings settings, DateTime nowIst, string pagesUrl, bool isSettleCatchup, CancellationToken ct)
    {
        var symbols = await _universe.GetSymbolsAsync(settings.UniverseMode, ct);
        var signalCutoff = new TimeSpan(10, 15, 0);
        var barMap = await Fetch5mBarsAsync(symbols, "30d", ct);
        if (barMap.IsEmpty)
        {
            _log.LogWarning("No 5m candles returned from Yahoo Finance.");
            return null;
        }

        // Only act on a real NSE trading session (skip weekends / NSE holidays cleanly!)
        var latestAvailableDate = barMap.Values.SelectMany(b => b).Max(c => DateOnly.FromDateTime(c.TimestampIst));
        var todayIst = DateOnly.FromDateTime(nowIst);
        if (latestAvailableDate != todayIst && !isSettleCatchup)
        {
            _log.LogInformation("Market holiday / weekend detected (latest NSE bar {Latest} != today {Today}); skipping live scan.", latestAvailableDate, todayIst);
            return null;
        }

        var tradeDate = latestAvailableDate;
        var tradeDateStr = tradeDate.ToString("yyyy-MM-dd");

        // Idempotency: don't create duplicate scans/trades if GitHub re-runs
        var existingTodayTrades = (await _db.GetTradesAsync(tradeDateStr, tradeDateStr)).Where(t => !t.IsDemo).ToList();
        if (existingTodayTrades.Count > 0)
        {
            _log.LogInformation("Trades already queued for {Date} ({Count} trade(s)); skipping duplicate scan.", tradeDateStr, existingTodayTrades.Count);
            return tradeDate;
        }

        // Compute Nifty % change strictly up to 10:15 IST
        var niftyBars = await _marketData.GetCandlesAsync("^NSEI", "5m", "15d", ct);
        var nPrior = niftyBars.Where(c => DateOnly.FromDateTime(c.TimestampIst) < tradeDate).ToList();
        var nAt = niftyBars.Where(c => DateOnly.FromDateTime(c.TimestampIst) == tradeDate && c.TimestampIst.TimeOfDay <= signalCutoff).ToList();
        decimal nChg = (nPrior.Count > 0 && nAt.Count > 0) ? Math.Round(IndicatorService.Pct(nAt[^1].Close, nPrior[^1].Close), 2) : 0m;
        decimal nPrice = nAt.Count > 0 ? nAt[^1].Close : (niftyBars.LastOrDefault()?.Close ?? 0m);
        string regime = nChg > 0.25m ? "BULLISH" : nChg < -0.25m ? "BEARISH" : "SIDEWAYS";

        var features = new List<StrategyEngine.SymbolFeatures>();
        foreach (var kv in barMap)
        {
            var upTo = kv.Value
                .Where(c => DateOnly.FromDateTime(c.TimestampIst) < tradeDate ||
                            (DateOnly.FromDateTime(c.TimestampIst) == tradeDate && c.TimestampIst.TimeOfDay <= signalCutoff))
                .ToList();
            var f = _strategy.ComputeFeatures(kv.Key, upTo, settings.OrbMinutes, tradeDate);
            if (f != null) features.Add(f);
        }

        var run = new ScanRun
        {
            RunTimeIst = nowIst.ToString("yyyy-MM-dd HH:mm:ss"),
            TradeDate = tradeDateStr,
            DataSource = "GITHUB_YAHOO_5M",
            NiftyChangePct = nChg,
            MarketRegime = regime,
            SymbolsScanned = barMap.Count,
            SignalsGenerated = 0,
            DurationMs = 0,
            Mode = isSettleCatchup ? "AUTO_CATCHUP" : "AUTO_SCAN"
        };
        var runId = await _db.InsertScanRunAsync(run);

        var weights = await ComputeLiveWeightsAsync();
        var signals = _strategy.EvaluateIntradayStrategies(runId, features, nChg, settings, weights);
        await EnrichNewsAsync(signals, ct);
        foreach (var s in signals) s.SignalTimeIst = $"{tradeDateStr} 10:15:00";

        var saved = await _db.InsertSignalsAsync(signals);
        await _engine.QueueTradesFromSignalsAsync(saved.Where(s => !s.IsSwing), settings, isDemo: false);

        if (!isSettleCatchup)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"<b>📈 ShareMarketApp — 10:15 IST Scan</b>");
            sb.AppendLine($"Date: <b>{tradeDateStr}</b> | {TelegramNotifier.Esc(settings.UniverseMode)} | Nifty: <b>{nPrice:N0} ({nChg:+0.00;-0.00;0.00}%) {regime}</b>");
            sb.AppendLine();

            var orbPicks = saved.Where(s => s.Strategy == StrategyNames.OrbVwapPro).ToList();
            var otherPicks = saved.Where(s => s.Strategy != StrategyNames.OrbVwapPro).ToList();

            if (orbPicks.Count == 0 && saved.Count == 0)
            {
                sb.AppendLine("No qualifying setups today — staying in cash.");
            }
            else
            {
                if (orbPicks.Count > 0)
                {
                    sb.AppendLine("<b>⭐ ORB + VWAP Pro (Primary):</b>");
                    foreach (var s in orbPicks) sb.AppendLine(FormatSignalLine(s));
                    sb.AppendLine();
                }
                if (otherPicks.Count > 0)
                {
                    sb.AppendLine("<b>Other Strategies (Compare):</b>");
                    foreach (var g in otherPicks.GroupBy(x => x.Strategy))
                    {
                        sb.AppendLine($"<i>{TelegramNotifier.Esc(StrategyNames.DisplayName(g.Key))}</i>");
                        foreach (var s in g) sb.AppendLine(FormatSignalLine(s));
                    }
                }
            }
            if (!string.IsNullOrWhiteSpace(pagesUrl))
                sb.AppendLine($"\n<a href=\"{TelegramNotifier.Esc(pagesUrl)}\">Open iPhone Dashboard</a>");
            await _telegram.SendAsync(sb.ToString(), ct);
        }

        return tradeDate;
    }

    private async Task RunDailyCheckAsync(AppSettings settings, DateTime nowIst, string pagesUrl, CancellationToken ct)
    {
        var todayStr = nowIst.ToString("yyyy-MM-dd");
        var active = (await _db.GetTradesAsync(todayStr, todayStr, activeOnly: true)).Where(t => !t.IsDemo).ToList();
        if (active.Count == 0)
        {
            // Catch up if the 10:15 scan was missed by GitHub cron and market is open
            if (PaperTradingEngine.IsMarketOpenIst(nowIst) && nowIst.TimeOfDay >= new TimeSpan(10, 20, 0) && nowIst.TimeOfDay <= new TimeSpan(14, 55, 0))
            {
                var scanned = await RunDailyScanAsync(settings, nowIst, pagesUrl, isSettleCatchup: true, ct);
                if (scanned != null)
                    active = (await _db.GetTradesAsync(todayStr, todayStr, activeOnly: true)).Where(t => !t.IsDemo).ToList();
            }
            if (active.Count == 0)
            {
                _log.LogInformation("No active non-demo trades for {Date}; check done.", todayStr);
                return;
            }
        }

        var symbols = active.Select(t => t.Symbol).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var barMap = await Fetch5mBarsAsync(symbols, "5d", ct);
        var entryCutoff = TimeSpan.TryParse(settings.EntryCutoffTime, out var ec) ? ec : new TimeSpan(11, 30, 0);
        var sqOff = TimeSpan.TryParse(settings.SquareOffTime, out var sq) ? sq : new TimeSpan(15, 15, 0);
        var events = new List<string>();

        foreach (var t in active)
        {
            if (!DateOnly.TryParse(t.TradeDate, out var td)) continue;
            if (!barMap.TryGetValue(t.Symbol, out var allBars)) continue;
            var after1015 = allBars.Where(c => DateOnly.FromDateTime(c.TimestampIst) == td && c.TimestampIst.TimeOfDay > new TimeSpan(10, 15, 0))
                .OrderBy(c => c.TimestampIst).ToList();
            if (after1015.Count == 0) continue;

            var prevStatus = t.Status;
            EvaluateTradeProgress(t, after1015, entryCutoff, sqOff, settings, allowEodFallback: false);
            await _db.UpdateTradeAsync(t);

            if (t.Status != prevStatus)
            {
                var icon = t.Status.StartsWith("CLOSED_", StringComparison.Ordinal)
                    ? (t.NetPnl >= 0 ? "✅" : "🛑")
                    : (t.Status == "OPEN" ? "▶️" : "⏳");
                var pnlText = t.Status.StartsWith("CLOSED_", StringComparison.Ordinal) ? $" Net <b>₹{t.NetPnl:+0.00;-0.00;0.00}</b> ({t.RMultiple:+0.00;-0.00;0.00}R)" : "";
                events.Add($"{icon} {ShortStrat(t.Strategy)} <b>{TelegramNotifier.Esc(t.Symbol)}</b> {t.Direction}: {prevStatus} → <b>{t.Status}</b>{pnlText}");
            }
        }

        // Send Telegram update when status changed (avoid spamming unchanged checks)
        if (events.Count > 0)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"<b>🔄 ShareMarketApp — {nowIst:HH:mm} IST Update</b>");
            foreach (var e in events) sb.AppendLine(e);
            var openNow = (await _db.GetTradesAsync(todayStr, todayStr)).Where(t => !t.IsDemo && t.Status is "OPEN" or "PARTIAL_OPEN").ToList();
            if (openNow.Count > 0)
                sb.AppendLine($"\nOpen unrealized: <b>₹{openNow.Sum(x => x.UnrealizedPnl):+0.00;-0.00;0.00}</b> ({openNow.Count} open)");
            if (!string.IsNullOrWhiteSpace(pagesUrl))
                sb.AppendLine($"<a href=\"{TelegramNotifier.Esc(pagesUrl)}\">Open iPhone Dashboard</a>");
            await _telegram.SendAsync(sb.ToString(), ct);
        }
    }

    private async Task RunDailySettleAsync(AppSettings settings, DateTime nowIst, string pagesUrl, CancellationToken ct)
    {
        var todayStr = nowIst.ToString("yyyy-MM-dd");
        var allToday = (await _db.GetTradesAsync(todayStr, todayStr)).Where(t => !t.IsDemo).ToList();
        if (allToday.Count == 0)
        {
            var scanned = await RunDailyScanAsync(settings, nowIst, pagesUrl, isSettleCatchup: true, ct);
            if (scanned == null)
            {
                _log.LogInformation("No trading session for {Date}; skipping EOD settle.", todayStr);
                return;
            }
            allToday = (await _db.GetTradesAsync(todayStr, todayStr)).Where(t => !t.IsDemo).ToList();
        }

        var active = allToday.Where(t => t.Status is "PENDING_TRIGGER" or "OPEN" or "PARTIAL_OPEN").ToList();
        if (active.Count > 0)
        {
            var symbols = active.Select(t => t.Symbol).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var barMap = await Fetch5mBarsAsync(symbols, "5d", ct);
            var entryCutoff = TimeSpan.TryParse(settings.EntryCutoffTime, out var ec) ? ec : new TimeSpan(11, 30, 0);
            var sqOff = TimeSpan.TryParse(settings.SquareOffTime, out var sq) ? sq : new TimeSpan(15, 15, 0);

            foreach (var t in active)
            {
                if (!DateOnly.TryParse(t.TradeDate, out var td)) continue;
                if (!barMap.TryGetValue(t.Symbol, out var allBars)) continue;
                var after1015 = allBars.Where(c => DateOnly.FromDateTime(c.TimestampIst) == td && c.TimestampIst.TimeOfDay > new TimeSpan(10, 15, 0))
                    .OrderBy(c => c.TimestampIst).ToList();
                if (after1015.Count == 0) continue;

                EvaluateTradeProgress(t, after1015, entryCutoff, sqOff, settings, allowEodFallback: true);
                await _db.UpdateTradeAsync(t);
            }
        }

        var finalToday = (await _db.GetTradesAsync(todayStr, todayStr)).Where(t => !t.IsDemo).ToList();
        var closed = finalToday.Where(t => t.Status.StartsWith("CLOSED_", StringComparison.Ordinal)).ToList();
        var summaries = PaperTradingEngine.BuildStrategySummaries(finalToday, settings.TotalCapital);

        var sb = new StringBuilder();
        sb.AppendLine($"<b>📊 ShareMarketApp — EOD Summary ({todayStr})</b>");
        sb.AppendLine($"Closed: <b>{closed.Count}</b> | Wins: <b>{closed.Count(t => t.NetPnl > 0)}</b> | Losses: <b>{closed.Count(t => t.NetPnl <= 0)}</b>");
        sb.AppendLine($"Total Net: <b>₹{closed.Sum(t => t.NetPnl):+0.00;-0.00;0.00}</b> (Fees ₹{closed.Sum(t => t.Fees):F2}, Slip ₹{closed.Sum(t => t.SlippageCost):F2})\n");

        foreach (var s in summaries.Where(x => x.TotalTrades > 0).OrderByDescending(x => x.NetPnl))
            sb.AppendLine($"• <b>{ShortStrat(s.Strategy)}</b>: ₹{s.NetPnl:+0.00;-0.00;0.00} ({s.Wins}W/{s.Losses}L, {s.AvgR:+0.00;-0.00;0.00}R)");

        if (!string.IsNullOrWhiteSpace(pagesUrl))
            sb.AppendLine($"\n<a href=\"{TelegramNotifier.Esc(pagesUrl)}\">Open iPhone Dashboard</a>");
        await _telegram.SendAsync(sb.ToString(), ct);
    }

    private async Task<ConcurrentDictionary<string, List<Candle>>> Fetch5mBarsAsync(IReadOnlyList<string> symbols, string range, CancellationToken ct)
    {
        var map = new ConcurrentDictionary<string, List<Candle>>(StringComparer.OrdinalIgnoreCase);
        using var sem = new SemaphoreSlim(symbols.Count > 100 ? 12 : 8);
        var tasks = symbols.Select(async sym =>
        {
            await sem.WaitAsync(ct);
            try
            {
                var bars = await _marketData.GetCandlesAsync(sym, "5m", range, ct);
                if (bars.Count > 0) map[sym] = bars;
            }
            catch { }
            finally { sem.Release(); }
        });
        await Task.WhenAll(tasks);
        return map;
    }

    private static void EvaluateTradeProgress(PaperTrade t, List<Candle> bars, TimeSpan entryCutoff, TimeSpan sqOff, AppSettings settings, bool allowEodFallback)
    {
        bool isLong = t.Direction == "LONG";
        decimal slipPct = settings.IncludeCharges ? settings.SlippagePct : 0m;
        t.LastPrice = bars[^1].Close;

        // Fresh chronological simulation from 10:15 prevents double-booking across repeated check runs
        t.GrossPnl = 0m; t.Fees = 0m; t.SlippageCost = 0m; t.NetPnl = 0m; t.UnrealizedPnl = 0m;
        t.T1BookedQty = 0; t.T1ExitPrice = null; t.T1ExitTimeIst = null;
        t.RemainingQty = t.InitialQty; t.CurrentStopLoss = t.InitialStopLoss;
        t.EntryPrice = null; t.EntryTimeIst = null; t.ExitPrice = null; t.ExitTimeIst = null;
        t.Status = "PENDING_TRIGGER"; t.ExitReason = ""; t.RMultiple = 0m;

        int entryIdx = -1;
        decimal rawEntry = 0m;
        for (int i = 0; i < bars.Count; i++)
        {
            var b = bars[i];
            var tod = b.TimestampIst.TimeOfDay;
            if (tod > entryCutoff || tod >= sqOff) break;
            if (isLong ? b.High >= t.TriggerPrice : b.Low <= t.TriggerPrice)
            {
                rawEntry = isLong ? Math.Max(t.TriggerPrice, b.Open) : Math.Min(t.TriggerPrice, b.Open);
                t.EntryPrice = FeeCalculator.ApplyEntrySlippage(rawEntry, t.Direction, slipPct);
                t.EntryTimeIst = b.TimestampIst.ToString("yyyy-MM-dd HH:mm:ss");
                t.RunningExtreme = rawEntry;
                t.CapitalAllocated = Math.Round(t.EntryPrice.Value * t.InitialQty, 2);
                t.Status = "OPEN";
                entryIdx = i;
                break;
            }
        }

        if (entryIdx < 0)
        {
            if (allowEodFallback || bars[^1].TimestampIst.TimeOfDay > entryCutoff)
            {
                t.Status = "EXPIRED";
                t.ExitReason = $"Trigger not hit before {entryCutoff:hh\\:mm}";
            }
            return;
        }

        var eb = bars[entryIdx];
        if (isLong ? eb.Low <= t.CurrentStopLoss : eb.High >= t.CurrentStopLoss)
        {
            SettleClose(t, rawEntry, t.CurrentStopLoss, eb.TimestampIst.ToString("yyyy-MM-dd HH:mm:ss"), "CLOSED_SL", "Stop-Loss hit (entry bar)", settings);
            return;
        }
        t.RunningExtreme = isLong ? Math.Max(rawEntry, eb.High) : Math.Min(rawEntry, eb.Low);

        for (int i = entryIdx + 1; i < bars.Count; i++)
        {
            var b = bars[i];
            var ts = b.TimestampIst.ToString("yyyy-MM-dd HH:mm:ss");
            t.LastPrice = b.Close;

            if (b.TimestampIst.TimeOfDay >= sqOff)
            {
                SettleClose(t, rawEntry, b.Close, ts, "CLOSED_EOD", $"Auto Square-Off ({settings.SquareOffTime} IST)", settings);
                return;
            }

            if (t.Status == "OPEN")
            {
                bool hitSl = isLong ? b.Low <= t.CurrentStopLoss : b.High >= t.CurrentStopLoss;
                bool hitT1 = isLong ? b.High >= t.Target1 : b.Low <= t.Target1;
                if (hitSl)
                {
                    var rawSl = isLong ? Math.Min(t.CurrentStopLoss, b.Open) : Math.Max(t.CurrentStopLoss, b.Open);
                    SettleClose(t, rawEntry, rawSl, ts, "CLOSED_SL", "Stop-Loss hit", settings);
                    return;
                }
                if (hitT1)
                {
                    var rawT1 = isLong ? Math.Max(t.Target1, b.Open) : Math.Min(t.Target1, b.Open);
                    if (t.ExitModel == "FIXED_TARGET" || t.InitialQty <= 1)
                    {
                        SettleClose(t, rawEntry, rawT1, ts, "CLOSED_TARGET", "Target hit", settings);
                        return;
                    }
                    int half = t.InitialQty / 2;
                    var entryFill = t.EntryPrice ?? rawEntry;
                    var tFill = FeeCalculator.ApplyExitSlippage(rawT1, t.Direction, slipPct);
                    t.T1BookedQty = half;
                    t.RemainingQty = t.InitialQty - half;
                    t.T1ExitPrice = tFill;
                    t.T1ExitTimeIst = ts;
                    t.GrossPnl = Math.Round((isLong ? rawT1 - rawEntry : rawEntry - rawT1) * half, 2);
                    t.Fees = settings.IncludeCharges
                        ? FeeCalculator.CalculateLegCharges(entryFill, t.InitialQty, !isLong) + FeeCalculator.CalculateLegCharges(tFill, half, isLong)
                        : 0m;
                    t.SlippageCost = settings.IncludeCharges
                        ? (Math.Abs(entryFill - rawEntry) + Math.Abs(rawT1 - tFill)) * half
                        : 0m;
                    t.NetPnl = Math.Round(t.GrossPnl - t.Fees - t.SlippageCost, 2);
                    t.CurrentStopLoss = settings.IncludeCharges
                        ? FeeCalculator.BreakevenExitPrice(entryFill, t.Direction, t.RemainingQty, slipPct)
                        : Math.Round(rawEntry, 2);
                    t.Status = "PARTIAL_OPEN";
                    if (isLong ? b.Close <= t.CurrentStopLoss : b.Close >= t.CurrentStopLoss)
                    {
                        SettleClose(t, rawEntry, b.Close, ts, "CLOSED_TRAIL", "BE stop hit (T1 bar reversal)", settings);
                        return;
                    }
                }
                t.RunningExtreme = isLong ? Math.Max(t.RunningExtreme ?? b.High, b.High) : Math.Min(t.RunningExtreme ?? b.Low, b.Low);
            }
            else if (t.Status == "PARTIAL_OPEN")
            {
                t.RunningExtreme = isLong ? Math.Max(t.RunningExtreme ?? b.High, b.High) : Math.Min(t.RunningExtreme ?? b.Low, b.Low);
                var trail = isLong ? Math.Round(t.RunningExtreme.Value - 3m * t.Atr, 2) : Math.Round(t.RunningExtreme.Value + 3m * t.Atr, 2);
                t.CurrentStopLoss = isLong ? Math.Max(t.CurrentStopLoss, trail) : Math.Min(t.CurrentStopLoss, trail);
                if (isLong ? b.Low <= t.CurrentStopLoss : b.High >= t.CurrentStopLoss)
                {
                    var rawTr = isLong ? Math.Min(t.CurrentStopLoss, b.Open) : Math.Max(t.CurrentStopLoss, b.Open);
                    SettleClose(t, rawEntry, rawTr, ts, "CLOSED_TRAIL", "Chandelier trail hit", settings);
                    return;
                }
            }
        }

        if (allowEodFallback)
        {
            var last = bars[^1];
            SettleClose(t, rawEntry, last.Close, last.TimestampIst.ToString("yyyy-MM-dd HH:mm:ss"), "CLOSED_EOD", "Session close", settings);
        }
        else
        {
            var entryFill = t.EntryPrice ?? rawEntry;
            t.UnrealizedPnl = Math.Round((isLong ? bars[^1].Close - entryFill : entryFill - bars[^1].Close) * t.RemainingQty, 2);
        }
    }

    private static void SettleClose(PaperTrade t, decimal rawEntry, decimal rawExit, string ts, string status, string reason, AppSettings settings)
    {
        bool isLong = t.Direction == "LONG";
        decimal slipPct = settings.IncludeCharges ? settings.SlippagePct : 0m;
        decimal entryFill = t.EntryPrice ?? rawEntry;
        decimal exitFill = FeeCalculator.ApplyExitSlippage(rawExit, t.Direction, slipPct);
        int qty = Math.Max(0, t.RemainingQty);

        decimal legGross = (isLong ? rawExit - rawEntry : rawEntry - rawExit) * qty;
        decimal entryFee = (t.T1BookedQty == 0 && settings.IncludeCharges) ? FeeCalculator.CalculateLegCharges(entryFill, t.InitialQty, !isLong) : 0m;
        decimal exitFee = settings.IncludeCharges ? FeeCalculator.CalculateLegCharges(exitFill, qty, isLong) : 0m;
        decimal legSlip = settings.IncludeCharges ? (Math.Abs(entryFill - rawEntry) + Math.Abs(rawExit - exitFill)) * qty : 0m;

        t.GrossPnl = Math.Round(t.GrossPnl + legGross, 2);
        t.Fees = Math.Round(t.Fees + entryFee + exitFee, 2);
        t.SlippageCost = Math.Round(t.SlippageCost + legSlip, 2);
        t.NetPnl = Math.Round(t.GrossPnl - t.Fees - t.SlippageCost, 2);
        t.UnrealizedPnl = 0m;
        t.RemainingQty = 0;
        t.ExitPrice = exitFill;
        t.LastPrice = exitFill;
        t.ExitTimeIst = ts;
        t.Status = status;
        t.ExitReason = reason;
        var risk = Math.Abs(rawEntry - t.InitialStopLoss) * t.InitialQty;
        t.RMultiple = risk > 0 ? Math.Round(t.NetPnl / risk, 2) : 0m;
    }

    private async Task<Dictionary<string, decimal>> ComputeLiveWeightsAsync()
    {
        var weights = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var trades = (await _db.GetTradesAsync()).Where(t => !t.IsDemo).ToList();
        foreach (var strat in StrategyNames.BaseIntradayStrategies)
        {
            var recent = trades
                .Where(t => t.Strategy == strat && t.Status.StartsWith("CLOSED_", StringComparison.Ordinal))
                .OrderByDescending(t => t.ExitTimeIst ?? t.TradeDate)
                .Take(20).ToList();
            weights[strat] = recent.Count < 6 ? 1.0m : Math.Clamp(1.0m + recent.Average(t => t.NetPnl) / 500m, 0.2m, 2.0m);
        }
        return weights;
    }

    private async Task EnrichNewsAsync(List<ScanSignal> signals, CancellationToken ct)
    {
        try
        {
            var syms = signals.Where(s => !s.IsSwing).Select(s => s.Symbol).Distinct(StringComparer.OrdinalIgnoreCase).Take(12).ToList();
            if (syms.Count == 0) return;
            var map = await _news.CheckBatchAsync(syms, ct);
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
        catch { }
    }

    public async Task ExportDashboardSnapshotAsync(string rootDir, AppSettings settings, CancellationToken ct = default)
    {
        var outDir = Path.Combine(rootDir, "docs", "data");
        Directory.CreateDirectory(outDir);

        var nowIst = DatabaseService.NowIst();
        var allTrades = await _db.GetTradesAsync();
        var liveTrades = allTrades.Where(t => !t.IsDemo).ToList();
        var displayTrades = liveTrades.Count > 0 ? liveTrades : allTrades;
        var closed = displayTrades.Where(t => t.Status.StartsWith("CLOSED_", StringComparison.Ordinal)).ToList();

        var latestSignals = await _db.GetLatestSignalsAsync(swingOnly: false);
        var recentRuns = await _db.GetRecentScanRunsAsync(15);
        var btRuns = await _db.GetBacktestRunsAsync(10);

        object? latestBtDetail = null;
        if (btRuns.Count > 0)
        {
            // Prefer latest NIFTY50 run if available, otherwise most recent run
            var pick = btRuns.FirstOrDefault(r => r.UniverseMode == "NIFTY50") ?? btRuns[0];
            latestBtDetail = await _backtest.GetRunDetailAsync(pick.Id);
        }

        var snapshot = new
        {
            generatedAtIst = nowIst.ToString("dd MMM yyyy, HH:mm:ss IST"),
            capital = settings.TotalCapital,
            universeMode = settings.UniverseMode,
            maxPositions = settings.MaxOpenPositionsPerStrategy,
            maxAllocationPct = settings.MaxAllocationPct,
            intradayLeverage = settings.IntradayLeverage,
            slippagePct = settings.SlippagePct,
            usingDemoFallback = liveTrades.Count == 0 && allTrades.Count > 0,
            activeStrategies = settings.ActiveStrategies,
            strategyLabels = StrategyNames.IntradayStrategies.ToDictionary(s => s, StrategyNames.DisplayName),
            latestRun = recentRuns.FirstOrDefault(),
            totals = new
            {
                totalTrades = displayTrades.Count,
                closedTrades = closed.Count,
                openTrades = displayTrades.Count(t => t.Status is "OPEN" or "PARTIAL_OPEN"),
                pendingTrades = displayTrades.Count(t => t.Status == "PENDING_TRIGGER"),
                wins = closed.Count(t => t.NetPnl > 0),
                losses = closed.Count(t => t.NetPnl <= 0),
                winRatePct = closed.Count > 0 ? Math.Round(closed.Count(t => t.NetPnl > 0) * 100m / closed.Count, 1) : 0m,
                grossPnl = Math.Round(closed.Sum(t => t.GrossPnl), 2),
                fees = Math.Round(closed.Sum(t => t.Fees), 2),
                slippage = Math.Round(closed.Sum(t => t.SlippageCost), 2),
                netPnl = Math.Round(closed.Sum(t => t.NetPnl), 2),
                roiPct = settings.TotalCapital > 0 ? Math.Round(closed.Sum(t => t.NetPnl) * 100m / settings.TotalCapital, 2) : 0m
            },
            strategySummaries = PaperTradingEngine.BuildStrategySummaries(displayTrades, settings.TotalCapital),
            equityCurve = PaperTradingEngine.BuildDailyEquityCurve(displayTrades),
            signals = latestSignals.Take(50).ToList(),
            trades = displayTrades.Take(250).ToList(),
            backtestRuns = btRuns,
            featuredBacktest = latestBtDetail
        };

        var jsonPath = Path.Combine(outDir, "dashboard.json");
        await File.WriteAllTextAsync(jsonPath, JsonSerializer.Serialize(snapshot, JsonOut), ct);

        var csv = new StringBuilder();
        csv.AppendLine("Date,Strategy,Symbol,Direction,Status,TriggerPrice,EntryTime,EntryPrice,SL,Target1,Qty,ExitTime,ExitPrice,GrossPnl,Fees,Slippage,NetPnl,RMultiple,ExitReason,IsDemo");
        foreach (var t in displayTrades)
        {
            var reason = (t.ExitReason ?? "").Replace("\"", "\"\"");
            csv.AppendLine($"{t.TradeDate},{t.Strategy},{t.Symbol},{t.Direction},{t.Status},{t.TriggerPrice},{t.EntryTimeIst},{t.EntryPrice},{t.InitialStopLoss},{t.Target1},{t.InitialQty},{t.ExitTimeIst},{t.ExitPrice},{t.GrossPnl},{t.Fees},{t.SlippageCost},{t.NetPnl},{t.RMultiple},\"{reason}\",{t.IsDemo}");
        }
        await File.WriteAllTextAsync(Path.Combine(outDir, "trades.csv"), csv.ToString(), ct);
        _log.LogInformation("Exported GitHub Pages dashboard snapshot to {Path} ({Bytes} bytes).", jsonPath, new FileInfo(jsonPath).Length);
    }

    private static string FormatSignalLine(ScanSignal s)
    {
        var newsTag = s.NewsRisk switch
        {
            "RED_FLAG" => " ⚠️<b>RED</b>",
            "WATCH" => " 🟡WATCH",
            "CLEAR" => " 🟢CLEAR",
            _ => ""
        };
        return $"• <b>{TelegramNotifier.Esc(s.Symbol)}</b> {s.Direction} | Trig ₹{s.TriggerPrice:F2} | SL ₹{s.StopLoss:F2} | Tgt ₹{s.Target1:F2} | Qty {s.SuggestedQty}{newsTag}";
    }

    private static string ShortStrat(string code) => code switch
    {
        StrategyNames.OrbVwapPro => "ORB+VWAP",
        StrategyNames.OrbSipCrabel => "SIP+NR7",
        StrategyNames.UnifiedPro => "UnifiedPro",
        StrategyNames.ChatGptV2 => "ChatGPT V2",
        StrategyNames.ClaudeTop5 => "Claude Top5",
        StrategyNames.AdaptiveBrain => "Brain",
        _ => code
    };
}
