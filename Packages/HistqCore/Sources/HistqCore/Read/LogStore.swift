// One version of a repository's log with its graph, in the Rust core (core/histq-core/src/log_store.rs). Swift gets only
// the rows it asks for: a window of neighbours at a time (`Windows`), or a list of any size in one call. The questions
// about the whole log (search, reach, authors, catch-up) are answered in the core too.
import Foundation
internal import HistqCoreFFI
import Synchronization

public final class LogStore: Sendable {
    /// What the graph shows besides the commits, and how.
    public struct Layout: Sendable {
        public var coloring: GraphLayout.Coloring
        /// As in `GraphLayout.init`.
        public var pinned: [String]
        /// The rows above all commits: the WIP row.
        public var top: [GraphSyntheticRow]
        /// The rows right above their base: the other worktrees' changes, the stashes.
        public var hung: [GraphSyntheticRow]

        public init(
            coloring: GraphLayout.Coloring = .branch, pinned: [String] = [], top: [GraphSyntheticRow] = [],
            hung: [GraphSyntheticRow] = []
        ) {
            self.coloring = coloring
            self.pinned = pinned
            self.top = top
            self.hung = hung
        }
    }

    /// A log that was never read. It has no version in the core, so it cannot be reloaded or laid out.
    public static let empty = LogStore()

    /// The number of commits.
    public let count: Int
    /// The most lanes a row draws in, those of `syntheticRows` and `hung` included.
    public let lanes: Int
    /// False for the first page of a read.
    public let isComplete: Bool
    /// What it was laid out with.
    public let layout: Layout
    /// The rows above all commits: those of `Layout.top`, then in a complete log the hung ones whose base it does not
    /// have. The node of a row without a line has no `base`.
    public let syntheticRows: [GraphRow]
    /// The rows laid out above their base, top first.
    public let hung: [GraphHungRow]

    /// Nil only for `empty`.
    let handle: CoreHandle?
    private let commitWindows = Windows<Commit>()
    private let rowWindows = Windows<GraphRow>()
    /// The last line `places(of:head:toMerge:)` asked about, which the core walks only once.
    private let line = Mutex<(head: String, handle: CoreHandle)?>(nil)

    private init() {
        (count, lanes, isComplete, layout, syntheticRows, hung) = (0, 0, false, Layout(), [], [])
        handle = nil
    }

    /// `VERSION` of histq_core.h.
    private struct Version: Decodable {
        let handle: UInt64
        let count: Int
        let lanes: Int
        let complete: Bool
    }

    private init(_ version: Version, _ layout: Layout) {
        let handle = CoreHandle(version.handle)
        self.handle = handle
        self.layout = layout
        (count, lanes, isComplete) = (version.count, version.lanes, version.complete)
        (syntheticRows, hung) = RustCore.must {
            try RustCore.call(CoreMessage("log.synthetic", ["handle": handle.id])) { Self.placed($0, layout) }
        }
    }

    /// Reads `PLACED` of histq_core.h.
    private static func placed(_ reply: CoreView, _ layout: Layout) -> (top: [GraphRow], hung: [GraphHungRow]) {
        let (headerSize, placedSize) = (16, 48)
        var halves = GraphLayout.Halves(reply: reply)
        var (top, hung): ([GraphRow], [GraphHungRow]) = ([], [])
        for index in 0..<reply.u32(at: 4) {
            let at = headerSize + index * placedSize
            let list = reply.u32(at: at) == 0 ? layout.top : layout.hung
            var synthetic = list[reply.u32(at: at + 4)]
            let row = halves.row(at: at + 16, .synthetic(synthetic))
            guard reply.u32(at: at + 12) != 0 else {
                hung.append(GraphHungRow(above: reply.u32(at: at + 8), synthetic: synthetic, row: row))
                continue
            }
            if !row.bottom.contains(where: { $0.from == row.lane }) {
                synthetic = GraphSyntheticRow(kind: synthetic.kind, id: synthetic.id, base: nil)
            }
            top.append(GraphRow(
                node: .synthetic(synthetic), lane: row.lane, color: row.color, top: row.top, bottom: row.bottom,
                width: row.width))
        }
        return (top, hung)
    }

