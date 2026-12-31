import Foundation
import Observation

/// What the panel draws: the last reading and its history, why it might be
/// missing, and whether a fetch is in flight.
@MainActor
@Observable
final class AppModel {
    let settings = Settings()
    let updater = Updater()

    var snapshot: Snapshot?
    var series: [String: [SeriesPoint]] = [:]
    var combinedHistory: [SeriesPoint] = []
    /// The last week in full, for burn rates. The long series are thinned for
    /// drawing, and a thinned series loses the small drains a rate is made of.
    var recentSeries: [String: [SeriesPoint]] = [:]
    var problem: String?
    var isLoading = false
    var lastAttempt: Date?

    /// Sample readings instead of the server's: for a first look before a
    /// server is set, and for screenshots (`--demo`).
    private(set) var isDemo = false

    /// Ticks once a minute so "resets in" and "updated ago" stay true while the
    /// panel is open without a fetch.
    var now = Date()

    /// The page the panel shows; kept here so it survives the panel closing.
    var pane: Pane = .overview

    private var loop: Task<Void, Never>?
    /// Bumped whenever what a fetch is for changes (sample data on or off, a
    /// new server), so a reply that lands afterwards is thrown away.
    private var epoch = 0
    /// A forced refresh asked for while another fetch was in flight.
    private var forceQueued = false
    private var clock: Task<Void, Never>?
    /// True while the popover panel is visible. While closed, background polls fetch
    /// only the lightweight snapshot (~2 KB) and the 30-second UI clock pauses.
    @ObservationIgnored private var panelOpen = false
    /// Avoids re-fetching full series if the panel was reopened seconds after closing.
    @ObservationIgnored private var lastFullRefresh: Date = .distantPast

    /// The server's accounts, for Settings. Made in `init`, once `self` exists.
    @ObservationIgnored private var madeAccounts: ServerAccounts?
    var accounts: ServerAccounts { madeAccounts! }

    init() {
        madeAccounts = ServerAccounts(app: self)
        if CommandLine.arguments.contains("--demo") || ProcessInfo.processInfo.environment["AIUSAGE_DEMO"] != nil {
            loadDemo()
        }
    }

    /// The figure in the menu bar: the combined level, or the tightest window
    /// when the server did not send one.
    var combinedPercent: Double? {
        if let combined = snapshot?.combinedPercent { return combined }
        return snapshot?.usages.compactMap { tightest($0)?.remainingPercent }.min()
    }

    // MARK: Hidden limits

    /// The server's list while reading from a server that keeps one, so a
    /// limit hidden on one device is hidden on all; this Mac's own otherwise.
    private(set) var serverHidden: [String]?

    private var hidesOnServer: Bool { usesServer && serverHidden != nil && !isDemo }

    var hiddenList: [String] { hidesOnServer ? serverHidden ?? [] : settings.hiddenLimits }

    var hiddenKeys: Set<String> { Set(hiddenList) }

    func isHidden(_ usage: ProviderUsage, _ window: UsageWindow) -> Bool {
        hiddenList.contains(usage.seriesKey(window))
    }

    /// The windows the overview and the menu bar show for an account.
    func shownWindows(_ usage: ProviderUsage) -> [UsageWindow] {
        let hidden = hiddenKeys
        return usage.windows.filter { !hidden.contains(usage.seriesKey($0)) }
    }

    /// The window that decides an account's ring: the tightest one not hidden.
    func tightest(_ usage: ProviderUsage) -> UsageWindow? {
        usage.tightest(hiding: hiddenKeys)
    }

    func setHidden(_ hide: Bool, _ usage: ProviderUsage, _ window: UsageWindow) {
        setHidden(hide, key: usage.seriesKey(window))
    }

    /// "Antigravity · Claude & GPT weekly" for "antigravity|Claude & GPT 7d".
    func hiddenName(_ key: String) -> String {
        let parts = key.split(separator: "|", maxSplits: 1).map(String.init)
        guard parts.count == 2 else { return key }
        let account = (snapshot?.usages ?? []).first { $0.account == parts[0] }?.displayName
            ?? Provider(key: String(parts[0].split(separator: "-").first ?? "")).displayName
        return "\(account) · \(WindowName.display(parts[1]))"
    }

