using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using AiUsage.Data;

namespace AiUsage.Server;

/// <summary>
/// Reads what the coding agents went through from T3 Code on each machine: per day,
/// provider and model. The server asks, over the address T3 Connect gives a machine,
/// with a key that can read diagnostics and nothing else; nothing runs on the
/// machine for this. T3 keeps three months, so one that was off is caught up on.
/// </summary>
public sealed class T3(Credentials credentials, Store store, Prices prices, ILogger<T3> logger) : BackgroundService
{
    public enum State { Waiting, Read, Unreachable, Refused }

    private static readonly TimeSpan Every = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(40);
    private const int Kept = 92;
    private const int Largest = 32 * 1024 * 1024;

    /// <summary>T3's names for the providers this follows; the others have limits nobody reads here.</summary>
    private static readonly Dictionary<string, string> Names = new(StringComparer.Ordinal)
    {
        ["claude"] = "claude", ["codex"] = "chatgpt", ["antigravity"] = "antigravity", ["muse"] = "muse", ["kimi"] = "kimi",
    };

    private readonly ConcurrentDictionary<string, State> _states = new(StringComparer.Ordinal);

    public State StateOf(string name) => _states.GetValueOrDefault(name, State.Waiting);

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            foreach (var machine in credentials.T3Machines()) await ReadAsync(machine, stopping);
            try { await Task.Delay(Every, stopping); }
            catch (OperationCanceledException) { return; }
        }
    }

    public async Task<State> ReadAsync(T3Machine machine, CancellationToken cancellation)
    {
        var now = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, Api.Zone(machine.Zone)).DateTime);
        // The days since the last answer again: one is only complete once it is over.
        var since = store.ReadAt(machine.Name) is { } last ? DateOnly.FromDateTime(last.UtcDateTime).AddDays(-3) : today.AddDays(-Kept);
        if (since < today.AddDays(-Kept)) since = today.AddDays(-Kept);

        var state = State.Unreachable;
        try
        {
            using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            patience.CancelAfter(Patience);
            var answer = await AskAsync(machine, since, today, patience.Token);
            if (Parse(answer) is { } rows)
            {
                store.RecordWork(machine.Name, prices.Fill(rows), now);
                store.SetReadAt(machine.Name, now);
                prices.Wake();
                state = State.Read;
            }
            else logger.LogWarning("{Machine}: T3 Code gave no usage", machine.Name);
        }
        catch (UnauthorizedAccessException) { state = State.Refused; }
        catch (Exception exception) when (!cancellation.IsCancellationRequested)
        {
            logger.LogInformation("{Machine} does not answer: {Message}", machine.Name, exception.Message);
        }
        return _states[machine.Name] = state;
    }

    public void Forget(string name) => _states.TryRemove(name, out _);

    private static async Task<string> AskAsync(T3Machine machine, DateOnly since, DateOnly until, CancellationToken cancellation)
    {
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + machine.Key);
        socket.Options.CollectHttpResponseDetails = true;
        var address = new UriBuilder(machine.Url) { Path = "/ws", Query = "orchestrationProtocol=2" };
        address.Scheme = address.Scheme == "http" ? "ws" : "wss";
        try { await socket.ConnectAsync(address.Uri, cancellation); }
        catch (WebSocketException) when (socket.HttpStatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new UnauthorizedAccessException();
        }

        static string Day(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["_tag"] = "Request", ["id"] = "1", ["tag"] = "server.getUsageSummary", ["headers"] = Array.Empty<object>(),
            ["payload"] = new { sinceDay = Day(since), untilDay = Day(until), timeZone = machine.Zone },
        }), WebSocketMessageType.Text, true, cancellation);

        var buffer = new byte[64 * 1024];
        while (true)
        {
            using var message = new MemoryStream();
            WebSocketReceiveResult part;
            do
            {
                part = await socket.ReceiveAsync(buffer, cancellation);
                if (part.MessageType == WebSocketMessageType.Close) throw new IOException("It hung up");
                message.Write(buffer, 0, part.Count);
                if (message.Length > Largest) throw new IOException("Its answer is too long");
            }
            while (!part.EndOfMessage);

            var text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
            if (text.Contains("\"Exit\"", StringComparison.Ordinal)) return text;
        }
    }

    /// <summary>The totals out of T3's answer; null when it is a failure, or in a form this does not know.</summary>
    internal static IReadOnlyList<WorkRow>? Parse(string answer)
    {
        try
        {
            using var document = JsonDocument.Parse(answer);
            var exit = document.RootElement.ValueKind == JsonValueKind.Array
                ? document.RootElement.EnumerateArray().First(message => message.GetProperty("_tag").GetString() == "Exit")
                : document.RootElement;
            var result = exit.GetProperty("exit");
            if (result.GetProperty("_tag").GetString() != "Success") return null;

            var rows = new Dictionary<(string, string, string), WorkRow>();
            foreach (var bucket in result.GetProperty("value").GetProperty("buckets").EnumerateArray())
            {
                if (!Names.TryGetValue(bucket.GetProperty("provider").GetString() ?? "", out var provider)) continue;
                var (day, model, totals) = (bucket.GetProperty("day").GetString()!, bucket.GetProperty("model").GetString()!, bucket.GetProperty("totals"));
                if (!DateOnly.TryParseExact(day, "yyyy-MM-dd", out _) || model.Length is 0 or > 100) continue;
                long Count(string name) => totals.TryGetProperty(name, out var value) && value.TryGetInt64(out var count) ? Math.Max(0, count) : 0;
                double? usd = bucket.TryGetProperty("costSource", out var source) && source.GetString() == "unpriced" ? null
                    : bucket.TryGetProperty("costUsd", out var cost) && cost.ValueKind == JsonValueKind.Number ? cost.GetDouble() : null;

                // A model comes once for every folder of logs it was found in.
                var sum = rows.GetValueOrDefault((day, provider, model)) ?? new WorkRow(day, provider, model, 0, 0, 0, 0, 0);
                rows[(day, provider, model)] = sum with
                {
                    Input = sum.Input + Count("uncachedInputTokens"),
                    Cached = sum.Cached + Count("cachedInputTokens"),
                    Written = sum.Written + Count("cacheCreationTokens"),
                    Output = sum.Output + Count("outputTokens"),
                    Usd = usd == null ? sum.Usd : (sum.Usd ?? 0) + usd,
                };
            }
            return rows.Values.Where(row => row.Tokens > 0).ToList();
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }
}
