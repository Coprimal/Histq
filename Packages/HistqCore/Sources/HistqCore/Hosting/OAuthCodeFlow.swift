// The OAuth authorization code grant (RFC 6749 section 4.1) with a loopback redirect (RFC 8252 section 7.3), for hosts
// without a device flow (Bitbucket Cloud, Microsoft Entra for Azure DevOps). `start()` makes the authorize URL with a fresh random `state` (and, for a host
// that takes it, a PKCE S256 challenge, RFC 7636); the app opens it in the browser and listens on the redirect URI's
// loopback port; `code(fromCallback:for:)` reads the callback's request target and refuses another path and a missing,
// repeated or wrong `state`; `exchange(_:for:)` trades the code at the token endpoint, and `refresh(_:)` a refresh
// token (rotated on each use by Bitbucket and Entra) for new tokens, as `OAuthRefresher.Refresh` wants. Requests go only to the
// token endpoint (https; a redirect off its origin or path is not followed). A confidential client's secret (Bitbucket
// requires one) is passed in by the app, kept in memory, sent only in the token requests' `Authorization: Basic`
// header, and never shown by a description or an error, even when a server repeats it. A public client (Entra) has no
// secret: PKCE instead, and `client_id` in the form.
//
// The flow itself is the Rust core's (histq-core/src/hosting/oauth.rs): here are its types and the random bytes.
import Foundation

public struct OAuthCodeFlow: Sendable, CustomStringConvertible, CustomDebugStringConvertible, CustomReflectable {
    /// One sign-in: open `url`, then give its callback to `code(fromCallback:for:)` and the code to `exchange(_:for:)`.
    /// Its descriptions show only the authorize host.
    public struct Attempt: Sendable, CustomStringConvertible, CustomDebugStringConvertible, CustomReflectable {
        /// The authorize URL to open in the browser.
        public let url: URL
        let state: String
        /// The PKCE verifier, nil without PKCE.
        let codeVerifier: String?

        public var description: String { "OAuthCodeFlow.Attempt(\(url.host() ?? ""))" }
        public var debugDescription: String { description }
        public var customMirror: Mirror { Mirror(self, children: ["host": url.host() as Any]) }
    }

    public enum CodeFlowError: Error, Equatable, Sendable, CustomStringConvertible {
        /// No OAuth client ID, or an empty client secret.
        case missingClient
        /// A request on the redirect path that is not this sign-in's answer: a missing or wrong `state`, a
        /// repeated `state`, `error` or `code`, or no usable `code`.
        case invalidCallback
        /// The user declined on the host.
        case accessDenied
        /// Any other OAuth error code, from the callback or the token endpoint.
        case failed(code: String, description: String?)

        /// The Bitbucket wording; `message(provider:)` names another host.
        public var description: String { message(provider: "Bitbucket") }

        /// The user-facing text, naming the host's product (`provider`: "Bitbucket").
        public func message(provider: String) -> String {
            switch self {
            case .missingClient: "No \(provider) OAuth client ID or secret is set."
            case .invalidCallback: "The browser's answer did not come from this sign-in. Start again."
            case .accessDenied: "The authorization was cancelled on \(provider)."
            case .failed(let code, let description):
                "\(provider) sign-in failed (\(code))" + (description.map { ": \($0)" } ?? ".")
            }
        }
    }

    /// The callback URL registered on Histq's Bitbucket OAuth client.
    public static let bitbucketRedirectURI = URL(string: "http://127.0.0.1:47823/callback")!
    /// The Azure DevOps API's resource (`/.default`: the permissions granted to Histq's Entra app) and a refresh token.
    public static let azureDevOpsScopes = ["499b84ac-1321-427f-aa17-267ca6975798/.default", "offline_access"]

    public let authorizeEndpoint: URL
    public let tokenEndpoint: URL
    public let clientID: String
    /// The loopback URL the host sends the browser back to, exactly as registered.
    public let redirectURI: URL
    /// Sent as `scope` when not empty, in the authorize URL and the token requests (Bitbucket takes the scopes from the
    /// client's settings).
    public let scopes: [String]
    public let usesPKCE: Bool
    private let clientSecret: String?
    /// Tests replace it.
    var hosting: CoreHosting

