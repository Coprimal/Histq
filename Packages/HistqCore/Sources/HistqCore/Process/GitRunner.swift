// Runs git in the Rust core (core/histq-core/src/process): an argv array (never a shell), a bounded stderr tail,
// cancellation with SIGINT then SIGTERM, optional timeouts and a serialized lane for writes.
import Foundation

/// The outcome of a git command that exited with an allowed code.
public struct GitResult: Sendable {
    public let exitCode: Int32
    /// Everything the command wrote to stdout.
    public let stdout: Data
    /// The last 8 KB of stderr, without the user part of every URL.
    public let stderrTail: String

    /// `stdout` decoded as UTF-8 (invalid bytes replaced).
    public var text: String { String(decoding: stdout, as: UTF8.self) }
}

/// Why a git command failed. Every case but `.timeout`, `.launchFailed` and `.autostashKept` carries the exit code
/// (128 + the signal number when a signal killed git) and the last 8 KB of stderr, without the user part of every URL.
public enum GitError: Error, Equatable, Sendable {
    case auth(exit: Int32, stderrTail: String)
    case hostKey(exit: Int32, stderrTail: String)
    case nonFastForward(exit: Int32, stderrTail: String)
    case conflict(exit: Int32, stderrTail: String)
    case indexLock(exit: Int32, stderrTail: String)
    /// The command ran longer than the timeout it was given.
    case timeout
    case other(exit: Int32, stderrTail: String)
    /// The executable could not be started.
    case launchFailed(String)
    /// An auto-stash could not be put back cleanly: the changes are kept in the stash whose commit is the hash. Empty
    /// when git did not say which: unless the changes are in the working tree, it is the newest one.
    case autostashKept(String)

    public var exitCode: Int32? {
        switch self {
        case .auth(let exit, _), .hostKey(let exit, _), .nonFastForward(let exit, _), .conflict(let exit, _),
             .indexLock(let exit, _), .other(let exit, _):
            exit
        case .timeout, .launchFailed, .autostashKept: nil
        }
    }

    public var stderrTail: String {
        switch self {
        case .auth(_, let tail), .hostKey(_, let tail), .nonFastForward(_, let tail), .conflict(_, let tail),
             .indexLock(_, let tail), .other(_, let tail):
            tail
        case .timeout: ""
        case .launchFailed(let message): message
        case .autostashKept(""): "Your changes may be in the newest stash."
        case .autostashKept(let hash): "Changes kept in stash \(hash.prefix(7))."
        }
    }

    /// `name` is a `CLASS` of histq_core.h.
    private init(class name: String, exit: Int32, stderrTail: String) {
        self = switch name {
        case "host_key": .hostKey(exit: exit, stderrTail: stderrTail)
        case "index_lock": .indexLock(exit: exit, stderrTail: stderrTail)
        case "non_fast_forward": .nonFastForward(exit: exit, stderrTail: stderrTail)
        case "conflict": .conflict(exit: exit, stderrTail: stderrTail)
        case "auth": .auth(exit: exit, stderrTail: stderrTail)
        default: .other(exit: exit, stderrTail: stderrTail)
        }
    }

    /// The error for one of an op that runs a process. Its text never holds an argument or an environment value: the
    /// core puts none into an error.
    private init(_ failure: CoreFailure) {
        struct Reply: Decodable {
            struct Fields: Decodable {
                let `class`: String?
                let exit_code: Int32?
                let stderr_tail: String?
                let message: String?
                let field: String?
                let hash: String?
            }
            let fields: Fields
        }
        let fields = (try? JSONDecoder().decode(Reply.self, from: failure.json))?.fields
        switch failure.kind {
        case "timeout":
            self = .timeout
        case "autostash_kept":
            self = .autostashKept(fields?.hash ?? "")
        case "git_failed":
            self.init(
                class: fields?.class ?? "other", exit: fields?.exit_code ?? -1, stderrTail: fields?.stderr_tail ?? "")
        case "listing_malformed":
            self = .other(exit: 0, stderrTail: "git wrote something unexpected.")
        default:
            let reason = fields?.message ?? fields?.field.map { "\($0) is not valid" } ?? failure.kind
            self = .launchFailed("The program could not be run: \(reason).")
        }
    }

    /// An error of the core as one of the app's: that of an op on a repository (`CoreFailure.operationError`) or a
    /// `GitError`. Any other error as it is.
    static func from(_ error: any Error) -> any Error {
        guard let failure = error as? CoreFailure else { return error }
        return failure.operationError ?? GitError(failure)
    }
}

