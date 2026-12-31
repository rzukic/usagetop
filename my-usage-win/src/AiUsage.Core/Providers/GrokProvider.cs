using System.Text.Json;
using AiUsage.Data;
using AiUsage.Net;
using static AiUsage.Providers.ProviderHelpers;

namespace AiUsage.Providers;

/// <summary>
/// Grok's credits, read from the endpoint the Grok CLI's own `/usage` asks. The
/// Grok app, Grok Build and Grok Bot spend one allowance, a weekly one on the
/// plans seen so far, whether it came with SuperGrok or with X Premium.
/// </summary>
public sealed class GrokProvider(string origin = "https://cli-chat-proxy.grok.com") : IUsageProvider
{
    public ProviderId Id => ProviderId.Grok;

    public async Task<ProviderUsage> FetchAsync(
        Credentials credentials,
        CancellationToken cancellation = default)
    {
        var token = credentials.Token(Id);
        if (token == null) return NotConfigured(Id, "Not signed in");

        var headers = new Dictionary<string, string>
        {
            ["Authorization"] = $"Bearer {token}",
            ["x-xai-token-auth"] = "xai-grok-cli",
            ["Accept"] = "application/json",
        };

        HttpResponse response;
        try
        {
            response = await Http.GetAsync($"{origin}/v1/billing?format=credits", headers, cancellation);
        }
        catch (Exception exception)
        {
            return NetworkError(Id, exception);
        }
        if (response.Code != 200) return HttpError(Id, response.Code);

        using var document = Parse(response.Body);
        if (document == null || Object(document.RootElement, "config") is not { } config)
        {
            return new ProviderUsage { Id = Id, State = UsageState.Error, Message = "Unexpected response" };
        }

        if (Window(config, DateTimeOffset.UtcNow) is not { } window)
        {
            // Not a refusal: the last reading stands in until there is a figure.
            return new ProviderUsage
            {
                Id = Id,
                State = UsageState.Error,
                Message = "No usage reported",
                Transient = true,
            };
        }

        return new ProviderUsage
        {
            Id = Id,
            State = UsageState.Ok,
            Windows = [window],
            Plan = await PlanAsync(headers, cancellation),
        };
    }

    /// <summary>
    /// The allowance, or null when the answer does not say how much of it went.
    ///
    /// `creditUsagePercent` is missing while nothing has been used, as protobuf's
    /// JSON leaves zeros out. xAI does not document that, so a missing figure only
    /// counts as zero inside a period that is running now; anywhere else it is
    /// unknown, and a full allowance would be made up. One that is there but is
    /// not a number is unknown too.
    /// </summary>
    internal static UsageWindow? Window(JsonElement config, DateTimeOffset now)
    {
        var period = Object(config, "currentPeriod");
        var start = period is { } from ? ParseInstant(Text(from, "start")) : null;
        var end = period is { } to ? ParseInstant(Text(to, "end")) : null;

        var used = Number(config, "creditUsagePercent");
        if (!double.IsFinite(used))
        {
            var missing = !config.TryGetProperty("creditUsagePercent", out var value)
                || value.ValueKind == JsonValueKind.Null;
            if (!missing || !(start <= now && now < end)) return null;
            used = 0.0;
        }

        var type = period is { } its ? Text(its, "type") : null;
        return new UsageWindow(
            type?.Contains("MONTHLY", StringComparison.OrdinalIgnoreCase) == true ? "Monthly" : "Weekly",
            (float)Math.Clamp(100.0 - used, 0.0, 100.0),
            end ?? ParseInstant(Text(config, "billingPeriodEnd")));
    }

    /// <summary>
    /// The plan as xAI names it, which is "SuperGrok" for X Premium as well. It
    /// decorates the card, so not getting it is no reason to lose the reading.
    /// </summary>
    private async Task<string?> PlanAsync(IReadOnlyDictionary<string, string> headers, CancellationToken cancellation)
    {
        try
        {
            var response = await Http.GetAsync($"{origin}/v1/settings", headers, cancellation);
            if (response.Code != 200) return null;
            using var document = Parse(response.Body);
            return document != null && Text(document.RootElement, "subscription_tier_display")?.Trim() is { Length: > 0 } name
                ? name
                : null;
        }
        catch
        {
            return null;
        }
    }
}
