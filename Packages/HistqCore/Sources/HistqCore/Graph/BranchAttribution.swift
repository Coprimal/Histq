// Tells which branch each commit of the log is on, for the graph's faded badge on a selected commit that is not a
// branch tip. A heuristic, in two passes over the log (in the Rust core, core/histq-core/src/graph/reach.rs), O(n):
//   1. First-parent walks from the branch tips in priority order: HEAD's branch, the other local branches by name,
//      then the remote branches by name. A walk stops at a commit an earlier walk claimed.
//   2. In log order (children before parents), a commit no walk reached takes the claim of its first claimed child:
//      the commits of a side branch that was merged, then deleted, get the branch it was merged into.
import Foundation

public enum BranchAttribution {
    /// Each commit's branch (a local branch's short name, or a remote branch's `origin/x`), by hash. `commits` is in
    /// log order (children first, in either `LogReader.Order`); `index` is each hash's position in `commits` (built
    /// when nil). Commits no branch reaches (only under a tag or a stash) are left out.
    public static func map(commits: [Commit], refs: Refs, index: [String: Int]? = nil) -> [String: String] {
        let (names, claims) = claims(commits: commits, refs: refs, index: index)
        var result: [String: String] = [:]
        result.reserveCapacity(commits.count)
        for (position, claim) in claims.enumerated() where claim >= 0 {
            result[commits[position].hash] = names[Int(claim)]
        }
        return result
    }

    /// The same as `map`, by position: `claims[i]` is `commits[i]`'s branch, an index into `names` (-1 for none).
    /// Cheaper for a long log than the map by hash. A cancelled task gets a partial result early (unclaimed commits).
    public static func claims(commits: [Commit], refs: Refs, index: [String: Int]? = nil)
        -> (names: [String], claims: [Int32])
    {
        let index = index ?? Dictionary(commits.enumerated().map { ($1.hash, $0) }, uniquingKeysWith: { a, _ in a })
        guard var history = try? PackedHistory(commits, index: index, check: Task.checkCancellation) else {
            return ([], [Int32](repeating: -1, count: commits.count))
        }
        for branch in refs.localBranches { history.add(index[branch.commit]) }
        for branch in refs.remoteBranches { history.add(index[branch.commit]) }
        return history.ask("graph.claims", Request(refs), Self.reply)
    }

    /// The same in a log the core holds.
    public static func claims(log: LogStore, refs: Refs) -> (names: [String], claims: [Int32]) {
        guard !Task.isCancelled else { return ([], [Int32](repeating: -1, count: log.count)) }
        let tips = (refs.localBranches.map(\.commit) + refs.remoteBranches.map(\.commit)).map(LogStore.hash)
        return log.ask("graph.claims", { Request(refs, handle: $0, tips: tips) }, Self.reply) ?? ([], [])
    }

    private struct Request: Encodable {
        let head: String?
        let locals: [String]
        let remotes: [String]
        let rules = RustCore.textRules
        /// Both only for a log the core holds.
        let handle: UInt64?
        let tips: [String?]?

        init(_ refs: Refs, handle: UInt64? = nil, tips: [String?]? = nil) {
            head = if case .branch(let name, _) = refs.head { name } else { nil }
            locals = refs.localBranches.map(\.name)
            remotes = refs.remoteBranches.map(\.name)
            self.handle = handle
            self.tips = tips
        }
    }

    private static func reply(_ reply: CoreView) throws -> ([String], [Int32]) {
        struct Reply: Decodable { let names: [String] }
        return (try reply.decode(Reply.self).names, reply.numbers())
    }
}
