using System.Text.Json;
using Microsoft.Data.Sqlite;
using ShareMarketApp.Models;

namespace ShareMarketApp.Data;

public sealed class DatabaseService
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    public DatabaseService(IConfiguration config, IWebHostEnvironment env)
    {
        var configured = config["DatabasePath"] ?? "Data/sharemarket.db";
        var fullPath = Path.IsPathRooted(configured)
            ? configured
            : Path.Combine(env.ContentRootPath, configured);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        DatabaseFilePath = fullPath;
        _connectionString = $"Data Source={fullPath};Cache=Shared";
    }

    public string DatabaseFilePath { get; }

    /// <summary>
    /// Creates a consistent, atomic single-file SQLite snapshot (safe while WAL mode is active).
    /// </summary>
    public async Task<string> CreateBackupSnapshotAsync()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"sharemarket_backup_{Guid.NewGuid():N}.db");
        await _writeLock.WaitAsync();
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            var escaped = tempFile.Replace("'", "''");
            cmd.CommandText = $"VACUUM INTO '{escaped}';";
            await cmd.ExecuteNonQueryAsync();
            return tempFile;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public static DateTime NowIst() =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, IstTimeZone());

    public static TimeZoneInfo IstTimeZone()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("India Standard Time"); }
        catch { return TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata"); }
    }

    public async Task InitializeAsync()
    {
        await _writeLock.WaitAsync();
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();

            var sql = """
                PRAGMA journal_mode = WAL;
                PRAGMA foreign_keys = ON;

                CREATE TABLE IF NOT EXISTS app_settings (
                    key TEXT PRIMARY KEY,
                    value TEXT NOT NULL,
                    updated_at_ist TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS scan_runs (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    run_time_ist TEXT NOT NULL,
                    trade_date TEXT NOT NULL,
                    data_source TEXT NOT NULL,
                    nifty_change_pct REAL NOT NULL,
                    market_regime TEXT NOT NULL,
                    symbols_scanned INTEGER NOT NULL,
                    signals_generated INTEGER NOT NULL,
                    duration_ms INTEGER NOT NULL,
                    mode TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS scan_signals (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    scan_run_id INTEGER NOT NULL,
                    trade_date TEXT NOT NULL,
                    signal_time_ist TEXT NOT NULL,
                    strategy TEXT NOT NULL,
                    symbol TEXT NOT NULL,
                    direction TEXT NOT NULL,
                    score REAL NOT NULL,
                    entry_quality TEXT NOT NULL,
                    current_price REAL NOT NULL,
                    trigger_price REAL NOT NULL,
                    stop_loss REAL NOT NULL,
                    target_1 REAL NOT NULL,
                    target_2 REAL NOT NULL,
                    rvol REAL NOT NULL,
                    vwap REAL NOT NULL,
                    vwap_dist_pct REAL NOT NULL,
                    orb_high REAL NOT NULL,
                    orb_low REAL NOT NULL,
                    atr REAL NOT NULL,
                    atr_pct REAL NOT NULL,
                    rsi REAL NOT NULL,
                    ema_trend TEXT NOT NULL,
                    chase_penalty REAL NOT NULL,
                    suggested_qty INTEGER NOT NULL,
                    allocation REAL NOT NULL,
                    status TEXT NOT NULL,
                    reasons TEXT NOT NULL,
                    is_swing INTEGER NOT NULL DEFAULT 0,
                    market_cap_cr REAL,
                    cap_bucket TEXT NOT NULL DEFAULT '',
                    pct_1m REAL,
                    pct_3m REAL,
                    news_risk TEXT NOT NULL DEFAULT '',
                    news_summary TEXT NOT NULL DEFAULT '',
                    news_url TEXT NOT NULL DEFAULT '',
                    FOREIGN KEY (scan_run_id) REFERENCES scan_runs(id) ON DELETE CASCADE
                );

                CREATE INDEX IF NOT EXISTS idx_signals_date_strategy ON scan_signals(trade_date, strategy);

                CREATE TABLE IF NOT EXISTS paper_trades (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    signal_id INTEGER,
                    trade_date TEXT NOT NULL,
                    strategy TEXT NOT NULL,
                    symbol TEXT NOT NULL,
                    direction TEXT NOT NULL,
                    status TEXT NOT NULL,
                    trigger_price REAL NOT NULL,
                    entry_time_ist TEXT,
                    entry_price REAL,
                    initial_stop_loss REAL NOT NULL,
                    current_stop_loss REAL NOT NULL,
                    target_1 REAL NOT NULL,
                    target_2 REAL NOT NULL,
                    initial_qty INTEGER NOT NULL,
                    remaining_qty INTEGER NOT NULL,
                    t1_booked_qty INTEGER NOT NULL DEFAULT 0,
                    t1_exit_price REAL,
                    t1_exit_time_ist TEXT,
                    exit_time_ist TEXT,
                    exit_price REAL,
                    last_price REAL,
                    running_extreme REAL,
                    atr REAL NOT NULL,
                    capital_allocated REAL NOT NULL,
                    gross_pnl REAL NOT NULL DEFAULT 0,
                    fees REAL NOT NULL DEFAULT 0,
                    slippage_cost REAL NOT NULL DEFAULT 0,
                    net_pnl REAL NOT NULL DEFAULT 0,
                    unrealized_pnl REAL NOT NULL DEFAULT 0,
                    r_multiple REAL NOT NULL DEFAULT 0,
                    exit_reason TEXT NOT NULL DEFAULT '',
                    exit_model TEXT NOT NULL DEFAULT 'PARTIAL_CHANDELIER',
                    data_source TEXT NOT NULL DEFAULT '',
                    is_demo INTEGER NOT NULL DEFAULT 0
                );

                CREATE INDEX IF NOT EXISTS idx_trades_date_strategy ON paper_trades(trade_date, strategy);
                CREATE INDEX IF NOT EXISTS idx_trades_status ON paper_trades(status);

                CREATE TABLE IF NOT EXISTS improvement_notes (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    created_at_ist TEXT NOT NULL,
                    updated_at_ist TEXT NOT NULL,
                    week_label TEXT NOT NULL,
                    strategy TEXT NOT NULL,
                    category TEXT NOT NULL,
                    priority TEXT NOT NULL,
                    status TEXT NOT NULL,
                    title TEXT NOT NULL,
                    observation TEXT NOT NULL,
                    hypothesis TEXT NOT NULL,
                    action_item TEXT NOT NULL,
                    metrics_snapshot TEXT NOT NULL DEFAULT '',
                    review_outcome TEXT NOT NULL DEFAULT ''
                );

                CREATE TABLE IF NOT EXISTS universe_cache (
                    symbol TEXT NOT NULL,
                    name TEXT NOT NULL,
                    index_group TEXT NOT NULL,
                    updated_at_ist TEXT NOT NULL,
                    PRIMARY KEY (index_group, symbol)
                );

                CREATE TABLE IF NOT EXISTS backtest_runs (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    created_at_ist TEXT NOT NULL,
                    days_requested INTEGER NOT NULL,
                    trading_days_tested INTEGER NOT NULL,
                    start_date TEXT NOT NULL,
                    end_date TEXT NOT NULL,
                    universe_mode TEXT NOT NULL,
                    symbols_scanned INTEGER NOT NULL,
                    signal_time_ist TEXT NOT NULL,
                    capital REAL NOT NULL,
                    include_charges INTEGER NOT NULL,
                    slippage_pct REAL NOT NULL,
                    total_trades INTEGER NOT NULL,
                    total_net_pnl REAL NOT NULL,
                    duration_ms INTEGER NOT NULL,
                    notes TEXT NOT NULL DEFAULT ''
                );

                CREATE TABLE IF NOT EXISTS backtest_trades (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    run_id INTEGER NOT NULL,
                    trade_date TEXT NOT NULL,
                    strategy TEXT NOT NULL,
                    symbol TEXT NOT NULL,
                    direction TEXT NOT NULL,
                    status TEXT NOT NULL,
                    trigger_price REAL NOT NULL,
                    signal_price REAL NOT NULL DEFAULT 0,
                    stop_loss REAL NOT NULL DEFAULT 0,
                    target_1 REAL NOT NULL DEFAULT 0,
                    rvol REAL NOT NULL DEFAULT 0,
                    score REAL NOT NULL DEFAULT 0,
                    entry_time_ist TEXT,
                    entry_price REAL,
                    exit_time_ist TEXT,
                    exit_price REAL,
                    initial_qty INTEGER NOT NULL,
                    gross_pnl REAL NOT NULL,
                    fees REAL NOT NULL,
                    slippage_cost REAL NOT NULL,
                    net_pnl REAL NOT NULL,
                    r_multiple REAL NOT NULL,
                    exit_reason TEXT NOT NULL DEFAULT '',
                    FOREIGN KEY (run_id) REFERENCES backtest_runs(id) ON DELETE CASCADE
                );

                CREATE INDEX IF NOT EXISTS idx_bt_trades_run ON backtest_trades(run_id, strategy);
                """;

            await using (var pragmaCmd = conn.CreateCommand())
            {
                pragmaCmd.CommandText = "PRAGMA journal_mode = WAL; PRAGMA foreign_keys = ON;";
                await pragmaCmd.ExecuteNonQueryAsync();
            }

            foreach (var stmt in sql.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (stmt.StartsWith("PRAGMA", StringComparison.OrdinalIgnoreCase)) continue;
                await using var stmtCmd = conn.CreateCommand();
                stmtCmd.CommandText = stmt + ";";
                await stmtCmd.ExecuteNonQueryAsync();
            }

            // Safe idempotent migrations for existing databases
            await EnsureColumnAsync(conn, "backtest_trades", "signal_price", "REAL NOT NULL DEFAULT 0");
            await EnsureColumnAsync(conn, "backtest_trades", "stop_loss", "REAL NOT NULL DEFAULT 0");
            await EnsureColumnAsync(conn, "backtest_trades", "target_1", "REAL NOT NULL DEFAULT 0");
            await EnsureColumnAsync(conn, "backtest_trades", "rvol", "REAL NOT NULL DEFAULT 0");
            await EnsureColumnAsync(conn, "backtest_trades", "score", "REAL NOT NULL DEFAULT 0");
            await EnsureColumnAsync(conn, "scan_signals", "news_risk", "TEXT NOT NULL DEFAULT ''");
            await EnsureColumnAsync(conn, "scan_signals", "news_summary", "TEXT NOT NULL DEFAULT ''");
            await EnsureColumnAsync(conn, "scan_signals", "news_url", "TEXT NOT NULL DEFAULT ''");
            await MigrateUniverseCacheCompositeKeyAsync(conn);

            // Seed default settings if absent
            await using var check = conn.CreateCommand();
            check.CommandText = "SELECT COUNT(*) FROM app_settings WHERE key = 'config'";
            var exists = Convert.ToInt64(await check.ExecuteScalarAsync()) > 0;
            if (!exists)
            {
                await SaveSettingsInternalAsync(conn, new AppSettings());
            }

            // One-time safe migration: enable research challenger ORB_SIP_CRABEL (never re-enables if user later unchecks it)
            await using var migCheck = conn.CreateCommand();
            migCheck.CommandText = "SELECT COUNT(*) FROM app_settings WHERE key = 'migration_orb_sip_crabel_v1'";
            var migDone = Convert.ToInt64(await migCheck.ExecuteScalarAsync()) > 0;
            if (!migDone)
            {
                await using var readCfg = conn.CreateCommand();
                readCfg.CommandText = "SELECT value FROM app_settings WHERE key = 'config'";
                var raw = await readCfg.ExecuteScalarAsync() as string;
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    var cfg = JsonSerializer.Deserialize<AppSettings>(raw, JsonOpts);
                    if (cfg != null && !cfg.ActiveStrategies.Contains(StrategyNames.OrbSipCrabel, StringComparer.OrdinalIgnoreCase))
                    {
                        cfg.ActiveStrategies.Add(StrategyNames.OrbSipCrabel);
                        await SaveSettingsInternalAsync(conn, cfg);
                    }
                }
                await using var markMig = conn.CreateCommand();
                markMig.CommandText = "INSERT INTO app_settings (key, value, updated_at_ist) VALUES ('migration_orb_sip_crabel_v1', '1', $now);";
                markMig.Parameters.AddWithValue("$now", NowIst().ToString("yyyy-MM-dd HH:mm:ss"));
                await markMig.ExecuteNonQueryAsync();
            }

            // Seed one starter Improvement Lab entry if empty
            await using var noteCheck = conn.CreateCommand();
            noteCheck.CommandText = "SELECT COUNT(*) FROM improvement_notes";
            var hasNotes = Convert.ToInt64(await noteCheck.ExecuteScalarAsync()) > 0;
            if (!hasNotes)
            {
                var now = NowIst();
                var week = GetIsoWeekLabel(now);
                await using var seed = conn.CreateCommand();
                seed.CommandText = """
                    INSERT INTO improvement_notes
                    (created_at_ist, updated_at_ist, week_label, strategy, category, priority, status, title, observation, hypothesis, action_item, metrics_snapshot, review_outcome)
                    VALUES ($now, $now, $week, 'ALL', 'STRATEGY', 'HIGH', 'OPEN',
                    'Baseline Week: Compare Unified Pro vs ChatGPT V2 vs Claude Top-5 vs ORB+VWAP',
                    'Initial multi-strategy paper-trading baseline started with ₹1,00,000 capital across Long & Short MIS.',
                    'Anti-chasing penalty + 11:30 AM entry cutoff + strict VWAP side filter should beat raw binary ORB scoring on Net P&L after NSE charges.',
                    'Run for 5 trading days without tweaking rules, then review Net P&L, Profit Factor, and Win Rate by strategy & direction.',
                    'Capital: ₹1,00,000 | Risk/trade: 1% | Cutoff: 11:30 IST | Square-off: 15:15 IST', '')
                    """;
                seed.Parameters.AddWithValue("$now", now.ToString("yyyy-MM-dd HH:mm:ss"));
                seed.Parameters.AddWithValue("$week", week);
                await seed.ExecuteNonQueryAsync();
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static async Task MigrateUniverseCacheCompositeKeyAsync(SqliteConnection conn)
    {
        // Detect legacy single-column PK (symbol only) where NIFTY50 overwrote NIFTY500 index_group
        await using var info = conn.CreateCommand();
        info.CommandText = "PRAGMA table_info(universe_cache);";
        int pkCount = 0;
        await using (var r = await info.ExecuteReaderAsync())
        {
            while (await r.ReadAsync())
                if (r.GetInt32(5) > 0) pkCount++;
        }
        if (pkCount >= 2) return;

        await using var mig = conn.CreateCommand();
        mig.CommandText = """
            CREATE TABLE IF NOT EXISTS universe_cache_v2 (
                symbol TEXT NOT NULL,
                name TEXT NOT NULL,
                index_group TEXT NOT NULL,
                updated_at_ist TEXT NOT NULL,
                PRIMARY KEY (index_group, symbol)
            );
            INSERT OR IGNORE INTO universe_cache_v2(symbol, name, index_group, updated_at_ist)
            SELECT symbol, name, index_group, updated_at_ist FROM universe_cache;
            -- Preserve NIFTY50 constituents inside NIFTY500 cache too
            INSERT OR IGNORE INTO universe_cache_v2(symbol, name, index_group, updated_at_ist)
            SELECT symbol, name, 'NIFTY500', updated_at_ist FROM universe_cache WHERE index_group = 'NIFTY50';
            DROP TABLE universe_cache;
            ALTER TABLE universe_cache_v2 RENAME TO universe_cache;
            """;
        await mig.ExecuteNonQueryAsync();
    }

    private static async Task EnsureColumnAsync(SqliteConnection conn, string table, string column, string definition)
    {
        await using var check = conn.CreateCommand();
        check.CommandText = $"PRAGMA table_info({table});";
        var exists = false;
        await using (var r = await check.ExecuteReaderAsync())
        {
            while (await r.ReadAsync())
            {
                if (string.Equals(r.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                {
                    exists = true;
                    break;
                }
            }
        }
        if (!exists)
        {
            await using var alter = conn.CreateCommand();
            alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition};";
            await alter.ExecuteNonQueryAsync();
        }
    }

    public async Task CheckpointAsync()
    {
        await _writeLock.WaitAsync();
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            await cmd.ExecuteNonQueryAsync();
        }
        finally { _writeLock.Release(); }
    }

    public static string GetIsoWeekLabel(DateTime dt)
    {
        var cal = System.Globalization.ISOWeek.GetWeekOfYear(dt);
        var yr = System.Globalization.ISOWeek.GetYear(dt);
        return $"{yr}-W{cal:D2}";
    }

    private static async Task SaveSettingsInternalAsync(SqliteConnection conn, AppSettings settings)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO app_settings(key, value, updated_at_ist)
            VALUES('config', $val, $now)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value, updated_at_ist = excluded.updated_at_ist
            """;
        cmd.Parameters.AddWithValue("$val", JsonSerializer.Serialize(settings));
        cmd.Parameters.AddWithValue("$now", NowIst().ToString("yyyy-MM-dd HH:mm:ss"));
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<AppSettings> GetSettingsAsync()
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM app_settings WHERE key = 'config'";
        var raw = await cmd.ExecuteScalarAsync() as string;
        if (string.IsNullOrWhiteSpace(raw)) return new AppSettings();
        return JsonSerializer.Deserialize<AppSettings>(raw, JsonOpts) ?? new AppSettings();
    }

    public async Task SaveSettingsAsync(AppSettings settings)
    {
        await _writeLock.WaitAsync();
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();
            await SaveSettingsInternalAsync(conn, settings);
        }
        finally { _writeLock.Release(); }
    }

    public async Task<long> InsertScanRunAsync(ScanRun run)
    {
        await _writeLock.WaitAsync();
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO scan_runs(run_time_ist, trade_date, data_source, nifty_change_pct, market_regime, symbols_scanned, signals_generated, duration_ms, mode)
                VALUES($t, $d, $src, $nc, $mr, $sc, $sg, $dur, $mode);
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$t", run.RunTimeIst);
            cmd.Parameters.AddWithValue("$d", run.TradeDate);
            cmd.Parameters.AddWithValue("$src", run.DataSource);
            cmd.Parameters.AddWithValue("$nc", (double)run.NiftyChangePct);
            cmd.Parameters.AddWithValue("$mr", run.MarketRegime);
            cmd.Parameters.AddWithValue("$sc", run.SymbolsScanned);
            cmd.Parameters.AddWithValue("$sg", run.SignalsGenerated);
            cmd.Parameters.AddWithValue("$dur", run.DurationMs);
            cmd.Parameters.AddWithValue("$mode", run.Mode);
            return Convert.ToInt64(await cmd.ExecuteScalarAsync());
        }
        finally { _writeLock.Release(); }
    }

    public async Task<List<ScanSignal>> InsertSignalsAsync(IEnumerable<ScanSignal> signals)
    {
        var list = signals.ToList();
        if (list.Count == 0) return list;

        await _writeLock.WaitAsync();
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();
            foreach (var s in list)
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO scan_signals(
                        scan_run_id, trade_date, signal_time_ist, strategy, symbol, direction, score, entry_quality,
                        current_price, trigger_price, stop_loss, target_1, target_2, rvol, vwap, vwap_dist_pct,
                        orb_high, orb_low, atr, atr_pct, rsi, ema_trend, chase_penalty, suggested_qty, allocation,
                        status, reasons, is_swing, market_cap_cr, cap_bucket, pct_1m, pct_3m,
                        news_risk, news_summary, news_url
                    ) VALUES (
                        $run, $date, $time, $strat, $sym, $dir, $score, $eq,
                        $cp, $tp, $sl, $t1, $t2, $rvol, $vwap, $vd,
                        $oh, $ol, $atr, $ap, $rsi, $ema, $cpn, $qty, $alloc,
                        $status, $reasons, $swing, $mcap, $cb, $p1m, $p3m,
                        $nr, $ns, $nu
                    );
                    SELECT last_insert_rowid();
                    """;
                cmd.Parameters.AddWithValue("$run", s.ScanRunId);
                cmd.Parameters.AddWithValue("$date", s.TradeDate);
                cmd.Parameters.AddWithValue("$time", s.SignalTimeIst);
                cmd.Parameters.AddWithValue("$strat", s.Strategy);
                cmd.Parameters.AddWithValue("$sym", s.Symbol);
                cmd.Parameters.AddWithValue("$dir", s.Direction);
                cmd.Parameters.AddWithValue("$score", (double)s.Score);
                cmd.Parameters.AddWithValue("$eq", s.EntryQuality);
                cmd.Parameters.AddWithValue("$cp", (double)s.CurrentPrice);
                cmd.Parameters.AddWithValue("$tp", (double)s.TriggerPrice);
                cmd.Parameters.AddWithValue("$sl", (double)s.StopLoss);
                cmd.Parameters.AddWithValue("$t1", (double)s.Target1);
                cmd.Parameters.AddWithValue("$t2", (double)s.Target2);
                cmd.Parameters.AddWithValue("$rvol", (double)s.Rvol);
                cmd.Parameters.AddWithValue("$vwap", (double)s.Vwap);
                cmd.Parameters.AddWithValue("$vd", (double)s.VwapDistPct);
                cmd.Parameters.AddWithValue("$oh", (double)s.OrbHigh);
                cmd.Parameters.AddWithValue("$ol", (double)s.OrbLow);
                cmd.Parameters.AddWithValue("$atr", (double)s.Atr);
                cmd.Parameters.AddWithValue("$ap", (double)s.AtrPct);
                cmd.Parameters.AddWithValue("$rsi", (double)s.Rsi);
                cmd.Parameters.AddWithValue("$ema", s.EmaTrend);
                cmd.Parameters.AddWithValue("$cpn", (double)s.ChasePenalty);
                cmd.Parameters.AddWithValue("$qty", s.SuggestedQty);
                cmd.Parameters.AddWithValue("$alloc", (double)s.Allocation);
                cmd.Parameters.AddWithValue("$status", s.Status);
                cmd.Parameters.AddWithValue("$reasons", s.Reasons);
                cmd.Parameters.AddWithValue("$swing", s.IsSwing ? 1 : 0);
                cmd.Parameters.AddWithValue("$mcap", s.MarketCapCr.HasValue ? (double)s.MarketCapCr.Value : DBNull.Value);
                cmd.Parameters.AddWithValue("$cb", s.CapBucket);
                cmd.Parameters.AddWithValue("$p1m", s.Pct1M.HasValue ? (double)s.Pct1M.Value : DBNull.Value);
                cmd.Parameters.AddWithValue("$p3m", s.Pct3M.HasValue ? (double)s.Pct3M.Value : DBNull.Value);
                cmd.Parameters.AddWithValue("$nr", s.NewsRisk ?? "");
                cmd.Parameters.AddWithValue("$ns", s.NewsSummary ?? "");
                cmd.Parameters.AddWithValue("$nu", s.NewsUrl ?? "");
                s.Id = Convert.ToInt64(await cmd.ExecuteScalarAsync());
            }
            await tx.CommitAsync();
            return list;
        }
        finally { _writeLock.Release(); }
    }

    public async Task<List<ScanSignal>> GetLatestSignalsAsync(string? tradeDate = null, string? strategy = null, bool swingOnly = false)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();

        var clauses = new List<string> { "is_swing = $swing" };
        cmd.Parameters.AddWithValue("$swing", swingOnly ? 1 : 0);

        if (!string.IsNullOrWhiteSpace(tradeDate))
        {
            clauses.Add("trade_date = $date");
            cmd.Parameters.AddWithValue("$date", tradeDate);
        }
        else
        {
            clauses.Add($"scan_run_id = (SELECT COALESCE(MAX(scan_run_id), 0) FROM scan_signals WHERE is_swing = {(swingOnly ? 1 : 0)})");
        }

        if (!string.IsNullOrWhiteSpace(strategy) && strategy != "ALL")
        {
            clauses.Add("strategy = $strat");
            cmd.Parameters.AddWithValue("$strat", strategy);
        }

        cmd.CommandText = $"SELECT * FROM scan_signals WHERE {string.Join(" AND ", clauses)} ORDER BY strategy ASC, score DESC, rvol DESC";

        var list = new List<ScanSignal>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) list.Add(MapSignal(r));
        return list;
    }

    public async Task<List<ScanRun>> GetRecentScanRunsAsync(int limit = 20)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM scan_runs ORDER BY id DESC LIMIT $lim";
        cmd.Parameters.AddWithValue("$lim", limit);
        var list = new List<ScanRun>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            list.Add(new ScanRun
            {
                Id = r.GetInt64(r.GetOrdinal("id")),
                RunTimeIst = r.GetString(r.GetOrdinal("run_time_ist")),
                TradeDate = r.GetString(r.GetOrdinal("trade_date")),
                DataSource = r.GetString(r.GetOrdinal("data_source")),
                NiftyChangePct = (decimal)r.GetDouble(r.GetOrdinal("nifty_change_pct")),
                MarketRegime = r.GetString(r.GetOrdinal("market_regime")),
                SymbolsScanned = r.GetInt32(r.GetOrdinal("symbols_scanned")),
                SignalsGenerated = r.GetInt32(r.GetOrdinal("signals_generated")),
                DurationMs = r.GetInt64(r.GetOrdinal("duration_ms")),
                Mode = r.GetString(r.GetOrdinal("mode"))
            });
        }
        return list;
    }

    public async Task<long> InsertTradeAsync(PaperTrade t)
    {
        await _writeLock.WaitAsync();
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO paper_trades(
                    signal_id, trade_date, strategy, symbol, direction, status, trigger_price,
                    entry_time_ist, entry_price, initial_stop_loss, current_stop_loss, target_1, target_2,
                    initial_qty, remaining_qty, t1_booked_qty, t1_exit_price, t1_exit_time_ist,
                    exit_time_ist, exit_price, last_price, running_extreme, atr, capital_allocated,
                    gross_pnl, fees, slippage_cost, net_pnl, unrealized_pnl, r_multiple,
                    exit_reason, exit_model, data_source, is_demo
                ) VALUES (
                    $sig, $date, $strat, $sym, $dir, $st, $tp,
                    $et, $ep, $isl, $csl, $t1, $t2,
                    $iq, $rq, $tq, $t1p, $t1t,
                    $xt, $xp, $lp, $re, $atr, $cap,
                    $gp, $fees, $slip, $np, $up, $rm,
                    $xr, $xm, $src, $demo
                );
                SELECT last_insert_rowid();
                """;
            BindTradeParams(cmd, t);
            t.Id = Convert.ToInt64(await cmd.ExecuteScalarAsync());
            return t.Id;
        }
        finally { _writeLock.Release(); }
    }

    public async Task UpdateTradeAsync(PaperTrade t)
    {
        await _writeLock.WaitAsync();
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE paper_trades SET
                    status = $st, entry_time_ist = $et, entry_price = $ep,
                    current_stop_loss = $csl, remaining_qty = $rq,
                    t1_booked_qty = $tq, t1_exit_price = $t1p, t1_exit_time_ist = $t1t,
                    exit_time_ist = $xt, exit_price = $xp, last_price = $lp,
                    running_extreme = $re, capital_allocated = $cap,
                    gross_pnl = $gp, fees = $fees, slippage_cost = $slip,
                    net_pnl = $np, unrealized_pnl = $up, r_multiple = $rm,
                    exit_reason = $xr, data_source = $src
                WHERE id = $id
                """;
            cmd.Parameters.AddWithValue("$id", t.Id);
            BindTradeParams(cmd, t);
            await cmd.ExecuteNonQueryAsync();
        }
        finally { _writeLock.Release(); }
    }

    public async Task<bool> TradeExistsForDayAsync(string tradeDate, string strategy, string symbol)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM paper_trades WHERE trade_date = $d AND strategy = $s AND symbol = $sym";
        cmd.Parameters.AddWithValue("$d", tradeDate);
        cmd.Parameters.AddWithValue("$s", strategy);
        cmd.Parameters.AddWithValue("$sym", symbol);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync()) > 0;
    }

    public async Task<List<PaperTrade>> GetTradesAsync(string? fromDate = null, string? toDate = null, string? strategy = null, string? status = null, bool activeOnly = false)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        var clauses = new List<string>();
        if (!string.IsNullOrWhiteSpace(fromDate))
        {
            clauses.Add("trade_date >= $from");
            cmd.Parameters.AddWithValue("$from", fromDate);
        }
        if (!string.IsNullOrWhiteSpace(toDate))
        {
            clauses.Add("trade_date <= $to");
            cmd.Parameters.AddWithValue("$to", toDate);
        }
        if (!string.IsNullOrWhiteSpace(strategy) && strategy != "ALL")
        {
            clauses.Add("strategy = $strat");
            cmd.Parameters.AddWithValue("$strat", strategy);
        }
        if (!string.IsNullOrWhiteSpace(status) && status != "ALL")
        {
            clauses.Add("status = $status");
            cmd.Parameters.AddWithValue("$status", status);
        }
        if (activeOnly)
        {
            clauses.Add("status IN ('PENDING_TRIGGER', 'OPEN', 'PARTIAL_OPEN')");
        }

        var where = clauses.Count > 0 ? $"WHERE {string.Join(" AND ", clauses)}" : "";
        cmd.CommandText = $"SELECT * FROM paper_trades {where} ORDER BY trade_date DESC, id DESC";

        var list = new List<PaperTrade>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) list.Add(MapTrade(r));
        return list;
    }

    public async Task DeleteDemoTradesAsync(string tradeDate)
    {
        await _writeLock.WaitAsync();
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM paper_trades WHERE trade_date = $d AND is_demo = 1";
            cmd.Parameters.AddWithValue("$d", tradeDate);
            await cmd.ExecuteNonQueryAsync();
        }
        finally { _writeLock.Release(); }
    }

    public async Task<List<ImprovementNote>> GetNotesAsync(string? status = null, string? strategy = null)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        var clauses = new List<string>();
        if (!string.IsNullOrWhiteSpace(status) && status != "ALL")
        {
            clauses.Add("status = $st");
            cmd.Parameters.AddWithValue("$st", status);
        }
        if (!string.IsNullOrWhiteSpace(strategy) && strategy != "ALL")
        {
            clauses.Add("strategy = $strat");
            cmd.Parameters.AddWithValue("$strat", strategy);
        }
        var where = clauses.Count > 0 ? $"WHERE {string.Join(" AND ", clauses)}" : "";
        cmd.CommandText = $"SELECT * FROM improvement_notes {where} ORDER BY id DESC";
        var list = new List<ImprovementNote>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) list.Add(MapNote(r));
        return list;
    }

    public async Task<long> InsertNoteAsync(ImprovementNote n)
    {
        await _writeLock.WaitAsync();
        try
        {
            var now = NowIst().ToString("yyyy-MM-dd HH:mm:ss");
            if (string.IsNullOrWhiteSpace(n.WeekLabel)) n.WeekLabel = GetIsoWeekLabel(NowIst());
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO improvement_notes(created_at_ist, updated_at_ist, week_label, strategy, category, priority, status, title, observation, hypothesis, action_item, metrics_snapshot, review_outcome)
                VALUES($c, $u, $w, $s, $cat, $p, $st, $t, $o, $h, $a, $m, $r);
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$c", now);
            cmd.Parameters.AddWithValue("$u", now);
            cmd.Parameters.AddWithValue("$w", n.WeekLabel);
            cmd.Parameters.AddWithValue("$s", n.Strategy);
            cmd.Parameters.AddWithValue("$cat", n.Category);
            cmd.Parameters.AddWithValue("$p", n.Priority);
            cmd.Parameters.AddWithValue("$st", n.Status);
            cmd.Parameters.AddWithValue("$t", n.Title);
            cmd.Parameters.AddWithValue("$o", n.Observation);
            cmd.Parameters.AddWithValue("$h", n.Hypothesis);
            cmd.Parameters.AddWithValue("$a", n.ActionItem);
            cmd.Parameters.AddWithValue("$m", n.MetricsSnapshot);
            cmd.Parameters.AddWithValue("$r", n.ReviewOutcome);
            return Convert.ToInt64(await cmd.ExecuteScalarAsync());
        }
        finally { _writeLock.Release(); }
    }

    public async Task UpdateNoteAsync(ImprovementNote n)
    {
        await _writeLock.WaitAsync();
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE improvement_notes SET
                    updated_at_ist = $u, week_label = $w, strategy = $s, category = $cat,
                    priority = $p, status = $st, title = $t, observation = $o,
                    hypothesis = $h, action_item = $a, metrics_snapshot = $m, review_outcome = $r
                WHERE id = $id
                """;
            cmd.Parameters.AddWithValue("$id", n.Id);
            cmd.Parameters.AddWithValue("$u", NowIst().ToString("yyyy-MM-dd HH:mm:ss"));
            cmd.Parameters.AddWithValue("$w", n.WeekLabel);
            cmd.Parameters.AddWithValue("$s", n.Strategy);
            cmd.Parameters.AddWithValue("$cat", n.Category);
            cmd.Parameters.AddWithValue("$p", n.Priority);
            cmd.Parameters.AddWithValue("$st", n.Status);
            cmd.Parameters.AddWithValue("$t", n.Title);
            cmd.Parameters.AddWithValue("$o", n.Observation);
            cmd.Parameters.AddWithValue("$h", n.Hypothesis);
            cmd.Parameters.AddWithValue("$a", n.ActionItem);
            cmd.Parameters.AddWithValue("$m", n.MetricsSnapshot);
            cmd.Parameters.AddWithValue("$r", n.ReviewOutcome);
            await cmd.ExecuteNonQueryAsync();
        }
        finally { _writeLock.Release(); }
    }

    public async Task DeleteNoteAsync(long id)
    {
        await _writeLock.WaitAsync();
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM improvement_notes WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", id);
            await cmd.ExecuteNonQueryAsync();
        }
        finally { _writeLock.Release(); }
    }

    public async Task SaveUniverseCacheAsync(string indexGroup, IEnumerable<(string Symbol, string Name)> items)
    {
        await _writeLock.WaitAsync();
        try
        {
            var now = NowIst().ToString("yyyy-MM-dd HH:mm:ss");
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();
            foreach (var (symbol, name) in items)
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO universe_cache(symbol, name, index_group, updated_at_ist)
                    VALUES($s, $n, $g, $t)
                    ON CONFLICT(index_group, symbol) DO UPDATE SET name = excluded.name, updated_at_ist = excluded.updated_at_ist
                    """;
                cmd.Parameters.AddWithValue("$s", symbol);
                cmd.Parameters.AddWithValue("$n", name);
                cmd.Parameters.AddWithValue("$g", indexGroup);
                cmd.Parameters.AddWithValue("$t", now);
                await cmd.ExecuteNonQueryAsync();
            }
            await tx.CommitAsync();
        }
        finally { _writeLock.Release(); }
    }

    public async Task<List<string>> GetUniverseCacheAsync(string indexGroup)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT symbol FROM universe_cache WHERE index_group = $g ORDER BY symbol";
        cmd.Parameters.AddWithValue("$g", indexGroup);
        var list = new List<string>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) list.Add(r.GetString(0));
        return list;
    }

    public async Task<long> InsertBacktestRunAsync(BacktestRun run, IEnumerable<BacktestTrade> trades)
    {
        var list = trades.ToList();
        await _writeLock.WaitAsync();
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();

            long runId;
            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO backtest_runs(
                        created_at_ist, days_requested, trading_days_tested, start_date, end_date,
                        universe_mode, symbols_scanned, signal_time_ist, capital, include_charges,
                        slippage_pct, total_trades, total_net_pnl, duration_ms, notes
                    ) VALUES (
                        $ca, $dr, $td, $sd, $ed,
                        $um, $ss, $st, $cap, $ic,
                        $sl, $tt, $tn, $dur, $notes
                    );
                    SELECT last_insert_rowid();
                    """;
                cmd.Parameters.AddWithValue("$ca", run.CreatedAtIst);
                cmd.Parameters.AddWithValue("$dr", run.DaysRequested);
                cmd.Parameters.AddWithValue("$td", run.TradingDaysTested);
                cmd.Parameters.AddWithValue("$sd", run.StartDate);
                cmd.Parameters.AddWithValue("$ed", run.EndDate);
                cmd.Parameters.AddWithValue("$um", run.UniverseMode);
                cmd.Parameters.AddWithValue("$ss", run.SymbolsScanned);
                cmd.Parameters.AddWithValue("$st", run.SignalTimeIst);
                cmd.Parameters.AddWithValue("$cap", (double)run.Capital);
                cmd.Parameters.AddWithValue("$ic", run.IncludeCharges ? 1 : 0);
                cmd.Parameters.AddWithValue("$sl", (double)run.SlippagePct);
                cmd.Parameters.AddWithValue("$tt", run.TotalTrades);
                cmd.Parameters.AddWithValue("$tn", (double)run.TotalNetPnl);
                cmd.Parameters.AddWithValue("$dur", run.DurationMs);
                cmd.Parameters.AddWithValue("$notes", run.Notes);
                runId = Convert.ToInt64(await cmd.ExecuteScalarAsync());
            }

            foreach (var t in list)
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO backtest_trades(
                        run_id, trade_date, strategy, symbol, direction, status, trigger_price,
                        signal_price, stop_loss, target_1, rvol, score,
                        entry_time_ist, entry_price, exit_time_ist, exit_price, initial_qty,
                        gross_pnl, fees, slippage_cost, net_pnl, r_multiple, exit_reason
                    ) VALUES (
                        $rid, $td, $strat, $sym, $dir, $st, $tp,
                        $sp, $sl, $t1, $rvol, $score,
                        $et, $ep, $xt, $xp, $qty,
                        $gp, $fees, $slip, $np, $rm, $xr
                    );
                    """;
                cmd.Parameters.AddWithValue("$rid", runId);
                cmd.Parameters.AddWithValue("$td", t.TradeDate);
                cmd.Parameters.AddWithValue("$strat", t.Strategy);
                cmd.Parameters.AddWithValue("$sym", t.Symbol);
                cmd.Parameters.AddWithValue("$dir", t.Direction);
                cmd.Parameters.AddWithValue("$st", t.Status);
                cmd.Parameters.AddWithValue("$tp", (double)t.TriggerPrice);
                cmd.Parameters.AddWithValue("$sp", (double)t.SignalPrice);
                cmd.Parameters.AddWithValue("$sl", (double)t.StopLoss);
                cmd.Parameters.AddWithValue("$t1", (double)t.Target1);
                cmd.Parameters.AddWithValue("$rvol", (double)t.Rvol);
                cmd.Parameters.AddWithValue("$score", (double)t.Score);
                cmd.Parameters.AddWithValue("$et", (object?)t.EntryTimeIst ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$ep", t.EntryPrice.HasValue ? (double)t.EntryPrice.Value : DBNull.Value);
                cmd.Parameters.AddWithValue("$xt", (object?)t.ExitTimeIst ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$xp", t.ExitPrice.HasValue ? (double)t.ExitPrice.Value : DBNull.Value);
                cmd.Parameters.AddWithValue("$qty", t.InitialQty);
                cmd.Parameters.AddWithValue("$gp", (double)t.GrossPnl);
                cmd.Parameters.AddWithValue("$fees", (double)t.Fees);
                cmd.Parameters.AddWithValue("$slip", (double)t.SlippageCost);
                cmd.Parameters.AddWithValue("$np", (double)t.NetPnl);
                cmd.Parameters.AddWithValue("$rm", (double)t.RMultiple);
                cmd.Parameters.AddWithValue("$xr", t.ExitReason);
                await cmd.ExecuteNonQueryAsync();
            }

            await tx.CommitAsync();
            run.Id = runId;
            return runId;
        }
        finally { _writeLock.Release(); }
    }

    public async Task<List<BacktestRun>> GetBacktestRunsAsync(int limit = 20)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM backtest_runs ORDER BY id DESC LIMIT $lim";
        cmd.Parameters.AddWithValue("$lim", limit);
        var list = new List<BacktestRun>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            list.Add(new BacktestRun
            {
                Id = r.GetInt64(r.GetOrdinal("id")),
                CreatedAtIst = r.GetString(r.GetOrdinal("created_at_ist")),
                DaysRequested = r.GetInt32(r.GetOrdinal("days_requested")),
                TradingDaysTested = r.GetInt32(r.GetOrdinal("trading_days_tested")),
                StartDate = r.GetString(r.GetOrdinal("start_date")),
                EndDate = r.GetString(r.GetOrdinal("end_date")),
                UniverseMode = r.GetString(r.GetOrdinal("universe_mode")),
                SymbolsScanned = r.GetInt32(r.GetOrdinal("symbols_scanned")),
                SignalTimeIst = r.GetString(r.GetOrdinal("signal_time_ist")),
                Capital = (decimal)r.GetDouble(r.GetOrdinal("capital")),
                IncludeCharges = r.GetInt32(r.GetOrdinal("include_charges")) == 1,
                SlippagePct = (decimal)r.GetDouble(r.GetOrdinal("slippage_pct")),
                TotalTrades = r.GetInt32(r.GetOrdinal("total_trades")),
                TotalNetPnl = (decimal)r.GetDouble(r.GetOrdinal("total_net_pnl")),
                DurationMs = r.GetInt64(r.GetOrdinal("duration_ms")),
                Notes = r.GetString(r.GetOrdinal("notes"))
            });
        }
        return list;
    }

    public async Task<BacktestRun?> GetBacktestRunByIdAsync(long id)
    {
        var runs = await GetBacktestRunsAsync(200);
        return runs.FirstOrDefault(r => r.Id == id);
    }

    public async Task<List<BacktestTrade>> GetBacktestTradesAsync(long runId, string? strategy = null)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        var stratClause = !string.IsNullOrWhiteSpace(strategy) && strategy != "ALL" ? "AND strategy = $s" : "";
        cmd.CommandText = $"SELECT * FROM backtest_trades WHERE run_id = $rid {stratClause} ORDER BY trade_date DESC, strategy ASC, id DESC";
        cmd.Parameters.AddWithValue("$rid", runId);
        if (stratClause.Length > 0) cmd.Parameters.AddWithValue("$s", strategy!);

        var list = new List<BacktestTrade>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            list.Add(new BacktestTrade
            {
                Id = r.GetInt64(r.GetOrdinal("id")),
                RunId = r.GetInt64(r.GetOrdinal("run_id")),
                TradeDate = r.GetString(r.GetOrdinal("trade_date")),
                Strategy = r.GetString(r.GetOrdinal("strategy")),
                Symbol = r.GetString(r.GetOrdinal("symbol")),
                Direction = r.GetString(r.GetOrdinal("direction")),
                Status = r.GetString(r.GetOrdinal("status")),
                TriggerPrice = (decimal)r.GetDouble(r.GetOrdinal("trigger_price")),
                SignalPrice = (decimal)r.GetDouble(r.GetOrdinal("signal_price")),
                StopLoss = (decimal)r.GetDouble(r.GetOrdinal("stop_loss")),
                Target1 = (decimal)r.GetDouble(r.GetOrdinal("target_1")),
                Rvol = (decimal)r.GetDouble(r.GetOrdinal("rvol")),
                Score = (decimal)r.GetDouble(r.GetOrdinal("score")),
                EntryTimeIst = r.IsDBNull(r.GetOrdinal("entry_time_ist")) ? null : r.GetString(r.GetOrdinal("entry_time_ist")),
                EntryPrice = r.IsDBNull(r.GetOrdinal("entry_price")) ? null : (decimal)r.GetDouble(r.GetOrdinal("entry_price")),
                ExitTimeIst = r.IsDBNull(r.GetOrdinal("exit_time_ist")) ? null : r.GetString(r.GetOrdinal("exit_time_ist")),
                ExitPrice = r.IsDBNull(r.GetOrdinal("exit_price")) ? null : (decimal)r.GetDouble(r.GetOrdinal("exit_price")),
                InitialQty = r.GetInt32(r.GetOrdinal("initial_qty")),
                GrossPnl = (decimal)r.GetDouble(r.GetOrdinal("gross_pnl")),
                Fees = (decimal)r.GetDouble(r.GetOrdinal("fees")),
                SlippageCost = (decimal)r.GetDouble(r.GetOrdinal("slippage_cost")),
                NetPnl = (decimal)r.GetDouble(r.GetOrdinal("net_pnl")),
                RMultiple = (decimal)r.GetDouble(r.GetOrdinal("r_multiple")),
                ExitReason = r.GetString(r.GetOrdinal("exit_reason"))
            });
        }
        return list;
    }

    public async Task DeleteBacktestRunAsync(long id)
    {
        await _writeLock.WaitAsync();
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA foreign_keys = ON; DELETE FROM backtest_runs WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            await cmd.ExecuteNonQueryAsync();
        }
        finally { _writeLock.Release(); }
    }

    private static void BindTradeParams(SqliteCommand cmd, PaperTrade t)
    {
        cmd.Parameters.AddWithValue("$sig", t.SignalId.HasValue ? t.SignalId.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("$date", t.TradeDate);
        cmd.Parameters.AddWithValue("$strat", t.Strategy);
        cmd.Parameters.AddWithValue("$sym", t.Symbol);
        cmd.Parameters.AddWithValue("$dir", t.Direction);
        cmd.Parameters.AddWithValue("$st", t.Status);
        cmd.Parameters.AddWithValue("$tp", (double)t.TriggerPrice);
        cmd.Parameters.AddWithValue("$et", (object?)t.EntryTimeIst ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ep", t.EntryPrice.HasValue ? (double)t.EntryPrice.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("$isl", (double)t.InitialStopLoss);
        cmd.Parameters.AddWithValue("$csl", (double)t.CurrentStopLoss);
        cmd.Parameters.AddWithValue("$t1", (double)t.Target1);
        cmd.Parameters.AddWithValue("$t2", (double)t.Target2);
        cmd.Parameters.AddWithValue("$iq", t.InitialQty);
        cmd.Parameters.AddWithValue("$rq", t.RemainingQty);
        cmd.Parameters.AddWithValue("$tq", t.T1BookedQty);
        cmd.Parameters.AddWithValue("$t1p", t.T1ExitPrice.HasValue ? (double)t.T1ExitPrice.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("$t1t", (object?)t.T1ExitTimeIst ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$xt", (object?)t.ExitTimeIst ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$xp", t.ExitPrice.HasValue ? (double)t.ExitPrice.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("$lp", t.LastPrice.HasValue ? (double)t.LastPrice.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("$re", t.RunningExtreme.HasValue ? (double)t.RunningExtreme.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("$atr", (double)t.Atr);
        cmd.Parameters.AddWithValue("$cap", (double)t.CapitalAllocated);
        cmd.Parameters.AddWithValue("$gp", (double)t.GrossPnl);
        cmd.Parameters.AddWithValue("$fees", (double)t.Fees);
        cmd.Parameters.AddWithValue("$slip", (double)t.SlippageCost);
        cmd.Parameters.AddWithValue("$np", (double)t.NetPnl);
        cmd.Parameters.AddWithValue("$up", (double)t.UnrealizedPnl);
        cmd.Parameters.AddWithValue("$rm", (double)t.RMultiple);
        cmd.Parameters.AddWithValue("$xr", t.ExitReason);
        cmd.Parameters.AddWithValue("$xm", t.ExitModel);
        cmd.Parameters.AddWithValue("$src", t.DataSource);
        cmd.Parameters.AddWithValue("$demo", t.IsDemo ? 1 : 0);
    }

    private static ScanSignal MapSignal(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(r.GetOrdinal("id")),
        ScanRunId = r.GetInt64(r.GetOrdinal("scan_run_id")),
        TradeDate = r.GetString(r.GetOrdinal("trade_date")),
        SignalTimeIst = r.GetString(r.GetOrdinal("signal_time_ist")),
        Strategy = r.GetString(r.GetOrdinal("strategy")),
        Symbol = r.GetString(r.GetOrdinal("symbol")),
        Direction = r.GetString(r.GetOrdinal("direction")),
        Score = (decimal)r.GetDouble(r.GetOrdinal("score")),
        EntryQuality = r.GetString(r.GetOrdinal("entry_quality")),
        CurrentPrice = (decimal)r.GetDouble(r.GetOrdinal("current_price")),
        TriggerPrice = (decimal)r.GetDouble(r.GetOrdinal("trigger_price")),
        StopLoss = (decimal)r.GetDouble(r.GetOrdinal("stop_loss")),
        Target1 = (decimal)r.GetDouble(r.GetOrdinal("target_1")),
        Target2 = (decimal)r.GetDouble(r.GetOrdinal("target_2")),
        Rvol = (decimal)r.GetDouble(r.GetOrdinal("rvol")),
        Vwap = (decimal)r.GetDouble(r.GetOrdinal("vwap")),
        VwapDistPct = (decimal)r.GetDouble(r.GetOrdinal("vwap_dist_pct")),
        OrbHigh = (decimal)r.GetDouble(r.GetOrdinal("orb_high")),
        OrbLow = (decimal)r.GetDouble(r.GetOrdinal("orb_low")),
        Atr = (decimal)r.GetDouble(r.GetOrdinal("atr")),
        AtrPct = (decimal)r.GetDouble(r.GetOrdinal("atr_pct")),
        Rsi = (decimal)r.GetDouble(r.GetOrdinal("rsi")),
        EmaTrend = r.GetString(r.GetOrdinal("ema_trend")),
        ChasePenalty = (decimal)r.GetDouble(r.GetOrdinal("chase_penalty")),
        SuggestedQty = r.GetInt32(r.GetOrdinal("suggested_qty")),
        Allocation = (decimal)r.GetDouble(r.GetOrdinal("allocation")),
        Status = r.GetString(r.GetOrdinal("status")),
        Reasons = r.GetString(r.GetOrdinal("reasons")),
        IsSwing = r.GetInt32(r.GetOrdinal("is_swing")) == 1,
        MarketCapCr = r.IsDBNull(r.GetOrdinal("market_cap_cr")) ? null : (decimal)r.GetDouble(r.GetOrdinal("market_cap_cr")),
        CapBucket = r.GetString(r.GetOrdinal("cap_bucket")),
        Pct1M = r.IsDBNull(r.GetOrdinal("pct_1m")) ? null : (decimal)r.GetDouble(r.GetOrdinal("pct_1m")),
        Pct3M = r.IsDBNull(r.GetOrdinal("pct_3m")) ? null : (decimal)r.GetDouble(r.GetOrdinal("pct_3m")),
        NewsRisk = r.GetString(r.GetOrdinal("news_risk")),
        NewsSummary = r.GetString(r.GetOrdinal("news_summary")),
        NewsUrl = r.GetString(r.GetOrdinal("news_url"))
    };

    private static PaperTrade MapTrade(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(r.GetOrdinal("id")),
        SignalId = r.IsDBNull(r.GetOrdinal("signal_id")) ? null : r.GetInt64(r.GetOrdinal("signal_id")),
        TradeDate = r.GetString(r.GetOrdinal("trade_date")),
        Strategy = r.GetString(r.GetOrdinal("strategy")),
        Symbol = r.GetString(r.GetOrdinal("symbol")),
        Direction = r.GetString(r.GetOrdinal("direction")),
        Status = r.GetString(r.GetOrdinal("status")),
        TriggerPrice = (decimal)r.GetDouble(r.GetOrdinal("trigger_price")),
        EntryTimeIst = r.IsDBNull(r.GetOrdinal("entry_time_ist")) ? null : r.GetString(r.GetOrdinal("entry_time_ist")),
        EntryPrice = r.IsDBNull(r.GetOrdinal("entry_price")) ? null : (decimal)r.GetDouble(r.GetOrdinal("entry_price")),
        InitialStopLoss = (decimal)r.GetDouble(r.GetOrdinal("initial_stop_loss")),
        CurrentStopLoss = (decimal)r.GetDouble(r.GetOrdinal("current_stop_loss")),
        Target1 = (decimal)r.GetDouble(r.GetOrdinal("target_1")),
        Target2 = (decimal)r.GetDouble(r.GetOrdinal("target_2")),
        InitialQty = r.GetInt32(r.GetOrdinal("initial_qty")),
        RemainingQty = r.GetInt32(r.GetOrdinal("remaining_qty")),
        T1BookedQty = r.GetInt32(r.GetOrdinal("t1_booked_qty")),
        T1ExitPrice = r.IsDBNull(r.GetOrdinal("t1_exit_price")) ? null : (decimal)r.GetDouble(r.GetOrdinal("t1_exit_price")),
        T1ExitTimeIst = r.IsDBNull(r.GetOrdinal("t1_exit_time_ist")) ? null : r.GetString(r.GetOrdinal("t1_exit_time_ist")),
        ExitTimeIst = r.IsDBNull(r.GetOrdinal("exit_time_ist")) ? null : r.GetString(r.GetOrdinal("exit_time_ist")),
        ExitPrice = r.IsDBNull(r.GetOrdinal("exit_price")) ? null : (decimal)r.GetDouble(r.GetOrdinal("exit_price")),
        LastPrice = r.IsDBNull(r.GetOrdinal("last_price")) ? null : (decimal)r.GetDouble(r.GetOrdinal("last_price")),
        RunningExtreme = r.IsDBNull(r.GetOrdinal("running_extreme")) ? null : (decimal)r.GetDouble(r.GetOrdinal("running_extreme")),
        Atr = (decimal)r.GetDouble(r.GetOrdinal("atr")),
        CapitalAllocated = (decimal)r.GetDouble(r.GetOrdinal("capital_allocated")),
        GrossPnl = (decimal)r.GetDouble(r.GetOrdinal("gross_pnl")),
        Fees = (decimal)r.GetDouble(r.GetOrdinal("fees")),
        SlippageCost = (decimal)r.GetDouble(r.GetOrdinal("slippage_cost")),
        NetPnl = (decimal)r.GetDouble(r.GetOrdinal("net_pnl")),
        UnrealizedPnl = (decimal)r.GetDouble(r.GetOrdinal("unrealized_pnl")),
        RMultiple = (decimal)r.GetDouble(r.GetOrdinal("r_multiple")),
        ExitReason = r.GetString(r.GetOrdinal("exit_reason")),
        ExitModel = r.GetString(r.GetOrdinal("exit_model")),
        DataSource = r.GetString(r.GetOrdinal("data_source")),
        IsDemo = r.GetInt32(r.GetOrdinal("is_demo")) == 1
    };

    private static ImprovementNote MapNote(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(r.GetOrdinal("id")),
        CreatedAtIst = r.GetString(r.GetOrdinal("created_at_ist")),
        UpdatedAtIst = r.GetString(r.GetOrdinal("updated_at_ist")),
        WeekLabel = r.GetString(r.GetOrdinal("week_label")),
        Strategy = r.GetString(r.GetOrdinal("strategy")),
        Category = r.GetString(r.GetOrdinal("category")),
        Priority = r.GetString(r.GetOrdinal("priority")),
        Status = r.GetString(r.GetOrdinal("status")),
        Title = r.GetString(r.GetOrdinal("title")),
        Observation = r.GetString(r.GetOrdinal("observation")),
        Hypothesis = r.GetString(r.GetOrdinal("hypothesis")),
        ActionItem = r.GetString(r.GetOrdinal("action_item")),
        MetricsSnapshot = r.GetString(r.GetOrdinal("metrics_snapshot")),
        ReviewOutcome = r.GetString(r.GetOrdinal("review_outcome"))
    };
}
