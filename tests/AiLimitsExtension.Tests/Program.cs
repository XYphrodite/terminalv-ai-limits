using System.IO;
using System.Text.Json;
using AiLimits;
using TerminalV.Extensibility;

// Moved from the TerminalV repository (tests/TerminalV.Extensions.Tests) when AI Limits got its own repo.
var checks = 0;
var root = Path.Combine(Path.GetTempPath(), "ai-limits-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    Check("agy usage parser marks auth failures cleanly", () =>
    {
        var t0 = DateTimeOffset.UtcNow;
        var authErr = Providers.ParseAgyUsage("", "Error: authentication required. Run 'agy login' to log in.", 1, t0);
        Assert(authErr.AuthRequired && authErr.Limits.Count == 0, "Expected AuthRequired on auth prompt");

        var noJson = Providers.ParseAgyUsage("", "network down", 2, t0);
        Assert(!noJson.AuthRequired && noJson.Error == "network down", $"Unexpected error: {noJson.Error}");

        var jsonErr = Providers.ParseAgyUsage("""
            {"conversation_id":"","status":"ERROR","response":"","error":"Eligibility check failed: Post \"https://daily-cloudcode-pa.googleapis.com/v1internal:loadCodeAssist\": Bad Gateway"}
            """, "", 1, t0);
        Assert(!jsonErr.AuthRequired && jsonErr.Error is not null && jsonErr.Error.Contains("Bad Gateway"),
            $"Expected JSON error field to surface, got: {jsonErr.Error}");

        var jsonAuthErr = Providers.ParseAgyUsage("""
            {"status":"ERROR","response":"","error":"Error: authentication required"}
            """, "", 1, t0);
        Assert(jsonAuthErr.AuthRequired, "Expected AuthRequired when JSON error field holds auth prompt");

        var ok = Providers.ParseAgyUsage("""
            {"command":{"data":{"groups":[{"name":"Claude models","buckets":[{"id":"c5h","window":"5h","remaining_fraction":0.75}]}]}}}
            """, "", 0, t0);
        Assert(!ok.AuthRequired && ok.Limits.Count == 1 && ok.Limits[0].UsedPercent == 25.0, "Expected parsed usage window");
    });

    Check("agy backoff escalates and clears on success", () =>
    {
        var authQuota = new Providers.AgyQuota { FetchedAt = DateTimeOffset.UtcNow, AuthRequired = true, Error = "auth" };
        var errQuota = new Providers.AgyQuota { FetchedAt = DateTimeOffset.UtcNow, Error = "timeout" };
        var okQuota = new Providers.AgyQuota { FetchedAt = DateTimeOffset.UtcNow, Limits = [new LimitWindow { Id = "x" }] };
        Assert(Providers.ComputeAgyCooldown(errQuota, 1) == TimeSpan.FromMinutes(2), "1st transient backoff should be 2m");
        Assert(Providers.ComputeAgyCooldown(errQuota, 2) == TimeSpan.FromMinutes(5), "2nd transient backoff should be 5m");
        Assert(Providers.ComputeAgyCooldown(authQuota, 1) == TimeSpan.FromMinutes(5), "1st auth backoff should be 5m");
        Assert(Providers.ComputeAgyCooldown(authQuota, 2) == TimeSpan.FromMinutes(15), "2nd auth backoff should be 15m");
        Assert(Providers.ComputeAgyCooldown(authQuota, 9) == TimeSpan.FromMinutes(30), "max backoff should cap at 30m");
        Assert(Providers.ComputeAgyCooldown(okQuota, 0) == TimeSpan.FromSeconds(60), "success cooldown should be 60s");
    });

    Check("runs agy detached without console (CONIN$ unavailable) and honors failure cooldown", () =>
    {
        var mockDir = Path.Combine(root, "agy-mock");
        Directory.CreateDirectory(mockDir);
        var counterFile = Path.Combine(mockDir, "calls.txt");
        var mockCmd = Path.Combine(mockDir, "agy.cmd");
        // Attempt CONIN$ check via cmd redirection (< CONIN$) and record invocation even after prior failure.
        File.WriteAllText(mockCmd,
            "@echo off\r\n" +
            $"echo call>>\"{counterFile}\"\r\n" +
            "echo AGY_AU=%AGY_CLI_DISABLE_AUTO_UPDATE%\r\n" +
            "(<CONIN$ (echo HAS_CONIN)) 2>nul || echo NO_CONIN\r\n" +
            "echo Error: authentication required. Run 'agy login' to log in. 1>&2\r\n" +
            "exit /b 1\r\n");

        var (outStr, errStr, exitCode) = Providers.RunAgyProcessDetached(mockCmd, TimeSpan.FromSeconds(15));
        Assert(exitCode == 1, $"Expected mock exit code 1, got {exitCode}");
        Assert(outStr.Contains("AGY_AU=true", StringComparison.Ordinal), $"Expected AGY_CLI_DISABLE_AUTO_UPDATE=true, got stdout=[{outStr}]");
        Assert(outStr.Contains("NO_CONIN", StringComparison.Ordinal), $"Expected detached child to lack CONIN$, got stdout=[{outStr}], stderr=[{errStr}]");
        Assert(errStr.Contains("authentication required", StringComparison.OrdinalIgnoreCase), $"Expected stderr prompt, got {errStr}");

        File.Delete(counterFile);
        Providers.ResetAgyForTests();
        var done = new ManualResetEventSlim(false);
        void OnUpdate() => done.Set();
        Providers.AgyUpdated += OnUpdate;
        try
        {
            var overrides = new Dictionary<string, string> { ["agy.bin"] = mockCmd };
            var first = Providers.Agi(overrides, DateTimeOffset.UtcNow);
            Assert(done.Wait(TimeSpan.FromSeconds(15)), "Initial Agy fetch did not finish in time");

            // Polling again within the 5-minute auth backoff must NOT launch another agy process.
            var afterFail = Providers.Agi(overrides, DateTimeOffset.UtcNow);
            Assert(!afterFail.Authenticated && !afterFail.AuthOk, "Expected unauthenticated status after auth failure");
            Thread.Sleep(250);
            var invocations = File.ReadAllLines(counterFile).Length;
            Assert(invocations == 1, $"Expected exactly 1 agy invocation during cooldown, saw {invocations}");

            // Transient non-auth error (e.g. network/CLI error) should preserve Authenticated and AuthOk
            // and must NOT be falsely marked as expired authorization.
            Providers.ResetAgyForTests();
            done.Reset();
            var mockNetCmd = Path.Combine(mockDir, "agy-net.cmd");
            File.WriteAllText(mockNetCmd, "@echo off\r\necho connect: network unreachable 1>&2\r\nexit /b 2\r\n");
            overrides["agy.bin"] = mockNetCmd;
            var netFirst = Providers.Agi(overrides, DateTimeOffset.UtcNow);
            Assert(done.Wait(TimeSpan.FromSeconds(15)), "Network fail fetch did not finish in time");
            var afterNet = Providers.Agi(overrides, DateTimeOffset.UtcNow);
            Assert(afterNet.Authenticated && afterNet.AuthOk, "Non-auth error must keep Authenticated and AuthOk true");
            Assert(afterNet.LimitsStale, "Expected LimitsStale true on fetch error");
            Assert(afterNet.Detail == "connect: network unreachable", $"Expected stderr in detail, got {afterNet.Detail}");
        }
        finally
        {
            Providers.AgyUpdated -= OnUpdate;
            Providers.ResetAgyForTests();
        }
    });

    Check("grok billing avoids synthetic 0% on Free tier without usage fields, keeps 0% on paid tiers", () =>
    {
        var now = DateTimeOffset.Parse("2026-12-16T22:36:00+00:00");
        using var authDoc = JsonDocument.Parse("""{"email":"user@example.com"}""");
        using var freeDoc = JsonDocument.Parse("""
            {"config":{"currentPeriod":{"type":"USAGE_PERIOD_TYPE_WEEKLY","end":"2026-12-17T00:00:00+00:00"},"onDemandCap":{"val":0},"onDemandUsed":{"val":0}},"subscription_tier":"Free"}
            """);
        var free = Providers.ParseGrokQuota(freeDoc.RootElement, authDoc.RootElement, null, now);
        Assert(free.QuotaUnavailable && free.Error is null && free.Limits.Count == 0,
            "Free tier without usage fields must not synthesize a 0% limit bar");
        Assert(free.SubscriptionTier == "Free" && free.Email == "user@example.com", "Expected Free tier and email");
        var detail = Providers.FormatGrokUnavailable(free, now);
        Assert(detail == "счётчик лимита недоступен · сброс через 1ч 24м", $"Unexpected detail: {detail}");

        using var paidDoc = JsonDocument.Parse("""
            {"config":{"currentPeriod":{"type":"USAGE_PERIOD_TYPE_WEEKLY","end":"2026-12-17T00:00:00+00:00"}},"subscription_tier":"SuperGrok"}
            """);
        var paid = Providers.ParseGrokQuota(paidDoc.RootElement, authDoc.RootElement, null, now);
        Assert(!paid.QuotaUnavailable && paid.Limits.Count == 1 && paid.Limits[0].UsedPercent == 0,
            "Paid tier with omitted 0.0 creditUsagePercent must still report 0%");

        using var freeWithPctDoc = JsonDocument.Parse("""
            {"config":{"creditUsagePercent":42.5,"currentPeriod":{"type":"USAGE_PERIOD_TYPE_WEEKLY","end":"2026-12-17T00:00:00+00:00"}},"subscription_tier":"Free"}
            """);
        var freeWithPct = Providers.ParseGrokQuota(freeWithPctDoc.RootElement, authDoc.RootElement, null, now);
        Assert(!freeWithPct.QuotaUnavailable && freeWithPct.Limits.Count == 1 && freeWithPct.Limits[0].UsedPercent == 42.5,
            "Free tier with explicit creditUsagePercent must render the real bar");

        using var onDemandDoc = JsonDocument.Parse("""
            {"config":{"creditUsagePercent":100,"onDemandCap":{"val":5000},"onDemandUsed":{"val":500},"currentPeriod":{"type":"USAGE_PERIOD_TYPE_WEEKLY","end":"2026-12-17T00:00:00+00:00"}},"subscription_tier":"SuperGrok"}
            """);
        var onDemand = Providers.ParseGrokQuota(onDemandDoc.RootElement, authDoc.RootElement, null, now);
        var od = onDemand.Limits.Single(l => l.Id == "on_demand");
        Assert(od.Title == "Доп. лимит ($45/$50)" && od.UsedPercent == 10.0, $"Unexpected on-demand title: {od.Title}");
    });

    Check("agy persists last limits in storage and keeps showing them when a later poll fails after restart", () =>
    {
        var storage = new MemoryStorage();
        var mockDir = Path.Combine(root, "agy-persist");
        Directory.CreateDirectory(mockDir);
        var okCmd = Path.Combine(mockDir, "agy-ok.cmd");
        var futureReset = DateTimeOffset.UtcNow.AddHours(3).ToString("O");
        File.WriteAllText(okCmd,
            "@echo off\r\n" +
            "echo {\"status\":\"SUCCESS\",\"command\":{\"data\":{\"groups\":[{\"name\":\"Gemini Models\",\"buckets\":[{\"id\":\"g5h\",\"window\":\"5h\",\"remaining_fraction\":0.6,\"reset_time\":\"" + futureReset + "\"}]}]}}}\r\n");

        Providers.ResetAgyForTests();
        Providers.UseStorage(storage);
        var done = new ManualResetEventSlim(false);
        void OnUpdate() => done.Set();
        Providers.AgyUpdated += OnUpdate;
        try
        {
            var overrides = new Dictionary<string, string> { ["agy.bin"] = okCmd };
            Providers.Agi(overrides, DateTimeOffset.UtcNow);
            Assert(done.Wait(TimeSpan.FromSeconds(15)), "Initial agy fetch did not finish in time");
            Assert(!string.IsNullOrWhiteSpace(storage.Get("cache.agy")), "Expected cache.agy to be persisted");

            // Simulate extension restart where in-memory cache is wiped and the next poll fails with Bad Gateway.
            Providers.ResetAgyForTests();
            Providers.UseStorage(storage);
            done.Reset();
            var failCmd = Path.Combine(mockDir, "agy-fail.cmd");
            File.WriteAllText(failCmd,
                "@echo off\r\n" +
                "echo {\"status\":\"ERROR\",\"response\":\"\",\"error\":\"Eligibility check failed: Bad Gateway\"}\r\n" +
                "exit /b 1\r\n");
            overrides["agy.bin"] = failCmd;

            var restored = Providers.Agi(overrides, DateTimeOffset.UtcNow);
            Assert(restored.Limits.Count == 1 && restored.Limits[0].UsedPercent == 40.0,
                "Expected restored limits immediately on restart");
            Assert(done.Wait(TimeSpan.FromSeconds(15)), "Failing agy fetch did not finish in time");

            var afterFail = Providers.Agi(overrides, DateTimeOffset.UtcNow);
            Assert(afterFail.Authenticated && afterFail.AuthOk, "Bad Gateway must keep Authenticated/AuthOk true");
            Assert(afterFail.Limits.Count == 1 && afterFail.Limits[0].UsedPercent == 40.0,
                $"Expected persisted limits to remain after failure, got count={afterFail.Limits.Count}");
            Assert(afterFail.Detail is not null && afterFail.Detail.Contains("Bad Gateway"),
                $"Expected actual error in detail, got: {afterFail.Detail}");
        }
        finally
        {
            Providers.AgyUpdated -= OnUpdate;
            Providers.ResetAgyForTests();
        }
    });

    Check("OpenRouter reports account credits separately from key spending", () =>
    {
        using var http = new System.Net.Http.HttpClient(new OpenRouterHandler());
        var result = Providers.FetchOpenRouterAsync(http, "fixture-key", DateTimeOffset.UtcNow).GetAwaiter().GetResult();
        Assert(result.AuthOk && result.Detail!.Contains("$7") && result.Detail.Contains("токен"), "Expected real credit balance and token availability detail");
        var limit = result.Limits.Single();
        Assert(limit.Used == 4 && limit.Limit == 10 && limit.UsedPercent == 40 && limit.Title.Contains("ключ"), "Key cap must be labeled separately from balance");
        Assert(!JsonSerializer.Serialize(result).Contains("fixture-key"), "Secret must not appear in status");
    });

    Check("OpenRouter shows exact free daily requests without changing paid limits", () =>
    {
        using var http = new System.Net.Http.HttpClient(new OpenRouterHandler("{\"data\":{\"usage\":4,\"limit\":10,\"free_model_daily_requests\":{\"used\":12,\"limit\":50,\"remaining\":38}}}"));
        var result = Providers.FetchOpenRouterAsync(http, "fixture-key", DateTimeOffset.UtcNow).GetAwaiter().GetResult();
        var free = result.Limits.Single(l => l.Id == "free_daily_requests");
        Assert(free.Used == 12 && free.Limit == 50 && free.UsedPercent == 24 && free.Title.Contains("12/50"), "Expected exact free request counts and percentage");
        Assert(result.Limits.Any(l => l.Id == "key_limit"), "Paid key limit remains independent");
    });
    Check("OpenRouter ignores missing or invalid free daily requests", () =>
    {
        foreach (var quota in new[] { "null", "{}", "{\"used\":-1,\"limit\":50,\"remaining\":51}", "{\"used\":12,\"limit\":50,\"remaining\":99}", "{\"used\":\"12\",\"limit\":50,\"remaining\":38}" })
        {
            using var http = new System.Net.Http.HttpClient(new OpenRouterHandler("{\"data\":{\"usage\":4,\"limit\":10,\"free_model_daily_requests\":" + quota + "}}"));
            var result = Providers.FetchOpenRouterAsync(http, "fixture-key", DateTimeOffset.UtcNow).GetAwaiter().GetResult();
            Assert(result.AuthOk && !result.Limits.Any(l => l.Id == "free_daily_requests"), "Invalid free quota must not fabricate counts or break auth");
        }
    });

    Check("OpenRouter handles unlimited keys and credits errors without inventing balance", () =>
    {
        using var http = new System.Net.Http.HttpClient(new OpenRouterHandler("{\"data\":{\"usage\":2,\"limit\":null}}", System.Net.HttpStatusCode.Forbidden));
        var result = Providers.FetchOpenRouterAsync(http, "fixture-key", DateTimeOffset.UtcNow).GetAwaiter().GetResult();
        Assert(result.AuthOk && result.Limits.Count == 0 && result.Detail!.Contains("Баланс недоступен"), "No credit balance or synthetic limit should be shown");
    });
    Check("OpenRouter rejects invalid key without leaking response or requesting credits", () =>
    {
        using var http = new System.Net.Http.HttpClient(new OpenRouterHandler("fixture-key", System.Net.HttpStatusCode.OK, System.Net.HttpStatusCode.Unauthorized));
        var result = Providers.FetchOpenRouterAsync(http, "fixture-key", DateTimeOffset.UtcNow).GetAwaiter().GetResult();
        Assert(!result.AuthOk && result.Limits.Count == 0 && !JsonSerializer.Serialize(result).Contains("fixture-key"), "Invalid credentials must be safely reported");
    });

    Check("OpenRouter shows small spending accurately and distinguishes free-tier credits", () =>
    {
        using var http = new System.Net.Http.HttpClient(new OpenRouterHandler("{\"data\":{\"usage\":0.00037024,\"limit\":5,\"is_free_tier\":true}}", creditsBody: "{\"data\":{\"total_credits\":0,\"total_usage\":0.001366384}}"));
        var result = Providers.FetchOpenRouterAsync(http, "fixture-key", DateTimeOffset.UtcNow).GetAwaiter().GetResult();
        Assert(result.Detail!.Contains("0.00037024"), "Small charges must not be rounded to zero");
        Assert(!result.Detail.Contains("Баланс кредитов: $-"), "Free-tier usage must not be presented as a negative balance");
    });
    Check("OpenRouter connection failures are not reported as expired credentials", () =>
    {
        using var http = new System.Net.Http.HttpClient(new OpenRouterHandler("{}", keyStatus: System.Net.HttpStatusCode.ServiceUnavailable));
        var result = Providers.FetchOpenRouterAsync(http, "fixture-key", DateTimeOffset.UtcNow).GetAwaiter().GetResult();
        Assert(result.Authenticated && result.AuthOk && result.LimitsStale, "An unavailable service must not imply expired credentials");
    });
    Check("OpenRouter missing configuration is not reported as an uninstalled CLI", () =>
    {
        var result = Providers.OpenRouter(null, DateTimeOffset.UtcNow);
        Assert(result.Installed && !result.Authenticated && result.Detail!.Contains("OPENROUTER_API_KEY"), "No CLI is required; report missing configuration");
    });
    Check("OpenRouter explains missing management key without changing inference status", () =>
    {
        using var http = new System.Net.Http.HttpClient(new OpenRouterHandler());
        var result = Providers.FetchOpenRouterAsync(http, "fixture-key", DateTimeOffset.UtcNow).GetAwaiter().GetResult();
        Assert(result.AuthOk && result.Detail!.Contains("OPENROUTER_MANAGEMENT_API_KEY"), "Expected separate management key guidance");
    });
    Check("OpenRouter analytics returns account tokens for UTC rolling 30 days", () =>
    {
        var now = DateTimeOffset.Parse("2026-12-31T12:34:56+03:00");
        using var http = new System.Net.Http.HttpClient(new AnalyticsHandler());
        var result = Providers.FetchOpenRouterAsync(http, "fixture-key", now, "management-fixture").GetAwaiter().GetResult();
        Assert(result.Detail!.Contains("6331") && result.Detail.Contains("4000") && result.Detail.Contains("2331") && result.Detail.Contains("UTC") && result.Detail.Contains("области доступа"), "Expected scoped token totals and UTC period");
        Assert(!JsonSerializer.Serialize(result).Contains("management-fixture"), "Management key leaked");
    });
    Check("OpenRouter rejects forbidden management key without exposing secrets", () =>
    {
        using var http = new System.Net.Http.HttpClient(new AnalyticsHandler(System.Net.HttpStatusCode.Forbidden, "management-fixture"));
        var result = Providers.FetchOpenRouterAsync(http, "fixture-key", DateTimeOffset.Parse("2026-12-31T09:34:56Z"), "management-fixture").GetAwaiter().GetResult();
        Assert(result.AuthOk && result.Detail!.Contains("Management API") && result.Detail.Contains("отклонён") && !JsonSerializer.Serialize(result).Contains("management-fixture"), "Rejected management key must not affect inference auth or leak response");
    });
    Check("OpenRouter refuses truncated analytics", () =>
    {
        using var http = new System.Net.Http.HttpClient(new AnalyticsHandler(body: "{\"data\":{\"data\":[{\"tokens_total\":\"6331\",\"tokens_prompt\":4000,\"tokens_completion\":2331}],\"metadata\":{\"truncated\":true}}}"));
        var result = Providers.FetchOpenRouterAsync(http, "fixture-key", DateTimeOffset.Parse("2026-12-31T09:34:56Z"), "management-fixture").GetAwaiter().GetResult();
        Assert(result.Detail!.Contains("усечена") && !result.Detail.Contains("6331"), "Truncated analytics must not report totals");
    });
    Check("OpenRouter refuses empty or malformed analytics rather than invent zero", () =>
    {
        foreach (var body in new[] { "{\"data\":{\"data\":[],\"metadata\":{\"truncated\":false}}}", "{\"data\":{\"data\":[{\"tokens_total\":0}],\"metadata\":{\"truncated\":false}}}", "{\"data\":{\"data\":[{\"tokens_total\":0,\"tokens_prompt\":0,\"tokens_completion\":0}]}}" })
        {
            using var http = new System.Net.Http.HttpClient(new AnalyticsHandler(body: body));
            var result = Providers.FetchOpenRouterAsync(http, "fixture-key", DateTimeOffset.Parse("2026-12-31T09:34:56Z"), "management-fixture").GetAwaiter().GetResult();
            Assert(result.Detail!.Contains("недоступна") && !result.Detail.Contains("всего 0"), "Incomplete analytics must be unavailable");
        }
    });
    Console.WriteLine($"Passed {checks} AI Limits checks.");
    return 0;
}
finally
{
    try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
}

