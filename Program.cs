using System.Net;
using System.Net.Sockets;
using System.Text;
using ShareMarketApp.Data;
using ShareMarketApp.Models;
using ShareMarketApp.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHttpClient("MarketData", client =>
{
    client.Timeout = TimeSpan.FromSeconds(25);
}).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    // Prefer IPv4 to avoid hangs/timeouts on networks where IPv6 routes are dropped
    ConnectCallback = async (context, ct) =>
    {
        var entry = await Dns.GetHostEntryAsync(context.DnsEndPoint.Host, AddressFamily.InterNetwork, ct);
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(entry.AddressList, context.DnsEndPoint.Port, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
});

builder.Services.AddSingleton<DatabaseService>();
builder.Services.AddSingleton<MarketDataService>();
builder.Services.AddSingleton<UniverseService>();
builder.Services.AddSingleton<StrategyEngine>();
builder.Services.AddSingleton<NewsRiskService>();
builder.Services.AddSingleton<TelegramNotifier>();
builder.Services.AddSingleton<PaperTradingEngine>();
builder.Services.AddSingleton<BacktestEngine>();
builder.Services.AddSingleton<AutomationRunner>();

// Headless CLI mode for GitHub Actions cron (do not start web server or background loop)
var autoIdx = Array.FindIndex(args, a => a.Equals("--auto-run", StringComparison.OrdinalIgnoreCase));
var disableAutoEngine = string.Equals(builder.Configuration["DisableAutoEngine"], "true", StringComparison.OrdinalIgnoreCase);
if (autoIdx < 0 && !disableAutoEngine)
    builder.Services.AddHostedService<AutoTradingHostedService>();

var app = builder.Build();

// Ensure SQLite DB schema and defaults exist on startup
var dbInit = app.Services.GetRequiredService<DatabaseService>();
await dbInit.InitializeAsync();

if (autoIdx >= 0)
{
    var mode = autoIdx + 1 < args.Length ? args[autoIdx + 1] : "export";
    var runner = app.Services.GetRequiredService<AutomationRunner>();
    var exitCode = await runner.RunAsync(mode);
    Environment.Exit(exitCode);
    return;
}

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/guide", (IWebHostEnvironment env) =>
{
    var path = Path.Combine(env.ContentRootPath, "USER_GUIDE.html");
    return File.Exists(path)
        ? Results.File(path, "text/html; charset=utf-8")
        : Results.NotFound("USER_GUIDE.html not found.");
});

app.MapGet("/deploy-guide", (IWebHostEnvironment env) =>
{
    var path = Path.Combine(env.ContentRootPath, "DEPLOY_ORACLE_FREE.html");
    return File.Exists(path)
        ? Results.File(path, "text/html; charset=utf-8")
        : Results.NotFound("DEPLOY_ORACLE_FREE.html not found.");
});

app.MapGet("/api/backup/db", async (DatabaseService db) =>
{
    var tempFile = await db.CreateBackupSnapshotAsync();
    try
    {
        var bytes = await File.ReadAllBytesAsync(tempFile);
        var filename = $"sharemarket_{DatabaseService.NowIst():yyyyMMdd_HHmm}.db";
        return Results.File(bytes, "application/octet-stream", filename);
    }
    finally
    {
        try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
    }
});

app.MapPost("/api/universe/refresh", async (DatabaseService db, UniverseService universe, CancellationToken ct) =>
{
    var settings = await db.GetSettingsAsync();
    var symbols = await universe.GetSymbolsAsync(settings.UniverseMode, ct);
    return Results.Ok(new { ok = true, mode = settings.UniverseMode, count = symbols.Count });
});