    /// Throws `CodeFlowError.missingClient` for an empty client ID or secret, `HostingError.invalidHost` for an
    /// endpoint that is not https on a valid host (or has userinfo, a query or a fragment), or a redirect URI that is
    /// neither `http://127.0.0.1:<port>/<path>` nor `http://localhost:<port>` (no path: Entra's registered form).
    public init(
        authorizeEndpoint: URL, tokenEndpoint: URL, clientID: String, clientSecret: String? = nil, redirectURI: URL,
        scopes: [String] = [], usesPKCE: Bool = false, session: URLSession = HostingHTTP.session
    ) throws {
        self.authorizeEndpoint = authorizeEndpoint
        self.tokenEndpoint = tokenEndpoint
        self.clientID = clientID
        self.clientSecret = clientSecret
        self.redirectURI = redirectURI
        self.scopes = scopes
        self.usesPKCE = usesPKCE
        hosting = CoreHosting(session: session)
        struct Request: Encodable { let client: Client }
        struct Reply: Decodable { let callback_path: String }
        var bytes = Data()
        let request = Request(client: client(&bytes))
        callbackPath = try call("check", request, bytes) { try $0.decode(Reply.self).callback_path }
    }

    /// Histq's Bitbucket Cloud OAuth client (Workspace settings › OAuth clients): authorize
    /// `https://bitbucket.org/site/oauth2/authorize`, token `https://bitbucket.org/site/oauth2/access_token` with the
    /// secret as HTTP Basic client authentication, redirect `bitbucketRedirectURI`. No PKCE: Atlassian's Bitbucket Cloud
    /// REST docs describe the grant without it, and do not say whether the token endpoint accepts or ignores it.
    public static func bitbucketCloud(
        clientID: String, clientSecret: String, session: URLSession = HostingHTTP.session
    ) throws -> OAuthCodeFlow {
        try OAuthCodeFlow(
            authorizeEndpoint: URL(string: "https://bitbucket.org/site/oauth2/authorize")!,
            tokenEndpoint: URL(string: "https://bitbucket.org/site/oauth2/access_token")!,
            clientID: clientID, clientSecret: clientSecret, redirectURI: bitbucketRedirectURI, session: session)
    }

    /// Histq's Microsoft Entra app for Azure DevOps (a public client, any work or school tenant): authorize
    /// `https://login.microsoftonline.com/organizations/oauth2/v2.0/authorize`, token `…/oauth2/v2.0/token`, PKCE S256,
    /// no secret, `azureDevOpsScopes`, redirect `http://localhost:<port>` (Entra ignores the port of a registered
    /// `http://localhost`; the default picks one at random, so a sign-in never waits on a port the last one held). The
    /// tokens are opaque: never decoded.
    public static func azureDevOps(
        clientID: String, port: UInt16 = .random(in: 49152...65535), session: URLSession = HostingHTTP.session
    ) throws -> OAuthCodeFlow {
        try OAuthCodeFlow(
            authorizeEndpoint: URL(string: "https://login.microsoftonline.com/organizations/oauth2/v2.0/authorize")!,
            tokenEndpoint: URL(string: "https://login.microsoftonline.com/organizations/oauth2/v2.0/token")!,
            clientID: clientID, redirectURI: URL(string: "http://localhost:\(port)")!, scopes: azureDevOpsScopes,
            usesPKCE: true, session: session)
    }

    /// The path the loopback callback comes on: the redirect URI's, `/` for one without a path.
    public private(set) var callbackPath = ""

    public var description: String { "OAuthCodeFlow(\(tokenEndpoint.host() ?? ""))" }
    public var debugDescription: String { description }
    public var customMirror: Mirror { Mirror(self, children: ["tokenEndpoint": tokenEndpoint]) }

    /// A new sign-in: the authorize URL with `client_id`, `response_type=code`, `redirect_uri`, a fresh `state` (and
    /// `scope`, and the PKCE challenge, when set).
    public func start() -> Attempt {
        struct Request: Encodable {
            let client: Client
            let random: CoreRequest.Span
        }
        struct Reply: Decodable {
            let url: CoreRequest.Span
            let state: CoreRequest.Span
            let verifier: CoreRequest.Span?
        }
        var bytes = Data()
        let client = client(&bytes)
        // The system's cryptographically secure generator (`arc4random_buf` on Apple platforms).
        var generator = SystemRandomNumberGenerator()
        let random = [bytes.count, 64]
        for _ in 0..<8 { withUnsafeBytes(of: generator.next() as UInt64) { bytes.append(contentsOf: $0) } }
        // `init` has checked the client.
        return RustCore.must {
            try call("start", Request(client: client, random: random), bytes) { message in
                let reply = try message.decode(Reply.self)
                let text = { (span: CoreRequest.Span) in message.text(at: span[0], count: span[1]) }
                return Attempt(
                    url: URL(string: text(reply.url))!, state: text(reply.state), codeVerifier: reply.verifier.map(text))
            }
        }
    }

