// The Rust core as Swift sees it: one op as an async call, an op with items as an `AsyncThrowingStream`, short calls,
// handles, and the host's answers to what the core asks. Written as the real bridge of phase 4 would be.
import Foundation
import HistqCoreFFI
import Synchronization

// MARK: - Messages

/// A message of the core. Valid only inside the closure that gets it: copy what must stay.
struct CoreView {
    let json: UnsafeRawBufferPointer
    let bytes: UnsafeRawBufferPointer

    init(_ message: hc_message) {
        json = UnsafeRawBufferPointer(start: message.json, count: message.json_len)
        bytes = UnsafeRawBufferPointer(start: message.bytes, count: message.bytes_len)
    }

    func decode<T: Decodable>(_ type: T.Type = T.self) throws -> T {
        try JSONDecoder().decode(type, from: Data(json))
    }
}

/// A copy of a message.
struct CoreMessage: Sendable {
    var json: Data
    var bytes = Data()

    init(json: Data, bytes: Data = Data()) {
        self.json = json
        self.bytes = bytes
    }

    init(_ view: CoreView) {
        self.init(json: Data(view.json), bytes: Data(view.bytes))
    }

    /// The request `{"<name>": <value>}`.
    init(_ name: String, _ value: some Encodable, bytes: Data = Data()) throws {
        self.init(json: try JSONEncoder().encode([name: value]), bytes: bytes)
    }

    func decode<T: Decodable>(_ type: T.Type = T.self) throws -> T {
        try JSONDecoder().decode(type, from: json)
    }

    func withMessage<R>(_ body: (UnsafePointer<hc_message>) throws -> R) rethrows -> R {
        try json.withUnsafeBytes { json in
            try bytes.withUnsafeBytes { bytes in try CoreSpike.withMessage(json, bytes, body) }
        }
    }
}

private func withMessage<R>(
    _ json: UnsafeRawBufferPointer, _ bytes: UnsafeRawBufferPointer, _ body: (UnsafePointer<hc_message>) throws -> R
) rethrows -> R {
    var message = hc_message(
        json: json.baseAddress?.assumingMemoryBound(to: UInt8.self), json_len: json.count,
        bytes: bytes.baseAddress?.assumingMemoryBound(to: UInt8.self), bytes_len: bytes.count)
    return try withUnsafePointer(to: &message, body)
}

/// An error of the core that has no Swift counterpart here.
struct CoreFailure: Error, CustomStringConvertible {
    let kind: String
    /// `{"kind":...,"fields":...}` as it came.
    var json = ""

    var description: String { json.isEmpty ? kind : json }

    /// A cancel is Swift's own error.
    static func error(_ json: UnsafeRawBufferPointer) -> any Error {
        struct Kind: Decodable { let kind: String }
        let kind = (try? JSONDecoder().decode(Kind.self, from: Data(json)))?.kind ?? "unreadable"
        if kind == "cancelled" { return CancellationError() }
        return CoreFailure(kind: kind, json: String(decoding: json, as: UTF8.self))
    }
}

// MARK: - Calls and handles

enum Core {
    /// Runs a short request on this thread. `read` gets the reply, which is freed afterwards.
    static func call<R>(
        json: UnsafeRawBufferPointer, bytes: UnsafeRawBufferPointer = .init(start: nil, count: 0),
        _ read: (CoreView) throws -> R
    ) throws -> R {
        var reply = hc_message()
        let status = withMessage(json, bytes) { spike_call($0, &reply) }
        defer { hc_free(&reply) }
        guard status == HC_OK else { throw CoreFailure.error(CoreView(reply).json) }
        return try read(CoreView(reply))
    }

    static func call<R>(_ request: CoreMessage, _ read: (CoreView) throws -> R) throws -> R {
        try request.json.withUnsafeBytes { json in
            try request.bytes.withUnsafeBytes { bytes in try call(json: json, bytes: bytes, read) }
        }
    }

    /// Ask before any other call.
    static var isABIKnown: Bool { hc_abi_version() == UInt32(HC_ABI_VERSION) }

