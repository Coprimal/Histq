// The diff model and its loaders: the files, hunks and lines of a unified diff, and a file's bytes at a revision. The
// Rust core (core/histq-core/src/diff) runs git with a pinned output format and parses its bytes; this makes the values.
// A line keeps its exact bytes (CR, text that is no UTF-8), so PatchBuilder can replay it.
import Foundation

/// One line of a hunk.
public struct DiffLine: Sendable, Hashable {
    public enum Kind: Sendable, Hashable {
        case context
        case added
        case removed
    }

    public let kind: Kind
    /// The line's bytes as in the file, without the prefix column(s) and without the `\n`.
    public let content: Data
    /// The line number in the old file (the first parent for a combined diff); nil for an added line.
    public let oldLine: Int?
    /// The line number in the new file; nil for a removed line.
    public let newLine: Int?
    /// git printed `\ No newline at end of file` after this line.
    public internal(set) var noNewlineAtEnd: Bool
    /// The prefix columns of a combined (`--cc`) diff, one per parent (e.g. `"+ "`); nil in a two-way diff.
    public let combinedMarkers: String?

    public init(
        kind: Kind, content: Data, oldLine: Int?, newLine: Int?, noNewlineAtEnd: Bool = false,
        combinedMarkers: String? = nil
    ) {
        self.kind = kind
        self.content = content
        self.oldLine = oldLine
        self.newLine = newLine
        self.noNewlineAtEnd = noNewlineAtEnd
        self.combinedMarkers = combinedMarkers
    }

    /// `content` decoded as UTF-8 (invalid bytes replaced), for display.
    public var text: String { String(decoding: content, as: UTF8.self) }
    public var isChange: Bool { kind != .context }
}

/// One `@@ -oldStart,oldCount +newStart,newCount @@ section` hunk. For a combined diff the old range is
/// the first parent's.
public struct DiffHunk: Sendable, Hashable {
    public let oldStart: Int
    public let oldCount: Int
    public let newStart: Int
    public let newCount: Int
    /// The text git printed after the closing `@@` (usually the enclosing function), without the space.
    public let section: String
    public let lines: [DiffLine]

    public init(oldStart: Int, oldCount: Int, newStart: Int, newCount: Int, section: String, lines: [DiffLine]) {
        self.oldStart = oldStart
        self.oldCount = oldCount
        self.newStart = newStart
        self.newCount = newCount
        self.section = section
        self.lines = lines
    }
}

/// A line of a `FileDiff`: its hunk index and its index in that hunk's `lines`.
public struct DiffLineID: Sendable, Hashable, Comparable {
    public let hunk: Int
    public let line: Int

    public init(hunk: Int, line: Int) {
        self.hunk = hunk
        self.line = line
    }

    public static func < (lhs: DiffLineID, rhs: DiffLineID) -> Bool {
        (lhs.hunk, lhs.line) < (rhs.hunk, rhs.line)
    }
}

/// The diff of one file.
public struct FileDiff: Sendable, Hashable {
    public enum Change: Sendable, Hashable {
        case added
        case deleted
        case modified
        case renamed
        case copied
    }

    public let change: Change
    /// The path before the change, relative to the repository root; nil for an added file.
    public let oldPath: String?
    /// The path after the change; nil for a deleted file.
    public let newPath: String?
    /// Octal modes such as `100644`, when git printed them (a mode change, an added or a deleted file).
    public let oldMode: String?
    public let newMode: String?
    /// The rename or copy score in percent.
    public let similarity: Int?
    /// git printed `Binary files ... differ` (or a binary patch): there are no hunks.
    public let isBinary: Bool
    /// A combined diff of a merge (`--cc`): read-only, PatchBuilder refuses it.
    public let isCombined: Bool
    /// Read with whitespace ignored (`-w`): its lines need not match the file, so it is read-only, PatchBuilder
    /// refuses it.
    public let ignoresWhitespace: Bool
    public let hunks: [DiffHunk]
    /// The header lines, `diff ...` through `+++ ...`, as git printed them, each with its `\n`.
    let header: Data
    /// The unquoted path bytes (exact, even when they are not UTF-8).
    let oldPathBytes: Data?
    let newPathBytes: Data?

