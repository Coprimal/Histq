// The Rust core (core/) as Swift sees it: a short call, an op as an async call, and an op with items as an
// `AsyncThrowingStream`. The contract is core/histq-ffi/include/histq_core.h.
import Foundation
internal import HistqCoreFFI
import Synchronization

/// The Rust core linked into the app.
public enum RustCore {
    /// What the core was built from, for the log: `{"hash":"...","clean":"...","rustc":"...","profile":"..."}`.
    public static var buildInfo: String { String(cString: hc_build_info()) }

    /// Header and library come as one folder, so only a broken build stops here.
    fileprivate static let checkABI: Void = precondition(
        hc_abi_version() == UInt32(HC_ABI_VERSION), "the Rust core has another ABI than its header")

    /// Runs a short request on this thread. `read` gets the reply, which is freed afterwards.
    static func call<R>(_ request: CoreMessage, _ read: (CoreView) throws -> R) throws -> R {
        try request.bytes.withUnsafeBytes { try call(request.json, $0, read) }
    }

    /// The same for a request whose JSON is ready and whose bytes lie in the caller's own buffer.
    static func call<R>(
        _ json: Data, _ bytes: UnsafeRawBufferPointer, _ read: (CoreView) throws -> R
    ) throws -> R {
        checkABI
        var reply = hc_message()
        let status = json.withUnsafeBytes { json in
            var request = hc_message(json, bytes)
            return hc_call(&request, &reply)
        }
        defer { hc_free(&reply) }
        guard status == HC_OK else { throw CoreFailure.error(CoreView(reply)) }
        return try read(CoreView(reply))
    }

    /// The result of `body`, whose calls no input can make fail (those on text): an error is a bug here or in the core,
    /// so the app stops at the line that sent the request.
    static func must<R>(file: StaticString = #fileID, line: UInt = #line, _ body: () throws -> R) -> R {
        do {
            return try body()
        } catch {
            // Those of a coder can hold what was coded, and this text goes into the crash report.
            let isCoding = error is EncodingError || error is DecodingError
            let text = isCoding ? "\(type(of: error))" : "\(error)"
            fatalError("the Rust core refused a request: \(text)", file: file, line: line)
        }
    }

    /// The `RULES` of the calls on text: compare text as `String` does.
    static let textRules = "canonical"

    /// Runs one op to its final event, which comes once git and the like are gone. Cancelling the task cancels the op,
    /// and then this throws `CancellationError`. `onItem` gets the items, all before this returns. `hosting` answers what
    /// a hosting op asks.
    static func run(
        _ request: CoreMessage, onItem: @escaping @Sendable (CoreView) throws -> Void = { _ in },
        hosting: CoreHosting? = nil
    ) async throws -> CoreMessage {
        try await value(of: request, onItem: onItem, hosting: hosting) { $0 }
    }

    /// `run` for an op that writes: what it did counts more than a cancel that comes meanwhile. So the caller gets the
    /// reply of an op that was done already, and the op's own error, such as where the user's changes are now. Only an
    /// op that the cancel stopped, or that never started, throws `CancellationError`.
    static func write(
        _ request: CoreMessage, onItem: @escaping @Sendable (CoreView) throws -> Void = { _ in },
        hosting: CoreHosting? = nil
    ) async throws -> CoreMessage {
        try Task.checkCancellation()
        let (result, failure) = await end(of: CoreOp(onItem: onItem, hosting: hosting), request)
        // An item that cannot be read cancels the op too.
        if let failure, case .failure(is CancellationError) = result { throw failure }
        return try result.get()
    }

