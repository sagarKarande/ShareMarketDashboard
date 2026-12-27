using ShareMarketApp.Data;

namespace ShareMarketApp.Services;

public sealed class AutoTradingHostedService : BackgroundService
{
    private readonly DatabaseService _db;
    private readonly MarketDataService _marketData;
    private readonly PaperTradingEngine _engine;
    private readonly ILogger<AutoTradingHostedService> _log;

    private DateTime _lastScanUtc = DateTime.MinValue;
    private DateTime _lastMonitorUtc = DateTime.MinValue;

    public AutoTradingHostedService(
        DatabaseService db,
        MarketDataService marketData,
        PaperTradingEngine engine,
        ILogger<AutoTradingHostedService> log)
    {
        _db = db;
        _marketData = marketData;
        _engine = engine;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Warm up provider health check once on startup without blocking app start
        _ = Task.Run(async () =>
        {
            try
            {
                var settings = await _db.GetSettingsAsync();
                await _marketData.CheckHealthAsync(settings, stoppingToken);
            }
            catch (Exception ex) { _log.LogDebug(ex, "Startup provider check skipped"); }
        }, stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var settings = await _db.GetSettingsAsync();
                if (settings.AutoEngineEnabled)
                {
                    var nowIst = DatabaseService.NowIst();
                    var nowUtc = DateTime.UtcNow;

                    // Monitor open/pending trades even right around square-off window
                    var monitorEvery = TimeSpan.FromSeconds(Math.Clamp(settings.MonitorIntervalSeconds, 10, 120));
                    if ((nowUtc - _lastMonitorUtc) >= monitorEvery)
                    {
                        await _engine.MonitorOpenTradesAsync(stoppingToken);
                        _lastMonitorUtc = nowUtc;
                    }

                    // Auto-scan during NSE live hours
                    var scanEvery = TimeSpan.FromSeconds(Math.Clamp(settings.ScanIntervalSeconds, 30, 600));
                    if (PaperTradingEngine.IsMarketOpenIst(nowIst) && (nowUtc - _lastScanUtc) >= scanEvery)
                    {
                        await _engine.RunScanAsync(mode: "LIVE", includeSwing: false, stoppingToken);
                        _lastScanUtc = nowUtc;
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "AutoTradingHostedService tick error");
            }

            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        }
    }
}
