// One conflicted path for the conflict editor, loaded by the Rust core (core/histq-core/src/merge.rs): which index
// stages exist (`git ls-files -u`), their bytes (`:1` base, `:2` A, `:3` B) and the A/B labels the caller supplies
// (RepoState knows them, swapped during a rebase). Both sides present gives a text merge (add/add has no base) unless a
// stage holds a NUL byte (binary: a take A / take B chooser); a side missing gives the keep/delete chooser. With a size
// limit, a stage over it is not read at all (its size comes from `git cat-file -s`): the chooser reads the kept stage
// when clicked.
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
        struct Request: Encodable {
            let path: String
            let size_limit: Int?
        }
        do {
            let request = Request(path: path, size_limit: sizeLimit)
            let reply = try await runner.runOp("merge.source", request, cwd: cwd, env: env)
            let content = try reply.decode(Reply.self).content(reply)
            return ConflictSource(path: path, labels: labels, content: content)
        } catch let failure as CoreFailure {
            throw switch failure.kind {
            case "not_conflicted": ConflictSourceError.notConflicted(path: path)
            case "unreadable_size":
                ConflictSourceError.unreadableSize(object: failure.fields([String: String].self)?["object"] ?? "")
            default: DiffReader.error(failure)
            }
        }
    }

    /// CONTENT of histq_core.h: one of its fields.
    private struct Reply: Decodable {
        /// RANGEs of the byte section.
        struct Stages: Decodable { let base, a, b: [Int]? }
        struct TooLarge: Decodable {
            let size: Int
            let stages: Set<Int>
        }

        let text, binary, modify_delete: Stages?
        let too_large: TooLarge?

        func content(_ reply: CoreMessage) -> Content {
            if let too_large { return .tooLarge(too_large.size, stages: too_large.stages) }
            return reply.withView { view in
                let stages = (text ?? binary ?? modify_delete)!
                let base = stages.base.map(view.data)
                let a = stages.a.map(view.data)
                let b = stages.b.map(view.data)
                guard modify_delete == nil else { return .modifyDelete(base: base, a: a, b: b) }
                return text == nil ? .binary(base: base, a: a!, b: b!) : .text(base: base, a: a!, b: b!)
            }
        }
    }

    /// The bytes of stage `stage` (1 base, 2 A, 3 B) of `path`: what a too-large conflict's chooser keeps. Throws when
    /// git can't read it (never nil: a missing side is not an empty file).
    public static func stage(
        _ stage: Int, path: String, runner: GitRunner, cwd: URL, env: [String: String]
    ) async throws -> Data {
        try await DiffReader.file(at: ":\(stage)", path: path, runner: runner, cwd: cwd, env: env)
    }
}
