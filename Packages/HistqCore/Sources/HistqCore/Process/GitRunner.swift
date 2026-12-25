// Runs git in the Rust core (core/histq-core/src/process): an argv array (never a shell), a bounded stderr tail,
// cancellation with SIGINT then SIGTERM, optional timeouts and a serialized lane for writes.
// `ChildProcess`, at the end, is the runner that came before; only `GitExecutable` still uses it.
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
    /// An auto-stash could not be put back cleanly: the changes are kept in the stash whose commit is the hash.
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
        case .autostashKept(let hash): "Changes kept in stash \(hash.prefix(7))."
        }
    }

    /// Classifies a failed command from its stderr tail and the end of its stdout
    /// (merge, rebase and stash report `CONFLICT (...)` on stdout).
    static func classify(exit: Int32, stderrTail: String, stdoutTail: String) -> GitError {
        struct Reply: Decodable { let `class`: String }
        let reply = RustCore.must {
            try RustCore.call(CoreMessage("git.classify", ["stderr_tail": stderrTail, "stdout_tail": stdoutTail])) {
                try $0.decode(Reply.self)
            }
        }
        return GitError(class: reply.class, exit: exit, stderrTail: stderrTail)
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
            }
            let fields: Fields
        }
        let fields = (try? JSONDecoder().decode(Reply.self, from: failure.json))?.fields
        switch failure.kind {
        case "timeout":
            self = .timeout
        case "git_failed":
            self.init(
                class: fields?.class ?? "other", exit: fields?.exit_code ?? -1, stderrTail: fields?.stderr_tail ?? "")
        default:
            let reason = fields?.message ?? fields?.field.map { "\($0) is not valid" } ?? failure.kind
            self = .launchFailed("The program could not be run: \(reason).")
        }
    }

    /// Errors of the core as a `GitError`, any other as it is.
    static func from(_ error: any Error) -> any Error {
        (error as? CoreFailure).map { GitError($0) } ?? error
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
    /// once per finished child process with its verb (the first argument after leading `-c <key=value>`, `-C <dir>`
    /// and `--option` arguments), its wall time in ms, its folder's name, its exit status and, when a signal ended it,
    /// the signal number. Nil in shipped builds.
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
                if let observer { try Self.report(item, to: observer) }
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
            // Every line has a header, so only the report has no bytes.
            if !item.bytes.isEmpty {
                Self.forEachLine(in: item) { lines.yield($0) }
            } else if let observer {
                try Self.report(item, to: observer)
            }
        }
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
    private static func milliseconds(_ timeout: Duration) -> UInt64 {
        UInt64(min(max(timeout / .milliseconds(1), 0), 1e15).rounded(.up))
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
    private static func report(
        _ item: CoreView, to observer: @Sendable (String, Double, String, Int32, Int32?) -> Void
    ) throws {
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
private struct GitRequest: Encodable {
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

/// One child process with both pipes drained concurrently (so neither can fill up and block it).
/// With `onLine`, output is delivered as lines; without it, stdout is collected whole.
/// `wait()` returns once the process has exited and both pipes reached EOF, or 2 s after the exit
/// when a grandchild (an ssh ControlMaster, a credential helper) still holds a pipe open.
final class ChildProcess: @unchecked Sendable {
    struct Outcome: Sendable {
        var status: Int32
        var reason: Process.TerminationReason
        /// Everything written to stdout when collecting, else empty.
        var stdout: Data
        var stdoutTail: Data
        var stderrTail: Data
        var timedOut: Bool

        var stderrText: String { String(decoding: stderrTail, as: UTF8.self) }

        /// The error for this outcome, nil when the process exited with an allowed code.
        func error(allowing allowed: Set<Int32>) -> GitError? {
            if timedOut { return .timeout }
            if reason == .exit, allowed.contains(status) { return nil }
            let exit = reason == .exit ? status : 128 + status
            return GitError.classify(
                exit: exit, stderrTail: stderrText, stdoutTail: String(decoding: stdoutTail, as: UTF8.self))
        }
    }

    static let tailBytes = 8 * 1024
    static let cancelGracePeriod: TimeInterval = 3
    static let eofGracePeriod: TimeInterval = 2
    /// A stderr line longer than this is not useful progress; its start is dropped to bound memory.
    static let maxStderrLineBytes = 64 * 1024

    private let process = Process()
    private let stdoutPipe = Pipe()
    private let stderrPipe = Pipe()
    private let stdinPipe: Pipe?
    private let stdinData: Data?
    private let timeout: Duration?
    private let delimiter: UInt8?
    private let onLine: (@Sendable (GitRunner.Line) -> Void)?
    private let maxLineBytes: Int?

    private let lock = NSLock()
    private var collected = Data()
    private var pendingStdout = Data()
    /// A stdout line went over `maxLineBytes`: its start was emitted, the rest is dropped up to its delimiter.
    private var droppingStdoutLine = false
    private var pendingStderr = Data()
    private var stdoutTail = Data()
    private var stderrTail = Data()
    private var openStreams = 2
    private var launched = false
    private var stopRequested = false
    private var timedOut = false
    private var exit: (status: Int32, reason: Process.TerminationReason)?
    private var outcome: Outcome?
    private var waiter: CheckedContinuation<Outcome, Never>?
    private var timer: Task<Void, Never>?
    /// When `start()` launched the process, in uptime nanoseconds (for `GitRunner.processObserver`).
    private var startNanos: UInt64 = 0

    /// `delimiter` and `onLine` go together: both nil collects stdout, both set streams lines.
    init(
        executable: URL, arguments: [String], cwd: URL?, environment: [String: String], stdin: Data?,
        timeout: Duration?, delimiter: UInt8?, onLine: (@Sendable (GitRunner.Line) -> Void)?,
        maxLineBytes: Int? = nil
    ) {
        process.executableURL = executable
        process.arguments = arguments
        if let cwd { process.currentDirectoryURL = cwd }
        process.environment = environment
        stdinData = stdin
        stdinPipe = stdin == nil ? nil : Pipe()
        process.standardInput = stdinPipe ?? FileHandle.nullDevice
        self.timeout = timeout
        self.delimiter = delimiter
        self.onLine = onLine
        self.maxLineBytes = maxLineBytes
    }

    /// Launches the process. A `stop()` that arrived earlier takes effect right after the launch.
    func start() throws {
        #if DEBUG
        dispatchPrecondition(condition: .notOnQueue(.main))
        #endif
        process.standardOutput = stdoutPipe
        process.standardError = stderrPipe
        stdoutPipe.fileHandleForReading.readabilityHandler = { [self] handle in
            read(handle.availableData, from: .stdout)
        }
        stderrPipe.fileHandleForReading.readabilityHandler = { [self] handle in
            read(handle.availableData, from: .stderr)
        }
        process.terminationHandler = { [self] process in
            exited(status: process.terminationStatus, reason: process.terminationReason)
        }
        startNanos = DispatchTime.now().uptimeNanoseconds
        do {
            try process.run()
        } catch {
            stdoutPipe.fileHandleForReading.readabilityHandler = nil
            stderrPipe.fileHandleForReading.readabilityHandler = nil
            process.terminationHandler = nil
            throw error
        }
        writeStdin()
        if let timeout {
            let timer = Task { [self] in
                guard (try? await Task.sleep(for: timeout)) != nil else { return }
                timeoutFired()
            }
            lock.withLock { self.timer = timer }
        }
        let stopNow = lock.withLock {
            launched = true
            return stopRequested
        }
        if stopNow { signalStop() }
    }

    /// Stops the process: SIGINT now, SIGTERM after 3 s if it is still running. No-op once it exited.
    func stop() {
        let send = lock.withLock {
            guard exit == nil, !stopRequested else { return false }
            stopRequested = true
            return launched
        }
        if send { signalStop() }
    }

    func wait() async -> Outcome {
        await withCheckedContinuation { continuation in
            lock.lock()
            if let outcome {
                lock.unlock()
                continuation.resume(returning: outcome)
            } else {
                waiter = continuation
                lock.unlock()
            }
        }
    }

    private func signalStop() {
        guard process.isRunning else { return }
        process.interrupt()
        DispatchQueue.global().asyncAfter(deadline: .now() + Self.cancelGracePeriod) { [self] in
            if process.isRunning { process.terminate() }
        }
    }

    private func timeoutFired() {
        let fire = lock.withLock {
            guard exit == nil else { return false }
            timedOut = true
            return true
        }
        if fire { stop() }
    }

    /// Writes stdin on a background queue (git may read it only after writing output) and closes it.
    /// `F_SETNOSIGPIPE` turns a write to a child that already exited into an error instead of SIGPIPE.
    private func writeStdin() {
        guard let stdinPipe, let stdinData else { return }
        let handle = stdinPipe.fileHandleForWriting
        _ = fcntl(handle.fileDescriptor, F_SETNOSIGPIPE, 1)
        DispatchQueue.global(qos: .userInitiated).async {
            try? handle.write(contentsOf: stdinData)
            try? handle.close()
        }
    }

    private func read(_ data: Data, from source: GitRunner.Line.Source) {
        var finish: (() -> Void)?
        defer { finish?() }  // Declared first, so it runs after the unlock below.
        lock.lock()
        defer { lock.unlock() }
        guard outcome == nil else { return }
        if data.isEmpty {
            (source == .stdout ? stdoutPipe : stderrPipe).fileHandleForReading.readabilityHandler = nil
            flush(source)
            openStreams -= 1
            finish = finishIfReady(force: false)
            return
        }
        switch source {
        case .stdout:
            Self.appendTail(data, to: &stdoutTail)
            if let delimiter {
                if droppingStdoutLine {
                    guard let end = data.firstIndex(of: delimiter) else { return }
                    droppingStdoutLine = false
                    pendingStdout.append(data[data.index(after: end)...])
                } else {
                    pendingStdout.append(data)
                }
                emitLines(from: &pendingStdout, source: .stdout) { $0 == delimiter }
                if let maxLineBytes, pendingStdout.count > maxLineBytes {
                    emit(pendingStdout, source: .stdout)  // Cut to `maxLineBytes` there.
                    pendingStdout = Data()
                    droppingStdoutLine = true
                }
            } else {
                collected.append(data)
            }
        case .stderr:
            Self.appendTail(data, to: &stderrTail)
            guard onLine != nil else { return }
            pendingStderr.append(data)
            emitLines(from: &pendingStderr, source: .stderr) { $0 == 0x0A || $0 == 0x0D }
            if pendingStderr.count > Self.maxStderrLineBytes { pendingStderr = Data() }
        }
    }

    /// Emits every complete line in `buffer` (called with the lock held, so lines keep their order and
    /// none is emitted after the outcome) and keeps the unterminated rest.
    private func emitLines(from buffer: inout Data, source: GitRunner.Line.Source, isEnd: (UInt8) -> Bool) {
        var start = buffer.startIndex
        while let end = buffer[start...].firstIndex(where: isEnd) {
            emit(buffer[start..<end], source: source)
            start = buffer.index(after: end)
        }
        if start != buffer.startIndex { buffer = Data(buffer[start...]) }
    }

    /// A stdout line longer than `maxLineBytes` (complete or not) is emitted as its start, marked `truncated`.
    private func emit(_ line: Data, source: GitRunner.Line.Source) {
        if source == .stderr, line.isEmpty { return }
        if source == .stdout, let maxLineBytes, line.count > maxLineBytes {
            let start = String(decoding: line.prefix(maxLineBytes), as: UTF8.self)
            onLine?(GitRunner.Line(source: source, text: start, truncated: true))
            return
        }
        onLine?(GitRunner.Line(source: source, text: String(decoding: line, as: UTF8.self)))
    }

    /// Emits the unterminated last line of `source`, if any.
    private func flush(_ source: GitRunner.Line.Source) {
        guard onLine != nil else { return }
        let rest = source == .stdout ? pendingStdout : pendingStderr
        if !rest.isEmpty { emit(rest, source: source) }
        if source == .stdout { pendingStdout = Data() } else { pendingStderr = Data() }
    }

    private static func appendTail(_ data: Data, to tail: inout Data) {
        tail.append(data)
        if tail.count > tailBytes { tail = Data(tail.suffix(tailBytes)) }
    }

    private func exited(status: Int32, reason: Process.TerminationReason) {
        let finish = lock.withLock {
            exit = (status, reason)
            return finishIfReady(force: false)
        }
        finish?()
        DispatchQueue.global().asyncAfter(deadline: .now() + Self.eofGracePeriod) { [self] in
            let finish = lock.withLock { finishIfReady(force: true) }
            finish?()
        }
    }

    /// Publishes the outcome once the process exited and both pipes closed (or `force`). Lock held.
    /// Returns what the caller runs once it released the lock (nil when not finished): the observer, then the
    /// waiter's resume. Neither runs under the lock: resuming can wait for the task's status lock, which a thread
    /// cancelling that task holds while `stop()` waits for this lock.
    private func finishIfReady(force: Bool) -> (() -> Void)? {
        guard outcome == nil, let exit, force || openStreams == 0 else { return nil }
        if force {
            stdoutPipe.fileHandleForReading.readabilityHandler = nil
            stderrPipe.fileHandleForReading.readabilityHandler = nil
            flush(.stdout)
            flush(.stderr)
        }
        timer?.cancel()
        let result = Outcome(
            status: exit.status, reason: exit.reason, stdout: collected, stdoutTail: stdoutTail,
            stderrTail: stderrTail, timedOut: timedOut)
        outcome = result
        let continuation = waiter
        waiter = nil
        return { [self] in
            // Before the waiter resumes, so the process's timing line comes before what its caller logs next.
            if let observer = GitRunner.processObserver { observe(exit, with: observer) }
            continuation?.resume(returning: result)
        }
    }

    /// Reports this finished process to `observer` (only its verb: other arguments can hold remote URLs).
    private func observe(
        _ exit: (status: Int32, reason: Process.TerminationReason),
        with observer: @Sendable (String, Double, String, Int32, Int32?) -> Void
    ) {
        let args = process.arguments ?? []
        var index = 0
        while index < args.count, args[index].hasPrefix("--") || args[index] == "-c" || args[index] == "-C" {
            index += args[index].hasPrefix("--") ? 1 : 2
        }
        let verb = index < args.count ? args[index] : args.first ?? ""
        let ms = Double(DispatchTime.now().uptimeNanoseconds &- startNanos) / 1_000_000
        let repo = process.currentDirectoryURL?.lastPathComponent ?? "-"
        observer(verb, ms, repo, exit.status, exit.reason == .uncaughtSignal ? exit.status : nil)
    }
}

extension ChildProcess {
    /// Runs a short command to completion with an empty stdin and returns its outcome (stdout collected),
    /// or nil when it cannot be started. It is stopped once `timeout` passes.
    static func capture(
        _ executable: URL, arguments: [String], environment: [String: String], timeout: Duration
    ) async -> Outcome? {
        let child = ChildProcess(
            executable: executable, arguments: arguments, cwd: nil, environment: environment, stdin: nil,
            timeout: timeout, delimiter: nil, onLine: nil)
        do {
            try child.start()
        } catch {
            return nil
        }
        return await child.wait()
    }
}
