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
    /// The hashes come on stdin, one per line; `--no-walk=unsorted` shows exactly them, in that order.
    /// `--ignore-missing` (before `--stdin`, or git ignores it) skips a hash whose object is gone instead of
    /// failing the whole read. `--root` shows a root commit's files even with `log.showRoot=false`, `-M` finds
    /// renames whatever `diff.renames` says (a rename counts its changed lines only). `-z` ends every record and
    /// field with NUL: a commit is `\x1e<hash>\x1f<parents>\0`, then (after a `\n` before the first one) one
    /// entry per file: `added\tdeleted\tpath\0`, `-\t-\tpath\0` for a binary file, and
    /// `added\tdeleted\t\0old\0new\0` for a rename.
    public static let arguments = [
        "log", "--ignore-missing", "--no-walk=unsorted", "--stdin", "--no-ext-diff", "--no-textconv", "--root",
        "-M", "--numstat", "-z", "--format=%x1e%H%x1f%P",
    ]

    /// The stats of `hashes`, keyed by full hash. A hash that is not 4 to 64 hex digits is not passed to git,
    /// and one whose commit is missing has no entry. `env` must be the read environment built by
    /// `GitInvocation.readEnvironment` for this `cwd`. Throws `GitError`.
    public static func read(
        _ hashes: [String], runner: GitRunner, cwd: URL, env: [String: String]
    ) async throws -> [String: CommitStats] {
        let revisions = hashes.filter(GitOperations.isObjectID)
        guard !revisions.isEmpty else { return [:] }
        let input = Data(revisions.map { $0 + "\n" }.joined().utf8)
        return parse(try await runner.run(arguments, cwd: cwd, env: env, stdin: input).stdout)
    }

    /// The commits of a whole output, read one NUL-separated token at a time. A token starting with `\x1e` opens
    /// a commit, except while a rename's two paths are still coming (a path may start with `\x1e` too).
    static func parse(_ output: Data) -> [String: CommitStats] {
        var result: [String: CommitStats] = [:]
        var hash: String?
        var stats = CommitStats()
        /// A rename's counts whose old and new paths are still coming, and the paths read.
        var rename: (added: Int?, deleted: Int?)?
        var paths: [String] = []

        for token in output.split(separator: 0, omittingEmptySubsequences: false) {
            if let counts = rename {
                paths.append(String(decoding: token, as: UTF8.self))
                guard paths.count == 2 else { continue }
                stats.files.append(file(path: paths[1], oldPath: paths[0], counts.added, counts.deleted))
                rename = nil
                continue
            }
            if token.first == 0x1E {
                if let hash { result[hash] = stats }
                let fields = token.dropFirst().split(separator: 0x1F, omittingEmptySubsequences: false)
                hash = fields.first.map { String(decoding: $0, as: UTF8.self) }
                let parents = fields.dropFirst().first?.split(separator: UInt8(ascii: " ")) ?? []
                stats = CommitStats(isMerge: parents.count >= 2)
                continue
            }
            let entry = token.drop { $0 == 0x0A }
            let parts = entry.split(separator: UInt8(ascii: "\t"), maxSplits: 2, omittingEmptySubsequences: false)
            guard hash != nil, parts.count == 3 else { continue }
            let added = Int(String(decoding: parts[0], as: UTF8.self))
            let deleted = Int(String(decoding: parts[1], as: UTF8.self))
            if parts[2].isEmpty {
                rename = (added, deleted)
                paths = []
            } else {
                stats.files.append(file(path: String(decoding: parts[2], as: UTF8.self), oldPath: nil, added, deleted))
            }
        }
        if let hash { result[hash] = stats }
        return result
    }

    private static func file(path: String, oldPath: String?, _ added: Int?, _ deleted: Int?) -> CommitStats.File {
        CommitStats.File(
            path: path, oldPath: oldPath, added: added ?? 0, deleted: deleted ?? 0,
            isBinary: added == nil || deleted == nil)
    }
}
