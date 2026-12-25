// Backs the "Trust host" banner: ssh runs with `BatchMode=yes`, so an unknown host key fails with
// `GitError.hostKey` instead of prompting. The Rust core (core/histq-core/src/hostkey.rs) finds the host (from the
// error or the remote URL), scans its keys with `ssh-keyscan` and fingerprints them for the user to compare. Only when
// the user confirms does this file append exactly those lines to known_hosts. It never edits or removes a line, and
// adds none when the host has another key there. `ssh-keyscan` is found on the PATH of the environment it is given.
import Foundation

public struct HostKeyTrust: Sendable {
    public struct Host: Sendable, Hashable {
        public let name: String
        /// nil = the default port 22.
        public let port: Int?

        public init(name: String, port: Int? = nil) {
            self.name = name
            self.port = port
        }

        /// How known_hosts names it: `name`, or `[name]:port` for another port.
        public var knownHostsName: String {
            if let port, port != 22 { return "[\(name)]:\(port)" }
            return name
        }
    }

    public struct Key: Sendable, Hashable {
        /// The known_hosts line (`<host> <type> <base64>`), appended as is by `trust`.
        public let line: String
        public let type: String
        /// `SHA256:...`, as `ssh-keygen -lf` prints it.
        public let fingerprint: String
    }

    public struct Scan: Sendable, Hashable {
        public let host: Host
        public let keys: [Key]
    }

    public enum TrustError: Error, Equatable, Sendable {
        /// Empty, starting with `-`, or containing whitespace, a control character or `,`.
        case invalidHost(String)
        case invalidPort(Int)
        case noKeys(host: String)
        case toolNotFound(String)
        /// known_hosts already has another key of the same type for the host, by its name there. Nothing was written.
        case keyChanged(host: String)
    }

    /// The complete environment of `ssh-keyscan` (its PATH finds it).
    public let environment: [String: String]

    public init(environment: [String: String]) {
        self.environment = environment
    }

    /// `~/.ssh/known_hosts`.
    public static var defaultKnownHosts: URL {
        URL(filePath: NSHomeDirectory()).appending(path: ".ssh/known_hosts")
    }

    // MARK: - Finding the host

    /// The host of a `.hostKey` error (`No <type> host key is known for <host> ...`, `Host key for <host>
    /// has changed ...`); nil for other errors or when ssh did not name it (use the remote URL then).
    public static func host(from error: GitError) -> Host? {
        readError(error)?.host.map(Host.init)
    }

    /// True when ssh reported a changed key (a possible attack): the UI must warn instead of offering a
    /// plain "Trust host".
    public static func isKeyChanged(_ error: GitError) -> Bool {
        readError(error)?.key_changed ?? false
    }

    private struct ErrorReply: Decodable {
        let host: HostMessage?
        let key_changed: Bool
    }

    private static func readError(_ error: GitError) -> ErrorReply? {
        guard case .hostKey(_, let tail) = error else { return nil }
        return RustCore.must {
            try RustCore.call(CoreMessage("hostkey.from_error", ["stderr_tail": tail])) { try $0.decode() }
        }
    }

    /// The ssh host of a remote URL: `ssh://[user@]host[:port]/path` (also `git+ssh://`, `ssh+git://`,
    /// `[v6]` hosts) or scp-like `[user@]host:path`. nil for other transports and local paths.
    public static func host(fromRemoteURL url: String) -> Host? {
        struct Request: Encodable {
            let url: String
            let drives = false
        }
        struct Reply: Decodable { let host: HostMessage? }
        let reply = RustCore.must {
            try RustCore.call(CoreMessage("hostkey.from_url", Request(url: url))) { try $0.decode(Reply.self) }
        }
        return reply.host.map(Host.init)
    }

    /// Throws unless `host` is safe to pass to ssh-keyscan and to write into known_hosts.
    /// Only host-name and IP characters are allowed (`:` for an IPv6 literal), so a written line can never
    /// carry known_hosts pattern syntax (`*`, `?`, `!`, `[`, `]`, `|`, `@`, `,`, `#`) or whitespace.
    public static func validate(_ host: Host) throws {
        do {
            try RustCore.call(CoreMessage("hostkey.check", HostMessage(host))) { _ in }
        } catch {
            throw Self.error(error, for: host)
        }
    }

