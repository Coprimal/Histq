// Patch files: exports (one or several commits as a mail series, the working tree's changes, one file) and the
// read side of applying one (input validation and a preview of what it touches and whether it applies).
//
// Every command is a read: `env` is the read environment of `cwd`, and `cwd` must be the worktree's top level
// (`git apply` run from a subfolder silently skips the paths outside it). The Rust core
// (core/histq-core/src/diff/patch_file.rs) runs git and has the rules. A patch to preview is untrusted input:
// `validate` first.
import Foundation

public enum PatchFile {
    /// The largest patch accepted (20 MB). The app checks a file's size against it before reading it.
    public static let maxBytes = 20 * 1024 * 1024

    public enum InputError: Error, Equatable, Sendable {
        /// Larger than `maxBytes`.
        case tooLarge
        /// Holds NUL bytes, so it is not a text patch.
        case notText
        /// Has no `diff --git` line and no `---`/`+++` pair.
        case noDiff
        /// The export came out empty (no changes, or a merge commit, which `format-patch` skips).
        case nothingToExport

        /// A sentence for the UI.
        public var message: String {
            switch self {
            case .tooLarge: "The patch is larger than \(PatchFile.maxBytes / 1024 / 1024) MB."
            case .notText: "This is not a text patch."
            case .noDiff: "This text has no diff in it."
            case .nothingToExport: "There are no changes to put in a patch."
            }
        }
    }

    // MARK: Input

    /// `data` checked as a patch to apply: at most `maxBytes`, no NUL byte, a `diff --git` line or a `---` line
    /// followed by a `+++` line. Returned with a final newline added when it lacks one (git reads a patch without
    /// it as corrupt).
    public static func validate(_ data: Data) throws -> Data {
        struct Reply: Decodable { let needs_newline: Bool }
        do {
            let needsNewline = try RustCore.call(
                CoreMessage("patch_file.validate", [String: String](), bytes: data)
            ) { try $0.decode(Reply.self).needs_newline }
            return needsNewline ? data + [UInt8(ascii: "\n")] : data
        } catch {
            throw Self.error(from: error)
        }
    }

    /// The patch is a mail series (`format-patch` output): its first line is `From <object id> `.
    public static func isMailbox(_ data: Data) -> Bool { mails(data).is_mailbox }

    /// The number of mails in a series (lines `From <object id> `).
    public static func mailCount(_ data: Data) -> Int { mails(data).mail_count }

    private struct Mails: Decodable {
        let is_mailbox: Bool
        let mail_count: Int
    }

    private static func mails(_ data: Data) -> Mails {
        RustCore.must {
            try RustCore.call(CoreMessage("patch_file.mails", [String: String](), bytes: data)) { try $0.decode() }
        }
    }

    // MARK: Exports

    /// `hashes` as a mail series, for `git am`: given in graph order (newest first), written oldest first, whether or
    /// not they follow each other. Merge commits are left out by git (the caller refuses them).
    public static func commits(
        _ hashes: [String], runner: GitRunner, cwd: URL, env: [String: String]
    ) async throws -> Data {
        try await run(
            "patch_file.commits", ["hashes": hashes], hashes: hashes, runner: runner, cwd: cwd, env: env).bytes
    }

    /// Which working tree changes `workingTree` exports.
    public enum WorkingTreePart: String, Sendable, Hashable {
        /// The working tree against the index, plus the untracked files.
        case unstaged
        /// The index against HEAD.
        case staged
        /// The working tree against HEAD (against the empty tree on an unborn branch), plus the untracked files.
        case all
    }

    /// The working tree's `part` as a patch. `untracked` (root-relative paths) are added as new files for
    /// `.unstaged` and `.all`.
    public static func workingTree(
        _ part: WorkingTreePart, untracked: [String], runner: GitRunner, cwd: URL, env: [String: String]
    ) async throws -> Data {
        struct Request: Encodable {
            let part: String
            let untracked: [String]
        }
        let request = Request(part: part.rawValue, untracked: untracked)
        return try await run("patch_file.working_tree", request, runner: runner, cwd: cwd, env: env).bytes
    }

    /// Where `file` takes a file's change from.
    public enum FileSource: Sendable, Hashable {
        case unstaged, staged, untracked
        /// The change the commit made, as a mail with its message.
        case commit(String)
    }

