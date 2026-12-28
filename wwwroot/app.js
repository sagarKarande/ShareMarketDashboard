(() => {
  const $ = (id) => document.getElementById(id);
  const charts = {};
  let currentSettings = null;
  let currentPeriod = "WEEK";
  let currentTab = "scanner";
  let currentWeekLabel = "";

  const STRATEGY_LABELS = {
    UNIFIED_PRO: "Unified Pro",
    CHATGPT_V2: "ChatGPT V2",
    CLAUDE_TOP5: "Claude Top-5",
    ORB_VWAP_PRO: "ORB + VWAP Pro",
    ORB_SIP_CRABEL: "Stocks-in-Play + NR7",
    ADAPTIVE_BRAIN: "Adaptive Brain",
    LONG_TERM_SWING: "Long-Term / Swing"
  };

  function inr(v) {
    const n = Number(v || 0);
    return "₹" + n.toLocaleString("en-IN", { minimumFractionDigits: 2, maximumFractionDigits: 2 });
  }
  function inr0(v) {
    const n = Number(v || 0);
    return "₹" + n.toLocaleString("en-IN", { maximumFractionDigits: 0 });
  }
  function pnlClass(v) { return Number(v) > 0 ? "pos" : Number(v) < 0 ? "neg" : ""; }
  function shortStrat(code) { return STRATEGY_LABELS[code] || code; }
  function esc(s) {
    return String(s ?? "").replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;").replace(/"/g, "&quot;");
  }

  function toast(msg, isError = false) {
    const el = $("toast");
    el.textContent = msg;
    el.style.borderColor = isError ? "var(--red)" : "var(--primary)";
    el.classList.add("show");
    clearTimeout(toast._t);
    toast._t = setTimeout(() => el.classList.remove("show"), 3500);
  }

  async function api(url, opts = {}) {
    const resp = await fetch(url, {
      headers: { "Content-Type": "application/json" },
      ...opts
    });
    if (!resp.ok) {
      let errMsg = `HTTP ${resp.status}`;
      try { const j = await resp.json(); errMsg = j.error || j.message || errMsg; } catch {}
      throw new Error(errMsg);
    }
    return resp.json();
  }

  // ---- Tabs ----
  document.querySelectorAll("#navTabs .tab").forEach(btn => {
    btn.addEventListener("click", () => switchTab(btn.dataset.tab));
  });

  function switchTab(tab) {
    currentTab = tab;
    document.querySelectorAll("#navTabs .tab").forEach(b => b.classList.toggle("active", b.dataset.tab === tab));
    document.querySelectorAll(".tab-panel").forEach(p => p.classList.toggle("active", p.id === `tab-${tab}`));
    if (tab === "scanner") loadSignals();
    if (tab === "trades") loadTrades();
    if (tab === "eod") loadEod();
    if (tab === "reports") loadReports();
    if (tab === "backtest") loadBacktestHistory();
    if (tab === "lab") loadNotes();
    if (tab === "swing") loadSwingSignals();
    if (tab === "settings") loadSettings();
  }

  // ---- Status & Header ----
  async function loadStatus() {
    try {
      const s = await api("/api/status");
      const mb = $("marketBadge");
      mb.textContent = s.marketStatusText;
      mb.className = `pill ${s.isMarketOpen ? "pill-live" : "pill-closed"}`;

      $("niftyBadge").textContent = s.niftyPrice > 0
        ? `NIFTY 50: ${s.niftyPrice.toLocaleString("en-IN")} (${s.niftyChangePct >= 0 ? "+" : ""}${s.niftyChangePct}%)`
        : `NIFTY 50: ${s.marketRegime}`;
      $("providerBadge").textContent = `Feed: ${s.activeProvider} • ${s.universeMode}`;
      $("statusSub").textContent = s.isScanning
        ? `${s.currentTimeIst} • Scanning ${s.scanProgressDone}/${s.scanProgressTotal} (${s.universeMode})…`
        : `${s.currentTimeIst} • ${s.lastMessage || s.providerHealth || "Ready"}`;

      $("kpiTodayNet").textContent = inr(s.todayNetPnl);
      $("kpiTodayNet").className = `kpi-value ${pnlClass(s.todayNetPnl)}`;
      $("kpiTodayFees").textContent = `Gross ${inr(s.todayGrossPnl)} | Fees ${inr(s.todayFees)}`;
      $("kpiSignals").textContent = s.todaySignals;
      $("kpiLastScan").textContent = s.lastScanTimeIst ? `Last scan: ${s.lastScanTimeIst}` : "No scan yet";
      $("kpiPositions").textContent = `${s.todayOpenTrades} Open / ${s.todayPendingTrades} Pending`;
      $("kpiRegime").textContent = `Regime: ${s.marketRegime}`;
      $("activeTradeBadge").textContent = s.todayOpenTrades + s.todayPendingTrades;
    } catch (e) {
      $("statusSub").textContent = `Status error: ${e.message}`;
    }
  }

  // ---- Settings ----
  async function loadSettings() {
    const data = await api("/api/settings");
    currentSettings = data.settings;
    $("dbPathLabel").textContent = `SQLite DB: ${data.dbPath}`;
    $("quickCapital").value = currentSettings.totalCapital;
    $("kpiCapital").textContent = inr0(currentSettings.totalCapital);
    const lev = Number(currentSettings.intradayLeverage || 1);
    $("kpiRiskSub").textContent = `${currentSettings.riskPerTradePct}% risk/trade • Max ${currentSettings.maxAllocationPct}% • ${lev === 1 ? "1× Cash" : lev + "× MIS"}`;

    $("setCapital").value = currentSettings.totalCapital;
    $("setRiskPct").value = currentSettings.riskPerTradePct;
    $("setMaxAlloc").value = currentSettings.maxAllocationPct;
    $("setMaxPos").value = currentSettings.maxOpenPositionsPerStrategy;
    $("setLeverage").value = String(lev);
    $("setOrbMin").value = currentSettings.orbMinutes;
    $("setMinRvol").value = currentSettings.minRvol;
    $("setMinOrbPct").value = currentSettings.minOrbRangePct;
    $("setMaxOrbPct").value = currentSettings.maxOrbRangePct;
    $("setEntryCutoff").value = currentSettings.entryCutoffTime;
    $("setSquareOff").value = currentSettings.squareOffTime;
    $("setScanInterval").value = currentSettings.scanIntervalSeconds;
    $("setMonitorInterval").value = currentSettings.monitorIntervalSeconds;
    $("setSlippage").value = currentSettings.slippagePct;
    $("setUniverse").value = currentSettings.universeMode;
    $("setProvider").value = currentSettings.dataProvider;
    $("setNseMcpUrl").value = currentSettings.nseLiveMcpUrl;
    $("setBhavcopyUrl").value = currentSettings.nseBhavcopyMcpUrl;
    $("setKiteKey").value = currentSettings.kiteApiKey || "";
    $("setKiteToken").value = currentSettings.kiteAccessToken || "";
    $("setAllowLong").checked = currentSettings.allowLong;
    $("setAllowShort").checked = currentSettings.allowShort;
    $("setIncludeCharges").checked = currentSettings.includeCharges;
    $("setAutoEngine").checked = currentSettings.autoEngineEnabled;

    const act = new Set(currentSettings.activeStrategies || []);
    document.querySelectorAll(".strat-chk").forEach(chk => chk.checked = act.has(chk.value));
  }

  $("btnQuickCapital").addEventListener("click", async () => {
    try {
      if (!currentSettings) await loadSettings();
      const val = Number($("quickCapital").value);
      if (!val || val < 1000) return toast("Capital must be at least ₹1,000", true);
      currentSettings.totalCapital = val;
      await api("/api/settings", { method: "PUT", body: JSON.stringify(currentSettings) });
      await loadSettings();
      toast(`Capital updated to ${inr0(val)}! Applies to all new scans & replays.`);
    } catch (e) { toast(e.message, true); }
  });

  $("settingsForm").addEventListener("submit", async (e) => {
    e.preventDefault();
    try {
      const strategies = [...document.querySelectorAll(".strat-chk:checked")].map(c => c.value);
      const payload = {
        totalCapital: Number($("setCapital").value),
        riskPerTradePct: Number($("setRiskPct").value),
        maxAllocationPct: Number($("setMaxAlloc").value),
        intradayLeverage: Number($("setLeverage").value || 1),
        maxOpenPositionsPerStrategy: Number($("setMaxPos").value),
        orbMinutes: Number($("setOrbMin").value),
        minRvol: Number($("setMinRvol").value),
        minOrbRangePct: Number($("setMinOrbPct").value),
        maxOrbRangePct: Number($("setMaxOrbPct").value),
        entryCutoffTime: $("setEntryCutoff").value.trim(),
        squareOffTime: $("setSquareOff").value.trim(),
        scanIntervalSeconds: Number($("setScanInterval").value),
        monitorIntervalSeconds: Number($("setMonitorInterval").value),
        slippagePct: Number($("setSlippage").value),
        universeMode: $("setUniverse").value,
        dataProvider: $("setProvider").value,
        nseLiveMcpUrl: $("setNseMcpUrl").value.trim(),
        nseBhavcopyMcpUrl: $("setBhavcopyUrl").value.trim(),
        kiteApiKey: $("setKiteKey").value.trim(),
        kiteAccessToken: $("setKiteToken").value.trim(),
        allowLong: $("setAllowLong").checked,
        allowShort: $("setAllowShort").checked,
        includeCharges: $("setIncludeCharges").checked,
        autoEngineEnabled: $("setAutoEngine").checked,
        activeStrategies: strategies
      };
      await api("/api/settings", { method: "PUT", body: JSON.stringify(payload) });
      await loadSettings();
      toast("Settings saved to SQLite!");
    } catch (err) { toast(err.message, true); }
  });

  // ---- Scanner ----
  async function loadSignals() {
    const strat = $("signalStrategyFilter").value;
    const data = await api(`/api/signals?strategy=${encodeURIComponent(strat)}&swingOnly=false`);
    const body = $("signalsTableBody");
    const runs = data.recentRuns || [];
    $("signalMeta").textContent = runs.length ? `Last run: ${runs[0].runTimeIst} | ${runs[0].symbolsScanned} scanned | ${runs[0].dataSource} (${runs[0].mode})` : "No scans yet";

    if (!data.signals.length) {
      body.innerHTML = `<tr><td colspan="15" class="empty">No signals yet. Click <b>Scan Live Market</b> or <b>Replay Latest Session (Test)</b>.</td></tr>`;
      return;
    }

    const newsBadge = (s) => {
      const r = (s.newsRisk || "").toUpperCase();
      if (!r || r === "UNKNOWN") return `<span class="muted">—</span>`;
      const cls = r === "RED_FLAG" ? "neg" : r === "WATCH" ? "warn" : "pos";
      const label = r === "RED_FLAG" ? "⚠ RED" : r === "WATCH" ? "● WATCH" : "✓ CLEAR";
      const title = esc(s.newsSummary || "");
      return s.newsUrl
        ? `<a href="${esc(s.newsUrl)}" target="_blank" rel="noopener" class="${cls}" style="font-weight:700;text-decoration:none" title="${title}">${label}</a>`
        : `<span class="${cls}" style="font-weight:700" title="${title}">${label}</span>`;
    };

    body.innerHTML = data.signals.map(s => `
      <tr>
        <td><b>${esc(shortStrat(s.strategy))}</b></td>
        <td><b>${esc(s.symbol)}</b></td>
        <td><span class="chip ${s.direction === "LONG" ? "chip-long" : "chip-short"}">${esc(s.direction)}</span></td>
        <td><b>${Number(s.score).toFixed(1)}</b></td>
        <td>${esc(s.entryQuality)}</td>
        <td>${inr(s.currentPrice)}</td>
        <td><b>${inr(s.triggerPrice)}</b></td>
        <td class="neg">${inr(s.stopLoss)}</td>
        <td class="pos">${inr(s.target1)} / ${inr(s.target2)}</td>
        <td>${Number(s.rvol).toFixed(2)}x</td>
        <td>${Number(s.vwapDistPct).toFixed(2)}%</td>
        <td>${s.suggestedQty} <span class="muted">(${inr0(s.allocation)})</span></td>
        <td>${newsBadge(s)}</td>
        <td class="wrap">${esc(s.reasons)}</td>
        <td><button class="btn btn-sm btn-ghost" onclick="window.__queueSignal(${s.id})">Queue</button></td>
      </tr>
    `).join("");
  }

  window.__queueSignal = async (id) => {
    try {
      const r = await api(`/api/signals/${id}/queue`, { method: "POST" });
      toast(`Queued ${r.symbol} (${shortStrat(r.strategy)}) for auto paper-trade.`);
      loadStatus();
    } catch (e) { toast(e.message, true); }
  };

  $("signalStrategyFilter").addEventListener("change", loadSignals);

  $("btnScanNow").addEventListener("click", async () => {
    const btn = $("btnScanNow");
    btn.disabled = true; btn.textContent = "Scanning…";
    try {
      const run = await api("/api/scan", { method: "POST" });
      toast(`Scanned ${run.symbolsScanned} stocks → ${run.signalsGenerated} signals (${run.durationMs} ms)`);
      await Promise.all([loadSignals(), loadStatus(), loadTrades()]);
    } catch (e) { toast(e.message, true); }
    finally { btn.disabled = false; btn.textContent = "Scan Live Market"; }
  });

  $("btnReplayDay").addEventListener("click", async () => {
    const btn = $("btnReplayDay");
    btn.disabled = true; btn.textContent = "Replaying 5m Candles…";
    try {
      const res = await api("/api/replay/latest-day", { method: "POST" });
      toast(res.message || "Replay completed!");
      if (res.replayDate) $("eodDatePicker").value = res.replayDate;
      await Promise.all([loadSignals(), loadTrades(), loadStatus()]);
    } catch (e) { toast(e.message, true); }
    finally { btn.disabled = false; btn.textContent = "Replay Latest Session (Test)"; }
  });

  $("btnCheckProvider").addEventListener("click", async () => {
    const btn = $("btnCheckProvider");
    btn.disabled = true;
    try {
      const h = await api("/api/provider/check", { method: "POST" });
      toast(`${h.provider}: ${h.message}`, !h.healthy);
      loadStatus();
    } catch (e) { toast(e.message, true); }
    finally { btn.disabled = false; }
  });

  // ---- Trades ----
  async function loadTrades() {
    const strat = $("tradeStrategyFilter").value;
    const status = $("tradeStatusFilter").value;
    const data = await api(`/api/trades?strategy=${encodeURIComponent(strat)}&status=${encodeURIComponent(status)}`);

    $("arenaCards").innerHTML = (data.strategySummaries || []).map(st => `
      <div class="arena-card">
        <h4>${esc(st.displayName)}</h4>
        <div class="arena-pnl ${pnlClass(st.netPnl)}">${inr(st.netPnl)}</div>
        <div class="arena-meta">
          Win Rate: <b>${st.winRatePct}%</b> (${st.wins}W / ${st.losses}L) • PF: <b>${st.profitFactor}</b><br/>
          Trades: ${st.closedTrades} closed, ${st.openTrades} open, ${st.pendingTrades} pending<br/>
          Long/Short: ${st.longTrades} / ${st.shortTrades} • Fees: ${inr(st.totalFees)}<br/>
          Capital Avail: <b>${inr0(st.availableCapital)}</b> / ${inr0(data.capital)}
        </div>
      </div>
    `).join("");

    const body = $("tradesTableBody");
    if (!data.trades.length) {
      body.innerHTML = `<tr><td colspan="16" class="empty">No paper trades yet. Run a live scan during NSE hours or click <b>Replay Latest Session (Test)</b> on the Live Scanner tab.</td></tr>`;
      return;
    }
    body.innerHTML = data.trades.map(t => `
      <tr>
        <td>${esc(t.tradeDate)}${t.isDemo ? ' <span class="warn" title="Replay simulation">*</span>' : ''}</td>
        <td>${esc(shortStrat(t.strategy))}</td>
        <td><b>${esc(t.symbol)}</b></td>
        <td><span class="chip ${t.direction === "LONG" ? "chip-long" : "chip-short"}">${esc(t.direction)}</span></td>
        <td><span class="chip ${statusChip(t.status)}">${esc(t.status)}</span></td>
        <td>${inr(t.triggerPrice)}</td>
        <td>${t.entryPrice ? `${inr(t.entryPrice)} <span class="muted">${(t.entryTimeIst || "").slice(11,16)}</span>` : "—"}</td>
        <td class="neg">${inr(t.currentStopLoss)}</td>
        <td class="pos">${inr(t.target1)}</td>
        <td>${t.initialQty} <span class="muted">(${t.remainingQty})</span></td>
        <td>${t.exitPrice ? `${inr(t.exitPrice)} <span class="muted">${(t.exitTimeIst || "").slice(11,16)}</span>` : "—"}</td>
        <td class="${pnlClass(t.grossPnl)}">${inr(t.grossPnl)}</td>
        <td class="muted">${inr(t.fees)}</td>
        <td class="${pnlClass(t.netPnl)}">${inr(t.netPnl)}</td>
        <td class="${pnlClass(t.rMultiple)}">${t.rMultiple}R</td>
        <td class="wrap">${esc(t.exitReason)}</td>
      </tr>
    `).join("");
  }

  function statusChip(st) {
    if (st === "PENDING_TRIGGER") return "chip-pending";
    if (st === "OPEN" || st === "PARTIAL_OPEN") return "chip-open";
    return "chip-closed";
  }

  $("tradeStrategyFilter").addEventListener("change", loadTrades);
  $("tradeStatusFilter").addEventListener("change", loadTrades);

  $("btnMonitorNow").addEventListener("click", async () => {
    try {
      const r = await api("/api/trades/monitor", { method: "POST" });
      toast(`Checked active positions (${r.updated} updated).`);
      await Promise.all([loadTrades(), loadStatus()]);
    } catch (e) { toast(e.message, true); }
  });

  $("btnSquareOff").addEventListener("click", async () => {
    if (!confirm("Square off / cancel all active paper-trade positions?")) return;
    try {
      const r = await api("/api/trades/square-off", { method: "POST" });
      toast(`Squared off / cancelled ${r.squaredOff} position(s).`);
      await Promise.all([loadTrades(), loadStatus()]);
    } catch (e) { toast(e.message, true); }
  });

  // ---- EOD Summary ----
  async function loadEod() {
    let dt = $("eodDatePicker").value;
    if (!dt) {
      const rep = await api("/api/reports?period=ALL");
      dt = rep.latestAvailableDate || new Date().toISOString().slice(0, 10);
      $("eodDatePicker").value = dt;
    }
    const data = await api(`/api/trades?from=${encodeURIComponent(dt)}&to=${encodeURIComponent(dt)}`);
    const closed = data.trades.filter(t => t.status.startsWith("CLOSED_"));
    const wins = closed.filter(t => t.netPnl > 0).length;
    const gross = closed.reduce((a, b) => a + Number(b.grossPnl), 0);
    const fees = closed.reduce((a, b) => a + Number(b.fees), 0);
    const slip = closed.reduce((a, b) => a + Number(b.slippageCost), 0);
    const net = closed.reduce((a, b) => a + Number(b.netPnl), 0);
    const wr = closed.length ? (wins * 100 / closed.length).toFixed(1) : "0.0";

    $("eodKpis").innerHTML = `
      <div class="kpi-card"><div class="kpi-label">Net P&amp;L (${esc(dt)})</div><div class="kpi-value ${pnlClass(net)}">${inr(net)}</div><div class="kpi-sub">ROI: ${((net / data.capital) * 100).toFixed(2)}%</div></div>
      <div class="kpi-card"><div class="kpi-label">Gross P&amp;L</div><div class="kpi-value ${pnlClass(gross)}">${inr(gross)}</div><div class="kpi-sub">${closed.length} closed trades</div></div>
      <div class="kpi-card"><div class="kpi-label">Charges &amp; Slippage</div><div class="kpi-value warn">${inr(fees)}</div><div class="kpi-sub">Est. slippage: ${inr(slip)}</div></div>
      <div class="kpi-card"><div class="kpi-label">Win Rate</div><div class="kpi-value">${wr}%</div><div class="kpi-sub">${wins} wins / ${closed.length - wins} losses</div></div>
    `;

    $("eodStrategyBody").innerHTML = data.strategySummaries.map(s => `
      <tr>
        <td><b>${esc(s.displayName)}</b></td>
        <td>${s.closedTrades} / ${s.openTrades} / ${s.pendingTrades}</td>
        <td>${s.longTrades}L / ${s.shortTrades}S</td>
        <td>${s.wins} / ${s.losses}</td>
        <td>${s.winRatePct}%</td>
        <td class="${pnlClass(s.grossPnl)}">${inr(s.grossPnl)}</td>
        <td>${inr(s.totalFees)}</td>
        <td>${inr(s.totalSlippage)}</td>
        <td class="${pnlClass(s.netPnl)}">${inr(s.netPnl)}</td>
        <td>${s.profitFactor}</td>
        <td class="${pnlClass(s.avgR)}">${s.avgR}R</td>
      </tr>
    `).join("");

    $("eodTradesBody").innerHTML = data.trades.length ? data.trades.map(t => `
      <tr>
        <td>${esc(shortStrat(t.strategy))}</td>
        <td><b>${esc(t.symbol)}</b></td>
        <td><span class="chip ${t.direction === "LONG" ? "chip-long" : "chip-short"}">${esc(t.direction)}</span></td>
        <td>${esc(t.status)}</td>
        <td>${t.entryPrice ? inr(t.entryPrice) : "—"} → ${t.exitPrice ? inr(t.exitPrice) : "—"}</td>
        <td>${t.initialQty}</td>
        <td class="${pnlClass(t.grossPnl)}">${inr(t.grossPnl)}</td>
        <td>${inr(t.fees)}</td>
        <td class="${pnlClass(t.netPnl)}">${inr(t.netPnl)}</td>
        <td class="${pnlClass(t.rMultiple)}">${t.rMultiple}R</td>
        <td class="wrap">${esc(t.exitReason)}</td>
      </tr>
    `).join("") : `<tr><td colspan="11" class="empty">No trades on ${esc(dt)}.</td></tr>`;
  }

  $("btnLoadEod").addEventListener("click", loadEod);
  $("btnEodLatest").addEventListener("click", () => { $("eodDatePicker").value = ""; loadEod(); });

  // ---- Reports (Weekly / Monthly) ----
  document.querySelectorAll(".btn-period").forEach(btn => {
    btn.addEventListener("click", () => {
      document.querySelectorAll(".btn-period").forEach(b => b.classList.remove("btn-primary"));
      btn.classList.add("btn-primary");
      currentPeriod = btn.dataset.period;
      loadReports();
    });
  });
  $("reportStrategyFilter").addEventListener("change", loadReports);

  async function loadReports() {
    const strat = $("reportStrategyFilter").value;
    const data = await api(`/api/reports?period=${currentPeriod}&strategy=${encodeURIComponent(strat)}`);
    const t = data.totals;

    $("reportKpis").innerHTML = `
      <div class="kpi-card"><div class="kpi-label">Net P&amp;L (${data.period})</div><div class="kpi-value ${pnlClass(t.netPnl)}">${inr(t.netPnl)}</div><div class="kpi-sub">ROI: ${t.roiPct}% on ${inr0(data.capital)}</div></div>
      <div class="kpi-card"><div class="kpi-label">Win Rate</div><div class="kpi-value">${t.winRatePct}%</div><div class="kpi-sub">${t.wins}W / ${t.losses}L (${t.closedTrades} closed)</div></div>
      <div class="kpi-card"><div class="kpi-label">Avg R / Fees</div><div class="kpi-value ${pnlClass(t.avgR)}">${t.avgR}R</div><div class="kpi-sub">Fees: ${inr(t.fees)} | Slip: ${inr(t.slippage)}</div></div>
      <div class="kpi-card"><div class="kpi-label">Long vs Short</div><div class="kpi-value" style="font-size:18px;"><span class="${pnlClass(t.longNetPnl)}">${inr0(t.longNetPnl)}</span> / <span class="${pnlClass(t.shortNetPnl)}">${inr0(t.shortNetPnl)}</span></div><div class="kpi-sub">${t.longCount} Longs / ${t.shortCount} Shorts</div></div>
    `;

    renderMiniTrades("bestTradesBody", data.bestTrades);
    renderMiniTrades("worstTradesBody", data.worstTrades);

    if (typeof Chart === "undefined") return;

    const eq = data.equityCurve || [];
    drawChart("equityChart", "line", eq.map(p => p.tradeDate), [{
      label: "Cumulative Net P&L (₹)",
      data: eq.map(p => p.cumulativeNetPnl),
      borderColor: "#38bdf8",
      backgroundColor: "rgba(56,189,248,0.16)",
      fill: true, tension: 0.25
    }]);

    drawChart("dailyPnlChart", "bar", eq.map(p => p.tradeDate), [{
      label: "Daily Net P&L (₹)",
      data: eq.map(p => p.netPnl),
      backgroundColor: eq.map(p => p.netPnl >= 0 ? "rgba(34,197,94,0.75)" : "rgba(244,63,94,0.75)")
    }]);

    const ss = data.strategySummaries || [];
    drawChart("strategyChart", "bar", ss.map(s => shortStrat(s.strategy)), [{
      label: "Strategy Net P&L (₹)",
      data: ss.map(s => s.netPnl),
      backgroundColor: ss.map(s => s.netPnl >= 0 ? "rgba(167,139,250,0.8)" : "rgba(244,63,94,0.75)")
    }]);

    drawChart("directionChart", "bar", ["LONG", "SHORT"], [{
      label: "Net P&L (₹)",
      data: [t.longNetPnl, t.shortNetPnl],
      backgroundColor: ["rgba(34,197,94,0.8)", "rgba(244,63,94,0.8)"]
    }]);
  }

  function renderMiniTrades(id, rows) {
    $(id).innerHTML = rows.length ? rows.map(t => `
      <tr>
        <td>${esc(t.tradeDate)}</td>
        <td>${esc(shortStrat(t.strategy))}</td>
        <td><b>${esc(t.symbol)}</b></td>
        <td><span class="chip ${t.direction === "LONG" ? "chip-long" : "chip-short"}">${esc(t.direction)}</span></td>
        <td class="${pnlClass(t.netPnl)}">${inr(t.netPnl)}</td>
        <td class="${pnlClass(t.rMultiple)}">${t.rMultiple}R</td>
      </tr>
    `).join("") : `<tr><td colspan="6" class="empty">No closed trades yet.</td></tr>`;
  }

  function drawChart(canvasId, type, labels, datasets) {
    if (charts[canvasId]) charts[canvasId].destroy();
    const ctx = $(canvasId);
    charts[canvasId] = new Chart(ctx, {
      type,
      data: { labels, datasets },
      options: {
        responsive: true, maintainAspectRatio: false,
        plugins: { legend: { labels: { color: "#cbd5e1" } } },
        scales: {
          x: { ticks: { color: "#94a3b8" }, grid: { color: "rgba(37,51,82,0.4)" } },
          y: { ticks: { color: "#94a3b8" }, grid: { color: "rgba(37,51,82,0.4)" } }
        }
      }
    });
  }

  // ---- Backtest (1M / 2M) ----
  let currentBtDetail = null;
  let btPollTimer = null;

  const BT_COLORS = {
    UNIFIED_PRO: "#38bdf8",
    CHATGPT_V2: "#a78bfa",
    CLAUDE_TOP5: "#f59e0b",
    ORB_VWAP_PRO: "#22c55e",
    ORB_SIP_CRABEL: "#06b6d4",
    ADAPTIVE_BRAIN: "#f59e0b"
  };

  async function loadBacktestHistory(selectId = null) {
    try {
      const data = await api("/api/backtest/runs");
      const sel = $("btHistorySelect");
      const runs = data.runs || [];
      sel.innerHTML = `<option value="">Saved Runs (${runs.length})…</option>` +
        runs.map(r => `<option value="${r.id}">#${r.id} • ${r.startDate} → ${r.endDate} (${r.tradingDaysTested}d, ${r.universeMode}, Net ${inr0(r.totalNetPnl)})</option>`).join("");

      const targetId = selectId || (runs.length && !currentBtDetail ? runs[0].id : null);
      if (targetId) {
        sel.value = String(targetId);
        await loadBacktestDetail(targetId);
      }
    } catch (e) { toast(e.message, true); }
  }

  async function loadBacktestDetail(id) {
    if (!id) return;
    const detail = await api(`/api/backtest/runs/${id}`);
    currentBtDetail = detail;
    const r = detail.run;
    $("btRunMeta").textContent = `Run #${r.id}: ${r.startDate} → ${r.endDate} (${r.tradingDaysTested} trading days) • ${r.symbolsScanned} symbols • Signal @ ${r.signalTimeIst} • Capital ${inr0(r.capital)} • ${(r.durationMs / 1000).toFixed(1)}s`;
    const csvBtn = $("btnBtCsv");
    csvBtn.href = `/api/backtest/runs/${r.id}/export.csv`;
    csvBtn.style.display = "inline-flex";

    const sb = detail.strategySummaries || [];
    $("btScoreboardBody").innerHTML = sb.map(s => `
      <tr>
        <td><b>${esc(s.displayName)}</b></td>
        <td>${s.closedTrades} / ${s.expiredTrades}</td>
        <td>${s.longTrades}L / ${s.shortTrades}S</td>
        <td>${s.wins} / ${s.losses}</td>
        <td><b>${s.winRatePct}%</b></td>
        <td class="${pnlClass(s.grossPnl)}">${inr(s.grossPnl)}</td>
        <td class="muted">${inr(s.totalFees)}</td>
        <td class="muted">${inr(s.totalSlippage)}</td>
        <td class="${pnlClass(s.netPnl)}">${inr(s.netPnl)}</td>
        <td class="${pnlClass(s.roiPct)}">${s.roiPct}%</td>
        <td><b>${s.profitFactor}</b></td>
        <td class="${pnlClass(s.avgR)}">${s.avgR}R</td>
        <td class="neg">-${inr(s.maxDrawdownRs)}</td>
      </tr>
    `).join("");

    renderBtTrades();

    if (typeof Chart !== "undefined") {
      const allDates = [...new Set(sb.flatMap(s => (s.equityCurve || []).map(p => p.tradeDate)))].sort();
      const datasets = sb.map(s => {
        const map = new Map((s.equityCurve || []).map(p => [p.tradeDate, p.cumulativeNetPnl]));
        let last = 0;
        const pts = allDates.map(d => {
          if (map.has(d)) last = map.get(d);
          return last;
        });
        return {
          label: shortStrat(s.strategy),
          data: pts,
          borderColor: BT_COLORS[s.strategy] || "#cbd5e1",
          backgroundColor: "transparent",
          borderWidth: 2.5,
          tension: 0.2,
          pointRadius: 2
        };
      });
      drawChart("btEquityChart", "line", allDates, datasets);
    }
  }

  function renderBtTrades() {
    if (!currentBtDetail) return;
    const strat = $("btTradeStratFilter").value;
    const rows = (currentBtDetail.trades || []).filter(t => strat === "ALL" || t.strategy === strat).slice(0, 250);
    $("btTradesBody").innerHTML = rows.length ? rows.map(t => `
      <tr>
        <td>${esc(t.tradeDate)}</td>
        <td>${esc(shortStrat(t.strategy))}</td>
        <td><b>${esc(t.symbol)}</b></td>
        <td><span class="chip ${t.direction === "LONG" ? "chip-long" : "chip-short"}">${esc(t.direction)}</span></td>
        <td>${esc(t.status)}</td>
        <td>${t.entryPrice ? inr(t.entryPrice) : "—"} → ${t.exitPrice ? inr(t.exitPrice) : "—"}</td>
        <td>${t.initialQty}</td>
        <td class="${pnlClass(t.grossPnl)}">${inr(t.grossPnl)}</td>
        <td class="muted">${inr(t.fees)}</td>
        <td class="${pnlClass(t.netPnl)}">${inr(t.netPnl)}</td>
        <td class="${pnlClass(t.rMultiple)}">${t.rMultiple}R</td>
        <td class="wrap">${esc(t.exitReason)}</td>
      </tr>
    `).join("") : `<tr><td colspan="12" class="empty">No trades match this filter.</td></tr>`;
  }

  $("btHistorySelect").addEventListener("change", (e) => {
    if (e.target.value) loadBacktestDetail(Number(e.target.value));
  });
  $("btTradeStratFilter").addEventListener("change", renderBtTrades);

  $("btnRunBacktest").addEventListener("click", async () => {
    const btn = $("btnRunBacktest");
    const days = $("btDays").value;
    const universe = $("btUniverse").value;
    const sigTime = $("btSignalTime").value;
    btn.disabled = true; btn.textContent = "Running…";

    btPollTimer = setInterval(async () => {
      try {
        const p = await api("/api/backtest/progress");
        if (p.message) $("btStatusText").innerHTML = `<b>⏳ ${esc(p.message)}</b>`;
      } catch {}
    }, 1500);

    try {
      const isMulti = sigTime === "MULTI";
      const qs = isMulti
        ? `days=${days}&universe=${universe}&signalTime=10:15&multiScan=true`
        : `days=${days}&universe=${universe}&signalTime=${encodeURIComponent(sigTime)}&multiScan=false`;
      const res = await api(`/api/backtest/run?${qs}`, { method: "POST" });
      if (!res.ok) throw new Error(res.message || "Backtest failed");
      $("btStatusText").innerHTML = `<b>✅ ${esc(res.message)}</b>`;
      toast(res.message);
      await loadBacktestHistory(res.runId);
    } catch (e) {
      $("btStatusText").innerHTML = `<span class="neg">Backtest error: ${esc(e.message)}</span>`;
      toast(e.message, true);
    } finally {
      clearInterval(btPollTimer);
      btn.disabled = false; btn.textContent = "Run Backtest";
    }
  });

  $("btnBtToLab").addEventListener("click", () => {
    if (!currentBtDetail) return toast("Run or select a backtest first.", true);
    const r = currentBtDetail.run;
    const top = currentBtDetail.strategySummaries[0];
    const summary = currentBtDetail.strategySummaries.map(s => `${shortStrat(s.strategy)}: ${inr(s.netPnl)} (${s.winRatePct}% WR, PF ${s.profitFactor}, DD -${inr0(s.maxDrawdownRs)})`).join(" | ");
    switchTab("lab");
    $("btnNewNote").click();
    $("noteTitle").value = `Backtest Review (${r.startDate} → ${r.endDate}, ${r.tradingDaysTested}d, ${r.universeMode})`;
    $("noteMetrics").value = summary;
    $("noteObservation").value = top ? `Leader: ${top.displayName} with ${inr(top.netPnl)} Net P&L (${top.winRatePct}% WR, ${top.closedTrades} trades).` : "";
    toast("Pre-filled Improvement Lab note with backtest results!");
  });

  // ---- Improvement Lab ----
  async function loadNotes() {
    const status = $("labStatusFilter").value;
    const data = await api(`/api/notes?status=${encodeURIComponent(status)}`);
    currentWeekLabel = data.currentWeek || "";
    const container = $("labNotesList");
    if (!data.notes.length) {
      container.innerHTML = `<div class="card" style="padding:24px;text-align:center;color:var(--muted);">No improvement notes yet. Click <b>+ Log Weekly Improvement</b>.</div>`;
      return;
    }

    container.innerHTML = data.notes.map(n => `
      <div class="note-card">
        <div class="note-top">
          <div>
            <span class="chip chip-open">${esc(n.weekLabel)}</span>
            <span class="chip ${n.priority === "HIGH" ? "chip-high" : n.priority === "LOW" ? "chip-low" : "chip-med"}">${esc(n.priority)}</span>
            <span class="chip chip-closed">${esc(n.status)}</span>
            <span class="chip chip-closed">${esc(n.strategy)}</span>
            <h4 class="note-title" style="margin-top:6px;">${esc(n.title)}</h4>
          </div>
          <div style="display:flex;gap:6px;">
            <button class="btn btn-sm btn-ghost" onclick='window.__editNote(${JSON.stringify(n).replace(/'/g, "&#39;")})'>Edit</button>
            <button class="btn btn-sm btn-danger" onclick="window.__deleteNote(${n.id})">Del</button>
          </div>
        </div>
        ${n.metricsSnapshot ? `<div class="note-metrics">${esc(n.metricsSnapshot)}</div>` : ""}
        ${n.observation ? `<div class="note-body"><b>Observation:</b> ${esc(n.observation)}</div>` : ""}
        ${n.hypothesis ? `<div class="note-body"><b>Hypothesis:</b> ${esc(n.hypothesis)}</div>` : ""}
        ${n.actionItem ? `<div class="note-body"><b>Action:</b> ${esc(n.actionItem)}</div>` : ""}
        ${n.reviewOutcome ? `<div class="note-body"><b>Outcome:</b> ${esc(n.reviewOutcome)}</div>` : ""}
        <div class="muted" style="font-size:11px;">Updated ${esc(n.updatedAtIst)}</div>
      </div>
    `).join("");
  }

  $("labStatusFilter").addEventListener("change", loadNotes);
  $("btnNewNote").addEventListener("click", () => {
    $("noteForm").reset();
    $("noteId").value = "";
    $("noteWeek").value = currentWeekLabel;
    $("noteEditorTitle").textContent = "Log Weekly Improvement Idea";
    $("noteEditorCard").style.display = "block";
  });
  $("btnCancelNote").addEventListener("click", () => $("noteEditorCard").style.display = "none");

  $("btnAttachMetrics").addEventListener("click", async () => {
    try {
      const r = await api("/api/reports?period=WEEK");
      const t = r.totals;
      const snap = `Week Net: ${inr(t.netPnl)} (${t.roiPct}%) | WinRate: ${t.winRatePct}% (${t.wins}W/${t.losses}L) | AvgR: ${t.avgR}R | Fees: ${inr(t.fees)} | Long: ${inr0(t.longNetPnl)} / Short: ${inr0(t.shortNetPnl)}`;
      $("noteEditorCard").style.display = "block";
      if (!$("noteWeek").value) $("noteWeek").value = currentWeekLabel;
      $("noteMetrics").value = snap;
      toast("Attached current week metrics snapshot!");
    } catch (e) { toast(e.message, true); }
  });

  window.__editNote = (n) => {
    $("noteId").value = n.id;
    $("noteWeek").value = n.weekLabel;
    $("noteStrategy").value = n.strategy;
    $("noteCategory").value = n.category;
    $("notePriority").value = n.priority;
    $("noteStatus").value = n.status;
    $("noteTitle").value = n.title;
    $("noteObservation").value = n.observation;
    $("noteHypothesis").value = n.hypothesis;
    $("noteAction").value = n.actionItem;
    $("noteMetrics").value = n.metricsSnapshot;
    $("noteOutcome").value = n.reviewOutcome;
    $("noteEditorTitle").textContent = `Edit Improvement #${n.id}`;
    $("noteEditorCard").style.display = "block";
  };

  window.__deleteNote = async (id) => {
    if (!confirm("Delete this Improvement Lab note?")) return;
    await api(`/api/notes/${id}`, { method: "DELETE" });
    toast("Note deleted.");
    loadNotes();
  };

  $("noteForm").addEventListener("submit", async (e) => {
    e.preventDefault();
    const id = $("noteId").value;
    const payload = {
      weekLabel: $("noteWeek").value.trim(),
      strategy: $("noteStrategy").value,
      category: $("noteCategory").value,
      priority: $("notePriority").value,
      status: $("noteStatus").value,
      title: $("noteTitle").value.trim(),
      observation: $("noteObservation").value.trim(),
      hypothesis: $("noteHypothesis").value.trim(),
      actionItem: $("noteAction").value.trim(),
      metricsSnapshot: $("noteMetrics").value.trim(),
      reviewOutcome: $("noteOutcome").value.trim()
    };
    try {
      if (id) await api(`/api/notes/${id}`, { method: "PUT", body: JSON.stringify(payload) });
      else await api("/api/notes", { method: "POST", body: JSON.stringify(payload) });
      $("noteEditorCard").style.display = "none";
      toast("Improvement Lab entry saved!");
      loadNotes();
    } catch (err) { toast(err.message, true); }
  });

  // ---- Swing ----
  async function loadSwingSignals() {
    const data = await api("/api/signals?swingOnly=true");
    const body = $("swingTableBody");
    if (!data.signals.length) {
      body.innerHTML = `<tr><td colspan="11" class="empty">Click <b>Run Long-Term / Swing Scan</b> to fetch 1-year daily charts.</td></tr>`;
      return;
    }
    body.innerHTML = data.signals.map(s => `
      <tr>
        <td><b>${esc(s.symbol)}</b></td>
        <td><b>${s.score}/100</b></td>
        <td><span class="chip ${s.score >= 75 ? "chip-long" : "chip-pending"}">${esc(s.entryQuality)}</span></td>
        <td>${inr(s.currentPrice)}</td>
        <td class="neg">${inr(s.stopLoss)}</td>
        <td class="pos">${inr(s.target1)}</td>
        <td>${s.rsi}</td>
        <td>${s.rvol}x</td>
        <td class="${pnlClass(s.pct1M)}">${s.pct1M ?? "—"}%</td>
        <td class="${pnlClass(s.pct3M)}">${s.pct3M ?? "—"}%</td>
        <td class="wrap">${esc(s.reasons)}</td>
      </tr>
    `).join("");
  }

  $("btnScanSwing").addEventListener("click", async () => {
    const btn = $("btnScanSwing");
    btn.disabled = true; btn.textContent = "Scanning 1Y Daily…";
    try {
      await api("/api/scan/swing", { method: "POST" });
      toast("Long-Term / Swing scan complete!");
      loadSwingSignals();
    } catch (e) { toast(e.message, true); }
    finally { btn.disabled = false; btn.textContent = "Run Long-Term / Swing Scan (Daily 1Y)"; }
  });

  // ---- Boot & Polling ----
  (async function init() {
    await Promise.all([loadSettings(), loadStatus(), loadSignals(), loadTrades()]);
    setInterval(() => {
      loadStatus();
      if (currentTab === "trades") loadTrades();
    }, 5000);
  })();
})();
