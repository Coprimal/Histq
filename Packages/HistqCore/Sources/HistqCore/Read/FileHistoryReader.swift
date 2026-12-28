// Reads the history of one file (`git log -- <path>`): the commits that changed it, newest first, each with
// the file's path at that commit. With `follow`, git follows the file across renames (`--follow`), so older
// commits carry the old path. The Rust core (core/histq-core/src/read/history.rs) runs git and parses its output.
import Foundation
import Synchronization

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
    /// The commits of `revision` (HEAD when nil) that changed `path` (root-relative), newest first. `env`
    /// must be the read environment built by `GitInvocation.readEnvironment` for this `cwd`. Throws `GitError`.
    public static func read(
        _ path: String, revision: String? = nil, follow: Bool = false, runner: GitRunner, cwd: URL,
        env: [String: String]
    ) async throws -> [FileHistoryEntry] {
        let observer = GitRunner.processObserver
        let names = Names()
        let read = Collected()
        do {
            // Pages as large as the core makes them.
            let request = try request(
                path, revision, follow, runner.logRequest(cwd: cwd, env: env, observed: observer != nil),
                firstPage: 8192, interval: .seconds(1))
            _ = try await RustCore.run(request) { item in
                guard !item.bytes.isEmpty else { return try GitRunner.report(item, to: observer) }
                let page = try entries(item, names)
                read.all.withLock { $0 += page }
            }
        } catch {
            throw GitError.from(error)
        }
        return read.all.withLock { $0 }
    }

    /// The entries of `read` so far.
    private final class Collected: Sendable {
        let all = Mutex<[FileHistoryEntry]>([])
    }

    /// `read`'s entries as git writes them, in pages: the first once `firstPage` entries are parsed or `interval`
    /// has passed since the start with at least one, then the entries parsed since the last page once `interval`
    /// has passed since it (checked as each entry completes), the rest at the end. A page has at most 8192 entries, and
    /// an empty history yields none.
    /// The stream throws `GitError` when git fails. Ending the iteration early stops git; a cancelled consumer's
    /// loop ends without an error.
    public static func pages(
        _ path: String, revision: String? = nil, follow: Bool = false, runner: GitRunner, cwd: URL,
        env: [String: String], firstPage: Int = 200, interval: Duration = .milliseconds(100)
    ) -> AsyncThrowingStream<[FileHistoryEntry], Error> {
        let observer = GitRunner.processObserver
        // Strings and numbers always encode.
        let message = RustCore.must {
            try request(
                path, revision, follow, runner.logRequest(cwd: cwd, env: env, observed: observer != nil),
                firstPage: firstPage, interval: interval)
        }
        let names = Names()
        return RustCore.stream(message, of: [FileHistoryEntry].self, mapError: GitError.from) { item, pages in
            guard !item.bytes.isEmpty else { return try GitRunner.report(item, to: observer) }
            pages.yield(try entries(item, names))
        }
    }

    private static func request(
        _ path: String, _ revision: String?, _ follow: Bool, _ git: GitRequest, firstPage: Int, interval: Duration
    ) throws -> CoreMessage {
        struct Fields: Encodable {
            let path: String
            let revision: String?
            let follow: Bool
            let page: Int
            let first_ms: UInt64
        }
        let fields = Fields(
            path: path, revision: revision, follow: follow, page: max(firstPage, 1),
            first_ms: UInt64(min(max(interval / .milliseconds(1), 0), 1e15).rounded(.up)))
        return try CoreMessage("file_history.pages", ReaderRequest(git: git, fields: fields))
    }

    /// The entries of an item: its COMMITS with the HISTORY_FILES of histq_core.h.
    private static func entries(_ item: CoreView, _ names: Names) throws -> [FileHistoryEntry] {
        struct Page: Decodable {
            /// Where the files are: start and length.
            let files: [Int]
        }
        let files = try item.decode(Page.self).files[0]
        let commits = PackedCommits(item, names)
        return (0..<commits.count).map { place in
            let at = files + place * 20
            let status = item.u32(at: at + 16)
            return FileHistoryEntry(
                commit: commits[place], path: item.text(rangeAt: at), oldPath: item.textIfAny(rangeAt: at + 8),
                status: status == 0 ? nil : Character(UnicodeScalar(UInt8(status))))
        }
    }
}
