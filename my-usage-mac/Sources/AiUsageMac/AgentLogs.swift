import Foundation
import SQLite3

/// What one model took on one day, in this Mac's time. `writtenLong` is part of `written`.
struct AgentTokens: Hashable {
    let day: String
    let provider: String
    let model: String
    var input = 0
    var cached = 0
    var written = 0
    var writtenLong = 0
    var output = 0

    var total: Int { input + cached + written + output }
}

/// The token counts the coding agents on this Mac leave in their own logs: Claude
/// Code, Codex, Antigravity, Muse and Kimi Code. Counts, days and model names are
/// all that is taken out; prompts, answers, files and projects are not looked at.
/// The Windows and Linux apps have the same reader in C# (AgentLogs.cs).
struct AgentLogs {
    private struct Key: Hashable { let day, provider, model: String }

    private let since: Date
    private let home: URL
    private let environment: [String: String]
    private var rows: [Key: AgentTokens] = [:]
    private let calendar = Calendar(identifier: .gregorian)

    /// Everything from `since` on, which should be a midnight so that no day is told by half.
    static func read(since: Date, home: URL = FileManager.default.homeDirectoryForCurrentUser,
                     environment: [String: String] = ProcessInfo.processInfo.environment) -> [AgentTokens] {
        var logs = AgentLogs(since: since, home: home, environment: environment)
        logs.claude()
        logs.codex()
        logs.kimi()
        logs.muse()
        logs.antigravity()
        return logs.rows.values.filter { $0.total > 0 }.sorted { ($0.day, $0.provider, $0.model) < ($1.day, $1.provider, $1.model) }
    }

    private init(since: Date, home: URL, environment: [String: String]) {
        self.since = since
        self.home = home
        self.environment = environment
    }

    private mutating func add(_ at: Date, _ provider: String, _ model: String, input: Int, cached: Int, written: Int = 0, writtenLong: Int = 0, output: Int) {
        let date = calendar.dateComponents([.year, .month, .day], from: at)
        let day = String(format: "%04d-%02d-%02d", date.year ?? 0, date.month ?? 0, date.day ?? 0)
        var row = rows[Key(day: day, provider: provider, model: model)] ?? AgentTokens(day: day, provider: provider, model: model)
        row.input += input
        row.cached += cached
        row.written += written
        row.writtenLong += writtenLong
        row.output += output
        rows[Key(day: day, provider: provider, model: model)] = row
    }

    private func folder(_ variable: String, or path: String) -> URL {
        if let set = environment[variable], !set.isEmpty { return URL(fileURLWithPath: set) }
        return home.appendingPathComponent(path)
    }

    // MARK: Files

    private func files(_ folder: URL, _ kind: String, since: Date) -> [URL] {
        guard let all = FileManager.default.enumerator(at: folder, includingPropertiesForKeys: [.contentModificationDateKey, .isRegularFileKey]) else { return [] }
        return all.compactMap { $0 as? URL }.filter { $0.pathExtension == kind && touched($0, since: since) }
    }

    private func touched(_ file: URL, since: Date) -> Bool {
        guard let values = try? file.resourceValues(forKeys: [.contentModificationDateKey, .isRegularFileKey]), values.isRegularFile == true else { return false }
        return (values.contentModificationDate ?? .distantPast) >= since
    }

    /// The lines holding every one of the needles, as JSON. One still being written is passed over.
    private func lines(_ file: URL, _ needles: String..., body: ([String: Any]) -> Void) {
        guard let data = try? Data(contentsOf: file, options: .alwaysMapped), !data.isEmpty else { return }
        let sought = needles.map { Array($0.utf8) }
        data.withUnsafeBytes { (bytes: UnsafeRawBufferPointer) in
            guard let base = bytes.baseAddress else { return }
            var at = 0
            while at < bytes.count {
                let end = memchr(base + at, 10, bytes.count - at).map { base.distance(to: UnsafeRawPointer($0)) } ?? bytes.count
                let length = end - at
                if sought.allSatisfy({ memmem(base + at, length, $0, $0.count) != nil }) {
                    autoreleasepool {
                        let line = Data(bytesNoCopy: UnsafeMutableRawPointer(mutating: base + at), count: length, deallocator: .none)
                        if let json = try? JSONSerialization.jsonObject(with: line) as? [String: Any] { body(json) }
                    }
                }
                at = end + 1
            }
        }
    }

