// A git remote URL split into the host it reaches and the path that names the repository. The host decides where a
// token goes, so it is the strict `HostingHTTP.validatedHost` form; the userinfo only identifies, it is never kept. The
// rules are the Rust core's (histq-core/src/hosting/remote.rs).
import Foundation

/// The host and path of `https://[user@]host[:port]/path`, `ssh://[user@]host[:port]/path` (also `git+ssh://`,
/// `ssh+git://`) and the scp-like `[user@]host:path` (a colon before any slash, as in
/// `HostKeyTrust.host(fromRemoteURL:)`). An https URL keeps its port (it is the API's port too); an ssh port is
/// dropped. The userinfo is everything before the last `@` of the authority (the host ssh and curl reach).
public struct RemoteURL: Sendable, Equatable {
    /// Lowercase, from `HostingHTTP.validatedHost(_:)`.
    public var host: String
    /// The percent-decoded path segments, without a trailing `/` or `.git`: never empty, `.`, `..` or holding `/`.
    public var segments: [String]
    /// A userinfo with a user name only (`git@`, `org@dev.azure.com`).
    public var hasUsername: Bool
    /// A userinfo with a password (`user:token@`), which a remote URL should not carry.
    public var hasPassword: Bool

    /// nil for other schemes, local paths, a host `validatedHost` refuses, an empty path, and an empty, `.`, `..`
    /// or undecodable segment.
    public init?(_ url: String) {
        struct Request: Encodable {
            let url: String
            let drives = false
        }
        struct Remote: Decodable {
            let host: String
            let segments: [String]
            let has_username: Bool
            let has_password: Bool
        }
        struct Reply: Decodable { let remote: Remote? }
        let reply = RustCore.must {
            try RustCore.call(CoreMessage("hosting.remote_url", Request(url: url))) { try $0.decode(Reply.self) }
        }
        guard let remote = reply.remote else { return nil }
        host = remote.host
        segments = remote.segments
        hasUsername = remote.has_username
        hasPassword = remote.has_password
    }
}
