// Lays out the commit graph as a streaming fold over `LogReader` pages, in the Rust core
// (core/histq-core/src/graph/mod.rs): lanes are slots waiting for a parent hash, so each row needs only the open
// lanes, never the rows above it, and a page can be laid out as soon as git delivers it. Free slots are reused, which
// keeps the width bounded by the number of branches open at that point of the history.
import Foundation
internal import HistqCoreFFI

/// One line piece in one half of a row. A top segment runs from the row's top edge at lane `from` to the
/// row's center at lane `to`; a bottom segment from the center at lane `from` to the bottom edge at lane
/// `to`. Lanes never shift, so only the lines that meet the node bend.
public struct GraphSegment: Sendable, Hashable {
    public enum Shape: Sendable, Hashable {
        /// Stays in its lane (`from == to`): a lane passing by, or the node's own lane.
        case straight
        /// Top half only: a child's line coming down lane `from` and bending into the node (`to`).
        case bendIn
        /// Bottom half only: a line leaving the node (`from`) and bending out to lane `to`, towards a
        /// merge's other parent.
        case bendOut
    }

    public let shape: Shape
    public let from: Int
    public let to: Int
    /// Index into the lane palette, `0..<GraphLayout.Coloring.colorCount`, or `GraphLayout.stashColor`.
    public let color: Int
    /// The line between a synthetic row (WIP, stash) and its base commit.
    public let isDashed: Bool
    /// The commit the line leaves from, by its index among every commit the layout was fed (the child of the edge it
    /// draws); -1 for a synthetic row's line. A merge's line that joins a lane already waiting for the same parent
    /// keeps that lane's owner below the join.
    public let owner: Int32

    public init(shape: Shape, from: Int, to: Int, color: Int, isDashed: Bool, owner: Int32 = -1) {
        self.shape = shape
        self.from = from
        self.to = to
        self.color = color
        self.isDashed = isDashed
        self.owner = owner
    }
}

/// A row that is not a commit of the log: the working tree changes, a stash, or another worktree's
/// changes. It is drawn on a lane that leads to its base commit's node.
public struct GraphSyntheticRow: Sendable, Hashable {
    public enum Kind: Sendable, Hashable {
        case wip
        case stash
        case worktreeWIP
    }

    public let kind: Kind
    /// Identifies the row for the app, e.g. the stash hash or the worktree path.
    public let id: String
    /// The commit the row hangs from (HEAD, the stash's base, the worktree's HEAD); nil in an unborn repo.
    public let base: String?

    public init(kind: Kind, id: String, base: String?) {
        self.kind = kind
        self.id = id
        self.base = base
    }
}

/// One laid-out row: where its node sits, its color, and the line pieces of both halves.
public struct GraphRow: Sendable, Hashable {
    public enum Node: Sendable, Hashable {
        case commit(hash: String, isMerge: Bool)
        case synthetic(GraphSyntheticRow)
    }

    public let node: Node
    /// The node's lane (column index, 0 = leftmost).
    public let lane: Int
    /// The node's palette index (also the row band and badge line color).
    public let color: Int
    /// Segments from the top edge to the center, ordered by `from`.
    public let top: [GraphSegment]
    /// Segments from the center to the bottom edge: lanes passing by and the node's own lane (straight),
    /// then the node's lines to a merge's other parents (bendOut).
    public let bottom: [GraphSegment]
    /// Number of lanes this row draws in (highest lane used + 1).
    public let width: Int
}

/// A synthetic row laid out just above its base commit (`GraphLayout.hang`).
public struct GraphHungRow: Sendable, Hashable {
    /// The index of the base commit among every commit the layout was fed: the row sits right above it.
    public let above: Int
    public let synthetic: GraphSyntheticRow
    public let row: GraphRow
}

/// The resumable layout state. Feed the synthetic rows that sit at the top first, hang the ones that sit
/// above their base commit, then feed every `LogReader` page in order; each call returns the rows for what
/// it was given, and hung rows land in `hung` as their base comes. The state is a value: a copy can be kept
/// and resumed later.
///
/// A parent that never gets a row (shallow or partial history, a record the parser dropped, a synthetic
/// row fed after its base) keeps its lane open to the end; a duplicate hash is laid out as a new tip.
public struct GraphLayout: Sendable {
    /// How lanes get their palette index.
    public enum Coloring: Sendable {
        /// Each new line takes the next of 8 colors in turn and keeps it to its end, whatever its column.
        case branch
        /// A line takes its column's color, `lane % 10`, so side-by-side lanes step through the palette in order.
        case column