    // MARK: Reading

    /// Reads the history of the repository at `cwd` and lays it out. `runner`, `env`, `hashes`, `hidden`, `solo` and
    /// `order` are as in `LogReader.pages`. `layout` runs beside git, once; it is cancelled with the read, and its error
    /// is the read's. `firstPage` gets the first commits while git still reads the rest, but not when all are there at
    /// once; this returns only after it has. Throws `GitError`, or `CancellationError` when cancelled.
    ///
    /// A top row whose base is not in the log keeps its line down to the end: `laidOut` takes it away.
    public static func read(
        runner: GitRunner, cwd: URL, env: [String: String], alsoFrom hashes: [String] = [], hidden: [String] = [],
        solo: [String] = [], order: LogReader.Order = .branch, layout: @escaping @Sendable () async throws -> Layout,
        firstPage: @Sendable (LogStore) async -> Void = { _ in }
    ) async throws -> LogStore {
        struct Request: Encodable {
            let git: GitRequest
            let query: LogQuery
        }
        struct Item: Decodable { let version: Version? }
        try Task.checkCancellation()
        let observer = GitRunner.processObserver
        let request = Request(
            git: runner.logRequest(cwd: cwd, env: env, observed: observer != nil),
            query: LogQuery(order: order.rawValue, hidden: hidden, solo: solo, also_from: hashes))
        let answer = LayoutAnswer(layout)
        let versions = RustCore.stream(
            try CoreMessage("log.read", request), of: LogStore.self, mapError: GitError.from, logLayout: answer.message
        ) { item, versions in
            if let version = try item.decode(Item.self).version {
                versions.yield(LogStore(version, answer.layout))
            } else {
                try GitRunner.report(item, to: observer)
            }
        }
        var complete: LogStore?
        for try await version in versions {
            if version.isComplete { complete = version } else { await firstPage(version) }
        }
        try Task.checkCancellation()
        guard let complete else { preconditionFailure("the Rust core read a log without its last version") }
        return complete
    }

    /// The version after this one, from only the commits that are new since; nil when it takes a whole `read`: this one
    /// is not complete or has another `order`, or the new commits cannot be proven to be the whole difference. As
    /// `LogReader.newCommits` says, whose parameters these are: `hidden` must be as in the read, without soloed
    /// branches, and the caller looks for a shallow or grafted repository. By date the new commits are merged in as
    /// `LogReader.mergedByDate` does. `layout` and the errors are as in `read`, but `layout` runs only once the new
    /// commits are read.
    public func reload(
        runner: GitRunner, cwd: URL, env: [String: String], alsoFrom hashes: [String] = [], hidden: [String] = [],
        order: LogReader.Order = .branch, layout: @escaping @Sendable () async throws -> Layout
    ) async throws -> LogStore? {
        struct Request: Encodable {
            let handle: UInt64
            let git: GitRequest
            let query: LogQuery
        }
        struct Reply: Decodable { let version: Version? }
        guard let handle else { return nil }
        let observer = GitRunner.processObserver
        let request = Request(
            handle: handle.id, git: runner.logRequest(cwd: cwd, env: env, observed: observer != nil),
            query: LogQuery(order: order.rawValue, hidden: hidden, solo: [], also_from: hashes))
        let answer = LayoutAnswer(layout)
        do {
            return try await RustCore.value(
                of: CoreMessage("log.reload", request), onItem: { try GitRunner.report($0, to: observer) },
                logLayout: answer.message
            ) { reply in
                try reply.decode(Reply.self).version.map { LogStore($0, answer.layout) }
            }
        } catch {
            throw GitError.from(error)
        }
    }

    /// The same commits with another graph; `empty` stays as it is. A top row whose base a complete log does not have
    /// gets no line.
    public func laidOut(_ layout: Layout) async throws -> LogStore {
        struct Request: Encodable {
            let handle: UInt64
            let layout: LayoutRequest
        }
        struct Reply: Decodable { let version: Version }
        guard let handle else { return self }
        do {
            let request = Request(handle: handle.id, layout: LayoutRequest(layout))
            return try await RustCore.value(of: CoreMessage("log.lay_out", request)) { reply in
                try LogStore(reply.decode(Reply.self).version, layout)
            }
        } catch {
            throw GitError.from(error)
        }
    }

