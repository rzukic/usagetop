using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AiUsage.Data;
using AiUsage.Net;
using static AiUsage.Providers.ProviderHelpers;

namespace AiUsage.Providers;

/// <summary>
/// Mistral has no documented usage API, but its own billing routes -- the ones the
/// mistral-vibe CLI and OpenUsage read -- accept a normal API key:
///
///   GET /v1/billing/budget        api_budget + vibe_budget: percent, cap, reset
///   GET /v1/billing/subscription  plan name
///
/// Undocumented but first-party, so no browser session or console scraping is
/// involved. Both return 401 without a key, which is how we know they exist.
/// Tokens are the exception: only the website's own usage page is told those.
/// </summary>
/// <summary>What the Vibe plan took of one model on one day, at Mistral's own prices.</summary>
public sealed record MistralWork(DateOnly Day, string Model, long Input, long Cached, long Output, double Money);

public sealed record MistralMonth(string Currency, IReadOnlyList<MistralWork> Work);

public sealed class MistralProvider : IUsageProvider
{
    public ProviderId Id => ProviderId.Mistral;

    private const string Base = "https://api.mistral.ai";

    public async Task<ProviderUsage> FetchAsync(
        Credentials credentials,
        CancellationToken cancellation = default)
    {
        var token = credentials.Token(Id);
        if (token == null) return NotConfigured(Id, "No key");

        var headers = new Dictionary<string, string>
        {
            ["Authorization"] = $"Bearer {token}",
            ["Accept"] = "application/json",
        };

        HttpResponse response;
        try
        {
            response = await Http.GetAsync($"{Base}/v1/billing/budget", headers, cancellation);
        }
        catch (Exception exception)
        {
            return NetworkError(Id, exception);
        }

        if (response.Code != 200) return ManualFallback(credentials, HttpError(Id, response.Code));

        using var document = Parse(response.Body);
        if (document == null)
        {
            return new ProviderUsage { Id = Id, State = UsageState.Error, Message = "Unexpected response" };
        }

        var windows = Budgets(document.RootElement);
        if (windows.Count == 0)
        {
            return ManualFallback(
                credentials,
                new ProviderUsage { Id = Id, State = UsageState.Error, Message = "No budget in response" });
        }

        return new ProviderUsage
        {
            Id = Id,
            State = UsageState.Ok,
            Windows = windows,
            Plan = await PlanNameAsync(headers, cancellation),
        };
    }

    /// <summary>
    /// The two budgets the billing route reports. The API credit is a separate
    /// pool that coding workflows cannot spend, so it stays on the card but out of
    /// the combined figure; the Vibe allowance is what the subscription gives you.
    /// </summary>
    internal static List<UsageWindow> Budgets(JsonElement root)
    {
        var windows = new List<UsageWindow>();
        if (Object(root, "api_budget") is { } api) windows.Add(Window("API", api, false));
        if (Object(root, "vibe_budget") is { } vibe) windows.Add(Window("Vibe", vibe, true));
        return windows;
    }

    private static UsageWindow Window(string label, JsonElement json, bool countsTowardCombined)
    {
        var usedPercent = (float)Math.Clamp(Number(json, "usage_percentage", 0.0), 0.0, 100.0);
        var cap = Number(json, "initial_budget", 0.0);
        var currency = Text(json, "currency");
        if (string.IsNullOrWhiteSpace(currency) || currency == "null") currency = null;

        var left = cap * (100.0 - usedPercent) / 100.0;

        var detail = cap > 0.0
            ? string.Format(
                CultureInfo.InvariantCulture,
                "{0}{1:0.00} of {0}{2:0.00} left",
                Symbol(currency),
                left,
                cap)
            : null;

        return new UsageWindow(
            label,
            100f - usedPercent,
            ParseInstant(Text(json, "reset_at")),
            detail,
            countsTowardCombined,
            cap > 0.0 ? cap : null,
            currency);
    }

