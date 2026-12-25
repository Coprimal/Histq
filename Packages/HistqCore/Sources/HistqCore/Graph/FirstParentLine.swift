// HEAD and its first parents in the loaded log, walked through the log's index only as deep as a question needs: where
// an interactive rebase can start (down to the first merge) and what a squash folds. In Swift on purpose: it reads a
// few rows of the caller's array, and the Rust core would first need a copy of the log. The one for a log the core
// holds is there (`graph.first_parents`).
import Foundation

public struct FirstParentLine: Sendable {
    /// Where a commit of the log lies from HEAD's first-parent line.
    public enum Place: Equatable, Sendable {
        /// On the line before its first merge: `n` first parents below HEAD (HEAD is 0).
        case line(Int)
        /// On the line, at its first merge or below it.
        case pastMerge
        /// Not on the line: another branch, merged in through a second parent, or not in the log.
        case off
    }

    public let head: String
    /// The `commits` positions of HEAD and the first parents walked so far, increasing (the log lists every commit
    /// above its parents).
    private var chain: [Int] = []
    /// `chain`'s position of the first merge; nil while none was walked.
    private var firstMerge: Int?
    /// The first parent to walk next; nil once the line ended (a root commit, a parent not in the log).
    private var next: String?

    public init(head: String) {
        self.head = head
        next = head
    }

    /// Walks on until the line reaches or passes `commits[index]`, or ends; with `toMerge`, stops at the first merge.
    /// `commitIndex` is each hash's position in `commits` (log order, children first).
    public mutating func walk(past index: Int, toMerge: Bool = false, commits: [Commit], commitIndex: [String: Int]) {
        while let hash = next, (chain.last ?? -1) < index, !(toMerge && firstMerge != nil) {
            guard let at = commitIndex[hash], commits.indices.contains(at), commits[at].hash == hash,
                  at > chain.last ?? -1
            else { next = nil; break }
            if firstMerge == nil, commits[at].isMerge { firstMerge = chain.count }
            chain.append(at)
            next = commits[at].parents.first
        }
    }

    /// Where `commits[index]` lies, once `walk(past: index)` ran without `toMerge`.
    public func place(of index: Int) -> Place {
        // `chain` is increasing: a binary search, so a large selection stays cheap on a long line.
        var low = 0
        var high = chain.count
        while low < high {
            let mid = (low + high) / 2
            if chain[mid] < index { low = mid + 1 } else { high = mid }
        }
        guard low < chain.count, chain[low] == index else { return .off }
        return low < firstMerge ?? chain.count ? .line(low) : .pastMerge
    }

    /// `commits[index]`'s position on the line before its first merge (HEAD is 0); nil when it is not there. Needs
    /// `walk(past: index, toMerge: true)` first.
    public func linePosition(of index: Int) -> Int? {
        if case .line(let position) = place(of: index) { position } else { nil }
    }
}
