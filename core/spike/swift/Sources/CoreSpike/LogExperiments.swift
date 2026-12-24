// S2, S3, S4, S9 and S10: reading the history.
import Foundation
import HistqCore
import HistqCoreFFI
import Synchronization

// MARK: - Today's pipeline

/// A loaded log, as the app's `LogStorage` keeps it.
struct LoadedLog<Row: LaidOutRow>: Sendable {
    var commits: [Commit] = []
    var rows: [Row] = []
    var commitIndex: [String: Int] = [:]
    var lanes = 0

    /// Also keeps all of the log alive until it returns.
    func proof() throws -> String {
        guard commitIndex.count == commits.count,
              commits.indices.allSatisfy({ commitIndex[commits[$0].hash] == $0 }),
              zip(commits, rows).allSatisfy({ $1.node == .commit(hash: $0.hash, isMerge: $0.isMerge) }),
              lanes == rows.reduce(0, { max($0, $1.width) })
        else { throw HarnessError("the index, a node or the lanes are wrong") }
        return try Proof.rows(commits, rows)
    }
}

/// `RepoSession.readLog` without what S2 has on neither side: the status, refs and stashes, the tips, and the rows that
/// are no commit. `layOut` turns a page into rows.
func readLog<Row>(
    _ pages: AsyncThrowingStream<[Commit], any Error>, layOut: ([Commit]) throws -> [Row]
) async throws -> LoadedLog<Row> {
    var firstPage: LoadedLog<Row>?
    var commits: [Commit] = []
    var rows: [Row] = []
    var commitIndex: [String: Int] = [:]
    var lanes = 0
    for try await page in pages {
        for (offset, commit) in page.enumerated() { commitIndex[commit.hash] = commits.count + offset }
        commits += page
        let pageRows = try layOut(page)
        rows += pageRows
        lanes = max(lanes, pageRows.reduce(0) { max($0, $1.width) })
        // The app draws it meanwhile.
        if firstPage == nil { firstPage = .init(commits: commits, rows: rows, commitIndex: commitIndex, lanes: lanes) }
    }
    try Task.checkCancellation()
    return withExtendedLifetime(firstPage) {
        LoadedLog(commits: commits, rows: rows, commitIndex: commitIndex, lanes: lanes)
    }
}

func nativeLog(_ git: Git) async throws -> LoadedLog<GraphRow> {
    var layout = GraphLayout(coloring: .branch)
    let pages = LogReader.pages(runner: git.runner, cwd: git.cwd, env: git.environment, order: .date)
    return try await readLog(pages) { layout.append($0) }
}

// MARK: - The log store

private struct LogRequest: Encodable {
    var git: GitCommand
    var order = "date"
    /// Only for `log.read`.
    var coloring: String?
}

/// An immutable version of the log in the core.
struct LogVersion: Sendable {
    let handle: CoreHandle
    let total: Int
    let complete: Bool
}

struct LogTimings: Decodable, Sendable {
    let indexUS: Int
    let layoutUS: Int

    enum CodingKeys: String, CodingKey {
        case indexUS = "index_us", layoutUS = "layout_us"
    }
}

enum LogEvent: Sendable {
    case version(LogVersion)
    case done(LogTimings)
}

/// `onVersion` hears of a version at once, on the core's thread.
func storeLog(
    _ git: Git, onVersion: @escaping @Sendable (LogVersion) -> Void = { _ in }
) throws -> AsyncThrowingStream<LogEvent, any Error> {
    struct Item: Decodable {
        struct Version: Decodable {
            let handle: UInt64
            let total: Int
            let complete: Bool
        }
        let version: Version
    }
    let request = try CoreMessage("log.read", LogRequest(git: git.command([]), coloring: "branch"))
    return Core.stream(request) { view, stream in
        let item = try view.decode(Item.self).version
        let version = LogVersion(handle: CoreHandle(item.handle), total: item.total, complete: item.complete)
        onVersion(version)
        stream.yield(.version(version))
    } onDone: { message, stream in
        stream.yield(.done(try message.decode()))
    }
}

/// `GraphRow` has no public initializer: the same fields in the same order, so that building one costs the same.
struct Row: LaidOutRow {
    let node: GraphRow.Node
    let lane: Int
    let color: Int
    let top: [GraphSegment]
    let bottom: [GraphSegment]
    let width: Int
}

/// A window of rows as the host's own values. The core sends no committer name and no body for a row.
struct RowWindow {
    var commits: [Commit] = []
    var rows: [Row] = []
}

