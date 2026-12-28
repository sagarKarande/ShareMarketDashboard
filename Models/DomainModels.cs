namespace ShareMarketApp.Models;

public sealed class AppSettings
{
    public decimal TotalCapital { get; set; } = 100000m;
    public decimal RiskPerTradePct { get; set; } = 1.0m;       // 1% of capital per trade
    public decimal MaxAllocationPct { get; set; } = 50.0m;     // max 50% in one position (Top-2 = ₹50k each on ₹1L)
    public decimal IntradayLeverage { get; set; } = 1.0m;      // 1.0x cash (safe default) up to 5.0x SEBI MIS; 1% risk cap always enforced
    public int MaxOpenPositionsPerStrategy { get; set; } = 2;  // Top-2 highest conviction setups beat diluted Top-5
    public int OrbMinutes { get; set; } = 15;                  // 15 or 30
    public decimal MinRvol { get; set; } = 1.2m;
    public decimal MinOrbRangePct { get; set; } = 0.25m;       // anti-chop filter
    public decimal MaxOrbRangePct { get; set; } = 3.5m;        // avoid overly wide stops
    public string EntryCutoffTime { get; set; } = "11:30";     // IST HH:mm
    public string SquareOffTime { get; set; } = "15:15";       // IST HH:mm
    public bool AllowLong { get; set; } = true;
    public bool AllowShort { get; set; } = true;
    public bool IncludeCharges { get; set; } = true;
    public decimal SlippagePct { get; set; } = 0.05m;          // 0.05% each side
    public bool AutoEngineEnabled { get; set; } = true;
    public int ScanIntervalSeconds { get; set; } = 60;
    public int MonitorIntervalSeconds { get; set; } = 15;
    public string UniverseMode { get; set; } = "NIFTY50"; // NIFTY50 | HIGH_LIQUID_50 | NIFTY500
    public string DataProvider { get; set; } = "NSE_MCP_YAHOO"; // NSE_MCP_YAHOO | YAHOO_ONLY | KITE_CONNECT
    public string NseLiveMcpUrl { get; set; } = "https://mcp.nseindia.in/cmmkt/mcp";
    public string NseBhavcopyMcpUrl { get; set; } = "https://mcp.nseindia.in/bhavcopy/cm/mcp";
    public string KiteApiKey { get; set; } = "";
    public string KiteAccessToken { get; set; } = "";
    public List<string> ActiveStrategies { get; set; } =
    [
        StrategyNames.UnifiedPro,
        StrategyNames.ChatGptV2,
        StrategyNames.ClaudeTop5,
        StrategyNames.OrbVwapPro,
        StrategyNames.OrbSipCrabel,
        StrategyNames.AdaptiveBrain
    ];
}

public static class StrategyNames
{
    public const string UnifiedPro = "UNIFIED_PRO";
    public const string ChatGptV2 = "CHATGPT_V2";
    public const string ClaudeTop5 = "CLAUDE_TOP5";
    public const string OrbVwapPro = "ORB_VWAP_PRO";
    public const string OrbSipCrabel = "ORB_SIP_CRABEL";
    public const string AdaptiveBrain = "ADAPTIVE_BRAIN";
    public const string LongTermSwing = "LONG_TERM_SWING";

    public static readonly string[] IntradayStrategies =
    [
        UnifiedPro, ChatGptV2, ClaudeTop5, OrbVwapPro, OrbSipCrabel, AdaptiveBrain
    ];

    public static readonly string[] BaseIntradayStrategies =
    [
        UnifiedPro, ChatGptV2, ClaudeTop5, OrbVwapPro
    ];

    public static string DisplayName(string code) => code switch
    {
        UnifiedPro => "Unified Pro (2.5R/EOD)",
        ChatGptV2 => "ChatGPT V2 (Anti-Chase 2.0R)",
        ClaudeTop5 => "Claude Top-5 (ORB + Chandelier)",
        OrbVwapPro => "ORB + VWAP Pro (2.5R/EOD)",
        OrbSipCrabel => "ORB Stocks-in-Play + NR7 (2.5R/EOD)",
        AdaptiveBrain => "Adaptive Brain (Consensus + WF)",
        LongTermSwing => "Long-Term / Swing",
        _ => code
    };
}

public sealed record Candle(
    DateTime TimestampIst,
    decimal Open,
    decimal High,
    decimal Low,
    decimal Close,
    long Volume);

public sealed record LiveQuote(
    string Symbol,
    decimal LastPrice,
    decimal Open,
    decimal High,
    decimal Low,
    decimal PreviousClose,
    long Volume,
    decimal ChangePct,
    DateTime TimestampIst,
    string Source);

public sealed class StockBarSet
{
    public required string Symbol { get; init; }
    public List<Candle> Candles5m { get; init; } = [];
    public List<Candle> CandlesDaily { get; init; } = [];
    public LiveQuote? LiveQuote { get; set; }
    public string Source { get; set; } = "YAHOO";
}