    private static func count(_ json: [String: Any]?, _ name: String) -> Int {
        guard let number = (json?[name] as? NSNumber)?.doubleValue, number > 0, number < 1e17 else { return 0 }
        return Int(number)
    }

    private static let precise: ISO8601DateFormatter = {
        let format = ISO8601DateFormatter()
        format.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        return format
    }()
    private static let plain = ISO8601DateFormatter()

    private static func time(_ json: [String: Any]) -> Date? {
        guard let text = json["timestamp"] as? String else { return nil }
        // "2026-12-26T23:51:43.302Z", as all of them write it: a formatter takes far longer.
        let part = text.utf8.split(whereSeparator: { $0 < 48 || $0 > 57 }).prefix(6).map { $0.reduce(0) { $0 * 10 + Int($1) - 48 } }
        if text.hasSuffix("Z"), part.count == 6 {
            var when = tm()
            when.tm_year = Int32(clamping: part[0] - 1900)
            when.tm_mon = Int32(clamping: part[1] - 1)
            when.tm_mday = Int32(clamping: part[2])
            when.tm_hour = Int32(clamping: part[3])
            when.tm_min = Int32(clamping: part[4])
            when.tm_sec = Int32(clamping: part[5])
            return Date(timeIntervalSince1970: TimeInterval(timegm(&when)))
        }
        return precise.date(from: text) ?? plain.date(from: text)
    }

    // MARK: Claude Code

    /// The usual folder, the one it was told to use, and any beside it (".claude-work").
    private func claudeFolders() -> [URL] {
        let beside = ((try? FileManager.default.contentsOfDirectory(atPath: home.path)) ?? [])
            .filter { $0.hasPrefix(".claude-") || $0.hasPrefix(".claude_") }.sorted()
        var folders = ([".claude"] + beside).map { home.appendingPathComponent($0) }
        if let told = environment["CLAUDE_CONFIG_DIR"], !told.isEmpty { folders.append(URL(fileURLWithPath: told)) }
        var seen = Set<String>()
        return folders.map { $0.appendingPathComponent("projects").resolvingSymlinksInPath() }.filter { seen.insert($0.path).inserted }
    }

    private mutating func claude() {
        // An answer is logged again with each of its parts, and in the logs of a
        // resumed session: the fullest line of each counts, once.
        struct Answer { let at: Date; let model: String; let input, cached, written, writtenLong, output: Int }
        var answers: [String: Answer] = [:]
        for file in claudeFolders().flatMap({ files($0, "jsonl", since: since) }) {
            lines(file, "\"usage\"", "\"assistant\"") { line in
                guard line["type"] as? String == "assistant", let message = line["message"] as? [String: Any],
                      let usage = message["usage"] as? [String: Any], let model = message["model"] as? String, model != "<synthetic>",
                      let at = Self.time(line), at >= since else { return }
                let id = "\(message["id"] as? String ?? "")|\(line["requestId"] as? String ?? "")"
                let output = Self.count(usage, "output_tokens")
                if let known = answers[id], known.output >= output { return }
                // Now and then a line gives a longer-lived part larger than the whole.
                let longer = Self.count(usage["cache_creation"] as? [String: Any], "ephemeral_1h_input_tokens")
                answers[id] = Answer(at: at, model: model, input: Self.count(usage, "input_tokens"), cached: Self.count(usage, "cache_read_input_tokens"),
                                     written: max(Self.count(usage, "cache_creation_input_tokens"), longer), writtenLong: longer, output: output)
            }
        }
        for answer in answers.values {
            add(answer.at, "claude", answer.model, input: answer.input, cached: answer.cached, written: answer.written, writtenLong: answer.writtenLong, output: answer.output)
        }
    }

    // MARK: Codex