    /// The code of the callback `target` (the request target of the loopback request, `/callback?code=…&state=…`).
    /// Throws `CodeFlowError.invalidCallback` for another path, a missing or wrong `state`, a repeated `state`,
    /// `error` or `code`, or no usable code; `.accessDenied` or `.failed` for an OAuth error that carries the right
    /// `state`.
    public func code(fromCallback target: String, for attempt: Attempt) throws -> String {
        struct Request: Encodable {
            let client: Client
            let target: CoreRequest.Span
            let state: CoreRequest.Span
        }
        struct Reply: Decodable { let code: CoreRequest.Span }
        var bytes = Data()
        let request = Request(client: client(&bytes), target: bytes.add(target), state: bytes.add(attempt.state))
        return try call("code", request, bytes) { message in
            let code = try message.decode(Reply.self).code
            return message.text(at: code[0], count: code[1])
        }
    }

    /// Trades the callback's `code` for tokens (`grant_type=authorization_code`, the same `redirect_uri`, the PKCE
    /// verifier and `scope` when set). Throws `CodeFlowError.failed` for an OAuth error, else a `HostingError`.
    public func exchange(_ code: String, for attempt: Attempt) async throws -> DeviceFlow.Token {
        struct Request: Encodable {
            let client: Client
            let code: CoreRequest.Span
            let verifier: GitInvocation.OrNull<CoreRequest.Span>
        }
        var bytes = Data()
        let request = Request(
            client: client(&bytes), code: bytes.add(code),
            verifier: .init(value: attempt.codeVerifier.map { bytes.add($0) }))
        return try await token(CoreMessage("hosting.oauth.exchange", request, bytes: bytes))
    }

    /// New tokens for `refreshToken` (`grant_type=refresh_token`, and `scope` when set). A rejected grant throws as `OAuthRefresher.Refresh`
    /// says: `HostingError.unauthorized` for a 401, `HostingError.http(status: 400, _)` for a 400 or an OAuth error in
    /// a 200 answer; any other failure is another `HostingError`.
    public func refresh(_ refreshToken: String) async throws -> DeviceFlow.Token {
        struct Request: Encodable {
            let client: Client
            let refresh_token: CoreRequest.Span
        }
        var bytes = Data()
        let request = Request(client: client(&bytes), refresh_token: bytes.add(refreshToken))
        return try await token(CoreMessage("hosting.oauth.refresh", request, bytes: bytes))
    }

    /// The `OAUTH` of histq_core.h.
    private struct Client: Encodable {
        let authorize_url: String
        let token_url: String
        let id: String
        let secret: GitInvocation.OrNull<CoreRequest.Span>
        let redirect_uri: String
        let scope: String
        let pkce: Bool
    }

    /// Adds the secret to `bytes`.
    private func client(_ bytes: inout Data) -> Client {
        Client(
            authorize_url: authorizeEndpoint.absoluteString, token_url: tokenEndpoint.absoluteString, id: clientID,
            secret: .init(value: clientSecret.map { bytes.add($0) }), redirect_uri: redirectURI.absoluteString,
            scope: scopes.joined(separator: " "), pkce: usesPKCE)
    }

    private func call<R>(
        _ name: String, _ request: some Encodable, _ bytes: Data, _ read: (CoreView) throws -> R
    ) throws -> R {
        do {
            return try RustCore.call(CoreMessage("hosting.oauth.\(name)", request, bytes: bytes), read)
        } catch let failure as CoreFailure {
            throw Self.error(failure) ?? hosting.error(of: failure)
        }
    }

    /// The tokens that `request` brings. As a write: the code works once, and the host has replaced the refresh token
    /// once it answers, so a cancel that comes then must not lose them.
    private func token(_ request: CoreMessage) async throws -> DeviceFlow.Token {
        try await DeviceFlow.Token(hosting.write(request, ownError: Self.error))
    }

    private static func error(_ failure: CoreFailure) -> CodeFlowError? {
        struct Fields: Decodable {
            let reason: String
            let code: String?
            let description: String?
        }
        guard failure.kind == "code_flow_failed", let fields = failure.fields(Fields.self) else { return nil }
        switch fields.reason {
        case "missing_client": return .missingClient
        case "invalid_callback": return .invalidCallback
        case "access_denied": return .accessDenied
        default: return .failed(code: fields.code ?? "", description: fields.description)
        }
    }
}