// ------------------------------------------------------------------
// STATUS & HEALTH
// ------------------------------------------------------------------
app.MapGet("/api/status", async (DatabaseService db, MarketDataService md, PaperTradingEngine engine) =>
{
    var settings = await db.GetSettingsAsync();
    var nowIst = DatabaseService.NowIst();
    var today = nowIst.ToString("yyyy-MM-dd");
    var todayTrades = await db.GetTradesAsync(today, today);
    var closed = todayTrades.Where(t => t.Status.StartsWith("CLOSED_", StringComparison.Ordinal)).ToList();
    var todaySignals = await db.GetLatestSignalsAsync(swingOnly: false);
    var marketOpen = PaperTradingEngine.IsMarketOpenIst(nowIst);

    return Results.Ok(new EngineStatus
    {
        IsRunning = !disableAutoEngine && settings.AutoEngineEnabled,
        IsMarketOpen = marketOpen,
        CurrentTimeIst = nowIst.ToString("dd MMM yyyy, HH:mm:ss IST"),
        MarketStatusText = marketOpen ? "NSE LIVE" : "MARKET CLOSED",
        ActiveProvider = md.ActiveSourceLabel,
        ProviderHealth = md.LastHealthMessage,
        LastScanTimeIst = engine.LastScanTimeIst,
        LastMonitorTimeIst = engine.LastMonitorTimeIst,
        LastMessage = disableAutoEngine && string.IsNullOrWhiteSpace(engine.LastScanTimeIst)
            ? "GitHub Mirror Mode (auto-engine disabled on IIS)"
            : engine.LastMessage,
        NiftyPrice = engine.NiftyPrice,
        NiftyChangePct = engine.NiftyChangePct,
        MarketRegime = engine.MarketRegime,
        TodaySignals = todaySignals.Count,
        TodayOpenTrades = todayTrades.Count(t => t.Status is "OPEN" or "PARTIAL_OPEN"),
        TodayPendingTrades = todayTrades.Count(t => t.Status == "PENDING_TRIGGER"),
        TodayClosedTrades = closed.Count,
        TodayNetPnl = Math.Round(closed.Sum(t => t.NetPnl), 2),
        TodayGrossPnl = Math.Round(closed.Sum(t => t.GrossPnl), 2),
        TodayFees = Math.Round(closed.Sum(t => t.Fees), 2),
        UniverseMode = settings.UniverseMode,
        ScanProgressDone = engine.ScanProgressDone,
        ScanProgressTotal = engine.ScanProgressTotal,
        IsScanning = engine.IsScanning
    });
});

app.MapGet("/api/news", async (string? symbol, NewsRiskService news, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(symbol)) return Results.BadRequest(new { error = "symbol is required." });
    var report = await news.CheckSymbolAsync(symbol, ct);
    return Results.Ok(report);
});

app.MapPost("/api/provider/check", async (DatabaseService db, MarketDataService md, CancellationToken ct) =>
{
    var settings = await db.GetSettingsAsync();
    var health = await md.CheckHealthAsync(settings, ct);
    return Results.Ok(health);
});

// ------------------------------------------------------------------
// SETTINGS (Editable Capital, Strategy Rules, Provider/Kite config)
// ------------------------------------------------------------------
app.MapGet("/api/settings", async (DatabaseService db) =>
{
    var s = await db.GetSettingsAsync();
    return Results.Ok(new
    {
        settings = s,
        dbPath = db.DatabaseFilePath
    });
});

app.MapPut("/api/settings", async (AppSettings incoming, DatabaseService db) =>
{
    if (incoming.TotalCapital < 1000m)
        return Results.BadRequest(new { error = "Total capital must be at least ₹1,000." });

    incoming.RiskPerTradePct = Math.Clamp(incoming.RiskPerTradePct, 0.1m, 10m);
    incoming.MaxAllocationPct = Math.Clamp(incoming.MaxAllocationPct, 5m, 100m);
    incoming.IntradayLeverage = Math.Clamp(incoming.IntradayLeverage, 1.0m, 5.0m);
    incoming.MaxOpenPositionsPerStrategy = Math.Clamp(incoming.MaxOpenPositionsPerStrategy, 1, 20);
    incoming.OrbMinutes = incoming.OrbMinutes >= 30 ? 30 : 15;
    incoming.ScanIntervalSeconds = Math.Clamp(incoming.ScanIntervalSeconds, 30, 600);
    incoming.MonitorIntervalSeconds = Math.Clamp(incoming.MonitorIntervalSeconds, 10, 120);
    incoming.SlippagePct = Math.Clamp(incoming.SlippagePct, 0m, 1m);

    if (incoming.ActiveStrategies == null || incoming.ActiveStrategies.Count == 0)
        incoming.ActiveStrategies = StrategyNames.IntradayStrategies.ToList();

    await db.SaveSettingsAsync(incoming);
    return Results.Ok(new { ok = true, settings = incoming });
});

