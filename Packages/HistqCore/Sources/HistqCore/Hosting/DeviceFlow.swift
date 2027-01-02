// The OAuth device flow (RFC 8628) of GitHub and GitLab: `start()` asks for a user code the user types at the
// verification URL, then `waitForToken(_:)` polls the token endpoint until the user approves. GitHub's endpoints are
// `https://<host>/login/device/code` and `https://<host>/login/oauth/access_token` (the web host, not the API host),
// GitLab's `https://<host>[/<basePath>]/oauth/authorize_device` and `.../oauth/token`. Both report the flow's states as
// `error` codes, GitHub in a 200 answer and GitLab (as RFC 8628 says) in a 400, read either way:
// `authorization_pending` (poll again), `slow_down` (wait 5 s longer from now on), `expired_token` and `access_denied`.
// The wait is an injected `sleep`, so tests never wait, and the time slept counts against the code's `expires_in` so a
// flow cannot poll forever. `refresh(_:)` trades a refresh token for new tokens at the same token endpoint. A GitLab
// request never follows a redirect off its origin or outside `<basePath>/oauth`.
//
// The flow itself is the Rust core's (histq-core/src/hosting/device.rs): here are its types, and the checks of `init`.
import Foundation

public struct DeviceFlow: Sendable {
    /// What `start()` returns: show `userCode` and open `verificationURI`.
    public struct DeviceCode: Sendable, Equatable, Decodable {
        public var deviceCode: String
        public var userCode: String
        public var verificationURI: String
        /// `verificationURI` with the user code filled in, when the host sends it (GitLab).
        public var verificationURIComplete: String?
        /// Seconds until the codes expire.
        public var expiresIn: Int
        /// Seconds to wait between polls.
        public var interval: Int

        public init(
            deviceCode: String, userCode: String, verificationURI: String, verificationURIComplete: String? = nil,
            expiresIn: Int, interval: Int
        ) {
            self.deviceCode = deviceCode
            self.userCode = userCode
            self.verificationURI = verificationURI
            self.verificationURIComplete = verificationURIComplete
            self.expiresIn = expiresIn
            self.interval = interval
        }

        enum CodingKeys: String, CodingKey {
            case deviceCode = "device_code"
            case userCode = "user_code"
            case verificationURI = "verification_uri"
            case verificationURIComplete = "verification_uri_complete"
            case expiresIn = "expires_in"
            case interval
        }
    }

    /// What `waitForToken(_:)` returns. `refreshToken` and `expiresIn` are there only when the host sends them
    /// (GitLab's documented device grant has no refresh token). Its descriptions never show the tokens.
    public struct Token: Sendable, Equatable, CustomStringConvertible, CustomDebugStringConvertible, CustomReflectable {
        public var accessToken: String
        public var refreshToken: String?
        /// Seconds until the access token expires.
        public var expiresIn: Int?

        public init(accessToken: String, refreshToken: String? = nil, expiresIn: Int? = nil) {
            self.accessToken = accessToken
            self.refreshToken = refreshToken
            self.expiresIn = expiresIn
        }

        public var description: String {
            let expiry = expiresIn.map(String.init) ?? "none"
            return "DeviceFlow.Token(refresh: \(refreshToken == nil ? "none" : "set"), expiresIn: \(expiry))"
        }
        public var debugDescription: String { description }
        public var customMirror: Mirror { Mirror(self, children: ["expiresIn": expiresIn as Any]) }
    }

    public enum DeviceFlowError: Error, Equatable, Sendable, CustomStringConvertible {
        /// No OAuth client ID (`HistqGitHubClientID` or `HistqGitLabClientID` is empty).
        case missingClientID
        /// The user did not enter the code in time.
        case expired
        /// The user pressed Cancel on the host.
        case accessDenied
        /// Any other OAuth error code (`device_flow_disabled`, `incorrect_client_credentials`...).
        case failed(code: String, description: String?)

        /// The GitHub wording; `message(provider:)` names another host.
        public var description: String { message(provider: "GitHub") }

        /// The user-facing text, naming the host's product (`provider`: "GitHub", "GitLab").
        public func message(provider: String) -> String {
            switch self {
            case .missingClientID:
                provider == "GitHub" ? "No GitHub OAuth App client ID is set." : "No \(provider) application ID is set."
            case .expired: "The code expired before it was entered. Start again."
            case .accessDenied: "The authorization was cancelled on \(provider)."
            case .failed(let code, let description):
                "\(provider) sign-in failed (\(code))" + (description.map { ": \($0)" } ?? ".")
            }
        }
    }

    public let kind: HostingKind
    public let host: String
    /// GitLab's relative URL root as segments; always empty for GitHub.
    public let basePath: [String]
    public let clientID: String
    public let scopes: [String]
    private let hosting: CoreHosting