    /// `LAYOUT` of histq_core.h.
    private struct LayoutRequest: Encodable {
        let coloring: String
        let pinned: [String]
        let top: [SyntheticRows.Row]
        let hung: [SyntheticRows.Row]

        init(_ layout: Layout) {
            coloring = layout.coloring.name
            pinned = layout.pinned
            top = layout.top.map(SyntheticRows.Row.init)
            hung = layout.hung.map(SyntheticRows.Row.init)
        }
    }

    /// Keeps what the core was told: its versions name a synthetic row only by its place in those lists.
    private final class LayoutAnswer: Sendable {
        private let make: @Sendable () async throws -> Layout
        private let answer = Mutex<Layout?>(nil)

        init(_ make: @escaping @Sendable () async throws -> Layout) {
            self.make = make
        }

        @Sendable func message() async throws -> CoreMessage {
            let layout = try await make()
            answer.withLock { $0 = layout }
            return try CoreMessage(answer: LayoutRequest(layout))
        }

        /// Only for a version, which comes after the answer.
        var layout: Layout { answer.withLock { $0! } }
    }

    // MARK: Row by row

    // No Sequence and no Collection: a loop over the whole log belongs in the core, so it must not compile here.

    /// The commits, in log order.
    public struct Commits: Sendable {
        fileprivate let log: LogStore
        public var count: Int { log.count }
        public var indices: Range<Int> { 0..<log.count }

        public subscript(index: Int) -> Commit {
            log.element(at: index, in: log.commitWindows) { log.readCommits($0, count: $1) }
        }
    }

    /// The graph rows: `rows[i]` is `commits[i]`'s.
    public struct Rows: Sendable {
        fileprivate let log: LogStore
        public var count: Int { log.count }
        public var indices: Range<Int> { 0..<log.count }

        public subscript(index: Int) -> GraphRow {
            log.element(at: index, in: log.rowWindows) { log.readRows($0, count: $1) }
        }
    }

    /// Each hash's position in `commits`.
    public struct CommitIndex: Sendable {
        fileprivate let log: LogStore

        /// For many hashes use `LogStore.indices(of:)`.
        public subscript(hash: String) -> Int? { log.indices(of: [hash])[0] }
    }

    public var commits: Commits { Commits(log: self) }
    public var rows: Rows { Rows(log: self) }
    public var commitIndex: CommitIndex { CommitIndex(log: self) }

    private func element<Element>(
        at index: Int, in windows: Windows<Element>, load: (_ first: Int, _ count: Int) -> [Element]
    ) -> Element {
        precondition(index >= 0 && index < count, "Index out of range")
        return windows.element(at: index, load: load)
    }

    /// Up to `count` commits from `first` on; `positions` picks some of them, counted from `first`.
    private func readCommits(_ first: Int, count: Int, positions: [Int]? = nil) -> [Commit] {
        struct Request: Encodable {
            let handle: UInt64
            let first: Int
            let count: Int
        }
        return ask("log.commits_at", { Request(handle: $0, first: first, count: count) }) { reply in
            let batch = PackedCommits(reply)
            return positions?.map { batch[$0] } ?? (0..<batch.count).map { batch[$0] }
        } ?? []
    }

    private func readRows(_ first: Int, count: Int) -> [GraphRow] {
        guard let handle else { return [] }
        // Enough for two halves in all lanes, and the texts of most commits.
        let size = count * (2 * lanes * MemoryLayout<hc_log_segment>.stride + 512)
        return RustCore.logRows(handle, first: first, count: count, size: size) { window in
            var halves = GraphLayout.Halves(reply: window)
            return (0..<window.u32(at: 8)).map { index in
                let at = MemoryLayout<hc_log_window>.stride + index * MemoryLayout<hc_log_row>.stride
                let row = window.load(at: at, as: hc_log_row.self)
                let hash = withUnsafeBytes(of: row.hash) { Self.hex($0.prefix(Int(row.hash_len))) }
                return GraphRow(
                    node: .commit(hash: hash, isMerge: row.parents.count > 1), lane: Int(row.lane),
                    color: Int(row.color), top: halves.half(start: Int(row.top.start), count: Int(row.top.count)),
                    bottom: halves.half(start: Int(row.bottom.start), count: Int(row.bottom.count)),
                    width: Int(row.width))
            }
        }
    }