        /// The palette size the indices cycle through.
        public var colorCount: Int {
            switch self {
            case .branch: 8
            case .column: 10
            }
        }

        /// Its name in histq_core.h.
        var name: String {
            switch self {
            case .branch: "branch"
            case .column: "column"
            }
        }
    }

    /// The color of a stash row, another worktree's WIP row, and their lines to their base: outside every lane
    /// palette (the app draws it grey), so such a row never takes a branch's color, and the commit it hangs from never
    /// takes the row's.
    public static let stashColor = 10

    /// The core's layout, which every copy of this value shares until one of them changes (`makeUnique`).
    private var graph: CoreHandle
    /// Hung rows whose base has not come yet, in the order they were hung.
    public private(set) var waiting: [GraphSyntheticRow] = []
    /// The hung rows laid out so far, top first.
    public private(set) var hung: [GraphHungRow] = []
    /// Every row hung so far: the core numbers them in this order.
    private var allHung: [GraphSyntheticRow] = []
    /// Commits laid out so far.
    private var placed = 0
    /// The last row's bottom half, which equal halves of the next row reuse (one shared buffer).
    private var lastBottom: [GraphSegment] = []

    /// The commits of one call: the core's reply is then small, however long the log.
    private static let pageSize = 4096

    /// `pinned` are the tips of the pinned branches, in pin order: each tip and its first-parent chain take
    /// the lane of its index, and every other line goes right of them. A tip that never comes leaves its
    /// lane empty.
    public init(pinned: [String] = [], coloring: Coloring = .branch) {
        struct Request: Encodable {
            let coloring: String
            let pinned: [String]
        }
        graph = Self.newGraph("graph.new", Request(coloring: coloring.name, pinned: pinned))
    }

    private struct NewGraph: Decodable { let handle: UInt64 }

    private static func newGraph(_ name: String, _ request: some Encodable) -> CoreHandle {
        RustCore.must {
            try RustCore.call(CoreMessage(name, request)) { try CoreHandle($0.decode(NewGraph.self).handle) }
        }
    }

    /// Called before every change. Copies on other threads are safe: what more than one value refers to is only cloned,
    /// never changed, and nothing else can come to refer to what only this value does.
    private mutating func makeUnique() {
        if !isKnownUniquelyReferenced(&graph) { graph = Self.newGraph("graph.clone", ["handle": graph.id]) }
    }

    /// Lays out synthetic rows, each on a new lane that leads down to its base commit.
    public mutating func append(_ synthetic: [GraphSyntheticRow]) -> [GraphRow] {
        makeUnique()
        return RustCore.must {
            try RustCore.call(CoreMessage("graph.append_synthetic", SyntheticRows(graph, synthetic))) { reply in
                read(reply) { .synthetic(synthetic[$0]) }
            }
        }
    }

    /// Hangs synthetic rows above their base commit: each is laid out (into `hung`) right before that commit's
    /// row, in the order given. A row without a base, or whose base never comes, stays in `waiting`.
    public mutating func hang(_ synthetic: [GraphSyntheticRow]) {
        makeUnique()
        RustCore.must { try RustCore.call(CoreMessage("graph.hang", SyntheticRows(graph, synthetic))) { _ in } }
        waiting += synthetic
        allHung += synthetic
    }

    /// Lays out one page of commits (children before parents, in either `LogReader.Order`).
    public mutating func append(_ commits: [Commit]) -> [GraphRow] {
        makeUnique()
        var rows: [GraphRow] = []
        rows.reserveCapacity(commits.count)
        let request = RustCore.must { try CoreMessage("graph.append", ["handle": graph.id]).json }
        var ids = PackedIDs()
        for start in stride(from: 0, to: commits.count, by: Self.pageSize) {
            let page = commits[start..<min(start + Self.pageSize, commits.count)]
            ids.removeAll()
            ids.add(page)
            rows += RustCore.must {
                try ids.bytes.withUnsafeBytes {
                    try RustCore.call(request, $0) { reply in
                        read(reply) {
                            let commit = page[start + $0]
                            return .commit(hash: commit.hash, isMerge: commit.isMerge)
                        }
                    }
                }
            }
            placed += page.count
        }
        return rows
    }

