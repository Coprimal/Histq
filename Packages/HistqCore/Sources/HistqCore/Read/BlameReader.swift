// Reads `git blame --porcelain` of one file, at a commit or of the working tree, as runs of consecutive lines
// that come from the same commit; or streams `git blame --incremental` (no text) onto the file's own lines. The Rust
// core (core/histq-core/src/read/history.rs) runs git and parses its output.
import Foundation
import Synchronization

/// A run of consecutive lines that come from one commit. Text fields come from the repo and are untrusted.
public struct BlameGroup: Sendable, Hashable {
    public struct Line: Sendable, Hashable {
        /// The line's number in the commit that added it (1-based).
        public let originalLine: Int
        /// The line's number in the blamed file (1-based).
        public let finalLine: Int
        /// The line without its newline (invalid UTF-8 shows as U+FFFD).
        public let text: String

        public init(originalLine: Int, finalLine: Int, text: String) {
            self.originalLine = originalLine
            self.finalLine = finalLine
            self.text = text
        }
    }

    /// The commit; all zeros for lines not committed yet (a working tree blame).
    public let hash: String
    public let authorName: String
    public let authorDate: Date
    public let summary: String
    public let lines: [Line]

    /// False for "Not Committed Yet" lines.
    public var isCommitted: Bool { hash.contains { $0 != "0" } }

    public init(hash: String, authorName: String, authorDate: Date, summary: String, lines: [Line]) {
        self.hash = hash
        self.authorName = authorName
        self.authorDate = authorDate
        self.summary = summary
        self.lines = lines
    }
}

public enum BlameReader {
    /// The lines of a file's bytes as blame numbers them: split on `\n` only (a `\r` stays in its line), empty lines
    /// kept, none after a final newline; invalid UTF-8 shows as U+FFFD.
    public static func lines(of data: Data) -> [String] {
        var pieces = data.split(separator: UInt8(ascii: "\n"), omittingEmptySubsequences: false)
        if data.last == UInt8(ascii: "\n") || data.isEmpty { pieces.removeLast() }
        return pieces.map { String(decoding: $0, as: UTF8.self) }
    }

    /// `read`'s blame as `git blame --incremental` finds it, in batches: the core hands over what it found each 100 ms
    /// and the rest at the end. With an `interval` of zero every group is a batch of its own; any other one changes
    /// nothing. Same `env` rules and errors as `read`; the stream throws `GitError` when git fails. Ending the
    /// iteration early stops git; a cancelled consumer's loop ends without an error.
    public static func batches(
        _ path: String, revision: String? = nil, runner: GitRunner, cwd: URL, env: [String: String],
        interval: Duration = .milliseconds(100)
    ) -> AsyncThrowingStream<[BlameChunk], Error> {
        let observer = GitRunner.processObserver
        let request = ReaderRequest(
            git: runner.logRequest(cwd: cwd, env: env, observed: observer != nil),
            fields: ["path": path, "revision": revision])
        // Strings and numbers always encode.
        let message = RustCore.must { try CoreMessage("blame.lines", request) }
        let known = Commits()
        return RustCore.stream(message, of: [BlameChunk].self, mapError: { Self.error($0, revision: revision) }) {
            item, batches in
            guard !item.bytes.isEmpty else { return try GitRunner.report(item, to: observer) }
            let batch = known.all.withLock { chunks(item, &$0) }
            if interval > .zero {
                batches.yield(batch)
            } else {
                for chunk in batch { batches.yield([chunk]) }
            }
        }
    }

    /// The commits of all items so far.
    private final class Commits: Sendable {
        let all = Mutex<[BlameMap.Commit]>([])
    }

    /// The blame of `path` (root-relative) at `revision` (any commit-ish), or of the working tree when nil, so
    /// uncommitted lines show as "Not Committed Yet". `env` must be the read environment built by
    /// `GitInvocation.readEnvironment` for this `cwd`, which blanks the repo's filter and textconv commands, so a
    /// working tree blame never runs a filter. Throws `GitError`; a failure is never retried with another
    /// environment.
    public static func read(
        _ path: String, revision: String? = nil, runner: GitRunner, cwd: URL, env: [String: String]
    ) async throws -> [BlameGroup] {
        do {
            return try await runner.runReader(
                "blame.read", ["path": path, "revision": revision], cwd: cwd, env: env, groups)
        } catch {
            throw Self.error(error, revision: revision)
        }
    }

    /// The error as a `GitError`. The core does not say which revision is no commit, as its errors hold no argument.
    private static func error(_ error: any Error, revision: String?) -> any Error {
        let error = GitError.from(error)
        guard let revision, error as? GitError == .other(exit: 1, stderrTail: "Not a commit") else { return error }
        return GitError.other(exit: 1, stderrTail: "Not a commit: \(revision)")
    }

    /// The groups in the output of a `git blame --porcelain` that already ran, also when it was cut.
    static func parse(_ output: Data) -> [BlameGroup] {
        RustCore.must { try RustCore.call(CoreMessage("blame.parse", [String: String](), bytes: output), groups) }
    }

    private static let commitSize = 32

