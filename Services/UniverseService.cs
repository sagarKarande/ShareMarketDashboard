using ShareMarketApp.Data;

namespace ShareMarketApp.Services;

public sealed class UniverseService
{
    private readonly IHttpClientFactory _httpFactory;
    private readonly DatabaseService _db;
    private readonly ILogger<UniverseService> _log;

    private const string Nifty500Url = "https://nsearchives.nseindia.com/content/indices/ind_nifty500list.csv";
    private const string Nifty50Url = "https://nsearchives.nseindia.com/content/indices/ind_nifty50list.csv";

    // High-liquidity F&O / large- & mid-cap fallback list (modern NSE tickers)
    public static readonly string[] DefaultHighLiquid50 =
    [
        "RELIANCE", "TCS", "HDFCBANK", "ICICIBANK", "INFY", "BHARTIARTL", "SBIN", "ITC",
        "KOTAKBANK", "LT", "AXISBANK", "MARUTI", "M&M", "SUNPHARMA", "TATASTEEL", "NTPC",
        "POWERGRID", "HCLTECH", "WIPRO", "TECHM", "BAJFINANCE", "BAJAJFINSV", "TITAN",
        "ADANIENT", "ADANIPORTS", "JSWSTEEL", "HINDALCO", "ONGC", "COALINDIA", "BPCL",
        "EICHERMOT", "TVSMOTOR", "BEL", "HAL", "INDIGO", "TRENT", "ETERNAL", "JIOFIN",
        "PFC", "RECLTD", "CANBK", "BANKBARODA", "PNB", "IDFCFIRSTB", "INDUSINDBK",
        "FEDERALBNK", "BHEL", "IOC", "GAIL", "VEDL", "SAIL", "NMDC"
    ];

    public UniverseService(IHttpClientFactory httpFactory, DatabaseService db, ILogger<UniverseService> log)
    {
        _httpFactory = httpFactory;
        _db = db;
        _log = log;
    }

    public async Task<List<string>> GetSymbolsAsync(string mode, CancellationToken ct = default)
    {
        var normalized = (mode ?? "NIFTY500").ToUpperInvariant();
        if (normalized == "HIGH_LIQUID_50")
            return DefaultHighLiquid50.ToList();

        var cached = await _db.GetUniverseCacheAsync(normalized);
        if (cached.Count >= (normalized == "NIFTY500" ? 300 : 40))
            return cached;

        var urls = normalized == "NIFTY500"
            ? new[] { Nifty500Url, "https://archives.nseindia.com/content/indices/ind_nifty500list.csv" }
            : new[] { Nifty50Url, "https://archives.nseindia.com/content/indices/ind_nifty50list.csv" };

        var client = _httpFactory.CreateClient("MarketData");
        foreach (var url in urls)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
                req.Headers.TryAddWithoutValidation("Accept", "text/csv,*/*");
                using var resp = await client.SendAsync(req, ct);
                if (resp.IsSuccessStatusCode)
                {
                    var csv = await resp.Content.ReadAsStringAsync(ct);
                    var items = ParseNseCsv(csv);
                    if (items.Count >= (normalized == "NIFTY500" ? 300 : 40))
                    {
                        await _db.SaveUniverseCacheAsync(normalized, items);
                        _log.LogInformation("Cached {Count} symbols for {Mode} from NSE.", items.Count, normalized);
                        return items.Select(i => i.Symbol).ToList();
                    }
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Could not download NSE universe CSV from {Url} for {Mode}.", url, normalized);
            }
        }

        // If NIFTY500 CSV failed once, return whatever cache exists or fallback liquid 50
        return cached.Count > 0 ? cached : DefaultHighLiquid50.ToList();
    }

    private static List<(string Symbol, string Name)> ParseNseCsv(string csv)
    {
        var results = new List<(string, string)>();
        var lines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length < 2) return results;

        var header = lines[0].Split(',').Select(h => h.Trim().Trim('"')).ToList();
        var symIdx = header.FindIndex(h => h.Equals("Symbol", StringComparison.OrdinalIgnoreCase) || h.Equals("SYMBOL", StringComparison.OrdinalIgnoreCase));
        var nameIdx = header.FindIndex(h => h.Contains("Company", StringComparison.OrdinalIgnoreCase));
        if (symIdx < 0) symIdx = Math.Min(2, header.Count - 1);
        if (nameIdx < 0) nameIdx = 0;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            var cols = SplitCsvLine(lines[i]);
            if (cols.Count <= symIdx) continue;
            var sym = cols[symIdx].Trim().Trim('"').ToUpperInvariant();
            if (string.IsNullOrWhiteSpace(sym) || !seen.Add(sym)) continue;
            var name = cols.Count > nameIdx ? cols[nameIdx].Trim().Trim('"') : sym;
            results.Add((sym, name));
        }
        return results;
    }

    private static List<string> SplitCsvLine(string line)
    {
        var cols = new List<string>();
        bool inQuotes = false;
        var sb = new System.Text.StringBuilder();
        foreach (var ch in line)
        {
            if (ch == '"') inQuotes = !inQuotes;
            else if (ch == ',' && !inQuotes) { cols.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(ch);
        }
        cols.Add(sb.ToString());
        return cols;
    }
}
