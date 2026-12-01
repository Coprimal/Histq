// What a Catch Up sends: from the candidate commits (the rows above a clicked one, or the selected ones), the branches
// that reach them, their authors with counts, and the commits the checked branches and authors keep, newest first and
// capped. Pure and `Sendable`, so the app runs it off the main actor on the `LogSnapshot` and `Refs` captured at the
// click (a log of 100k commits takes one pass up to the oldest candidate).
import Foundation

public enum CatchUp {
    /// The commits a Catch Up summarizes at most: about what fits the context ceiling with numstat lines.
    public static let defaultCap = 400

    /// A local or remote branch tip, as the caller's `Refs` lists it.
    public struct BranchTip: Sendable, Hashable {
        /// The name the sheet shows (`main`, `origin/main`).
        public let name: String
        /// The full ref name (`refs/heads/main`), as `LogFilter.hidden` and `solo` hold them.
        public let refName: String
        /// The tip commit's hash.
        public let hash: String
        /// Whether this is the checked-out branch, which is kept whatever `hidden` and `solo` say.
        public let isHead: Bool

        public init(name: String, refName: String, hash: String, isHead: Bool = false) {
            self.name = name
            self.refName = refName
            self.hash = hash
            self.isHead = isHead
        }

        var isRemote: Bool { refName.hasPrefix("refs/remotes/") }
    }

    /// A candidate author: `key` is the caller's identity (the app's `AvatarStore.identity`), `name` and `email` are
    /// from the newest of their candidate commits.
    public struct Author: Sendable, Hashable {
        public let key: String
        public let name: String
        public let email: String
        public let count: Int
    }

    public struct Selection: Sendable {
        /// The branches that reach at least one candidate: HEAD first, then local, then remote, each by name.
        public let branches: [BranchTip]
        /// Every candidate's author, by count (most first), then name.
        public let authors: [Author]
        /// The newest `cap` commits the filters keep, in graph order (children before parents).
        public let commits: [Commit]
        /// For each of `commits`, the positions in `branches` of the checked branches that contain it, ascending.
        public let legend: [[Int]]
        /// How many commits the filters keep before the cap.
        public let total: Int
    }

    /// Selects from `commits` (graph order, children before parents) at `candidates` (indices into `commits`; any
    /// order, duplicates and out-of-range ones are ignored).
    ///
    /// Tips whose full ref name is in `hidden` are dropped, and when `solo` is not empty only its tips are kept; the
    /// HEAD tip always stays (as the graph does). `checkedBranches` holds full ref names, nil for all: with every
    /// listed branch checked, the candidates no branch reaches (tag-only, detached) count too.
    /// `checkedAuthors` holds author keys, nil for all. `commitIndex` (hash to index, as `LogSnapshot` has it) is
    /// built from `commits` when not given.
    public static func select(
        commits: [Commit], commitIndex: [String: Int]? = nil, candidates: some Sequence<Int>, tips: [BranchTip],
        hidden: Set<String>, solo: [String], checkedBranches: Set<String>?, checkedAuthors: Set<String>?,
        authorKey: (_ email: String, _ name: String) -> String, cap: Int = defaultCap
    ) -> Selection {
        // Candidates as flags in index order: graph order and no duplicates for free.
        var isCandidate: [Bool] = []
        var maxIndex = -1
        for index in candidates where commits.indices.contains(index) {
            if index >= isCandidate.count { isCandidate += Array(repeating: false, count: index + 1 - isCandidate.count) }
            isCandidate[index] = true
            maxIndex = max(maxIndex, index)
        }
        guard maxIndex >= 0 else { return Selection(branches: [], authors: [], commits: [], legend: [], total: 0) }

        let index = commitIndex ?? Dictionary(commits.enumerated().map { ($1.hash, $0) }, uniquingKeysWith: { a, _ in a })
        let soloSet = Set(solo)
        let kept = tips.filter { tip in
            tip.isHead || (!hidden.contains(tip.refName) && (soloSet.isEmpty || soloSet.contains(tip.refName)))
        }

        // One bit per kept tip, in a multi-word bitset per commit (flat, `words` per row) so any number of branches
        // fits. A tip below the oldest candidate reaches none of them (parents always sit below their children).
        let words = max(1, (kept.count + 63) / 64)
        var mask = [UInt64](repeating: 0, count: (maxIndex + 1) * words)
        for (bit, tip) in kept.enumerated() {
            guard let row = index[tip.hash], row <= maxIndex else { continue }
            mask[row * words + bit / 64] |= 1 << UInt64(bit % 64)
        }
        // Every path from a tip to a candidate runs through the candidate's descendants, which come first.
        for row in 0...maxIndex {
            for parent in commits[row].parents {
                guard let p = index[parent], p > row, p <= maxIndex else { continue }
                for w in 0..<words { mask[p * words + w] |= mask[row * words + w] }
            }
        }

        // The branches that reach a candidate, and the candidate authors.
        var reached = [UInt64](repeating: 0, count: words)
        var counts: [String: (name: String, email: String, count: Int)] = [:]
        var keys = [String](repeating: "", count: maxIndex + 1)
        for row in 0...maxIndex where isCandidate[row] {
            for w in 0..<words { reached[w] |= mask[row * words + w] }
            let commit = commits[row]
            let key = authorKey(commit.authorEmail, commit.authorName)
            keys[row] = key
            counts[key, default: (commit.authorName, commit.authorEmail, 0)].count += 1
        }
        let listedBits = kept.indices.filter { reached[$0 / 64] & (1 << UInt64($0 % 64)) != 0 }.sorted {
            let a = kept[$0], b = kept[$1]
            if a.isHead != b.isHead { return a.isHead }
            if a.isRemote != b.isRemote { return !a.isRemote }
            return a.name < b.name
        }
        let branches = listedBits.map { kept[$0] }
        let authors = counts.map { Author(key: $0.key, name: $0.value.name, email: $0.value.email, count: $0.value.count) }
            .sorted { ($1.count, $0.name, $0.key) < ($0.count, $1.name, $1.key) }

        // The checked branches as (bit, legend position), and as a mask for the filter.
        let checked = listedBits.enumerated().filter { checkedBranches?.contains(kept[$0.element].refName) ?? true }
            .map { (bit: $0.element, position: $0.offset) }
        let allChecked = checked.count == listedBits.count
        var checkedMask = [UInt64](repeating: 0, count: words)
        for entry in checked { checkedMask[entry.bit / 64] |= 1 << UInt64(entry.bit % 64) }

        var picked: [Commit] = []
        var legend: [[Int]] = []
        var total = 0
        for row in 0...maxIndex where isCandidate[row] {
            guard checkedAuthors?.contains(keys[row]) ?? true else { continue }
            let base = row * words
            if !allChecked, !(0..<words).contains(where: { mask[base + $0] & checkedMask[$0] != 0 }) {
                continue
            }
            total += 1
            guard picked.count < cap else { continue }
            picked.append(commits[row])
            legend.append(checked.filter { mask[base + $0.bit / 64] & (1 << UInt64($0.bit % 64)) != 0 }
                .map(\.position))
        }
        return Selection(branches: branches, authors: authors, commits: picked, legend: legend, total: total)
    }
}