    /// `scopes` (nil for the kind's own): on GitHub `repo` for private repositories and HTTPS pushes, `read:org` for
    /// organization repositories, `workflow` because GitHub refuses a push that changes `.github/workflows` without
    /// it; on GitLab `api`, `read_user`, `read_repository` and `write_repository`. `basePath` is GitLab's relative URL
    /// root (ignored for GitHub). Throws `HostingError.invalidHost` or `DeviceFlowError.missingClientID`.
    public init(
        kind: HostingKind = .github, host: String = "github.com", basePath: String? = nil, clientID: String,
        scopes: [String]? = nil, session: URLSession = HostingHTTP.session,
        sleep: @escaping @Sendable (Duration) async throws -> Void = { try await Task.sleep(for: $0) }
    ) throws {
        let segments = kind == .gitlab ? GitLabClient.basePathSegments(basePath) : []
        guard let validHost = HostingHTTP.validatedHost(host), let segments,
              URL(string: "https://\(validHost)" + segments.map { "/" + $0 }.joined()) != nil
        else {
            throw HostingError.invalidHost(host)
        }
        guard !clientID.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else {
            throw DeviceFlowError.missingClientID
        }
        self.kind = kind
        self.host = validHost
        self.basePath = segments
        self.clientID = clientID
        self.scopes = scopes ?? (kind == .github ? ["repo", "read:org", "workflow"]
            : ["api", "read_user", "read_repository", "write_repository"])
        hosting = CoreHosting(session: session, sleep: sleep)
    }

    /// Asks for a device code and a user code.
    public func start() async throws -> DeviceCode {
        struct Start: Encodable {
            let flow: Flow
            let scopes: [String]
        }
        struct Reply: Decodable {
            let device_code: CoreRequest.Span
            let user_code: String
            let verification_uri: String
            let verification_uri_complete: String?
            let expires_in: Int
            let interval: Int
        }
        let request = try CoreMessage("hosting.device.start", Start(flow: flow, scopes: scopes))
        let message = try await hosting.run(request, ownError: Self.error)
        let reply: Reply = try message.decode()
        return DeviceCode(
            deviceCode: message.bytes.text(reply.device_code), userCode: reply.user_code,
            verificationURI: reply.verification_uri, verificationURIComplete: reply.verification_uri_complete,
            expiresIn: reply.expires_in, interval: reply.interval)
    }

    /// Polls until the user approves and returns the tokens. Waits the code's `interval` between polls, 1 to 60 s, and
    /// for its `expiresIn`, at most 30 minutes. Throws `DeviceFlowError.expired`, `.accessDenied` or `.failed`, a
    /// `HostingError` for an HTTP failure or an unusable token, or `CancellationError`.
    public func waitForToken(_ code: DeviceCode) async throws -> Token {
        struct Wait: Encodable {
            let flow: Flow
            let device_code: CoreRequest.Span
            let expires_in: Int
            let interval: Int
        }
        let secret = Data(code.deviceCode.utf8)
        return try await token(CoreMessage(
            "hosting.device.wait",
            Wait(flow: flow, device_code: [0, secret.count], expires_in: code.expiresIn, interval: code.interval),
            bytes: secret))
    }

    /// A new access token for `refreshToken` (`grant_type=refresh_token`, RFC 6749 section 6) from the token endpoint.
    /// A rejected grant throws as `OAuthRefresher.Refresh` says: `HostingError.unauthorized` for a 401,
    /// `HostingError.http(status: 400, _)` for a 400 (`invalid_grant`) or an OAuth error in a 200 answer; any other
    /// failure is another `HostingError`.
    public func refresh(_ refreshToken: String) async throws -> Token {
        struct Refresh: Encodable {
            let flow: Flow
            let refresh_token: CoreRequest.Span
        }
        let secret = Data(refreshToken.utf8)
        return try await token(CoreMessage(
            "hosting.device.refresh", Refresh(flow: flow, refresh_token: [0, secret.count]), bytes: secret))
    }

    /// The `FLOW` of histq_core.h.
    private struct Flow: Encodable {
        let kind: HostingKind
        let host: String
        let base_path: [String]
        let client_id: String
    }

    private var flow: Flow { Flow(kind: kind, host: host, base_path: basePath, client_id: clientID) }

    /// The tokens that `request` brings. As a write: the host has replaced the refresh token once it answers, so a cancel
    /// that comes then must not lose the new one.
    private func token(_ request: CoreMessage) async throws -> Token {
        try await Token(hosting.write(request, ownError: Self.error))
    }

    private static func error(_ failure: CoreFailure) -> DeviceFlowError? {
        struct Fields: Decodable {
            let reason: String
            let code: String?
            let description: String?
        }
        guard failure.kind == "device_flow_failed", let fields = failure.fields(Fields.self) else { return nil }
        switch fields.reason {
        case "expired": return .expired
        case "access_denied": return .accessDenied
        default: return .failed(code: fields.code ?? "", description: fields.description)
        }
    }
}

/// The `TOKENS` of histq_core.h, in both directions.
extension DeviceFlow.Token {
    init(_ message: CoreMessage) throws {
        struct Reply: Decodable {
            let access_token: CoreRequest.Span
            let refresh_token: CoreRequest.Span?
            let expires_in: Int?
        }
        let reply: Reply = try message.decode()
        self.init(
            accessToken: message.bytes.text(reply.access_token),
            refreshToken: reply.refresh_token.map { message.bytes.text($0) }, expiresIn: reply.expires_in)
    }

    var message: CoreMessage {
        get throws {
            struct Answer: Encodable {
                let access_token: CoreRequest.Span
                let refresh_token: GitInvocation.OrNull<CoreRequest.Span>
                let expires_in: GitInvocation.OrNull<Int>
            }
            var bytes = Data()
            let answer = Answer(
                access_token: bytes.add(accessToken), refresh_token: .init(value: refreshToken.map { bytes.add($0) }),
                expires_in: .init(value: expiresIn))
            return try CoreMessage(answer: answer, bytes: bytes)
        }
    }
}
