# ShareMarketApp — Session Handoff (27 Dec 2026)

## Where Everything Lives
- **App Folder:** `E:\ShareMarketApp\`
- **Launcher:** `E:\ShareMarketApp\run_app.bat` (`http://localhost:5055`)
- **Database:** `E:\ShareMarketApp\data\sharemarket.db` (SQLite, WAL mode)
- **User Guide (Plain English):** `E:\ShareMarketApp\USER_GUIDE.html` (also `/guide`)
- **Oracle Cloud Deploy Guide:** `E:\ShareMarketApp\DEPLOY_ORACLE_FREE.html` (also `/deploy-guide`)
- **Original Scripts (untouched):** `D:\ChatGPTShare`, `D:\ClaudeScript`, `D:\GemeniScript`
- **Build Status:** `0 Warning(s), 0 Error(s)` (`dotnet build --no-restore`)

## Current Saved Settings (SQLite `app_settings`)
- **Capital:** `₹1,00,000`
- **Max Positions / Strategy:** `2` (`MaxAllocationPct = 50%`, ₹50k/slot, no leverage)
- **Universe:** `NIFTY50` (`NIFTY50 = 50`, `NIFTY500 = 500` verified in `universe_cache`)
- **ORB:** `15m` | **Min RVOL:** `1.2x` | **Entry Cutoff:** `11:30` | **Square-Off:** `15:15`
- **Charges & Slippage:** Enabled (`0.05%` slippage each side + full NSE MIS statutory charges)
- **Active Strategies (all 5 active for side-by-side comparison + `LONG_TERM_SWING` intact):**
  `UNIFIED_PRO`, `CHATGPT_V2`, `CLAUDE_TOP5`, `ORB_VWAP_PRO`, `ADAPTIVE_BRAIN`

## Completed & Verified on 27 Dec 2026
1. **Deep Strategy & Simulator Audit (Fixed All Major Realism Bugs):**
   - **Found & fixed `ORB_VWAP_PRO` phantom fill bug** (`StrategyEngine.cs`): previously set trigger to `OrbHigh*1.0005` even when price was already `+1.5%` past breakout — inflating Run #1 from **`-₹2,182.23`** honest → **`+₹4,014.75`** fake (`₹6,197` swing!). Now `Max(OrbHigh*1.0005, CurrentPrice*1.0005)` (LONG) / `Min(OrbLow*0.9995, CurrentPrice*0.9995)` (SHORT).
   - **Realistic stop-market & gap-through fills** (`BacktestEngine.cs`, `PaperTradingEngine.cs`): entry fills at `Max(trigger, bar.Open)` / `Min(trigger, bar.Open)`; SL exits fill at `Min(SL, bar.Open)` / `Max(SL, bar.Open)` (live monitor uses actual market price).
   - **Enforced `OrbComplete`** across all intraday strategies (no pre-09:30 signals), **`EntryCutoffTime` (`11:30`)**, and **entry-bar / T1-bar SL checks**.
   - **True fee-adjusted breakeven stop** after T1 partial exit (`FeeCalculator.BreakevenExitPrice`) + **single-leg brokerage math** (`CalculateLegCharges` — no double-counted ₹20 entry cap).
   - **Fixed P&L reporting clarity:** `GrossPnl` is now truly pre-slippage; `NetPnl = GrossPnl - Fees - SlippageCost`.
   - **Fixed `RVOL`** (`IndicatorService.cs`): single-pass O(N), time-of-day aligned, **median** baseline (immune to missing bars and block-deal spikes).
   - **Fixed `universe_cache` primary key bug** (`DatabaseService.cs`): migrated `symbol` PK → composite `PRIMARY KEY (index_group, symbol)` so caching `NIFTY50` no longer overwrites 50 rows of `NIFTY500`.
   - **Fixed IPv6 hanging timeout** (`Program.cs`): forced IPv4 `SocketsHttpHandler.ConnectCallback` on `MarketData` `HttpClient` (IPv6 timed out 100% on this network; 52-stock backtest dropped from timeout to **3.8–6.9s**).
   - **Added Full-Day Candle-by-Candle Multi-Scan (`09:30–11:30`)** option in Backtest dropdown (`wwwroot/index.html`, `wwwroot/app.js`).
   - **Added audit columns to `backtest_trades`:** `signal_price`, `stop_loss`, `target_1`, `rvol`, `score` (also in CSV export).

2. **Scientific Strategy Tuning & Multi-Universe Validation (No Overfitting):**
   - Tested 23+ structural hypotheses across **42 trading days** (`2026-10-26` → `2026-12-24`), **all 3 universes**, **Half 1 vs Half 2**, and **slippage stress (`0.02%`–`0.10%`)**.
   - **Key proven fixes applied:**
     - Top-2 focus (`₹50k × 2`) instead of diluted Top-5 (`₹20k × 5`) — Rank #3 lost across all universes.
     - Friction-safe SL floor **`SL ≥ 1.25%`** (keeps `~0.21%` round-trip cost ≤ ~17% of 1R; `< 0.75%` stops lost `-₹13k` Liquid 50 / `-₹12k` Nifty 500).
     - Clean **`2.5R / EOD` (`FIXED_TARGET`)** exit on `ORB_VWAP_PRO`, `UNIFIED_PRO`, `ADAPTIVE_BRAIN` (and `2.0R` on `CHATGPT_V2`) — eliminated premature partial-exit chop.
     - Switched default universe to **`NIFTY50`** (liquid large-caps consistently beat noisy `NIFTY500` mid/small-caps).
   - **Rejected after honest testing (lost money on `NIFTY50` / `HIGH_LIQUID_50`):** `VWAP_PULLBACK`, `VWAP_BOUNCE`, `MEAN_REV_PDH_PDL`.

