// The app as the host of the ops on code hosts (HOSTING in core/histq-ffi/include/histq_core.h): it sends one request at a
// time, gives a token, waits, reads and saves the tokens of a sign-in, and starts a load that several callers share. Which
// URL may get a token, redirects, pages and the texts of errors are the core's.
import Foundation
import Synchronization

/// What the core asks for, by its only key.
struct CoreRequest: Decodable {
    /// A byte field: offset and length.
    typealias Span = [Int]

    struct HTTP: Decodable {
        let load: UInt64
        let method: String
        let url: String
        let origin: String
        /// Name and value of each.
        let headers: [[String]]
        let authorization: Span?
        let body: Span?
    }

    struct Token: Decodable {
        let rejected: Span?
    }

    struct Wait: Decodable {
        let milliseconds: Int64
    }

    struct Load: Decodable {
        let load: UInt64
    }

    struct StoreWrite: Decodable {
        let key: String
        let pair: Pair
    }

    /// The `PAIR` of histq_core.h.
    struct Pair: Decodable {
        let access_token: Span
        let refresh_token: Span?
        /// In milliseconds since 1970.
        let expires_at: Int64?
    }

    struct Renew: Decodable {
        let key: String
        let refresh_token: Span
    }

    let log_layout: [String: String]?
    let http: HTTP?
    let token: Token?
    let wait: Wait?
    let start_load: Load?
    let now: [String: String]?
    /// Its only field is "key".
    let store_read: [String: String]?
    let store_write: StoreWrite?
    let renew: Renew?
}

/// What a client or a sign-in gives its ops. Copies of it share one, and each load they share keeps it alive.
final class CoreHosting: Sendable {
    /// The account's token, nil for none. `rejected` is the one that the code host has just refused.
    typealias Token = @Sendable (_ rejected: String?) async throws -> String?
    /// As `HostingHTTP.requestObserver`.
    typealias Observer = @Sendable (
        _ method: String, _ url: URL, _ start: UInt64, _ end: UInt64, _ status: Int) -> Void

    /// What an `OAuthRefresher` was made with.
    struct Accounts: Sendable {
        let store: any OAuthRefresher.Store
        let refresh: OAuthRefresher.Refresh
        let now: @Sendable () -> Date
    }

    private struct State {
        var lastError: UInt64 = 0
        /// What was thrown here, oldest first: the core knows each by its number.
        var errors: [(id: UInt64, error: any Error)] = []
        /// Start and last answer of each request with its redirects, for `observer`.
        var times: [UInt64: (start: UInt64, end: UInt64?)] = [:]
    }

    /// A caller that waits for a shared load gets its error from another op, maybe much later.
    private static let keptErrors = 64

    private let state = Mutex(State())
    private let session: URLSession
    private let sleep: @Sendable (Duration) async throws -> Void
    private let token: Token?
    private let accounts: Accounts?
    private let ownObserver: Observer?
    /// What the shared loads belong to.
    private let handle: CoreHandle?

    init(
        session: URLSession, sleep: @escaping @Sendable (Duration) async throws -> Void = { try await Task.sleep(for: $0) },
        token: Token? = nil, accounts: Accounts? = nil, observer: Observer? = nil, handle: CoreHandle? = nil
    ) {
        self.session = session
        self.sleep = sleep
        self.token = token
        self.accounts = accounts
        ownObserver = observer
        self.handle = handle
    }

    /// The one for all, unless a test gave its own: others run beside it.
    private var observer: Observer? { ownObserver ?? HostingHTTP.requestObserver }

    // MARK: - Ops

    /// `RustCore.run` with this host. `ownError` makes an error of the op's own kinds; the others are the same for all.
    func run(
        _ request: CoreMessage, ownError: (CoreFailure) -> (any Error)? = { _ in nil }
    ) async throws -> CoreMessage {
        do {
            return try await RustCore.run(request, onItem: observe, hosting: self)
        } catch let failure as CoreFailure {
            throw ownError(failure) ?? error(of: failure)
        }
    }

    /// `RustCore.write` with this host, as `run`.
    func write(
        _ request: CoreMessage, ownError: (CoreFailure) -> (any Error)? = { _ in nil }
    ) async throws -> CoreMessage {
        do {
            return try await RustCore.write(request, onItem: observe, hosting: self)
        } catch let failure as CoreFailure {
            throw ownError(failure) ?? error(of: failure)
        }
    }

    /// The error of an op that is none of its own kinds.
    func error(of failure: CoreFailure) -> any Error {
        struct Native: Decodable {
            let id: UInt64
            let text: String
        }
        switch failure.kind {
        case "host_error":
            guard let native = failure.fields(Native.self) else { break }
            let kept = state.withLock { $0.errors.first { $0.id == native.id }?.error }
            return kept ?? HostingError.transport(native.text)
        case "hosting_failed":
            guard let error = failure.fields(HostingFields.self)?.error else { break }
            return error
        default:
            break
        }
        // A panic, or no thread left.
        return HostingError.transport(failure.kind)
    }

