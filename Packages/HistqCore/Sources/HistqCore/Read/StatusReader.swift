// Reads the working tree status (`git status --porcelain=v2 -z`): the branch header and one entry per
// changed, renamed, conflicted or untracked path. Paths are taken byte for byte (NUL-separated, never
// quoted), so names such as `-rf` or names with spaces come through unchanged. The Rust core
// (core/histq-core/src/read) runs git and parses its output, for all readers here; they make their types of the result.
import Foundation

public struct WorkingStatus: Sendable, Hashable {
    public struct Branch: Sendable, Hashable {
        /// The HEAD commit; nil on an unborn branch (`(initial)`).
        public let commit: String?
        /// The branch name; nil when HEAD is detached.
        public let name: String?
        /// The short upstream name, e.g. `origin/main`.
        public let upstream: String?
        /// Commits ahead of and behind the upstream; nil without one (or when it is gone).
        public let ahead: Int?
        public let behind: Int?

        public init(commit: String?, name: String?, upstream: String?, ahead: Int?, behind: Int?) {
            self.commit = commit
            self.name = name
            self.upstream = upstream
            self.ahead = ahead
            self.behind = behind
        }
    }

    public let branch: Branch
    /// In git's order.
    public let entries: [StatusEntry]

    public init(branch: Branch, entries: [StatusEntry]) {
        self.branch = branch
        self.entries = entries
    }

    public var conflicted: [StatusEntry] { entries.filter { $0.kind == .unmerged } }
    /// Entries with a change in the index (staged).
    public var staged: [StatusEntry] { entries.filter { $0.isStaged } }
    /// Tracked entries with a change in the working tree (unstaged), conflicts excluded.
    public var unstaged: [StatusEntry] { entries.filter { $0.isUnstaged } }
    public var untracked: [StatusEntry] { entries.filter { $0.kind == .untracked } }
}

public struct StatusEntry: Sendable, Hashable {
    public enum Kind: Sendable, Hashable {
        case ordinary
        /// Staged rename or copy (`git mv`, or detected in the index); `originalPath` is set.
        case renamed
        case copied
        /// A conflict; `index`/`worktree` hold git's two letters (`UU`, `AA`, `DU`, `UD`, `AU`, `UA`, `DD`).
        case unmerged
        case untracked
        case ignored
    }

    /// git's one-letter change code for one side of an entry.
    public enum Change: Character, Sendable, Hashable {
        case unmodified = "."
        case modified = "M"
        case typeChanged = "T"
        case added = "A"
        case deleted = "D"
        case renamed = "R"
        case copied = "C"
        case unmerged = "U"
    }

    public let kind: Kind
    public let path: String
    /// The path before a rename or copy.
    public let originalPath: String?
    /// The staged side (`X`). `.unmodified` for untracked and ignored entries.
    public let index: Change
    /// The working tree side (`Y`). `.unmodified` for untracked and ignored entries.
    public let worktree: Change
    /// A submodule (`S...` in git's `<sub>` field).
    public let isSubmodule: Bool
    /// The rename or copy score, e.g. `R100` → 100.
    public let similarity: Int?

    public init(
        kind: Kind, path: String, originalPath: String? = nil, index: Change = .unmodified,
        worktree: Change = .unmodified, isSubmodule: Bool = false, similarity: Int? = nil
    ) {
        self.kind = kind
        self.path = path
        self.originalPath = originalPath
        self.index = index
        self.worktree = worktree
        self.isSubmodule = isSubmodule
        self.similarity = similarity
    }

    /// Untracked and ignored entries are `.unmodified` on both sides, so neither is staged nor unstaged.
    public var isStaged: Bool { kind != .unmerged && index != .unmodified }
    public var isUnstaged: Bool { kind != .unmerged && worktree != .unmodified }
}

public enum StatusReader {
    /// `--ignore-submodules=dirty`: git never recurses into a submodule's working tree (whose config could
    /// name other filters); submodule commit changes still show. The core has its own copy, this is for the tests.
    public static let arguments = [
        "status", "--porcelain=v2", "-z", "--branch", "--untracked-files=all", "--ignore-submodules=dirty",
    ]