    init(
        change: Change, oldPath: Data?, newPath: Data?, oldMode: String?, newMode: String?, similarity: Int?,
        isBinary: Bool, isCombined: Bool, ignoresWhitespace: Bool = false, hunks: [DiffHunk], header: Data
    ) {
        self.change = change
        oldPathBytes = oldPath
        newPathBytes = newPath
        self.oldPath = oldPath.map { String(decoding: $0, as: UTF8.self) }
        self.newPath = newPath.map { String(decoding: $0, as: UTF8.self) }
        self.oldMode = oldMode
        self.newMode = newMode
        self.similarity = similarity
        self.isBinary = isBinary
        self.isCombined = isCombined
        self.ignoresWhitespace = ignoresWhitespace
        self.hunks = hunks
        self.header = header
    }

    /// The path to show: the new path, or the old one for a deleted file.
    public var path: String { newPath ?? oldPath ?? "" }
    public var isModeChange: Bool { oldMode != nil && newMode != nil && oldMode != newMode }
    public var additions: Int { hunks.reduce(0) { $0 + $1.lines.count { $0.kind == .added } } }
    public var deletions: Int { hunks.reduce(0) { $0 + $1.lines.count { $0.kind == .removed } } }

    /// The added and removed lines of hunk `hunk` (selecting them all stages or unstages the hunk).
    public func changedLineIDs(inHunk hunk: Int) -> [DiffLineID] {
        hunks[hunk].lines.indices.filter { hunks[hunk].lines[$0].isChange }.map { DiffLineID(hunk: hunk, line: $0) }
    }

    /// Every added and removed line of the file, in order.
    public var changedLineIDs: [DiffLineID] { hunks.indices.flatMap { changedLineIDs(inHunk: $0) } }
}

/// A read hit an object that is not in the repository. Reads block every transport, so a legitimate
/// partial clone (`--filter=blob:none`) cannot fetch it lazily: the UI offers the fetch as a user action,
/// run with the write environment (e.g. `git fetch` from the promisor remote).
public enum DiffReadError: Error, Equatable, Sendable {
    case missingObjects(stderrTail: String)
}

public enum DiffReader {
    /// The working tree against the index (unstaged changes). `env` must be the read environment built by
    /// `GitInvocation.readEnvironment` for this `cwd`; `paths` limits the diff (literal, root-relative);
    /// `context` sets the context lines (git's default 3 when nil; at least 1, since git apply misplaces a
    /// context-free hunk; a huge value gives the full file); `ignoringWhitespace` passes `-w` (a diff that only
    /// changed whitespace prints nothing; its hunks are for reading, not for building patches).
    /// Throws `GitError`, or `DiffReadError.missingObjects` on a partial clone.
    public static func unstaged(
        runner: GitRunner, cwd: URL, env: [String: String], paths: [String] = [], context: Int? = nil,
        ignoringWhitespace: Bool = false
    ) async throws -> [FileDiff] {
        try await load(
            .named("unstaged"), runner: runner, cwd: cwd, env: env, paths: paths, context: context,
            ignoringWhitespace: ignoringWhitespace)
    }

    /// The index against HEAD (staged changes; against the empty tree on an unborn branch).
    public static func staged(
        runner: GitRunner, cwd: URL, env: [String: String], paths: [String] = [], context: Int? = nil,
        ignoringWhitespace: Bool = false
    ) async throws -> [FileDiff] {
        try await load(
            .named("staged"), runner: runner, cwd: cwd, env: env, paths: paths, context: context,
            ignoringWhitespace: ignoringWhitespace)
    }

    /// A commit against its first parent (a root commit against the empty tree). A merge commit (and a stash)
    /// is diffed against its first parent too, so its files match the commit's file list: a combined diff
    /// (`--cc`) would drop every file the merge took from one side without edits.
    public static func commit(
        _ revision: String, runner: GitRunner, cwd: URL, env: [String: String], paths: [String] = [],
        context: Int? = nil, ignoringWhitespace: Bool = false
    ) async throws -> [FileDiff] {
        try await load(
            .commit(revision), runner: runner, cwd: cwd, env: env, paths: paths, context: context,
            ignoringWhitespace: ignoringWhitespace)
    }