// ------------------------------------------------------------------
// SCANNER & SIGNALS
// ------------------------------------------------------------------
app.MapPost("/api/scan", async (bool? includeSwing, PaperTradingEngine engine, CancellationToken ct) =>
{
    var run = await engine.RunScanAsync("MANUAL", includeSwing ?? false, ct);
    return Results.Ok(run);
});

app.MapPost("/api/scan/swing", async (PaperTradingEngine engine, CancellationToken ct) =>
{
    var run = await engine.RunScanAsync("SWING_SCAN", includeSwing: true, ct);
    return Results.Ok(run);
});

app.MapGet("/api/signals", async (string? date, string? strategy, bool? swingOnly, DatabaseService db) =>
{
    var list = await db.GetLatestSignalsAsync(date, strategy, swingOnly ?? false);
    var runs = await db.GetRecentScanRunsAsync(10);
    return Results.Ok(new { signals = list, recentRuns = runs });
});

// Queue a specific signal manually into paper trades
app.MapPost("/api/signals/{id:long}/queue", async (long id, DatabaseService db, PaperTradingEngine engine) =>
{
    var all = await db.GetLatestSignalsAsync(swingOnly: false);
    var sig = all.FirstOrDefault(s => s.Id == id);
    if (sig == null) return Results.NotFound(new { error = "Signal not found in latest scan." });
    var settings = await db.GetSettingsAsync();
    await engine.QueueTradesFromSignalsAsync([sig], settings, isDemo: false);
    return Results.Ok(new { ok = true, symbol = sig.Symbol, strategy = sig.Strategy });
});

// ------------------------------------------------------------------
// PAPER TRADES, AUTO MONITOR, SQUARE-OFF & REPLAY
// ------------------------------------------------------------------
app.MapGet("/api/trades", async (string? from, string? to, string? strategy, string? status, bool? activeOnly, DatabaseService db) =>
{
    var settings = await db.GetSettingsAsync();
    var trades = await db.GetTradesAsync(from, to, strategy, status, activeOnly ?? false);
    var summaries = PaperTradingEngine.BuildStrategySummaries(trades, settings.TotalCapital);
    return Results.Ok(new { trades, strategySummaries = summaries, capital = settings.TotalCapital });
});

app.MapPost("/api/trades/monitor", async (PaperTradingEngine engine, CancellationToken ct) =>
{
    var updated = await engine.MonitorOpenTradesAsync(ct);
    return Results.Ok(new { ok = true, updated });
});

app.MapPost("/api/trades/square-off", async (PaperTradingEngine engine, CancellationToken ct) =>
{
    var count = await engine.ForceSquareOffAllAsync(ct);
    return Results.Ok(new { ok = true, squaredOff = count });
});

app.MapPost("/api/replay/latest-day", async (PaperTradingEngine engine, CancellationToken ct) =>
{
    var result = await engine.RunLatestDayReplayAsync(ct);
    return Results.Ok(result);
});

app.MapGet("/api/trades/export.csv", async (string? from, string? to, string? strategy, DatabaseService db) =>
{
    var trades = await db.GetTradesAsync(from, to, strategy);
    var sb = new StringBuilder();
    sb.AppendLine("Id,Date,Strategy,Symbol,Direction,Status,TriggerPrice,EntryTime,EntryPrice,SL,CurrentSL,Target1,InitialQty,RemainingQty,ExitTime,ExitPrice,GrossPnl,Fees,Slippage,NetPnl,RMultiple,ExitReason,IsDemo");
    foreach (var t in trades)
    {
        var reason = t.ExitReason.Replace("\"", "\"\"");
        sb.AppendLine($"{t.Id},{t.TradeDate},{t.Strategy},{t.Symbol},{t.Direction},{t.Status},{t.TriggerPrice},{t.EntryTimeIst},{t.EntryPrice},{t.InitialStopLoss},{t.CurrentStopLoss},{t.Target1},{t.InitialQty},{t.RemainingQty},{t.ExitTimeIst},{t.ExitPrice},{t.GrossPnl},{t.Fees},{t.SlippageCost},{t.NetPnl},{t.RMultiple},\"{reason}\",{t.IsDemo}");
    }
    return Results.File(Encoding.UTF8.GetBytes(sb.ToString()), "text/csv", $"paper_trades_{DatabaseService.NowIst():yyyyMMdd}.csv");
});

