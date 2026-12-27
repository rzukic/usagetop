using System.Globalization;
using System.Text;
using System.Text.Json;

namespace AiUsage.Logs;

/// <summary>What one model took on one day, in this machine's time. <see cref="WrittenLong"/> is part of <see cref="Written"/>.</summary>
public sealed record AgentTokens(string Day, string Provider, string Model, long Input, long Cached, long Written, long WrittenLong, long Output)
{
    public long Total => Input + Cached + Written + Output;
}

/// <summary>
/// The token counts the coding agents on this machine leave in their own logs:
/// Claude Code, Codex, Antigravity, Muse and Kimi Code. Counts, days and model
/// names are all that is taken out; prompts, answers, files and projects are not
/// looked at. The Mac app has the same reader in Swift (AgentLogs.swift).
/// </summary>
public static class AgentLogs
{
    private sealed class Totals
    {
        private readonly Dictionary<(string, string, string), AgentTokens> _rows = [];

        public void Add(DateTimeOffset at, string provider, string model, long input, long cached, long written, long writtenLong, long output)
        {
            var day = at.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var row = _rows.GetValueOrDefault((day, provider, model)) ?? new AgentTokens(day, provider, model, 0, 0, 0, 0, 0);
            _rows[(day, provider, model)] = row with
            {
                Input = row.Input + input, Cached = row.Cached + cached, Written = row.Written + written,
                WrittenLong = row.WrittenLong + writtenLong, Output = row.Output + output,
            };
        }

        public IReadOnlyList<AgentTokens> Rows => _rows.Values.Where(row => row.Total > 0)
            .OrderBy(row => row.Day, StringComparer.Ordinal).ThenBy(row => row.Provider, StringComparer.Ordinal).ThenBy(row => row.Model, StringComparer.Ordinal).ToList();
    }

    /// <summary>Everything from <paramref name="since"/> on, which should be a midnight so that no day is told by half.</summary>
    /// <param name="home">Whose logs; the user's own by default.</param>
    public static IReadOnlyList<AgentTokens> Read(DateTimeOffset since, string? home = null, CancellationToken cancellation = default)
    {
        var own = home == null;
        home ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string? Set(string name) => own && Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;

        var totals = new Totals();
        Claude(ClaudeFolders(home, Set("CLAUDE_CONFIG_DIR")), since, totals, cancellation);
        var codex = Set("CODEX_HOME") ?? Path.Combine(home, ".codex");
        Codex([Path.Combine(codex, "sessions"), Path.Combine(codex, "archived_sessions")], since, totals, cancellation);
        Kimi(Path.Combine(home, ".kimi-code", "sessions"), since, totals, cancellation);
        Muse(Path.Combine(Set("XDG_DATA_HOME") ?? Path.Combine(home, ".local", "share"), "muse", "sessions"), since, totals, cancellation);
        Antigravity(AntigravityFolders(home, Set("T3CODE_HOME")), since, totals, cancellation);
        return totals.Rows;
    }

    // ---- Files ------------------------------------------------------------------

    private static readonly EnumerationOptions Deep = new() { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };

    private static IEnumerable<string> Files(string folder, string pattern, DateTimeOffset since) =>
        !Directory.Exists(folder) ? [] : Directory.EnumerateFiles(folder, pattern, Deep).Where(path => Touched(path, since));

    private static bool Touched(string path, DateTimeOffset since)
    {
        try { return File.GetLastWriteTimeUtc(path) >= since.UtcDateTime; }
        catch (IOException) { return false; }
    }

    /// <summary>The lines holding every one of the needles, as JSON. One still being written is passed over.</summary>
    private static IEnumerable<JsonElement> Lines(string path, CancellationToken cancellation, params string[] needles)
    {
        StreamReader reader;
        try { reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16), Encoding.UTF8); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { yield break; }

