// Reads `git blame --porcelain` of one file, at a commit or of the working tree, as runs of consecutive lines
// that come from the same commit; or streams `git blame --incremental` (no text) onto the file's own lines.
import Foundation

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
    public static func resolveArguments(_ revision: String) -> [String] {
        ["rev-parse", "--verify", "--end-of-options", "\(revision)^{commit}"]
    }

    /// No `--end-of-options`: after it, git 2.54 blame reads `--` as a path (`fatal: bad revision`). `commit`
    /// is always an object ID `resolve` checked, so it can never be read as an option.
    public static func blameArguments(path: String, commit: String?) -> [String] {
        ["blame", "--porcelain", "--no-textconv"] + (commit.map { [$0] } ?? []) + ["--", path]
    }

    /// `blameArguments` with `--incremental`: groups as git finds them, without the lines' text.
    public static func incrementalArguments(path: String, commit: String?) -> [String] {
        ["blame", "--incremental", "--no-textconv"] + (commit.map { [$0] } ?? []) + ["--", path]
    }

    /// The lines of a file's bytes as blame numbers them: split on `\n` only (a `\r` stays in its line), empty lines
    /// kept, none after a final newline; invalid UTF-8 shows as U+FFFD.
    public static func lines(of data: Data) -> [String] {
        var pieces = data.split(separator: UInt8(ascii: "\n"), omittingEmptySubsequences: false)
        if data.last == UInt8(ascii: "\n") || data.isEmpty { pieces.removeLast() }
        return pieces.map { String(decoding: $0, as: UTF8.self) }
    }

    /// `read`'s blame as `git blame --incremental` finds it, in batches: the groups parsed since the last batch once
    /// `interval` has passed since it (or since the start, checked as each group completes), the rest at the end. Same
    /// `env` rules and errors as `read`; the stream throws `GitError` when git fails. Ending the iteration early stops
    /// git; a cancelled consumer's loop ends without an error.
    public static func batches(
        _ path: String, revision: String? = nil, runner: GitRunner, cwd: URL, env: [String: String],
        interval: Duration = .milliseconds(100)
    ) -> AsyncThrowingStream<[BlameChunk], Error> {
        let (stream, continuation) = AsyncThrowingStream.makeStream(of: [BlameChunk].self)
        let task = Task {
            do {
                var commit: String?
                if let revision {
                    commit = try await resolve(revision, runner: runner, cwd: cwd, env: env)
                }
                var parser = BlameIncrementalParser()
                var batch: [BlameChunk] = []
                let clock = ContinuousClock()
                var last = clock.now
                let lines = await runner.stream(incrementalArguments(path: path, commit: commit), cwd: cwd, env: env)
                for try await line in lines where line.source == .stdout {
                    guard let chunk = parser.feed(line.text) else { continue }
                    batch.append(chunk)
                    if clock.now - last >= interval {
                        continuation.yield(batch)
                        batch.removeAll(keepingCapacity: true)
                        last = clock.now
                    }
                }
                try Task.checkCancellation()
                if !batch.isEmpty { continuation.yield(batch) }
                continuation.finish()
            } catch {
                continuation.finish(throwing: error)
            }
        }
        continuation.onTermination = { _ in task.cancel() }
        return stream
    }

    /// The blame of `path` (root-relative) at `revision` (any commit-ish), or of the working tree when nil, so
    /// uncommitted lines show as "Not Committed Yet". `env` must be the read environment built by
    /// `GitInvocation.readEnvironment` for this `cwd`, which blanks the repo's filter and textconv commands, so a
    /// working tree blame never runs a filter. Throws `GitError`; a failure is never retried with another
    /// environment.
    public static func read(
        _ path: String, revision: String? = nil, runner: GitRunner, cwd: URL, env: [String: String]
    ) async throws -> [BlameGroup] {
        var commit: String?
        if let revision {
            commit = try await resolve(revision, runner: runner, cwd: cwd, env: env)
        }
        return parse(try await runner.run(blameArguments(path: path, commit: commit), cwd: cwd, env: env).stdout)
    }

    private static func resolve(_ revision: String, runner: GitRunner, cwd: URL, env: [String: String])
        async throws -> String
    {
        let oid = try await runner.run(resolveArguments(revision), cwd: cwd, env: env).text
            .trimmingCharacters(in: .newlines)
        guard GitOperations.isObjectID(oid) else {
            throw GitError.other(exit: 1, stderrTail: "Not a commit: \(revision)")
        }
        return oid
    }

    /// Porcelain gives each line a `<hash> <original> <final>[ <count>]` header, the commit's `key value`
    /// lines only the first time the commit shows up, then the line's text after a TAB.
    static func parse(_ output: Data) -> [BlameGroup] {
        struct Info {
            var author = ""
            var time: TimeInterval = 0
            var summary = ""
        }
        var infos: [String: Info] = [:]
        var runs: [(hash: String, lines: [BlameGroup.Line])] = []
        var hash: String?
        var original = 0
        var final = 0
        for raw in output.split(separator: UInt8(ascii: "\n")) {
            if raw.first == UInt8(ascii: "\t") {
                guard let current = hash else { continue }
                let line = BlameGroup.Line(
                    originalLine: original, finalLine: final, text: String(decoding: raw.dropFirst(), as: UTF8.self))
                if runs.last?.hash == current {
                    runs[runs.count - 1].lines.append(line)
                } else {
                    runs.append((current, [line]))
                }
                hash = nil
                continue
            }
            let text = String(decoding: raw, as: UTF8.self)
            guard let space = text.firstIndex(of: " ") else { continue }
            let key = String(text[..<space])
            let value = String(text[text.index(after: space)...])
            if hash == nil {
                let numbers = value.split(separator: " ")
                guard LogParser.isHash(Substring(key)), numbers.count >= 2,
                      let originalLine = Int(numbers[0]), let finalLine = Int(numbers[1])
                else { continue }
                hash = key
                original = originalLine
                final = finalLine
                continue
            }
            guard let current = hash else { continue }
            switch key {
            case "author": infos[current, default: Info()].author = value
            case "author-time": infos[current, default: Info()].time = TimeInterval(value) ?? 0
            case "summary": infos[current, default: Info()].summary = value
            default: break
            }
        }
        return runs.map { run in
            let info = infos[run.hash] ?? Info()
            return BlameGroup(
                hash: run.hash, authorName: info.author, authorDate: Date(timeIntervalSince1970: info.time),
                summary: info.summary, lines: run.lines)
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

/// Reads `git blame --incremental` a line at a time: a `<hash> <original> <final> <count>` header opens a group, the
/// commit's `key value` lines follow only the first time the commit shows up (later groups of it reuse them), and a
/// `filename` line closes the group.
struct BlameIncrementalParser {
    private struct Info {
        var author = ""
        var time: TimeInterval = 0
        var summary = ""
    }

    private var infos: [String: Info] = [:]
    private var open: (hash: String, original: Int, final: Int, count: Int)?

    /// Feeds one line; the group it closes, if any.
    mutating func feed(_ line: String) -> BlameChunk? {
        guard let space = line.firstIndex(of: " ") else { return nil }
        let key = String(line[..<space])
        let value = line[line.index(after: space)...]
        guard let group = open else {
            // Only a header opens a group, so a commit's `summary` can never be read as one.
            let numbers = value.split(separator: " ")
            guard LogParser.isHash(Substring(key)), numbers.count == 3, let original = Int(numbers[0]),
                  let final = Int(numbers[1]), let count = Int(numbers[2])
            else { return nil }
            open = (key, original, final, count)
            return nil
        }
        switch key {
        case "author": infos[group.hash, default: Info()].author = String(value)
        case "author-time": infos[group.hash, default: Info()].time = TimeInterval(value) ?? 0
        case "summary": infos[group.hash, default: Info()].summary = String(value)
        case "filename":
            open = nil
            let info = infos[group.hash] ?? Info()
            return BlameChunk(
                hash: group.hash, authorName: info.author, authorDate: Date(timeIntervalSince1970: info.time),
                summary: info.summary, originalLine: group.original, finalLine: group.final, count: group.count)
        default: break
        }
        return nil
    }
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
