using System.Text.Json;
using System.Text.Json.Nodes;
using Guard;

namespace CodexQuotaGuard.Tests;

// All timestamps, account identifiers, and command lines are fixtures. The only
// native call under test is Windows argument parsing in Workers.Classify.
internal static class Program
{
    const long Now = 1_900_000_000;
    const long Reset = Now + 3600;
    const long Next = Reset + 604800;
    const string Account = "test-account-alpha";

    static int Main()
    {
        Action[] tests =
        [
            FirstReadingAtEveryPercentage,
            WarningSurvivesReboundAndRestart,
            DirectJumpToZeroAndReset,
            LockSurvivesRestartAndClockSkew,
            EarlyResetRequiresBothSignals,
            AnotherExhaustedWindowExtendsHold,
            AccountSwitchCannotReleaseHold,
            AccountAndCreditsStayOutOfState,
            ExplicitDenialsOverrideHealthyPercentages,
            NamedBucketOverridesLegacyAndAliases,
            LegacyFallbackRequiresAbsentMap,
            LimitingWindowControlsReset,
            ExpiredNonlimitingWindowInvalidatesSnapshot,
            MalformedSnapshotsAreRejected,
            DesktopAndCliCommands,
            ProbesAndMaintenanceCommandsAreExcluded
        ];
        int failed = 0;
        foreach (var test in tests)
        {
            try
            {
                test();
                Console.WriteLine($"PASS {test.Method.Name}");
            }
            catch (Exception error)
            {
                failed++;
                Console.Error.WriteLine($"FAIL {test.Method.Name}: {error}");
            }
        }
        Console.WriteLine($"{tests.Length - failed}/{tests.Length} tests passed.");
        return failed == 0 ? 0 : 1;
    }

