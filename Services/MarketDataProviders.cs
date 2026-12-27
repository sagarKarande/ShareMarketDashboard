using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ShareMarketApp.Data;
using ShareMarketApp.Models;

namespace ShareMarketApp.Services;

public sealed record ProviderHealthResult(string Provider, bool Healthy, string Message, List<string>? AvailableTools = null);

public sealed class MarketDataService
{
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<MarketDataService> _log;

    private readonly ConcurrentDictionary<string, (DateTime ExpiresUtc, List<Candle> Data)> _candleCache = new();
    private readonly ConcurrentDictionary<string, (DateTime ExpiresUtc, LiveQuote Quote)> _quoteCache = new();
    private string? _nseMcpSessionId;
    private List<string> _nseMcpTools = [];
    private DateTime _mcpLastCheckUtc = DateTime.MinValue;
    private string _lastHealthMessage = "Not checked yet";
    private string _activeSourceLabel = "NSE MCP + Yahoo 5m";

    public MarketDataService(IHttpClientFactory httpFactory, ILogger<MarketDataService> log)
    {
        _httpFactory = httpFactory;
        _log = log;
    }

    public string ActiveSourceLabel => _activeSourceLabel;
    public string LastHealthMessage => _lastHealthMessage;

    public async Task<ProviderHealthResult> CheckHealthAsync(AppSettings settings, CancellationToken ct = default)
    {
        if (settings.DataProvider == "KITE_CONNECT")
        {
            if (string.IsNullOrWhiteSpace(settings.KiteApiKey) || string.IsNullOrWhiteSpace(settings.KiteAccessToken))
            {
                _lastHealthMessage = "Kite Connect selected, but API key / access token not configured (falling back to free feed).";
                return new ProviderHealthResult("KITE_CONNECT", false, _lastHealthMessage);
            }
            try
            {
                var q = await GetKiteQuoteAsync(["RELIANCE"], settings, ct);
                if (q.TryGetValue("RELIANCE", out var rel))
                {
                    _lastHealthMessage = $"Zerodha Kite Connect OK — RELIANCE LTP ₹{rel.LastPrice:F2}";
                    _activeSourceLabel = "Zerodha Kite Connect";
                    return new ProviderHealthResult("KITE_CONNECT", true, _lastHealthMessage);
                }
            }
            catch (Exception ex)
            {
                _lastHealthMessage = $"Kite Connect check failed: {ex.Message}";
                return new ProviderHealthResult("KITE_CONNECT", false, _lastHealthMessage);
            }
        }

        if (settings.DataProvider == "NSE_MCP_YAHOO")
        {
            var mcpOk = await TryInitializeNseMcpAsync(settings.NseLiveMcpUrl, ct);
            if (mcpOk)
            {
                _lastHealthMessage = $"Official NSE MCP connected ({_nseMcpTools.Count} tools) + Yahoo Finance 5m candles";
                _activeSourceLabel = "NSE MCP + Yahoo 5m";
                return new ProviderHealthResult("NSE_MCP_YAHOO", true, _lastHealthMessage, _nseMcpTools);
            }
            _lastHealthMessage = "NSE MCP endpoint unreachable right now — using free Yahoo Finance 5m/1d feed seamlessly.";
            _activeSourceLabel = "Yahoo Finance (Free Fallback)";
            return new ProviderHealthResult("YAHOO_FALLBACK", true, _lastHealthMessage);
        }

        var nifty = await GetCandlesAsync("^NSEI", "5m", "5d", ct);
        if (nifty.Count > 0)
        {
            _lastHealthMessage = $"Yahoo Finance OK — NIFTY 50 ₹{nifty[^1].Close:N2} ({nifty.Count} bars)";
            _activeSourceLabel = "Yahoo Finance";
            return new ProviderHealthResult("YAHOO_ONLY", true, _lastHealthMessage);
        }

        _lastHealthMessage = "Market data feeds currently unreachable (check internet connection).";
        return new ProviderHealthResult("NONE", false, _lastHealthMessage);
    }

    public async Task<LiveQuote?> GetNiftyBenchmarkAsync(AppSettings settings, CancellationToken ct = default)
    {
        var quotes = await GetLiveQuotesAsync(["^NSEI"], settings, ct);
        if (quotes.TryGetValue("^NSEI", out var q)) return q;

        var daily = await GetCandlesAsync("^NSEI", "1d", "1mo", ct);
        if (daily.Count >= 2)
        {
            var last = daily[^1];
            var prev = daily[^2];
            return new LiveQuote("^NSEI", last.Close, last.Open, last.High, last.Low, prev.Close, last.Volume,
                Math.Round(IndicatorService.Pct(last.Close, prev.Close), 2), last.TimestampIst, "YAHOO");
        }
        return null;
    }