void Check(string name, Action action) { action(); checks++; Console.WriteLine("PASS " + name); }
static void Assert(bool condition, string message) { if (!condition) throw new Exception(message); }

sealed class OpenRouterHandler : System.Net.Http.HttpMessageHandler
{
    readonly string _keyBody, _creditsBody;
    readonly System.Net.HttpStatusCode _creditsStatus, _keyStatus;
    public OpenRouterHandler(string keyBody = "{\"data\":{\"usage\":4,\"limit\":10}}", System.Net.HttpStatusCode creditsStatus = System.Net.HttpStatusCode.OK, System.Net.HttpStatusCode keyStatus = System.Net.HttpStatusCode.OK, string creditsBody = "{\"data\":{\"total_credits\":20,\"total_usage\":13}}")
        => (_keyBody, _creditsStatus, _keyStatus, _creditsBody) = (keyBody, creditsStatus, keyStatus, creditsBody);
    protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken token)
    {
        if (request.Headers.Authorization?.ToString() != "Bearer fixture-key") throw new Exception("Missing authorization");
        var isKey = request.RequestUri!.AbsolutePath == "/api/v1/auth/key";
        if (!isKey && request.RequestUri.AbsolutePath != "/api/v1/credits") throw new Exception("Unexpected endpoint");
        if (!isKey && _keyStatus != System.Net.HttpStatusCode.OK) throw new Exception("Credits called after auth failure");
        var body = isKey ? _keyBody : _creditsBody;
        return Task.FromResult(new System.Net.Http.HttpResponseMessage(isKey ? _keyStatus : _creditsStatus) { Content = new System.Net.Http.StringContent(body) });
    }
}