    // Its own client: a session must not follow a redirect to another host, nor mix with other cookies.
    private static readonly HttpClient Web = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = System.Net.DecompressionMethods.All,
    }) { Timeout = TimeSpan.FromSeconds(30) };

    /// <summary>
    /// A month as the website's own usage page gets it. Null without a session or
    /// when the site no longer takes it: it answers with its sign-in page then.
    /// </summary>
    public static async Task<MistralMonth?> MonthAsync(Credentials credentials, int year, int month, CancellationToken cancellation = default)
    {
        try
        {
            return await SiteAsync(credentials, $"api/billing/v2/usage?month={month}&year={year}", cancellation) is { } body ? ParseMonth(body) : null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellation.IsCancellationRequested)
        {
            return null;
        }
    }

    private static async Task<string?> SiteAsync(Credentials credentials, string path, CancellationToken cancellation)
    {
        if (SessionCookie(credentials.MistralWeb()) is not { } cookie) return null;
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://admin.mistral.ai/" + path);
        request.Headers.TryAddWithoutValidation("Cookie", cookie);
        request.Headers.TryAddWithoutValidation("Accept", "*/*");
        request.Headers.TryAddWithoutValidation("Referer", "https://admin.mistral.ai/organization/usage");
        request.Headers.TryAddWithoutValidation("User-Agent", "ai-usage/1.0");
        using var response = await Web.SendAsync(request, cancellation);
        return (int)response.StatusCode == 200 ? await response.Content.ReadAsStringAsync(cancellation) : null;
    }

    /// <summary>What the plan really costs a month in euros, taxes and discounts in, by its last invoice. Null when the site does not say.</summary>
    public static async Task<double?> PaidAsync(Credentials credentials, CancellationToken cancellation = default)
    {
        try
        {
            return await SiteAsync(credentials, "api/billing/invoices", cancellation) is { } invoices
                && await SiteAsync(credentials, "subscription", cancellation) is { } page ? ParsePaid(invoices, page) : null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellation.IsCancellationRequested)
        {
            return null;
        }
    }

    internal static double? ParsePaid(string invoices, string page)
    {
        // The page carries its data as text inside a script, quotes escaped.
        var months = Regex.Match(page.Replace("\\\"", "\""), "\"type\":\"CHAT\",\"subscription\":\\{[^{}]*?\"periodicity\":\"(ANNUAL|MONTHLY)\"").Groups[1].Value switch
        {
            "ANNUAL" => 12, "MONTHLY" => 1, _ => 0,
        };
        using var document = Parse(invoices);
        if (months == 0 || document == null || Array(document.RootElement, "invoices") is not { } list) return null;

        var last = list.EnumerateArray()
            .Where(invoice => Text(invoice, "invoice_type") == "subscription" && Text(invoice, "payment_status") == "succeeded"
                && Text(invoice, "currency") == "EUR" && Integer(invoice, "total_amount_cents") > 0)
            .OrderBy(invoice => Text(invoice, "issuing_date"), StringComparer.Ordinal).LastOrDefault();
        return last.ValueKind == JsonValueKind.Object ? Math.Round(Integer(last, "total_amount_cents") / 100.0 / months, 2) : null;
    }

    /// <summary>The session out of whatever was pasted: "ory_session_x=y", or a whole Cookie header.</summary>
    public static string? SessionCookie(string? pasted)
    {
        var parts = (pasted ?? "").Split([';', '\n', '\r'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase) ? part[7..].Trim() : part)
            .Where(part => part.StartsWith("ory_session_", StringComparison.Ordinal) && part.Contains('=')).ToList();
        return parts.Count > 0 ? string.Join("; ", parts) : null;
    }

    /// <summary>Only what the Vibe plan paid for: the API's credit and the chat are budgets of their own.</summary>
    internal static MistralMonth? ParseMonth(string body)
    {
        using var document = Parse(body);
        if (document == null || Text(document.RootElement, "currency") is not { Length: > 0 } currency) return null;
        var root = document.RootElement;

        static string Named(JsonElement json, params string[] names) => string.Join('|', names.Select(name => Text(json, name) ?? ""));
        var exact = new Dictionary<string, double>();
        if (Array(root, "prices") is { } prices)
        {
            foreach (var price in prices.EnumerateArray())
            {
                if (double.TryParse(Text(price, "price"), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value))
                {
                    exact[Named(price, "event_type", "billing_metric", "billing_group", "api_zone", "service_tier")] = value;
                }
            }
        }

        var days = new Dictionary<(DateOnly, string), (long Input, long Cached, long Output, double Money)>();
        if (Object(root, "vibe_code") is { } vibe && Object(vibe, "completion") is { } completion && Object(completion, "models") is { } models)
        {
            foreach (var model in models.EnumerateObject())
            {
                foreach (var group in new[] { "input", "cached", "output" })
                {
                    if (Array(model.Value, group) is not { } entries) continue;
                    foreach (var entry in entries.EnumerateArray())
                    {
                        if (Text(entry, "timestamp") is not { Length: >= 10 } at
                            || !DateOnly.TryParseExact(at[..10], "yyyy-MM-dd", out var day)) continue;
                        var tokens = Math.Max(0, Integer(entry, "value"));
                        var name = Text(entry, "billing_metric") is { Length: > 0 } metric ? metric : model.Name.Split("::")[^1];
                        var sum = days.GetValueOrDefault((day, name));
                        var money = sum.Money + tokens * exact.GetValueOrDefault(Named(entry, "event_type", "billing_metric", "billing_group", "api_zone", "service_tier"));
                        days[(day, name)] = group switch
                        {
                            "input" => (sum.Input + tokens, sum.Cached, sum.Output, money),
                            "cached" => (sum.Input, sum.Cached + tokens, sum.Output, money),
                            _ => (sum.Input, sum.Cached, sum.Output + tokens, money),
                        };
                    }
                }
            }
        }

        return new MistralMonth(currency, days
            .Select(pair => new MistralWork(pair.Key.Item1, pair.Key.Item2, pair.Value.Input, pair.Value.Cached, pair.Value.Output, pair.Value.Money))
            .Where(work => work.Input + work.Cached + work.Output > 0).ToList());
    }

    private static async Task<string?> PlanNameAsync(
        IReadOnlyDictionary<string, string> headers,
        CancellationToken cancellation)
    {
        try
        {
            var response = await Http.GetAsync($"{Base}/v1/billing/subscription", headers, cancellation);
            if (response.Code != 200) return null;

            using var document = Parse(response.Body);
            if (document == null) return null;

            var name = Text(document.RootElement, "plan_name");
            return string.IsNullOrWhiteSpace(name) ? null : PrettyPlan(name);
        }
        catch
        {
            return null;
        }
    }

    private static string PrettyPlan(string raw) => raw.ToUpperInvariant() switch
    {
        "EDU" => "Education",
        "FREE" => "Free",
        "INDIVIDUAL" => "Pro",
        "TEAM" => "Team",
        _ => char.ToUpperInvariant(raw[0]) + raw[1..],
    };

    /// <summary>Manual budget/spend, kept for keys that lack billing scope.</summary>
    private static ProviderUsage ManualFallback(Credentials credentials, ProviderUsage failure)
    {
        var budget = credentials.MistralBudget();
        if (budget == null) return failure;

        var spent = credentials.MistralSpent() ?? 0.0;
        var used = (float)Math.Clamp(spent / budget.Value * 100.0, 0.0, 100.0);

        return new ProviderUsage
        {
            Id = ProviderId.Mistral,
            State = UsageState.Ok,
            Windows =
            [
                new UsageWindow(
                    "month",
                    100f - used,
                    Detail: string.Format(
                        CultureInfo.InvariantCulture,
                        "€{0:0.00} of €{1:0.00} left",
                        budget.Value - spent,
                        budget.Value)),
            ],
            Message = failure.Message,
        };
    }

    private static string Symbol(string? currency) => currency?.ToUpperInvariant() switch
    {
        "EUR" => "€",
        "USD" => "$",
        "GBP" => "£",
        _ => "",
    };
}