    private mutating func codex() {
        let home = folder("CODEX_HOME", or: ".codex")
        // A session is in one of the two; while it is being moved, once is enough.
        var seen = Set<String>()
        for file in ["sessions", "archived_sessions"].flatMap({ files(home.appendingPathComponent($0), "jsonl", since: since) }) {
            guard seen.insert(file.lastPathComponent).inserted else { continue }
            var model = "codex", before = -1
            var found: [(Date, String, Int, Int, Int, Int)] = []
            lines(file, "\"payload\"") { line in
                guard let payload = line["payload"] as? [String: Any] else { return }
                if line["type"] as? String == "turn_context" { model = payload["model"] as? String ?? model }
                guard payload["type"] as? String == "token_count", let info = payload["info"] as? [String: Any],
                      let usage = info["last_token_usage"] as? [String: Any] else { return }
                // The same count is told again when only the limits changed.
                if let all = info["total_token_usage"] as? [String: Any], all["total_tokens"] is NSNumber {
                    let total = Self.count(all, "total_tokens")
                    if total == before { return }
                    before = total
                }
                guard let at = Self.time(line), at >= since else { return }
                let cached = Self.count(usage, "cached_input_tokens"), written = Self.count(usage, "cache_write_input_tokens")
                found.append((at, model, max(0, Self.count(usage, "input_tokens") - cached - written), cached, written, Self.count(usage, "output_tokens")))
            }
            for (at, model, input, cached, written, output) in found {
                add(at, "chatgpt", model, input: input, cached: cached, written: written, output: output)
            }
        }
    }

    // MARK: Kimi Code and Muse

    private mutating func kimi() {
        var found: [(Date, String, [String: Any])] = []
        for file in files(home.appendingPathComponent(".kimi-code/sessions"), "jsonl", since: since) {
            lines(file, "\"usage.record\"") { line in
                let at = Date(timeIntervalSince1970: Double(Self.count(line, "time")) / 1000)
                guard line["type"] as? String == "usage.record", let usage = line["usage"] as? [String: Any], at >= since else { return }
                let model = (line["model"] as? String)?.split(separator: "/").last.map(String.init) ?? "kimi"
                found.append((at, model.hasPrefix("kimi") ? model : "kimi-" + model, usage))
            }
        }
        for (at, model, usage) in found {
            add(at, "kimi", model, input: Self.count(usage, "inputOther"), cached: Self.count(usage, "inputCacheRead"),
                written: Self.count(usage, "inputCacheCreation"), output: Self.count(usage, "output"))
        }
    }

    private mutating func muse() {
        var seen = Set<String>()
        var found: [(Date, String, [String: Any])] = []
        for file in files(folder("XDG_DATA_HOME", or: ".local/share").appendingPathComponent("muse/sessions"), "jsonl", since: since) {
            lines(file, "\"model_completed\"") { line in
                let at = Date(timeIntervalSince1970: Double(Self.count(line, "recorded_at")) / 1_000_000)
                guard let done = (line["payload"] as? [String: Any])?["event"] as? [String: Any], done["kind"] as? String == "model_completed",
                      let usage = done["usage"] as? [String: Any], at >= since else { return }
                if let id = line["id"] as? String, !seen.insert(id).inserted { return }
                found.append((at, done["model"] as? String ?? "muse", usage))
            }
        }
        for (at, model, usage) in found {
            let cached = Self.count(usage, "cached_tokens"), written = Self.count(usage, "cache_write_tokens")
            add(at, "muse", model, input: max(0, Self.count(usage, "input_tokens") - cached - written), cached: cached, written: written, output: Self.count(usage, "output_tokens"))
        }
    }

    // MARK: Antigravity