/// Reads windows into one buffer, as a view does from draw to draw.
final class WindowReader {
    private var buffer = UnsafeMutableRawBufferPointer.allocate(byteCount: 32 << 10, alignment: 8)

    deinit { buffer.deallocate() }

    func read(_ version: LogVersion, first: Int, count: Int) throws -> RowWindow {
        while true {
            var needed = 0
            let status = hc_log_rows(
                version.handle.raw, UInt64(first), UInt32(count), buffer.baseAddress, buffer.count, &needed)
            if status == HC_OK { return Self.decode(UnsafeRawBufferPointer(buffer)) }
            guard status == HC_BUFFER_TOO_SMALL, needed > buffer.count else {
                throw HarnessError("hc_log_rows gave \(status)")
            }
            buffer.deallocate()
            buffer = .allocate(byteCount: needed, alignment: 8)
        }
    }

    private static func decode(_ buffer: UnsafeRawBufferPointer) -> RowWindow {
        let count = Int(buffer.load(as: hc_log_window.self).count)
        var window = RowWindow()
        window.commits.reserveCapacity(count)
        window.rows.reserveCapacity(count)
        for at in 0..<count {
            let row = buffer.load(
                fromByteOffset: MemoryLayout<hc_log_window>.size + at * MemoryLayout<hc_log_row>.stride,
                as: hc_log_row.self)
            let hashLength = Int(row.hash_len)
            let hash = withUnsafeBytes(of: row.hash) { hex($0[..<hashLength]) }
            let parents = (0..<Int(row.parents.count)).map { parent in
                let start = Int(row.parents.start) + parent * hashLength
                return hex(buffer[start..<start + hashLength])
            }
            window.commits.append(Commit(
                hash: hash, parents: parents, authorName: text(buffer, row.author_name),
                authorEmail: text(buffer, row.author_email),
                authorDate: Date(timeIntervalSince1970: TimeInterval(row.author_time)),
                committerDate: Date(timeIntervalSince1970: TimeInterval(row.committer_time)),
                subject: text(buffer, row.subject), body: ""))
            window.rows.append(Row(
                node: .commit(hash: hash, isMerge: parents.count > 1), lane: Int(row.lane), color: Int(row.color),
                top: segments(buffer, row.top), bottom: segments(buffer, row.bottom), width: Int(row.width)))
        }
        return window
    }
}

private func text(_ buffer: UnsafeRawBufferPointer, _ range: hc_range) -> String {
    let start = Int(range.start)
    return String(decoding: UnsafeRawBufferPointer(rebasing: buffer[start..<start + Int(range.count)]), as: UTF8.self)
}

private func hex(_ bytes: Slice<UnsafeRawBufferPointer>) -> String {
    func digit(_ half: UInt8) -> UInt8 { half < 10 ? 0x30 + half : 0x57 + half }
    return String(unsafeUninitializedCapacity: bytes.count * 2) { out in
        var at = 0
        for byte in bytes {
            out[at] = digit(byte >> 4)
            out[at + 1] = digit(byte & 15)
            at += 2
        }
        return at
    }
}

private func segments(_ buffer: UnsafeRawBufferPointer, _ range: hc_range) -> [GraphSegment] {
    (0..<Int(range.count)).map { at in
        let segment = buffer.loadUnaligned(
            fromByteOffset: Int(range.start) + at * MemoryLayout<hc_log_segment>.stride, as: hc_log_segment.self)
        let shape: GraphSegment.Shape = switch Int32(segment.shape) {
        case HC_SEGMENT_BEND_IN: .bendIn
        case HC_SEGMENT_BEND_OUT: .bendOut
        default: .straight
        }
        return GraphSegment(
            shape: shape, from: Int(segment.from), to: Int(segment.to), color: Int(segment.color),
            isDashed: segment.dashed != 0, owner: segment.owner)
    }
}

// MARK: - S2 and S3

