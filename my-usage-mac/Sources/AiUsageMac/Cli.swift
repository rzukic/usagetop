import Foundation

/// Command-line interface for `usagetop` (also callable via a symlink like
/// `~/.local/bin/usagetop -> /Applications/usagetop.app/Contents/MacOS/AiUsageMac`).
/// Runs before AppKit/NSApplication so agent and script queries return in a few
/// milliseconds without touching the GUI or exposing any credentials.
enum Cli {
    private static let helpText = """
        usagetop: how much of each AI subscription is left.

          usagetop status [options]     show current limits (compact text, ideal for agents)
            --json                      structured JSON with accounts, windows, pace & limits
            --all                       include hidden limits
            --refresh                   ask the server to poll providers before answering
            --provider <list>           filter by provider/account (e.g. claude,chatgpt)
          usagetop refresh              trigger a live refresh now
          usagetop install-cli [dir]    symlink 'usagetop' into ~/.local/bin (or dir)
          usagetop --version
          usagetop --help
        """

    struct StatusOptions {
        var json = false
        var all = false
        var refresh = false
        var providers: Set<String> = []
    }

    /// Runs a CLI subcommand and exits the process if the arguments ask for one.
    /// Returns immediately (doing nothing) for normal GUI launch or GUI flags.
    static func runIfRequested(args: [String] = Array(CommandLine.arguments.dropFirst())) {
        guard let first = args.first else { return }
        switch first {
        case "-h", "--help", "help":
            print(helpText)
            exit(0)
        case "-v", "--version":
            print("usagetop \(appVersion())")
            exit(0)
        case "--agent-logs":
            for row in AgentLogs.read(since: Date(timeIntervalSince1970: 0)) {
                print(row.day, row.provider, row.model, row.total, row.input, row.cached, row.written, row.writtenLong, row.output)
            }
            exit(0)
        case "install-cli":
            exit(installCli(dir: args.dropFirst().first))
        case "status", "refresh":
            let code = runBlocking { await execute(args: args) }
            exit(code)
        default:
            return
        }
    }

    private static func appVersion() -> String {
        if let ver = Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String, !ver.isEmpty { return ver }
        // When invoked via a symlink (e.g. ~/.local/bin/usagetop), Bundle.main points at the symlink's directory.
        let resolved = URL(fileURLWithPath: CommandLine.arguments[0]).resolvingSymlinksInPath()
        let plist = resolved.deletingLastPathComponent().deletingLastPathComponent().appendingPathComponent("Info.plist")
        if let dict = NSDictionary(contentsOf: plist), let ver = dict["CFBundleShortVersionString"] as? String, !ver.isEmpty {
            return ver
        }
        return "dev"
    }

    private static func runBlocking(_ body: @escaping @Sendable () async -> Int32) -> Int32 {
        final class Box: @unchecked Sendable { var value: Int32 = 1 }
        let box = Box()
        let sem = DispatchSemaphore(value: 0)
        Task.detached {
            box.value = await body()
            sem.signal()
        }
        sem.wait()
        return box.value
    }

    private static func installCli(dir: String?) -> Int32 {
        let fm = FileManager.default
        let binDir: URL
        if let dir, !dir.isEmpty {
            binDir = URL(fileURLWithPath: (dir as NSString).expandingTildeInPath, isDirectory: true)
        } else {
            binDir = fm.homeDirectoryForCurrentUser.appendingPathComponent(".local/bin", isDirectory: true)
        }
        let target = Bundle.main.executableURL?.resolvingSymlinksInPath().path
            ?? URL(fileURLWithPath: CommandLine.arguments[0]).resolvingSymlinksInPath().path
        let link = binDir.appendingPathComponent("usagetop")
        do {
            try fm.createDirectory(at: binDir, withIntermediateDirectories: true)
            if fm.fileExists(atPath: link.path) || (try? fm.attributesOfItem(atPath: link.path)) != nil {
                try fm.removeItem(at: link)
            }
            try fm.createSymbolicLink(atPath: link.path, withDestinationPath: target)
            print("Linked \(link.path) -> \(target)")
            return 0
        } catch {
            fputs("usagetop: \(error.localizedDescription)\n", stderr)
            return 1
        }
    }

