using System.Globalization;
using System.Text.Json;
using AiUsage.Data;
using Microsoft.Data.Sqlite;

namespace AiUsage.Server;

/// <summary>One stored reading of a window.</summary>
public readonly record struct Reading(DateTimeOffset At, float Percent, DateTimeOffset? ResetAt, bool Stale);

/// <summary>What one cycle of a window was worth in money.</summary>
public readonly record struct Budget(DateTimeOffset ResetAt, double Amount, string? Currency);

/// <summary>One model's tokens on one machine and day, and what they would cost through the API.</summary>
public sealed record WorkRow(
    string Day, string Provider, string Model,
    long Input, long Cached, long Written, long WrittenLong, long Output, double? Usd = null)
{
    public long Tokens => Input + Cached + Written + Output;
}

/// <summary>
/// Every reading, kept. The apps thin their history out because a phone's
/// preferences file has to stay small; here a row is forty bytes and a year of
/// them is a few megabytes, so nothing is thrown away and a chart is cut down to
/// size when it is asked for instead.
///
/// One connection behind one lock. SQLite takes a single writer anyway, and the
/// load is a handful of rows every few minutes.
/// </summary>
public sealed class Store : IDisposable
{
    /// <summary>
    /// A window that is not moving still gets a row this often, so "flat for an
    /// hour" is in the data rather than inferred from a gap.
    /// </summary>
    public static readonly TimeSpan Heartbeat = TimeSpan.FromMinutes(15);

    /// <summary>Smaller than this is the provider's own rounding, not usage.</summary>
    private const float Noise = 0.05f;

    private const string SnapshotKey = "snapshot";

    private readonly object _gate = new();
    private readonly SqliteConnection _connection;
    private readonly Dictionary<string, Reading> _latest = new(StringComparer.Ordinal);
    private (DateTimeOffset At, float Percent)? _latestCombined;

