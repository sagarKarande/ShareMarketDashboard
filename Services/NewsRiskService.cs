using System.Collections.Concurrent;
using System.Net;
using System.Xml.Linq;

namespace ShareMarketApp.Services;

public sealed record NewsHeadline(string Title, string Source, string PublishedAt, string Link, string Tag);

public sealed record NewsRiskReport(
    string Symbol,
    string RiskLevel,     // CLEAR | WATCH | RED_FLAG | UNKNOWN
    string Summary,
    string TopUrl,
    List<NewsHeadline> Headlines,
    DateTime CheckedAtIst);

/// <summary>
/// Free online news red-flag checker powered by Google News RSS (no API key, ₹0).
/// Intended as a risk/veto badge for live scanner picks (earnings, SEBI, fraud, downgrade, halt).
/// Never used retroactively inside historical backtests to avoid look-ahead bias.
/// </summary>
public sealed class NewsRiskService
{
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<NewsRiskService> _log;
    private readonly ConcurrentDictionary<string, (DateTime ExpiresUtc, NewsRiskReport Report)> _cache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly string[] RedFlagKeywords =
    [
        "q1 results", "q2 results", "q3 results", "q4 results", "quarterly results",
        "results today", "results tomorrow", "earnings miss", "earnings shock", "earnings slump",
        "earnings drop", "earnings fall", "earnings plunge", "earnings warning",
        "profit warning", "guidance cut", "margin miss", "profit plunges", "profit drops", "profit falls",
        "slumps", "crashes", "plunges", "tanks", "sebi order", "sebi notice", "sebi probe", "sebi fines",
        "fraud", "fraudulent", "scam",
        "probe", "cci probe", "raid", "arrest", "penalty", "show-cause", "show cause", "gst notice",
        "trading halt", "suspended", "suspension", "f&o ban", "ban period", "asm ", "gsm ",
        "default", "nclt", "insolvency", "bankrupt", "downgrade", "downgraded", "rating cut",
        "cuts target", "slashes target", "resigns", "resignation", "auditor",
        "lawsuit", "litigation", "arbitration", "recall", "usfda", "import alert", "warning letter",
        "form 483", "plant shut", "plant shutdown", "fire at", "whistleblower", "tax demand",
        "ed raid", "cbi ", "income tax", "pledge"
    ];

    private static readonly string[] WatchKeywords =
    [
        "block deal", "bulk deal", "ofs", "qip", "fpo", "acquisition", "merger", "demerger",
        "buyback", "stock split", "bonus issue", "dividend", "ex-dividend", "record date",
        "stake sale", "upgrade", "target raised", "initiates coverage",
        "order win", "contract win", "joint venture", "mou ", "partnership", "approval",
        "patent", "capex", "fundraise", "rights issue", "guidance", "fii ", "dii "
    ];

    public NewsRiskService(IHttpClientFactory httpFactory, ILogger<NewsRiskService> log)
    {
        _httpFactory = httpFactory;
        _log = log;
    }

    public async Task<NewsRiskReport> CheckSymbolAsync(string symbol, CancellationToken ct = default)
    {
        var sym = (symbol ?? "").Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(sym))
            return EmptyReport(sym, "UNKNOWN", "Empty symbol");

        if (_cache.TryGetValue(sym, out var cached) && cached.ExpiresUtc > DateTime.UtcNow)
            return cached.Report;

        var query = Uri.EscapeDataString($"\"{sym}\" (NSE OR stock OR share OR results) when:2d");
        var url = $"https://news.google.com/rss/search?q={query}&hl=en-IN&gl=IN&ceid=IN:en";

        try
        {
            var client = _httpFactory.CreateClient("MarketData");
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
            using var resp = await client.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                var fail = EmptyReport(sym, "UNKNOWN", $"News RSS HTTP {(int)resp.StatusCode}");
                _cache[sym] = (DateTime.UtcNow.AddMinutes(5), fail);
                return fail;
            }