public sealed class ScanRun
{
    public long Id { get; set; }
    public string RunTimeIst { get; set; } = "";
    public string TradeDate { get; set; } = "";
    public string DataSource { get; set; } = "";
    public decimal NiftyChangePct { get; set; }
    public string MarketRegime { get; set; } = "NEUTRAL";
    public int SymbolsScanned { get; set; }
    public int SignalsGenerated { get; set; }
    public long DurationMs { get; set; }
    public string Mode { get; set; } = "LIVE";
}

public sealed class ScanSignal
{
    public long Id { get; set; }
    public long ScanRunId { get; set; }
    public string TradeDate { get; set; } = "";
    public string SignalTimeIst { get; set; } = "";
    public string Strategy { get; set; } = "";
    public string Symbol { get; set; } = "";
    public string Direction { get; set; } = "LONG"; // LONG | SHORT
    public decimal Score { get; set; }
    public string EntryQuality { get; set; } = "";
    public decimal CurrentPrice { get; set; }
    public decimal TriggerPrice { get; set; }
    public decimal StopLoss { get; set; }
    public decimal Target1 { get; set; }
    public decimal Target2 { get; set; }
    public decimal Rvol { get; set; }
    public decimal Vwap { get; set; }
    public decimal VwapDistPct { get; set; }
    public decimal OrbHigh { get; set; }
    public decimal OrbLow { get; set; }
    public decimal Atr { get; set; }
    public decimal AtrPct { get; set; }
    public decimal Rsi { get; set; }
    public string EmaTrend { get; set; } = "";
    public decimal ChasePenalty { get; set; }
    public int SuggestedQty { get; set; }
    public decimal Allocation { get; set; }
    public string Status { get; set; } = "PENDING";
    public string Reasons { get; set; } = "";
    public bool IsSwing { get; set; }
    public decimal? MarketCapCr { get; set; }
    public string CapBucket { get; set; } = "";
    public decimal? Pct1M { get; set; }
    public decimal? Pct3M { get; set; }
    public string NewsRisk { get; set; } = "";     // CLEAR | WATCH | RED_FLAG | UNKNOWN | ""
    public string NewsSummary { get; set; } = "";
    public string NewsUrl { get; set; } = "";
}

public sealed class PaperTrade
{
    public long Id { get; set; }
    public long? SignalId { get; set; }
    public string TradeDate { get; set; } = "";
    public string Strategy { get; set; } = "";
    public string Symbol { get; set; } = "";
    public string Direction { get; set; } = "LONG"; // LONG | SHORT
    public string Status { get; set; } = "PENDING_TRIGGER";
    public decimal TriggerPrice { get; set; }
    public string? EntryTimeIst { get; set; }
    public decimal? EntryPrice { get; set; }
    public decimal InitialStopLoss { get; set; }
    public decimal CurrentStopLoss { get; set; }
    public decimal Target1 { get; set; }
    public decimal Target2 { get; set; }
    public int InitialQty { get; set; }
    public int RemainingQty { get; set; }
    public int T1BookedQty { get; set; }
    public decimal? T1ExitPrice { get; set; }
    public string? T1ExitTimeIst { get; set; }
    public string? ExitTimeIst { get; set; }
    public decimal? ExitPrice { get; set; }
    public decimal? LastPrice { get; set; }
    public decimal? RunningExtreme { get; set; }
    public decimal Atr { get; set; }
    public decimal CapitalAllocated { get; set; }
    public decimal GrossPnl { get; set; }
    public decimal Fees { get; set; }
    public decimal SlippageCost { get; set; }
    public decimal NetPnl { get; set; }
    public decimal UnrealizedPnl { get; set; }
    public decimal RMultiple { get; set; }
    public string ExitReason { get; set; } = "";
    public string ExitModel { get; set; } = "PARTIAL_CHANDELIER"; // PARTIAL_CHANDELIER | FIXED_TARGET
    public string DataSource { get; set; } = "";
    public bool IsDemo { get; set; }
}

