using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AiUsage.Auth;
using AiUsage.Providers;

namespace AiUsage.Tests;

/// <summary>A provider on this machine: answers each request from a script and keeps what it was sent.</summary>
internal sealed class FakeProvider : IDisposable
{
    public sealed record Seen(string Path, string? Bearer, string Body);

    private readonly HttpListener _listener = new();
    private readonly Func<Seen, (int Code, string Body)> _answer;

    public List<Seen> Requests { get; } = [];

    public string Url { get; }

    public FakeProvider(Func<Seen, (int Code, string Body)> answer)
    {
        _answer = answer;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            Url = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}";
        }
        _listener.Prefixes.Add(Url + "/");
        _listener.Start();
        _ = ServeAsync();
    }

    private async Task ServeAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch
            {
                return;
            }

            using var reader = new StreamReader(context.Request.InputStream);
            var seen = new Seen(
                context.Request.Url!.PathAndQuery,
                context.Request.Headers["Authorization"],
                Uri.UnescapeDataString(await reader.ReadToEndAsync()));
            lock (Requests) Requests.Add(seen);

            var (code, body) = _answer(seen);
            context.Response.StatusCode = code;
            context.Response.OutputStream.Write(Encoding.UTF8.GetBytes(body));
            context.Response.Close();
        }
    }

    public void Dispose() => _listener.Close();
}

public class GrokProviderTests
{
    private static readonly DateTimeOffset Now = new(2027, 1, 2, 12, 0, 0, TimeSpan.Zero);

    /// <summary>What a fresh subscription really answered: no creditUsagePercent at all.</summary>
    private const string Fresh =
        """
        {"config":{"currentPeriod":{"type":"USAGE_PERIOD_TYPE_WEEKLY","start":"2026-12-31T18:34:37.388+00:00","end":"2027-01-07T18:34:37.388+00:00"},"isUnifiedBillingUser":true,"prepaidBalance":{"val":0},"topUpMethod":"TOP_UP_METHOD_SAVED_PAYMENT_METHOD","additionalUsageLimit":{"state":"STATE_NONE","spent":{"val":0},"resetsAt":"2027-01-01T00:00:00+00:00"},"billingPeriodStart":"2026-12-31T18:34:37.388+00:00","billingPeriodEnd":"2027-01-07T18:34:37.388+00:00"}}
        """;

    private static readonly DateTimeOffset Reset = new(2027, 1, 7, 18, 34, 37, 388, TimeSpan.Zero);

    private static UsageWindow? Read(string json, DateTimeOffset now)
    {
        using var document = JsonDocument.Parse(json);
        return GrokProvider.Window(document.RootElement.GetProperty("config"), now);
    }

    private static string With(string value) => Fresh.Replace("{\"config\":{", "{\"config\":{\"creditUsagePercent\":" + value + ",");

    [Fact]
    public void The_used_share_becomes_what_is_left_of_the_week()
    {
        Assert.Equal(new UsageWindow("Weekly", 57.5f, Reset), Read(With("42.5"), Now));
        Assert.Equal(0f, Read(With("130"), Now)!.RemainingPercent);
    }

    [Fact]
    public void Nothing_reported_in_a_running_period_is_nothing_used()
    {
        var window = Read(Fresh, Now);

        Assert.Equal(new UsageWindow("Weekly", 100f, Reset), window);
        var usage = new ProviderUsage { Id = ProviderId.Grok, Windows = [window!] };
        Assert.Equal(100f, CombinedUsage.Of(new Snapshot([usage], Now)).Percent);
    }

    [Fact]
    public void Nothing_reported_outside_a_running_period_is_unknown_not_full()
    {
        Assert.Null(Read(Fresh, Reset));
        Assert.Null(Read(Fresh, Reset.AddDays(1)));
        Assert.Null(Read(Fresh, Now.AddDays(-7)));
        Assert.Null(Read("""{"config":{"billingPeriodEnd":"2027-01-07T18:34:37+00:00"}}""", Now));
        Assert.Null(Read("""{"config":{"currentPeriod":{"start":"soon","end":"later"}}}""", Now));
    }

    [Fact]
    public void A_share_that_is_not_a_number_is_unknown()
    {
        Assert.Null(Read(With("\"lots\""), Now));
        Assert.Null(Read(With("{}"), Now));
        Assert.Equal(100f, Read(With("null"), Now)!.RemainingPercent);
    }

    [Fact]
    public void A_monthly_period_says_so_and_a_missing_end_falls_back_to_the_billing_period()
    {
        Assert.Equal("Monthly", Read(Fresh.Replace("WEEKLY", "MONTHLY"), Now)!.Label);
        Assert.Equal(
            new UsageWindow("Weekly", 90f, Reset),
            Read("""{"config":{"creditUsagePercent":10,"billingPeriodEnd":"2027-01-07T18:34:37.388+00:00"}}""", Now));
    }