// ------------------------------------------------------------------
// REPORTS: DAILY / WEEKLY / MONTHLY
// ------------------------------------------------------------------
app.MapGet("/api/reports", async (string? period, string? strategy, DatabaseService db) =>
{
    var settings = await db.GetSettingsAsync();
    var now = DatabaseService.NowIst();
    string? fromDate = (period ?? "WEEK").ToUpperInvariant() switch
    {
        "DAY" => now.ToString("yyyy-MM-dd"),
        "WEEK" => now.AddDays(-6).ToString("yyyy-MM-dd"),
        "MONTH" => now.AddDays(-29).ToString("yyyy-MM-dd"),
        "ALL" => null,
        _ => now.AddDays(-6).ToString("yyyy-MM-dd")
    };

    var trades = await db.GetTradesAsync(fromDate, null, strategy);
    var closed = trades.Where(t => t.Status.StartsWith("CLOSED_", StringComparison.Ordinal)).ToList();
    var summaries = PaperTradingEngine.BuildStrategySummaries(trades, settings.TotalCapital);
    var equity = PaperTradingEngine.BuildDailyEquityCurve(trades);

    // Group Long vs Short
    var longs = closed.Where(t => t.Direction == "LONG").ToList();
    var shorts = closed.Where(t => t.Direction == "SHORT").ToList();

    // If DAY filter returns 0 trades (e.g. weekend), surface latest available date for convenience
    var latestAvailableDate = (await db.GetTradesAsync()).Select(t => t.TradeDate).OrderByDescending(d => d).FirstOrDefault();

    return Results.Ok(new
    {
        period = (period ?? "WEEK").ToUpperInvariant(),
        fromDate,
        latestAvailableDate,
        capital = settings.TotalCapital,
        totals = new
        {
            totalTrades = trades.Count,
            closedTrades = closed.Count,
            wins = closed.Count(t => t.NetPnl > 0),
            losses = closed.Count(t => t.NetPnl <= 0),
            winRatePct = closed.Count > 0 ? Math.Round(closed.Count(t => t.NetPnl > 0) * 100m / closed.Count, 1) : 0m,
            grossPnl = Math.Round(closed.Sum(t => t.GrossPnl), 2),
            fees = Math.Round(closed.Sum(t => t.Fees), 2),
            slippage = Math.Round(closed.Sum(t => t.SlippageCost), 2),
            netPnl = Math.Round(closed.Sum(t => t.NetPnl), 2),
            avgR = closed.Count > 0 ? Math.Round(closed.Average(t => t.RMultiple), 2) : 0m,
            roiPct = settings.TotalCapital > 0 ? Math.Round(closed.Sum(t => t.NetPnl) * 100m / settings.TotalCapital, 2) : 0m,
            longNetPnl = Math.Round(longs.Sum(t => t.NetPnl), 2),
            longCount = longs.Count,
            shortNetPnl = Math.Round(shorts.Sum(t => t.NetPnl), 2),
            shortCount = shorts.Count
        },
        strategySummaries = summaries,
        equityCurve = equity,
        bestTrades = closed.OrderByDescending(t => t.NetPnl).Take(5).ToList(),
        worstTrades = closed.OrderBy(t => t.NetPnl).Take(5).ToList()
    });
});

// ------------------------------------------------------------------
// IMPROVEMENT LAB (Weekly review log & experiments)
// ------------------------------------------------------------------
app.MapGet("/api/notes", async (string? status, string? strategy, DatabaseService db) =>
{
    var notes = await db.GetNotesAsync(status, strategy);
    return Results.Ok(new { notes, currentWeek = DatabaseService.GetIsoWeekLabel(DatabaseService.NowIst()) });
});

app.MapPost("/api/notes", async (ImprovementNote note, DatabaseService db) =>
{
    if (string.IsNullOrWhiteSpace(note.Title))
        return Results.BadRequest(new { error = "Title is required." });
    note.Id = await db.InsertNoteAsync(note);
    return Results.Ok(note);
});

app.MapPut("/api/notes/{id:long}", async (long id, ImprovementNote note, DatabaseService db) =>
{
    note.Id = id;
    await db.UpdateNoteAsync(note);
    return Results.Ok(note);
});

app.MapDelete("/api/notes/{id:long}", async (long id, DatabaseService db) =>
{
    await db.DeleteNoteAsync(id);
    return Results.Ok(new { ok = true });
});