    /// Reads `ROWS` of histq_core.h, whose row `i` has the node `node(i)`, and moves the hung rows from `waiting` to
    /// `hung`.
    private mutating func read(_ reply: CoreView, node: (Int) -> GraphRow.Node) -> [GraphRow] {
        let (headerSize, rowSize, placedSize) = (16, 32, 48)
        let count = reply.u32(at: 0)
        var halves = Halves(reply: reply, last: lastBottom)
        // A hung row stands right above its base, so its halves are read (and shared) in that place.
        var hungAt = headerSize + count * rowSize
        let hungEnd = hungAt + reply.u32(at: 4) * placedSize
        var bases: Set<String> = []
        let rows = (0..<count).map { at in
            while hungAt < hungEnd, reply.u32(at: hungAt + 8) == placed + at {
                let synthetic = allHung[reply.u32(at: hungAt + 4)]
                let row = halves.row(at: hungAt + 16, .synthetic(synthetic))
                hung.append(GraphHungRow(above: placed + at, synthetic: synthetic, row: row))
                if let base = synthetic.base { bases.insert(base) }
                hungAt += placedSize
            }
            return halves.row(at: headerSize + at * rowSize, node(at))
        }
        // All that wait for a commit are laid out with it.
        if !bases.isEmpty { waiting.removeAll { $0.base.map(bases.contains) ?? false } }
        lastBottom = halves.last
        return rows
    }

    /// Makes one array for halves that are the same range of the reply.
    struct Halves {
        let reply: CoreView
        /// The half read last, and where it starts; nil for that of an earlier reply.
        private(set) var last: [GraphSegment]
        private var start: Int?

        init(reply: CoreView, last: [GraphSegment] = []) {
            self.reply = reply
            self.last = last
        }

        /// The `ROW` of histq_core.h at `offset`.
        mutating func row(at offset: Int, _ node: GraphRow.Node) -> GraphRow {
            let top = half(start: reply.u32(at: offset + 16), count: reply.u32(at: offset + 20))
            let bottom = half(start: reply.u32(at: offset + 24), count: reply.u32(at: offset + 28))
            return GraphRow(
                node: node, lane: reply.u32(at: offset), color: reply.u32(at: offset + 8), top: top, bottom: bottom,
                width: reply.u32(at: offset + 4))
        }

        /// The `count` segments from the offset `start` on.
        mutating func half(start: Int, count: Int) -> [GraphSegment] {
            if self.start == start, last.count == count { return last }
            let segments = (0..<count).map { segment(at: start + $0 * MemoryLayout<hc_log_segment>.stride) }
            // The core cannot tell that a reply goes on with the half the one before ended with.
            if self.start != nil || segments != last { last = segments }
            self.start = start
            return last
        }

        private func segment(at offset: Int) -> GraphSegment {
            let segment = reply.load(at: offset, as: hc_log_segment.self)
            let shape: GraphSegment.Shape = switch Int32(segment.shape) {
            case HC_SEGMENT_STRAIGHT: .straight
            case HC_SEGMENT_BEND_IN: .bendIn
            case HC_SEGMENT_BEND_OUT: .bendOut
            default: preconditionFailure("a line of the unknown shape \(segment.shape)")
            }
            return GraphSegment(
                shape: shape, from: Int(segment.from), to: Int(segment.to), color: Int(segment.color),
                isDashed: segment.dashed != 0, owner: segment.owner)
        }
    }
}

/// The request of a call with synthetic rows.
struct SyntheticRows: Encodable {
    /// `SYNTHETIC` of histq_core.h.
    struct Row: Encodable {
        let kind: String
        let base: String?

        init(_ row: GraphSyntheticRow) {
            kind = switch row.kind {
            case .wip: "wip"
            case .stash: "stash"
            case .worktreeWIP: "worktree_wip"
            }
            base = row.base
        }
    }
    let handle: UInt64
    let rows: [Row]

    init(_ graph: CoreHandle, _ rows: [GraphSyntheticRow]) {
        handle = graph.id
        self.rows = rows.map(Row.init)
    }
}
