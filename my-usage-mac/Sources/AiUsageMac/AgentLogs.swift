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

    struct Stamp: Equatable {
        let size: Int64
        let mtime: Double
        var walSize: Int64 = 0
        var walMtime: Double = 0
    }

    struct Answer {
        let id: String
        let at: Date
        let model: String
        let input, cached, written, writtenLong, output: Int
        var kind: Int = 0
    }

    /// Keeps per-file parsed answers between scans so unchanged files are only stat'd
    /// (~1–3 ms when idle) while preserving exact cross-file deduplication for resumed
    /// Claude sessions, Codex samples and forked Antigravity DBs.
    final class Cache {
        struct Entry {
            let stamp: Stamp
            let answers: [Answer]
            let names: [Int: String]?
        }
        var files: [String: Entry] = [:]
        var fingerprint: String?
    }

    private struct StampedFile {
        let url: URL
        let stamp: Stamp
    }

    private let since: Date
    private let home: URL
    private let environment: [String: String]
    private var rows: [Key: AgentTokens] = [:]
    private let calendar = Calendar(identifier: .gregorian)

    /// Everything from `since` on, which should be a midnight so that no day is told by half.
    static func read(since: Date, home: URL = FileManager.default.homeDirectoryForCurrentUser,
                     environment: [String: String] = ProcessInfo.processInfo.environment) -> [AgentTokens] {
        readIncremental(since: since, cache: nil, home: home, environment: environment).rows
    }

    /// Like `read(since:)`, but skips unchanged files using `cache`.
    /// Returns `changed == false` without opening any log file when nothing on disk changed.
    static func readIncremental(
        since: Date, cache: Cache?,
        home: URL = FileManager.default.homeDirectoryForCurrentUser,
        environment: [String: String] = ProcessInfo.processInfo.environment
    ) -> (rows: [AgentTokens], changed: Bool) {
        var logs = AgentLogs(since: since, home: home, environment: environment)
        let t3 = logs.folder("T3CODE_HOME", or: ".t3")
        let codexHome = logs.folder("CODEX_HOME", or: ".codex")

        let claudeFiles = logs.stampFiles(logs.claudeFolders(), kind: "jsonl", wal: false)
        let codexFiles = logs.stampFiles([
            codexHome.appendingPathComponent("sessions"),
            codexHome.appendingPathComponent("archived_sessions"),
            t3.appendingPathComponent("userdata/usage/codex-samples"),
        ], kind: "jsonl", wal: false)
        let kimiFiles = logs.stampFiles([home.appendingPathComponent(".kimi-code/sessions")], kind: "jsonl", wal: false)
        let museFiles = logs.stampFiles([logs.folder("XDG_DATA_HOME", or: ".local/share").appendingPathComponent("muse/sessions")], kind: "jsonl", wal: false)
        let agFiles = logs.stampFiles(logs.antigravityFolders(t3: t3), kind: "db", wal: true)

        if let cache {
            let fp = Self.buildFingerprint(since: since, groups: [claudeFiles, codexFiles, kimiFiles, museFiles, agFiles])
            if fp == cache.fingerprint { return ([], false) }
            cache.fingerprint = fp
        }

        logs.claude(claudeFiles, cache: cache)
        logs.codex(codexFiles, cache: cache)
        logs.kimi(kimiFiles, cache: cache)
        logs.muse(museFiles, cache: cache)
        logs.antigravity(agFiles, cache: cache)

        if let cache {
            var active = Set<String>()
            for list in [claudeFiles, codexFiles, kimiFiles, museFiles, agFiles] {
                for item in list { active.insert(item.url.path) }
            }
            for key in cache.files.keys where !active.contains(key) { cache.files.removeValue(forKey: key) }
        }

        let sorted = logs.rows.values.filter { $0.total > 0 }.sorted { ($0.day, $0.provider, $0.model) < ($1.day, $1.provider, $1.model) }
        return (sorted, true)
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

    private func stampFiles(_ folders: [URL], kind: String, wal: Bool) -> [StampedFile] {
        let keys: [URLResourceKey] = [.contentModificationDateKey, .fileSizeKey, .isRegularFileKey]
        let cutoff = since.timeIntervalSince1970
        var result: [StampedFile] = []
        for folder in folders {
            guard let all = FileManager.default.enumerator(at: folder, includingPropertiesForKeys: keys) else { continue }
            for case let url as URL in all where url.pathExtension == kind {
                guard let values = try? url.resourceValues(forKeys: Set(keys)), values.isRegularFile == true else { continue }
                let mtime = values.contentModificationDate?.timeIntervalSince1970 ?? -Double.infinity
                let size = Int64(values.fileSize ?? 0)
                var latest = mtime
                var walSize: Int64 = 0
                var walMtime: Double = 0
                if wal {
                    let walURL = URL(fileURLWithPath: url.path + "-wal")
                    if let walVals = try? walURL.resourceValues(forKeys: [.contentModificationDateKey, .fileSizeKey, .isRegularFileKey]),
                       walVals.isRegularFile == true {
                        walSize = Int64(walVals.fileSize ?? 0)
                        walMtime = walVals.contentModificationDate?.timeIntervalSince1970 ?? 0
                        if walMtime > latest { latest = walMtime }
                    }
                }
                guard latest >= cutoff else { continue }
                result.append(StampedFile(url: url, stamp: Stamp(size: size, mtime: mtime, walSize: walSize, walMtime: walMtime)))
            }
        }
        return result
    }

    private static func buildFingerprint(since: Date, groups: [[StampedFile]]) -> String {
        var out = "\(Int64(since.timeIntervalSince1970))|"
        for group in groups {
            out += "\(group.count):"
            for item in group {
                let s = item.stamp
                out += "\(item.url.path)=\(s.size),\(s.mtime)"
                if s.walSize != 0 || s.walMtime != 0 { out += ",\(s.walSize),\(s.walMtime)" }
                out += ";"
            }
        }
        return out
    }

    private func cached(_ cache: Cache?, _ item: StampedFile, parse: () -> ([Answer], [Int: String]?)) -> ([Answer], [Int: String]?) {
        let key = item.url.path
        if let hit = cache?.files[key], hit.stamp == item.stamp { return (hit.answers, hit.names) }
        let parsed = parse()
        cache?.files[key] = Cache.Entry(stamp: item.stamp, answers: parsed.0, names: parsed.1)
        return parsed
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

    private mutating func claude(_ files: [StampedFile], cache: Cache?) {
        // An answer is logged again with each of its parts, and in the logs of a
        // resumed session: the fullest line of each counts, once.
        var answers: [String: Answer] = [:]
        for item in files {
            let (list, _) = cached(cache, item) {
                var local: [String: Answer] = [:]
                lines(item.url, "\"usage\"", "\"assistant\"") { line in
                    guard line["type"] as? String == "assistant", let message = line["message"] as? [String: Any],
                          let usage = message["usage"] as? [String: Any], let model = message["model"] as? String, model != "<synthetic>",
                          let at = Self.time(line) else { return }
                    let id = "\(message["id"] as? String ?? "")|\(line["requestId"] as? String ?? "")"
                    let output = Self.count(usage, "output_tokens")
                    if let known = local[id], known.output >= output { return }
                    // Now and then a line gives a longer-lived part larger than the whole.
                    let longer = Self.count(usage["cache_creation"] as? [String: Any], "ephemeral_1h_input_tokens")
                    local[id] = Answer(id: id, at: at, model: model, input: Self.count(usage, "input_tokens"),
                                       cached: Self.count(usage, "cache_read_input_tokens"),
                                       written: max(Self.count(usage, "cache_creation_input_tokens"), longer),
                                       writtenLong: longer, output: output)
                }
                return (Array(local.values), nil)
            }
            for answer in list where answer.at >= since {
                if let known = answers[answer.id], known.output >= answer.output { continue }
                answers[answer.id] = answer
            }
        }
        for answer in answers.values {
            add(answer.at, "claude", answer.model, input: answer.input, cached: answer.cached, written: answer.written, writtenLong: answer.writtenLong, output: answer.output)
        }
    }

    // MARK: Codex

    private mutating func codex(_ files: [StampedFile], cache: Cache?) {
        // A session is in sessions or archived_sessions; T3 codex-samples deduplicate by response_id.
        var seenFiles = Set<String>()
        var seenResponses = Set<String>()
        for item in files {
            let isSample = item.url.path.contains("codex-samples")
            if !isSample, !seenFiles.insert(item.url.lastPathComponent).inserted { continue }
            let (list, _) = cached(cache, item) {
                var model = "codex", before = -1
                var records: [Answer] = []
                var counts: [Answer] = []
                lines(item.url, "\"payload\"") { line in
                    guard let payload = line["payload"] as? [String: Any] else { return }
                    let type = line["type"] as? String
                    if type == "turn_context" { model = payload["model"] as? String ?? model }
                    if type == "token_usage_record", let usage = payload["usage"] as? [String: Any], let at = Self.time(line) {
                        let cached = Self.count(usage, "cached_input_tokens"), written = Self.count(usage, "cache_write_input_tokens")
                        records.append(Answer(
                            id: payload["response_id"] as? String ?? "", at: at, model: payload["model"] as? String ?? model,
                            input: max(0, Self.count(usage, "input_tokens") - cached - written),
                            cached: cached, written: written, writtenLong: 0, output: Self.count(usage, "output_tokens")))
                        return
                    }
                    guard payload["type"] as? String == "token_count", let info = payload["info"] as? [String: Any],
                          let usage = info["last_token_usage"] as? [String: Any] else { return }
                    // The same count is told again when only the limits changed.
                    if let all = info["total_token_usage"] as? [String: Any], all["total_tokens"] is NSNumber {
                        let total = Self.count(all, "total_tokens")
                        if total == before { return }
                        before = total
                    }
                    guard let at = Self.time(line) else { return }
                    let cached = Self.count(usage, "cached_input_tokens"), written = Self.count(usage, "cache_write_input_tokens")
                    counts.append(Answer(
                        id: "", at: at, model: model,
                        input: max(0, Self.count(usage, "input_tokens") - cached - written),
                        cached: cached, written: written, writtenLong: 0, output: Self.count(usage, "output_tokens")))
                }
                return (records.isEmpty ? counts : records, nil)
            }
            for a in list where a.at >= since {
                if !a.id.isEmpty, !seenResponses.insert(a.id).inserted { continue }
                add(a.at, "chatgpt", a.model, input: a.input, cached: a.cached, written: a.written, output: a.output)
            }
        }
    }

    // MARK: Kimi Code and Muse

    private mutating func kimi(_ files: [StampedFile], cache: Cache?) {
        for item in files {
            let (list, _) = cached(cache, item) {
                var found: [Answer] = []
                lines(item.url, "\"usage.record\"") { line in
                    let at = Date(timeIntervalSince1970: Double(Self.count(line, "time")) / 1000)
                    guard line["type"] as? String == "usage.record", let usage = line["usage"] as? [String: Any] else { return }
                    let name = (line["model"] as? String)?.split(separator: "/").last.map(String.init) ?? "kimi"
                    let model = name.hasPrefix("kimi") ? name : "kimi-" + name
                    found.append(Answer(id: "", at: at, model: model,
                                        input: Self.count(usage, "inputOther"), cached: Self.count(usage, "inputCacheRead"),
                                        written: Self.count(usage, "inputCacheCreation"), writtenLong: 0, output: Self.count(usage, "output")))
                }
                return (found, nil)
            }
            for a in list where a.at >= since {
                add(a.at, "kimi", a.model, input: a.input, cached: a.cached, written: a.written, output: a.output)
            }
        }
    }

    private mutating func muse(_ files: [StampedFile], cache: Cache?) {
        var seen = Set<String>()
        for item in files {
            let (list, _) = cached(cache, item) {
                var found: [Answer] = []
                lines(item.url, "\"model_completed\"") { line in
                    let at = Date(timeIntervalSince1970: Double(Self.count(line, "recorded_at")) / 1_000_000)
                    guard let done = (line["payload"] as? [String: Any])?["event"] as? [String: Any], done["kind"] as? String == "model_completed",
                          let usage = done["usage"] as? [String: Any] else { return }
                    let cached = Self.count(usage, "cached_tokens"), written = Self.count(usage, "cache_write_tokens")
                    found.append(Answer(id: line["id"] as? String ?? "", at: at, model: done["model"] as? String ?? "muse",
                                        input: max(0, Self.count(usage, "input_tokens") - cached - written),
                                        cached: cached, written: written, writtenLong: 0, output: Self.count(usage, "output_tokens")))
                }
                return (found, nil)
            }
            for a in list where a.at >= since {
                if !a.id.isEmpty, !seen.insert(a.id).inserted { continue }
                add(a.at, "muse", a.model, input: a.input, cached: a.cached, written: a.written, output: a.output)
            }
        }
    }

    // MARK: Antigravity

    private func antigravityFolders(t3: URL) -> [URL] {
        var folders = [home.appendingPathComponent(".gemini/antigravity-cli/conversations")]
        let homes = t3.appendingPathComponent("userdata/providers/antigravity")
        for one in (try? FileManager.default.contentsOfDirectory(atPath: homes.path)) ?? [] {
            folders.append(homes.appendingPathComponent(one).appendingPathComponent("antigravity-acp/conversations"))
        }
        return folders
    }

    /// Opens a WAL-mode Antigravity DB safely without creating `-shm`/`-wal` on cleanly-closed DBs.
    /// Plain `SQLITE_OPEN_READONLY` fails on prepare (`SQLITE_CANTOPEN`) whenever `-shm` is absent.
    private static func openSqlite(_ item: StampedFile) -> OpaquePointer? {
        func openRaw(_ target: String, flags: Int32) -> OpaquePointer? {
            var db: OpaquePointer?
            guard sqlite3_open_v2(target, &db, flags, nil) == SQLITE_OK, let opened = db else {
                sqlite3_close_v2(db)
                return nil
            }
            sqlite3_busy_timeout(opened, 500)
            return opened
        }
        func canRead(_ db: OpaquePointer) -> Bool {
            var stmt: OpaquePointer?
            guard sqlite3_prepare_v2(db, "SELECT 1 FROM sqlite_master LIMIT 1", -1, &stmt, nil) == SQLITE_OK else { return false }
            sqlite3_finalize(stmt)
            return true
        }

        let path = item.url.path
        if item.stamp.walSize == 0 {
            let escaped = path
                .replacingOccurrences(of: "%", with: "%25")
                .replacingOccurrences(of: "?", with: "%3F")
                .replacingOccurrences(of: "#", with: "%23")
            if let db = openRaw("file://\(escaped)?immutable=1", flags: SQLITE_OPEN_READONLY | SQLITE_OPEN_URI) {
                return db
            }
        }
        if let db = openRaw(path, flags: SQLITE_OPEN_READONLY) {
            if canRead(db) { return db }
            sqlite3_close_v2(db)
        }
        if let db = openRaw(path, flags: SQLITE_OPEN_READWRITE) {
            sqlite3_exec(db, "PRAGMA query_only = ON;", nil, nil, nil)
            if canRead(db) { return db }
            sqlite3_close_v2(db)
        }
        return nil
    }

    /// A small database for each conversation, its records in protobuf. A step tells
    /// the time and the tokens of the answer behind it, the generation of the same
    /// id the model's name.
    private mutating func antigravity(_ files: [StampedFile], cache: Cache?) {
        var answers: [String: Answer] = [:]
        var names: [Int: String] = [:]

        for item in files {
            let (list, localNames) = cached(cache, item) {
                guard let database = Self.openSqlite(item) else { return ([], [:]) }
                defer { sqlite3_close_v2(database) }

                var local: [String: Answer] = [:]
                var map: [Int: String] = [:]
                Self.blobs(database, "SELECT metadata FROM steps WHERE metadata IS NOT NULL") { step in
                    guard let usage = step.bytes(9), let atSeconds = step.bytes(1)?.number(1), let id = usage.text(11) ?? usage.text(7) else { return }
                    let input = usage.number(2) ?? 0, cached = usage.number(5) ?? 0, output = usage.number(3) ?? 0
                    let at = Date(timeIntervalSince1970: Double(atSeconds))
                    if let known = local[id] {
                        guard input + cached + output > known.input + known.cached + known.output else { return }
                        local[id] = Answer(id: id, at: known.at, model: known.model, input: input, cached: cached, written: 0, writtenLong: 0, output: output, kind: usage.number(1) ?? 0)
                    } else {
                        local[id] = Answer(id: id, at: at, model: "", input: input, cached: cached, written: 0, writtenLong: 0, output: output, kind: usage.number(1) ?? 0)
                    }
                }
                Self.blobs(database, "SELECT data FROM gen_metadata WHERE data IS NOT NULL") { record in
                    guard let made = record.bytes(1), let model = made.text(19), model.count < 100, let usage = made.bytes(4) else { return }
                    if let kind = usage.number(1) { map[kind] = model }
                    if let id = usage.text(11) ?? usage.text(7), let existing = local[id] {
                        local[id] = Answer(id: existing.id, at: existing.at, model: model, input: existing.input, cached: existing.cached, written: 0, writtenLong: 0, output: existing.output, kind: existing.kind)
                    }
                }
                return (Array(local.values), map)
            }

            if let localNames {
                for (k, v) in localNames { names[k] = v }
            }
            for answer in list {
                if let known = answers[answer.id] {
                    if answer.input + answer.cached + answer.output > known.input + known.cached + known.output {
                        let model = answer.model.isEmpty ? known.model : answer.model
                        answers[answer.id] = Answer(id: answer.id, at: known.at, model: model, input: answer.input, cached: answer.cached, written: 0, writtenLong: 0, output: answer.output, kind: answer.kind)
                    } else if known.model.isEmpty && !answer.model.isEmpty {
                        answers[answer.id] = Answer(id: known.id, at: known.at, model: answer.model, input: known.input, cached: known.cached, written: 0, writtenLong: 0, output: known.output, kind: known.kind)
                    }
                } else {
                    answers[answer.id] = answer
                }
            }
        }

        for answer in answers.values where answer.at >= since {
            let model = answer.model.isEmpty ? (names[answer.kind] ?? "gemini") : answer.model
            add(answer.at, "antigravity", model, input: answer.input, cached: answer.cached, output: answer.output)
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
