using System.Net.Http.Json;

namespace ShareMarketApp.Services;

public sealed class TelegramNotifier
{
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<TelegramNotifier> _log;

    public TelegramNotifier(IHttpClientFactory httpFactory, ILogger<TelegramNotifier> log)
    {
        _httpFactory = httpFactory;
        _log = log;
    }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TELEGRAM_BOT_TOKEN")) &&
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TELEGRAM_CHAT_ID"));

    public async Task<bool> SendAsync(string message, CancellationToken ct = default)
    {
        var token = Environment.GetEnvironmentVariable("TELEGRAM_BOT_TOKEN");
        var chatId = Environment.GetEnvironmentVariable("TELEGRAM_CHAT_ID");
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(chatId))
        {
            _log.LogInformation("Telegram not configured (TELEGRAM_BOT_TOKEN / TELEGRAM_CHAT_ID missing); skipping alert.");
            return false;
        }

        try
        {
            var client = _httpFactory.CreateClient("MarketData");
            var url = $"https://api.telegram.org/bot{token}/sendMessage";
            var payload = new
            {
                chat_id = chatId,
                text = message.Length > 3900 ? message[..3890] + "\n…" : message,
                parse_mode = "HTML",
                disable_web_page_preview = true
            };
            using var resp = await client.PostAsJsonAsync(url, payload, ct);
            if (!resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync(ct);
                _log.LogWarning("Telegram send failed HTTP {Code}: {Body}", (int)resp.StatusCode, body);
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Telegram send failed.");
            return false;
        }
    }

    public static string Esc(string? s) =>
        (s ?? "").Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
}