    static func parseStatusOptions(_ tokens: [String]) -> StatusOptions {
        var opts = StatusOptions()
        var i = 0
        while i < tokens.count {
            let arg = tokens[i]
            switch arg {
            case "--json": opts.json = true
            case "--all": opts.all = true
            case "--refresh": opts.refresh = true
            case "--provider", "-p":
                if i + 1 < tokens.count {
                    i += 1
                    for part in tokens[i].split(separator: ",") {
                        let clean = part.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
                        if !clean.isEmpty { opts.providers.insert(clean) }
                    }
                }
            default:
                if arg.hasPrefix("--provider=") {
                    let val = String(arg.dropFirst("--provider=".count))
                    for part in val.split(separator: ",") {
                        let clean = part.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
                        if !clean.isEmpty { opts.providers.insert(clean) }
                    }
                }
            }
            i += 1
        }
        return opts
    }

    private static func execute(args: [String]) async -> Int32 {
        let cmd = args[0]
        let rest = Array(args.dropFirst())
        let opts = parseStatusOptions(rest)
        let wire = args.joined(separator: " ")

        // Fast path: ask the running menu bar app over its local Unix socket (< 5 ms).
        if let reply = Ipc.send(wire, timeoutSec: (cmd == "refresh" || opts.refresh) ? 20 : 3) {
            if !reply.isEmpty {
                FileHandle.standardOutput.write(Data(reply.utf8))
            }
            return 0
        }

        // Fallback when the GUI app is not running: query the configured server directly.
        let urlStr = UserDefaults.standard.string(forKey: "serverURL")?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        var normalized = urlStr
        if !normalized.isEmpty, !normalized.contains("://") { normalized = "http://" + normalized }
        while normalized.hasSuffix("/") { normalized.removeLast() }
        guard !normalized.isEmpty, let baseURL = URL(string: normalized), baseURL.host != nil else {
            fputs("usagetop is not running and no server is configured.\n", stderr)
            return 1
        }
        let token = Keychain.read("apiToken") ?? ""
        let client = ServerClient(baseURL: baseURL, token: token)

        do {
            if cmd == "refresh" || opts.refresh {
                await client.refresh()
                if cmd == "refresh" {
                    print("Refreshed.")
                    return 0
                }
            }
            let state = try await client.state(since: Date(), points: 4)
            let hidden = Set(state.hiddenLimits ?? UserDefaults.standard.stringArray(forKey: "hiddenLimits") ?? [])
            let out = StatusFormat.render(
                snapshot: state.snapshot,
                hidden: hidden,
                problem: state.snapshot == nil ? "No reading yet" : nil,
                options: opts,
                now: Date()
            )
            print(out)
            return 0
        } catch {
            fputs("usagetop: \((error as? LocalizedError)?.errorDescription ?? error.localizedDescription)\n", stderr)
            return 1
        }
    }

    /// Handles one IPC command inside the running GUI app.
    @MainActor
    static func handleIpc(_ command: String, model: AppModel) async -> String {
        let parts = command.split(whereSeparator: { $0.isWhitespace }).map(String.init)
        guard let head = parts.first else { return "" }
        switch head {
        case "ping":
            return "pong\n"
        case "refresh":
            await model.refresh(force: true)
            return "Refreshed.\n"
        case "status":
            let opts = parseStatusOptions(Array(parts.dropFirst()))
            if opts.refresh { await model.refresh(force: true) }
            return StatusFormat.render(
                snapshot: model.snapshot,
                hidden: model.hiddenKeys,
                problem: model.problem,
                options: opts,
                now: Date(),
                order: model.railOrder
            ) + "\n"
        default:
            return "usagetop: unknown command '\(command)'\n"
        }
    }
}