    /// The `hash` of `hc_build_info()`.
    static func buildHash() throws -> String {
        struct Info: Decodable { let hash: String }
        return try JSONDecoder().decode(Info.self, from: Data(String(cString: hc_build_info()).utf8)).hash
    }
}

/// Owns a handle: the last reference gives it back.
final class CoreHandle: Sendable {
    let raw: UInt64

    init(_ raw: UInt64) {
        self.raw = raw
        Ledger.handles.add(1, ordering: .relaxed)
    }

    deinit {
        hc_release(raw)
        Ledger.handles.subtract(1, ordering: .relaxed)
    }
}

/// What the host holds for the core, to find leaks.
enum Ledger {
    /// `CoreOp`s: what `context` points to.
    static let contexts = Atomic(0)
    /// Requests of the core neither answered nor dropped.
    static let asks = Atomic(0)
    /// Response bodies whose URLSession task still runs.
    static let bodies = Atomic(0)
    static let handles = Atomic(0)
    /// Ops that ended with "cancelled". Not a leak.
    static let cancelledOps = Atomic(0)

    static var alive: Int {
        contexts.load(ordering: .relaxed) + asks.load(ordering: .relaxed) + bodies.load(ordering: .relaxed)
            + handles.load(ordering: .relaxed)
    }
}

// MARK: - Ops

extension Core {
    /// Runs one op to its final event, which comes once git and the like are gone; `onItem` gets its items, one at a
    /// time, on a thread of the core. Cancelling the task cancels the op, and then this throws `CancellationError`.
    static func run(
        _ request: CoreMessage, host: CoreHost? = nil, onItem: @escaping @Sendable (CoreView) throws -> Void = { _ in }
    ) async throws -> CoreMessage {
        try Task.checkCancellation()
        let op = CoreOp(host: host, onItem: onItem)
        let message = try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { continuation in
                op.start(request) { continuation.resume(with: $0) }
            }
        } onCancel: {
            op.cancel()
        }
        // The op may have finished just before the cancel; the caller asked for the cancel all the same.
        try Task.checkCancellation()
        return message
    }

    /// The items of an op as a stream. `onItem` makes any number of elements of an item, `onDone` of the final message.
    /// A consumer that stops early cancels the op. As with every `AsyncThrowingStream`, the loop of a cancelled task
    /// ends without an error: call `try Task.checkCancellation()` behind it.
    static func stream<Element: Sendable>(
        _ request: CoreMessage, host: CoreHost? = nil, of: Element.Type = Element.self,
        onItem: @escaping @Sendable (CoreView, AsyncThrowingStream<Element, any Error>.Continuation) throws -> Void,
        onDone: @escaping @Sendable (CoreMessage, AsyncThrowingStream<Element, any Error>.Continuation) throws -> Void
            = { _, _ in }
    ) -> AsyncThrowingStream<Element, any Error> {
        let (stream, continuation) = AsyncThrowingStream.makeStream(of: Element.self)
        let op = CoreOp(host: host) { try onItem($0, continuation) }
        // Not inline: the stream may call this while it holds a lock of its own.
        continuation.onTermination = { reason in
            if case .cancelled = reason { DispatchQueue.global().async { op.cancel() } }
        }
        op.start(request) { result in
            do {
                try onDone(result.get(), continuation)
                continuation.finish()
            } catch {
                continuation.finish(throwing: error)
            }
        }
        return stream
    }
}

/// One running op: what the callbacks find through `context`. No lock is held while anything outside runs: not the
/// core, not a continuation, not a closure.
final class CoreOp: Sendable {
    typealias End = @Sendable (Result<CoreMessage, any Error>) -> Void

    private struct State {
        /// 0 until `spike_start` returned; events can come before that.
        var id: UInt64 = 0
        var isCancelled = false
        /// An item the host could not read. It becomes the result.
        var failure: (any Error)?
        var onEnd: End?
        /// What the host does for the op: requests not answered yet, the tasks that work on them, and open bodies by
        /// their number.
        var asks: Set<UInt64> = []
        var tasks: [UInt64: Task<Void, Never>] = [:]
        var bodies: [UInt64: HTTPBody] = [:]
    }

