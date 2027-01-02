// Hands out OAuth access tokens and refreshes them, one refresh at a time per account. Rotating refresh tokens
// (GitLab, Bitbucket, Microsoft Entra) are single-use: two refreshes with the same refresh token, or a rotated pair
// that never got saved, lose the account. So:
// - concurrent callers of one account await the same refresh (exactly one token request);
// - the new pair is written through the store before any caller gets the new access token, and a failed write hands
//   out nothing;
// - right before a token request the stored pair is read again (uncached, it may be shared with other processes), and
//   a pair another process already rotated is used as is;
// - a rejected refresh reads the store once more: a usable pair saved meanwhile is used as is, else it retries once with
//   a newer refresh token, else marks the account "reconnect needed": no request is made for that pair again, and the
//   mark clears when the store holds another pair;
// - `forget` (Disconnect, a new sign-in) stops a renewal in flight: it sends no request, saves nothing and hands out
//   nothing after that, so the old grant never brings back or overwrites the account.
// No error or description holds a token.
//
// The rules are the Rust core's (histq-core/src/hosting/refresher.rs), which asks for the store, the token request and the
// time through `CoreHosting`.
import Foundation

public actor OAuthRefresher {
    /// An account's tokens as the store keeps them. Its descriptions never show the tokens.
    public struct TokenPair: Sendable, Equatable, CustomStringConvertible, CustomDebugStringConvertible,
        CustomReflectable
    {
        public var accessToken: String
        public var refreshToken: String?
        /// When the access token expires; nil when the host did not say.
        public var expiresAt: Date?

        public init(accessToken: String, refreshToken: String? = nil, expiresAt: Date? = nil) {
            self.accessToken = accessToken
            self.refreshToken = refreshToken
            self.expiresAt = expiresAt
        }

        public var description: String {
            let expiry = expiresAt.map { "\($0)" } ?? "none"
            return "OAuthRefresher.TokenPair(refresh: \(refreshToken == nil ? "none" : "set"), expiresAt: \(expiry))"
        }
        public var debugDescription: String { description }
        public var customMirror: Mirror { Mirror(self, children: ["expiresAt": expiresAt as Any]) }
    }

    /// Where the pairs live (the app's Keychain). `read` must not answer from a per-process cache: another process
    /// may have rotated the pair.
    public protocol Store: Sendable {
        func read(_ key: String) async throws -> TokenPair?
        func write(_ pair: TokenPair, for key: String) async throws
    }

    /// The host's token request of the account `key` with a refresh token. It throws `HostingError.unauthorized`
    /// (401) or `HostingError.http(status: 400, _)` when the token endpoint rejects the grant (`invalid_grant`), which
    /// is what `HostingHTTP.error(for:data:)` makes of those answers; any other error counts as transient.
    public typealias Refresh = @Sendable (_ key: String, _ refreshToken: String) async throws -> DeviceFlow.Token

    public enum RefresherError: LocalizedError, Sendable, CustomStringConvertible {
        /// The account must be connected again: no pair, no refresh token for an expired or refused access token, or
        /// the host rejected the refresh token.
        case reconnectNeeded
        /// The token request failed without a rejection (offline, timeout, 5xx); the stored pair is kept.
        case refreshFailed(any Error)
        /// The store could not be read, or the refreshed pair could not be saved (then no token was handed out, and a
        /// rotated refresh token is treated as used up).
        case storeFailed

        public var description: String {
            switch self {
            case .reconnectNeeded: "The account's sign-in expired. Connect the account again."
            case .refreshFailed(let error):
                "The sign-in could not be renewed: \(AIPrompts.redactingSecrets("\(error)"))"
            case .storeFailed: "The account's sign-in could not be read or saved in the Keychain."
            }
        }

        public var errorDescription: String? { description }
    }

    /// An access token expiring sooner than this is refreshed first.
    public static let expiryMargin: TimeInterval = 60

    /// The core's side: what each account handed out last, its renewal in flight and its mark.
    private let handle: CoreHandle
    /// One for all accounts: a caller finds the error of a renewal here that another caller started.
    private let hosting: CoreHosting

    public init(store: any Store, refresh: @escaping Refresh, now: @escaping @Sendable () -> Date = Date.init) {
        struct Reply: Decodable { let handle: UInt64 }
        handle = RustCore.must {
            let request = try CoreMessage("hosting.refresher.new", [String: String]())
            return try RustCore.call(request) { CoreHandle(try $0.decode(Reply.self).handle) }
        }
        hosting = CoreHosting(
            session: HostingHTTP.session, accounts: .init(store: store, refresh: refresh, now: now), handle: handle)
    }

    /// The access token of the account `key`. `rejecting` is the caller's one retry after a 401: the access token the
    /// host refused, which is never handed out again. A refresh runs only while that token is still the current one:
    /// when another caller or process already replaced it, the current token comes back without a request. Throws
    /// `RefresherError`, or `CancellationError` when `forget(_:)` ran during the renewal.
    public func token(for key: String, rejecting: String? = nil) async throws -> String {
        struct Request: Encodable {
            let handle: UInt64
            let key: String
            let rejected: GitInvocation.OrNull<CoreRequest.Span>
        }
        struct Reply: Decodable { let access_token: CoreRequest.Span }
        var bytes = Data()
        let rejected = rejecting.map { bytes.add($0) }
        let request = try CoreMessage(
            "hosting.refresher.token", Request(handle: handle.id, key: key, rejected: .init(value: rejected)), bytes: bytes)
        let message = try await hosting.run(request) { @Sendable [hosting] failure in
            struct Fields: Decodable { let reason: String }
            // Any other is the error of the renewal.
            guard failure.kind == "renewal_failed", let fields = failure.fields(Fields.self) else {
                return RefresherError.refreshFailed(hosting.error(of: failure))
            }
            return fields.reason == "store_failed" ? RefresherError.storeFailed : .reconnectNeeded
        }
        return message.bytes.text(try message.decode(Reply.self).access_token)
    }

    /// Drops what the refresher keeps of the account `key` (its last pair and a reconnect mark) and stops its renewal
    /// in flight: on Disconnect, and around saving a new sign-in.
    public func forget(_ key: String) {
        struct Request: Encodable {
            let handle: UInt64
            let key: String
        }
        RustCore.must {
            try RustCore.call(CoreMessage("hosting.refresher.forget", Request(handle: handle.id, key: key))) { _ in }
        }
    }
}