    public async Task<Dictionary<string, LiveQuote>> GetLiveQuotesAsync(IReadOnlyList<string> symbols, AppSettings settings, CancellationToken ct = default)
    {
        var result = new Dictionary<string, LiveQuote>(StringComparer.OrdinalIgnoreCase);
        var nowUtc = DateTime.UtcNow;
        var toFetch = new List<string>();

        foreach (var s in symbols.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (_quoteCache.TryGetValue(s, out var cached) && cached.ExpiresUtc > nowUtc)
                result[s] = cached.Quote;
            else
                toFetch.Add(s);
        }

        if (toFetch.Count == 0) return result;

        // 1. Optional Zerodha Kite Connect (paid Connect Plan)
        if (settings.DataProvider == "KITE_CONNECT" &&
            !string.IsNullOrWhiteSpace(settings.KiteApiKey) &&
            !string.IsNullOrWhiteSpace(settings.KiteAccessToken))
        {
            try
            {
                var kiteQuotes = await GetKiteQuoteAsync(toFetch, settings, ct);
                foreach (var kv in kiteQuotes)
                {
                    result[kv.Key] = kv.Value;
                    _quoteCache[kv.Key] = (nowUtc.AddSeconds(10), kv.Value);
                }
                toFetch = toFetch.Where(s => !result.ContainsKey(s)).ToList();
                if (kiteQuotes.Count > 0) _activeSourceLabel = "Zerodha Kite Connect";
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Kite Connect quote fetch failed; falling back to free feed.");
            }
        }

        // 2. Official Free NSE MCP (Streamable HTTP JSON-RPC)
        if (toFetch.Count > 0 && settings.DataProvider == "NSE_MCP_YAHOO")
        {
            try
            {
                var mcpQuotes = await TryFetchNseMcpQuotesAsync(toFetch, settings.NseLiveMcpUrl, ct);
                foreach (var kv in mcpQuotes)
                {
                    result[kv.Key] = kv.Value;
                    _quoteCache[kv.Key] = (nowUtc.AddSeconds(20), kv.Value);
                }
                toFetch = toFetch.Where(s => !result.ContainsKey(s)).ToList();
                if (mcpQuotes.Count > 0) _activeSourceLabel = "NSE MCP + Yahoo 5m";
            }
            catch (Exception ex)
            {
                _log.LogDebug(ex, "NSE MCP live quote call skipped; using Yahoo fallback.");
            }
        }

        // 3. Yahoo Finance free chart metadata fallback (fast parallel)
        if (toFetch.Count > 0)
        {
            using var sem = new SemaphoreSlim(6);
            var tasks = toFetch.Select(async sym =>
            {
                await sem.WaitAsync(ct);
                try
                {
                    var yq = await FetchYahooQuoteAsync(sym, ct);
                    if (yq != null)
                    {
                        _quoteCache[sym] = (nowUtc.AddSeconds(15), yq);
                        return yq;
                    }
                }
                catch { /* ignore individual symbol failure */ }
                finally { sem.Release(); }
                return null;
            });

            var fetched = await Task.WhenAll(tasks);
            foreach (var q in fetched)
            {
                if (q != null) result[q.Symbol] = q;
            }
            if (_activeSourceLabel == "Not checked yet") _activeSourceLabel = "Yahoo Finance";
        }

        return result;
    }

    public async Task<StockBarSet> GetStockBarSetAsync(string symbol, AppSettings settings, bool includeDaily, CancellationToken ct = default)
    {
        var bars5m = await GetCandlesAsync(symbol, "5m", "30d", ct);
        var daily = includeDaily ? await GetCandlesAsync(symbol, "1d", "1y", ct) : [];
        return new StockBarSet
        {
            Symbol = symbol,
            Candles5m = bars5m,
            CandlesDaily = daily,
            Source = "YAHOO_5M"
        };
    }

