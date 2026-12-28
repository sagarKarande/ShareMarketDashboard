# ShareMarketApp — Session Handoff (29 Dec 2026)

## Where Everything Lives
- **App Folder:** `E:\ShareMarketApp\`
- **Local Launcher (direct DB):** `E:\ShareMarketApp\run_app.bat` (`http://localhost:5055`)
- **Local IIS Website (GitHub Mirror, Trusted HTTPS):** `https://sharemarket.local` (and `http://sharemarket.local`) — `C:\inetpub\ShareMarketApp\`
- **1-Click Sync & Open IIS Launcher:** `E:\ShareMarketApp\Open_ShareMarket_Dashboard.bat` → `E:\ShareMarketApp\sync_and_open_iis.ps1`
- **Republish IIS After Code Updates (PowerShell Admin):** `powershell -ExecutionPolicy Bypass -File E:\ShareMarketApp\setup_iis.ps1`
- **Database:** `E:\ShareMarketApp\Data\sharemarket.db` (SQLite, WAL mode — capital `D` for Linux compatibility)
- **GitHub Repository:** `https://github.com/sagarKarande/ShareMarketDashboard` (`main`, Public)
- **Live 24×7 iPhone / Mobile Dashboard (GitHub Pages):** `https://sagarkarande.github.io/ShareMarketDashboard/`
- **GitHub Actions Workflow:** `.github/workflows/daily-paper-trade.yml` (`workflow_dispatch` only — active!)
- **Plain-English Guides (all updated 29 Dec 2026):**
  - `E:\ShareMarketApp\USER_GUIDE.html` (`/guide` — all 8 laptop tabs, columns, statuses, dropdowns, settings, glossary)
  - `E:\ShareMarketApp\MOBILE_DASHBOARD_GUIDE.html` (all 5 mobile tabs, columns, statuses, dropdowns, real 28 Dec example)
  - `E:\ShareMarketApp\GITHUB_SETUP.html` (`cron-job.org` + GitHub Actions + Telegram + IIS sync)
  - `E:\ShareMarketApp\README.md` (clean front door + links)
  - `E:\ShareMarketApp\DEPLOY_ORACLE_FREE.html` (`/deploy-guide`)
- **Build Status:** `0 Warning(s), 0 Error(s)` (Release verified, smoke-tested `--auto-run export` EXIT CODE 0)

## Live Automation (Exact IST Times via cron-job.org, ₹0, Laptop OFF)
- **Why changed on 28 Dec:** GitHub Actions free `schedule:` cron fired **~9 hours late** (`10:15` ran at `19:12`, `10:45` at `19:51`, `11:15` at `20:21`, remaining runs dropped). Removed `schedule:` in commit `134a35a`.
- **Now active on `cron-job.org` (`Asia/Kolkata`, Mon–Fri → `workflow_dispatch`):**
  - `10:15 IST` → `scan`
  - `10:45, 11:45, 12:45, 13:45, 14:45 IST` → `check`
  - `11:15, 12:15, 13:15, 14:15 IST` → `check`
  - `15:20 IST` → `settle`
  - Both test dispatches verified green (`#52351950062` @ `23:22:42 IST`, `#52352573189` @ `23:26:17 IST`), zero duplicates.
- **Telegram Bot:** `@MysharemarketSK_bot` (`TELEGRAM_CHAT_ID = 1194041594`)
- **GitHub Secrets Configured:** `TELEGRAM_BOT_TOKEN`, `TELEGRAM_CHAT_ID`
- **Security reminders:**
  1. Rotate GitHub fine-grained token `cron-job-sharemarket` (was pasted inside copied cron-job.org output) and update the `Authorization: Bearer ...` header in all 4 jobs.
  2. Revoke old Telegram bot token via `/revoke` in `@BotFather` if not already done.

## Current Saved Settings & Strategy Lineup
- **Capital:** `₹1,00,000` (per strategy arena)
- **Max Positions / Strategy:** `2` (`MaxAllocationPct = 50%`, ₹50k/slot; `RiskPerTradePct = 1%`)
- **MIS Intraday Leverage:** `1.0× Cash` *(safe default — new optional setting `1×`–`5×` added in `e210535`, with `1%` risk cap enforced on ALL strategies including `CLAUDE_TOP5` when leverage > 1×!)*
- **Universe:** `NIFTY50` | **ORB:** `15m` | **Min RVOL:** `1.2x` | **Cutoff:** `11:30` | **Square-Off:** `15:15`
- **Charges & Slippage:** Enabled (`0.05%` slippage each side + full NSE MIS charges)
- **Active Strategies (all 6 + `LONG_TERM_SWING` intact):**
  `ORB_VWAP_PRO`, `ORB_SIP_CRABEL`, `UNIFIED_PRO`, `CHATGPT_V2`, `CLAUDE_TOP5`, `ADAPTIVE_BRAIN`

## Recent Results & Milestones
- **Mon, 28 Dec 2026 (Day 1 live forward paper trading — `NIFTY50`, Nifty `+0.15% SIDEWAYS`):**
  - 12 LONG trades closed (`15:15` `CLOSED_EOD`, 0 SL / 0 Target hits). `11/12` were gross positive (`+₹300.44` gross), friction `₹1,218.74` (`₹627.06` fees + `₹591.68` slip), **Net `-₹918.30`**.
  - Ranking: `CLAUDE_TOP5` `-₹87.18` (1W/1L) | `UNIFIED_PRO` `-₹87.50` | `ORB_VWAP_PRO` `-₹105.10` | `ADAPTIVE_BRAIN` `-₹105.10` | `CHATGPT_V2` `-₹111.56` | `ORB_SIP_CRABEL` `-₹421.86` (`ITC` `-₹378.31`).
- **42-Day Historical Baseline (Run #10, `NIFTY50`, `2026-10-26` → `2026-12-24`):**
  - **`ORB_VWAP_PRO`**: 76 closed, **50.0% WR**, Net **`+₹6,047.49`**, PF **`1.38`**, `+0.12R` *(H1 `+₹4,688`, H2 `+₹1,359`)* — **#1!**
  - `CLAUDE_TOP5`: `+₹3,409.69` | `UNIFIED_PRO`: `+₹1,294.20` | `CHATGPT_V2`: `-₹582.38` | `ADAPTIVE_BRAIN`: `-₹1,934.27` | `ORB_SIP_CRABEL`: *pending 42-day backtest*.
- **Pushed `e210535` (29 Dec):**
  - Optional `IntradayLeverage` (`1×`–`5×`, default `1× Cash`, risk-capped for all strategies).
  - Fixed `NewsRiskService.cs` false alarms (headline-to-stock relevance filter + word-boundary matching for short tickers like `ITC`, replaced generic `"earnings"` with event phrases, matched summary keyword to actual displayed headline).

## Next Steps
1. **Re-run `setup_iis.ps1` (PowerShell Admin)** to publish `e210535` + updated plain-English guides to `C:\inetpub\ShareMarketApp\`.
2. **Verify Tue, 29 Dec `10:15 IST` Telegram alert** fires on time via `cron-job.org` (and confirm cleaner News Risk badges!).
3. **Run 42-day Backtest (`NIFTY50`)** in the laptop app to compare `ORB_SIP_CRABEL` vs `ORB_VWAP_PRO` (and optionally compare `1×` vs `5×` MIS with 1% risk cap).
4. **Rotate pasted GitHub PAT (`cron-job-sharemarket`)** and old Telegram token if still pending.
5. **Forward-paper-trade at `1× Cash` for 4–8 weeks** before considering real money or margin.
