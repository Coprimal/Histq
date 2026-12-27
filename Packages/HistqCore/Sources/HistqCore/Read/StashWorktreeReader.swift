// Reads the stashes (each with the commit it was made on, where the graph attaches its row) and the
// worktrees of a repository.
import Foundation

public struct Stash: Sendable, Hashable, Identifiable {
    /// `n` of `stash@{n}`; 0 is the newest.
    public let index: Int
    /// The stash commit (`stash@{n}`).
    public let hash: String
    /// The commit the stash was made on (`stash@{n}^1`).
    public let base: String
    /// The index commit (`^2`) and, for `stash -u`/`-a`, the untracked files commit (`^3`).
    public let otherParents: [String]
    /// The reflog message, e.g. `On main: guide tweaks` or `WIP on main: <subject>`.
    public let message: String
    public let date: Date

    public var id: String { hash }
    /// The ref selector for commands (`stash@{n}`).
    public var selector: String { "stash@{\(index)}" }

    public init(index: Int, hash: String, base: String, otherParents: [String], message: String, date: Date) {
        self.index = index
        self.hash = hash
        self.base = base
        self.otherParents = otherParents
        self.message = message
        self.date = date
    }
}

public struct Worktree: Sendable, Hashable {
    /// The absolute path git reports.
    public let path: String
    /// The checked-out commit; nil for a bare repository or an unborn branch.
    public let head: String?
    /// The full branch ref, e.g. `refs/heads/wt`; nil when detached or bare.
    public let branch: String?
    public let isDetached: Bool
    public let isBare: Bool
    /// The lock reason when locked (empty when no reason was given), nil when not locked.
    public let lockReason: String?
    /// Why git could prune it (its folder is gone), nil when it is fine.
    public let prunableReason: String?
    /// The main worktree (git lists it first).
    public let isMain: Bool

    public var isLocked: Bool { lockReason != nil }
    public var isPrunable: Bool { prunableReason != nil }

    public init(
        path: String, head: String?, branch: String?, isDetached: Bool, isBare: Bool, lockReason: String?,
        prunableReason: String?, isMain: Bool
    ) {
        self.path = path
        self.head = head
        self.branch = branch
        self.isDetached = isDetached
        self.isBare = isBare
        self.lockReason = lockReason
        self.prunableReason = prunableReason
        self.isMain = isMain
    }
}

public enum StashWorktreeReader {
    /// For the output that `parseWorktrees` takes.
    public static let worktreeArguments = ["worktree", "list", "--porcelain", "-z"]

    /// The stashes, newest first. `env` must be the read environment built by
    /// `GitInvocation.readEnvironment` for this `cwd`. Throws `GitError`.
    public static func stashes(runner: GitRunner, cwd: URL, env: [String: String]) async throws -> [Stash] {
        try await runner.runReader("stashes.read", cwd: cwd, env: env) { reply in
            (0..<reply.u32(at: 0)).map { index in
                let at = 8 + index * 40
                let parents = reply.u32(at: at + 32)
                return Stash(
                    index: index, hash: reply.text(rangeAt: at + 8), base: reply.text(rangeAt: at + 16),
                    otherParents: (0..<reply.u32(at: at + 36)).map { reply.text(rangeAt: parents + $0 * 8) },
                    message: reply.text(rangeAt: at + 24), date: reply.date(at: at))
            }
        }
    }

    /// The worktrees, the main one first. `env` must be the read environment built by
    /// `GitInvocation.readEnvironment` for this `cwd`. Throws `GitError`.
    public static func worktrees(runner: GitRunner, cwd: URL, env: [String: String]) async throws -> [Worktree] {
        try await runner.runReader("worktrees.read", refuseNone, cwd: cwd, env: env, worktrees)
    }

    /// The worktrees in the output of a git that already ran with `worktreeArguments`.
    static func parseWorktrees(_ output: Data) -> [Worktree] {
        RustCore.must { try RustCore.call(CoreMessage("worktrees.parse", refuseNone, bytes: output), worktrees) }
    }

    /// Every path that git lists is taken.
    private static let refuseNone = ["refuse": "none"]

    private static func worktrees(_ reply: CoreView) -> [Worktree] {
        (0..<reply.u32(at: 0)).map { place in
            let at = 8 + place * 44
            let flags = reply.u32(at: at + 40)
            return Worktree(
                path: reply.text(rangeAt: at), head: reply.textIfAny(rangeAt: at + 8),
                branch: reply.textIfAny(rangeAt: at + 16), isDetached: flags & 1 != 0, isBare: flags & 2 != 0,
                lockReason: reply.textIfAny(rangeAt: at + 24), prunableReason: reply.textIfAny(rangeAt: at + 32),
                isMain: flags & 4 != 0)
        }
    }
}