    /// `base` against `head` (two commit-ishes), or against the working tree when `head` is nil. A worktree compare
    /// leaves untracked files out (`git diff <base>` only sees tracked ones). `paths` takes a rename's both paths.
    public static func compare(
        base: String, head: String?, runner: GitRunner, cwd: URL, env: [String: String], paths: [String] = [],
        context: Int? = nil, ignoringWhitespace: Bool = false
    ) async throws -> [FileDiff] {
        try await load(
            .compare(base: base, head: head), runner: runner, cwd: cwd, env: env, paths: paths, context: context,
            ignoringWhitespace: ignoringWhitespace)
    }

    /// The files `compare` diffs, as git's raw `--name-status -z` output (the app parses it like a commit's file
    /// list). Untracked files are not part of a worktree compare.
    public static func compareFiles(
        base: String, head: String?, runner: GitRunner, cwd: URL, env: [String: String]
    ) async throws -> Data {
        struct Request: Encodable {
            let base: String
            let head: GitInvocation.OrNull<String>
        }
        let request = Request(base: base, head: GitInvocation.OrNull(value: head))
        return try await run("diff.compare_files", request, runner: runner, cwd: cwd, env: env).bytes
    }

    /// The bytes of `path` (root-relative) at `revision`: a commit-ish such as a hash or `HEAD`, `""` for
    /// the index, or `":2"`/`":3"` for a conflict stage. Content is raw (no textconv, no filters).
    public static func file(
        at revision: String, path: String, runner: GitRunner, cwd: URL, env: [String: String]
    ) async throws -> Data {
        try await run(
            "diff.file", ["revision": revision, "path": path], runner: runner, cwd: cwd, env: env).bytes
    }

    /// Which diff `patchText` reads: the same ones as `staged`, `unstaged` and `commit`, plus
    /// `stagedAgainstParent`, the index against HEAD's parent: what an amend would commit, so the last commit's
    /// changes and the staged ones together (against the empty tree when HEAD is a root commit); and `branch`, what
    /// `head` changed since it left `base` (`<base>...<head>`, against their merge base), as a pull request shows it.
    public enum PatchSource: Sendable, Equatable {
        case staged, unstaged
        case commit(String)
        case stagedAgainstParent
        case branch(base: String, head: String)
    }

    /// A diff as patch text, read as the parsed loaders do (so with the same hardening): the AI prompts
    /// send the diff as text. Invalid UTF-8 shows as U+FFFD.
    public static func patchText(
        _ source: PatchSource, runner: GitRunner, cwd: URL, env: [String: String]
    ) async throws -> String {
        let source: DiffSource = switch source {
        case .staged: .named("staged")
        case .unstaged: .named("unstaged")
        case .commit(let revision): .commit(revision)
        case .stagedAgainstParent: .named("staged_against_parent")
        case .branch(let base, let head): .branch(base: base, head: head)
        }
        let patch = try await run("diff.patch_text", ["source": source], runner: runner, cwd: cwd, env: env)
        return String(decoding: patch.bytes, as: UTF8.self)
    }

    // MARK: Arguments

    /// Pins the output format against the repo's config (`color.*`, `diff.noprefix`, `diff.mnemonicPrefix`,
    /// `diff.relative`, `diff.renames`). The core has its own copy; this one is for the AI tools, whose git still runs
    /// from here.
    static let formatOptions = [
        "--no-color", "--no-ext-diff", "--no-textconv", "--src-prefix=a/", "--dst-prefix=b/", "--no-relative", "-M",
    ]