            var xml = await resp.Content.ReadAsStringAsync(ct);
            var report = ParseRss(sym, xml);
            _cache[sym] = (DateTime.UtcNow.AddMinutes(30), report);
            return report;
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "News RSS check failed for {Symbol}", sym);
            var fail = EmptyReport(sym, "UNKNOWN", "News feed unavailable");
            _cache[sym] = (DateTime.UtcNow.AddMinutes(5), fail);
            return fail;
        }
    }

    public async Task<Dictionary<string, NewsRiskReport>> CheckBatchAsync(IEnumerable<string> symbols, CancellationToken ct = default)
    {
        var uniq = symbols.Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim().ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(12)
            .ToList();

        var result = new ConcurrentDictionary<string, NewsRiskReport>(StringComparer.OrdinalIgnoreCase);
        using var sem = new SemaphoreSlim(4);
        var tasks = uniq.Select(async sym =>
        {
            await sem.WaitAsync(ct);
            try { result[sym] = await CheckSymbolAsync(sym, ct); }
            finally { sem.Release(); }
        });
        await Task.WhenAll(tasks);
        return new Dictionary<string, NewsRiskReport>(result, StringComparer.OrdinalIgnoreCase);
    }

    private static NewsRiskReport ParseRss(string symbol, string xml)
    {
        var headlines = new List<NewsHeadline>();
        var flaggedKeywords = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string highest = "CLEAR";
        string topUrl = "";

        try
        {
            var doc = XDocument.Parse(xml);
            var items = doc.Descendants("item").Take(8);
            foreach (var item in items)
            {
                var rawTitle = WebUtility.HtmlDecode(item.Element("title")?.Value ?? "").Trim();
                var link = (item.Element("link")?.Value ?? "").Trim();
                var pub = (item.Element("pubDate")?.Value ?? "").Trim();
                var source = (item.Element("source")?.Value ?? "").Trim();
                if (string.IsNullOrWhiteSpace(rawTitle)) continue;

                // Ignore unrelated Google News items that don't actually mention this stock/company.
                if (!IsRelevantHeadline(rawTitle, symbol)) continue;

                var lower = rawTitle.ToLowerInvariant();
                var tag = "INFO";
                string? hitRed = RedFlagKeywords.FirstOrDefault(k => lower.Contains(k, StringComparison.OrdinalIgnoreCase));
                string? hitWatch = hitRed == null ? WatchKeywords.FirstOrDefault(k => lower.Contains(k, StringComparison.OrdinalIgnoreCase)) : null;

                if (hitRed != null)
                {
                    tag = "RED_FLAG";
                    highest = "RED_FLAG";
                    flaggedKeywords[rawTitle] = hitRed.Trim();
                    if (string.IsNullOrEmpty(topUrl)) topUrl = link;
                }
                else if (hitWatch != null)
                {
                    tag = "WATCH";
                    if (highest == "CLEAR") highest = "WATCH";
                    flaggedKeywords[rawTitle] = hitWatch.Trim();
                    if (string.IsNullOrEmpty(topUrl)) topUrl = link;
                }

                headlines.Add(new NewsHeadline(rawTitle, source, pub, link, tag));
            }
        }
        catch
        {
            return EmptyReport(symbol, "UNKNOWN", "Could not parse news feed");
        }

        // Prioritize severity first, then exact ticker mention
        headlines = headlines
            .OrderByDescending(h => h.Tag == "RED_FLAG" ? 2 : h.Tag == "WATCH" ? 1 : 0)
            .ThenByDescending(h => h.Title.Contains(symbol, StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ToList();

        var topFlagged = headlines.FirstOrDefault(h => h.Tag == highest);
        if (topFlagged != null && !string.IsNullOrWhiteSpace(topFlagged.Link))
            topUrl = topFlagged.Link;
        else if (string.IsNullOrEmpty(topUrl) && headlines.Count > 0)
            topUrl = headlines[0].Link;

        // Always report the keyword that matched the ACTUAL displayed headline (never mix across items)
        var topKeyword = topFlagged != null && flaggedKeywords.TryGetValue(topFlagged.Title, out var kw) ? kw : "";
        var summary = highest switch
        {
            "RED_FLAG" => $"Red flag: {topKeyword} — {TrimTitle(topFlagged?.Title)}",
            "WATCH" => $"Watch: {topKeyword} — {TrimTitle(topFlagged?.Title)}",
            _ => headlines.Count > 0 ? $"No red flags ({headlines.Count} relevant item(s))" : "No major news (48h)"
        };

        return new NewsRiskReport(symbol, highest, summary, topUrl, headlines.Take(4).ToList(), Data.DatabaseService.NowIst());
    }

    private static bool IsRelevantHeadline(string title, string symbol)
    {
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(symbol)) return false;
        var lower = title.ToLowerInvariant();
        var sym = symbol.Trim().ToLowerInvariant();
        if (sym.Length <= 4)
        {
            if (System.Text.RegularExpressions.Regex.IsMatch(lower, $@"(?<![a-z0-9]){System.Text.RegularExpressions.Regex.Escape(sym)}(?![a-z0-9])"))
                return true;
        }
        else if (lower.Contains(sym, StringComparison.Ordinal))
        {
            return true;
        }

        // Common NSE ticker-to-name aliases where headlines rarely print the exact ticker
        var aliases = sym switch
        {
            "drreddy" => new[] { "dr reddy", "dr. reddy", "reddy's" },
            "m&m" => ["mahindra"],
            "hdfcbank" => ["hdfc bank", "hdfc"],
            "icicibank" => ["icici bank", "icici"],
            "kotakbank" => ["kotak"],
            "axisbank" => ["axis bank"],
            "indusindbk" => ["indusind"],
            "sbin" => ["sbi ", "state bank"],
            "bhartiartl" => ["bharti airtel", "airtel"],
            "adaniports" => ["adani port"],
            "adanient" => ["adani ent"],
            "bajfinance" => ["bajaj finance"],
            "bajajfinsv" => ["bajaj finserv"],
            "bajaj-auto" => ["bajaj auto"],
            "hindunilvr" => ["hindustan unilever", "hul "],
            "tatamotors" => ["tata motors"],
            "tatasteel" => ["tata steel"],
            "tataconsum" => ["tata consumer"],
            "powergrid" => ["power grid"],
            "coalindia" => ["coal india"],
            "sunpharma" => ["sun pharma"],
            "maruti" => ["maruti suzuki"],
            "heromotoco" => ["hero motocorp"],
            "eichermot" => ["eicher"],
            "ultracemco" => ["ultratech"],
            "shreecem" => ["shree cement"],
            "jswsteel" => ["jsw steel"],
            "hindalco" => ["hindalco"],
            "apollohosp" => ["apollo hospital"],
            "idfcfirstb" => ["idfc first"],
            "lt" => ["larsen", "l&t"],
            _ => Array.Empty<string>()
        };

        return aliases.Any(a => lower.Contains(a, StringComparison.Ordinal));
    }

    private static string TrimTitle(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        return s.Length > 75 ? s[..72] + "…" : s;
    }

    private static NewsRiskReport EmptyReport(string sym, string level, string summary) =>
        new(sym, level, summary, "", [], Data.DatabaseService.NowIst());
}
