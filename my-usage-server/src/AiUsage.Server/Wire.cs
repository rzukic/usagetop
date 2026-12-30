using System.Text.Json.Nodes;
using AiUsage.Data;

namespace AiUsage.Server;

/// <summary>
/// The JSON the apps are sent. It is deliberately the shape the Android app
/// already stores: a snapshot exactly as its own cache encodes one, and every
/// series as `[[millis, percent], ...]` under the key `provider|window`. A client
/// can put a response straight where its own fetch would have put it.
/// </summary>
public static class Wire
{
    public static JsonObject Snapshot(Snapshot snapshot)
    {
        var usages = new JsonArray();
        foreach (var usage in snapshot.Usages)
        {
            var windows = new JsonArray();
            foreach (var window in usage.Windows)
            {
                windows.Add(new JsonObject
                {
                    ["label"] = window.Label,
                    ["remainingPercent"] = window.RemainingPercent is { } percent ? Math.Round(percent, 2) : null,
                    ["resetAt"] = Instant(window.ResetAt),
                    ["detail"] = window.Detail,
                    ["countsTowardCombined"] = window.CountsTowardCombined,
                });
            }

            usages.Add(new JsonObject
            {
                ["id"] = ProviderCatalog.Of(usage.Id).Key,
                // "claude" or "claude-2"; series are filed under this, not under id.
                ["account"] = usage.AccountKey,
                ["accountName"] = usage.AccountName,
                ["state"] = State(usage.State),
                ["message"] = usage.Message,
                ["plan"] = usage.Plan,
                ["fetchedAt"] = Instant(usage.FetchedAt),
                ["stale"] = usage.Stale,
                ["transient"] = usage.Transient,
                ["windows"] = windows,
            });
        }

        var combined = CombinedUsage.Of(snapshot);
        return new JsonObject
        {
            ["fetchedAt"] = Instant(snapshot.FetchedAt),
            ["combinedPercent"] = combined.Percent is { } level ? Math.Round(level, 2) : null,
            ["combinedProviders"] = combined.Providers,
            ["usages"] = usages,
        };
    }

    /// <summary>
    /// Every plan with what went, per cycle and per day, and what each cycle gave.
    /// Money is at API prices, always in dollars.
    /// </summary>
    public static JsonObject Spend(
        IReadOnlyList<SpendAccount> accounts,
        DateTimeOffset now)
    {
        static JsonNode? Round(double? value) => value is { } number ? Math.Round(number, 2) : null;
        static JsonArray Spans(IEnumerable<(DateTimeOffset From, DateTimeOffset To)> spans) => new(spans
            .Select(span => (JsonNode)new JsonArray(span.From.ToUnixTimeMilliseconds(), span.To.ToUnixTimeMilliseconds())).ToArray());

        var list = new JsonArray();
        foreach (var account in accounts)
        {
            var days = new JsonObject();
            foreach (var (day, spent) in account.Days.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                days[day] = new JsonArray(Round(spent.Money), Math.Round(spent.Tokens), Round(spent.MoneyGuess), Math.Round(spent.TokensGuess));
            }

            list.Add(new JsonObject
            {
                ["key"] = account.Key,
                ["provider"] = account.Provider,
                ["name"] = account.Name,
                ["plan"] = account.Plan,
                ["active"] = account.Active,
                ["plans"] = new JsonArray(account.Plans.Select(plan => (JsonNode)new JsonObject
                {
                    ["since"] = plan.Since.ToUnixTimeMilliseconds(), ["name"] = plan.Name, ["monthly"] = plan.Monthly,
                    ["currency"] = plan.Currency, ["monthlyUsd"] = Round(plan.MonthlyUsd), ["listed"] = plan.Listed,
                }).ToArray()),
                ["full"] = account.Full is { } full
                    ? new JsonObject
                    {
                        ["money"] = Round(full.Money), ["tokens"] = Round(full.Tokens), ["month"] = full.Month,
                        ["models"] = new JsonArray(full.Models.Select(model => (JsonNode)model).ToArray()), ["factor"] = full.Factor,
                    }
                    : null,
                ["first"] = account.First?.ToUnixTimeMilliseconds(),
                ["last"] = account.Last?.ToUnixTimeMilliseconds(),
                ["periods"] = new JsonArray(account.Periods.Select(period => (JsonNode)new JsonObject
                {
                    ["start"] = period.Start.ToUnixTimeMilliseconds(),
                    ["end"] = period.End.ToUnixTimeMilliseconds(),
                    ["due"] = period.Due.ToUnixTimeMilliseconds(),
                    ["open"] = period.Open,
                    ["used"] = Round(period.Used),
                    ["room"] = Round(period.Room),
                    ["given"] = Round(period.Given),
                    ["share"] = Round(period.Share),
                    ["moneyMax"] = Round(period.MoneyMax),
                    ["tokensMax"] = Round(period.TokensMax),
                    ["plan"] = period.Plan,
                    ["size"] = Round(period.Size),
                    ["money"] = Round(period.Money),
                    ["moneyGuess"] = Round(period.MoneyGuess),
                    ["tokens"] = Round(period.Tokens),
                    ["tokensGuess"] = Round(period.TokensGuess),
                }).ToArray()),
                ["days"] = days,
                ["models"] = new JsonObject(account.Models.Select(model => KeyValuePair.Create(model.Key, (JsonNode?)new JsonObject(model.Value
                    .Select(day => KeyValuePair.Create(day.Key, (JsonNode?)new JsonArray(Round(day.Value.Money), Math.Round(day.Value.Tokens)))))))),
                ["stops"] = Spans(account.Stops),
                ["gaps"] = Spans(account.Gaps),
            });
        }

        return new JsonObject
        {
            ["now"] = now.ToUnixTimeMilliseconds(),
            ["accounts"] = list,
        };
    }