    /// A small database for each conversation, its records in protobuf. A step tells
    /// the time and the tokens of the answer behind it, the generation of the same
    /// id the model's name.
    private mutating func antigravity() {
        struct Answer { var at: Int; var kind: Int; var input, cached, output: Int; var model: String? }
        var answers: [String: Answer] = [:]
        var names: [Int: String] = [:]

        // Its own folder, and the homes T3 Code gives it when it starts it.
        var folders = [home.appendingPathComponent(".gemini/antigravity-cli/conversations")]
        let homes = folder("T3CODE_HOME", or: ".t3").appendingPathComponent("userdata/providers/antigravity")
        for one in (try? FileManager.default.contentsOfDirectory(atPath: homes.path)) ?? [] {
            folders.append(homes.appendingPathComponent(one).appendingPathComponent("antigravity-acp/conversations"))
        }

        for file in folders.flatMap({ files($0, "db", since: .distantPast) }) {
            // The newest records can still be in the file beside it.
            guard touched(file, since: since) || touched(URL(fileURLWithPath: file.path + "-wal"), since: since) else { continue }
            var database: OpaquePointer?
            defer { sqlite3_close_v2(database) }
            guard sqlite3_open_v2(file.path, &database, SQLITE_OPEN_READONLY, nil) == SQLITE_OK else { continue }
            sqlite3_busy_timeout(database, 500)

            Self.blobs(database, "SELECT metadata FROM steps WHERE metadata IS NOT NULL") { step in
                guard let usage = step.bytes(9), let at = step.bytes(1)?.number(1), let id = usage.text(11) ?? usage.text(7) else { return }
                let input = usage.number(2) ?? 0, cached = usage.number(5) ?? 0, output = usage.number(3) ?? 0
                if let known = answers[id] {
                    guard input + cached + output > known.input + known.cached + known.output else { return }
                    answers[id] = Answer(at: known.at, kind: usage.number(1) ?? 0, input: input, cached: cached, output: output, model: known.model)
                } else {
                    answers[id] = Answer(at: at, kind: usage.number(1) ?? 0, input: input, cached: cached, output: output)
                }
            }
            Self.blobs(database, "SELECT data FROM gen_metadata WHERE data IS NOT NULL") { record in
                guard let made = record.bytes(1), let model = made.text(19), model.count < 100, let usage = made.bytes(4) else { return }
                if let kind = usage.number(1) { names[kind] = model }
                if let id = usage.text(11) ?? usage.text(7) { answers[id]?.model = model }
            }
        }

        for answer in answers.values {
            let at = Date(timeIntervalSince1970: Double(answer.at))
            guard at >= since else { continue }
            add(at, "antigravity", answer.model ?? names[answer.kind] ?? "gemini", input: answer.input, cached: answer.cached, output: answer.output)
        }
    }

    private static func blobs(_ database: OpaquePointer?, _ query: String, body: (Proto) -> Void) {
        var statement: OpaquePointer?
        guard sqlite3_prepare_v2(database, query, -1, &statement, nil) == SQLITE_OK else { return }
        defer { sqlite3_finalize(statement) }
        while sqlite3_step(statement) == SQLITE_ROW {
            guard let data = sqlite3_column_blob(statement, 0) else { continue }
            body(Proto(UnsafeRawBufferPointer(start: data, count: Int(sqlite3_column_bytes(statement, 0)))))
        }
    }
}

/// Just enough of protobuf to take single fields out of a record nobody published.
/// Only good while the row it points into is.
private struct Proto {
    private let record: UnsafeRawBufferPointer

    init(_ record: UnsafeRawBufferPointer) { self.record = record }

    func bytes(_ field: Int) -> Proto? { find(field, 2).map { Proto(UnsafeRawBufferPointer(rebasing: record[$0.range])) } }

    func number(_ field: Int) -> Int? { find(field, 0)?.value }

    func text(_ field: Int) -> String? {
        guard let found = bytes(field)?.record, !found.isEmpty, found.allSatisfy({ $0 > 31 && $0 < 127 }) else { return nil }
        return String(decoding: found, as: UTF8.self)
    }

    private func find(_ field: Int, _ kind: Int) -> (range: Range<Int>, value: Int)? {
        var at = 0
        while at < record.count {
            guard let tag = varint(&at) else { return nil }
            let its = tag >> 3
            switch tag & 7 {
            case 0:
                guard let value = varint(&at) else { return nil }
                if its == field, kind == 0 { return (0..<0, value) }
            case 1: at += 8
            case 5: at += 4
            case 2:
                guard let length = varint(&at), length >= 0, length <= record.count - at else { return nil }
                if its == field, kind == 2 { return (at..<(at + length), 0) }
                at += length
            default: return nil
            }
        }
        return nil
    }

    private func varint(_ at: inout Int) -> Int? {
        var value: UInt64 = 0, shift: UInt64 = 0
        while shift < 64, at < record.count {
            let part = record[at]
            at += 1
            value |= UInt64(part & 127) << shift
            if part < 128 { return Int(truncatingIfNeeded: value) }
            shift += 7
        }
        return nil
    }
}
