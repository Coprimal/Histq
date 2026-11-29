// Loads one conflicted path for the conflict editor: which index stages exist (`git ls-files -u`), their
// bytes (`:1` base, `:2` A, `:3` B) and the A/B labels the caller supplies (RepoState knows them, swapped
// during a rebase). Both sides present gives a text merge (add/add has no base) unless a stage holds a NUL
// byte (binary: a take A / take B chooser); a side missing gives the keep/delete chooser. With a size limit, a stage
// over it is not read at all (its size comes from `git cat-file -s`): the chooser reads the kept stage when clicked.
import Foundation

/// The names shown on panes A and B (e.g. a branch name; during a rebase A = upstream, B = the commit
/// being replayed).
public struct ConflictLabels: Sendable, Hashable {
    public var a: String
    public var b: String

    public init(a: String, b: String) {
        self.a = a
        self.b = b
    }
}

public enum ConflictSourceError: Error, Equatable, Sendable {
    /// The path has no unmerged index entries.
    case notConflicted(path: String)
    /// `git cat-file -s` printed no size for a stage's blob.
    case unreadableSize(object: String)
}

public struct ConflictSource: Sendable, Hashable {
    public enum Content: Sendable, Hashable {
        /// Both sides have the file (UU, or AA with `base` nil): the 3-way editor.
        case text(base: Data?, a: Data, b: Data)
        /// Both sides have the file but a stage contains a NUL byte (treated as binary): no line merge, a
        /// take A / take B chooser.
        case binary(base: Data?, a: Data, b: Data)
        /// At least one side deleted the file (UD, DU, AU, UA, DD): a keep/delete chooser. nil = absent
        /// on that side.
        case modifyDelete(base: Data?, a: Data?, b: Data?)
        /// A stage is over the size limit (its size in bytes, the largest stage's): no stage was read. `stages` holds
        /// the stage numbers that exist (1 base, 2 A, 3 B), so the chooser knows whether a side deleted the file.
        case tooLarge(Int, stages: Set<Int>)
    }

    /// Root-relative path.
    public let path: String
    public let labels: ConflictLabels
    public let content: Content

    public init(path: String, labels: ConflictLabels, content: Content) {
        self.path = path
        self.labels = labels
        self.content = content
    }

    /// The 3-way merge for a text conflict; nil for binary and modify/delete.
    public func merge() -> ThreeWayMerge? {
        guard case .text(let base, let a, let b) = content else { return nil }
        return ThreeWayMerge(base: base, a: a, b: b)
    }

    /// Reads the stages of `path` (root-relative). `env` must be the read environment for `cwd`. `sizeLimit`: when a
    /// stage is larger (bytes), no stage is read and the content is `.tooLarge`; the sizes are read first.
    public static func load(
        path: String, labels: ConflictLabels, runner: GitRunner, cwd: URL, env: [String: String], sizeLimit: Int? = nil
    ) async throws -> ConflictSource {
        let result = try await runner.run(stagesArguments(path: path), cwd: cwd, env: env)
        let objects = parseStageObjects(result.stdout, path: path)
        guard !objects.isEmpty else { throw ConflictSourceError.notConflicted(path: path) }
        let stages = Set(objects.keys)
        if let sizeLimit {
            let size = try await largestSize(objects.values, runner: runner, cwd: cwd, env: env)
            if size > sizeLimit {
                return ConflictSource(path: path, labels: labels, content: .tooLarge(size, stages: stages))
            }
        }
        func blob(_ stage: Int) async throws -> Data? {
            guard stages.contains(stage) else { return nil }
            try Task.checkCancellation()
            return try await DiffReader.file(at: ":\(stage)", path: path, runner: runner, cwd: cwd, env: env)
        }
        let base = try await blob(1)
        let a = try await blob(2)
        let b = try await blob(3)
        if let a, let b {
            let isBinary = [base, a, b].contains { $0?.contains(0) == true }
            let content: Content = isBinary ? .binary(base: base, a: a, b: b) : .text(base: base, a: a, b: b)
            return ConflictSource(path: path, labels: labels, content: content)
        }
        return ConflictSource(path: path, labels: labels, content: .modifyDelete(base: base, a: a, b: b))
    }

    /// The bytes of stage `stage` (1 base, 2 A, 3 B) of `path`: what a too-large conflict's chooser keeps. Throws when
    /// git can't read it (never nil: a missing side is not an empty file).
    public static func stage(
        _ stage: Int, path: String, runner: GitRunner, cwd: URL, env: [String: String]
    ) async throws -> Data {
        try await DiffReader.file(at: ":\(stage)", path: path, runner: runner, cwd: cwd, env: env)
    }

    /// The largest of the blobs' sizes (`git cat-file -s`, one per blob, run together). A failed read throws: a size
    /// taken as 0 would let a huge file through the limit.
    private static func largestSize(
        _ objects: some Collection<String>, runner: GitRunner, cwd: URL, env: [String: String]
    ) async throws -> Int {
        try await withThrowingTaskGroup(of: Int.self) { group in
            for object in objects {
                group.addTask {
                    let result = try await runner.run(["cat-file", "-s", object], cwd: cwd, env: env)
                    guard let size = Int(result.text.trimmingCharacters(in: .whitespacesAndNewlines)) else {
                        throw ConflictSourceError.unreadableSize(object: object)
                    }
                    return size
                }
            }
            return try await group.reduce(0, max)
        }
    }

    static func stagesArguments(path: String) -> [String] {
        ["--literal-pathspecs", "ls-files", "-u", "-z", "--", path]
    }

    /// Each stage of `path` in `ls-files -u -z` output (`<mode> <object> <stage>\t<path>\0`) and its blob's object id.
    static func parseStageObjects(_ data: Data, path: String) -> [Int: String] {
        var objects: [Int: String] = [:]
        for record in data.split(separator: 0) {
            guard let tab = record.firstIndex(of: 0x09),
                record[(tab + 1)...].elementsEqual(path.utf8) // bytes: a directory pathspec also lists its files
            else { continue }
            let fields = String(decoding: record[..<tab], as: UTF8.self).split(separator: " ")
            guard fields.count == 3, let stage = Int(fields[2]) else { continue }
            objects[stage] = String(fields[1])
        }
        return objects
    }
}
