// Reads the history of one file (`git log -- <path>`): the commits that changed it, newest first, each with
// the file's path at that commit. With `follow`, git follows the file across renames (`--follow`), so older
// commits carry the old path.
import Foundation

/// One commit of a file's history. Text fields come from the repo and are untrusted.
public struct FileHistoryEntry: Sendable, Hashable, Identifiable {
    public let commit: Commit
    /// The file's path at this commit (root-relative).
    public let path: String
    /// The path before this commit renamed or copied the file; nil otherwise.
    public let oldPath: String?
    /// git's status letter for the file in this commit (`A`, `M`, `D`, `R`, `C`, `T`); nil when git listed
    /// none (a merge).
    public let status: Character?

    public var id: String { commit.hash }

    public init(commit: Commit, path: String, oldPath: String?, status: Character?) {
        self.commit = commit
        self.path = path
        self.oldPath = oldPath
        self.status = status
    }
}

public enum FileHistoryReader {
    /// `-z` ends every commit's format with NUL and NUL-separates the name-status fields too, so a record is
    /// `\x1e<fields>\0` followed by `\n<status>\0<path>\0` (two paths for a rename or copy) per file. The
    /// fields are `LogReader`'s without the body (no reader of the history shows it), parsed by `LogParser`.
    /// `--literal-pathspecs` keeps `*` in a path literal (and git's Bloom filters usable); `--follow` only when
    /// asked, since it turns them off, and `--no-follow` otherwise, so a user's `log.follow=true` does not turn it on.
    public static func arguments(path: String, revision: String?, follow: Bool) -> [String] {
        ["--literal-pathspecs", "log", "-z", "--no-ext-diff", "--no-textconv",
         "--format=%x1e%H%x1f%P%x1f%at%x1f%ct%x1f%an%x1f%ae%x1f%cn%x1f%ce%x1f%s", "--name-status",
         follow ? "--follow" : "--no-follow", "--end-of-options", revision ?? "HEAD", "--", path]
    }

    /// The commits of `revision` (HEAD when nil) that changed `path` (root-relative), newest first. `env`
    /// must be the read environment built by `GitInvocation.readEnvironment` for this `cwd`. Throws `GitError`.
    public static func read(
        _ path: String, revision: String? = nil, follow: Bool = false, runner: GitRunner, cwd: URL,
        env: [String: String]
    ) async throws -> [FileHistoryEntry] {
        parse(try await runner.run(arguments(path: path, revision: revision, follow: follow), cwd: cwd, env: env)
            .stdout, path: path)
    }

    /// `read`'s entries as git writes them, in pages: the first once `firstPage` entries are parsed or `interval`
    /// has passed since the start with at least one, then the entries parsed since the last page once `interval`
    /// has passed since it (checked as each entry completes), the rest at the end. An empty history yields no page.
    /// The stream throws `GitError` when git fails. Ending the iteration early stops git; a cancelled consumer's
    /// loop ends without an error.
    public static func pages(
        _ path: String, revision: String? = nil, follow: Bool = false, runner: GitRunner, cwd: URL,
        env: [String: String], firstPage: Int = 200, interval: Duration = .milliseconds(100)
    ) -> AsyncThrowingStream<[FileHistoryEntry], Error> {
        let command = arguments(path: path, revision: revision, follow: follow)
        let (stream, continuation) = AsyncThrowingStream.makeStream(of: [FileHistoryEntry].self)
        let task = Task {
            do {
                var parser = FileHistoryParser(path: path)
                var page: [FileHistoryEntry] = []
                var published = false
                let clock = ContinuousClock()
                var last = clock.now
                let lines = await runner.stream(command, cwd: cwd, env: env, delimiter: 0)
                for try await line in lines where line.source == .stdout {
                    guard let entry = parser.feed(line.text.utf8) else { continue }
                    page.append(entry)
                    if (!published && page.count >= firstPage) || clock.now - last >= interval {
                        continuation.yield(page)
                        page.removeAll(keepingCapacity: true)
                        published = true
                        last = clock.now
                    }
                }
                try Task.checkCancellation()
                if let entry = parser.finish() { page.append(entry) }
                if !page.isEmpty { continuation.yield(page) }
                continuation.finish()
            } catch {
                continuation.finish(throwing: error)
            }
        }
        continuation.onTermination = { _ in task.cancel() }
        return stream
    }

    /// The entries of a whole `git log` output (`FileHistoryParser` over its NUL-separated tokens).
    static func parse(_ output: Data, path: String) -> [FileHistoryEntry] {
        var parser = FileHistoryParser(path: path)
        var entries = output.split(separator: 0, omittingEmptySubsequences: false).compactMap { parser.feed($0) }
        if let last = parser.finish() { entries.append(last) }
        return entries
    }
}

/// Reads `FileHistoryReader`'s output one NUL-separated token at a time: a token starting with `\x1e` opens a
/// commit, any other token is a status followed by one path (two for `R`/`C`). A commit's entry is complete at the
/// next commit's token (or `finish`), since a directory path lists several files. A commit without a status (a
/// merge) keeps the path tracked so far: `path`, then the old path once a newer commit renamed the file.
struct FileHistoryParser {
    private var names: [Substring: String] = [:]
    /// The file's path at the next older commit.
    private var tracked: String
    /// The open commit and what its files gave so far.
    private var commit: Commit?
    private var status: Character?
    private var current: String
    private var oldPath: String?
    /// The open commit's file list goes on (an empty token or a failed commit ends it).
    private var inFiles = false
    /// A status read whose paths are still coming, and those read.
    private var letter: UInt8?
    private var paths: [String] = []

    init(path: String) {
        tracked = path
        current = path
    }

    /// Feeds one token; the previous commit's entry when this token opens the next commit.
    mutating func feed<Token: Collection<UInt8>>(_ token: Token) -> FileHistoryEntry? {
        if let letter {
            paths.append(String(decoding: token, as: UTF8.self))
            let isPair = letter == UInt8(ascii: "R") || letter == UInt8(ascii: "C")
            if paths.count == (isPair ? 2 : 1) { endFile() }
            return nil
        }
        if token.first == 0x1E {
            let done = flush()
            commit = LogParser.parse(Substring(String(decoding: token.dropFirst(), as: UTF8.self)), names: &names)
            inFiles = commit != nil
            status = nil
            current = tracked
            oldPath = nil
            return done
        }
        guard inFiles, let first = token.first(where: { $0 != 0x0A }) else {
            inFiles = false
            return nil
        }
        letter = first
        paths = []
        return nil
    }

    /// The last commit's entry, once the output ended.
    mutating func finish() -> FileHistoryEntry? {
        if letter != nil { endFile() }
        return flush()
    }

    /// The first file of a commit gives its status and paths.
    private mutating func endFile() {
        guard let letter else { return }
        self.letter = nil
        guard status == nil, let last = paths.last else { return }
        status = Character(UnicodeScalar(letter))
        current = last
        let isPair = letter == UInt8(ascii: "R") || letter == UInt8(ascii: "C")
        oldPath = isPair && paths.count == 2 ? paths[0] : nil
    }

    private mutating func flush() -> FileHistoryEntry? {
        guard let commit else { return nil }
        self.commit = nil
        tracked = oldPath ?? current
        return FileHistoryEntry(commit: commit, path: current, oldPath: oldPath, status: status)
    }
}
