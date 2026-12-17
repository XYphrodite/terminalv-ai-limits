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

    Console.WriteLine($"Passed {checks} AI Limits checks.");
    return 0;
}
finally
{
    try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
}

void Check(string name, Action action) { action(); checks++; Console.WriteLine("PASS " + name); }
static void Assert(bool condition, string message) { if (!condition) throw new Exception(message); }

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