    /// `run` for an op that brings a handle: `read` makes the value that owns it, also when the task was cancelled or an
    /// item failed meanwhile. That value then goes, and the handle with it. `logLayout` answers "log_layout".
    static func value<R>(
        of request: CoreMessage, onItem: @escaping @Sendable (CoreView) throws -> Void = { _ in },
        logLayout: CoreOp.LogLayout? = nil, hosting: CoreHosting? = nil, read: (CoreMessage) throws -> R
    ) async throws -> R {
        try Task.checkCancellation()
        let op = CoreOp(onItem: onItem, logLayout: logLayout, hosting: hosting)
        let (result, failure) = await end(of: op, request)
        let value = Result { try read(result.get()) }
        // The op may have finished or failed just before the cancel; the caller asked for the cancel all the same.
        try Task.checkCancellation()
        if let failure { throw failure }
        return try value.get()
    }

    /// Starts `op`, which a cancel of the task cancels, and waits for its final event.
    private static func end(
        of op: CoreOp, _ request: CoreMessage
    ) async -> (result: Result<CoreMessage, any Error>, failure: (any Error)?) {
        await withTaskCancellationHandler {
            await withCheckedContinuation { continuation in
                op.start(request) { continuation.resume(returning: ($0, $1)) }
            }
        } onCancel: {
            op.cancel()
        }
    }

    /// Starts an op that nobody waits for or cancels; `hosting` lives until it has ended. So what `onItem` throws is
    /// dropped: others wait for what the op brings. Gives the reason when it did not start.
    static func startAlone(
        _ request: CoreMessage, onItem: @escaping @Sendable (CoreView) throws -> Void, hosting: CoreHosting
    ) -> CoreFailure? {
        let isRefused = Mutex(false)
        // Else an error would cancel the op.
        CoreOp(onItem: { try? onItem($0) }, hosting: hosting).start(request) { result, _ in
            guard case .failure(let failure as CoreFailure) = result, failure.kind == CoreOp.notStarted else { return }
            // Comes before `start` returns.
            isRefused.withLock { $0 = true }
        }
        return isRefused.withLock { $0 } ? CoreFailure(answer: CoreOp.notStarted) : nil
    }

    /// Reads `count` graph rows of a log from `first` on. `read` gets the `hc_log_window`. It takes a second call when it
    /// has more than `size` bytes.
    static func logRows<R>(_ log: CoreHandle, first: Int, count: Int, size: Int, _ read: (CoreView) -> R) -> R {
        checkABI
        var size = size
        while true {
            let buffer = UnsafeMutableRawBufferPointer.allocate(byteCount: size, alignment: 8)
            defer { buffer.deallocate() }
            let status = withExtendedLifetime(log) {
                hc_log_rows(log.id, UInt64(first), UInt32(count), buffer.baseAddress, buffer.count, &size)
            }
            if status == HC_BUFFER_TOO_SMALL { continue }
            precondition(status == HC_OK, "the Rust core gave no graph rows: \(status)")
            return read(CoreView(bytes: UnsafeRawBufferPointer(rebasing: buffer[..<size])))
        }
    }

    /// The items of an op as a stream; `onItem` makes any number of elements of one. A consumer that stops early cancels
    /// the op. As with every `AsyncThrowingStream`, the loop of a cancelled task ends without an error: call
    /// `try Task.checkCancellation()` behind it. `mapError` makes the caller's error of the op's. `logLayout` answers
    /// "log_layout".
    static func stream<Element: Sendable>(
        _ request: CoreMessage, of: Element.Type = Element.self,
        mapError: @escaping @Sendable (any Error) -> any Error = { $0 }, logLayout: CoreOp.LogLayout? = nil,
        onItem: @escaping @Sendable (CoreView, AsyncThrowingStream<Element, any Error>.Continuation) throws -> Void
    ) -> AsyncThrowingStream<Element, any Error> {
        let (stream, continuation) = AsyncThrowingStream.makeStream(of: Element.self)
        let op = CoreOp(onItem: { item in
            do {
                try onItem(item, continuation)
            } catch {
                // Items can still come until the op has ended: without this the consumer would miss one in between.
                continuation.finish(throwing: mapError(error))
                throw error
            }
        }, logLayout: logLayout)
        // Not inline: the stream may call this while it holds a lock of its own.
        continuation.onTermination = { reason in
            if case .cancelled = reason { DispatchQueue.global().async { op.cancel() } }
        }
        op.start(request) { result, _ in
            switch result {
            case .success: continuation.finish()
            case .failure(let error): continuation.finish(throwing: mapError(error))
            }
        }
        return stream
    }
}

