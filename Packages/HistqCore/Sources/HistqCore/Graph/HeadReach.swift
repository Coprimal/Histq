// The commits of the log HEAD reaches, one bit each, so a Shift click on the checked-out branch keeps its commits
// without walking the log. The pass over the log is in the Rust core (core/histq-core/src/graph/reach.rs); the bits
// stay here, where the graph reads them row by row: a call for each would cost far more than the read.
import Foundation

public struct HeadReach: Sendable {
    /// The number of commits of the log it was computed for.
    public let count: Int
    /// Bit `i & 63` of `words[i >> 6]` is set when `commits[i]` is reachable from HEAD.
    private var words: [UInt64]

    /// An empty reach (no log).
    public init() {
        count = 0
        words = []
    }

    /// The commits reachable from `head` (through every parent) in `commits`, which is in log order (children first,
    /// in either `LogReader.Order`); `index` is each hash's position in `commits`. A head outside the log reaches
    /// nothing. A cancelled task gets a partial result early (no bits).
    public init(commits: [Commit], index: [String: Int], head: String?) {
        count = commits.count
        words = [UInt64](repeating: 0, count: (commits.count + 63) >> 6)
        guard let head, let start = index[head], commits.indices.contains(start),
              var history = try? PackedHistory(commits, index: index, from: start, check: Task.checkCancellation)
        else { return }
        history.add(start)
        words = history.ask("graph.head_reach") { $0.numbers() }
    }

    /// The same in a log the core holds.
    public init(log: LogStore, head: String?) {
        struct Request: Encodable {
            let handle: UInt64
            let tips: [String]
        }
        count = log.count
        words = [UInt64](repeating: 0, count: (log.count + 63) >> 6)
        guard let head = LogStore.hash(head), !Task.isCancelled else { return }
        words = log.ask("graph.head_reach", { Request(handle: $0, tips: [head]) }) { $0.numbers() } ?? words
    }

    /// Whether HEAD reaches `commits[index]`; false outside the log.
    public func contains(_ index: Int) -> Bool {
        index >= 0 && index < count && words[index >> 6] >> UInt64(index & 63) & 1 != 0
    }

    /// The runs of reached commits within `range`, in order.
    public func runs(in range: Range<Int>) -> [Range<Int>] {
        var runs: [Range<Int>] = []
        let end = min(range.upperBound, count)
        var position = max(range.lowerBound, 0)
        while position < end, let lower = next(true, from: position, before: end) {
            let upper = next(false, from: lower, before: end) ?? end
            runs.append(lower..<upper)
            position = upper
        }
        return runs
    }

    /// The first position at or after `start` and before `end` (≤ `count`) whose bit is `set`.
    private func next(_ set: Bool, from start: Int, before end: Int) -> Int? {
        var word = start >> 6
        var bits = (set ? words[word] : ~words[word]) & (UInt64.max << UInt64(start & 63))
        while bits == 0 {
            word += 1
            guard word << 6 < end else { return nil }
            bits = set ? words[word] : ~words[word]
        }
        let position = word << 6 + bits.trailingZeroBitCount
        return position < end ? position : nil
    }
}
