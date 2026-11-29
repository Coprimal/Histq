// The commits of the log HEAD reaches, one bit each, so a Shift click on the checked-out branch keeps its commits
// without walking the log. One pass over the log from HEAD down, O(n).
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
    /// nothing. A cancelled task gets a partial result early.
    public init(commits: [Commit], index: [String: Int], head: String?) {
        count = commits.count
        words = [UInt64](repeating: 0, count: (commits.count + 63) >> 6)
        guard let head, let start = index[head], start >= 0, start < count else { return }
        words[start >> 6] |= 1 << UInt64(start & 63)
        var position = start
        var steps = 0
        while position < count {
            // Only a reached commit reaches its parents, which come after it: a word with no bit left from here has
            // none to come.
            let rest = words[position >> 6] >> UInt64(position & 63)
            guard rest != 0 else {
                position = (position | 63) + 1
                continue
            }
            position += rest.trailingZeroBitCount
            steps += 1
            if steps & 0xFFFF == 0, Task.isCancelled { return }
            for parent in commits[position].parents {
                guard let at = index[parent], at > position, at < count else { continue }
                words[at >> 6] |= 1 << UInt64(at & 63)
            }
            position += 1
        }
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
