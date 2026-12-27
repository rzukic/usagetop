using System.Text.Json;
using AiUsage.Logs;

namespace AiUsage.Data;

/// <summary>
/// Tells the user's own server, once an hour, what the coding agents on this
/// machine went through: a total for each day, provider and model, and the
/// machine's name. Only while a server is set; nothing goes anywhere else.
/// </summary>
public sealed class TokenReport(string file)
{
    private sealed record Told(string Server, DateTimeOffset At);

    private static readonly TimeSpan Every = TimeSpan.FromHours(1);

    private readonly SemaphoreSlim _turn = new(1, 1);
    private DateTimeOffset _next = DateTimeOffset.MinValue;

    /// <summary>Starts a report in the background when one is due.</summary>
    public void Nudge(string server, string? token, DateTimeOffset now)
    {
        if (now < _next || !_turn.Wait(0)) return;
        _next = now + Every;
        // A thread of its own, behind everything else: the first time there can be gigabytes of logs.
        new Thread(() =>
        {
            try { SendAsync(server, token, now).GetAwaiter().GetResult(); }
            catch (Exception) { /* The next hour tells what this one missed. */ }
            finally { _turn.Release(); }
        }) { IsBackground = true, Priority = ThreadPriority.Lowest, Name = "Token report" }.Start();
    }

    internal async Task SendAsync(string server, string? token, DateTimeOffset now, string? home = null)
    {
        // Before reading everything: would this server take it?
        var since = Since(server);
        if (since == DateTimeOffset.UnixEpoch) await ServerClient.SendWorkAsync(server, token, Environment.MachineName, []);

        var rows = AgentLogs.Read(since, home);
        if (rows.Count > 0) await ServerClient.SendWorkAsync(server, token, Environment.MachineName, rows);
        AtomicFile.WriteAllText(file, JsonSerializer.Serialize(new Told(server, now)));
    }

    /// <summary>The last days again, since a day is only complete once it is over; everything for a server that has nothing yet.</summary>
    internal DateTimeOffset Since(string server)
    {
        try
        {
            if (File.Exists(file) && JsonSerializer.Deserialize<Told>(File.ReadAllText(file)) is { } told && told.Server == server)
            {
                return new DateTimeOffset(told.At.LocalDateTime.Date.AddDays(-2));
            }
        }
        catch (Exception exception) when (exception is IOException or JsonException) { /* As if never told. */ }
        return DateTimeOffset.UnixEpoch;
    }
}