func s2(_ side: Side, repo: String) async throws -> Metrics {
    let git = try await Git(repo: repo)
    try git.warmUp()
    switch side {
    case .native:
        let start = now()
        let log = try await nativeLog(git)
        let total = ms(since: start)
        let peak = try peakMB(), cpu = cpuTimes()
        return cpu.merging([
            "rows": log.rows.count, "total_ms": total, "peak_mb": peak, "rows_hash": try log.proof(),
        ]) { $1 }
    case .rust:
        var complete: LogVersion?
        var timings: LogTimings?
        var total = 0.0, final = 0.0, peak = 0.0
        let start = now()
        for try await event in try storeLog(git) {
            switch event {
            case .version(let version) where version.complete:
                total = ms(since: start)
                peak = try peakMB()
                complete = version
            case .version: break
            case .done(let done):
                final = ms(since: start)
                timings = done
            }
        }
        let cpu = cpuTimes()
        guard let complete, let timings else { throw HarnessError("no complete log") }
        var proof = Proof()
        let reader = WindowReader()
        var rows = 0
        while rows < complete.total {
            let window = try reader.read(complete, first: rows, count: 4096)
            guard !window.rows.isEmpty else { throw HarnessError("the rows end at \(rows)") }
            for (commit, row) in zip(window.commits, window.rows) { proof.add(commit, row) }
            rows += window.rows.count
        }
        return cpu.merging([
            "rows": rows, "total_ms": total, "final_ms": final, "peak_mb": peak,
            "index_ms": Double(timings.indexUS) / 1000, "layout_ms": Double(timings.layoutUS) / 1000,
            "rows_hash": proof.hex(),
        ]) { $1 }
    }
}

// MARK: - S4

/// SplitMix64: the same offsets in every run.
private struct Random: RandomNumberGenerator {
    var state: UInt64 = 20_261_224

    mutating func next() -> UInt64 {
        state &+= 0x9E37_79B9_7F4A_7C15
        var value = state
        value = (value ^ (value >> 30)) &* 0xBF58_476D_1CE4_E5B9
        value = (value ^ (value >> 27)) &* 0x94D0_49BB_1331_11EB
        return value ^ (value >> 31)
    }
}

/// `count` reads of `size` rows. `isOver` is asked behind each read, which then does not count, nor does any later one.
private func readWindows(
    _ version: LogVersion, count: Int, size: Int, until isOver: () -> Bool = { false }
) throws -> Metrics {
    var random = Random()
    let offsets = (0..<count).map { _ in Int.random(in: 0...max(0, version.total - size), using: &random) }
    var times: [UInt64] = []
    times.reserveCapacity(count)
    var smallest = Int.max
    let reader = WindowReader()
    for offset in offsets {
        let start = now()
        let window = try reader.read(version, first: offset, count: size)
        let time = now() - start
        if isOver() { break }
        times.append(time)
        smallest = min(smallest, window.rows.count, window.commits.count)
    }
    guard !times.isEmpty else { return ["reads": 0, "window_rows": 0, "p95_ms": 0.0] }
    return [
        "reads": times.count, "window_rows": smallest, "p95_ms": Double(try p95(times)) / 1e6,
        "median_ms": Double(times.sorted()[times.count / 2]) / 1e6, "max_ms": Double(times.max() ?? 0) / 1e6,
    ]
}

/// One proof for each of the first `count` rows.
private func rowProofs(_ version: LogVersion, _ count: Int) throws -> [String] {
    let window = try WindowReader().read(version, first: 0, count: count)
    return zip(window.commits, window.rows).map { commit, row in
        var proof = Proof()
        proof.add(commit, row)
        return proof.hex()
    }
}

final class Flag: Sendable {
    let isSet = Atomic(false)
}

func s4(mode: String, repo: String, count: Int, size: Int) async throws -> Metrics {
    let git = try await Git(repo: repo)
    let isFinishedMode = mode == "finished"
    // Set on the core's thread, because this task is busy reading then.
    let hasCompleted = Flag()
    var first: (version: LogVersion, proofs: [String])?
    var complete: LogVersion?
    var metrics: Metrics = [:]
    let events = try storeLog(git) { if $0.complete { hasCompleted.isSet.store(true, ordering: .releasing) } }
    for try await event in events {
        guard case .version(let version) = event else { continue }
        if version.complete {
            complete = version
        } else if !isFinishedMode {
            first = (version, try rowProofs(version, version.total))
            metrics = try readWindows(version, count: count, size: size) {
                hasCompleted.isSet.load(ordering: .acquiring)
            }
        }
    }
    guard let complete else { throw HarnessError("no complete log") }
    if isFinishedMode { return try readWindows(complete, count: count, size: size) }
    guard let first else { throw HarnessError("the log came without a first page") }
    let rows = first.proofs.count
    let again = try [first.version, complete].map { try rowProofs($0, rows) }
    guard rows > 0, again.allSatisfy({ $0.count == rows }) else { throw HarnessError("the first page lost rows") }
    metrics["first_page_changes"] = (0..<rows).count { at in again.contains { $0[at] != first.proofs[at] } }
    metrics["first_page_rows"] = rows
    return metrics
}

// MARK: - S9