        using (reader)
        {
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                string? line;
                try { line = reader.ReadLine(); }
                catch (IOException) { yield break; }
                if (line == null) yield break;
                if (!needles.All(needle => line.Contains(needle, StringComparison.Ordinal))) continue;

                JsonElement root;
                try
                {
                    using var document = JsonDocument.Parse(line);
                    root = document.RootElement.Clone();
                }
                catch (JsonException) { continue; }
                if (root.ValueKind == JsonValueKind.Object) yield return root;
            }
        }
    }

    private static JsonElement? Get(JsonElement? json, params string[] path)
    {
        foreach (var name in path)
        {
            if (json is not { ValueKind: JsonValueKind.Object } here || !here.TryGetProperty(name, out var next)) return null;
            json = next;
        }
        return json;
    }

    private static string? Text(JsonElement? json, params string[] path) =>
        Get(json, path) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static long Count(JsonElement? json, params string[] path) =>
        Get(json, path) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var number) && number is > 0 and < 1e17 ? (long)number : 0;

    private static DateTimeOffset? Time(JsonElement json, string name) =>
        DateTimeOffset.TryParse(Text(json, name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;

    // ---- Claude Code --------------------------------------------------------------

    /// <summary>The usual folder, the one it was told to use, and any beside it (".claude-work").</summary>
    private static IReadOnlyList<string> ClaudeFolders(string home, string? told)
    {
        var folders = new List<string> { Path.Combine(home, ".claude") };
        if (Directory.Exists(home))
        {
            folders.AddRange(Directory.EnumerateDirectories(home, ".claude*").Where(path => Path.GetFileName(path) is { Length: > 8 } name && name[7] is '-' or '_').Order(StringComparer.Ordinal));
        }
        if (told != null) folders.Add(told);
        return folders.Select(folder => Path.GetFullPath(Path.Combine(folder, "projects"))).Distinct().Where(Directory.Exists).ToList();
    }

    private static void Claude(IReadOnlyList<string> folders, DateTimeOffset since, Totals totals, CancellationToken cancellation)
    {
        // An answer is logged again with each of its parts, and in the logs of a
        // resumed session: the fullest line of each counts, once.
        var answers = new Dictionary<string, (DateTimeOffset At, string Model, JsonElement Usage)>(StringComparer.Ordinal);
        foreach (var line in folders.SelectMany(folder => Files(folder, "*.jsonl", since)).SelectMany(path => Lines(path, cancellation, "\"usage\"", "\"assistant\"")))
        {
            if (Text(line, "type") != "assistant" || Get(line, "message", "usage") is not { ValueKind: JsonValueKind.Object } usage) continue;
            if (Time(line, "timestamp") is not { } at || at < since || Text(line, "message", "model") is not { } model || model == "<synthetic>") continue;
            var id = Text(line, "message", "id") + "|" + Text(line, "requestId");
            if (!answers.TryGetValue(id, out var known) || Count(usage, "output_tokens") > Count(known.Usage, "output_tokens")) answers[id] = (at, model, usage);
        }

        foreach (var (at, model, usage) in answers.Values)
        {
            // Now and then a line gives a longer-lived part larger than the whole.
            var longer = Count(usage, "cache_creation", "ephemeral_1h_input_tokens");
            totals.Add(at, "claude", model, Count(usage, "input_tokens"), Count(usage, "cache_read_input_tokens"),
                Math.Max(Count(usage, "cache_creation_input_tokens"), longer), longer, Count(usage, "output_tokens"));
        }
    }

    // ---- Codex ----------------------------------------------------------------------

    private static void Codex(IReadOnlyList<string> folders, DateTimeOffset since, Totals totals, CancellationToken cancellation)
    {
        // A session is in one of the two; while it is being moved, once is enough.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in folders.SelectMany(folder => Files(folder, "*.jsonl", since)))
        {
            if (!seen.Add(Path.GetFileName(path))) continue;
            var model = "codex";
            long? before = null;
            foreach (var line in Lines(path, cancellation, "\"payload\""))
            {
                if (Text(line, "type") == "turn_context") model = Text(line, "payload", "model") ?? model;
                if (Text(line, "payload", "type") != "token_count" || Get(line, "payload", "info", "last_token_usage") is not { ValueKind: JsonValueKind.Object } usage) continue;

                // The same count is told again when only the limits changed.
                if (Get(line, "payload", "info", "total_token_usage", "total_tokens") is { ValueKind: JsonValueKind.Number })
                {
                    var all = Count(line, "payload", "info", "total_token_usage", "total_tokens");
                    if (all == before) continue;
                    before = all;
                }
                if (Time(line, "timestamp") is not { } at || at < since) continue;
                var (cached, written) = (Count(usage, "cached_input_tokens"), Count(usage, "cache_write_input_tokens"));
                totals.Add(at, "chatgpt", model, Math.Max(0, Count(usage, "input_tokens") - cached - written), cached, written, 0, Count(usage, "output_tokens"));
            }
        }
    }

    // ---- Kimi Code and Muse -----------------------------------------------------------

    private static void Kimi(string folder, DateTimeOffset since, Totals totals, CancellationToken cancellation)
    {
        foreach (var line in Files(folder, "*.jsonl", since).SelectMany(path => Lines(path, cancellation, "\"usage.record\"")))
        {
            if (Text(line, "type") != "usage.record" || Get(line, "usage") is not { ValueKind: JsonValueKind.Object } usage) continue;
            var at = DateTimeOffset.FromUnixTimeMilliseconds(Math.Min(Count(line, "time"), 4_000_000_000_000));
            if (at < since) continue;
            var model = (Text(line, "model") ?? "kimi").Split('/')[^1];
            totals.Add(at, "kimi", model.StartsWith("kimi", StringComparison.Ordinal) ? model : "kimi-" + model,
                Count(usage, "inputOther"), Count(usage, "inputCacheRead"), Count(usage, "inputCacheCreation"), 0, Count(usage, "output"));
        }
    }

    private static void Muse(string folder, DateTimeOffset since, Totals totals, CancellationToken cancellation)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in Files(folder, "*.jsonl", since).SelectMany(path => Lines(path, cancellation, "\"model_completed\"")))
        {
            if (Get(line, "payload", "event") is not { } done || Text(done, "kind") != "model_completed" || Get(done, "usage") is not { ValueKind: JsonValueKind.Object } usage) continue;
            var at = DateTimeOffset.FromUnixTimeMilliseconds(Math.Min(Count(line, "recorded_at") / 1000, 4_000_000_000_000));
            if (at < since || (Text(line, "id") is { } id && !seen.Add(id))) continue;
            var (cached, written) = (Count(usage, "cached_tokens"), Count(usage, "cache_write_tokens"));
            totals.Add(at, "muse", Text(done, "model") ?? "muse", Math.Max(0, Count(usage, "input_tokens") - cached - written), cached, written, 0, Count(usage, "output_tokens"));
        }
    }

    // ---- Antigravity --------------------------------------------------------------------

    /// <summary>Its own folder, and the homes T3 Code gives it when it starts it.</summary>
    private static IEnumerable<string> AntigravityFolders(string home, string? t3)
    {
        yield return Path.Combine(home, ".gemini", "antigravity-cli", "conversations");
        var homes = Path.Combine(t3 ?? Path.Combine(home, ".t3"), "userdata", "providers", "antigravity");
        if (!Directory.Exists(homes)) yield break;
        foreach (var one in Directory.EnumerateDirectories(homes)) yield return Path.Combine(one, "antigravity-acp", "conversations");
    }

    /// <summary>
    /// A small database for each conversation, its records in protobuf. A step tells
    /// the time and the tokens of the answer behind it, the generation of the same
    /// id the model's name.
    /// </summary>
    private static void Antigravity(IEnumerable<string> folders, DateTimeOffset since, Totals totals, CancellationToken cancellation)
    {
        var answers = new Dictionary<string, (long At, long Kind, long Input, long Cached, long Output, string? Model)>(StringComparer.Ordinal);
        var names = new Dictionary<long, string>();
        foreach (var path in folders.SelectMany(folder => Files(folder, "*.db", DateTimeOffset.MinValue)))
        {
            cancellation.ThrowIfCancellationRequested();
            // The newest records can still be in the file beside it.
            if (!Touched(path, since) && !(File.Exists(path + "-wal") && Touched(path + "-wal", since))) continue;
            using var database = Sqlite.Open(path);
            if (database == null) continue;

            foreach (var step in database.Blobs("SELECT metadata FROM steps WHERE metadata IS NOT NULL"))
            {
                if (Proto.Bytes(step, 9) is not { } usage || Proto.Number(Proto.Bytes(step, 1), 1) is not { } at) continue;
                if ((Proto.Text(usage, 11) ?? Proto.Text(usage, 7)) is not { } id) continue;
                var (input, cached, output) = (Proto.Number(usage, 2) ?? 0, Proto.Number(usage, 5) ?? 0, Proto.Number(usage, 3) ?? 0);
                var known = answers.GetValueOrDefault(id);
                if (known.At == 0 || input + cached + output > known.Input + known.Cached + known.Output)
                {
                    answers[id] = (known.At == 0 ? at : known.At, Proto.Number(usage, 1) ?? 0, input, cached, output, known.Model);
                }
            }

            foreach (var record in database.Blobs("SELECT data FROM gen_metadata WHERE data IS NOT NULL"))
            {
                if (Proto.Bytes(record, 1) is not { } made || Proto.Text(made, 19) is not { Length: > 0 and < 100 } model || Proto.Bytes(made, 4) is not { } usage) continue;
                if (Proto.Number(usage, 1) is { } kind) names[kind] = model;
                if ((Proto.Text(usage, 11) ?? Proto.Text(usage, 7)) is { } id && answers.TryGetValue(id, out var answer)) answers[id] = answer with { Model = model };
            }
        }

        foreach (var answer in answers.Values)
        {
            var at = DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(answer.At, 0, 4_000_000_000));
            if (at < since) continue;
            totals.Add(at, "antigravity", answer.Model ?? names.GetValueOrDefault(answer.Kind, "gemini"), answer.Input, answer.Cached, 0, 0, answer.Output);
        }
    }
}