/// Formats a snapshot as compact text or agent-friendly JSON (matching Linux/Windows).
enum StatusFormat {
    private static let iso: ISO8601DateFormatter = {
        let f = ISO8601DateFormatter()
        f.formatOptions = [.withInternetDateTime]
        return f
    }()

    static func render(
        snapshot: Snapshot?,
        hidden: Set<String>,
        problem: String?,
        options: Cli.StatusOptions,
        now: Date = Date(),
        order: [ProviderUsage]? = nil
    ) -> String {
        let allUsages = order ?? snapshot?.usages ?? []
        let filtered = allUsages.filter { usage in
            guard !usage.isNotConfigured else { return false }
            if options.providers.isEmpty { return true }
            return options.providers.contains(usage.providerKey.lowercased())
                || options.providers.contains(usage.account.lowercased())
        }
        return options.json
            ? renderJson(snapshot: snapshot, usages: filtered, hidden: hidden, problem: problem, options: options, now: now)
            : renderText(snapshot: snapshot, usages: filtered, hidden: hidden, problem: problem, options: options, now: now)
    }

    private static func paceKey(_ window: UsageWindow, now: Date) -> String {
        if let pace = Forecast.pace(window, now: now) {
            switch pace {
            case .empty: return "empty"
            case .ahead: return "ahead"
            case .on: return "on"
            case .under: return "under"
            }
        }
        if let pct = window.remainingPercent { return pct < 0.5 ? "empty" : "ok" }
        return "unknown"
    }

    private static func levelClass(_ percent: Double?) -> String {
        guard let p = percent else { return "unknown" }
        if p <= 15 { return "critical" }
        if p <= 40 { return "warning" }
        return "normal"
    }

    private static func shownWindows(_ usage: ProviderUsage, hidden: Set<String>, includeAll: Bool) -> [UsageWindow] {
        usage.windows.filter { w in
            w.remainingPercent != nil && (includeAll || !hidden.contains(usage.seriesKey(w)))
        }
    }

    private static func renderText(
        snapshot: Snapshot?,
        usages: [ProviderUsage],
        hidden: Set<String>,
        problem: String?,
        options: Cli.StatusOptions,
        now: Date
    ) -> String {
        guard let snapshot else { return problem ?? "No reading yet" }
        var lines: [String] = []
        if options.providers.isEmpty {
            let headline = snapshot.combinedPercent.map { "\(Format.percent($0)) left" } ?? "No reading yet"
            let age = snapshot.fetchedDate.map { "updated \(Format.ago($0))" } ?? ""
            let suffix = [age, problem].compactMap { $0 }.filter { !$0.isEmpty }.joined(separator: " · ")
            lines.append("Combined: \(headline)" + (suffix.isEmpty ? "" : " · \(suffix)"))
        }

        let nameCol = max(16, (usages.map { accountTitle($0).count }.max() ?? 16))
        for usage in usages {
            let title = accountTitle(usage).padding(toLength: nameCol, withPad: " ", startingAt: 0)
            if !usage.isOK {
                lines.append("\(title)  [error] \(usage.message ?? usage.state)")
                continue
            }
            let wins = shownWindows(usage, hidden: hidden, includeAll: options.all)
            if wins.isEmpty {
                lines.append("\(title)  (no limits)")
                continue
            }
            let parts = wins.map { w -> String in
                let label = WindowName.compact(w.label)
                let pct = Format.percent(w.remainingPercent ?? 0)
                if let reset = Format.reset(w.resetDate), (w.remainingPercent ?? 100) < 99.5 {
                    return "\(label) \(pct) (\(reset))"
                }
                return "\(label) \(pct)"
            }
            let tight = usage.tightest(hiding: options.all ? [] : hidden)
            let tag = tight.map { paceKey($0, now: now) } ?? "ok"
            let staleTag = usage.stale ? " stale" : ""
            lines.append("\(title)  \(parts.joined(separator: "  "))  [\(tag)\(staleTag)]")
        }
        return lines.joined(separator: "\n")
    }

