using System.Text.Json;
using AiUsage.Logs;

namespace AiUsage.Data;

/// <summary>
/// Tells the user's own server what the coding agents on this machine went through:
/// a total for each day, provider and model, and the machine's name. Checks every
/// three minutes with a per-file cache and sends nothing when no log file changed.
/// Only while a server is set; nothing goes anywhere else.
/// </summary>
public sealed class TokenReport(string file)
{
    private sealed record Told(string Server, DateTimeOffset At, int Version = 0);

    private const int CurrentVersion = 2;
    private static readonly TimeSpan Every = TimeSpan.FromMinutes(3);

    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly AgentLogs.Cache _cache = new();
    private DateTimeOffset _next = DateTimeOffset.MinValue;
    private string? _lastServer;

    /// <summary>Starts a report in the background when one is due (or forced on manual refresh).</summary>
    public void Nudge(string server, string? token, DateTimeOffset now, bool force = false)
    {
        if ((!force && now < _next) || !_turn.Wait(0)) return;
        _next = now + Every;
        // A thread of its own, behind everything else: the first time there can be gigabytes of logs.
        new Thread(() =>
        {
            try { SendAsync(server, token, now).GetAwaiter().GetResult(); }
            catch (Exception) { /* The next tick tells what this one missed. */ }
            finally { _turn.Release(); }
        }) { IsBackground = true, Priority = ThreadPriority.Lowest, Name = "Token report" }.Start();
    }

    internal async Task SendAsync(string server, string? token, DateTimeOffset now, string? home = null)
    {
        if (_lastServer != server)
        {
            _cache.Fingerprint = null;
            _lastServer = server;
        }
        // Before reading everything: would this server take it?
        var since = Since(server);
        var backfill = since == DateTimeOffset.UnixEpoch;
        if (backfill) await ServerClient.SendWorkAsync(server, token, Environment.MachineName, []);

        var (rows, changed) = AgentLogs.ReadIncremental(since, backfill ? null : _cache, home);
        if (!changed) return;
        try
        {
            if (rows.Count > 0) await ServerClient.SendWorkAsync(server, token, Environment.MachineName, rows);
            AtomicFile.WriteAllText(file, JsonSerializer.Serialize(new Told(server, now, CurrentVersion)));
        }
        catch
        {
            _cache.Fingerprint = null;
            throw;
        }
    }

    /// <summary>The last days again, since a day is only complete once it is over; everything for a new server or parser version.</summary>
    internal DateTimeOffset Since(string server)
    {
        try
        {
            if (File.Exists(file) && JsonSerializer.Deserialize<Told>(File.ReadAllText(file)) is { } told
                && told.Server == server && told.Version >= CurrentVersion)
            {
                return new DateTimeOffset(told.At.LocalDateTime.Date.AddDays(-2));
            }
        }
        catch (Exception exception) when (exception is IOException or JsonException) { /* As if never told. */ }
        return DateTimeOffset.UnixEpoch;
    }
}
