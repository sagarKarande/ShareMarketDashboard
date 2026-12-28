(() => {
  const $ = (id) => document.getElementById(id);
  const LABELS = {
    ORB_VWAP_PRO: "ORB + VWAP Pro",
    ORB_SIP_CRABEL: "Stocks-in-Play + NR7",
    UNIFIED_PRO: "Unified Pro",
    CHATGPT_V2: "ChatGPT V2",
    CLAUDE_TOP5: "Claude Top-5",
    ADAPTIVE_BRAIN: "Adaptive Brain"
  };
  const COLORS = {
    ORB_VWAP_PRO: "#22c55e",
    ORB_SIP_CRABEL: "#06b6d4",
    CLAUDE_TOP5: "#38bdf8",
    UNIFIED_PRO: "#a78bfa",
    CHATGPT_V2: "#f43f5e",
    ADAPTIVE_BRAIN: "#f59e0b"
  };

  let data = null;
  const charts = {};

  const inr = (v) => "₹" + Number(v || 0).toLocaleString("en-IN", { minimumFractionDigits: 2, maximumFractionDigits: 2 });
  const inr0 = (v) => "₹" + Number(v || 0).toLocaleString("en-IN", { maximumFractionDigits: 0 });
  const cls = (v) => Number(v) > 0 ? "pos" : Number(v) < 0 ? "neg" : "muted";
  const esc = (s) => String(s ?? "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
  const sName = (c) => LABELS[c] || c;

  function newsBadge(s) {
    const r = (s.newsRisk || "").toUpperCase();
    if (!r || r === "UNKNOWN") return `<span class="muted">—</span>`;
    const c = r === "RED_FLAG" ? "chip-red" : r === "WATCH" ? "chip-watch" : "chip-clear";
    const t = r === "RED_FLAG" ? "⚠ RED" : r === "WATCH" ? "WATCH" : "CLEAR";
    const title = esc(s.newsSummary || "");
    return s.newsUrl
      ? `<a href="${esc(s.newsUrl)}" target="_blank" rel="noopener" class="chip ${c}" style="text-decoration:none" title="${title}">${t}</a>`
      : `<span class="chip ${c}" title="${title}">${t}</span>`;
  }

  function switchTab(tab) {
    document.querySelectorAll(".tab-btn, .bnav-btn").forEach((b) => b.classList.toggle("active", b.dataset.tab === tab));
    document.querySelectorAll(".tab-panel").forEach((p) => p.classList.toggle("active", p.id === `tab-${tab}`));
    if (tab === "charts") renderCharts();
    if (tab === "backtest") renderBacktest();
  }

  document.querySelectorAll(".tab-btn, .bnav-btn").forEach((b) => b.addEventListener("click", () => switchTab(b.dataset.tab)));

  async function loadData() {
    $("updatedPill").textContent = "Loading…";
    try {
      const res = await fetch(`./data/dashboard.json?t=${Date.now()}`, { cache: "no-store" });
      if (!res.ok) throw new Error(`HTTP ${res.status}`);
      data = await res.json();
      renderAll();
    } catch (e) {
      $("subHeader").textContent = "Could not load dashboard.json yet — run GitHub Action or export.";
      $("updatedPill").textContent = "Offline";
      $("updatedPill").className = "pill pill-warn";
    }
  }

  function renderAll() {
    if (!data) return;
    const t = data.totals || {};
    const lev = Number(data.intradayLeverage || 1);
    $("subHeader").textContent = `Updated: ${data.generatedAtIst} • Cap ${inr0(data.capital)} • ${lev === 1 ? "1× Cash" : lev + "× MIS"}`;
    $("universePill").textContent = `${data.universeMode} • Top-${data.maxPositions}`;
    $("updatedPill").textContent = "Live Sync";
    $("updatedPill").className = "pill pill-live";

    const notice = $("modeNotice");
    if (data.usingDemoFallback) {
      notice.style.display = "block";
      notice.innerHTML = "ℹ️ Showing latest replay/demo session until the first scheduled <b>10:15 IST</b> GitHub Actions live scan runs.";
    } else {
      notice.style.display = "none";
    }

    $("overviewKpis").innerHTML = `
      <div class="kpi-card"><div class="kpi-label">Net P&amp;L</div><div class="kpi-value ${cls(t.netPnl)}">${inr(t.netPnl)}</div><div class="kpi-sub">ROI ${t.roiPct}% • Gross ${inr0(t.grossPnl)}</div></div>
      <div class="kpi-card"><div class="kpi-label">Win Rate</div><div class="kpi-value">${t.winRatePct}%</div><div class="kpi-sub">${t.wins}W / ${t.losses}L (${t.closedTrades} closed)</div></div>
      <div class="kpi-card"><div class="kpi-label">Open / Pending</div><div class="kpi-value">${t.openTrades} / ${t.pendingTrades}</div><div class="kpi-sub">Total tracked: ${t.totalTrades}</div></div>
      <div class="kpi-card"><div class="kpi-label">Fees + Slippage</div><div class="kpi-value warn">${inr0((t.fees || 0) + (t.slippage || 0))}</div><div class="kpi-sub">Fees ${inr0(t.fees)} • Slip ${inr0(t.slippage)}</div></div>
    `;

    const ss = data.strategySummaries || [];
    $("scoreboardBody").innerHTML = ss.length ? ss.map((s) => `
      <tr>
        <td><b>${esc(sName(s.strategy))}</b></td>
        <td>${s.closedTrades}</td>
        <td>${s.wins}/${s.losses}</td>
        <td>${s.winRatePct}%</td>
        <td class="${cls(s.grossPnl)}">${inr(s.grossPnl)}</td>
        <td class="muted">${inr0(s.totalFees)}</td>
        <td class="muted">${inr0(s.totalSlippage)}</td>
        <td class="${cls(s.netPnl)}">${inr(s.netPnl)}</td>
        <td><b>${s.profitFactor}</b></td>
        <td class="${cls(s.avgR)}">${s.avgR}R</td>
      </tr>
    `).join("") : `<tr><td colspan="10" class="empty">No trades yet.</td></tr>`;

    const topSigs = (data.signals || []).slice(0, 12);
    $("quickSignalsBody").innerHTML = topSigs.length ? topSigs.map((s) => `
      <tr>
        <td><b>${esc(sName(s.strategy))}</b></td>
        <td><b>${esc(s.symbol)}</b></td>
        <td><span class="chip ${s.direction === "LONG" ? "chip-long" : "chip-short"}">${esc(s.direction)}</span></td>
        <td>${inr(s.triggerPrice)}</td>
        <td class="neg">${inr(s.stopLoss)}</td>
        <td class="pos">${inr(s.target1)}</td>
        <td>${s.suggestedQty}</td>
        <td>${newsBadge(s)}</td>
      </tr>
    `).join("") : `<tr><td colspan="8" class="empty">No signals yet.</td></tr>`;

    renderSignals();
    renderTrades();
  }

  function renderSignals() {
    if (!data) return;
    const f = $("sigStratFilter").value;
    const rows = (data.signals || []).filter((s) => f === "ALL" || s.strategy === f);
    const r = data.latestRun;
    $("sigMeta").textContent = r ? `${r.tradeDate} • ${r.symbolsScanned} scanned • Nifty ${r.niftyChangePct > 0 ? "+" : ""}${r.niftyChangePct}% (${r.marketRegime})` : "";
    $("signalsBody").innerHTML = rows.length ? rows.map((s) => `
      <tr>
        <td><b>${esc(sName(s.strategy))}</b></td>
        <td><b>${esc(s.symbol)}</b></td>
        <td><span class="chip ${s.direction === "LONG" ? "chip-long" : "chip-short"}">${esc(s.direction)}</span></td>
        <td><b>${Number(s.score).toFixed(1)}</b></td>
        <td>${inr(s.currentPrice)}</td>
        <td><b>${inr(s.triggerPrice)}</b></td>
        <td class="neg">${inr(s.stopLoss)}</td>
        <td class="pos">${inr(s.target1)}</td>
        <td>${Number(s.rvol).toFixed(2)}x</td>
        <td>${s.suggestedQty}</td>
        <td>${newsBadge(s)}</td>
        <td class="wrap">${esc(s.reasons)}</td>
      </tr>
    `).join("") : `<tr><td colspan="12" class="empty">No signals match filter.</td></tr>`;
  }

  function renderTrades() {
    if (!data) return;
    const sf = $("trStratFilter").value;
    const st = $("trStatusFilter").value;
    const rows = (data.trades || []).filter((t) => (sf === "ALL" || t.strategy === sf) && (st === "ALL" || t.status === st));
    $("tradesBody").innerHTML = rows.length ? rows.map((t) => `
      <tr>
        <td>${esc(t.tradeDate)}</td>
        <td><b>${esc(sName(t.strategy))}</b></td>
        <td><b>${esc(t.symbol)}</b></td>
        <td><span class="chip ${t.direction === "LONG" ? "chip-long" : "chip-short"}">${esc(t.direction)}</span></td>
        <td>${esc(t.status)}</td>
        <td>${t.entryPrice ? inr(t.entryPrice) : "—"} → ${t.exitPrice ? inr(t.exitPrice) : "—"}</td>
        <td>${t.initialQty}</td>
        <td class="${cls(t.grossPnl)}">${inr(t.grossPnl)}</td>
        <td class="muted">${inr0(t.fees)}</td>
        <td class="muted">${inr0(t.slippageCost)}</td>
        <td class="${cls(t.netPnl)}">${inr(t.netPnl)}</td>
        <td class="${cls(t.rMultiple)}">${t.rMultiple}R</td>
        <td class="wrap">${esc(t.exitReason)}</td>
      </tr>
    `).join("") : `<tr><td colspan="13" class="empty">No trades match filter.</td></tr>`;
  }

  function drawChart(id, type, labels, datasets) {
    if (typeof Chart === "undefined") return;
    if (charts[id]) charts[id].destroy();
    const ctx = $(id);
    if (!ctx) return;
    charts[id] = new Chart(ctx, {
      type,
      data: { labels, datasets },
      options: {
        responsive: true, maintainAspectRatio: false,
        plugins: { legend: { labels: { color: "#cbd5e1", font: { size: 11 } } } },
        scales: {
          x: { ticks: { color: "#94a3b8", font: { size: 10 }, maxRotation: 45 }, grid: { color: "rgba(37,51,82,0.4)" } },
          y: { ticks: { color: "#94a3b8", font: { size: 10 } }, grid: { color: "rgba(37,51,82,0.4)" } }
        }
      }
    });
  }

  function renderCharts() {
    if (!data) return;
    const eq = data.equityCurve || [];
    drawChart("equityChart", "line", eq.map((p) => p.tradeDate), [{
      label: "Cumulative Net (₹)", data: eq.map((p) => p.cumulativeNetPnl),
      borderColor: "#22c55e", backgroundColor: "rgba(34,197,94,0.12)", fill: true, tension: 0.25
    }]);
    drawChart("dailyChart", "bar", eq.map((p) => p.tradeDate), [{
      label: "Daily Net (₹)", data: eq.map((p) => p.netPnl),
      backgroundColor: eq.map((p) => p.netPnl >= 0 ? "#22c55e" : "#f43f5e")
    }]);
    const ss = data.strategySummaries || [];
    drawChart("stratChart", "bar", ss.map((s) => sName(s.strategy)), [{
      label: "Net P&L (₹)", data: ss.map((s) => s.netPnl),
      backgroundColor: ss.map((s) => COLORS[s.strategy] || "#38bdf8")
    }]);
  }

  function renderBacktest() {
    if (!data || !data.featuredBacktest) {
      $("btMeta").textContent = "No backtest saved yet";
      $("btBody").innerHTML = `<tr><td colspan="10" class="empty">Run a backtest on your laptop app to populate this view.</td></tr>`;
      return;
    }
    const r = data.featuredBacktest.run;
    const sb = data.featuredBacktest.strategySummaries || [];
    $("btMeta").textContent = `Run #${r.id} • ${r.universeMode} • ${r.startDate} → ${r.endDate} (${r.tradingDaysTested}d, ${r.symbolsScanned} syms)`;
    $("btBody").innerHTML = sb.map((s) => `
      <tr>
        <td><b>${esc(sName(s.strategy))}</b></td>
        <td>${s.closedTrades}</td>
        <td><b>${s.winRatePct}%</b></td>
        <td class="${cls(s.grossPnl)}">${inr(s.grossPnl)}</td>
        <td class="muted">${inr0(s.totalFees)}</td>
        <td class="muted">${inr0(s.totalSlippage)}</td>
        <td class="${cls(s.netPnl)}">${inr(s.netPnl)}</td>
        <td><b>${s.profitFactor}</b></td>
        <td class="${cls(s.avgR)}">${s.avgR}R</td>
        <td class="neg">-${inr0(s.maxDrawdownRs)}</td>
      </tr>
    `).join("");

    const allDates = [...new Set(sb.flatMap((s) => (s.equityCurve || []).map((p) => p.tradeDate)))].sort();
    drawChart("btChart", "line", allDates, sb.map((s) => {
      const m = new Map((s.equityCurve || []).map((p) => [p.tradeDate, p.cumulativeNetPnl]));
      let last = 0;
      return {
        label: sName(s.strategy),
        data: allDates.map((d) => (m.has(d) ? (last = m.get(d)) : last)),
        borderColor: COLORS[s.strategy] || "#cbd5e1",
        backgroundColor: "transparent",
        borderWidth: 2, tension: 0.2, pointRadius: 1.5
      };
    }));
  }

  $("sigStratFilter").addEventListener("change", renderSignals);
  $("trStratFilter").addEventListener("change", renderTrades);
  $("trStatusFilter").addEventListener("change", renderTrades);
  $("btnRefresh").addEventListener("click", loadData);

  if ("serviceWorker" in navigator) navigator.serviceWorker.register("./sw.js").catch(() => {});
  loadData();
})();