    // MARK: Many rows at once

    /// The hashes of the commits at `range`, in one call to the core.
    public func hashes(in range: Range<Int>) -> [String] {
        struct Request: Encodable {
            struct Rows: Encodable { let first, count: Int }
            let handle: UInt64
            let range: Rows
        }
        precondition(range.lowerBound >= 0 && range.upperBound <= count, "Range out of bounds")
        let rows = Request.Rows(first: range.lowerBound, count: range.count)
        return ask("log.hashes_at", { Request(handle: $0, range: rows) }, Self.hashes) ?? []
    }

    /// The hashes of the commits at `indices` (a list, an `IndexSet`), in its order and in one call to the core.
    public func hashes(at indices: some Sequence<Int>) -> [String] {
        // An array first: the loop over any other sequence takes several times as long.
        let rows = Self.numbers(Array(indices).lazy.map { index in
            precondition(index >= 0 && index < self.count, "Index out of range")
            return Int32(index)
        })
        return ask("log.hashes_at", { ["handle": $0] }, bytes: rows, Self.hashes) ?? []
    }

    private static func hashes(_ reply: CoreView) throws -> [String] {
        struct Reply: Decodable { let hash_len: Int }
        let length = try reply.decode(Reply.self).hash_len
        guard length > 0 else { return [] }
        return stride(from: 0, to: reply.bytes.count, by: length).map { at in
            hex(UnsafeRawBufferPointer(rebasing: reply.bytes[at..<at + length])[...])
        }
    }

    /// The position in `commits` of each of `hashes`, in one call to the core; nil for one that is not in the log.
    public func indices(of hashes: [String]) -> [Int?] {
        struct Request: Encodable {
            let handle: UInt64
            let hash_len: Int
        }
        var found = [Int?](repeating: nil, count: hashes.count)
        // A log has hashes of one length, but the list can hold any text.
        for length in [20, 32] {
            var asked: [Int] = []
            let bytes = [UInt8](unsafeUninitializedCapacity: hashes.count * length) { bytes, count in
                for (place, hash) in hashes.enumerated() where hash.utf8.count == 2 * length {
                    guard Self.writeBytes(of: hash, to: &bytes, at: count) else { continue }
                    count += length
                    asked.append(place)
                }
            }
            guard !asked.isEmpty else { continue }
            _ = ask("log.find_all", { Request(handle: $0, hash_len: length) }, bytes: Data(bytes)) { reply in
                for (place, row) in zip(asked, reply.numbers(of: Int32.self)) where row >= 0 {
                    found[place] = Int(row)
                }
            }
        }
        return found
    }

    /// Whether one of the commits at `indices`, in any order, is a merge.
    public func hasMerge(at indices: [Int]) -> Bool {
        !allRows(at: indices.sorted()) { row, _ in row.parents.count < 2 }
    }

    /// Whether each of the commits at `indices`, which increase, has the next one as its first parent.
    public func isChain(at indices: [Int]) -> Bool {
        // The first parent of the commit before; empty when it has none.
        var parent: [UInt8]?
        return allRows(at: indices) { row, window in
            let length = Int(row.hash_len)
            let isNext = withUnsafeBytes(of: row.hash) { hash in
                parent.map { $0.elementsEqual(hash.prefix(length)) } ?? true
            }
            parent = [UInt8](window.bytes[Int(row.parents.start)...].prefix(row.parents.count > 0 ? length : 0))
            return isNext
        }
    }

    /// Whether `test` holds for each row at `indices`, which increase. It makes no texts, so a long list is quick.
    private func allRows(at indices: [Int], _ test: (_ row: hc_log_row, _ window: CoreView) -> Bool) -> Bool {
        guard let handle else { return true }
        var rest = indices[...]
        while let first = rest.first {
            let near = rest.prefix { $0 < first + 512 }
            let count = near.last! - first + 1
            let holds = RustCore.logRows(handle, first: first, count: count, size: count * 1024) { window in
                near.allSatisfy { index in
                    let at = MemoryLayout<hc_log_window>.stride + (index - first) * MemoryLayout<hc_log_row>.stride
                    return test(window.load(at: at, as: hc_log_row.self), window)
                }
            }
            guard holds else { return false }
            rest = rest.dropFirst(near.count)
        }
        return true
    }