/// Runs git commands for one repository. `env` is always the complete child environment (nothing is
/// inherited from the app), so callers build it with `GitInvocation`.
public actor GitRunner {
    /// One line of output. Stdout is split on the stream's delimiter (empty lines kept); stderr is split
    /// on `\n` and `\r` (progress output), empty lines dropped.
    public struct Line: Sendable, Equatable {
        public enum Source: Sendable { case stdout, stderr }
        public let source: Source
        public let text: String
        /// The line was longer than the stream's `maxLineBytes`: `text` is its start, the rest was dropped.
        public var truncated = false
    }

    /// Timing hook (the app's DEBUG and `HISTQ_PERF` builds set it once at launch, before any process runs): called
    /// once per finished command of a `GitRunner` with its verb (the first argument after leading `-c <key=value>`,
    /// `-C <dir>` and `--option` arguments), its wall time in ms, its folder's name, its exit status and, when a signal
    /// ended it, the signal number. Nil in shipped builds.
    nonisolated(unsafe) public static var processObserver: (@Sendable (
        _ verb: String, _ ms: Double, _ repo: String, _ exit: Int32, _ signal: Int32?) -> Void)?

    public let executable: URL
    /// The queue of `mutate`. Many runners never write, so the first write makes it.
    private lazy var lane: CoreHandle = {
        struct Reply: Decodable { let lane: UInt64 }
        return RustCore.must {
            try RustCore.call(CoreMessage("lane.new", [String: String]())) {
                try CoreHandle($0.decode(Reply.self).lane)
            }
        }
    }()

    public init(executable: URL) {
        self.executable = executable
    }

    /// Runs `git <args>` in `cwd` to completion. Throws `GitError` unless it exits with one of
    /// `allowedExitCodes`, `GitError.timeout` once `timeout` passes (git is then stopped), and
    /// `CancellationError` when the calling task is cancelled (git gets SIGINT, then SIGTERM after 3 s).
    public func run(
        _ args: [String], cwd: URL, env: [String: String], stdin: Data? = nil, timeout: Duration? = nil,
        allowedExitCodes: Set<Int32> = [0]
    ) async throws -> GitResult {
        let observer = Self.processObserver
        let request = GitRequest(
            program: executable.path, args: args, cwd: cwd.path, env: env, stdin: stdin.map { [0, $0.count] },
            timeout_ms: timeout.map(Self.milliseconds), allowed_exit_codes: allowedExitCodes,
            report_finish: observer != nil)
        let reply: CoreMessage
        do {
            reply = try await RustCore.run(CoreMessage("git.run", request, bytes: stdin ?? Data())) { item in
                try Self.report(item, to: observer)
            }
        } catch {
            throw GitError.from(error)
        }
        struct Done: Decodable {
            let exit_code: Int32
            let stderr_tail: String
        }
        let done: Done = try reply.decode()
        // The byte section is stdout and nothing else.
        return GitResult(exitCode: done.exit_code, stdout: reply.bytes, stderrTail: done.stderr_tail)
    }

    /// Runs `git <args>` in `cwd` and yields its output line by line as it arrives. The stream finishes
    /// when git exits 0 and throws `GitError` otherwise. Ending the iteration early (or cancelling the
    /// consuming task) stops git: SIGINT, then SIGTERM after 3 s. A cancelled consumer's loop ends without
    /// an error, so call `try Task.checkCancellation()` after the loop to tell it from a finished command.
    /// With `maxLineBytes`, a stdout line longer than that is yielded as its first `maxLineBytes` bytes, marked
    /// `truncated`, and the rest of it is dropped as it arrives (memory stays bounded).
    public func stream(
        _ args: [String], cwd: URL, env: [String: String], stdin: Data? = nil, timeout: Duration? = nil,
        delimiter: UInt8 = UInt8(ascii: "\n"), maxLineBytes: Int? = nil
    ) -> AsyncThrowingStream<Line, Error> {
        let observer = Self.processObserver
        let request = GitRequest(
            program: executable.path, args: args, cwd: cwd.path, env: env, stdin: stdin.map { [0, $0.count] },
            timeout_ms: timeout.map(Self.milliseconds), report_finish: observer != nil, delimiter: delimiter,
            max_line_bytes: maxLineBytes.map(UInt32.init(clamping:)))
        // Strings and numbers always encode.
        let message = RustCore.must { try CoreMessage("git.stream", request, bytes: stdin ?? Data()) }
        return RustCore.stream(message, of: Line.self, mapError: GitError.from) { item, lines in
            try Self.read(item, observer: observer) { lines.yield($0) }
        }
    }

    /// The `GIT` of an op of the log, which makes the arguments of its git commands itself. With an observer, `report`
    /// gets the items without bytes.
    nonisolated func logRequest(
        cwd: URL, env: [String: String], observed: Bool, timeout: Duration? = nil
    ) -> GitRequest {
        GitRequest(
            program: executable.path, args: [], cwd: cwd.path, env: env, stdin: nil,
            timeout_ms: timeout.map(Self.milliseconds), report_finish: observed)
    }

    /// Runs `body` after every write queued before it has finished, so writes in one repository run one at
    /// a time, in call order. A failing or cancelled body does not block the lane. A task cancelled while it waits
    /// throws `CancellationError` at once, and its `body` never runs. Never call `mutate` from inside a `mutate` body
    /// of the same runner: the inner call waits for the outer one (deadlock).
    public func mutate<T: Sendable>(_ body: @escaping @Sendable () async throws -> T) async throws -> T {
        // Nothing suspends before this, so the order of the calls is the order of the writes.
        let (ticket, isReady) = enterLane()
        // Every path ends the turn or leaves the lane here, and none before `body` has ended.
        defer { withExtendedLifetime(ticket) {} }
        if isReady {
            try Task.checkCancellation()
        } else {
            do {
                _ = try await RustCore.run(CoreMessage("lane.wait", ["ticket": ticket.id]))
            } catch {
                throw GitError.from(error)
            }
        }
        return try await body()
    }

    /// Takes the place behind all other writes; `isReady` when there are none.
    private func enterLane() -> (ticket: CoreHandle, isReady: Bool) {
        struct Reply: Decodable {
            let ticket: UInt64
            let ready: Bool
        }
        return RustCore.must {
            try RustCore.call(CoreMessage("lane.enter", ["lane": lane.id])) {
                let reply: Reply = try $0.decode()
                return (CoreHandle(reply.ticket), reply.ready)
            }
        }
    }

    /// Any timeout fits after the cut: it is 30,000 years.
    static func milliseconds(_ timeout: Duration) -> UInt64 {
        UInt64(min(max(timeout / .milliseconds(1), 0), 1e15).rounded(.up))
    }

    /// Reads an item of an op with lines: `LINES` or the `FINISHED` of histq_core.h.
    static func read(
        _ item: CoreView, observer: (@Sendable (String, Double, String, Int32, Int32?) -> Void)?, onLine: (Line) -> Void
    ) throws {
        // Every line has a header, so only the report has no bytes.
        if item.bytes.isEmpty {
            try report(item, to: observer)
        } else {
            forEachLine(in: item, onLine)
        }
    }

    /// Decodes `LINES` of histq_core.h right from the core's memory: a log has a million of them.
    private static func forEachLine(in item: CoreView, _ body: (Line) -> Void) {
        var start = 0
        while start < item.bytes.count {
            let text = start + 8
            let end = text + item.u32(at: start)
            precondition(end <= item.bytes.count, "a line ends after its item")
            body(Line(
                source: item.bytes[start + 4] == 0 ? .stdout : .stderr,
                text: String(decoding: UnsafeRawBufferPointer(rebasing: item.bytes[text..<end]), as: UTF8.self),
                truncated: item.bytes[start + 5] != 0))
            start = end
        }
    }

    /// Hands the `FINISHED` of histq_core.h to `observer`. It comes before the final event, so also before the caller of
    /// the command goes on.
    static func report(
        _ item: CoreView, to observer: (@Sendable (String, Double, String, Int32, Int32?) -> Void)?
    ) throws {
        guard let observer else { return }
        struct Item: Decodable {
            struct Finished: Decodable {
                let verb: String
                let ms: Double
                let folder: String
                let exit_code: Int32
                let signal: Int32?
            }
            let finished: Finished
        }
        let finished = try item.decode(Item.self).finished
        observer(
            finished.verb, finished.ms, finished.folder, finished.signal ?? finished.exit_code, finished.signal)
    }
}

/// The `GIT` of histq_core.h.
struct GitRequest: Encodable {
    let program: String
    let args: [String]
    let cwd: String
    let env: [String: String]
    let stop_mode = "interrupt"
    let stdin: [Int]?
    let timeout_ms: UInt64?
    var allowed_exit_codes: Set<Int32>?
    let report_finish: Bool
    var delimiter: UInt8?
    var max_line_bytes: UInt32?
}