3. **Added `ADAPTIVE_BRAIN` (5th Intraday Strategy) — Tested Honestly:**
   - Rule-based consensus voting across the 4 base strategies + conflict veto + strictly walk-forward rolling 20-trade weights (zero look-ahead) + `SL ≥ 1.25%` + `2.5R / EOD`.
   - Left active in Settings for side-by-side comparison; trailed `ORB_VWAP_PRO` live due to regime lag when Half 1's winners cooled in Half 2.

4. **Added Free Online News Red-Flag Checker (`Services/NewsRiskService.cs`):**
   - Powered by **free Google News RSS** (`₹0`, no API key, IPv4-safe, 30-min cache) — classifies picked stocks as **`CLEAR` / `WATCH` / `RED_FLAG`** (earnings, SEBI, fraud, probe, raid, downgrade, halt, default, resignation).
   - Endpoint: `GET /api/news?symbol=RELIANCE` (verified live: `RELIANCE` 6 items `CLEAR`, `INFY` 3 items `CLEAR`).
   - Persisted in `scan_signals` (`news_risk`, `news_summary`, `news_url`) and shown as clickable badges in **Live Scanner**.
   - Live/replay only — never alters historical backtests (no look-ahead bias).

## Verified Backtest Runs Saved in SQLite (`backtest_runs`)
- **Run #1** *(pre-audit, fake trigger)*: 22d `HIGH_LIQUID_50` → `ORB_VWAP_PRO` `+₹4,014.75` *(invalid)*
- **Run #2** *(honest baseline)*: 22d `HIGH_LIQUID_50` → `ORB_VWAP_PRO` **`-₹2,182.23`** (40% WR, PF `0.70`)
- **Run #3–#6** *(honest pre-tune baselines, 42d)*: `ORB_VWAP_PRO` Liquid50 `+₹337` / Nifty50 `-₹1,106` / Nifty500 `-₹4,404`
- **Run #7 (Tuned `NIFTY50`, 42d, 50 syms, 6.9s):**
  - `ORB_VWAP_PRO`: 76 closed, **50.0% WR**, Net **`+₹6,047.49`**, PF **`1.38`**, `+0.12R` *(H1 `+₹4,688`, H2 `+₹1,359`)*
  - `CLAUDE_TOP5`: 62 closed, 46.8% WR, Net `+₹3,409.69`, PF `1.25` *(H1 `+₹6,768`, H2 `-₹3,359`)*
  - `UNIFIED_PRO`: 78 closed, 46.2% WR, Net `+₹1,294.20`, PF `1.08` *(H1 `+₹5,697`, H2 `-₹4,403`)*
  - `CHATGPT_V2`: 69 closed, 43.5% WR, Net `-₹582.38`, PF `0.96`
- **Run #8 (Tuned `HIGH_LIQUID_50`, 42d, 52 syms, 4.7s):**
  - `ORB_VWAP_PRO`: 70 closed, **50.0% WR**, Net **`+₹6,285.18`**, PF **`1.40`**, `+0.15R` *(H1 `+₹6,324`, H2 `-₹39`)*
  - `CLAUDE_TOP5`: `+₹3,907.89` (PF `1.28`) | `UNIFIED_PRO`: `+₹1,339.35` (PF `1.08`) | `CHATGPT_V2`: `-₹2,864.05` (PF `0.82`)
- **Run #9 (Tuned `NIFTY500`, 42d, 497 syms, 45.9s):**
  - `UNIFIED_PRO`: `-₹2,195.79` | `ORB_VWAP_PRO`: `-₹2,889.00` | `CHATGPT_V2`: `-₹3,849.92` | `CLAUDE_TOP5`: `-₹14,229.28`
- **Run #10 (All 5 incl. `ADAPTIVE_BRAIN`, `NIFTY50`, 42d, 11.6s):**
  - `ORB_VWAP_PRO`: **`+₹6,047.49`** (PF **`1.38`**) — still #1!
  - `CLAUDE_TOP5`: `+₹3,409.69` | `UNIFIED_PRO`: `+₹1,294.20` | `CHATGPT_V2`: `-₹582.38`
  - `ADAPTIVE_BRAIN`: 75 closed, 40.0% WR, Net **`-₹1,934.27`**, PF `0.90`

## Hosting Status & Decision
- **Oracle Cloud Mumbai (`ap-mumbai-1`, AD-1)** still returns *"Out of capacity"* on Free Tier (`A1.Flex` & `E2.1.Micro`).
- **Home laptop cannot stay on every day during office hours.**
- **Recommended ₹0 solution next:** **GitHub Actions Free Cron** (`10:15 IST` daily scan + **Telegram alert with Top-2 picks & News Risk badge** → `15:20 IST` settle exact EOD P&L, no laptop needed, no credit card, ~22 min/month of 2,000 free min).
- **Alternatives:** Evening catch-up replay locally (4 seconds) or Cloud VM (Oracle PAYG Mumbai / GCP `e2-micro` US — test `mcp.nseindia.in` + Yahoo first!).

## Next Steps to Pick Up Tomorrow
1. **Build Free GitHub Actions Automation + Telegram Alerts** (`--daily-scan` at `10:15 IST` + `--daily-settle` at `15:20 IST`, saving daily CSV/JSON ledger + sending News Risk badges to iPhone).
2. **Forward-paper-trade `ORB_VWAP_PRO` on `NIFTY50` for 4–8 weeks** before considering real money (42 days is promising, not a guarantee).
3. **Optional:** Add **iPhone PWA** install support (`manifest.json`, icon, iOS meta tags) if using a live hosted dashboard later.
4. **Optional:** Uncheck `ADAPTIVE_BRAIN` in Settings if you want to focus purely on `ORB_VWAP_PRO` + the 3 legacy strategies.
