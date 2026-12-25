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
            fatalError("the Rust core refused a request: \(error)", file: file, line: line)
        }
    }

    /// The `RULES` of the calls on text: compare text as `String` does.
    static let textRules = "canonical"

    /// Runs one op to its final event, which comes once git and the like are gone. Cancelling the task cancels the op,
    /// and then this throws `CancellationError`. `onItem` gets the items, all before this returns.
    static func run(
        _ request: CoreMessage, onItem: @escaping @Sendable (CoreView) throws -> Void = { _ in }
    ) async throws -> CoreMessage {
        try Task.checkCancellation()
        let op = CoreOp(onItem: onItem)
        let result = await withTaskCancellationHandler {
            await withCheckedContinuation { continuation in
                op.start(request) { continuation.resume(returning: $0) }
            }
        } onCancel: {
            op.cancel()
        }
        // The op may have finished or failed just before the cancel; the caller asked for the cancel all the same.
        try Task.checkCancellation()
        return try result.get()
    }

    /// The items of an op as a stream; `onItem` makes any number of elements of one. A consumer that stops early cancels
    /// the op. As with every `AsyncThrowingStream`, the loop of a cancelled task ends without an error: call
    /// `try Task.checkCancellation()` behind it. `mapError` makes the caller's error of the op's.
    static func stream<Element: Sendable>(
        _ request: CoreMessage, of: Element.Type = Element.self,
        mapError: @escaping @Sendable (any Error) -> any Error = { $0 },
        onItem: @escaping @Sendable (CoreView, AsyncThrowingStream<Element, any Error>.Continuation) throws -> Void
    ) -> AsyncThrowingStream<Element, any Error> {
        let (stream, continuation) = AsyncThrowingStream.makeStream(of: Element.self)
        let op = CoreOp { try onItem($0, continuation) }
        // Not inline: the stream may call this while it holds a lock of its own.
        continuation.onTermination = { reason in
            if case .cancelled = reason { DispatchQueue.global().async { op.cancel() } }
        }
        op.start(request) { result in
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

    fileprivate init(_ view: CoreView) {
        json = Data(view.json)
        bytes = Data(view.bytes)
    }

    func decode<T: Decodable>(_ type: T.Type = T.self) throws -> T {
        try JSONDecoder().decode(type, from: json)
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

/// An error of the core. Whoever sent the request turns it into an error of its own.
struct CoreFailure: Error, CustomStringConvertible {
    let kind: String
    /// `{"kind":...,"fields":...}` as it came. May quote git's output, so it is not in `description`.
    var json = Data()

    var description: String { "CoreFailure(\(kind))" }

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
    typealias End = @Sendable (Result<CoreMessage, any Error>) -> Void

    private struct State {
        /// 0 until `hc_start` returned; events can come before that.
        var id: UInt64 = 0
        var isCancelled = false
        /// An item the host could not read. It becomes the result.
        var failure: (any Error)?
        var onEnd: End?
    }

    private let state = Mutex(State())
    private let onItem: @Sendable (CoreView) throws -> Void

    /// `onItem` gets the items, one at a time, on a thread of the core.
    init(onItem: @escaping @Sendable (CoreView) throws -> Void = { _ in }) {
        self.onItem = onItem
    }

    /// Call it once. `onEnd` runs exactly once, maybe before this returns.
    func start(_ request: CoreMessage, onEnd: @escaping End) {
        RustCore.checkABI
        state.withLock { $0.onEnd = onEnd }
        // The final event releases it.
        let context = Unmanaged.passRetained(self)
        let id = request.withMessage { hc_start($0, onCoreEvent, context.toOpaque()) }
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
        // Items can still come until the cancel below takes effect: without this the consumer would miss one in between.
        guard state.withLock({ $0.failure == nil }) else { return }
        do {
            try onItem(view)
        } catch {
            state.withLock { $0.failure = $0.failure ?? error }
            cancel()
        }
    }

    fileprivate func end(_ result: Result<CoreMessage, any Error>) {
        let (failure, onEnd) = state.withLock { ($0.failure, $0.onEnd.take()) }
        onEnd?(failure.map { .failure($0) } ?? result)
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