/// `LogReader.pages` with the core's commits: a task of its own turns each packed batch into values.
private func recordPages(_ git: Git) throws -> AsyncThrowingStream<[Commit], any Error> {
    let request = try CoreMessage("log.commits", LogRequest(git: git.command([])))
    let batches = Core.stream(request, of: Data.self) { view, stream in stream.yield(Data(view.bytes)) }
    let (stream, continuation) = AsyncThrowingStream.makeStream(of: [Commit].self)
    let task = Task {
        do {
            for try await batch in batches {
                // Pages of the size `LogReader.pages` promises.
                let commits = batch.withUnsafeBytes(unpackCommits)
                for start in stride(from: 0, to: commits.count, by: LogReader.defaultPageSize) {
                    continuation.yield(Array(commits[start..<min(start + LogReader.defaultPageSize, commits.count)]))
                }
            }
            try Task.checkCancellation()
            continuation.finish()
        } catch {
            continuation.finish(throwing: error)
        }
    }
    continuation.onTermination = { _ in task.cancel() }
    return stream
}

/// The `commits` layout of core/spike/rust/src/lib.rs.
private func unpackCommits(_ bytes: UnsafeRawBufferPointer) -> [Commit] {
    func number(_ at: Int) -> Int { Int(bytes.loadUnaligned(fromByteOffset: at, as: UInt32.self)) }
    func time(_ at: Int) -> Date {
        Date(timeIntervalSince1970: TimeInterval(bytes.loadUnaligned(fromByteOffset: at, as: Int64.self)))
    }
    func string(_ start: Int, _ count: Int) -> String {
        String(decoding: UnsafeRawBufferPointer(rebasing: bytes[start..<start + count]), as: UTF8.self)
    }
    func string(_ range: Int) -> String { string(number(range), number(range + 4)) }

    let count = number(0), hashLength = number(8)
    let names = (0..<number(4)).map { string(16 + count * 64 + $0 * 8) }
    return (0..<count).map { index in
        let at = 16 + index * 64
        let parents = number(at + 24)
        return Commit(
            hash: string(at + 16), parents: (0..<number(at + 28)).map { string(parents + $0 * hashLength, hashLength) },
            authorName: names[number(at + 48)], authorEmail: names[number(at + 52)], authorDate: time(at),
            committerDate: time(at + 8), subject: string(at + 32), body: string(at + 40),
            committerName: names[number(at + 56)], committerEmail: names[number(at + 60)])
    }
}

/// `GraphLayout` with the core behind it.
private struct CoreLayout {
    private struct New: Encodable { let coloring: String }
    private struct Append: Encodable {
        let handle: UInt64
        let hashLength: Int
        enum CodingKeys: String, CodingKey { case handle, hashLength = "hash_len" }
    }

    let handle: CoreHandle

    init() throws {
        struct Reply: Decodable { let handle: UInt64 }
        let reply = try Core.call(CoreMessage("graph.new", New(coloring: "branch"))) { try $0.decode(Reply.self) }
        handle = CoreHandle(reply.handle)
    }

    func append(_ commits: [Commit]) throws -> [Row] {
        guard let hashLength = commits.first?.hash.utf8.count else { return [] }
        var bytes: [UInt8] = []
        bytes.reserveCapacity(commits.count * (4 + 2 * hashLength))
        for commit in commits {
            withUnsafeBytes(of: UInt32(commit.parents.count).littleEndian) { bytes.append(contentsOf: $0) }
            bytes.append(contentsOf: commit.hash.utf8)
            for parent in commit.parents { bytes.append(contentsOf: parent.utf8) }
        }
        let request = try CoreMessage("graph.append", Append(handle: handle.raw, hashLength: hashLength))
        return try request.json.withUnsafeBytes { json in
            try bytes.withUnsafeBytes { bytes in
                try Core.call(json: json, bytes: bytes) { try Self.rows($0.bytes, of: commits) }
            }
        }
    }

    /// The `rows` layout of core/spike/rust/src/lib.rs.
    private static func rows(_ bytes: UnsafeRawBufferPointer, of commits: [Commit]) throws -> [Row] {
        func number(_ at: Int) -> Int { Int(bytes.loadUnaligned(fromByteOffset: at, as: UInt32.self)) }
        guard number(0) == commits.count else { throw HarnessError("\(number(0)) rows for \(commits.count) commits") }
        // Equal halves have the same range, and share one array as in `GraphLayout`.
        var last = (start: -1, count: 0, half: [GraphSegment]())
        func half(_ at: Int) -> [GraphSegment] {
            let start = number(at), count = number(at + 4)
            if start != last.start || count != last.count {
                last = (start, count, segments(bytes, hc_range(start: UInt32(start), count: UInt32(count))))
            }
            return last.half
        }
        return commits.enumerated().map { index, commit in
            let at = 8 + index * 32
            return Row(
                node: .commit(hash: commit.hash, isMerge: commit.isMerge), lane: number(at), color: number(at + 8),
                top: half(at + 16), bottom: half(at + 24), width: number(at + 4))
        }
    }
}