    private let state = Mutex(State())
    private let host: CoreHost?
    private let onItem: @Sendable (CoreView) throws -> Void

    init(host: CoreHost?, onItem: @escaping @Sendable (CoreView) throws -> Void) {
        self.host = host
        self.onItem = onItem
        Ledger.contexts.add(1, ordering: .relaxed)
    }

    deinit { Ledger.contexts.subtract(1, ordering: .relaxed) }

    /// Call it once. `onEnd` runs exactly once, maybe before this returns.
    func start(_ request: CoreMessage, onEnd: @escaping End) {
        if host != nil { Self.installHost }
        state.withLock { $0.onEnd = onEnd }
        // The final event releases it.
        let context = Unmanaged.passRetained(self)
        let id = request.withMessage { spike_start($0, onCoreEvent, context.toOpaque()) }
        guard id != 0 else {
            context.release()
            return end(.failure(CoreFailure(kind: "not_started")))
        }
        // A cancel that came earlier had no id yet.
        let isCancelled = state.withLock {
            $0.id = id
            return $0.isCancelled
        }
        if isCancelled { hc_cancel(id) }
    }

    /// Any number of times, from any thread, also before `start`. The final event still comes.
    func cancel() {
        let id = state.withLock {
            $0.isCancelled = true
            return $0.id
        }
        if id != 0 { hc_cancel(id) }
    }

    fileprivate func item(_ view: CoreView) {
        do {
            try onItem(view)
        } catch {
            state.withLock { $0.failure = $0.failure ?? error }
            cancel()
        }
    }

    fileprivate func end(_ result: Result<CoreMessage, any Error>) {
        let last = state.withLock { state in
            defer { state = State(id: state.id, isCancelled: state.isCancelled) }
            return state
        }
        // The core asks for nothing more, and after a cancel it had no way to say so.
        for task in last.tasks.values { task.cancel() }
        for body in last.bodies.values { body.stop() }
        Ledger.asks.subtract(last.asks.count, ordering: .relaxed)
        if case .failure(is CancellationError) = result { Ledger.cancelledOps.add(1, ordering: .relaxed) }
        last.onEnd?(last.failure.map { .failure($0) } ?? result)
    }
}

/// A plain function: a closure written in main-actor code would trap on the core's threads.
private func onCoreEvent(
    context: UnsafeMutableRawPointer?, op: UInt64, kind: Int32, message: UnsafePointer<hc_message>
) {
    let reference = Unmanaged<CoreOp>.fromOpaque(context!)
    let view = CoreView(message.pointee)
    switch kind {
    case HC_EVENT_ITEM: reference.takeUnretainedValue().item(view)
    case HC_EVENT_DONE: reference.takeRetainedValue().end(.success(CoreMessage(view)))
    default: reference.takeRetainedValue().end(.failure(CoreFailure.error(view.json)))
    }
}

// MARK: - The host

/// What the app gives the core: its HTTP client and its tokens.
struct CoreHost: Sendable {
    var session: URLSession
    /// The token of a service ("github"), nil when there is none.
    var token: @Sendable (_ service: String) async throws -> String?
}

private struct Ask: Decodable {
    struct Token: Decodable { let service: String }
    struct Hop: Decodable {
        let method: String
        let url: String
        let headers: [[String]]
    }
    struct Stream: Decodable { let stream: UInt64 }

    var token: Token?
    var http: Hop?
    var httpOpen: Hop?
    var httpNext: Stream?
    var httpClose: Stream?

    enum CodingKeys: String, CodingKey {
        case token, http
        case httpOpen = "http_open", httpNext = "http_next", httpClose = "http_close"
    }
}

private struct TokenReply: Encodable {
    let token: String?
}

private struct HTTPReply: Encodable {
    let status: Int
    let headers: [[String]]
}