    /// No command uses it any more; it goes with `formatOptions`. `head` nil passes `base` only: git diffs it against
    /// the working tree, but not a submodule's, where the filters of its own config would run.
    public static func compareArguments(
        base: String, head: String?, paths: [String], context: Int?, ignoringWhitespace: Bool = false
    ) -> [String] {
        ["--literal-pathspecs", "diff"] + formatOptions + (context.map { ["-U\(max(1, $0))"] } ?? [])
            + (ignoringWhitespace ? ["-w"] : []) + (head == nil ? ["--ignore-submodules=dirty"] : []) + ["--end-of-options", base]
            + (head.map { [$0] } ?? []) + ["--"] + paths
    }

    // MARK: The core

    private static func load(
        _ source: DiffSource, runner: GitRunner, cwd: URL, env: [String: String], paths: [String], context: Int?,
        ignoringWhitespace: Bool
    ) async throws -> [FileDiff] {
        struct Request: Encodable {
            let source: DiffSource
            let paths: [String]
            let context: Int?
            let ignores_whitespace: Bool
        }
        let request = Request(
            source: source, paths: paths, context: context, ignores_whitespace: ignoringWhitespace)
        return try await run("diff.read", request, runner: runner, cwd: cwd, env: env).withView(files)
    }

    private struct Missing: Decodable { let stderr_tail: String }

    private static func run(
        _ name: String, _ fields: some Encodable, runner: GitRunner, cwd: URL, env: [String: String]
    ) async throws -> CoreMessage {
        do {
            return try await runner.runOp(name, fields, cwd: cwd, env: env)
        } catch let failure as CoreFailure {
            throw error(failure)
        }
    }

    /// What the readers throw for an error of the core.
    static func error(_ failure: CoreFailure) -> any Error {
        failure.kind == "missing_objects"
            ? DiffReadError.missingObjects(stderrTail: failure.fields(Missing.self)?.stderr_tail ?? "")
            : GitError.from(failure)
    }

    /// Parses `git diff`/`git diff-tree -p`/`--cc` output.
    static func parse(_ output: Data) -> [FileDiff] {
        RustCore.must { try RustCore.call(CoreMessage("diff.parse", [String: String](), bytes: output), files) }
    }

    /// The hunks of a patch that has no file header, only `@@` hunks (a code host's per-file `patch`); lines before
    /// the first hunk header are skipped.
    static func parseHunks(_ patch: Data) -> [DiffHunk] {
        RustCore.must {
            try RustCore.call(CoreMessage("diff.parse_hunks", [String: String](), bytes: patch)) { reply in
                (0..<reply.u32(at: 0)).map { hunk(reply, at: 8 + $0 * 36) }
            }
        }
    }

    /// In the order of the core's numbers.
    static let changes: [FileDiff.Change] = [.added, .deleted, .modified, .renamed, .copied]

    private static func files(_ reply: CoreView) -> [FileDiff] {
        (0..<reply.u32(at: 0)).map { file(reply, at: 8 + $0 * 60) }
    }

    private static func file(_ reply: CoreView, at offset: Int) -> FileDiff {
        let hunks = reply.u32(at: offset + 40)
        let flags = reply.u32(at: offset + 56)
        return FileDiff(
            change: changes[reply.u32(at: offset + 52)], oldPath: reply.dataIfAny(rangeAt: offset),
            newPath: reply.dataIfAny(rangeAt: offset + 8), oldMode: reply.textIfAny(rangeAt: offset + 16),
            newMode: reply.textIfAny(rangeAt: offset + 24), similarity: flags & 1 == 0 ? nil : reply.i32(at: offset + 48),
            isBinary: flags & 2 != 0, isCombined: flags & 4 != 0, ignoresWhitespace: flags & 8 != 0,
            hunks: (0..<reply.u32(at: offset + 44)).map { hunk(reply, at: hunks + $0 * 36) },
            header: reply.data(rangeAt: offset + 32))
    }

    private static func hunk(_ reply: CoreView, at offset: Int) -> DiffHunk {
        let lines = reply.u32(at: offset + 24)
        let columns = reply.u32(at: offset + 32)
        return DiffHunk(
            oldStart: reply.i32(at: offset), oldCount: reply.i32(at: offset + 4), newStart: reply.i32(at: offset + 8),
            newCount: reply.i32(at: offset + 12), section: reply.text(rangeAt: offset + 16),
            lines: (0..<reply.u32(at: offset + 28)).map { line(reply, at: lines + $0 * 20, columns: columns) })
    }