sealed class AnalyticsHandler : System.Net.Http.HttpMessageHandler
{
    readonly System.Net.HttpStatusCode _status;
    readonly string _body;
    public AnalyticsHandler(System.Net.HttpStatusCode status = System.Net.HttpStatusCode.OK, string? body = null)
    {
        _status = status;
        _body = body ?? "{\"data\":{\"data\":[{\"tokens_total\":\"6331\",\"tokens_prompt\":4000,\"tokens_completion\":\"2331\"}],\"metadata\":{\"truncated\":false}}}";
    }
    protected override async Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken token)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path == "/api/v1/analytics/query")
        {
            if (request.Method != System.Net.Http.HttpMethod.Post || request.Headers.Authorization?.ToString() != "Bearer management-fixture") throw new Exception("Bad analytics authorization or method");
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var body = doc.RootElement;
            if (body.GetProperty("dimensions").GetArrayLength() != 0 || body.GetProperty("metrics").GetArrayLength() != 3) throw new Exception("Bad analytics dimensions or metrics");
            var range = body.GetProperty("time_range");
            if (range.GetProperty("start").GetString() != "2026-12-01T09:34:56Z" || range.GetProperty("end").GetString() != "2026-12-31T09:34:56Z") throw new Exception("Analytics timestamps must be ISO UTC with Z and no fractional seconds");
            var start = DateTimeOffset.Parse(range.GetProperty("start").GetString()!);
            var end = DateTimeOffset.Parse(range.GetProperty("end").GetString()!);
            if (start.Offset != TimeSpan.Zero || end.Offset != TimeSpan.Zero || end - start != TimeSpan.FromDays(30) || end != DateTimeOffset.Parse("2026-12-31T09:34:56Z")) throw new Exception("Bad time range");
            return new(_status) { Content = new System.Net.Http.StringContent(_body) };
        }
        if (request.Headers.Authorization?.ToString() != "Bearer fixture-key") throw new Exception("Bad inference authorization");
        return new(System.Net.HttpStatusCode.OK) { Content = new System.Net.Http.StringContent(path.EndsWith("/key") ? "{\"data\":{\"usage\":4,\"limit\":10}}" : "{\"data\":{\"total_credits\":20,\"total_usage\":13}}") };
    }
}

sealed class MemoryStorage : IExtensionStorage
{
    private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
    public string? Get(string key) => _values.TryGetValue(key, out var val) ? val : null;
    public void Set(string key, string? value)
    {
        if (value is null) _values.Remove(key);
        else _values[key] = value;
    }
}
