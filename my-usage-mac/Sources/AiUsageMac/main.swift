import AppKit

// A menu bar app has no window most of the time, so AppKit is free to reap it the
// moment the panel closes. The opt-outs below stop the system terminating an idle
// app, and the delegate refuses to treat the panel closing as the last window.
@MainActor
final class AppDelegate: NSObject, NSApplicationDelegate {
    private var status: StatusController?
    private var updater: Updater?
    private var ipc: Ipc.Server?

    func applicationDidFinishLaunching(_ notification: Notification) {
        ProcessInfo.processInfo.disableAutomaticTermination("usagetop lives in the menu bar")
        ProcessInfo.processInfo.disableSuddenTermination()

        // `--export-sample <file>`: the sample accounts and their history, as the
        // server sends them, for the other apps' screenshots.
        if let index = CommandLine.arguments.firstIndex(of: "--export-sample"), index + 1 < CommandLine.arguments.count {
            let data = MainActor.assumeIsolated { SampleData.wire(now: Date()) }
            try? data.write(to: URL(fileURLWithPath: CommandLine.arguments[index + 1]))
            exit(data.isEmpty ? 1 : 0)
        }

        // `--local-selftest`: exercises the no-server mode against a throwaway
        // account store, prints what it saw, and quits.
        if CommandLine.arguments.contains("--local-selftest") {
            Task {
                let failures = await LocalSelfTest.run()
                exit(failures == 0 ? 0 : 1)
            }
            return
        }

        // `--agent-logs`: prints what the coding agents' logs on this Mac add up
        // to, a line for each day, provider and model, and quits.
        if CommandLine.arguments.contains("--agent-logs") {
            for row in AgentLogs.read(since: Date(timeIntervalSince1970: 0)) {
                print(row.day, row.provider, row.model, row.total, row.input, row.cached, row.written, row.writtenLong, row.output)
            }
            exit(0)
        }

        let model = AppModel()
        // Not while drawing screenshots: those runs quit by themselves.
        let drawing = CommandLine.arguments.contains("--snapshot") || CommandLine.arguments.contains("--showcase")
        if !drawing {
            // An update an earlier run downloaded goes in before anything is
            // shown, and the new version takes over.
            if model.updater.start() {
                NSApplication.shared.terminate(nil)
                return
            }
            updater = model.updater
        }

        let controller = StatusController(model: model)
        controller.start()
        status = controller
        if !drawing {
            ipc = Ipc.Server.start { command in
                await Cli.handleIpc(command, model: model)
            }
        }
    }

    /// A downloaded update goes in as the app leaves.
    func applicationWillTerminate(_ notification: Notification) {
        ipc?.stop()
        ipc = nil
        updater?.installOnQuit()
    }

    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool {
        false
    }
}

// CLI commands (`usagetop status`, `usagetop refresh`, ...) run before AppKit
// starts so agent/script calls return in milliseconds without launching a GUI.
Cli.runIfRequested()

// Top-level code runs on the main thread, so the main actor is already the
// current one; assumeIsolated says so to the compiler.
MainActor.assumeIsolated {
    let application = NSApplication.shared
    let delegate = AppDelegate()
    application.delegate = delegate
    application.setActivationPolicy(.accessory)
    application.run()
}