    private static func line(_ reply: CoreView, at offset: Int, columns: Int) -> DiffLine {
        let flags = reply.load(at: offset + 17, as: UInt8.self)
        let kind: DiffLine.Kind = switch reply.load(at: offset + 16, as: UInt8.self) {
        case 0: .context
        case 1: .added
        default: .removed
        }
        return DiffLine(
            kind: kind, content: reply.data(rangeAt: offset),
            oldLine: flags & 1 == 0 ? nil : reply.i32(at: offset + 8),
            newLine: flags & 2 == 0 ? nil : reply.i32(at: offset + 12), noNewlineAtEnd: flags & 4 != 0,
            combinedMarkers: columns == 0 ? nil : reply.text(at: reply.u32(at: offset) - columns, count: columns))
    }
}

/// The sources of diffs and patch files in histq_core.h.
enum DiffSource: Encodable {
    case named(String)
    case commit(String)
    case compare(base: String, head: String?)
    case branch(base: String, head: String)

    func encode(to encoder: any Encoder) throws {
        var container = encoder.singleValueContainer()
        switch self {
        case .named(let name): try container.encode(name)
        case .commit(let revision): try container.encode(["commit": revision])
        case .compare(let base, let head):
            try container.encode(["compare": ["base": base, "head": head].mapValues(GitInvocation.OrNull.init)])
        case .branch(let base, let head): try container.encode(["branch": ["base": base, "head": head]])
        }
    }
}

/// Paths as they stand in the header of a diff, where git may quote them.
enum PathQuoting {
    private struct Name: Decodable { let name: [Int]? }

    /// A header name as printed after `rename from`, `diff --cc`, ...: unquoted when it is quoted.
    static func name(_ bytes: Data) -> Data {
        call("diff.unquote", [String: String](), bytes) { try name($0) } ?? bytes
    }

    /// A `---`/`+++` name: nil for `/dev/null`, else unquoted, without the `a/`/`b/` prefix and without the
    /// TAB git appends to a name that contains a space.
    static func patchName(_ bytes: Data, prefix: String) -> Data? {
        call("diff.unquote", ["prefix": prefix], bytes) { try name($0) }
    }

    /// The two names of `diff --git <a> <b>` (after `diff --git `), without their prefixes; nil when ambiguous, as
    /// for two different names with no quotes.
    static func gitHeaderNames(_ rest: Data) -> (Data, Data)? {
        struct Names: Decodable { let names: [[Int]]? }
        return call("diff.header_names", [String: String](), rest) { reply in
            try reply.decode(Names.self).names.map { (reply.data($0[0]), reply.data($0[1])) }
        }
    }

    private static func name(_ reply: CoreView) throws -> Data? {
        try reply.decode(Name.self).name.map(reply.data)
    }

    private static func call<R>(
        _ name: String, _ request: [String: String], _ bytes: Data, _ read: (CoreView) throws -> R
    ) -> R {
        RustCore.must { try RustCore.call(CoreMessage(name, request, bytes: bytes), read) }
    }
}

extension CoreView {
    func i32(at offset: Int) -> Int { Int(load(at: offset, as: Int32.self)) }

    /// The bytes whose RANGE is at `offset`.
    func data(rangeAt offset: Int) -> Data { data([u32(at: offset), u32(at: offset + 4)]) }

    /// The same, nil when there are none, which is not the same as an empty text.
    func dataIfAny(rangeAt offset: Int) -> Data? { u32(at: offset) == 0 ? nil : data(rangeAt: offset) }

    /// The bytes of a RANGE in the JSON.
    func data(_ range: [Int]) -> Data {
        let end = range[0] + range[1]
        precondition(range[0] >= 0 && range[1] >= 0 && end <= bytes.count, "bytes outside the core's reply")
        return Data(bytes[range[0]..<end])
    }
}