    /// Reports a request that ended, before the op does.
    private func observe(_ item: CoreView) throws {
        struct Item: Decodable {
            struct Loaded: Decodable {
                let load: UInt64
                let method: String
                let url: String
                let status: Int
            }
            let loaded: Loaded
        }
        guard let observer else { return }
        let loaded = try item.decode(Item.self).loaded
        // None for one that the core did not send.
        guard let times = state.withLock({ $0.times.removeValue(forKey: loaded.load) }),
              let url = URL(string: loaded.url)
        else { return }
        observer(loaded.method, url, times.start, times.end ?? DispatchTime.now().uptimeNanoseconds, loaded.status)
    }

    // MARK: - Answers

    /// The answer to `request`, whose byte section is `bytes`.
    func answer(_ request: CoreRequest, _ bytes: Data) async throws(CoreFailure) -> CoreMessage {
        do {
            if let http = request.http { return try await send(http, bytes) }
            if let wait = request.wait {
                try await sleep(.milliseconds(wait.milliseconds))
                return try CoreMessage(answer: [String: String]())
            }
            if let asked = request.token, let token {
                let value = try await token(asked.rejected.map { bytes.text($0) })
                let data = value.map { Data($0.utf8) }
                // A dictionary writes its nil, which says that the account has no token.
                return try CoreMessage(answer: ["token": data.map { [0, $0.count] }], bytes: data ?? Data())
            }
            if let accounts, let answer = try await answer(request, bytes, accounts) { return answer }
        } catch {
            throw keep(error)
        }
        throw CoreFailure(answer: "no_host")
    }

    /// What only a refresher asks; nil for anything else.
    private func answer(_ request: CoreRequest, _ bytes: Data, _ accounts: Accounts) async throws -> CoreMessage? {
        if request.now != nil { return try CoreMessage(answer: ["now": accounts.now().milliseconds]) }
        if let key = request.store_read?["key"] {
            struct Pair: Encodable {
                let access_token: CoreRequest.Span
                let refresh_token: GitInvocation.OrNull<CoreRequest.Span>
                let expires_at: GitInvocation.OrNull<Int64>
            }
            var bytes = Data()
            let pair = try await accounts.store.read(key).map { pair in
                Pair(
                    access_token: bytes.add(pair.accessToken),
                    refresh_token: .init(value: pair.refreshToken.map { bytes.add($0) }),
                    expires_at: .init(value: pair.expiresAt?.milliseconds))
            }
            // As above: the nil of an account without tokens is written.
            return try CoreMessage(answer: ["pair": pair], bytes: bytes)
        }
        if let asked = request.store_write {
            try await accounts.store.write(OAuthRefresher.TokenPair(
                accessToken: bytes.text(asked.pair.access_token),
                refreshToken: asked.pair.refresh_token.map { bytes.text($0) },
                expiresAt: asked.pair.expires_at.map { Date(timeIntervalSince1970: Double($0) / 1000) }),
                for: asked.key)
            return try CoreMessage(answer: [String: String]())
        }
        if let asked = request.renew {
            return try await accounts.refresh(asked.key, bytes.text(asked.refresh_token)).message
        }
        return nil
    }

    /// Starts the shared load as an op of its own, which nobody cancels and which keeps this object until it has ended.
    /// Gives the reason when it could not.
    func start(_ load: CoreRequest.Load) -> CoreFailure? {
        struct Request: Encodable {
            let handle: UInt64
            let load: UInt64
        }
        guard let handle else { return CoreFailure(answer: "no_host") }
        let request = RustCore.must { try CoreMessage("hosting.load", Request(handle: handle.id, load: load.load)) }
        return RustCore.startAlone(request, onItem: observe, hosting: self)
    }

    /// The answer that stands for `error`, which `error(of:)` finds again.
    private func keep(_ error: any Error) -> CoreFailure {
        struct Fields: Encodable {
            let id: UInt64
            let `class`: String
            var kind: String?
            var status: Int?
            let text: String
        }
        let id = state.withLock { state in
            state.lastError += 1
            state.errors.append((state.lastError, error))
            if state.errors.count > Self.keptErrors { state.errors.removeFirst() }
            return state.lastError
        }
        guard let hosting = error as? HostingError else {
            // Not its text, which could quote anything.
            let name = error is CancellationError ? "cancelled" : "other"
            return CoreFailure(answer: "host_error", fields: Fields(id: id, class: name, text: "\(type(of: error))"))
        }
        let fields = HostingFields(hosting)
        return CoreFailure(answer: "host_error", fields: Fields(
            id: id, class: "hosting", kind: fields.kind, status: fields.status, text: fields.text ?? ""))
    }

