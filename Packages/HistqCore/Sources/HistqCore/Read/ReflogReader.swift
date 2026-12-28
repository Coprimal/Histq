// Reads HEAD's reflog (`git log -g HEAD`): every move of HEAD, newest first, with the commit it moved to, so a commit
// that no branch holds any more (after a reset or an amend) can still be found.
import Foundation

/// One entry of HEAD's reflog. `action` and `message` come from the repo and are untrusted.
public struct ReflogEntry: Sendable, Hashable, Identifiable {
    /// The entry's position: `HEAD@{index}`. A commit can show in several entries, so this is the id.
    public let index: Int
    /// The commit HEAD moved to.
    public let hash: String
    /// What moved HEAD: `checkout`, `commit`, `commit (amend)`, `reset`, `rebase (finish)`…; empty when the entry
    /// has no `<action>: ` prefix.
    public let action: String
    /// The rest of the reflog subject: `moving from main to feature`, the commit's subject.
    public let message: String
    /// When HEAD moved.
    public let date: Date

    public var id: Int { index }

    public init(index: Int, hash: String, action: String, message: String, date: Date) {
        self.index = index
        self.hash = hash
        self.action = action
        self.message = message
        self.date = date
    }
}

public enum ReflogReader {
    /// HEAD's reflog, newest first. `env` must be the read environment built by `GitInvocation.readEnvironment` for
    /// this `cwd`. Throws `GitError`.
    public static func read(runner: GitRunner, cwd: URL, env: [String: String]) async throws -> [ReflogEntry] {
        try await runner.runReader("reflog.read", cwd: cwd, env: env) { reply in
            (0..<reply.u32(at: 0)).map { place in
                let at = 8 + place * 40
                return ReflogEntry(
                    index: reply.integer(at: at + 8), hash: reply.text(rangeAt: at + 16),
                    action: reply.text(rangeAt: at + 24), message: reply.text(rangeAt: at + 32),
                    date: reply.date(at: at))
            }
        }
    }
}
