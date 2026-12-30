using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Guard;

internal sealed record Reading(string Account, int Remaining, long Reset, bool Allowed)
{
    // An expired secondary window can invalidate an otherwise fresh primary snapshot.
    internal long EarliestReset { get; private init; } = Reset;

    public static Reading Parse(JsonElement result)
    {
        static JsonElement Field(JsonElement obj, string name)
        {
            if (obj.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Invalid quota object.");
            return obj.TryGetProperty(name, out var value) ? value : default;
        }
        static bool Missing(JsonElement value) =>
            value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null;
        static string Text(JsonElement value) =>
            value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
                ? value.GetString()! : throw new InvalidDataException("Missing quota identifier.");
        static bool Flag(JsonElement value) =>
            value.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? value.GetBoolean() : throw new InvalidDataException("Missing quota permission.");
        static long Number(JsonElement value, long min, long max) =>
            value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long n) && n >= min && n <= max
                ? n : throw new InvalidDataException("Invalid quota window.");

        var id = Text(Field(result, "accountId"));
        var allowed = Flag(Field(result, "ordinaryUsageAllowed"));
        var buckets = Field(result, "rateLimitsByLimitId");
        var bucket = Missing(buckets) ? Field(result, "rateLimits") : Field(buckets, "codex");
        var limitId = Field(bucket, "limitId");
        if ((!Missing(limitId) && Text(limitId) != "codex") || Text(Field(bucket, "planType")) != "pro")
            throw new InvalidDataException("Unexpected quota bucket or plan.");
        var spend = Field(bucket, "spendControlReached");
        if (!Missing(spend) && Flag(spend))
            allowed = false;
        var reached = Field(bucket, "rateLimitReachedType");
        if (!Missing(reached))
        {
            _ = Text(reached);
            allowed = false;
        }

        int remaining = 101;
        long reset = 0, earliest = long.MaxValue;
        foreach (string key in new[] { "primary", "secondary" })
        {
            var window = Field(bucket, key);
            if (Missing(window))
                continue;
            int left = 100 - (int)Number(Field(window, "usedPercent"), 0, 100);
            long end = Number(Field(window, "resetsAt"), 1, 253402300799L);
            var duration = Field(window, "windowDurationMins");
            if (!Missing(duration))
                _ = Number(duration, 1, long.MaxValue);
            earliest = Math.Min(earliest, end);
            // On a tie both windows must refresh, so retain the later reset.
            if (left < remaining || (left == remaining && end > reset))
                (remaining, reset) = (left, end);
        }
        if (reset == 0)
            throw new InvalidDataException("No Codex quota window.");
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)));
        return new Reading(hash, remaining, reset, allowed) { EarliestReset = earliest };
    }
}

internal sealed class Policy
{
    public string Account { get; set; } = "";
    public long HoldReset
    {
        get; set;
    }
    public long WarnReset
    {
        get; set;
    }
    public int Remaining { get; set; } = -1;
    public long Reset
    {
        get; set;
    }
    public long Checked
    {
        get; set;
    }
    public bool Locked
    {
        get; set;
    }

    public (bool warn, bool pause, bool resume) Apply(Reading sample, long now)
    {
        if (string.IsNullOrWhiteSpace(sample.Account) || (Account != "" && Account != sample.Account))
            throw new InvalidDataException("Codex account mismatch.");
        if (now <= 0 || now < Checked || sample.Reset <= now || sample.EarliestReset <= now ||
            sample.Reset > 253402300799L || sample.Remaining is < 0 or > 100)
            throw new InvalidDataException("Stale or invalid quota reading.");

        bool low = sample.Remaining <= 5;
        bool mustHold = low || !sample.Allowed;
        bool pause = !Locked && mustHold;
        bool earlyReset = sample.Reset - HoldReset > 300 && sample.Remaining >= 80;
        bool resume = Locked && !mustHold && HoldReset > 0 && (now >= HoldReset || earlyReset);
        bool warn = sample.Remaining <= 10 && (WarnReset <= now || sample.Reset - WarnReset > 300);
        if (warn)
            WarnReset = sample.Reset;
        if (pause)
        {
            Locked = true;
            HoldReset = sample.Reset;
        }
        else if (resume)
        {
            Locked = false;
            HoldReset = 0;
        }
        else if (Locked && low && now >= HoldReset)
        {
            // A reset happened but the replacement window is itself depleted.
            HoldReset = sample.Reset;
        }
        Account = sample.Account;
        Remaining = sample.Remaining;
        Reset = sample.Reset;
        Checked = now;
        return (warn, pause, resume);
    }