    func setHidden(_ hide: Bool, key: String) {
        var keys = hiddenList.filter { $0 != key }
        if hide { keys.append(key) }
        guard hidesOnServer, let url = settings.baseURL else {
            settings.hiddenLimits = keys
            return
        }
        // At once here, then as the server has it.
        serverHidden = keys
        let client = ServerClient(baseURL: url, token: settings.token)
        Task {
            do {
                serverHidden = try await client.setHidden(key, hide: hide)
            } catch {
                problem = (error as? LocalizedError)?.errorDescription ?? error.localizedDescription
            }
        }
    }

    /// The limits closest to running out, across every working subscription:
    /// least left first, the sooner reset breaking a tie. Every window counts,
    /// so one subscription can take more than one place. A window already
    /// empty is left out: nothing can be done about it but wait, and it would
    /// only push out one that can still be saved.
    func mostAtRisk(_ count: Int) -> [(usage: ProviderUsage, window: UsageWindow)] {
        guard count > 0 else { return [] }
        let all = (snapshot?.usages ?? []).filter(\.isOK).flatMap { usage in
            shownWindows(usage)
                .filter { window in window.remainingPercent.map { Forecast.pace(window, now: now) != .empty && $0 >= 0.5 } ?? false }
                .map { (usage: usage, window: $0) }
        }
        return Array(all.sorted { lhs, rhs in
            let l = lhs.window.remainingPercent ?? 100, r = rhs.window.remainingPercent ?? 100
            if l != r { return l < r }
            return (lhs.window.resetDate ?? .distantFuture) < (rhs.window.resetDate ?? .distantFuture)
        }.prefix(count))
    }

    /// The figure the menu bar's ring shows.
    var menuBarPercent: Double? { combinedPercent }

    /// Subscriptions in the order they are listed: working ones first, the
    /// one about to run out at the top.
    var ordered: [ProviderUsage] {
        guard settings.overviewByRisk else { return railOrder }
        return (snapshot?.usages ?? []).sorted { lhs, rhs in
            if lhs.isOK != rhs.isOK { return lhs.isOK }
            let left = tightest(lhs)?.remainingPercent ?? 101
            let right = tightest(rhs)?.remainingPercent ?? 101
            if left == right { return lhs.displayName < rhs.displayName }
            return left < right
        }
    }

    /// Subscriptions in a stable order for the rail, so icons do not jump
    /// about as levels change.
    /// The order is the one set in Settings; accounts it does not mention
    /// follow, by provider.
    var railOrder: [ProviderUsage] {
        let rank = ["claude", "chatgpt", "mistral", "kimi", "muse", "antigravity", "grok"]
        let chosen = settings.accountOrder
        return (snapshot?.usages ?? []).sorted { lhs, rhs in
            let lc = chosen.firstIndex(of: lhs.account) ?? Int.max
            let rc = chosen.firstIndex(of: rhs.account) ?? Int.max
            if lc != rc { return lc < rc }
            let l = rank.firstIndex(of: lhs.providerKey) ?? rank.count
            let r = rank.firstIndex(of: rhs.providerKey) ?? rank.count
            return l == r ? lhs.account < rhs.account : l < r
        }
    }

    /// While ⌘ is held with the panel open, the sidebar shows its shortcuts.
    var commandHeld = false

    var statusLine: String {
        if isDemo { return "Sample data" }
        return Format.status(snapshot: snapshot, problem: problem)
    }

    func points(for usage: ProviderUsage, _ window: UsageWindow) -> [SeriesPoint] {
        series[usage.seriesKey(window)] ?? []
    }

    func outlook(for usage: ProviderUsage, _ window: UsageWindow) -> Forecast.Outlook? {
        Forecast.outlook(window, points: burnPoints(usage.seriesKey(window)), now: now)
    }

    var combinedOutlook: Forecast.Outlook? {
        guard let snapshot else { return nil }
        var merged: [String: [SeriesPoint]] = [:]
        for key in series.keys { merged[key] = burnPoints(key) }
        return Forecast.combined(snapshot, series: merged, now: now)
    }

    /// The readings to take a burn rate from: the thinned history up to the
    /// last week, then the week in full (as the server page does).
    private func burnPoints(_ key: String) -> [SeriesPoint] {
        let long = series[key] ?? []
        guard let short = recentSeries[key], let first = short.first else { return long }
        return long.filter { $0.date < first.date } + short
    }

    // MARK: Fetching

    /// True when a server is set; the app then reads everything from it. Without
    /// one it asks the providers itself (`LocalSource`).
    var usesServer: Bool { settings.baseURL != nil }

    private let tokens = TokenReport()

