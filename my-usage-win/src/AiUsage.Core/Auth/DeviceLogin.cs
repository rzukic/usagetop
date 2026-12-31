using System.Text.Json;
using AiUsage.Data;
using AiUsage.Net;

namespace AiUsage.Auth;

/// <summary>
/// Device-authorization sign-in, the flow the Muse Code and Grok CLIs use: the app
/// asks the provider for a short code, the browser approves it, and the app polls
/// until a token appears.
///
/// Nothing is caught on a socket here, so this is separate from <see cref="OAuthFlow"/>
/// -- there is no redirect URI and no PKCE. Muse's token is the same long-lived one
/// its CLI stores, so there is nothing to refresh; Grok's lasts six hours and is
/// renewed by <see cref="TokenRefresher"/>.
/// </summary>
public static class DeviceLogin
{
    /// <summary>Where a provider hands out device codes, and to which client.</summary>
    public sealed record Client(
        ProviderId ProviderId,
        string Company,
        string StartUrl,
        string TokenUrl,
        string ClientId,
        string? Scopes = null);

    /// <summary>The Muse Code CLI's own public client.</summary>
    public static readonly Client Muse = new(
        ProviderId.Muse,
        "Meta",
        "https://auth.meta.com/oidc/device/authorization/",
        "https://auth.meta.com/oidc/device/token/",
        "1031625952748946");

    public static readonly Client Grok = new(
        ProviderId.Grok,
        "xAI",
        "https://auth.x.ai/oauth2/device/code",
        OAuthConfig.Grok.TokenUrl,
        OAuthConfig.Grok.ClientId,
        OAuthConfig.Grok.Scopes);

    /// <summary>The provider's device sign-in, or null when it has none.</summary>
    public static Client? ForProvider(ProviderId id) => id switch
    {
        ProviderId.Muse => Muse,
        ProviderId.Grok => Grok,
        _ => null,
    };

    private const string GrantType = "urn:ietf:params:oauth:grant-type:device_code";

    private static readonly Dictionary<string, string> Headers = new()
    {
        ["Accept"] = "application/json",
    };

    public sealed record Started(
        string DeviceCode,
        string UserCode,
        string VerificationUrl,
        long IntervalSeconds,
        long ExpiresInSeconds);

    /// <summary>What an approved code is worth. <see cref="Refresh"/> is null for a token that does not lapse.</summary>
    public sealed record Session(string Access, string? Refresh, long ExpiresAt);

    /// <summary>Asks the provider for a code to show the user.</summary>
    public static async Task<Started> StartAsync(Client client, CancellationToken cancellation = default)
    {
        var response = await Http.PostFormAsync(
            client.StartUrl,
            Headers,
            client.Scopes is { } scopes
                ? Form(("client_id", client.ClientId), ("scope", scopes))
                : Form(("client_id", client.ClientId)),
            cancellation);

        if (response.Code is < 200 or > 299)
        {
            throw new InvalidOperationException($"Sign-in could not be started (HTTP {response.Code})");
        }

        using var document = Parse(client, response.Body);
        var root = document.RootElement;

        var deviceCode = Text(root, "device_code");
        var userCode = Text(root, "user_code");
        var url = Text(root, "verification_uri_complete") ?? Text(root, "verification_uri");

        if (deviceCode == null || userCode == null || url == null)
        {
            throw new InvalidOperationException("Sign-in response was incomplete");
        }

        return new Started(
            deviceCode,
            userCode,
            url,
            Math.Max(1L, Integer(root, "interval", 5L)),
            Math.Clamp(Integer(root, "expires_in", 900L), 60L, 1800L));
    }

    /// <summary>Polls until the browser approves the code, then returns the session.</summary>
    public static async Task<Session> AwaitSessionAsync(
        Client client,
        Started started,
        CancellationToken cancellation = default)
    {
        var interval = started.IntervalSeconds;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(started.ExpiresInSeconds);

        while (DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(interval), cancellation);

            var response = await Http.PostFormAsync(
                client.TokenUrl,
                Headers,
                Form(
                    ("grant_type", GrantType),
                    ("device_code", started.DeviceCode),
                    ("client_id", client.ClientId)),
                cancellation);

            if (response.Code is >= 200 and <= 299)
            {
                using var document = Parse(client, response.Body);
                var root = document.RootElement;
                var token = Text(root, "access_token")
                    ?? throw new InvalidOperationException("Sign-in returned no token");
                if (OAuthConfig.ForProvider(client.ProviderId) == null) return new Session(token, null, 0L);

                var lasts = Integer(root, "expires_in", 0L);
                return new Session(
                    token,
                    Text(root, "refresh_token"),
                    lasts > 0L ? DateTimeOffset.UtcNow.AddSeconds(lasts).ToUnixTimeMilliseconds() : 0L);
            }

            switch (ErrorOf(response.Body))
            {
                case "authorization_pending":
                    break;
                case "slow_down":
                    interval += 5;
                    break;
                case "access_denied":
                    throw new InvalidOperationException("Sign-in was denied");
                case "expired_token":
                    throw new InvalidOperationException("The code expired");
                default:
                    throw new InvalidOperationException($"Sign-in failed (HTTP {response.Code})");
            }
        }

        throw new TimeoutException("Sign-in timed out");
    }

    /// <summary>Puts an approved session on file, in place of whatever the account held before.</summary>
    public static void Store(Client client, Credentials credentials, Session session)
    {
        if (session.Refresh == null) credentials.SetManualToken(client.ProviderId, session.Access);
        else credentials.SetSession(client.ProviderId, session.Access, session.Refresh, session.ExpiresAt, accountId: null, borrowed: false);
    }

    /// <summary>
    /// Meta answers with an HTML page rather than JSON when it dislikes the request,
    /// so a parse failure is reported as what it is instead of a raw JsonException.
    /// </summary>
    private static JsonDocument Parse(Client client, string body)
    {
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException($"{client.Company} returned a web page instead of a sign-in response");
        }
    }

    private static string? ErrorOf(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return Text(document.RootElement, "error");
        }
        catch
        {
            return null;
        }
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() is { Length: > 0 } text ? text : null
            : null;

    private static long Integer(JsonElement element, string name, long fallback) =>
        element.TryGetProperty(name, out var value) && value.TryGetInt64(out var parsed) ? parsed : fallback;

    private static string Form(params (string Name, string Value)[] pairs) =>
        string.Join("&", pairs.Select(p => $"{p.Name}={Uri.EscapeDataString(p.Value)}"));
}