    public static JsonArray Series(IEnumerable<UsagePoint> points)
    {
        var array = new JsonArray();
        foreach (var point in points)
        {
            array.Add(new JsonArray(point.At.ToUnixTimeMilliseconds(), Math.Round(point.Percent, 2)));
        }
        return array;
    }

    /// <summary>The Android enum's own spelling, so its codec reads the value as is.</summary>
    private static string State(UsageState state) => state switch
    {
        UsageState.Ok => "OK",
        UsageState.NotConfigured => "NOT_CONFIGURED",
        _ => "ERROR",
    };

    private static string? Instant(DateTimeOffset? at) =>
        at?.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");

    /// <summary>
    /// Cuts a series down to roughly <paramref name="max"/> points for a chart.
    /// Each slice of time keeps its lowest and its highest reading rather than an
    /// average: a drawdown is a sawtooth, and averaging turns the vertical edge
    /// of a refill into a ramp and shaves the bottom off every trough.
    /// </summary>
    public static IReadOnlyList<UsagePoint> Downsample(IReadOnlyList<UsagePoint> points, int max)
    {
        if (max < 4 || points.Count <= max) return points;

        var first = points[0].At;
        var span = (points[^1].At - first).TotalMilliseconds;
        if (span <= 0) return [points[^1]];

        var buckets = max / 2;
        var kept = new List<UsagePoint>(max);

        var start = 0;
        for (var bucket = 0; bucket < buckets && start < points.Count; bucket++)
        {
            var edge = first.AddMilliseconds(span * (bucket + 1) / buckets);
            var end = start;
            while (end < points.Count && (points[end].At < edge || bucket == buckets - 1)) end++;
            if (end == start) continue;

            var low = start;
            var high = start;
            for (var i = start + 1; i < end; i++)
            {
                if (points[i].Percent < points[low].Percent) low = i;
                if (points[i].Percent > points[high].Percent) high = i;
            }

            // In the order they happened, so the line still runs left to right.
            kept.Add(points[Math.Min(low, high)]);
            if (low != high) kept.Add(points[Math.Max(low, high)]);

            start = end;
        }

        // The newest reading is the one the chart ends on; it is never dropped.
        if (kept[^1].At != points[^1].At) kept.Add(points[^1]);
        return kept;
    }
}