    [Fact]
    public async Task A_lapsed_token_is_renewed_and_asked_with_once_more()
    {
        TokenRefresher.ForgetRejections();
        using var folder = new TempFolder();
        var path = folder.File("credentials.json");
        var sealer = new AesSealer(RandomNumberGenerator.GetBytes(32));
        var credentials = new Credentials(path, sealer);
        credentials.SetSession(ProviderId.Grok, "old", "refresh-1", 0L, null, borrowed: false);

        using var fake = new FakeProvider(seen =>
            seen.Path == "/oauth2/token"
                ? seen.Body.Contains("refresh_token=refresh-1")
                    ? (200, """{"access_token":"new","refresh_token":"refresh-2","expires_in":21600}""")
                    : (400, """{"error":"invalid_grant"}""")
            : seen.Bearer != "Bearer new" ? (401, "")
            : seen.Path.StartsWith("/v1/settings") ? (200, """{"subscription_tier_display":"SuperGrok"}""")
            : (200, With("25")));
        var config = OAuthConfig.Grok with { TokenUrl = fake.Url + "/oauth2/token" };

        var fetcher = new UsageFetcher([new GrokProvider(fake.Url)], (_, view, token) => OAuthFlow.RefreshAsync(config, view, token));
        var usage = Assert.Single((await fetcher.FetchAsync(credentials, null)).Usages);

        Assert.Equal((UsageState.Ok, 75f, "SuperGrok"), (usage.State, usage.Windows[0].RemainingPercent, usage.Plan));

        // What a restarted server would find: the replacement, never the spent one.
        var reopened = new Credentials(path, sealer);
        Assert.Equal(("new", "refresh-2"), (reopened.Token(ProviderId.Grok), reopened.RefreshToken(ProviderId.Grok)));
        Assert.InRange(reopened.ExpiresAt(ProviderId.Grok), DateTimeOffset.UtcNow.AddHours(5).ToUnixTimeMilliseconds(), DateTimeOffset.UtcNow.AddHours(7).ToUnixTimeMilliseconds());
    }

    [Fact]
    public async Task A_refused_renewal_keeps_what_is_stored_and_says_the_token_is_rejected()
    {
        using var fake = new FakeProvider(seen => seen.Path == "/oauth2/token" ? (400, """{"error":"invalid_grant"}""") : (401, ""));
        var credentials = Credentials.InMemory(new AesSealer(RandomNumberGenerator.GetBytes(32)));
        credentials.SetSession(ProviderId.Grok, "old", "spent", 0L, null, borrowed: false);
        var config = OAuthConfig.Grok with { TokenUrl = fake.Url + "/oauth2/token" };

        var fetcher = new UsageFetcher([new GrokProvider(fake.Url)], (_, view, token) => OAuthFlow.RefreshAsync(config, view, token));
        var usage = Assert.Single((await fetcher.FetchAsync(credentials, null)).Usages);

        Assert.Equal((UsageState.Error, "Token rejected", true), (usage.State, usage.Message, usage.Rejected));
        Assert.Equal("spent", credentials.RefreshToken(ProviderId.Grok));
    }

    [Fact]
    public async Task A_caller_that_hangs_up_mid_renewal_does_not_cost_the_new_token()
    {
        using var hangUp = new CancellationTokenSource();
        using var fake = new FakeProvider(_ =>
        {
            hangUp.Cancel();
            Thread.Sleep(100);
            return (200, """{"access_token":"new","refresh_token":"refresh-2","expires_in":21600}""");
        });
        var credentials = Credentials.InMemory(new AesSealer(RandomNumberGenerator.GetBytes(32)));
        credentials.SetSession(ProviderId.Grok, "old", "refresh-1", 0L, null, borrowed: false);

        await OAuthFlow.RefreshAsync(OAuthConfig.Grok with { TokenUrl = fake.Url }, credentials, hangUp.Token);

        Assert.Equal("refresh-2", credentials.RefreshToken(ProviderId.Grok));
    }

    [Fact]
    public async Task A_renewal_sends_the_newest_token_each_time()
    {
        var round = 1;
        using var fake = new FakeProvider(_ => (200, $$"""{"access_token":"a{{++round}}","refresh_token":"r{{round}}","expires_in":21600}"""));
        var credentials = Credentials.InMemory(new AesSealer(RandomNumberGenerator.GetBytes(32)));
        credentials.SetSession(ProviderId.Grok, "a1", "r1", 0L, null, borrowed: false);
        var config = OAuthConfig.Grok with { TokenUrl = fake.Url };

        Assert.True(await OAuthFlow.RefreshAsync(config, credentials));
        Assert.True(await OAuthFlow.RefreshAsync(config, credentials));

        Assert.Equal(
            ["grant_type=refresh_token&refresh_token=r1&client_id=" + config.ClientId, "grant_type=refresh_token&refresh_token=r2&client_id=" + config.ClientId],
            fake.Requests.Select(seen => seen.Body));
        Assert.Equal("r3", credentials.RefreshToken(ProviderId.Grok));
    }
}