    public Store(string path)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        _connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString());
        _connection.Open();

        Execute(
            """
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;

            CREATE TABLE IF NOT EXISTS readings (
                provider TEXT    NOT NULL,
                label    TEXT    NOT NULL,   -- the window's name: "5h", "7d"
                at       INTEGER NOT NULL,   -- Unix milliseconds
                percent  REAL    NOT NULL,   -- remaining, 0-100
                reset_at INTEGER,
                stale    INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (provider, label, at)
            ) WITHOUT ROWID;

            CREATE TABLE IF NOT EXISTS combined (
                at      INTEGER PRIMARY KEY,
                percent REAL NOT NULL
            ) WITHOUT ROWID;

            -- What the coding agents on each machine went through, a day at a time.
            CREATE TABLE IF NOT EXISTS work (
                machine      TEXT    NOT NULL,
                day          TEXT    NOT NULL,   -- "2026-12-26", in the machine's own time
                provider     TEXT    NOT NULL,
                model        TEXT    NOT NULL,
                input        INTEGER NOT NULL,
                cached       INTEGER NOT NULL,
                written      INTEGER NOT NULL,   -- into the cache, the long-lived part included
                written_long INTEGER NOT NULL,
                output       INTEGER NOT NULL,
                usd          REAL,               -- at API prices; null until a price is known
                PRIMARY KEY (machine, day, provider, model)
            ) WITHOUT ROWID;

            -- The whole account's tokens, from the provider itself (ChatGPT).
            CREATE TABLE IF NOT EXISTS account_tokens (
                account TEXT    NOT NULL,
                day     TEXT    NOT NULL,
                tokens  INTEGER NOT NULL,
                PRIMARY KEY (account, day)
            ) WITHOUT ROWID;

            -- What a cycle of a window was worth, from a provider that says so (Mistral).
            CREATE TABLE IF NOT EXISTS budgets (
                account  TEXT    NOT NULL,
                label    TEXT    NOT NULL,
                reset_at INTEGER NOT NULL,
                amount   REAL    NOT NULL,
                currency TEXT,
                PRIMARY KEY (account, label, reset_at)
            ) WITHOUT ROWID;

            -- Which plan an account was on, from when. The first row of one is from the beginning.
            CREATE TABLE IF NOT EXISTS plans (
                account TEXT    NOT NULL,
                since   INTEGER NOT NULL,
                plan    TEXT    NOT NULL,
                PRIMARY KEY (account, since)
            ) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS kv (
                key   TEXT PRIMARY KEY,
                value TEXT NOT NULL
            ) WITHOUT ROWID;
            """);

        NormalizeMachines();
        LoadLatest();
    }

    /// <summary>
    /// Merges any work rows whose machine name only differed in letter case (for
    /// example macOS returning "MacBook-Pro" on one boot and "macbook-pro" on the
    /// next), keeping the larger (day, provider) total under the lowercase name.
    /// </summary>
    private void NormalizeMachines()
    {
        lock (_gate)
        {
            var mixed = Read("SELECT DISTINCT machine FROM work WHERE machine <> LOWER(machine)", reader => reader.GetString(0));
            if (mixed.Count == 0) return;

            var all = Work();
            var byCanonical = all.GroupBy(pair => (Machine: pair.Machine.Trim().ToLowerInvariant(), pair.Row.Day, pair.Row.Provider));
            using var transaction = _connection.BeginTransaction();
            foreach (var group in byCanonical)
            {
                var variants = group.GroupBy(pair => pair.Machine, StringComparer.Ordinal).ToList();
                if (variants.Count == 1 && variants[0].Key == group.Key.Machine) continue;
                var winner = variants.OrderByDescending(v => v.Sum(p => p.Row.Tokens)).First();
                foreach (var variant in variants)
                {
                    using var del = _connection.CreateCommand();
                    del.Transaction = transaction;
                    del.CommandText = "DELETE FROM work WHERE machine = $m AND day = $d AND provider = $p";
                    del.Parameters.AddWithValue("$m", variant.Key);
                    del.Parameters.AddWithValue("$d", group.Key.Day);
                    del.Parameters.AddWithValue("$p", group.Key.Provider);
                    del.ExecuteNonQuery();
                }
                foreach (var (_, row) in winner)
                {
                    using var insert = _connection.CreateCommand();
                    insert.Transaction = transaction;
                    insert.CommandText =
                        """
                        INSERT OR REPLACE INTO work (machine, day, provider, model, input, cached, written, written_long, output, usd)
                        VALUES ($m, $d, $p, $model, $input, $cached, $written, $long, $output, $usd)
                        """;
                    insert.Parameters.AddWithValue("$m", group.Key.Machine);
                    insert.Parameters.AddWithValue("$d", row.Day);
                    insert.Parameters.AddWithValue("$p", row.Provider);
                    insert.Parameters.AddWithValue("$model", row.Model);
                    insert.Parameters.AddWithValue("$input", row.Input);
                    insert.Parameters.AddWithValue("$cached", row.Cached);
                    insert.Parameters.AddWithValue("$written", row.Written);
                    insert.Parameters.AddWithValue("$long", row.WrittenLong);
                    insert.Parameters.AddWithValue("$output", row.Output);
                    insert.Parameters.AddWithValue("$usd", (object?)row.Usd ?? DBNull.Value);
                    insert.ExecuteNonQuery();
                }
            }
            transaction.Commit();
        }
    }

    /// <summary>The last snapshot written, so a restart resumes instead of starting blank.</summary>
    public Snapshot? LoadSnapshot() => SnapshotCodec.Decode(Get(SnapshotKey));

    /// <summary>
    /// Stores a snapshot and the readings in it. Only the accounts in
    /// <paramref name="fetched"/> (by key) were asked this round; the rest of the
    /// snapshot is carried over from before and has nothing new to say.
    ///
    /// The provider column holds the account key, so the first account of each
    /// provider ("claude") keeps the history it had before there were others.
    /// </summary>
    public void Record(Snapshot snapshot, IReadOnlyCollection<string> fetched)
    {
        var now = snapshot.FetchedAt;

        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction();

            foreach (var usage in snapshot.Usages)
            {
                if (usage.State != UsageState.Ok || !fetched.Contains(usage.AccountKey)) continue;
                var provider = usage.AccountKey;

                // A failed fetch replaces the account's entry and takes the plan
                // name with it, so keep the last one that was actually read, and
                // since when: the history prices a month by it.
                if (usage.Plan is { Length: > 0 } plan && !usage.Stale) RecordPlan(provider, plan, now, transaction);

                foreach (var window in usage.Windows)
                {
                    if (window is { Budget: { } budget, ResetAt: { } cycle } && !usage.Stale)
                    {
                        RecordBudget(provider, window.Label, cycle, budget, window.Currency, transaction);
                    }

                    if (window.RemainingPercent is not { } percent) continue;

                    var reading = new Reading(now, percent, window.ResetAt, usage.Stale);
                    var key = SeriesKey(provider, window.Label);
                    if (_latest.TryGetValue(key, out var last) && !WorthKeeping(last, reading)) continue;

                    using var insert = _connection.CreateCommand();
                    insert.Transaction = transaction;
                    insert.CommandText =
                        """
                        INSERT OR REPLACE INTO readings (provider, label, at, percent, reset_at, stale)
                        VALUES ($provider, $window, $at, $percent, $reset, $stale)
                        """;
                    insert.Parameters.AddWithValue("$provider", provider);
                    insert.Parameters.AddWithValue("$window", window.Label);
                    insert.Parameters.AddWithValue("$at", now.ToUnixTimeMilliseconds());
                    insert.Parameters.AddWithValue("$percent", percent);
                    insert.Parameters.AddWithValue(
                        "$reset",
                        window.ResetAt is { } reset ? reset.ToUnixTimeMilliseconds() : DBNull.Value);
                    insert.Parameters.AddWithValue("$stale", usage.Stale ? 1 : 0);
                    insert.ExecuteNonQuery();

                    _latest[key] = reading;
                }
            }

            if (CombinedUsage.Of(snapshot).Percent is { } combined
                && (_latestCombined is not { } previous
                    || Math.Abs(previous.Percent - combined) >= Noise
                    || now - previous.At >= Heartbeat))
            {
                using var insert = _connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = "INSERT OR REPLACE INTO combined (at, percent) VALUES ($at, $percent)";
                insert.Parameters.AddWithValue("$at", now.ToUnixTimeMilliseconds());
                insert.Parameters.AddWithValue("$percent", combined);
                insert.ExecuteNonQuery();

                _latestCombined = (now, combined);
            }

            Put(SnapshotKey, SnapshotCodec.Encode(snapshot), transaction);
            transaction.Commit();
        }
    }

    /// <summary>
    /// A reading is kept when it says something the last one did not: the level
    /// moved, the reset moved, it stopped or started being a stand-in, or enough
    /// time has passed that the flat stretch itself is worth a point.
    /// </summary>
    internal static bool WorthKeeping(Reading last, Reading next) =>
        Math.Abs(last.Percent - next.Percent) >= Noise
        || ResetMoved(last.ResetAt, next.ResetAt)
        || last.Stale != next.Stale
        || next.At - last.At >= Heartbeat;

    /// <summary>
    /// Some providers give the reset as "seconds from now", so the same reset
    /// comes back a few seconds apart on every fetch. Only a real move counts.
    /// </summary>
    private static bool ResetMoved(DateTimeOffset? last, DateTimeOffset? next)
    {
        if (last == null || next == null) return last != next;
        return (next.Value - last.Value).Duration() > TimeSpan.FromMinutes(2);
    }

    /// <summary>Every window that has a reading since <paramref name="since"/>, as (provider, window).</summary>
    public IReadOnlyList<(string Provider, string Window)> SeriesKeys(DateTimeOffset since)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText =
                "SELECT DISTINCT provider, label FROM readings WHERE at >= $since ORDER BY provider, label";
            command.Parameters.AddWithValue("$since", since.ToUnixTimeMilliseconds());

            var keys = new List<(string, string)>();
            using var reader = command.ExecuteReader();
            while (reader.Read()) keys.Add((reader.GetString(0), reader.GetString(1)));
            return keys;
        }
    }

    public IReadOnlyList<Reading> Series(string provider, string window, DateTimeOffset since)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText =
                """
                SELECT at, percent, reset_at, stale FROM readings
                WHERE provider = $provider AND label = $window AND at >= $since
                ORDER BY at
                """;
            command.Parameters.AddWithValue("$provider", provider);
            command.Parameters.AddWithValue("$window", window);
            command.Parameters.AddWithValue("$since", since.ToUnixTimeMilliseconds());

            var readings = new List<Reading>();
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                readings.Add(new Reading(
                    DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(0)),
                    reader.GetFloat(1),
                    reader.IsDBNull(2) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2)),
                    reader.GetInt64(3) != 0));
            }
            return readings;
        }
    }

    public IReadOnlyList<UsagePoint> Combined(DateTimeOffset since)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT at, percent FROM combined WHERE at >= $since ORDER BY at";
            command.Parameters.AddWithValue("$since", since.ToUnixTimeMilliseconds());

            var points = new List<UsagePoint>();
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                points.Add(new UsagePoint(
                    DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(0)),
                    reader.GetFloat(1)));
            }
            return points;
        }
    }

    /// <summary>
    /// The limits the apps leave out of their overviews, as "account|label"
    /// (the key a window's history is filed under), in the order they were
    /// hidden. One list for every app that reads from this server.
    /// </summary>
    public IReadOnlyList<string> HiddenLimits()
    {
        try
        {
            return Get(HiddenKey) is { } json ? JsonSerializer.Deserialize<List<string>>(json) ?? [] : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>Hides a limit or shows it again, and returns the list as it now is.</summary>
    public IReadOnlyList<string> SetHidden(string limit, bool hide)
    {
        lock (_gate)
        {
            var list = HiddenLimits().Where(key => key != limit).ToList();
            if (hide) list.Add(limit);
            using var command = _connection.CreateCommand();
            command.CommandText = "INSERT OR REPLACE INTO kv (key, value) VALUES ($key, $value)";
            command.Parameters.AddWithValue("$key", HiddenKey);
            command.Parameters.AddWithValue("$value", JsonSerializer.Serialize(list));
            command.ExecuteNonQuery();
            return list;
        }
    }

    private const string HiddenKey = "hidden-limits";

    /// <summary>The last plan name an account was seen on, or null when it never said.</summary>
    public string? Plan(string account) => Get("plan:" + account);

    public long ReadingCount()
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM readings";
            return (long)(command.ExecuteScalar() ?? 0L);
        }
    }

    // ---- Work and money ---------------------------------------------------

    private void RecordBudget(string account, string label, DateTimeOffset reset, double amount, string? currency, SqliteTransaction transaction)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "INSERT OR REPLACE INTO budgets (account, label, reset_at, amount, currency) VALUES ($account, $label, $reset, $amount, $currency)";
        command.Parameters.AddWithValue("$account", account);
        command.Parameters.AddWithValue("$label", label);
        command.Parameters.AddWithValue("$reset", reset.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$amount", amount);
        command.Parameters.AddWithValue("$currency", (object?)currency ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    private void RecordPlan(string account, string plan, DateTimeOffset now, SqliteTransaction transaction)
    {
        string? Ask(string sql)
        {
            using var command = _connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            command.Parameters.AddWithValue("$account", account);
            return command.ExecuteScalar() as string;
        }
        var before = Ask("SELECT plan FROM plans WHERE account = $account ORDER BY since DESC LIMIT 1");

        void Add(string name, long since)
        {
            using var insert = _connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = "INSERT OR REPLACE INTO plans (account, since, plan) VALUES ($account, $since, $plan)";
            insert.Parameters.AddWithValue("$account", account);
            insert.Parameters.AddWithValue("$since", since);
            insert.Parameters.AddWithValue("$plan", name);
            insert.ExecuteNonQuery();
        }

        // Before plans had a date there was only the last name.
        if (before == null) Add(before = Ask("SELECT value FROM kv WHERE key = 'plan:' || $account") ?? plan, 0);
        if (before != plan) Add(plan, now.ToUnixTimeMilliseconds());
        Put("plan:" + account, plan, transaction);
    }

    /// <summary>The plans an account was on, oldest first, each until the next one.</summary>
    public IReadOnlyList<(DateTimeOffset Since, string Plan)> Plans(string account)
    {
        var plans = Read("SELECT since, plan FROM plans WHERE account = $a ORDER BY since",
            reader => (DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(0)), reader.GetString(1)), account);
        return plans.Count == 0 && Plan(account) is { } only ? [(DateTimeOffset.UnixEpoch, only)] : plans;
    }

    /// <summary>What a plan really costs a month, from an account that says so; null for another plan.</summary>
    public double? Paid(string account, string plan) =>
        Get("paid:" + account)?.Split('|') is [var its, var amount] && its == plan
            && double.TryParse(amount, NumberStyles.Float, CultureInfo.InvariantCulture, out var monthly) ? monthly : null;

    public void SetPaid(string account, string plan, double monthly)
    {
        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction();
            Put("paid:" + account, plan + "|" + monthly.ToString(CultureInfo.InvariantCulture), transaction);
            transaction.Commit();
        }
    }

    /// <summary>Every budget seen for a window, oldest cycle first.</summary>
    public IReadOnlyList<Budget> Budgets(string account, string label) => Read(
        "SELECT reset_at, amount, currency FROM budgets WHERE account = $a AND label = $b ORDER BY reset_at",
        reader => new Budget(
            DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(0)),
            reader.GetDouble(1),
            reader.IsDBNull(2) ? null : reader.GetString(2)),
        account, label);

    /// <summary>The currencies of all budgets that are not dollars.</summary>
    public IReadOnlyList<string> Currencies() => Read(
        "SELECT DISTINCT currency FROM budgets WHERE currency IS NOT NULL AND currency <> 'USD'", reader => reader.GetString(0));

    /// <summary>What one of a currency is in dollars; null when that was never asked.</summary>
    public double? Rate(string? currency) => currency is null or "USD" ? 1
        : double.TryParse(Get("rate:" + currency), NumberStyles.Float, CultureInfo.InvariantCulture, out var rate) ? rate : null;

    public void SetRate(string currency, double rate)
    {
        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction();
            Put("rate:" + currency, rate.ToString("R", CultureInfo.InvariantCulture), transaction);
            transaction.Commit();
        }
    }

    /// <summary>
    /// Files a machine's totals. A day that comes in again replaces what was there
    /// only when it is larger: the agents delete their old logs, so a day read
    /// again later may have lost part of itself, but it never truly shrinks.
    /// </summary>
    public int RecordWork(string machine, IReadOnlyList<WorkRow> rows, DateTimeOffset now)
    {
        machine = machine.Trim().ToLowerInvariant();
        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction();
            var kept = 0;
            foreach (var group in rows.GroupBy(row => (row.Day, row.Provider)))
            {
                using (var sum = _connection.CreateCommand())
                {
                    sum.Transaction = transaction;
                    sum.CommandText =
                        "SELECT COALESCE(SUM(input + cached + written + output), 0) FROM work WHERE machine = $m AND day = $d AND provider = $p";
                    sum.Parameters.AddWithValue("$m", machine);
                    sum.Parameters.AddWithValue("$d", group.Key.Day);
                    sum.Parameters.AddWithValue("$p", group.Key.Provider);
                    if ((long)(sum.ExecuteScalar() ?? 0L) > group.Sum(row => row.Tokens)) continue;
                    sum.CommandText = "DELETE FROM work WHERE machine = $m AND day = $d AND provider = $p";
                    sum.ExecuteNonQuery();
                }

                foreach (var row in group)
                {
                    using var insert = _connection.CreateCommand();
                    insert.Transaction = transaction;
                    insert.CommandText =
                        """
                        INSERT OR REPLACE INTO work (machine, day, provider, model, input, cached, written, written_long, output, usd)
                        VALUES ($m, $d, $p, $model, $input, $cached, $written, $long, $output, $usd)
                        """;
                    insert.Parameters.AddWithValue("$m", machine);
                    insert.Parameters.AddWithValue("$d", row.Day);
                    insert.Parameters.AddWithValue("$p", row.Provider);
                    insert.Parameters.AddWithValue("$model", row.Model);
                    insert.Parameters.AddWithValue("$input", row.Input);
                    insert.Parameters.AddWithValue("$cached", row.Cached);
                    insert.Parameters.AddWithValue("$written", row.Written);
                    insert.Parameters.AddWithValue("$long", row.WrittenLong);
                    insert.Parameters.AddWithValue("$output", row.Output);
                    insert.Parameters.AddWithValue("$usd", (object?)row.Usd ?? DBNull.Value);
                    insert.ExecuteNonQuery();
                    kept++;
                }
            }

            transaction.Commit();
            return kept;
        }
    }

    /// <summary>All machines' work, per machine, day, provider and model.</summary>
    public IReadOnlyList<(string Machine, WorkRow Row)> Work(bool unpriced = false) => Read(
        "SELECT machine, day, provider, model, input, cached, written, written_long, output, usd FROM work"
            + (unpriced ? " WHERE usd IS NULL" : "") + " ORDER BY day",
        reader => (reader.GetString(0), new WorkRow(
            reader.GetString(1), reader.GetString(2), reader.GetString(3),
            reader.GetInt64(4), reader.GetInt64(5), reader.GetInt64(6), reader.GetInt64(7), reader.GetInt64(8),
            reader.IsDBNull(9) ? null : reader.GetDouble(9))));

    /// <summary>Summary of stored work per machine, so duplicate hostnames can be inspected or cleaned.</summary>
    public IReadOnlyList<(string Machine, int Days, string FirstDay, string LastDay, long Tokens)> WorkMachines() => Read(
        """
        SELECT machine, COUNT(DISTINCT day), MIN(day), MAX(day), SUM(input + cached + written + output)
        FROM work GROUP BY machine ORDER BY machine
        """,
        reader => (reader.GetString(0), reader.GetInt32(1), reader.GetString(2), reader.GetString(3), reader.GetInt64(4)));

    /// <summary>Removes all work rows reported under <paramref name="machine"/>.</summary>
    public int DeleteWork(string machine)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "DELETE FROM work WHERE LOWER(machine) = LOWER($m)";
            command.Parameters.AddWithValue("$m", machine.Trim());
            return command.ExecuteNonQuery();
        }
    }

    /// <summary>Prices the rows of a model that came in before its price was known.</summary>
    public void PriceWork(string machine, WorkRow row, double usd)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "UPDATE work SET usd = $usd WHERE machine = $m AND day = $d AND provider = $p AND model = $model";
            command.Parameters.AddWithValue("$usd", usd);
            command.Parameters.AddWithValue("$m", machine);
            command.Parameters.AddWithValue("$d", row.Day);
            command.Parameters.AddWithValue("$p", row.Provider);
            command.Parameters.AddWithValue("$model", row.Model);
            command.ExecuteNonQuery();
        }
    }

    public void RecordAccountTokens(string account, IReadOnlyDictionary<DateOnly, long> days)
    {
        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction();
            foreach (var (day, tokens) in days)
            {
                using var command = _connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "INSERT OR REPLACE INTO account_tokens (account, day, tokens) VALUES ($a, $d, $t)";
                command.Parameters.AddWithValue("$a", account);
                command.Parameters.AddWithValue("$d", day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                command.Parameters.AddWithValue("$t", tokens);
                command.ExecuteNonQuery();
            }
            transaction.Commit();
        }
    }

    public IReadOnlyList<(string Account, string Day, long Tokens)> AccountTokens() => Read(
        "SELECT account, day, tokens FROM account_tokens ORDER BY day",
        reader => (reader.GetString(0), reader.GetString(1), reader.GetInt64(2)));

    private List<T> Read<T>(string sql, Func<SqliteDataReader, T> row, string? a = null, string? b = null)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = sql;
            if (a != null) command.Parameters.AddWithValue("$a", a);
            if (b != null) command.Parameters.AddWithValue("$b", b);
            var rows = new List<T>();
            using var reader = command.ExecuteReader();
            while (reader.Read()) rows.Add(row(reader));
            return rows;
        }
    }

    // ---- Plumbing ---------------------------------------------------------

    /// <summary>The newest row of every series, so deciding whether to keep a reading needs no query.</summary>
    private void LoadLatest()
    {
        using (var command = _connection.CreateCommand())
        {
            command.CommandText =
                """
                SELECT r.provider, r.label, r.at, r.percent, r.reset_at, r.stale
                FROM readings r
                JOIN (SELECT provider, label, MAX(at) AS at FROM readings GROUP BY provider, label) newest
                  ON newest.provider = r.provider AND newest.label = r.label AND newest.at = r.at
                """;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                _latest[SeriesKey(reader.GetString(0), reader.GetString(1))] = new Reading(
                    DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2)),
                    reader.GetFloat(3),
                    reader.IsDBNull(4) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(4)),
                    reader.GetInt64(5) != 0);
            }
        }

        using (var command = _connection.CreateCommand())
        {
            command.CommandText = "SELECT at, percent FROM combined ORDER BY at DESC LIMIT 1";
            using var reader = command.ExecuteReader();
            if (reader.Read())
            {
                _latestCombined = (
                    DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(0)),
                    reader.GetFloat(1));
            }
        }
    }

    /// <summary>The key the apps already use for a series: "claude|5h".</summary>
    public static string SeriesKey(string provider, string window) => $"{provider}|{window}";

    private string? Get(string key)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT value FROM kv WHERE key = $key";
            command.Parameters.AddWithValue("$key", key);
            return command.ExecuteScalar() as string;
        }
    }

    private void Put(string key, string value, SqliteTransaction transaction)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT OR REPLACE INTO kv (key, value) VALUES ($key, $value)";
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        command.ExecuteNonQuery();
    }

    private void Execute(string sql)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public void Dispose()
    {
        lock (_gate) _connection.Dispose();
    }
}
