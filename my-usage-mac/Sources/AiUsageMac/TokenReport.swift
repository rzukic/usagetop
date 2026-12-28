import Foundation

/// Tells the user's own server what the coding agents on this Mac went through:
/// a total for each day, provider and model, and the Mac's name. Checks every
/// three minutes with a per-file cache and sends nothing when no log file changed.
/// Only while a server is set; nothing goes anywhere else.
actor TokenReport {
    private static let every: TimeInterval = 180
    private static let currentVersion = 2
    private let store = UserDefaults.standard
    private let cache = AgentLogs.Cache()
    private var next = Date.distantPast
    private var running = false
    private var lastServer: String?

    func nudge(_ client: ServerClient, now: Date = Date(), force: Bool = false) async {
        guard (force || now >= next), !running else { return }
        next = now.addingTimeInterval(Self.every)
        running = true
        defer { running = false }
        // What fails now is told the next tick: `told` only moves on once it arrived.
        try? await send(client, now: now)
    }

    private func send(_ client: ServerClient, now: Date) async throws {
        let server = client.baseURL.absoluteString
        if lastServer != server {
            cache.fingerprint = nil
            lastServer = server
        }
        var since = Date(timeIntervalSince1970: 0)
        let machine = self.machine
        if store.string(forKey: "tokensToldTo") == server,
           store.integer(forKey: "tokensVersion") >= Self.currentVersion,
           let told = store.object(forKey: "tokensToldAt") as? Date {
            // The last days again: one is only complete once it is over.
            since = Calendar.current.date(byAdding: .day, value: -2, to: Calendar.current.startOfDay(for: told)) ?? since
        } else {
            // Before reading everything: would this server take it?
            try await client.sendWork(machine: machine, [])
        }

        // Behind everything else: the first time there can be gigabytes of logs.
        let from = since
        let activeCache: AgentLogs.Cache? = from.timeIntervalSince1970 == 0 ? nil : cache
        let result = await Task.detached(priority: .background) {
            AgentLogs.readIncremental(since: from, cache: activeCache)
        }.value
        guard result.changed else { return }
        do {
            if !result.rows.isEmpty { try await client.sendWork(machine: machine, result.rows) }
            store.set(server, forKey: "tokensToldTo")
            store.set(now, forKey: "tokensToldAt")
            store.set(Self.currentVersion, forKey: "tokensVersion")
        } catch {
            cache.fingerprint = nil
            throw error
        }
    }

    /// Stable lowercase machine name, persisted once so DHCP/Wi-Fi hostname changes
    /// never split this Mac's history into two machines on the server.
    private var machine: String {
        if let saved = store.string(forKey: "tokensMachine"), !saved.isEmpty { return saved }
        let raw = ProcessInfo.processInfo.hostName.split(separator: ".").first.map(String.init) ?? "mac"
        let clean = String(raw.trimmingCharacters(in: .whitespacesAndNewlines).lowercased().prefix(60))
        let name = clean.isEmpty ? "mac" : clean
        store.set(name, forKey: "tokensMachine")
        return name
    }
}
