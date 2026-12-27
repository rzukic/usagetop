import Foundation

/// Tells the user's own server, once an hour, what the coding agents on this Mac
/// went through: a total for each day, provider and model, and the Mac's name.
/// Only while a server is set; nothing goes anywhere else.
actor TokenReport {
    private static let every: TimeInterval = 3600
    private let store = UserDefaults.standard
    private var next = Date.distantPast
    private var running = false

    func nudge(_ client: ServerClient, now: Date = Date()) async {
        guard now >= next, !running else { return }
        next = now.addingTimeInterval(Self.every)
        running = true
        defer { running = false }
        // What fails now is told the next hour: `told` only moves on once it arrived.
        try? await send(client, now: now)
    }

    private func send(_ client: ServerClient, now: Date) async throws {
        let server = client.baseURL.absoluteString
        var since = Date(timeIntervalSince1970: 0)
        if store.string(forKey: "tokensToldTo") == server, let told = store.object(forKey: "tokensToldAt") as? Date {
            // The last days again: one is only complete once it is over.
            since = Calendar.current.date(byAdding: .day, value: -2, to: Calendar.current.startOfDay(for: told)) ?? since
        } else {
            // Before reading everything: would this server take it?
            try await client.sendWork(machine: Self.machine, [])
        }

        // Behind everything else: the first time there can be gigabytes of logs.
        let from = since
        let rows = await Task.detached(priority: .background) { AgentLogs.read(since: from) }.value
        if !rows.isEmpty { try await client.sendWork(machine: Self.machine, rows) }
        store.set(server, forKey: "tokensToldTo")
        store.set(now, forKey: "tokensToldAt")
    }

    private static var machine: String {
        let name = ProcessInfo.processInfo.hostName.split(separator: ".").first.map(String.init) ?? "Mac"
        return String(name.prefix(60))
    }
}