    private static func accountTitle(_ usage: ProviderUsage) -> String {
        if let plan = usage.plan, !plan.isEmpty {
            let short = plan.replacingOccurrences(of: "Google AI ", with: "")
            return "\(usage.account) (\(short))"
        }
        return usage.account
    }

    private static func round1(_ value: Double) -> NSDecimalNumber {
        NSDecimalNumber(string: String(format: "%.1f", value))
    }

    private static func renderJson(
        snapshot: Snapshot?,
        usages: [ProviderUsage],
        hidden: Set<String>,
        problem: String?,
        options: Cli.StatusOptions,
        now: Date
    ) -> String {
        var root: [String: Any] = [
            "combined": snapshot?.combinedPercent.map(round1) as Any? ?? NSNull(),
            "stale": problem != nil,
        ]
        if let fetched = snapshot?.fetchedDate { root["readAt"] = iso.string(from: fetched) }
        if let problem { root["problem"] = problem }

        var accountsArr: [[String: Any]] = []
        var flatLimits: [(pct: Double, obj: [String: Any])] = []

        for usage in usages {
            let wins = shownWindows(usage, hidden: hidden, includeAll: options.all)
            let tight = usage.tightest(hiding: options.all ? [] : hidden)
            var winArr: [[String: Any]] = []
            for w in wins {
                let rawPct = w.remainingPercent ?? 0
                let pct = round1(rawPct)
                let pace = paceKey(w, now: now)
                let isHidden = hidden.contains(usage.seriesKey(w))
                var wObj: [String: Any] = [
                    "label": w.label,
                    "name": WindowName.display(w.label),
                    "percent": pct,
                    "pace": pace,
                    "class": levelClass(w.remainingPercent),
                    "countsTowardCombined": w.countsTowardCombined,
                    "hidden": isHidden,
                ]
                if let r = w.resetDate {
                    wObj["resetAt"] = iso.string(from: r)
                    if let span = Format.reset(r) { wObj["resetsIn"] = span }
                }
                winArr.append(wObj)

                if usage.isOK {
                    var limObj: [String: Any] = [
                        "account": usage.account,
                        "provider": usage.providerKey,
                        "name": usage.displayName,
                        "limit": WindowName.display(w.label),
                        "percent": pct,
                        "pace": pace,
                        "class": levelClass(w.remainingPercent),
                    ]
                    if let r = w.resetDate {
                        limObj["resetAt"] = iso.string(from: r)
                        if let span = Format.reset(r) { limObj["resetsIn"] = span }
                    }
                    flatLimits.append((rawPct, limObj))
                }
            }

            var accObj: [String: Any] = [
                "account": usage.account,
                "provider": usage.providerKey,
                "name": usage.displayName,
                "state": usage.state,
                "stale": usage.stale,
                "windows": winArr,
            ]
            if let plan = usage.plan, !plan.isEmpty { accObj["plan"] = plan }
            if let msg = usage.message, !msg.isEmpty { accObj["message"] = msg }
            if let tight, let pct = tight.remainingPercent {
                accObj["tightestPercent"] = round1(pct)
                accObj["pace"] = paceKey(tight, now: now)
            } else if !usage.isOK {
                accObj["pace"] = "error"
            }
            accountsArr.append(accObj)
        }

        root["accounts"] = accountsArr
        root["limits"] = flatLimits.sorted { $0.pct < $1.pct }.map(\.obj)

        guard let data = try? JSONSerialization.data(withJSONObject: root, options: [.prettyPrinted, .sortedKeys]),
              let text = String(data: data, encoding: .utf8) else { return "{}" }
        return text
    }
}