app.MapGet("/api/notes/export.md", async (DatabaseService db) =>
{
    var notes = await db.GetNotesAsync();
    var sb = new StringBuilder();
    sb.AppendLine("# ShareMarketApp — Improvement Lab Weekly Log");
    sb.AppendLine($"Exported: {DatabaseService.NowIst():dd MMM yyyy HH:mm IST}");
    sb.AppendLine();
    foreach (var n in notes)
    {
        sb.AppendLine($"## [{n.WeekLabel}] {n.Title} ({n.Status} | {n.Priority})");
        sb.AppendLine($"- **Strategy:** {n.Strategy} | **Category:** {n.Category}");
        if (!string.IsNullOrWhiteSpace(n.MetricsSnapshot)) sb.AppendLine($"- **Metrics:** {n.MetricsSnapshot}");
        if (!string.IsNullOrWhiteSpace(n.Observation)) sb.AppendLine($"- **Observation:** {n.Observation}");
        if (!string.IsNullOrWhiteSpace(n.Hypothesis)) sb.AppendLine($"- **Hypothesis:** {n.Hypothesis}");
        if (!string.IsNullOrWhiteSpace(n.ActionItem)) sb.AppendLine($"- **Action Item:** {n.ActionItem}");
        if (!string.IsNullOrWhiteSpace(n.ReviewOutcome)) sb.AppendLine($"- **Outcome:** {n.ReviewOutcome}");
        sb.AppendLine();
    }
    return Results.File(Encoding.UTF8.GetBytes(sb.ToString()), "text/markdown", "improvement_lab_log.md");
});

// ------------------------------------------------------------------
// MULTI-DAY BACKTESTER (1W / 1M / 2M max Yahoo 5m history = 60 calendar days)
// ------------------------------------------------------------------
app.MapGet("/api/backtest/progress", (BacktestEngine bt) => Results.Ok(new
{
    isRunning = bt.IsRunning,
    done = bt.ProgressDone,
    total = bt.ProgressTotal,
    message = bt.StatusMessage
}));

app.MapPost("/api/backtest/run", async (int? days, string? universe, string? signalTime, bool? multiScan, BacktestEngine bt, CancellationToken ct) =>
{
    var result = await bt.RunBacktestAsync(days ?? 22, universe, signalTime ?? "10:15", multiScan ?? false, ct);
    return Results.Ok(result);
});

app.MapGet("/api/backtest/runs", async (DatabaseService db) =>
{
    var runs = await db.GetBacktestRunsAsync(30);
    return Results.Ok(new { runs });
});

app.MapGet("/api/backtest/runs/{id:long}", async (long id, BacktestEngine bt) =>
{
    var detail = await bt.GetRunDetailAsync(id);
    return detail == null ? Results.NotFound(new { error = "Backtest run not found." }) : Results.Ok(detail);
});

app.MapDelete("/api/backtest/runs/{id:long}", async (long id, DatabaseService db) =>
{
    await db.DeleteBacktestRunAsync(id);
    return Results.Ok(new { ok = true });
});

app.MapGet("/api/backtest/runs/{id:long}/export.csv", async (long id, DatabaseService db) =>
{
    var trades = await db.GetBacktestTradesAsync(id);
    var sb = new StringBuilder();
    sb.AppendLine("Date,Strategy,Symbol,Direction,Status,SignalPrice,TriggerPrice,StopLoss,Target1,Rvol,Score,EntryTime,EntryPrice,ExitTime,ExitPrice,Qty,GrossPnl,Fees,Slippage,NetPnl,RMultiple,ExitReason");
    foreach (var t in trades)
    {
        var reason = t.ExitReason.Replace("\"", "\"\"");
        sb.AppendLine($"{t.TradeDate},{t.Strategy},{t.Symbol},{t.Direction},{t.Status},{t.SignalPrice},{t.TriggerPrice},{t.StopLoss},{t.Target1},{t.Rvol},{t.Score},{t.EntryTimeIst},{t.EntryPrice},{t.ExitTimeIst},{t.ExitPrice},{t.InitialQty},{t.GrossPnl},{t.Fees},{t.SlippageCost},{t.NetPnl},{t.RMultiple},\"{reason}\"");
    }
    return Results.File(Encoding.UTF8.GetBytes(sb.ToString()), "text/csv", $"backtest_run_{id}.csv");
});

app.Run();