    /// Reads the status of the worktree at `cwd`. `env` must be the read environment built by
    /// `GitInvocation.readEnvironment` for this `cwd`. Throws `GitError`.
    public static func read(runner: GitRunner, cwd: URL, env: [String: String]) async throws -> WorkingStatus {
        try await runner.runReader("status.read", cwd: cwd, env: env) { reply in
            let counts = reply.u32(at: 40)
            let branch = WorkingStatus.Branch(
                commit: reply.textIfAny(rangeAt: 16), name: reply.textIfAny(rangeAt: 24),
                upstream: reply.textIfAny(rangeAt: 32), ahead: counts & 1 == 0 ? nil : reply.integer(at: 0),
                behind: counts & 2 == 0 ? nil : reply.integer(at: 8))
            return WorkingStatus(
                branch: branch, entries: (0..<reply.u32(at: 44)).map { entry(reply, at: 48 + $0 * 32) })
        }
    }

    /// In the order of the core's numbers.
    private static let kinds: [StatusEntry.Kind] = [.ordinary, .renamed, .copied, .unmerged, .untracked, .ignored]

    private static func entry(_ reply: CoreView, at offset: Int) -> StatusEntry {
        let change = { (offset: Int) -> StatusEntry.Change in
            let letter = Character(UnicodeScalar(reply.load(at: offset, as: UInt8.self)))
            return StatusEntry.Change(rawValue: letter) ?? .unmodified
        }
        let flags = reply.u32(at: offset + 28)
        return StatusEntry(
            kind: kinds[Int(reply.load(at: offset + 24, as: UInt8.self))], path: reply.text(rangeAt: offset + 8),
            originalPath: reply.textIfAny(rangeAt: offset + 16), index: change(offset + 25),
            worktree: change(offset + 26), isSubmodule: flags & 1 != 0,
            similarity: flags & 2 == 0 ? nil : reply.integer(at: offset))
    }
}

// MARK: - For all readers

extension GitRunner {
    /// Runs the op `name` of THE READERS in histq_core.h to its end, where `read` makes the result of its reply.
    /// `fields`: what its request has besides the GIT. Throws what `run` does.
    nonisolated func runReader<R>(
        _ name: String, _ fields: some Encodable = [String: String](), cwd: URL, env: [String: String],
        _ read: (CoreView) -> R
    ) async throws -> R {
        do {
            return try await runOp(name, fields, cwd: cwd, env: env).withView(read)
        } catch {
            throw GitError.from(error)
        }
    }

    /// Runs the op `name`, whose gits run in `cwd` with `env`, to its end. `fields`: what its request has besides the
    /// GIT; `bytes`: its byte section; `writes`: see `RustCore.write`; `onLine` gets the lines of an op that has some,
    /// all before this returns. An error of the core comes as it is, a `CoreFailure`.
    nonisolated func runOp(
        _ name: String, _ fields: some Encodable = [String: String](), bytes: Data = Data(), cwd: URL,
        env: [String: String], timeout: Duration? = nil, writes: Bool = false,
        onLine: @escaping @Sendable (Line) -> Void = { _ in }
    ) async throws -> CoreMessage {
        let observer = Self.processObserver
        let git = logRequest(cwd: cwd, env: env, observed: observer != nil, timeout: timeout)
        let request = try CoreMessage(name, ReaderRequest(git: git, fields: fields), bytes: bytes)
        let onItem: @Sendable (CoreView) throws -> Void = { try Self.read($0, observer: observer, onLine: onLine) }
        return writes
            ? try await RustCore.write(request, onItem: onItem) : try await RustCore.run(request, onItem: onItem)
    }
}

/// The request of one of THE READERS in histq_core.h: `fields` beside "git".
struct ReaderRequest<Fields: Encodable>: Encodable {
    let git: GitRequest
    let fields: Fields

    private enum Key: CodingKey { case git }

    func encode(to encoder: any Encoder) throws {
        try fields.encode(to: encoder)
        var container = encoder.container(keyedBy: Key.self)
        try container.encode(git, forKey: .git)
    }
}

extension CoreView {
    func integer(at offset: Int) -> Int { Int(load(at: offset, as: Int64.self)) }

    /// The Unix time at `offset`.
    func date(at offset: Int) -> Date { Date(timeIntervalSince1970: TimeInterval(integer(at: offset))) }

    /// The text whose RANGE is at `offset`.
    func text(rangeAt offset: Int) -> String { text(at: u32(at: offset), count: u32(at: offset + 4)) }

    /// The same, nil when there is none, which is not the same as an empty one.
    func textIfAny(rangeAt offset: Int) -> String? { u32(at: offset) == 0 ? nil : text(rangeAt: offset) }
}