    /// One request, without its redirects.
    private func send(_ request: CoreRequest.HTTP, _ bytes: Data) async throws -> CoreMessage {
        struct Answer: Encodable {
            let status: Int
            let headers: [[String]]
            let redirect: String?
        }
        // The core has checked the URL. This is a second look, with the parser that decides where the request goes.
        guard let url = URL(string: request.url), let origin = URL(string: request.origin),
              url.scheme?.lowercased() == "https", HostingHTTP.isSameOrigin(url, origin)
        else { throw HostingError.invalidResponse("a URL on another host") }
        // Every read is fresh, also with an injected session.
        var hop = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalCacheData)
        hop.httpMethod = request.method
        for header in request.headers { hop.setValue(header[1], forHTTPHeaderField: header[0]) }
        if let authorization = request.authorization {
            hop.setValue(bytes.text(authorization), forHTTPHeaderField: "Authorization")
        }
        hop.httpBody = request.body.map { bytes.part($0) }

        if observer != nil {
            let start = DispatchTime.now().uptimeNanoseconds
            state.withLock { $0.times[request.load, default: (start, nil)].end = nil }
        }
        defer {
            // Not for one that `observe` has already reported, after a cancel.
            state.withLock { $0.times[request.load]?.end = DispatchTime.now().uptimeNanoseconds }
        }
        let redirects = RefusedRedirects()
        let data: Data
        let response: URLResponse
        do {
            (data, response) = try await session.data(for: hop, delegate: redirects)
        } catch let error as URLError {
            // The code only: the description can quote the URL.
            throw HostingError.transport("URL error \(error.code.rawValue)")
        }
        guard let http = response as? HTTPURLResponse else { throw HostingError.invalidResponse("not HTTP") }
        let answer = Answer(
            status: http.statusCode, headers: http.allHeaderFields.map { ["\($0.key)", "\($0.value)"] },
            redirect: redirects.target.withLock { $0?.absoluteString })
        return try CoreMessage(answer: answer, bytes: data)
    }
}

/// Follows no redirect and keeps where it leads: the core decides, and asks for that URL itself.
private final class RefusedRedirects: NSObject, URLSessionTaskDelegate, Sendable {
    let target = Mutex<URL?>(nil)

    func urlSession(
        _ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
        newRequest request: URLRequest
    ) async -> URLRequest? {
        target.withLock { $0 = request.url }
        return nil
    }
}

extension Data {
    /// The bytes of `span`.
    fileprivate func part(_ span: CoreRequest.Span) -> Data {
        Data(dropFirst(span[0]).prefix(span[1]))
    }

    /// The text of `span`.
    func text(_ span: CoreRequest.Span) -> String {
        String(decoding: part(span), as: UTF8.self)
    }

    /// Adds `text` and gives its span.
    mutating func add(_ text: String) -> CoreRequest.Span {
        let start = count
        append(contentsOf: text.utf8)
        return [start, count - start]
    }
}

extension Date {
    /// Since 1970; the nearest number when it has none.
    fileprivate var milliseconds: Int64 {
        let milliseconds = (timeIntervalSince1970 * 1000).rounded(.down)
        return Int64(exactly: milliseconds) ?? (milliseconds > 0 ? .max : .min)
    }
}

/// A `HostingError` as it crosses.
private struct HostingFields: Decodable {
    let kind: String
    var text: String?
    var status: Int?
    /// In milliseconds since 1970.
    var resets_at: Int64?
    var retry_after_seconds: Int?

    init(_ error: HostingError) {
        switch error {
        case .invalidHost(let name): (kind, text) = ("invalid_host", name)
        case .invalidToken: kind = "invalid_token"
        case .wrongHost(let other): (kind, text) = ("wrong_host", other)
        case .unauthorized: kind = "unauthorized"
        case .forbidden(let message): (kind, text) = ("forbidden", message)
        case .notFound: kind = "not_found"
        case .rateLimited: kind = "rate_limited"
        case .secondaryRateLimited: kind = "secondary_rate_limited"
        case .validationFailed(let message): (kind, text) = ("validation_failed", message)
        case .headChanged: kind = "head_changed"
        case .graphQL(let message): (kind, text) = ("graphql", message)
        case .http(let code, let message): (kind, text, status) = ("http", message, code)
        case .invalidResponse(let detail): (kind, text) = ("invalid_response", detail)
        case .transport(let detail): (kind, text) = ("transport", detail)
        }
    }

    /// nil for a kind that this app does not know.
    var error: HostingError? {
        let text = text ?? ""
        return switch kind {
        case "invalid_host": .invalidHost(text)
        case "invalid_token": .invalidToken
        case "wrong_host": .wrongHost(text)
        case "unauthorized": .unauthorized
        case "forbidden": .forbidden(message: text)
        case "not_found": .notFound
        case "rate_limited": .rateLimited(resetsAt: resets_at.map { Date(timeIntervalSince1970: Double($0) / 1000) })
        case "secondary_rate_limited": .secondaryRateLimited(retryAfterSeconds: retry_after_seconds)
        case "validation_failed": .validationFailed(message: text)
        case "head_changed": .headChanged
        case "graphql": .graphQL(message: text)
        case "http": .http(status: status ?? 0, message: text)
        case "invalid_response": .invalidResponse(text)
        case "transport": .transport(text)
        default: nil
        }
    }
}