// MARK: - Messages

/// A message of the core. Valid only inside the closure that gets it: copy what must stay.
struct CoreView {
    let json: UnsafeRawBufferPointer
    let bytes: UnsafeRawBufferPointer

    fileprivate init(bytes: UnsafeRawBufferPointer) {
        json = UnsafeRawBufferPointer(start: nil, count: 0)
        self.bytes = bytes
    }

    fileprivate init(_ message: hc_message) {
        json = UnsafeRawBufferPointer(start: message.json, count: message.json_len)
        bytes = UnsafeRawBufferPointer(start: message.bytes, count: message.bytes_len)
    }

    func decode<T: Decodable>(_ type: T.Type = T.self) throws -> T {
        try JSONDecoder().decode(type, from: Data(json))
    }

    /// The number at `offset` of the byte section, where numbers are not aligned.
    func u32(at offset: Int) -> Int { Int(load(at: offset, as: UInt32.self)) }
    func u64(at offset: Int) -> UInt64 { load(at: offset, as: UInt64.self) }

    /// Release builds do not check `loadUnaligned`.
    func load<T: BitwiseCopyable>(at offset: Int, as type: T.Type) -> T {
        precondition(offset >= 0 && offset <= bytes.count - MemoryLayout<T>.size, "a number outside the core's reply")
        return bytes.loadUnaligned(fromByteOffset: offset, as: type)
    }

    /// The whole byte section, for a reply that is nothing but numbers.
    func numbers<T: FixedWidthInteger & BitwiseCopyable>(of type: T.Type = T.self) -> [T] {
        [T](unsafeUninitializedCapacity: bytes.count / MemoryLayout<T>.size) { numbers, count in
            count = numbers.count
            UnsafeMutableRawBufferPointer(numbers).copyBytes(from: bytes.prefix(count * MemoryLayout<T>.size))
        }
    }

    /// The UTF-8 text of `count` bytes at `offset`.
    func text(at offset: Int, count: Int) -> String {
        precondition(offset >= 0 && count >= 0 && count <= bytes.count - offset, "a text outside the core's reply")
        return String(decoding: UnsafeRawBufferPointer(rebasing: bytes[offset..<offset + count]), as: UTF8.self)
    }
}

/// A message with its own memory: a request, or a copy of what the core sent.
struct CoreMessage: Sendable {
    let json: Data
    let bytes: Data

    /// The request `{"<name>": <value>}`.
    init(_ name: String, _ value: some Encodable, bytes: Data = Data()) throws {
        json = try JSONEncoder().encode([name: value])
        self.bytes = bytes
    }

    /// An answer to the core.
    init(answer: some Encodable, bytes: Data = Data()) throws {
        json = try JSONEncoder().encode(answer)
        self.bytes = bytes
    }

    fileprivate init(_ view: CoreView) {
        json = Data(view.json)
        bytes = Data(view.bytes)
    }

    fileprivate init(_ failure: CoreFailure) {
        json = failure.json
        bytes = Data()
    }

    /// An empty answer.
    fileprivate init() {
        json = Data()
        bytes = Data()
    }

    func decode<T: Decodable>(_ type: T.Type = T.self) throws -> T {
        try JSONDecoder().decode(type, from: json)
    }

    /// For its byte section, which a view reads.
    func withView<R>(_ body: (CoreView) throws -> R) rethrows -> R {
        try bytes.withUnsafeBytes { try body(CoreView(bytes: $0)) }
    }

    fileprivate func withMessage<R>(_ body: (UnsafePointer<hc_message>) -> R) -> R {
        json.withUnsafeBytes { json in
            bytes.withUnsafeBytes { bytes in
                var message = hc_message(json, bytes)
                return withUnsafePointer(to: &message, body)
            }
        }
    }
}