public class DeviceLoginTests
{
    private const string Code =
        """{"device_code":"device-1","user_code":"ABCD-1234","verification_uri":"https://x.test/device","verification_uri_complete":"https://x.test/device?user_code=ABCD-1234","expires_in":1800,"interval":1}""";

    private static DeviceLogin.Client At(DeviceLogin.Client client, FakeProvider fake) =>
        client with { StartUrl = fake.Url + "/start", TokenUrl = fake.Url + "/token" };

    [Fact]
    public async Task Grok_asks_for_two_scopes_waits_for_the_approval_and_keeps_a_session_that_renews()
    {
        var polls = 0;
        using var fake = new FakeProvider(seen => seen.Path == "/start" ? (200, Code)
            : ++polls == 1 ? (400, """{"error":"authorization_pending"}""")
            : (200, """{"access_token":"access","refresh_token":"refresh","expires_in":21600}"""));
        var client = At(DeviceLogin.Grok, fake);
        var credentials = Credentials.InMemory(new AesSealer(RandomNumberGenerator.GetBytes(32)));

        var started = await DeviceLogin.StartAsync(client);
        Assert.Equal(("ABCD-1234", "https://x.test/device?user_code=ABCD-1234"), (started.UserCode, started.VerificationUrl));
        DeviceLogin.Store(client, credentials, await DeviceLogin.AwaitSessionAsync(client, started));

        Assert.Equal("client_id=b1a00492-073a-47ea-816f-4c329264a828&scope=offline_access grok-cli:access", fake.Requests[0].Body);
        Assert.Contains("device_code=device-1", fake.Requests[1].Body);
        Assert.Equal(("access", "refresh"), (credentials.Token(ProviderId.Grok), credentials.RefreshToken(ProviderId.Grok)));
        Assert.True(credentials.ExpiresAt(ProviderId.Grok) > DateTimeOffset.UtcNow.AddHours(5).ToUnixTimeMilliseconds());
        Assert.Equal("grok", Assert.Single(credentials.Accounts()).Key);
    }

    [Theory]
    [InlineData("access_denied", "Sign-in was denied")]
    [InlineData("expired_token", "The code expired")]
    public async Task A_refused_code_says_why(string error, string message)
    {
        using var fake = new FakeProvider(seen => seen.Path == "/start" ? (200, Code) : (400, $$"""{"error":"{{error}}"}"""));
        var client = At(DeviceLogin.Grok, fake);

        var started = await DeviceLogin.StartAsync(client);
        var problem = await Assert.ThrowsAsync<InvalidOperationException>(() => DeviceLogin.AwaitSessionAsync(client, started));

        Assert.Equal(message, problem.Message);
    }

    [Fact]
    public async Task Muse_still_asks_without_scopes_and_keeps_a_token_that_does_not_lapse()
    {
        using var fake = new FakeProvider(seen => seen.Path == "/start" ? (200, Code)
            : (200, """{"access_token":"access","refresh_token":"unused","expires_in":60}"""));
        var client = At(DeviceLogin.Muse, fake);
        var credentials = Credentials.InMemory(new AesSealer(RandomNumberGenerator.GetBytes(32)));

        var started = await DeviceLogin.StartAsync(client);
        DeviceLogin.Store(client, credentials, await DeviceLogin.AwaitSessionAsync(client, started));

        Assert.Equal("client_id=1031625952748946", fake.Requests[0].Body);
        Assert.Equal(("access", null, 0L), (credentials.Token(ProviderId.Muse), credentials.RefreshToken(ProviderId.Muse), credentials.ExpiresAt(ProviderId.Muse)));
    }
}

/// <summary>What the apps in use today do with an account they do not know: every later provider arrives this way.</summary>
public class UnknownProviderTests
{
    [Fact]
    public void A_reading_from_an_unknown_provider_is_left_out_and_the_rest_stays()
    {
        const string json =
            """
            {"serverTime":1798700000000,"snapshot":{"fetchedAt":"2026-12-31T20:00:00Z","usages":[
              {"id":"claude","account":"claude","state":"OK","windows":[{"label":"7d","remainingPercent":40}]},
              {"id":"later","account":"later","state":"OK","windows":[{"label":"Weekly","remainingPercent":90}]}]},
             "combined":[[1798700000000,65]],"series":{"later|Weekly":[[1798700000000,90]]}}
            """;

        var state = ServerState.Parse(json)!;

        Assert.Equal(ProviderId.Claude, Assert.Single(state.Snapshot.Usages).Id);
        Assert.Equal(40f, CombinedUsage.Of(state.Snapshot).Percent);
    }

    [Fact]
    public void Grok_comes_last_so_nothing_stored_by_number_or_order_moves()
    {
        Assert.Equal(ProviderId.Grok, Enum.GetValues<ProviderId>()[^1]);
        Assert.Equal(6, (int)ProviderId.Grok);
        Assert.Equal("grok", ProviderCatalog.All[^1].Key);
    }
}
