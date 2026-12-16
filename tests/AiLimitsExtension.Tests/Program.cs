using System.IO;
using System.Text.Json;
using AiLimits;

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
