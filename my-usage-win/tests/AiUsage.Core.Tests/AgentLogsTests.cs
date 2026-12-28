using System.Text;
using System.Text.Json;
using AiUsage.Data;
using AiUsage.Logs;

namespace AiUsage.Tests;

public class AgentLogsTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("usagetop-logs").FullName;

    public void Dispose() => Directory.Delete(_home, recursive: true);

    private void Write(string path, params string[] lines)
    {
        var full = Path.Combine(_home, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllLines(full, lines);
    }

    private AgentTokens Only(string provider) => Assert.Single(AgentLogs.Read(DateTimeOffset.UnixEpoch, _home), row => row.Provider == provider);

    private static string Claude(string id, int output, string at = "2026-12-20T12:00:00Z", string model = "claude-opus-5-6") =>
        $$$$$"""{"type":"assistant","timestamp":"{{{{{at}}}}}","requestId":"r","message":{"id":"{{{{{id}}}}}","model":"{{{{{model}}}}}","usage":{"input_tokens":1,"cache_read_input_tokens":100,"cache_creation_input_tokens":10,"cache_creation":{"ephemeral_1h_input_tokens":4},"output_tokens":{{{{{output}}}}}}}}""";

    [Fact]
    public void Claude_answers_count_once_at_their_fullest_in_every_folder()
    {
        Write(".claude/projects/a/1.jsonl", Claude("m1", 5), Claude("m1", 20), Claude("m2", 1), "{\"type\":\"user\",\"usage\":1,\"x\":\"assistant\"}", "{ half a line \"usage\" \"assistant\"");
        Write(".claude/projects/b/resumed.jsonl", Claude("m1", 20), Claude("m3", 7, model: "<synthetic>"));
        Write(".claude-work/projects/c/2.jsonl", Claude("m4", 3));
        Write(".claude.json.backup/projects/d/3.jsonl", Claude("m5", 1000));
        Assert.Equal(new AgentTokens("2026-12-20", "claude", "claude-opus-5-6", 3, 300, 30, 12, 24), Only("claude"));
    }

    [Fact]
    public void Only_what_is_new_is_told_again()
    {
        Write(".claude/projects/a/1.jsonl", Claude("old", 5), Claude("new", 7, "2026-12-26T12:00:00Z"));
        Assert.Equal("2026-12-26", Assert.Single(AgentLogs.Read(DateTimeOffset.Parse("2026-12-25T00:00:00Z"), _home)).Day);
    }

    [Fact]
    public void Codex_repeats_a_count_when_only_the_limits_changed()
    {
        static string Tokens(int total, int last) =>
            $$$$$"""{"timestamp":"2026-12-20T12:00:00Z","type":"event_msg","payload":{"type":"token_count","info":{"total_token_usage":{"total_tokens":{{{{{total}}}}}},"last_token_usage":{"input_tokens":{{{{{last}}}}},"cached_input_tokens":60,"output_tokens":5}}}}""";
        string[] session = ["""{"type":"turn_context","payload":{"model":"gpt-6.3-astra"}}""", Tokens(105, 100), Tokens(105, 100), Tokens(210, 100)];
        Write(".codex/sessions/2026/12/20/one.jsonl", session);
        Write(".codex/archived_sessions/one.jsonl", session);
        Write(".codex/archived_sessions/two.jsonl", session);
        Assert.Equal(new AgentTokens("2026-12-20", "chatgpt", "gpt-6.3-astra", 160, 240, 0, 0, 20), Only("chatgpt"));
    }

    [Fact]
    public void Kimi_and_Muse_tell_every_answer()
    {
        Write(".kimi-code/sessions/w/s/agents/main/wire.jsonl", """{"type":"usage.record","model":"kimi-code/k3.1-pro","time":1797768000000,"usage":{"inputOther":2,"output":3,"inputCacheRead":4,"inputCacheCreation":5}}""");
        Write(".local/share/muse/sessions/2026/12/20/s/session.jsonl",
            """{"id":"a","recorded_at":1797768000000000,"payload":{"event":{"kind":"model_completed","model":"muse-wonder-1.0","usage":{"input_tokens":100,"cached_tokens":90,"cache_write_tokens":0,"output_tokens":7}}}}""",
            """{"id":"b","recorded_at":1797768000000000,"payload":{"event":{"kind":"goal_usage_attribution","was":"model_completed"}}}""");
        Assert.Equal(new AgentTokens("2026-12-20", "kimi", "kimi-k3.1-pro", 2, 4, 5, 0, 3), Only("kimi"));
        Assert.Equal(new AgentTokens("2026-12-20", "muse", "muse-wonder-1.0", 10, 90, 0, 0, 7), Only("muse"));
    }

    [Fact]
    public void Single_fields_are_found_in_a_record()
    {
        // 1: { 1: 300 }, 5 as fixed32, 9: { 2: 7, 11: "abc" }
        byte[] record = [0x0A, 3, 0x08, 0xAC, 0x02, 0x2D, 1, 2, 3, 4, 0x4A, 7, 0x10, 7, 0x5A, 3, (byte)'a', (byte)'b', (byte)'c'];
        Assert.Equal(300, Proto.Number(Proto.Bytes(record, 1), 1));
        Assert.Equal((7L, "abc"), (Proto.Number(Proto.Bytes(record, 9), 2), Proto.Text(Proto.Bytes(record, 9), 11)));
        Assert.Null(Proto.Bytes(record, 3));
        Assert.Null(Proto.Bytes(record[..14], 9));
        Assert.Null(Proto.Number([0xFF, 0xFF], 1));
    }

    [Fact]
    public void A_report_names_the_machine_and_nothing_of_its_files()
    {
        var body = ServerClient.WorkBody("PC", [new("2026-12-20", "claude", "claude-opus-5-6", 1, 2, 3, 1, 4), new("2026-12-20", "claude", new string('x', 200), 1, 2, 3, 1, 4)]);
        Assert.Equal("""{"machine":"PC","days":[{"day":"2026-12-20","provider":"claude","model":"claude-opus-5-6","input":1,"cached":2,"written":3,"writtenLong":1,"output":4}]}""", body);
    }

    [Fact]
    public void Codex_prefers_token_usage_record_and_deduplicates_t3_samples()
    {
        static string Rec(string id, int inp, int cached, int output) =>
            $$$$$"""{"timestamp":"2026-12-20T12:00:00Z","type":"token_usage_record","payload":{"response_id":"{{{{{id}}}}}","model":"gpt-6.3-astra","usage":{"input_tokens":{{{{{inp}}}}},"cached_input_tokens":{{{{{cached}}}}},"output_tokens":{{{{{output}}}}}}}}""";
        Write(".codex/sessions/2026/12/20/s.jsonl",
            Rec("r1", 100, 60, 5),
            """{"timestamp":"2026-12-20T12:00:01Z","type":"event_msg","payload":{"type":"token_count","info":{"total_token_usage":{"total_tokens":105},"last_token_usage":{"input_tokens":100,"cached_input_tokens":60,"output_tokens":5}}}}""");
        Write(".t3/userdata/usage/codex-samples/abc/s.jsonl", Rec("r1", 100, 60, 5), Rec("r2", 200, 150, 10));
        Assert.Equal(new AgentTokens("2026-12-20", "chatgpt", "gpt-6.3-astra", 90, 210, 0, 0, 15), Only("chatgpt"));
    }

    [Fact]
    public void Incremental_cache_skips_unchanged_files_and_picks_up_edits()
    {
        Write(".claude/projects/a/1.jsonl", Claude("m1", 5));
        var cache = new AgentLogs.Cache();
        var (first, changed1) = AgentLogs.ReadIncremental(DateTimeOffset.UnixEpoch, cache, _home);
        Assert.True(changed1);
        Assert.Equal(116, Assert.Single(first).Total);

        var (second, changed2) = AgentLogs.ReadIncremental(DateTimeOffset.UnixEpoch, cache, _home);
        Assert.False(changed2);
        Assert.Empty(second);

        Write(".claude/projects/a/1.jsonl", Claude("m1", 5), Claude("m2", 10));
        var (third, changed3) = AgentLogs.ReadIncremental(DateTimeOffset.UnixEpoch, cache, _home);
        Assert.True(changed3);
        Assert.Equal(237, Assert.Single(third).Total);
    }

    [Fact]
    public void A_new_server_or_old_version_is_told_everything_and_a_known_one_the_last_days()
    {
        var file = Path.Combine(_home, "tokens.json");
        var report = new TokenReport(file);
        Assert.Equal(DateTimeOffset.UnixEpoch, report.Since("https://a"));
        // Version 0/1 triggers a one-time backfill.
        File.WriteAllText(file, JsonSerializer.Serialize(new { Server = "https://a", At = new DateTimeOffset(new DateTime(2026, 12, 20, 15, 0, 0, DateTimeKind.Local)) }));
        Assert.Equal(DateTimeOffset.UnixEpoch, report.Since("https://a"));
        File.WriteAllText(file, JsonSerializer.Serialize(new { Server = "https://a", At = new DateTimeOffset(new DateTime(2026, 12, 20, 15, 0, 0, DateTimeKind.Local)), Version = 2 }));
        Assert.Equal(new DateTime(2026, 12, 18), report.Since("https://a").LocalDateTime);
        Assert.Equal(DateTimeOffset.UnixEpoch, report.Since("https://b"));
        File.WriteAllText(file, "half");
        Assert.Equal(DateTimeOffset.UnixEpoch, report.Since("https://a"));
    }
}
