# ShareMarketApp — NSE Paper Trading Arena

An automatic **paper-trading & backtesting dashboard** for **NSE stocks (NIFTY 50 / High-Liquid 52 / NIFTY 500)**.  
**No real money is ever traded.** It exists to test, compare, and learn intraday trading strategies with honest real-world NSE charges and slippage.

---

## Live Links & Quick Launch

| What | Where |
|---|---|
| **iPhone / Mobile Dashboard (24×7)** | https://sagarkarande.github.io/ShareMarketDashboard/ |
| **Laptop IIS Mirror (8-tab full view)** | Double-click **`Open_ShareMarket_Dashboard.bat`** → `https://sharemarket.local` |
| **Laptop Direct App (full control)** | Double-click **`run_app.bat`** → `http://localhost:5055` |
| **GitHub Actions Runs (check health)** | https://github.com/sagarKarande/ShareMarketDashboard/actions |

---

## Plain-English Guides (Start Here!)

- **[USER_GUIDE.html](./USER_GUIDE.html)** — Complete layman guide to the **Laptop Dashboard**: every tab (all 8), every button, every column, every status, every dropdown, every strategy (all 6), and every setting (including `MIS Intraday Leverage`).
- **[MOBILE_DASHBOARD_GUIDE.html](./MOBILE_DASHBOARD_GUIDE.html)** — Complete layman guide to the **iPhone / Mobile Dashboard**: every tab (all 5), every column, every status, every dropdown, news badges, charts, and how to read your daily numbers in 2 minutes.
- **[GITHUB_SETUP.html](./GITHUB_SETUP.html)** — How the **₹0 automatic cloud setup** works (`cron-job.org` exact-time triggers → GitHub Actions → Telegram alerts → GitHub Pages).
- **[DEPLOY_ORACLE_FREE.html](./DEPLOY_ORACLE_FREE.html)** — Optional guide if you ever want to host on a free Oracle Cloud VM.

---

## Automatic Schedule (Mon–Fri, `Asia/Kolkata`, Laptop OFF)

Triggered on exact IST times by **`cron-job.org`** calling GitHub Actions (`workflow_dispatch`):

| Time (IST) | Mode | What Happens |
|---|---|---|
| **10:00 AM** | `scan` | Scans `NIFTY50` (validated sweet spot!), runs all 6 strategies, checks stock news risk, queues Top-2 trades per strategy, sends **Telegram alert**, updates iPhone dashboard. |
| **10:15 AM – 2:45 PM** *(every 30 min)* | `check` | Checks if triggers, stop-loss, targets, or trailing stops were hit. Sends Telegram updates when anything changes. |
| **3:20 PM** | `settle` | Squares off remaining trades at `15:15 IST`, deducts realistic NSE fees + slippage, sends **Telegram EOD summary**, saves `trades.csv` + `dashboard.json`. |

---

## Active Settings & Safety Defaults

- **Capital:** `₹1,00,000` (virtual paper money per strategy)
- **Max Open Trades / Strategy:** `2` (focused Top-2 picks)
- **MIS Intraday Leverage:** `1× Cash (No Margin)` *(recommended safe default; optional `2×–5×` with `1%` risk cap enforced on every strategy)*
- **Risk Cap / Trade:** `1%` (`₹1,000` max planned loss per trade on `₹1L`)
- **Fees & Slippage:** Enabled (`0.05%` slippage each way + full NSE MIS brokerage, STT, GST, exchange, SEBI, stamp duty)
- **Strategies (6 intraday + 1 swing):** `ORB_VWAP_PRO`, `ORB_SIP_CRABEL`, `UNIFIED_PRO`, `CHATGPT_V2`, `CLAUDE_TOP5`, `ADAPTIVE_BRAIN` (+ `LONG_TERM_SWING`)
