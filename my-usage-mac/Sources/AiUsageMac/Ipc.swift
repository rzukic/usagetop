import Darwin
import Foundation

/// A local Unix-domain socket for talking to the running menu bar app from the
/// `usagetop` CLI (`usagetop status`, `usagetop refresh`). User-only (`0600`),
/// one command line in, UTF-8 answer out. Never exposes tokens or credentials.
enum Ipc {
    static var socketPath: String {
        let caches = FileManager.default.urls(for: .cachesDirectory, in: .userDomainMask).first
            ?? FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent("Library/Caches")
        let folder = caches.appendingPathComponent("io.github.rzukic.usagetop.mac", isDirectory: true)
        try? FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        let candidate = folder.appendingPathComponent("usagetop.sock").path
        // sockaddr_un.sun_path holds at most 104 bytes including NUL on macOS.
        if candidate.utf8.count < 100 { return candidate }
        return (NSTemporaryDirectory() as NSString).appendingPathComponent("usagetop-\(getuid()).sock")
    }

    private static func makeAddress(_ path: String) -> (sockaddr_un, socklen_t)? {
        var addr = sockaddr_un()
        addr.sun_family = sa_family_t(AF_UNIX)
        let bytes = Array(path.utf8)
        let cap = MemoryLayout.size(ofValue: addr.sun_path)
        guard bytes.count < cap else { return nil }
        withUnsafeMutablePointer(to: &addr.sun_path) { ptr in
            ptr.withMemoryRebound(to: UInt8.self, capacity: cap) { dst in
                for i in 0..<bytes.count { dst[i] = bytes[i] }
                dst[bytes.count] = 0
            }
        }
        return (addr, socklen_t(MemoryLayout<sockaddr_un>.size))
    }

    private static func setTimeout(_ fd: Int32, seconds: Int) {
        var tv = timeval(tv_sec: seconds, tv_usec: 0)
        setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))
        setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))
        var one: Int32 = 1
        setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &one, socklen_t(MemoryLayout<Int32>.size))
    }

    /// Sends one command line to the running app and returns its answer, or nil if none is listening.
    static func send(_ command: String, timeoutSec: Int = 3) -> String? {
        guard let (initialAddr, len) = makeAddress(socketPath) else { return nil }
        var addr = initialAddr
        let fd = socket(AF_UNIX, SOCK_STREAM, 0)
        guard fd >= 0 else { return nil }
        defer { close(fd) }
        setTimeout(fd, seconds: timeoutSec)

        let connected = withUnsafePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { connect(fd, $0, len) }
        }
        guard connected == 0 else { return nil }

        let payload = Array((command + "\n").utf8)
        var sent = 0
        while sent < payload.count {
            let n = payload.withUnsafeBytes { write(fd, $0.baseAddress! + sent, payload.count - sent) }
            if n <= 0 { return nil }
            sent += n
        }
        shutdown(fd, SHUT_WR)

        var reply = Data()
        var buf = [UInt8](repeating: 0, count: 4096)
        while true {
            let n = read(fd, &buf, buf.count)
            if n > 0 { reply.append(buf, count: n) }
            else { break }
        }
        return String(data: reply, encoding: .utf8)
    }

    /// Background listener owned by the GUI app. Blocked in kernel `accept()` when idle (0% CPU).
    final class Server: @unchecked Sendable {
        private let fd: Int32
        private let path: String
        private let queue = DispatchQueue(label: "io.github.rzukic.usagetop.ipc", qos: .utility)
        private var stopped = false

        private init(fd: Int32, path: String) {
            self.fd = fd
            self.path = path
        }

        static func start(handler: @escaping @Sendable (String) async -> String) -> Server? {
            let path = Ipc.socketPath
            if FileManager.default.fileExists(atPath: path) {
                if Ipc.send("ping", timeoutSec: 1) != nil { return nil }
                unlink(path)
            }
            guard let (initialAddr, len) = makeAddress(path) else { return nil }
            var addr = initialAddr
            let fd = socket(AF_UNIX, SOCK_STREAM, 0)
            guard fd >= 0 else { return nil }

            let bound = withUnsafePointer(to: &addr) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { bind(fd, $0, len) }
            }
            guard bound == 0 else {
                close(fd)
                return nil
            }
            chmod(path, 0o600)
            guard listen(fd, 8) == 0 else {
                close(fd)
                unlink(path)
                return nil
            }

            let server = Server(fd: fd, path: path)
            server.acceptLoop(handler: handler)
            return server
        }

        private func acceptLoop(handler: @escaping @Sendable (String) async -> String) {
            queue.async { [weak self] in
                while let self, !self.stopped {
                    let client = accept(self.fd, nil, nil)
                    if client < 0 {
                        if errno == EINTR { continue }
                        break
                    }
                    Ipc.setTimeout(client, seconds: 20)
                    Task.detached(priority: .userInitiated) {
                        defer { close(client) }
                        var line = Data()
                        var buf = [UInt8](repeating: 0, count: 1024)
                        while line.count < 4096 {
                            let n = read(client, &buf, buf.count)
                            if n <= 0 { break }
                            line.append(buf, count: n)
                            if buf[0..<n].contains(10) { break }
                        }
                        let raw = String(data: line, encoding: .utf8) ?? ""
                        let cmd = raw.split(separator: "\n", maxSplits: 1).first.map { String($0).trimmingCharacters(in: .whitespacesAndNewlines) } ?? ""
                        let answer = await handler(cmd)
                        let out = Array(answer.utf8)
                        var offset = 0
                        while offset < out.count {
                            let n = out.withUnsafeBytes { write(client, $0.baseAddress! + offset, out.count - offset) }
                            if n <= 0 { break }
                            offset += n
                        }
                    }
                }
            }
        }

        func stop() {
            guard !stopped else { return }
            stopped = true
            shutdown(fd, SHUT_RDWR)
            close(fd)
            unlink(path)
        }

        deinit { stop() }
    }
}