    // MARK: - Scan and trust

    /// Scans the host's keys and fingerprints them. Writes nothing.
    public func scan(_ host: Host) async throws -> Scan {
        try Self.validate(host)
        struct Request: Encodable {
            let program: String
            let cwd: String
            let env: [String: String]
            let stop_mode = "interrupt"
            let host: HostMessage
        }
        struct Reply: Decodable {
            struct Key: Decodable {
                let line: String
                let type: String
                let fingerprint: String
            }
            let keys: [Key]
        }
        let request = Request(
            program: try tool("ssh-keyscan").path, cwd: workingDirectory.path, env: environment,
            host: HostMessage(host))
        let reply: CoreMessage
        do {
            reply = try await RustCore.run(CoreMessage("hostkey.scan", request))
        } catch {
            throw Self.error(error, for: host)
        }
        let keys = try reply.decode(Reply.self).keys
        return Scan(host: host, keys: keys.map { Key(line: $0.line, type: $0.type, fingerprint: $0.fingerprint) })
    }

    /// Appends the scan's lines to `knownHosts` (created with mode 600, its folder with 700, if missing).
    /// Existing bytes are never changed; a missing final newline is added before the new lines. Throws
    /// `TrustError.keyChanged` and writes nothing when the host has another key of a scanned type there.
    public func trust(_ scan: Scan, knownHosts: URL = HostKeyTrust.defaultKnownHosts) throws {
        try Self.validate(scan.host)
        guard !scan.keys.isEmpty else { throw TrustError.noKeys(host: scan.host.knownHostsName) }
        let folder = knownHosts.deletingLastPathComponent()
        if !FileManager.default.fileExists(atPath: folder.path) {
            try FileManager.default.createDirectory(
                at: folder, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
        }
        let fd = open(knownHosts.path, O_RDWR | O_APPEND | O_CREAT | O_CLOEXEC, 0o600)
        guard fd >= 0 else { throw CocoaError(.fileWriteUnknown, userInfo: [NSFilePathErrorKey: knownHosts.path]) }
        let handle = FileHandle(fileDescriptor: fd, closeOnDealloc: true)
        defer { try? handle.close() }
        struct Request: Encodable {
            let host: HostMessage
            let lines: [String]
        }
        let request = Request(host: HostMessage(scan.host), lines: scan.keys.map(\.line))
        let present = try handle.readToEnd() ?? Data()
        let addition: Data
        do {
            addition = try RustCore.call(CoreMessage("hostkey.addition", request, bytes: present)) { Data($0.bytes) }
        } catch {
            throw Self.error(error, for: scan.host)
        }
        try handle.write(contentsOf: addition)
    }

    // MARK: - Helpers

    /// The core's error as one of this type; one of the scan's process is a `GitError`.
    private static func error(_ error: any Error, for host: Host) -> any Error {
        switch (error as? CoreFailure)?.kind {
        case "invalid_host": TrustError.invalidHost(host.name)
        case "invalid_port": TrustError.invalidPort(host.port ?? 22)
        case "no_keys": TrustError.noKeys(host: host.knownHostsName)
        case "key_changed": TrustError.keyChanged(host: host.knownHostsName)
        default: GitError.from(error)
        }
    }

    private var workingDirectory: URL {
        URL(filePath: environment["TMPDIR"] ?? NSTemporaryDirectory(), directoryHint: .isDirectory)
    }

    /// The first executable `name` on the environment's PATH.
    private func tool(_ name: String) throws -> URL {
        for folder in (environment["PATH"] ?? "").split(separator: ":") where folder.hasPrefix("/") {
            let url = URL(filePath: String(folder), directoryHint: .isDirectory).appending(path: name)
            if FileManager.default.isExecutableFile(atPath: url.path) { return url }
        }
        throw TrustError.toolNotFound(name)
    }
}

/// The `HOST` of histq_core.h.
private struct HostMessage: Codable {
    let name: String
    let port: Int?

    init(_ host: HostKeyTrust.Host) {
        name = host.name
        port = host.port
    }
}

extension HostKeyTrust.Host {
    fileprivate init(_ message: HostMessage) {
        self.init(name: message.name, port: message.port)
    }
}