    /// The commits at `indices`, which increase. Not through the windows: a long list would push out what the graph shows.
    func commits(at indices: [Int]) throws -> [Commit] {
        var commits: [Commit] = []
        var rest = indices[...]
        while let first = rest.first {
            try Task.checkCancellation()
            let near = rest.prefix { $0 < first + Windows<Commit>.size }
            commits += readCommits(first, count: near.last! - first + 1, positions: near.map { $0 - first })
            rest = rest.dropFirst(near.count)
        }
        return commits
    }

    private static func hex(_ bytes: Slice<UnsafeRawBufferPointer>) -> String {
        String(unsafeUninitializedCapacity: 2 * bytes.count) { text in
            let digit = { (half: UInt8) in half < 10 ? 0x30 + half : 0x57 + half }
            var end = 0
            for byte in bytes {
                text[end] = digit(byte >> 4)
                text[end + 1] = digit(byte & 15)
                end += 2
            }
            return end
        }
    }

    /// Writes the bytes of `hash`; false for other text than lowercase hex digits.
    private static func writeBytes(of hash: String, to bytes: inout UnsafeMutableBufferPointer<UInt8>, at start: Int)
        -> Bool
    {
        /// Over 15 for what is no digit.
        func half(_ digit: UInt8) -> UInt8 {
            let letter = digit &- 0x57
            return digit < 0x3A ? digit &- 0x30 : letter < 10 ? 0xFF : letter
        }
        var hash = hash
        return hash.withUTF8 { digits in
            var highest: UInt8 = 0
            for place in 0..<digits.count / 2 {
                let (high, low) = (half(digits[2 * place]), half(digits[2 * place + 1]))
                highest = max(highest, high, low)
                bytes[start + place] = high << 4 | low
            }
            return highest < 16
        }
    }

    static func numbers(_ numbers: some Sequence<Int32>) -> Data {
        Array(numbers).withUnsafeBytes { Data($0) }
    }

    // MARK: Authors

    /// A name with an email as the commits have them, byte for byte: who of them are one person is the caller's to say.
    public struct Author: Sendable, Hashable {
        public let name: String
        public let email: String
        /// The number of commits.
        public let count: Int
    }

    /// The authors of all commits, each one once, in the order of their first commit. Throws `CancellationError` when
    /// cancelled.
    public func authors() async throws -> [Author] {
        try await authors(of: nil)
    }

    func authors(of candidates: CatchUp.Candidates?) async throws -> [Author] {
        struct Request: Encodable {
            let handle: UInt64
            let candidates: CandidateRows?
        }
        let rows = candidates.map(CandidateRows.init)
        let authors = try await run(
            "log.authors", { Request(handle: $0, candidates: rows) }, bytes: candidates?.listed ?? Data()
        ) { reply in
            reply.withView { reply in
                let text = { reply.text(at: reply.u32(at: $0), count: reply.u32(at: $0 + 4)) }
                return (0..<reply.u32(at: 0)).map { index in
                    let at = 4 + index * 20
                    return Author(name: text(at), email: text(at + 8), count: reply.u32(at: at + 16))
                }
            }
        }
        return authors ?? []
    }

    /// `result[i]`: `commits[i]` is by one of `authors`, whose `count` does not matter. Throws `CancellationError` when
    /// cancelled.
    public func rows(by authors: [Author]) async throws -> [Bool] {
        struct Request: Encodable {
            let handle: UInt64
            let authors: [Int]
        }
        let names = Self.names(of: authors)
        let rows = try await run(
            "log.rows_by", { Request(handle: $0, authors: [0, names.count]) }, bytes: names
        ) { reply in
            let words: [UInt64] = reply.withView { $0.numbers() }
            return (0..<self.count).map { words[$0 >> 6] >> UInt64($0 & 63) & 1 != 0 }
        }
        return rows ?? []
    }