func s9(_ side: Side, repo: String) async throws -> Metrics {
    let git = try await Git(repo: repo)
    try git.warmUp()
    func metrics(_ log: LoadedLog<some LaidOutRow>, total: Double) throws -> Metrics {
        // commits_hash also covers the fields a graph row does not show: committer and body.
        try cpuTimes().merging([
            "rows": log.rows.count, "total_ms": total, "rows_hash": log.proof(),
            "commits_hash": Proof.commits(log.commits),
        ]) { $1 }
    }
    let start = now()
    switch side {
    case .native:
        let log = try await nativeLog(git)
        return try metrics(log, total: ms(since: start))
    case .rust:
        let layout = try CoreLayout()
        let log = try await readLog(recordPages(git)) { try layout.append($0) }
        return try metrics(log, total: ms(since: start))
    }
}

// MARK: - S10

/// `GitRunner.Line`, which has no public initializer: the same fields, so that a stream of them costs the same.
private struct Line: Sendable {
    let source: GitRunner.Line.Source
    let text: String
    var truncated = false
}

/// Cuts git's output into its NUL-ended records. A record can be spread over any number of chunks.
private struct RecordCutter {
    private var pending: [UInt8] = []

    mutating func cut(_ chunk: UnsafeRawBufferPointer, _ emit: (String) -> Void) {
        var rest = chunk[...]
        while let base = UnsafeRawBufferPointer(rebasing: rest).baseAddress, let found = memchr(base, 0, rest.count) {
            let end = rest.startIndex + (UnsafeRawPointer(found) - base)
            let record = UnsafeRawBufferPointer(rebasing: rest[..<end])
            if pending.isEmpty {
                emit(String(decoding: record, as: UTF8.self))
            } else {
                pending.append(contentsOf: record)
                flush(emit)
            }
            rest = rest[(end + 1)...]
        }
        pending.append(contentsOf: rest)
    }

    /// The last record, when git ended without its NUL.
    mutating func flush(_ emit: (String) -> Void) {
        if !pending.isEmpty { emit(String(decoding: pending, as: UTF8.self)) }
        pending.removeAll(keepingCapacity: true)
    }
}

/// `GitRunner.stream` with the core behind it. Git's stderr lines are left out: nobody reads them here.
private func coreLines(_ command: GitCommand) throws -> AsyncThrowingStream<Line, any Error> {
    struct Item: Decodable { let stdout: [Int]? }
    // The items come one at a time, so this lock is never waited for, and it is not held while the stream gets a line.
    let cutter = Mutex(RecordCutter())
    let change: @Sendable ((inout RecordCutter) -> Void) -> Void = { body in
        var taken = cutter.withLock { cutter in
            defer { cutter = RecordCutter() }
            return cutter
        }
        body(&taken)
        cutter.withLock { [taken] in $0 = taken }
    }
    return Core.stream(try CoreMessage("git.stream", command)) { view, stream in
        guard let span = try view.decode(Item.self).stdout else { return }
        let chunk = UnsafeRawBufferPointer(rebasing: view.bytes[span[0]..<span[0] + span[1]])
        change { $0.cut(chunk) { stream.yield(Line(source: .stdout, text: $0)) } }
    } onDone: { _, stream in
        change { $0.flush { stream.yield(Line(source: .stdout, text: $0)) } }
    }
}

func s10(_ side: Side, repo: String) async throws -> Metrics {
    let git = try await Git(repo: repo)
    try git.warmUp()
    let arguments = LogReader.arguments(hidden: [], solo: [], order: .date)
    var commits: [Commit] = []
    var names: [Substring: String] = [:]
    let start = now()
    switch side {
    case .native:
        let lines = await git.runner.stream(arguments, cwd: git.cwd, env: git.environment, delimiter: 0)
        for try await line in lines where line.source == .stdout {
            guard let commit = LogParser.parse(Substring(line.text), names: &names) else { continue }
            commits.append(commit)
        }
    case .rust:
        for try await line in try coreLines(git.command(arguments)) where line.source == .stdout {
            guard let commit = LogParser.parse(Substring(line.text), names: &names) else { continue }
            commits.append(commit)
        }
    }
    let total = ms(since: start), cpu = cpuTimes()
    return cpu.merging(["lines": commits.count, "total_ms": total, "result_hash": Proof.commits(commits)]) { $1 }
}