    /// Where readings and accounts come from: the server, or this Mac.
    var backend: any UsageBackend {
        if let url = settings.baseURL { return ServerClient(baseURL: url, token: settings.token) }
        return LocalSource.shared
    }

    func setPanelOpen(_ open: Bool) {
        guard panelOpen != open else { return }
        panelOpen = open
        if open {
            now = Date()
            startClock()
            Task { await refresh() }
        } else {
            clock?.cancel()
            clock = nil
        }
    }

    private func startClock() {
        guard clock == nil else { return }
        clock = Task { [weak self] in
            while !Task.isCancelled {
                try? await Task.sleep(for: .seconds(30), tolerance: .seconds(5))
                self?.now = Date()
            }
        }
    }

    func start() {
        if panelOpen { startClock() }
        guard loop == nil else { return }
        loop = Task { [weak self] in
            while !Task.isCancelled {
                await self?.refresh()
                try? await Task.sleep(for: .seconds(60), tolerance: .seconds(10))
            }
        }
    }

    func stop() {
        loop?.cancel()
        loop = nil
        clock?.cancel()
        clock = nil
    }

    func refresh(force: Bool = false) async {
        if panelOpen { now = Date() }
        if isDemo {
            if force { loadDemo() }
            return
        }
        guard !isLoading else {
            // A refresh asked for by hand is never dropped: it runs once this one lands.
            if force { forceQueued = true }
            return
        }

        isLoading = true
        lastAttempt = Date()
        let started = epoch
        defer {
            isLoading = false
            // The server changed while this was in flight, or a refresh was asked
            // for meanwhile: fetch again.
            if !isDemo, started != epoch || forceQueued {
                let again = forceQueued
                forceQueued = false
                Task { await refresh(force: again) }
            }
        }

        let client = backend
        if force { await client.refresh() }

        do {
            let needHistory = !usesServer || panelOpen || force || series.isEmpty
            if !needHistory, let server = client as? ServerClient {
                // Panel is closed: ask for snapshot + hidden limits only (no multi-thousand-point series).
                let light = try await server.state(since: Date(), points: 4)
                guard started == epoch, !isDemo else { return }
                let changed = light.snapshot?.fetchedAt != snapshot?.fetchedAt || light.hiddenLimits != serverHidden
                if changed {
                    serverHidden = light.hiddenLimits
                    snapshot = light.snapshot
                    now = Date()
                }
                let nextProblem = light.snapshot == nil ? "No reading yet" : nil
                if problem != nextProblem { problem = nextProblem }
                Task { await tokens.nudge(server, force: force) }
            } else {
                async let long = client.state(since: nil, points: 1500)
                async let short = client.state(since: Date().addingTimeInterval(-Forecast.usualHours * Forecast.hour), points: 5000)
                let state = try await long
                let recent = (try? await short)?.series
                guard started == epoch, !isDemo else { return }
                apply(state)
                recentSeries = (recent ?? [:]).mapValues(SeriesPoint.decode)
                lastFullRefresh = Date()
                problem = state.snapshot == nil ? "No reading yet" : nil
                if let server = client as? ServerClient { Task { await tokens.nudge(server, force: force) } }
            }
        } catch {
            guard started == epoch, !isDemo else { return }
            problem = (error as? LocalizedError)?.errorDescription ?? error.localizedDescription
        }
        if panelOpen { now = Date() }
    }

    private func apply(_ state: StateResponse) {
        serverHidden = usesServer ? state.hiddenLimits : nil
        snapshot = state.snapshot
        series = (state.series ?? [:]).mapValues(SeriesPoint.decode)
        combinedHistory = SeriesPoint.decode(state.combined)
    }

    // MARK: Sample data

    func showDemo() {
        loadDemo()
    }

    /// The server's address or token changed: whatever is in flight is for the old one.
    func serverChanged() {
        epoch += 1
        Task { await refresh() }
        Task { await accounts.load() }
    }

    func leaveDemo() {
        epoch += 1
        isDemo = false
        snapshot = nil
        series = [:]
        recentSeries = [:]
        combinedHistory = []
        Task { await refresh() }
    }

    private func loadDemo() {
        epoch += 1
        isDemo = true
        problem = nil
        let demo = SampleData.make(now: Date())
        snapshot = demo.snapshot
        series = demo.series
        recentSeries = [:]
        combinedHistory = demo.combined
        if panelOpen { now = Date() }
    }
}