    /// The BLAME_COMMITs at the start of a BLAME or BLAME_RUNS.
    private static func commits(_ reply: CoreView) -> [BlameMap.Commit] {
        (0..<reply.u32(at: 0)).map { place in
            let at = 8 + place * commitSize
            return BlameMap.Commit(
                hash: reply.text(rangeAt: at + 8), authorName: reply.text(rangeAt: at + 16),
                authorDate: reply.date(at: at), summary: reply.text(rangeAt: at + 24))
        }
    }

    /// The BLAME of histq_core.h.
    private static func groups(_ reply: CoreView) -> [BlameGroup] {
        let commits = commits(reply)
        let start = 8 + commits.count * commitSize
        let end = start + reply.u32(at: 4) * 20
        var groups: [BlameGroup] = []
        var at = start
        while at < end {
            let owner = reply.u32(at: at + 8)
            var lines: [BlameGroup.Line] = []
            while at < end, reply.u32(at: at + 8) == owner {
                lines.append(BlameGroup.Line(
                    originalLine: reply.u32(at: at + 4), finalLine: reply.u32(at: at),
                    text: reply.text(rangeAt: at + 12)))
                at += 20
            }
            let commit = commits[owner]
            groups.append(BlameGroup(hash: commit.hash, authorName: commit.authorName, authorDate: commit.authorDate,
                                     summary: commit.summary, lines: lines))
        }
        return groups
    }

    /// The BLAME_RUNS of histq_core.h. `known`: the commits of the items before, which gets those of this one.
    private static func chunks(_ item: CoreView, _ known: inout [BlameMap.Commit]) -> [BlameChunk] {
        let commits = commits(item)
        known += commits
        return (0..<item.u32(at: 4)).map { place in
            let at = 8 + commits.count * commitSize + place * 16
            let commit = known[item.u32(at: at + 12)]
            return BlameChunk(
                hash: commit.hash, authorName: commit.authorName, authorDate: commit.authorDate,
                summary: commit.summary, originalLine: item.u32(at: at + 4), finalLine: item.u32(at: at),
                count: item.u32(at: at + 8))
        }
    }
}

/// One `git blame --incremental` group: `count` lines of the blamed file from `finalLine` on (1-based) came from
/// `hash`, where they start at `originalLine`. Text fields come from the repo and are untrusted.
public struct BlameChunk: Sendable, Hashable {
    public let hash: String
    public let authorName: String
    public let authorDate: Date
    public let summary: String
    public let originalLine: Int
    public let finalLine: Int
    public let count: Int
}

/// A file's lines and, as blame groups arrive in any order, the commit of each: `commits` in first-seen order,
/// `owners[i]` the index of line i's commit (-1 until blamed). A group past the lines (a working file changed
/// between its read and blame's) is cut at the last line.
public struct BlameMap: Sendable {
    public struct Commit: Sendable, Hashable {
        public let hash: String
        public let authorName: String
        public let authorDate: Date
        public let summary: String

        /// False for "Not Committed Yet" lines.
        public var isCommitted: Bool { hash.contains { $0 != "0" } }
    }

    public let text: [String]
    public private(set) var commits: [Commit] = []
    public private(set) var owners: [Int32]
    /// Each line's number in its commit (0 until blamed).
    public private(set) var originalLines: [Int32]
    /// The lines blamed so far.
    public private(set) var blamed = 0
    private var indices: [String: Int32] = [:]

    public init(text: [String]) {
        self.text = text
        owners = Array(repeating: -1, count: text.count)
        originalLines = Array(repeating: 0, count: text.count)
    }

    /// The commit of line `index` (0-based), nil until blamed.
    public func commit(at index: Int) -> Commit? {
        let owner = owners[index]
        return owner < 0 ? nil : commits[Int(owner)]
    }

    /// Blames the lines of `chunks`.
    public mutating func apply(_ chunks: [BlameChunk]) {
        for chunk in chunks {
            let owner: Int32
            if let known = indices[chunk.hash] {
                owner = known
            } else {
                owner = Int32(commits.count)
                indices[chunk.hash] = owner
                commits.append(Commit(hash: chunk.hash, authorName: chunk.authorName, authorDate: chunk.authorDate,
                                      summary: chunk.summary))
            }
            let first = max(0, chunk.finalLine - 1)
            let end = min(text.count, chunk.finalLine - 1 + chunk.count)
            guard first < end else { continue }
            for index in first..<end {
                if owners[index] < 0 { blamed += 1 }
                owners[index] = owner
                originalLines[index] = Int32(chunk.originalLine + index - (chunk.finalLine - 1))
            }
        }
    }

    /// The blamed lines as `BlameReader.read` gives them: runs of consecutive lines from the same commit.
    public var groups: [BlameGroup] {
        var groups: [BlameGroup] = []
        var index = 0
        while index < text.count {
            let owner = owners[index]
            var lines: [BlameGroup.Line] = []
            while index < text.count, owners[index] == owner {
                lines.append(BlameGroup.Line(
                    originalLine: Int(originalLines[index]), finalLine: index + 1, text: text[index]))
                index += 1
            }
            guard owner >= 0 else { continue }
            let commit = commits[Int(owner)]
            groups.append(BlameGroup(hash: commit.hash, authorName: commit.authorName, authorDate: commit.authorDate,
                                     summary: commit.summary, lines: lines))
        }
        return groups
    }
}