    /// One file's change as a patch; `originalPath` is a rename's old path (both are root-relative).
    public static func file(
        path: String, originalPath: String?, source: FileSource, runner: GitRunner, cwd: URL, env: [String: String]
    ) async throws -> Data {
        struct Request: Encodable {
            let path: String
            let original_path: GitInvocation.OrNull<String>
            let source: DiffSource
        }
        let (sent, hashes): (DiffSource, [String]) = switch source {
        case .unstaged: (.named("unstaged"), [])
        case .staged: (.named("staged"), [])
        case .untracked: (.named("untracked"), [])
        case .commit(let hash): (.commit(hash), [hash])
        }
        let request = Request(path: path, original_path: GitInvocation.OrNull(value: originalPath), source: sent)
        return try await run("patch_file.file", request, hashes: hashes, runner: runner, cwd: cwd, env: env).bytes
    }

    // MARK: Preview

    /// What `data` (a validated patch) touches and whether it applies to the working tree.
    public static func preview(
        _ data: Data, runner: GitRunner, cwd: URL, env: [String: String]
    ) async throws -> PatchPreview {
        struct Request: Encodable {
            let links = "inside"
            let path_rules = GitInvocation.Platform().path_rules
        }
        struct Reply: Decodable {
            struct File: Decodable {
                let path: String
                let additions: Int
                let deletions: Int
                let is_binary: Bool
            }
            let files: [File]
            let verdict: PatchPreview.Verdict.Reply
            let is_mailbox: Bool
            let mail_count: Int
        }
        let reply: Reply = try await run(
            "patch_file.preview", Request(), bytes: data, runner: runner, cwd: cwd, env: env).decode()
        return PatchPreview(
            files: reply.files.map {
                PatchPreview.File(
                    path: $0.path, additions: $0.additions, deletions: $0.deletions, isBinary: $0.is_binary)
            },
            verdict: reply.verdict.verdict, isMailbox: reply.is_mailbox, mailCount: reply.mail_count)
    }

    // MARK: The core

    /// `hashes`: those of the request, one of which an error can name.
    private static func run(
        _ name: String, _ fields: some Encodable, bytes: Data = Data(), hashes: [String] = [], runner: GitRunner,
        cwd: URL, env: [String: String]
    ) async throws -> CoreMessage {
        do {
            return try await runner.runOp(name, fields, bytes: bytes, cwd: cwd, env: env)
        } catch {
            throw Self.error(from: error, hashes: hashes)
        }
    }

    private static func error(from error: any Error, hashes: [String] = []) -> any Error {
        struct Invalid: Decodable { let index: Int }
        guard let failure = error as? CoreFailure else { return error }
        return switch failure.kind {
        case "patch_too_large": InputError.tooLarge
        case "not_text": InputError.notText
        case "no_diff": InputError.noDiff
        case "nothing_to_export": InputError.nothingToExport
        // The merge drivers of the config, which a preview turns off.
        case "listing_malformed": GitInvocation.ReadSafetyError.configListingMalformed
        case "invalid_object_id":
            GitOperationError.invalidObjectID(failure.fields(Invalid.self).map { hashes[$0.index] } ?? "")
        default: GitError.from(failure)
        }
    }
}

/// What a patch would do: the files it touches and whether it applies to the working tree.
public struct PatchPreview: Sendable, Equatable {
    public struct File: Sendable, Hashable {
        /// Root-relative; a rename's new path.
        public var path: String
        public var additions: Int
        public var deletions: Int
        public var isBinary: Bool

        public init(path: String, additions: Int, deletions: Int, isBinary: Bool) {
            self.path = path
            self.additions = additions
            self.deletions = deletions
            self.isBinary = isBinary
        }
    }

    public enum Verdict: Sendable, Equatable {
        /// `git apply` applies it as it is.
        case clean
        /// Only a 3-way merge applies it (the result may still conflict).
        case threeWay
        /// It does not apply; git's message.
        case fails(String)
    }

    /// In patch order, each file once (summed over a series).
    public let files: [File]
    public let verdict: Verdict
    /// A mail series (`format-patch` output), which can also be applied as commits.
    public let isMailbox: Bool
    /// The number of mails (0 for a plain diff).
    public let mailCount: Int
}

extension PatchPreview.Verdict {
    /// The VERDICT of histq_core.h.
    fileprivate struct Reply: Decodable {
        let verdict: PatchPreview.Verdict

        init(from decoder: any Decoder) throws {
            let container = try decoder.singleValueContainer()
            if let name = try? container.decode(String.self) {
                verdict = name == "clean" ? .clean : .threeWay
            } else {
                verdict = .fails(try container.decode([String: String].self)["fails"] ?? "")
            }
        }
    }
}