    public static void Test()
    {
        static void Check(bool condition, string name)
        {
            if (!condition)
                throw new InvalidOperationException("Quota check failed: " + name);
        }
        static void Reject(Action action, string name)
        {
            try
            {
                action();
            }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException("Quota check accepted " + name);
        }
        static Reading Parse(string json)
        {
            using var doc = JsonDocument.Parse(json);
            return Reading.Parse(doc.RootElement);
        }
        const string data = """
            {"accountId":"fixture-account","ordinaryUsageAllowed":true,"rateLimits":{},
             "rateLimitsByLimitId":{"codex":{"planType":"pro","limitId":"codex",
             "primary":{"usedPercent":23,"resetsAt":1500},
             "secondary":{"usedPercent":90,"resetsAt":2000},
             "spendControlReached":false,"rateLimitReachedType":null}}}
            """;
        var reading = Parse(data);
        Check(reading.Account.Length == 64 && reading.Remaining == 10 && reading.Reset == 2000 && reading.Allowed, "window selection");
        Check(!Parse(data.Replace("true", "false")).Allowed, "ordinary permission");
        Check(!Parse(data.Replace("false", "true")).Allowed, "spend control");
        Check(!Parse(data.Replace("null", "\"rate_limit_reached\"")).Allowed, "limit reached");
        foreach (var bad in new[] { data.Replace("true", "null"), data.Replace("90", "101"),
                 data.Replace("23", "-1"), data.Replace("1500", "null"), data.Replace("pro", "plus"),
                 data.Replace("fixture-account", " "), data.Replace("codex", "other"), "{}" })
            Reject(() => Parse(bad), "malformed response");

        var p = new Policy();
        Reject(() => p.Apply(reading, 1500), "expired secondary data");
        Check(p.Apply(reading, 1000) == (true, false, false), "warn at 10");
        Reading At(int left, long reset = 2000, bool allowed = true) => new(reading.Account, left, reset, allowed);
        Check(p.Apply(At(6), 1001) == (false, false, false), "one warning");
        Check(p.Apply(At(5), 1002) == (false, true, false), "pause at 5");
        p = JsonSerializer.Deserialize<Policy>(JsonSerializer.Serialize(p))!;
        Check(p.Locked && p.HoldReset == 2000 && p.WarnReset == 2000 && p.Checked == 1002 && p.Remaining == 5, "persisted lock");
        Reject(() => p.Apply(new Reading("other", 100, 4000, true), 1003), "different account");
        Reject(() => p.Apply(At(95, 4000), 999), "clock rollback");
        Reject(() => p.Apply(At(95), 2000), "expired sample");
        Check(!p.Apply(At(99), 1100).resume && !p.Apply(At(99, 2300), 1110).resume &&
              !p.Apply(At(12, 5000), 1120).resume && p.Locked, "no premature unlock");
        Check(!p.Apply(At(96, 5000, false), 2000).resume && p.Locked, "require permission");
        Check(p.Apply(At(96, 5000), 2001) == (false, false, true) && !p.Locked, "confirmed reset");
        Check(p.Apply(At(4, 5000), 2002) == (true, true, false), "jump over warning");
        Check(p.Apply(At(0, 5000), 2003) == (false, false, false), "hold once");
        Check(p.Apply(At(90, 5400), 2004).resume, "early reset");
        Check(p.Apply(At(95, 5400, false), 2005).pause && p.Locked, "disallowed at high balance");
        Check(!p.Apply(At(3, 8000), 5400).resume && p.HoldReset == 8000, "new low window");
    }
}
