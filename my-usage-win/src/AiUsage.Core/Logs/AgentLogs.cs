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

    internal readonly record struct Stamp(long Length, long Mtime, long WalLength = 0, long WalMtime = 0);

    internal readonly record struct Answer(string Id, DateTimeOffset At, string Model, long Input, long Cached, long Written, long WrittenLong, long Output, long Kind = 0);

    /// <summary>
    /// Keeps per-file parsed answers between scans so unchanged files are only stat'd
    /// (~1 ms when idle) while preserving exact cross-file deduplication for resumed
    /// Claude sessions, Codex samples and forked Antigravity DBs.
    /// </summary>
    public sealed class Cache
    {
        internal readonly Dictionary<string, (Stamp Stamp, List<Answer> Answers, Dictionary<long, string>? Names)> Files = new(StringComparer.Ordinal);
        internal string? Fingerprint;
    }

    /// <summary>Everything from <paramref name="since"/> on, which should be a midnight so that no day is told by half.</summary>
    /// <param name="home">Whose logs; the user's own by default.</param>
    public static IReadOnlyList<AgentTokens> Read(DateTimeOffset since, string? home = null, CancellationToken cancellation = default) =>
        ReadIncremental(since, null, home, cancellation).Rows;

    /// <summary>
    /// Like <see cref="Read"/>, but skips unchanged files using <paramref name="cache"/>.
    /// Returns <c>Changed = false</c> without opening any log file when nothing on disk changed.
    /// </summary>
    public static (IReadOnlyList<AgentTokens> Rows, bool Changed) ReadIncremental(
        DateTimeOffset since, Cache? cache, string? home = null, CancellationToken cancellation = default)
    {
        var own = home == null;
        home ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string? Set(string name) => own && Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;

        var t3 = Set("T3CODE_HOME") ?? Path.Combine(home, ".t3");
        var codex = Set("CODEX_HOME") ?? Path.Combine(home, ".codex");
        var claudeFiles = StampFiles(ClaudeFolders(home, Set("CLAUDE_CONFIG_DIR")), "*.jsonl", since, wal: false);
        var codexFiles = StampFiles([Path.Combine(codex, "sessions"), Path.Combine(codex, "archived_sessions"), Path.Combine(t3, "userdata", "usage", "codex-samples")], "*.jsonl", since, wal: false);
        var kimiFiles = StampFiles([Path.Combine(home, ".kimi-code", "sessions")], "*.jsonl", since, wal: false);
        var museFiles = StampFiles([Path.Combine(Set("XDG_DATA_HOME") ?? Path.Combine(home, ".local", "share"), "muse", "sessions")], "*.jsonl", since, wal: false);
        var agFiles = StampFiles(AntigravityFolders(home, t3), "*.db", since, wal: true);

        if (cache != null)
        {
            var fp = BuildFingerprint(since, claudeFiles, codexFiles, kimiFiles, museFiles, agFiles);
            if (fp == cache.Fingerprint) return ([], false);
            cache.Fingerprint = fp;
        }

        var active = cache == null ? null : new HashSet<string>(StringComparer.Ordinal);
        void Track(IEnumerable<(string Path, Stamp Stamp)> list) { if (active != null) foreach (var item in list) active.Add(item.Path); }
        Track(claudeFiles); Track(codexFiles); Track(kimiFiles); Track(museFiles); Track(agFiles);

        var totals = new Totals();
        Claude(claudeFiles, since, cache, totals, cancellation);
        Codex(codexFiles, since, cache, totals, cancellation);
        Kimi(kimiFiles, since, cache, totals, cancellation);
        Muse(museFiles, since, cache, totals, cancellation);
        Antigravity(agFiles, since, cache, totals, cancellation);

        if (cache != null && active != null)
        {
            foreach (var gone in cache.Files.Keys.Where(path => !active.Contains(path)).ToList()) cache.Files.Remove(gone);
        }
        return (totals.Rows, true);
    }

    // ---- Files ------------------------------------------------------------------

    private static readonly EnumerationOptions Deep = new() { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };

    private static List<(string Path, Stamp Stamp)> StampFiles(IEnumerable<string> folders, string pattern, DateTimeOffset since, bool wal)
    {
        var result = new List<(string, Stamp)>();
        var cutoff = since.UtcDateTime;
        foreach (var folder in folders)
        {
            if (!Directory.Exists(folder)) continue;
            foreach (var path in Directory.EnumerateFiles(folder, pattern, Deep))
            {
                try
                {
                    var info = new FileInfo(path);
                    var mtime = info.LastWriteTimeUtc;
                    long walLen = 0, walTicks = 0;
                    if (wal)
                    {
                        var walPath = path + "-wal";
                        if (File.Exists(walPath))
                        {
                            var walInfo = new FileInfo(walPath);
                            walLen = walInfo.Length;
                            walTicks = walInfo.LastWriteTimeUtc.Ticks;
                            if (walInfo.LastWriteTimeUtc > mtime) mtime = walInfo.LastWriteTimeUtc;
                        }
                    }
                    if (mtime < cutoff) continue;
                    result.Add((path, new Stamp(info.Length, info.LastWriteTimeUtc.Ticks, walLen, walTicks)));
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        return result;
    }

    private static string BuildFingerprint(DateTimeOffset since, params List<(string Path, Stamp Stamp)>[] groups)
    {
        var sb = new StringBuilder();
        sb.Append(since.UtcTicks).Append('|');
        foreach (var group in groups)
        {
            sb.Append(group.Count).Append(':');
            foreach (var (path, s) in group)
            {
                sb.Append(path).Append('=').Append(s.Length).Append(',').Append(s.Mtime);
                if (s.WalLength != 0 || s.WalMtime != 0) sb.Append(',').Append(s.WalLength).Append(',').Append(s.WalMtime);
                sb.Append(';');
            }
        }
        return sb.ToString();
    }

    private static (List<Answer> Answers, Dictionary<long, string>? Names) Cached(
        Cache? cache, string path, Stamp stamp, Func<(List<Answer>, Dictionary<long, string>?)> parse)
    {
        if (cache != null && cache.Files.TryGetValue(path, out var hit) && hit.Stamp == stamp) return (hit.Answers, hit.Names);
        var parsed = parse();
        if (cache != null) cache.Files[path] = (stamp, parsed.Item1, parsed.Item2);
        return parsed;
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

    private static void Claude(List<(string Path, Stamp Stamp)> files, DateTimeOffset since, Cache? cache, Totals totals, CancellationToken cancellation)
    {
        // An answer is logged again with each of its parts, and in the logs of a
        // resumed session: the fullest line of each counts, once.
        var answers = new Dictionary<string, Answer>(StringComparer.Ordinal);
        foreach (var (path, stamp) in files)
        {
            var (list, _) = Cached(cache, path, stamp, () =>
            {
                var local = new Dictionary<string, Answer>(StringComparer.Ordinal);
                foreach (var line in Lines(path, cancellation, "\"usage\"", "\"assistant\""))
                {
                    if (Text(line, "type") != "assistant" || Get(line, "message", "usage") is not { ValueKind: JsonValueKind.Object } usage) continue;
                    if (Time(line, "timestamp") is not { } at || Text(line, "message", "model") is not { } model || model == "<synthetic>") continue;
                    var id = Text(line, "message", "id") + "|" + Text(line, "requestId");
                    var output = Count(usage, "output_tokens");
                    if (local.TryGetValue(id, out var known) && known.Output >= output) continue;
                    var longer = Count(usage, "cache_creation", "ephemeral_1h_input_tokens");
                    local[id] = new Answer(id, at, model, Count(usage, "input_tokens"), Count(usage, "cache_read_input_tokens"),
                        Math.Max(Count(usage, "cache_creation_input_tokens"), longer), longer, output);
                }
                return (local.Values.ToList(), null);
            });
            foreach (var answer in list)
            {
                if (answer.At < since) continue;
                if (!answers.TryGetValue(answer.Id, out var known) || answer.Output > known.Output) answers[answer.Id] = answer;
            }
        }

        foreach (var a in answers.Values) totals.Add(a.At, "claude", a.Model, a.Input, a.Cached, a.Written, a.WrittenLong, a.Output);
    }

    // ---- Codex ----------------------------------------------------------------------

    private static void Codex(List<(string Path, Stamp Stamp)> files, DateTimeOffset since, Cache? cache, Totals totals, CancellationToken cancellation)
    {
        // A session is in one of sessions / archived_sessions; codex-samples is deduplicated by response_id.
        var seenFiles = new HashSet<string>(StringComparer.Ordinal);
        var seenResponses = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, stamp) in files)
        {
            var isSample = path.Contains("codex-samples", StringComparison.OrdinalIgnoreCase);
            if (!isSample && !seenFiles.Add(Path.GetFileName(path))) continue;
            var (list, _) = Cached(cache, path, stamp, () =>
            {
                var model = "codex";
                long? before = null;
                var records = new List<Answer>();
                var counts = new List<Answer>();
                foreach (var line in Lines(path, cancellation, "\"payload\""))
                {
                    var type = Text(line, "type");
                    if (type == "turn_context") model = Text(line, "payload", "model") ?? model;
                    if (type == "token_usage_record" && Get(line, "payload", "usage") is { ValueKind: JsonValueKind.Object } recUsage && Time(line, "timestamp") is { } recAt)
                    {
                        var (cached, written) = (Count(recUsage, "cached_input_tokens"), Count(recUsage, "cache_write_input_tokens"));
                        records.Add(new Answer(Text(line, "payload", "response_id") ?? "", recAt, Text(line, "payload", "model") ?? model,
                            Math.Max(0, Count(recUsage, "input_tokens") - cached - written), cached, written, 0, Count(recUsage, "output_tokens")));
                        continue;
                    }
                    if (Text(line, "payload", "type") != "token_count" || Get(line, "payload", "info", "last_token_usage") is not { ValueKind: JsonValueKind.Object } usage) continue;

                    // The same count is told again when only the limits changed.
                    if (Get(line, "payload", "info", "total_token_usage", "total_tokens") is { ValueKind: JsonValueKind.Number })
                    {
                        var all = Count(line, "payload", "info", "total_token_usage", "total_tokens");
                        if (all == before) continue;
                        before = all;
                    }
                    if (Time(line, "timestamp") is not { } at) continue;
                    var (c, w) = (Count(usage, "cached_input_tokens"), Count(usage, "cache_write_input_tokens"));
                    counts.Add(new Answer("", at, model, Math.Max(0, Count(usage, "input_tokens") - c - w), c, w, 0, Count(usage, "output_tokens")));
                }
                return (records.Count > 0 ? records : counts, null);
            });
            foreach (var a in list)
            {
                if (a.At < since) continue;
                if (a.Id.Length > 0 && !seenResponses.Add(a.Id)) continue;
                totals.Add(a.At, "chatgpt", a.Model, a.Input, a.Cached, a.Written, 0, a.Output);
            }
        }
    }

    // ---- Kimi Code and Muse -----------------------------------------------------------

    private static void Kimi(List<(string Path, Stamp Stamp)> files, DateTimeOffset since, Cache? cache, Totals totals, CancellationToken cancellation)
    {
        foreach (var (path, stamp) in files)
        {
            var (list, _) = Cached(cache, path, stamp, () =>
            {
                var found = new List<Answer>();
                foreach (var line in Lines(path, cancellation, "\"usage.record\""))
                {
                    if (Text(line, "type") != "usage.record" || Get(line, "usage") is not { ValueKind: JsonValueKind.Object } usage) continue;
                    var at = DateTimeOffset.FromUnixTimeMilliseconds(Math.Min(Count(line, "time"), 4_000_000_000_000));
                    var model = (Text(line, "model") ?? "kimi").Split('/')[^1];
                    found.Add(new Answer("", at, model.StartsWith("kimi", StringComparison.Ordinal) ? model : "kimi-" + model,
                        Count(usage, "inputOther"), Count(usage, "inputCacheRead"), Count(usage, "inputCacheCreation"), 0, Count(usage, "output")));
                }
                return (found, null);
            });
            foreach (var a in list) if (a.At >= since) totals.Add(a.At, "kimi", a.Model, a.Input, a.Cached, a.Written, 0, a.Output);
        }
    }

    private static void Muse(List<(string Path, Stamp Stamp)> files, DateTimeOffset since, Cache? cache, Totals totals, CancellationToken cancellation)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, stamp) in files)
        {
            var (list, _) = Cached(cache, path, stamp, () =>
            {
                var found = new List<Answer>();
                foreach (var line in Lines(path, cancellation, "\"model_completed\""))
                {
                    if (Get(line, "payload", "event") is not { } done || Text(done, "kind") != "model_completed" || Get(done, "usage") is not { ValueKind: JsonValueKind.Object } usage) continue;
                    var at = DateTimeOffset.FromUnixTimeMilliseconds(Math.Min(Count(line, "recorded_at") / 1000, 4_000_000_000_000));
                    var (cached, written) = (Count(usage, "cached_tokens"), Count(usage, "cache_write_tokens"));
                    found.Add(new Answer(Text(line, "id") ?? "", at, Text(done, "model") ?? "muse",
                        Math.Max(0, Count(usage, "input_tokens") - cached - written), cached, written, 0, Count(usage, "output_tokens")));
                }
                return (found, null);
            });
            foreach (var a in list)
            {
                if (a.At < since || (a.Id.Length > 0 && !seen.Add(a.Id))) continue;
                totals.Add(a.At, "muse", a.Model, a.Input, a.Cached, a.Written, 0, a.Output);
            }
        }
    }

    // ---- Antigravity --------------------------------------------------------------------

    /// <summary>Its own folder, and the homes T3 Code gives it when it starts it.</summary>
    private static IEnumerable<string> AntigravityFolders(string home, string t3)
    {
        yield return Path.Combine(home, ".gemini", "antigravity-cli", "conversations");
        var homes = Path.Combine(t3, "userdata", "providers", "antigravity");
        if (!Directory.Exists(homes)) yield break;
        foreach (var one in Directory.EnumerateDirectories(homes)) yield return Path.Combine(one, "antigravity-acp", "conversations");
    }

    /// <summary>
    /// A small database for each conversation, its records in protobuf. A step tells
    /// the time and the tokens of the answer behind it, the generation of the same
    /// id the model's name.
    /// </summary>
    private static void Antigravity(List<(string Path, Stamp Stamp)> files, DateTimeOffset since, Cache? cache, Totals totals, CancellationToken cancellation)
    {
        var answers = new Dictionary<string, Answer>(StringComparer.Ordinal);
        var names = new Dictionary<long, string>();
        foreach (var (path, stamp) in files)
        {
            cancellation.ThrowIfCancellationRequested();
            var (list, localNames) = Cached(cache, path, stamp, () =>
            {
                var local = new Dictionary<string, Answer>(StringComparer.Ordinal);
                var map = new Dictionary<long, string>();
                using var database = Sqlite.Open(path);
                if (database == null) return ([], map);

                foreach (var step in database.Blobs("SELECT metadata FROM steps WHERE metadata IS NOT NULL"))
                {
                    if (Proto.Bytes(step, 9) is not { } usage || Proto.Number(Proto.Bytes(step, 1), 1) is not { } atSeconds) continue;
                    if ((Proto.Text(usage, 11) ?? Proto.Text(usage, 7)) is not { } id) continue;
                    var (input, cached, output) = (Proto.Number(usage, 2) ?? 0, Proto.Number(usage, 5) ?? 0, Proto.Number(usage, 3) ?? 0);
                    var at = DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(atSeconds, 0, 4_000_000_000));
                    if (!local.TryGetValue(id, out var known) || input + cached + output > known.Input + known.Cached + known.Output)
                    {
                        local[id] = new Answer(id, known.Id != null ? known.At : at, known.Model ?? "", input, cached, 0, 0, output, Proto.Number(usage, 1) ?? 0);
                    }
                }

                foreach (var record in database.Blobs("SELECT data FROM gen_metadata WHERE data IS NOT NULL"))
                {
                    if (Proto.Bytes(record, 1) is not { } made || Proto.Text(made, 19) is not { Length: > 0 and < 100 } model || Proto.Bytes(made, 4) is not { } usage) continue;
                    if (Proto.Number(usage, 1) is { } kind) map[kind] = model;
                    if ((Proto.Text(usage, 11) ?? Proto.Text(usage, 7)) is { } id && local.TryGetValue(id, out var answer)) local[id] = answer with { Model = model };
                }
                return (local.Values.ToList(), map);
            });

            if (localNames != null) foreach (var (k, v) in localNames) names[k] = v;
            foreach (var answer in list)
            {
                if (!answers.TryGetValue(answer.Id, out var known) || answer.Input + answer.Cached + answer.Output > known.Input + known.Cached + known.Output)
                {
                    answers[answer.Id] = known.Id != null
                        ? answer with { At = known.At, Model = answer.Model.Length > 0 ? answer.Model : known.Model }
                        : answer;
                }
                else if (known.Model.Length == 0 && answer.Model.Length > 0)
                {
                    answers[answer.Id] = known with { Model = answer.Model };
                }
            }
        }

        foreach (var answer in answers.Values)
        {
            if (answer.At < since) continue;
            var model = answer.Model.Length > 0 ? answer.Model : names.GetValueOrDefault(answer.Kind, "gemini");
            totals.Add(answer.At, "antigravity", model, answer.Input, answer.Cached, 0, 0, answer.Output);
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