private struct OpenReply: Encodable {
    let stream: UInt64
    let status: Int
}

private func onCoreAsk(
    context: UnsafeMutableRawPointer?, request: UInt64, op: UInt64, opContext: UnsafeMutableRawPointer?,
    message: UnsafePointer<hc_message>
) {
    Unmanaged<CoreOp>.fromOpaque(opContext!).takeUnretainedValue().asked(request, CoreView(message.pointee))
}

/// An answer to a request the core no longer waits for does nothing, so it may come at any time.
private func reply(_ request: UInt64, _ result: Result<CoreMessage, any Error>) {
    struct Failure: Encodable {
        let kind: String
        let fields: [String: String]
    }
    switch result {
    case .success(let message):
        message.withMessage { hc_host_reply(request, HC_OK, $0) }
    case .failure(let error):
        // The code only: the text can hold the URL.
        let text = (error as? URLError).map { "URL error \($0.code.rawValue)" } ?? "\(type(of: error))"
        let json = (try? JSONEncoder().encode(Failure(kind: "transport", fields: ["message": text]))) ?? Data()
        CoreMessage(json: json).withMessage { hc_host_reply(request, HC_FAILED, $0) }
    }
}

extension CoreOp {
    private static let installHost: Void = {
        let status = hc_set_host(onCoreAsk, nil)
        precondition(status == HC_OK, "the host is set only here")
    }()

    fileprivate func asked(_ request: UInt64, _ view: CoreView) {
        Ledger.asks.add(1, ordering: .relaxed)
        state.withLock { _ = $0.asks.insert(request) }
        do {
            guard let host else { throw CoreFailure(kind: "no_host") }
            let ask = try view.decode(Ask.self)
            if let token = ask.token {
                answer(request) {
                    try CoreMessage(json: JSONEncoder().encode(TokenReply(token: await host.token(token.service))))
                }
            } else if let hop = ask.http {
                let urlRequest = try Self.urlRequest(hop, body: view.bytes)
                answer(request) {
                    let (data, response) = try await host.session.data(for: urlRequest, delegate: NoRedirects())
                    guard let http = response as? HTTPURLResponse else { throw URLError(.badServerResponse) }
                    let headers = http.allHeaderFields.map { ["\($0.key)", "\($0.value)"] }
                    let head = HTTPReply(status: http.statusCode, headers: headers)
                    return CoreMessage(json: try JSONEncoder().encode(head), bytes: data)
                }
            } else if let hop = ask.httpOpen {
                try open(request, Self.urlRequest(hop, body: view.bytes), session: host.session)
            } else if let stream = ask.httpNext?.stream {
                guard let body = state.withLock({ $0.bodies[stream] }) else { throw CoreFailure(kind: "no_stream") }
                body.next { self.finish(request, $0.map { CoreMessage(json: Data("{}".utf8), bytes: $0) }) }
            } else if let stream = ask.httpClose?.stream {
                state.withLock { $0.bodies.removeValue(forKey: stream) }?.stop()
                finish(request, .success(CoreMessage(json: Data("{}".utf8))))
            } else {
                throw CoreFailure(kind: "unknown_request")
            }
        } catch {
            finish(request, .failure(error))
        }
    }

    /// Answers with what `work` gives. The final event of the op cancels it.
    private func answer(_ request: UInt64, with work: @escaping @Sendable () async throws -> CoreMessage) {
        // Under the lock, so that the task cannot finish before it is known.
        state.withLock {
            $0.tasks[request] = Task {
                do {
                    self.finish(request, .success(try await work()))
                } catch {
                    self.finish(request, .failure(error))
                }
            }
        }
    }

    private func finish(_ request: UInt64, _ result: Result<CoreMessage, any Error>) {
        let isWaiting = state.withLock {
            $0.tasks[request] = nil
            return $0.asks.remove(request) != nil
        }
        // The op may have ended first.
        guard isWaiting else { return }
        Ledger.asks.subtract(1, ordering: .relaxed)
        reply(request, result)
    }

