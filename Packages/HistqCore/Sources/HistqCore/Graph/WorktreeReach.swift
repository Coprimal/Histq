// Tells which worktrees' HEADs reach each commit of the log, so the graph can fade every worktree's commits but the
// selected one's, from where they fork off its history. The pass over the log is in the Rust core
// (core/histq-core/src/graph/reach.rs).
import Foundation

public enum WorktreeReach {
    /// The most worktrees told apart (one bit each); later ones are left out.
    public static let maxTips = 64

    /// `masks[i]` has bit `k` set when `commits[i]` is reachable from `tips[k]`; 0 for a commit no tip reaches.
    /// `commits` is in log order (children first, in either `LogReader.Order`); `index` is each hash's position in
    /// `commits`. A tip outside the log reaches nothing. A cancelled task gets a partial result early (zeros).
    public static func masks(commits: [Commit], index: [String: Int], tips: [String?]) -> [UInt64] {
        guard var history = try? PackedHistory(commits, index: index, check: Task.checkCancellation) else {
            return [UInt64](repeating: 0, count: commits.count)
        }
        for tip in tips.prefix(maxTips) { history.add(tip.flatMap { index[$0] }) }
        return history.ask("graph.worktree_masks") { $0.numbers() }
    }

    /// The same in a log the core holds.
    public static func masks(log: LogStore, tips: [String?]) -> [UInt64] {
        struct Request: Encodable {
            let handle: UInt64
            let tips: [String?]
        }
        guard !Task.isCancelled else { return [UInt64](repeating: 0, count: log.count) }
        let tips = tips.prefix(maxTips).map(LogStore.hash)
        return log.ask("graph.worktree_masks", { Request(handle: $0, tips: tips) }) { $0.numbers() } ?? []
    }
}