public sealed class StrategySummary
{
    public string Strategy { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public int TotalTrades { get; set; }
    public int ClosedTrades { get; set; }
    public int OpenTrades { get; set; }
    public int PendingTrades { get; set; }
    public int Wins { get; set; }
    public int Losses { get; set; }
    public int LongTrades { get; set; }
    public int ShortTrades { get; set; }
    public decimal WinRatePct { get; set; }
    public decimal GrossPnl { get; set; }
    public decimal TotalFees { get; set; }
    public decimal TotalSlippage { get; set; }
    public decimal NetPnl { get; set; }
    public decimal AvgR { get; set; }
    public decimal ProfitFactor { get; set; }
    public decimal Expectancy { get; set; }
    public decimal DeployedCapital { get; set; }
    public decimal AvailableCapital { get; set; }
}

public sealed class DailyPnlPoint
{
    public string TradeDate { get; set; } = "";
    public int Trades { get; set; }
    public int Wins { get; set; }
    public int Losses { get; set; }
    public decimal GrossPnl { get; set; }
    public decimal Fees { get; set; }
    public decimal NetPnl { get; set; }
    public decimal CumulativeNetPnl { get; set; }
}

public sealed class ImprovementNote
{
    public long Id { get; set; }
    public string CreatedAtIst { get; set; } = "";
    public string UpdatedAtIst { get; set; } = "";
    public string WeekLabel { get; set; } = "";
    public string Strategy { get; set; } = "ALL";
    public string Category { get; set; } = "STRATEGY"; // STRATEGY | RISK | EXECUTION | DATA | UI | PSYCHOLOGY
    public string Priority { get; set; } = "MEDIUM";   // HIGH | MEDIUM | LOW
    public string Status { get; set; } = "OPEN";       // OPEN | TESTING | ADOPTED | REJECTED
    public string Title { get; set; } = "";
    public string Observation { get; set; } = "";
    public string Hypothesis { get; set; } = "";
    public string ActionItem { get; set; } = "";
    public string MetricsSnapshot { get; set; } = "";
    public string ReviewOutcome { get; set; } = "";
}

public sealed class EngineStatus
{
    public bool IsRunning { get; set; }
    public bool IsMarketOpen { get; set; }
    public string CurrentTimeIst { get; set; } = "";
    public string MarketStatusText { get; set; } = "";
    public string ActiveProvider { get; set; } = "";
    public string ProviderHealth { get; set; } = "";
    public string? LastScanTimeIst { get; set; }
    public string? LastMonitorTimeIst { get; set; }
    public string? LastMessage { get; set; }
    public decimal NiftyPrice { get; set; }
    public decimal NiftyChangePct { get; set; }
    public string MarketRegime { get; set; } = "NEUTRAL";
    public int TodaySignals { get; set; }
    public int TodayOpenTrades { get; set; }
    public int TodayPendingTrades { get; set; }
    public int TodayClosedTrades { get; set; }
    public decimal TodayNetPnl { get; set; }
    public decimal TodayGrossPnl { get; set; }
    public decimal TodayFees { get; set; }
    public string UniverseMode { get; set; } = "NIFTY500";
    public int ScanProgressDone { get; set; }
    public int ScanProgressTotal { get; set; }
    public bool IsScanning { get; set; }
}

public sealed class BacktestRun
{
    public long Id { get; set; }
    public string CreatedAtIst { get; set; } = "";
    public int DaysRequested { get; set; }
    public int TradingDaysTested { get; set; }
    public string StartDate { get; set; } = "";
    public string EndDate { get; set; } = "";
    public string UniverseMode { get; set; } = "";
    public int SymbolsScanned { get; set; }
    public string SignalTimeIst { get; set; } = "10:15";
    public decimal Capital { get; set; }
    public bool IncludeCharges { get; set; }
    public decimal SlippagePct { get; set; }
    public int TotalTrades { get; set; }
    public decimal TotalNetPnl { get; set; }
    public long DurationMs { get; set; }
    public string Notes { get; set; } = "";
}

public sealed class BacktestTrade
{
    public long Id { get; set; }
    public long RunId { get; set; }
    public string TradeDate { get; set; } = "";
    public string Strategy { get; set; } = "";
    public string Symbol { get; set; } = "";
    public string Direction { get; set; } = "LONG";
    public string Status { get; set; } = "";
    public decimal TriggerPrice { get; set; }
    public decimal SignalPrice { get; set; }
    public decimal StopLoss { get; set; }
    public decimal Target1 { get; set; }
    public decimal Rvol { get; set; }
    public decimal Score { get; set; }
    public string? EntryTimeIst { get; set; }
    public decimal? EntryPrice { get; set; }
    public string? ExitTimeIst { get; set; }
    public decimal? ExitPrice { get; set; }
    public int InitialQty { get; set; }
    public decimal GrossPnl { get; set; }
    public decimal Fees { get; set; }
    public decimal SlippageCost { get; set; }
    public decimal NetPnl { get; set; }
    public decimal RMultiple { get; set; }
    public string ExitReason { get; set; } = "";
}

public sealed class BacktestStrategySummary
{
    public string Strategy { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public int TradingDays { get; set; }
    public int TotalTrades { get; set; }
    public int ClosedTrades { get; set; }
    public int ExpiredTrades { get; set; }
    public int LongTrades { get; set; }
    public int ShortTrades { get; set; }
    public int Wins { get; set; }
    public int Losses { get; set; }
    public decimal WinRatePct { get; set; }
    public decimal GrossPnl { get; set; }
    public decimal TotalFees { get; set; }
    public decimal TotalSlippage { get; set; }
    public decimal NetPnl { get; set; }
    public decimal RoiPct { get; set; }
    public decimal ProfitFactor { get; set; }
    public decimal AvgR { get; set; }
    public decimal Expectancy { get; set; }
    public decimal MaxDrawdownRs { get; set; }
    public List<DailyPnlPoint> EquityCurve { get; set; } = [];
}
