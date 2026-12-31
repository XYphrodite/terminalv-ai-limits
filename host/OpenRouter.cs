using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AiLimits;

internal static partial class Providers
{
    static readonly object OpenRouterGate = new();
    static readonly HttpClient OpenRouterHttp = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(15) };
    static ServiceStatus? _openRouterStatus;
    static string? _openRouterKeyHash;
    static DateTimeOffset _openRouterAttempt;
    static bool _openRouterFetching;

    internal static ServiceStatus OpenRouter(string? key, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            lock (OpenRouterGate) { _openRouterKeyHash = null; _openRouterStatus = null; }
            return new ServiceStatus { Id = "openrouter", Name = "OpenRouter", Installed = true, CheckedAt = now, Detail = "Задайте OPENROUTER_API_KEY в окружении TerminalV." };
        }
        key = key.Trim();
        var managementKey = Environment.GetEnvironmentVariable("OPENROUTER_MANAGEMENT_API_KEY")?.Trim();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[] { key, managementKey }))));
        ServiceStatus? cached;
        bool start = false;
        lock (OpenRouterGate)
        {
            if (_openRouterKeyHash != hash) { _openRouterKeyHash = hash; _openRouterStatus = null; _openRouterAttempt = DateTimeOffset.MinValue; }
            cached = _openRouterStatus;
            if (!_openRouterFetching && now - _openRouterAttempt >= TimeSpan.FromSeconds(60))
            {
                _openRouterFetching = true;
                _openRouterAttempt = now;
                start = true;
            }
        }
        if (start) _ = UpdateOpenRouterAsync(key, managementKey, hash);
        if (cached is null) return new ServiceStatus { Id = "openrouter", Name = "OpenRouter", Installed = true, Authenticated = true, AuthOk = true, LimitsStale = true, CheckedAt = now, Detail = "Загрузка OpenRouter…" };
        // Never mutate the shared snapshot returned by a previous collection.
        return new ServiceStatus { Id = cached.Id, Name = cached.Name, Installed = cached.Installed, Authenticated = cached.Authenticated,
            AuthOk = cached.AuthOk, CheckedAt = now, Limits = cached.Limits, Detail = cached.Detail,
            LimitsStale = cached.LimitsStale || now - cached.CheckedAt > TimeSpan.FromMinutes(30) };
    }

    static async Task UpdateOpenRouterAsync(string key, string? managementKey, string hash)
    {
        ServiceStatus result;
        try { result = await FetchOpenRouterAsync(OpenRouterHttp, key, DateTimeOffset.UtcNow, managementKey).ConfigureAwait(false); }
        catch { result = new ServiceStatus { Id = "openrouter", Name = "OpenRouter", Installed = true, Authenticated = true, AuthOk = true, LimitsStale = true, CheckedAt = DateTimeOffset.UtcNow, Detail = "Ошибка подключения к OpenRouter." }; }
        lock (OpenRouterGate)
        {
            if (_openRouterKeyHash == hash) _openRouterStatus = result;
            _openRouterFetching = false;
        }
        try { AgyUpdated?.Invoke(); } catch { }
    }

    internal static Task<ServiceStatus> FetchOpenRouterAsync(HttpClient http, string key, DateTimeOffset now)
        => FetchOpenRouterAsync(http, key, now, null);

    internal static async Task<ServiceStatus> FetchOpenRouterAsync(HttpClient http, string key, DateTimeOffset now, string? managementKey)
    {
        var status = new ServiceStatus { Id = "openrouter", Name = "OpenRouter", Installed = true, Authenticated = true, AuthOk = true, CheckedAt = now };
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://openrouter.ai/api/v1/auth/key");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var response = await http.SendAsync(request).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                status.Detail = (int)response.StatusCode is 401 or 403 ? "Ключ OpenRouter отклонён." : $"Ошибка OpenRouter auth/key: HTTP {(int)response.StatusCode}.";
                status.AuthOk = (int)response.StatusCode is not (401 or 403);
                status.LimitsStale = status.AuthOk;
                return status;
            }
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                throw new JsonException();
            status.AuthOk = true;
            var usage = OpenRouterNumber(data, "usage");
            var limit = OpenRouterNumber(data, "limit");
            if (usage is double u && limit is double l && l > 0)
                status.Limits.Add(new LimitWindow { Id = "key_limit", Title = "Лимит ключа ($)", Used = u, Limit = l, UsedPercent = Math.Round(u / l * 100, 1) });
            var keyUsage = usage is double used ? $"Расход ключа: ${used.ToString("0.########", CultureInfo.InvariantCulture)}. " : "";
            status.Detail = keyUsage + "Баланс недоступен.";
            try
            {
                using var creditsRequest = new HttpRequestMessage(HttpMethod.Get, "https://openrouter.ai/api/v1/credits");
                creditsRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                using var creditsResponse = await http.SendAsync(creditsRequest).ConfigureAwait(false);
                if (creditsResponse.IsSuccessStatusCode)
                {
                    using var credits = JsonDocument.Parse(await creditsResponse.Content.ReadAsStringAsync().ConfigureAwait(false));
                    if (credits.RootElement.TryGetProperty("data", out var c) && c.ValueKind == JsonValueKind.Object
                        && OpenRouterNumber(c, "total_credits") is double total && OpenRouterNumber(c, "total_usage") is double spent && total >= spent)
                        status.Detail = keyUsage + $"Баланс кредитов: ${(total - spent).ToString("0.########", CultureInfo.InvariantCulture)}.";
                }
            }
            catch { /* The key may be valid even when credits are unavailable. */ }
            if (data.TryGetProperty("free_model_daily_requests", out var free) && free.ValueKind == JsonValueKind.Object
                && OpenRouterCount(free, "used") is long freeUsed && OpenRouterCount(free, "limit") is long freeLimit
                && OpenRouterCount(free, "remaining") is long freeRemaining && freeUsed <= freeLimit && freeRemaining == freeLimit - freeUsed)
                status.Limits.Add(new LimitWindow { Id = "free_daily_requests", Title = $"Бесплатные модели ({freeUsed}/{freeLimit} за день)", Used = freeUsed, Limit = freeLimit, UsedPercent = freeLimit == 0 ? 100 : Math.Round((double)freeUsed / freeLimit * 100, 1) });
        }
        catch
        {
            status.LimitsStale = true;
            status.Detail = "Не удалось получить данные OpenRouter. Проверьте соединение и формат ответа.";
        }
        if (string.IsNullOrWhiteSpace(managementKey))
            status.Detail += " Для суммарных токенов задайте OPENROUTER_MANAGEMENT_API_KEY.";
        else
        {
            try
            {
                var end = now.ToUniversalTime();
                var start = end.AddDays(-30);
                using var request = new HttpRequestMessage(HttpMethod.Post, "https://openrouter.ai/api/v1/analytics/query");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", managementKey.Trim());
                request.Content = new StringContent(JsonSerializer.Serialize(new { metrics = new[] { "tokens_total", "tokens_prompt", "tokens_completion" }, dimensions = Array.Empty<string>(), time_range = new { start = start.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture), end = end.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture) } }), Encoding.UTF8, "application/json");
                using var response = await http.SendAsync(request).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    status.Detail += (int)response.StatusCode is 401 or 403 ? " Ключ Management API отклонён (нужен management key)." : $" Аналитика токенов недоступна: HTTP {(int)response.StatusCode}.";
                else
                {
                    using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
                    var data = doc.RootElement.GetProperty("data");
                    if (data.GetProperty("metadata").GetProperty("truncated").GetBoolean())
                        status.Detail += " Аналитика токенов усечена и недоступна.";
                    else
                    {
                        var rows = data.GetProperty("data");
                        if (rows.GetArrayLength() != 1) throw new JsonException();
                        var row = rows[0];
                        var total = OpenRouterToken(row, "tokens_total");
                        var prompt = OpenRouterToken(row, "tokens_prompt");
                        var completion = OpenRouterToken(row, "tokens_completion");
                        status.Detail += $" Токены области доступа ключа за 30 дней UTC ({start:yyyy-MM-dd HH:mm:ss} — {end:yyyy-MM-dd HH:mm:ss}): всего {total}, вход {prompt}, выход {completion}.";
                    }
                }
            }
            catch { status.Detail += " Аналитика токенов недоступна: ошибка соединения или формата ответа."; }
        }
        return status;
    }

    static long OpenRouterToken(JsonElement row, string name)
    {
        var value = row.GetProperty(name);
        var raw = value.ValueKind == JsonValueKind.String ? value.GetString() : value.ValueKind == JsonValueKind.Number ? value.GetRawText() : null;
        if (!long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < 0) throw new JsonException();
        return number;
    }

    static long? OpenRouterCount(JsonElement data, string name)
        => data.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) && number >= 0 ? number : null;

    static double? OpenRouterNumber(JsonElement data, string name)
        => data.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number) ? number : null;
}