    public async Task<List<Candle>> GetCandlesAsync(string symbol, string interval, string range, CancellationToken ct = default)
    {
        var cacheKey = $"{symbol}|{interval}|{range}";
        var nowUtc = DateTime.UtcNow;
        if (_candleCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresUtc > nowUtc)
            return cached.Data;

        var yahooSymbol = symbol.StartsWith("^") ? symbol : $"{symbol}.NS";
        var url = $"https://query1.finance.yahoo.com/v8/finance/chart/{Uri.EscapeDataString(yahooSymbol)}?interval={interval}&range={range}&includePrePost=false";

        var client = _httpFactory.CreateClient("MarketData");
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
        req.Headers.TryAddWithoutValidation("Accept", "application/json");

        try
        {
            using var resp = await client.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return [];

            var json = await resp.Content.ReadAsStringAsync(ct);
            var candles = ParseYahooChart(json);
            if (candles.Count > 0)
            {
                var ttl = interval == "1d" ? TimeSpan.FromMinutes(20) : TimeSpan.FromSeconds(45);
                _candleCache[cacheKey] = (nowUtc.Add(ttl), candles);
            }
            return candles;
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "Yahoo chart fetch failed for {Symbol} ({Interval}/{Range})", symbol, interval, range);
            return [];
        }
    }

    private async Task<LiveQuote?> FetchYahooQuoteAsync(string symbol, CancellationToken ct)
    {
        var yahooSymbol = symbol.StartsWith("^") ? symbol : $"{symbol}.NS";
        var url = $"https://query1.finance.yahoo.com/v8/finance/chart/{Uri.EscapeDataString(yahooSymbol)}?interval=5m&range=2d&includePrePost=false";
        var client = _httpFactory.CreateClient("MarketData");
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");

        using var resp = await client.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return null;

        var json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("chart", out var chart)) return null;
        if (!chart.TryGetProperty("result", out var results) || results.ValueKind != JsonValueKind.Array || results.GetArrayLength() == 0)
            return null;

        var r = results[0];
        var meta = r.GetProperty("meta");
        var price = GetDec(meta, "regularMarketPrice");
        var prevClose = GetDec(meta, "chartPreviousClose");
        if (prevClose <= 0) prevClose = GetDec(meta, "previousClose");
        var open = GetDec(meta, "regularMarketDayOpen");
        var high = GetDec(meta, "regularMarketDayHigh");
        var low = GetDec(meta, "regularMarketDayLow");
        var vol = GetLong(meta, "regularMarketVolume");

        if (price <= 0) return null;
        var candles = ParseYahooChart(json);
        if (open <= 0 && candles.Count > 0)
        {
            var lastDay = DateOnly.FromDateTime(candles[^1].TimestampIst);
            var dayBars = candles.Where(c => DateOnly.FromDateTime(c.TimestampIst) == lastDay).ToList();
            if (dayBars.Count > 0)
            {
                open = dayBars[0].Open;
                high = high > 0 ? high : dayBars.Max(b => b.High);
                low = low > 0 ? low : dayBars.Min(b => b.Low);
                if (vol <= 0) vol = dayBars.Sum(b => b.Volume);
            }
        }

        var chg = prevClose > 0 ? Math.Round((price / prevClose - 1m) * 100m, 2) : 0m;
        var ts = meta.TryGetProperty("regularMarketTime", out var rmt) && rmt.TryGetInt64(out var unix)
            ? TimeZoneInfo.ConvertTimeFromUtc(DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime, DatabaseService.IstTimeZone())
            : DatabaseService.NowIst();

        return new LiveQuote(symbol, price, open, high, low, prevClose, vol, chg, ts, "YAHOO");
    }

    private async Task<bool> TryInitializeNseMcpAsync(string endpointUrl, CancellationToken ct)
    {
        if (_nseMcpTools.Count > 0 && (DateTime.UtcNow - _mcpLastCheckUtc).TotalMinutes < 30)
            return true;

        try
        {
            var initPayload = new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "initialize",
                @params = new
                {
                    protocolVersion = "2024-11-05",
                    capabilities = new { },
                    clientInfo = new { name = "ShareMarketApp", version = "1.0.0" }
                }
            };

            var (initJson, sessionId) = await PostMcpJsonRpcAsync(endpointUrl, initPayload, _nseMcpSessionId, ct);
            if (!string.IsNullOrWhiteSpace(sessionId)) _nseMcpSessionId = sessionId;
            if (string.IsNullOrWhiteSpace(initJson)) return false;

            var toolsPayload = new { jsonrpc = "2.0", id = 2, method = "tools/list", @params = new { } };
            var (toolsJson, _) = await PostMcpJsonRpcAsync(endpointUrl, toolsPayload, _nseMcpSessionId, ct);
            var tools = new List<string>();
            if (!string.IsNullOrWhiteSpace(toolsJson))
            {
                using var doc = JsonDocument.Parse(toolsJson);
                if (doc.RootElement.TryGetProperty("result", out var res) &&
                    res.TryGetProperty("tools", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var t in arr.EnumerateArray())
                    {
                        if (t.TryGetProperty("name", out var nm)) tools.Add(nm.GetString() ?? "");
                    }
                }
            }

            _nseMcpTools = tools.Where(t => !string.IsNullOrWhiteSpace(t)).ToList();
            _mcpLastCheckUtc = DateTime.UtcNow;
            return true;
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "Official NSE MCP init failed for {Url}", endpointUrl);
            return false;
        }
    }

    private async Task<Dictionary<string, LiveQuote>> TryFetchNseMcpQuotesAsync(IReadOnlyList<string> symbols, string endpointUrl, CancellationToken ct)
    {
        var output = new Dictionary<string, LiveQuote>(StringComparer.OrdinalIgnoreCase);
        if (!await TryInitializeNseMcpAsync(endpointUrl, ct)) return output;

        // Prefer exact official NSE CM quote tools discovered from tools/list
        var stockTool = _nseMcpTools.FirstOrDefault(t => t.Equals("cm_get_stock_quote", StringComparison.OrdinalIgnoreCase))
                        ?? _nseMcpTools.FirstOrDefault(t => t.Contains("stock_quote", StringComparison.OrdinalIgnoreCase) || t.Contains("quote", StringComparison.OrdinalIgnoreCase));
        var indexTool = _nseMcpTools.FirstOrDefault(t => t.Equals("cm_get_index_quote", StringComparison.OrdinalIgnoreCase));

        if (stockTool == null && indexTool == null) return output;

        foreach (var sym in symbols.Take(15))
        {
            try
            {
                var isIndex = sym.StartsWith("^");
                var toolName = isIndex ? indexTool : stockTool;
                if (toolName == null) continue;

                object args = isIndex
                    ? new { index = "NIFTY 50" }
                    : new { symbol = sym };

                var callPayload = new
                {
                    jsonrpc = "2.0",
                    id = 10,
                    method = "tools/call",
                    @params = new { name = toolName, arguments = args }
                };
                var (raw, _) = await PostMcpJsonRpcAsync(endpointUrl, callPayload, _nseMcpSessionId, ct);
                var parsed = ParseMcpQuoteResponse(sym, raw);
                if (parsed != null) output[sym] = parsed;
            }
            catch { /* fallback to Yahoo handles misses */ }
        }
        return output;
    }

    private async Task<(string? JsonBody, string? SessionId)> PostMcpJsonRpcAsync(string url, object payload, string? sessionId, CancellationToken ct)
    {
        var client = _httpFactory.CreateClient("MarketData");
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (!string.IsNullOrWhiteSpace(sessionId))
            req.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId);

        using var resp = await client.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return (null, null);

        string? newSession = resp.Headers.TryGetValues("Mcp-Session-Id", out var vals) ? vals.FirstOrDefault() : sessionId;
        var text = await resp.Content.ReadAsStringAsync(ct);

        // Streamable HTTP may return SSE ("data: {...}") instead of plain JSON
        if (text.Contains("data:", StringComparison.OrdinalIgnoreCase))
        {
            var dataLine = text.Split('\n')
                .Select(l => l.Trim())
                .LastOrDefault(l => l.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && l.Contains('{'));
            if (dataLine != null) text = dataLine[5..].Trim();
        }
        return (text, newSession);
    }

    private static LiveQuote? ParseMcpQuoteResponse(string symbol, string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (!doc.RootElement.TryGetProperty("result", out var res)) return null;
            if (!res.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array || content.GetArrayLength() == 0)
                return null;
            var txt = content[0].TryGetProperty("text", out var tEl) ? tEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(txt) || !txt.TrimStart().StartsWith("{")) return null;

            using var inner = JsonDocument.Parse(txt);
            var root = inner.RootElement;
            decimal ltp = GetAnyDec(root, "lastPrice", "ltp", "close", "last");
            if (ltp <= 0) return null;
            decimal prev = GetAnyDec(root, "previousClose", "prevClose");
            decimal open = GetAnyDec(root, "open");
            decimal high = GetAnyDec(root, "dayHigh", "high");
            decimal low = GetAnyDec(root, "dayLow", "low");
            long vol = GetAnyLong(root, "totalTradedVolume", "volume");
            decimal chg = prev > 0 ? Math.Round((ltp / prev - 1m) * 100m, 2) : GetAnyDec(root, "pChange", "changePct");
            return new LiveQuote(symbol, ltp, open, high, low, prev, vol, chg, DatabaseService.NowIst(), "NSE_MCP");
        }
        catch { return null; }
    }

    private async Task<Dictionary<string, LiveQuote>> GetKiteQuoteAsync(IReadOnlyList<string> symbols, AppSettings settings, CancellationToken ct)
    {
        var output = new Dictionary<string, LiveQuote>(StringComparer.OrdinalIgnoreCase);
        var client = _httpFactory.CreateClient("MarketData");

        foreach (var batch in symbols.Chunk(100))
        {
            var qs = string.Join("&", batch.Select(s =>
                "i=" + Uri.EscapeDataString(s == "^NSEI" ? "NSE:NIFTY 50" : $"NSE:{s}")));
            var url = $"https://api.kite.trade/quote?{qs}";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("X-Kite-Version", "3");
            req.Headers.TryAddWithoutValidation("Authorization", $"token {settings.KiteApiKey}:{settings.KiteAccessToken}");

            using var resp = await client.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"HTTP {(int)resp.StatusCode}");
            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var data)) continue;

            foreach (var prop in data.EnumerateObject())
            {
                var key = prop.Name.Replace("NSE:", "", StringComparison.OrdinalIgnoreCase);
                if (key.Equals("NIFTY 50", StringComparison.OrdinalIgnoreCase)) key = "^NSEI";
                var el = prop.Value;
                var ltp = GetDec(el, "last_price");
                var vol = GetLong(el, "volume");
                decimal open = 0, high = 0, low = 0, prev = 0;
                if (el.TryGetProperty("ohlc", out var ohlc))
                {
                    open = GetDec(ohlc, "open");
                    high = GetDec(ohlc, "high");
                    low = GetDec(ohlc, "low");
                    prev = GetDec(ohlc, "close");
                }
                if (ltp <= 0) continue;
                var chg = prev > 0 ? Math.Round((ltp / prev - 1m) * 100m, 2) : 0m;
                output[key] = new LiveQuote(key, ltp, open, high, low, prev, vol, chg, DatabaseService.NowIst(), "KITE");
            }
        }
        return output;
    }

    private static List<Candle> ParseYahooChart(string json)
    {
        var candles = new List<Candle>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("chart", out var chart)) return candles;
            if (!chart.TryGetProperty("result", out var results) || results.ValueKind != JsonValueKind.Array || results.GetArrayLength() == 0)
                return candles;

            var r = results[0];
            if (!r.TryGetProperty("timestamp", out var tsArr) || tsArr.ValueKind != JsonValueKind.Array) return candles;
            if (!r.TryGetProperty("indicators", out var ind) || !ind.TryGetProperty("quote", out var qArr) || qArr.GetArrayLength() == 0) return candles;

            var q = qArr[0];
            var opens = q.GetProperty("open");
            var highs = q.GetProperty("high");
            var lows = q.GetProperty("low");
            var closes = q.GetProperty("close");
            var vols = q.GetProperty("volume");
            var ist = DatabaseService.IstTimeZone();

            for (int i = 0; i < tsArr.GetArrayLength(); i++)
            {
                if (closes[i].ValueKind != JsonValueKind.Number || opens[i].ValueKind != JsonValueKind.Number ||
                    highs[i].ValueKind != JsonValueKind.Number || lows[i].ValueKind != JsonValueKind.Number)
                    continue;

                var unix = tsArr[i].GetInt64();
                var dtIst = TimeZoneInfo.ConvertTimeFromUtc(DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime, ist);
                var vol = vols[i].ValueKind == JsonValueKind.Number ? vols[i].GetInt64() : 0L;
                candles.Add(new Candle(
                    dtIst,
                    Math.Round(opens[i].GetDecimal(), 2),
                    Math.Round(highs[i].GetDecimal(), 2),
                    Math.Round(lows[i].GetDecimal(), 2),
                    Math.Round(closes[i].GetDecimal(), 2),
                    vol));
            }
        }
        catch { /* return partial/empty */ }
        return candles;
    }

    private static decimal GetDec(JsonElement el, string name) =>
        el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number ? p.GetDecimal() : 0m;

    private static long GetLong(JsonElement el, string name) =>
        el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt64() : 0L;

    private static decimal GetAnyDec(JsonElement el, params string[] names)
    {
        foreach (var n in names)
        {
            if (el.TryGetProperty(n, out var p))
            {
                if (p.ValueKind == JsonValueKind.Number) return p.GetDecimal();
                if (p.ValueKind == JsonValueKind.String && decimal.TryParse(p.GetString(), out var d)) return d;
            }
        }
        return 0m;
    }

    private static long GetAnyLong(JsonElement el, params string[] names)
    {
        foreach (var n in names)
        {
            if (el.TryGetProperty(n, out var p))
            {
                if (p.ValueKind == JsonValueKind.Number) return p.GetInt64();
                if (p.ValueKind == JsonValueKind.String && long.TryParse(p.GetString(), out var l)) return l;
            }
        }
        return 0L;
    }
}
