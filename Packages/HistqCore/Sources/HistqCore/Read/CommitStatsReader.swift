// Reads the files a set of commits changed with their line counts (`git log --numstat`), in one git call, for
// AI Catch Up's commit list. Totals are left to the caller, which sums them after its `.aiignore` filter.
import Foundation

/// The files one commit changed against its first parent (the empty tree for a root commit), with their line
/// counts. Paths come from the repo and are untrusted. A merge lists no files.
public struct CommitStats: Sendable, Equatable {
    public struct File: Sendable, Equatable {
        /// Root-relative; a rename's new path.
        public let path: String
        /// The path before this commit renamed the file; nil otherwise.
        public let oldPath: String?
        /// Lines added and deleted; 0 for a binary file.
        public let added: Int
        public let deleted: Int
        /// git counted no lines (`-\t-`).
        public let isBinary: Bool

        public init(path: String, oldPath: String?, added: Int, deleted: Int, isBinary: Bool) {
            self.path = path
            self.oldPath = oldPath
            self.added = added
            self.deleted = deleted
            self.isBinary = isBinary
        }
    }

    public var files: [File]
    /// The commit has 2 or more parents (git prints no stats for it).
    public var isMerge: Bool

    public init(files: [File] = [], isMerge: Bool = false) {
        self.files = files
        self.isMerge = isMerge
    }
}

public enum CommitStatsReader {
    /// The stats of `hashes`, keyed by full hash. A hash that is not 4 to 64 hex digits is not passed to git,
    /// and one whose commit is missing has no entry. `env` must be the read environment built by
    /// `GitInvocation.readEnvironment` for this `cwd`. Throws `GitError`.
    public static func read(
        _ hashes: [String], runner: GitRunner, cwd: URL, env: [String: String]
    ) async throws -> [String: CommitStats] {
        try await runner.runReader("commit_stats.read", ["hashes": hashes], cwd: cwd, env: env) { reply in
            var stats: [String: CommitStats] = [:]
            for place in 0..<reply.u32(at: 0) {
                let at = 8 + place * 20
                let files = reply.u32(at: at + 8)
                stats[reply.text(rangeAt: at)] = CommitStats(
                    files: (0..<reply.u32(at: at + 12)).map { file(reply, at: files + $0 * 40) },
                    isMerge: reply.u32(at: at + 16) != 0)
            }
            return stats
        }
    }

    private static func file(_ reply: CoreView, at offset: Int) -> CommitStats.File {
        CommitStats.File(
            path: reply.text(rangeAt: offset + 16), oldPath: reply.textIfAny(rangeAt: offset + 24),
            added: reply.integer(at: offset), deleted: reply.integer(at: offset + 8),
            isBinary: reply.u32(at: offset + 32) != 0)
    }
}