extension hc_message {
    /// Valid only as long as the two buffers are.
    fileprivate init(_ json: UnsafeRawBufferPointer, _ bytes: UnsafeRawBufferPointer) {
        self.init(json: json.baseAddress?.assumingMemoryBound(to: UInt8.self), json_len: json.count,
                  bytes: bytes.baseAddress?.assumingMemoryBound(to: UInt8.self), bytes_len: bytes.count)
    }
}

/// An error of the core, or one that the app answers it with. Whoever sent the request turns it into an error of its own.
struct CoreFailure: Error, CustomStringConvertible {
    let kind: String
    /// `{"kind":...,"fields":...}` as it came. May quote git's output, so it is not in `description`.
    var json = Data()

    init(kind: String, json: Data = Data()) {
        self.kind = kind
        self.json = json
    }

    /// An answer to the core.
    init(answer kind: String, fields: some Encodable = [String: String]()) {
        self.kind = kind
        json = RustCore.must { try JSONEncoder().encode(Answer(kind: kind, fields: fields)) }
    }

    private struct Answer<Fields: Encodable>: Encodable {
        let kind: String
        let fields: Fields
    }

    var description: String { "CoreFailure(\(kind))" }

    /// Its "fields"; nil when they are not what `type` wants.
    func fields<T: Decodable>(_ type: T.Type) -> T? {
        (try? JSONDecoder().decode(Reply<T>.self, from: json))?.fields
    }

    private struct Reply<Fields: Decodable>: Decodable { let fields: Fields }

    /// A cancel is Swift's own error.
    fileprivate static func error(_ view: CoreView) -> any Error {
        struct Kind: Decodable { let kind: String }
        let kind = (try? view.decode(Kind.self))?.kind ?? "unreadable"
        return kind == "cancelled" ? CancellationError() : CoreFailure(kind: kind, json: Data(view.json))
    }
}

// MARK: - Handles

/// Owns a handle of the core and gives it back with its last reference.
final class CoreHandle: Sendable {
    let id: UInt64

    init(_ id: UInt64) {
        self.id = id
    }

    deinit {
        hc_release(id)
    }
}

// MARK: - Ops

/// One running op: what the callback finds through `context`. No lock is held while anything outside runs: not the core,
/// not a continuation, not a closure.
final class CoreOp: Sendable {
    /// `failure` is the error of an item, which counts more than the result.
    typealias End = @Sendable (_ result: Result<CoreMessage, any Error>, _ failure: (any Error)?) -> Void
    /// Gives the `LAYOUT` of histq_core.h. Its task is cancelled with the op, and when the op ends without the answer.
    typealias LogLayout = @Sendable () async throws -> CoreMessage

    /// The kind of the error of an op that did not start.
    static let notStarted = "not_started"
    /// The kind of the error that stands for `State.layoutError` on its way through the core.
    private static let layoutFailed = "log_layout_failed"

    private struct State {
        /// 0 until `hc_start` returned; events can come before that.
        var id: UInt64 = 0
        var isCancelled = false
        /// An item the host could not read.
        var failure: (any Error)?
        /// Those that answer the core.
        var answers: [Task<Void, Never>] = []
        /// What `logLayout` threw.
        var layoutError: (any Error)?
        var onEnd: End?
    }

    private let state = Mutex(State())
    private let onItem: @Sendable (CoreView) throws -> Void
    private let logLayout: LogLayout?
    private let hosting: CoreHosting?

    /// `onItem` gets the items, one at a time, on a thread of the core; also those that still come after it threw,
    /// because an item can bring a handle.
    init(
        onItem: @escaping @Sendable (CoreView) throws -> Void = { _ in }, logLayout: LogLayout? = nil,
        hosting: CoreHosting? = nil
    ) {
        self.onItem = onItem
        self.logLayout = logLayout
        self.hosting = hosting
    }