    /// The request's number becomes the body's.
    private func open(_ request: UInt64, _ urlRequest: URLRequest, session: URLSession) {
        let body = HTTPBody(session.dataTask(with: urlRequest)) { status in
            self.finish(request, status.flatMap { status in
                Result { CoreMessage(json: try JSONEncoder().encode(OpenReply(stream: request, status: status))) }
            })
        }
        // Known before it starts, so the final event stops it also when the answer has not come yet.
        state.withLock { $0.bodies[request] = body }
        body.start()
    }

    private static func urlRequest(_ hop: Ask.Hop, body: UnsafeRawBufferPointer) throws -> URLRequest {
        guard let url = URL(string: hop.url) else { throw URLError(.badURL) }
        var request = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalCacheData)
        request.httpMethod = hop.method
        for header in hop.headers where header.count == 2 { request.setValue(header[1], forHTTPHeaderField: header[0]) }
        if !body.isEmpty { request.httpBody = Data(body) }
        return request
    }
}

/// The core follows redirects itself.
private final class NoRedirects: NSObject, URLSessionTaskDelegate, Sendable {
    func urlSession(
        _ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
        newRequest request: URLRequest
    ) async -> URLRequest? { nil }
}

/// A response whose body the core reads piece by piece. The delegate of its own task.
private final class HTTPBody: NSObject, URLSessionDataDelegate, Sendable {
    typealias Open = @Sendable (Result<Int, any Error>) -> Void
    typealias Next = @Sendable (Result<Data, any Error>) -> Void

    private struct State {
        /// Nil once the status is there or the request failed.
        var onOpen: Open?
        /// The core waits for bytes; then `received` is empty.
        var onNext: Next?
        var received = Data()
        /// Set at the end of the body.
        var end: Result<Data, any Error>?
    }

    private let task: URLSessionDataTask
    private let state: Mutex<State>

    init(_ task: URLSessionDataTask, onOpen: @escaping Open) {
        self.task = task
        state = Mutex(State(onOpen: onOpen))
    }

    func start() {
        Ledger.bodies.add(1, ordering: .relaxed)
        // The task keeps its delegate until it completes.
        task.delegate = self
        task.resume()
    }

    /// The final `didCompleteWithError` still comes.
    func stop() { task.cancel() }

    /// One at a time. Empty data at the end of the body.
    func next(_ onNext: @escaping Next) {
        let ready: Result<Data, any Error>? = state.withLock { state in
            if !state.received.isEmpty {
                defer { state.received = Data() }
                return .success(state.received)
            }
            if state.end == nil { state.onNext = onNext }
            return state.end
        }
        if let ready { onNext(ready) }
    }

    func urlSession(
        _ session: URLSession, dataTask: URLSessionDataTask, didReceive response: URLResponse,
        completionHandler: @escaping (URLSession.ResponseDisposition) -> Void
    ) {
        completionHandler(.allow)
        let onOpen = state.withLock { $0.onOpen.take() }
        let status = (response as? HTTPURLResponse)?.statusCode
        onOpen?(status.map { .success($0) } ?? .failure(URLError(.badServerResponse)))
    }

    func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive data: Data) {
        let onNext = state.withLock { state in
            guard let onNext = state.onNext.take() else {
                state.received.append(data)
                return nil as Next?
            }
            return onNext
        }
        onNext?(.success(data))
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, didCompleteWithError error: (any Error)?) {
        let end: Result<Data, any Error> = error.map { .failure($0) } ?? .success(Data())
        let (onOpen, onNext) = state.withLock { state in
            state.end = end
            return (state.onOpen.take(), state.onNext.take())
        }
        Ledger.bodies.subtract(1, ordering: .relaxed)
        onOpen?(.failure(error ?? URLError(.badServerResponse)))
        onNext?(end)
    }

    func urlSession(
        _ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
        newRequest request: URLRequest, completionHandler: @escaping (URLRequest?) -> Void
    ) {
        completionHandler(nil)
    }
}