    /// `AUTHOR_NAMES` of histq_core.h.
    static func names(of authors: [Author]) -> Data {
        var names = PackedIDs()
        for author in authors {
            names.add(author.name)
            names.add(author.email)
        }
        return Data(names.bytes)
    }

    // MARK: Asking the core

    /// HEAD's first parents, see `FirstParentLine.places(of:head:in:toMerge:)`; nil for the `empty` log.
    func firstParents(of head: String) -> CoreHandle? {
        struct Request: Encodable {
            let handle: UInt64
            let head: String
        }
        struct Reply: Decodable { let line: UInt64 }
        if let known = line.withLock({ $0?.head == head ? $0?.handle : nil }) { return known }
        let new = ask("graph.first_parents", { Request(handle: $0, head: head) }) {
            CoreHandle(try $0.decode(Reply.self).line)
        }
        if let new { line.withLock { $0 = (head, new) } }
        return new
    }

    /// Asks about this version, with a request that no log can make fail; nil for the `empty` log.
    func ask<R>(
        _ name: String, _ request: (_ handle: UInt64) -> some Encodable, bytes: Data = Data(),
        _ read: (CoreView) throws -> R
    ) -> R? {
        guard let handle else { return nil }
        return withExtendedLifetime(handle) {
            RustCore.must { try RustCore.call(CoreMessage(name, request(handle.id), bytes: bytes), read) }
        }
    }

    /// `ask` for an op, which a cancel ends with `CancellationError`.
    func run<R>(
        _ name: String, _ request: (_ handle: UInt64) -> some Encodable, bytes: Data = Data(),
        _ read: (CoreMessage) throws -> R
    ) async throws -> R? {
        guard let handle else { return nil }
        defer { withExtendedLifetime(handle) {} }
        return try await RustCore.value(of: CoreMessage(name, request(handle.id), bytes: bytes), read: read)
    }

    /// `text` when it is a hash: the core refuses a request with anything else in its place.
    static func hash(_ text: String?) -> String? {
        text.flatMap { LogParser.isHash($0[...]) ? $0 : nil }
    }
}

/// `CANDIDATES` of histq_core.h. A list is at the start of the byte section.
struct CandidateRows: Encodable {
    var first: Int?
    var rows: [Int]?

    init(_ candidates: CatchUp.Candidates) {
        switch candidates {
        case .first(let count): first = max(count, 0)
        case .rows: rows = [0, candidates.listed.count]
        }
    }
}

/// The windows of a log read last, each with the elements of `size` neighbouring rows. More than one, so work in the
/// background does not push out at once what the graph draws.
private final class Windows<Element: Sendable>: Sendable {
    /// About a screen, so a draw needs two or three, and one is loaded in a small part of a frame.
    static var size: Int { 64 }
    private static var capacity: Int { 16 }

    private struct Window {
        let number: Int
        let elements: [Element]
        var lastUse: Int
    }

    private struct State {
        var windows: [Window] = []
        var uses = 0
    }

    private let state = Mutex(State())

    /// The element of row `index` of the log. `load` runs without the lock, so two threads may load the same window.
    func element(at index: Int, load: (_ first: Int, _ count: Int) -> [Element]) -> Element {
        let (number, place) = index.quotientAndRemainder(dividingBy: Self.size)
        let known: Element? = state.withLock { state in
            guard let at = state.windows.firstIndex(where: { $0.number == number }) else { return nil }
            state.uses += 1
            state.windows[at].lastUse = state.uses
            return state.windows[at].elements[place]
        }
        if let known { return known }
        let elements = load(number * Self.size, Self.size)
        let replaced: Window? = state.withLock { state in
            state.uses += 1
            let window = Window(number: number, elements: elements, lastUse: state.uses)
            let oldest = state.windows.count < Self.capacity
                ? nil : state.windows.indices.min { state.windows[$0].lastUse < state.windows[$1].lastUse }
            guard let at = state.windows.firstIndex(where: { $0.number == number }) ?? oldest else {
                state.windows.append(window)
                return nil
            }
            defer { state.windows[at] = window }
            return state.windows[at]
        }
        // Freed here and not under the lock.
        withExtendedLifetime(replaced) {}
        return elements[place]
    }
}