    /// Call it once. `onEnd` runs exactly once, maybe before this returns.
    func start(_ request: CoreMessage, onEnd: @escaping End) {
        RustCore.checkABI
        if logLayout != nil || hosting != nil { CoreOp.setHost }
        state.withLock { $0.onEnd = onEnd }
        // The final event releases it.
        let context = Unmanaged.passRetained(self)
        let id = request.withMessage { hc_start($0, onCoreEvent, context.toOpaque()) }
        guard id != 0 else {
            context.release()
            return end(.failure(CoreFailure(kind: Self.notStarted)))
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
        let (id, answers) = state.withLock {
            $0.isCancelled = true
            return ($0.id, $0.answers)
        }
        if id != 0 { hc_cancel(id) }
        answers.forEach { $0.cancel() }
    }

    /// Before the first op that asks the host. There is one host for all ops: a request finds its op by the context.
    private static let setHost: Void = precondition(
        hc_set_host(onHostRequest, nil) == HC_OK, "the Rust core has another host")

    /// Answers the host request `id`, once on every path, and does not wait for what takes long.
    fileprivate func answer(_ id: UInt64, _ view: CoreView) {
        let asked = try? view.decode(CoreRequest.self)
        if asked?.log_layout != nil, let logLayout {
            return answer(id) { [self] () async throws(CoreFailure) -> CoreMessage in
                do {
                    return try await logLayout()
                } catch {
                    state.withLock { $0.layoutError = error }
                    throw CoreFailure(answer: Self.layoutFailed)
                }
            }
        }
        guard let asked, let hosting else { return Self.reply(id, CoreFailure(answer: "no_host")) }
        if let load = asked.start_load {
            // Right here: a task of this op could be cancelled before it has started the load that others wait for.
            guard let failure = hosting.start(load) else { return Self.reply(id, CoreMessage()) }
            return Self.reply(id, failure)
        }
        let bytes = Data(view.bytes)
        answer(id) { () async throws(CoreFailure) -> CoreMessage in try await hosting.answer(asked, bytes) }
    }

    /// Answers with what `body` gives or throws, on a task that is cancelled with the op.
    private func answer(_ id: UInt64, _ body: @escaping @Sendable () async throws(CoreFailure) -> CoreMessage) {
        let task = Task(priority: .userInitiated) {
            do throws(CoreFailure) {
                Self.reply(id, try await body())
            } catch {
                Self.reply(id, error)
            }
        }
        let isCancelled = state.withLock {
            $0.answers.append(task)
            return $0.isCancelled
        }
        if isCancelled { task.cancel() }
    }

    private static func reply(_ id: UInt64, _ answer: CoreMessage) {
        answer.withMessage { hc_host_reply(id, HC_OK, $0) }
    }

    private static func reply(_ id: UInt64, _ failure: CoreFailure) {
        CoreMessage(failure).withMessage { hc_host_reply(id, HC_FAILED, $0) }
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
        let (failure, answers, layoutError, onEnd) = state.withLock {
            let answers = $0.answers
            $0.answers = []
            return ($0.failure, answers, $0.layoutError, $0.onEnd.take())
        }
        answers.forEach { $0.cancel() }
        if let layoutError, case .failure(let error as CoreFailure) = result, error.kind == Self.layoutFailed {
            onEnd?(.failure(layoutError), failure)
        } else {
            onEnd?(result, failure)
        }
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
    case HC_EVENT_FAILED: reference.takeRetainedValue().end(.failure(CoreFailure.error(view)))
    // Not the final event for sure, so the op cannot be released here.
    default: preconditionFailure("the Rust core sent an event of the unknown kind \(kind)")
    }
}

/// A plain function, as `onCoreEvent`. It must not block: the thread belongs to the op.
private func onHostRequest(
    context: UnsafeMutableRawPointer?, request: UInt64, op: UInt64, opContext: UnsafeMutableRawPointer?,
    message: UnsafePointer<hc_message>
) {
    // The op lives until its final event, which waits for this callback.
    Unmanaged<CoreOp>.fromOpaque(opContext!).takeUnretainedValue().answer(request, CoreView(message.pointee))
}