    static void Equal<T>(T expected, T actual, string context)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"{context}: expected {expected}, got {actual}.");
    }

    static void Reject(Action run, string context)
    {
        try
        {
            run();
        }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException($"Accepted invalid input: {context}.");
    }

    static Policy Restart(Policy original) =>
        JsonSerializer.Deserialize<Policy>(JsonSerializer.Serialize(original))
        ?? throw new InvalidOperationException("Could not restore policy.");

    static Reading Sample(int left, long reset = Reset, bool allowed = true) =>
        new("fixture-key", left, reset, allowed);

    static JsonObject Window(int used, long end) =>
        new()
        {
            ["usedPercent"] = used,
            ["resetsAt"] = end
        };

    static JsonObject Bucket(int used, long end = Reset) => new()
    {
        ["limitId"] = "codex",
        ["planType"] = "pro",
        ["primary"] = Window(used, end),
        ["secondary"] = null
    };

    static JsonObject Snapshot(int used = 25, string account = Account) => new()
    {
        ["accountId"] = account,
        ["ordinaryUsageAllowed"] = true,
        ["rateLimits"] = Bucket(used)
    };

    static Reading Parse(JsonObject response) => Reading.Parse(JsonSerializer.SerializeToElement(response));

    static void FirstReadingAtEveryPercentage()
    {
        for (int remaining = 0; remaining <= 100; remaining++)
        {
            var policy = new Policy();
            var reading = Parse(Snapshot(100 - remaining));
            Equal(remaining, reading.Remaining, "percentage conversion");
            Equal((remaining <= 10, remaining <= 5, false), policy.Apply(reading, Now), $"{remaining}%");
            Equal(remaining <= 5, policy.Locked, $"lock at {remaining}%");
            Equal((false, false, false), policy.Apply(reading, Now + 1), "duplicate snapshot");
        }
    }

    static void WarningSurvivesReboundAndRestart()
    {
        var policy = new Policy();
        Equal(true, policy.Apply(Sample(10), Now).warn, "first low reading");
        policy = Restart(policy);
        policy.Apply(Sample(11), Now + 1);
        Equal(false, policy.Apply(Sample(9, Reset + 1), Now + 2).warn, "minor reset-time jitter");
        Equal((true, false, false), policy.Apply(Sample(9, Next), Reset), "warning in new window");
    }

    static void DirectJumpToZeroAndReset()
    {
        var policy = new Policy();
        policy.Apply(Sample(90), Now);
        Equal((true, true, false), policy.Apply(Sample(0), Now + 1), "jump past both thresholds");
        Equal((true, false, true), policy.Apply(Sample(6, Next), Reset), "resume into warning range");
        Equal((false, false, false), policy.Apply(Sample(6, Next), Reset + 1), "no second resume");
        Equal((false, true, false), policy.Apply(Sample(5, Next), Reset + 2), "second pause");
    }

    static void LockSurvivesRestartAndClockSkew()
    {
        var policy = new Policy();
        policy.Apply(Sample(4), Now);
        policy = Restart(policy);
        var state = JsonSerializer.Serialize(policy);
        Reject(() => policy.Apply(Sample(100, Next), Now - 1), "clock rollback");
        Reject(() => policy.Apply(Sample(100), Reset), "reset without new data");
        Equal(state, JsonSerializer.Serialize(policy), "rejected samples must be atomic");
        Equal(false, policy.Apply(Sample(100), Reset - 1).resume, "same window");
        Equal(false, policy.Apply(Sample(100, Next, allowed: false), Reset).resume, "permission withheld");
        policy = Restart(policy);
        Equal(true, policy.Apply(Sample(100, Next), Reset + 1).resume, "fresh confirmation");
    }

    static void EarlyResetRequiresBothSignals()
    {
        foreach (var (offset, left, resume) in new[] { (300, 100, false), (301, 79, false), (301, 80, true) })
        {
            var policy = new Policy();
            policy.Apply(Sample(5), Now);
            var action = policy.Apply(Sample(left, Reset + offset), Now + 10);
            Equal(resume, action.resume, $"reset moved {offset}s, {left}% left");
            Equal(!resume, policy.Locked, "lock follows decision");
        }
    }

    static void AnotherExhaustedWindowExtendsHold()
    {
        var policy = new Policy();
        policy.Apply(Sample(4), Now);
        Equal((true, false, false), policy.Apply(Sample(5, Next), Reset), "still exhausted");
        Equal(Next, policy.HoldReset, "hold until second reset");
        Equal(false, Restart(policy).Apply(Sample(75, Next), Reset + 1).resume, "no release after rebound");
    }

    static void AccountSwitchCannotReleaseHold()
    {
        var policy = new Policy();
        policy.Apply(Parse(Snapshot(96)), Now);
        policy = Restart(policy);
        var state = JsonSerializer.Serialize(policy);
        var other = Snapshot(0, "test-account-beta");
        other["rateLimits"] = Bucket(0, Next);
        Reject(() => policy.Apply(Parse(other), Reset), "another account after reset");
        Equal(state, JsonSerializer.Serialize(policy), "account switch must not alter lock");
        other["accountId"] = Account;
        Equal(true, policy.Apply(Parse(other), Reset + 1).resume, "same account after reset");
    }

    static void AccountAndCreditsStayOutOfState()
    {
        var response = Snapshot(100);
        response["rateLimits"]!["credits"] = new JsonObject
        {
            ["hasCredits"] = true,
            ["unlimited"] = true,
            ["balance"] = "12345.6789"
        };
        var policy = new Policy();
        Equal(true, policy.Apply(Parse(response), Now).pause, "credits do not count as allowance");
        var state = JsonSerializer.Serialize(policy);
        foreach (var value in new[] { Account, "credits", "12345.6789" })
            Equal(false, state.Contains(value, StringComparison.OrdinalIgnoreCase), "no sensitive data in state");
    }

    static void ExplicitDenialsOverrideHealthyPercentages()
    {
        foreach (var field in new[] { "ordinaryUsageAllowed", "spendControlReached", "rateLimitReachedType" })
        {
            var response = Snapshot(0);
            if (field == "ordinaryUsageAllowed")
                response[field] = false;
            else if (field == "spendControlReached")
                response["rateLimits"]![field] = true;
            else
                response["rateLimits"]![field] = "rate_limit_reached";
            var policy = new Policy();
            Equal((false, true, false), policy.Apply(Parse(response), Now), field);
            Equal(true, policy.Locked, "denial must latch");
        }
    }

    static void NamedBucketOverridesLegacyAndAliases()
    {
        var response = Snapshot(0);
        response["rateLimitsByLimitId"] = new JsonObject
        {
            ["codex_other"] = Bucket(100, Next),
            ["codex"] = Bucket(96)
        };
        var reading = Parse(response);
        Equal((4, Reset), (reading.Remaining, reading.Reset), "use exact bucket, not alias or legacy");
        response["rateLimitsByLimitId"]!["codex"]!["limitId"] = "codex_other";
        Reject(() => Parse(response), "mismatched bucket ID");
    }

    static void LegacyFallbackRequiresAbsentMap()
    {
        var response = Snapshot(88);
        Equal(12, Parse(response).Remaining, "legacy response");
        response["rateLimitsByLimitId"] = null;
        Equal(12, Parse(response).Remaining, "null bucket map");
        response["rateLimitsByLimitId"] = new JsonObject { ["codex_other"] = Bucket(10) };
        Reject(() => Parse(response), "missing Codex bucket in populated map");
        response["rateLimitsByLimitId"]!["codex"] = null;
        Reject(() => Parse(response), "null Codex bucket in populated map");
    }

    static void LimitingWindowControlsReset()
    {
        var response = Snapshot(95);
        var bucket = response["rateLimits"]!;
        bucket["secondary"] = Window(80, Next);
        Equal(Reset, Parse(response).Reset, "lower primary");
        bucket["secondary"] = Window(95, Next);
        Equal(Next, Parse(response).Reset, "later reset wins tie");
        bucket["primary"] = Window(95, Next);
        bucket["secondary"] = Window(95, Reset);
        Equal(Next, Parse(response).Reset, "tie independent of order");
        bucket["primary"] = null;
        Equal(Reset, Parse(response).Reset, "secondary only");
    }

    static void ExpiredNonlimitingWindowInvalidatesSnapshot()
    {
        var response = Snapshot(35);
        response["rateLimits"]!["secondary"] = Window(0, Now);
        var reading = Parse(response);
        Equal(Reset, reading.Reset, "primary still has time left");
        var policy = new Policy();
        Reject(() => policy.Apply(reading, Now), "nonlimiting window already expired");
        Equal("", policy.Account, "invalid first reading cannot pin an account");
    }

    static void MalformedSnapshotsAreRejected()
    {
        foreach (var field in new[] { "ordinaryUsageAllowed", "accountId", "rateLimits" })
        {
            var response = Snapshot();
            response.Remove(field);
            Reject(() => Parse(response), $"missing {field}");
        }
        var invalid = new (string field, string json)[]
        {
            ("usedPercent", "90.5"), ("usedPercent", "\"90\""), ("usedPercent", "null"),
            ("resetsAt", "1900000000000"), ("resetsAt", "-1"), ("windowDurationMins", "0")
        };
        foreach (var (field, json) in invalid)
        {
            var response = Snapshot();
            response["rateLimits"]!["primary"]![field] = JsonNode.Parse(json);
            Reject(() => Parse(response), $"{field}={json}");
        }
        var empty = Snapshot();
        empty["rateLimits"]!["primary"] = null;
        Reject(() => Parse(empty), "no windows");
    }

    static void DesktopAndCliCommands()
    {
        string[] desktop =
        [
            @"codex.exe app-server --mcp-launch-cwd ""C:\Demo Projects""",
            @"codex.exe --config ""key=some value"" app-server --plugin-mcp-launch-cwd C:\Test",
            @"""C:\Program Files\Demo\CODEX.EXE"" app-server --analytics-default-enabled"
        ];
        foreach (var command in desktop)
            Equal("desktop", Workers.Classify(command), command);
        string[] cli =
        [
            "codex", "codex.exe e resume --last", "codex.exe --model=demo review",
            "codex.exe --no-alt-screen --profile app-server fork",
            @"codex.exe -C ""C:\Two Words"" -m review resume --last",
            "codex.exe --enable demo --strict-config exec --json",
            "codex.exe --search \"review these changes\""
        ];
        foreach (var command in cli)
            Equal("cli", Workers.Classify(command), command);
    }

    static void ProbesAndMaintenanceCommandsAreExcluded()
    {
        string[] excluded =
        [
            "codex.exe app-server --stdio", "codex.exe app-server --listen stdio://",
            "codex.exe app-server proxy", "codex.exe app-server daemon version",
            "codex.exe app-server generate-json-schema --out folder",
            "codex.exe --profile exec login status", "codex.exe --disable demo mcp list",
            "codex.exe -c key=exec exec-server", "codex.exe --version",
            "codex.exe doctor", "codex.exe --help", "codex.exe debug app-server",
            "codex.exe sandbox windows exec", "codex-helper.exe exec",
            "other.exe app-server --analytics-default-enabled"
        ];
        foreach (var command in excluded)
            Equal("", Workers.Classify(command), command);
    }
}