/// <summary>Just enough of protobuf to take single fields out of a record nobody published.</summary>
internal static class Proto
{
    public static byte[]? Bytes(byte[]? record, int field) => Find(record, field, 2) is { } found ? record![found.Start..found.End] : null;

    public static long? Number(byte[]? record, int field) => Find(record, field, 0)?.Value;

    public static string? Text(byte[]? record, int field) =>
        Bytes(record, field) is { Length: > 0 } bytes && bytes.All(letter => letter is > 31 and < 127) ? Encoding.ASCII.GetString(bytes) : null;

    private static (int Start, int End, long Value)? Find(byte[]? record, int field, int kind)
    {
        if (record == null) return null;
        var at = 0;
        while (at < record.Length)
        {
            if (Varint(record, ref at) is not { } tag) return null;
            var (its, wire) = ((int)(tag >> 3), (int)(tag & 7));
            switch (wire)
            {
                case 0:
                    if (Varint(record, ref at) is not { } value) return null;
                    if (its == field && kind == 0) return (0, 0, value);
                    break;
                case 1: at += 8; break;
                case 5: at += 4; break;
                case 2:
                    if (Varint(record, ref at) is not { } length || length < 0 || length > record.Length - at) return null;
                    if (its == field && kind == 2) return (at, at + (int)length, 0);
                    at += (int)length;
                    break;
                default: return null;
            }
        }
        return null;
    }

    private static long? Varint(byte[] record, ref int at)
    {
        ulong value = 0;
        for (var shift = 0; shift < 64 && at < record.Length; shift += 7)
        {
            var part = record[at++];
            value |= (ulong)(part & 127) << shift;
            if (part < 128) return (long)value;
        }
        return null;
    }
}
