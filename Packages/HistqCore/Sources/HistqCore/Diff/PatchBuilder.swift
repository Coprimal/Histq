// Builds a patch for selected lines of a FileDiff and applies it to the index or the working tree: stage, unstage,
// discard, or revert lines of a commit. The Rust core (core/histq-core/src/diff/patch.rs) has the rules and runs git.
import Foundation

public enum PatchBuilder {
    public enum Action: String, Sendable, Hashable {
        /// Applies selected lines of an unstaged diff (index → working tree) to the index.
        case stage
        /// Removes selected lines of a staged diff (HEAD → index) from the index.
        case unstage
        /// Reverts selected lines of an unstaged diff in the working tree.
        case discard
        /// Reverts selected lines of a commit's diff in the working tree: always the lines alone (a plain
        /// modification header), never the commit's add, delete or rename of the file.
        case revert
    }

    public enum BuildError: Error, Equatable, Sendable {
        /// Binary files have no lines to select.
        case binaryFile
        /// A merge's combined diff is read-only.
        case combinedDiff
        /// A diff read with whitespace ignored is read-only: its lines need not match the file.
        case whitespaceFiltered
        /// No added or removed line is selected (a mode-only change has none).
        case emptySelection
    }

    /// The patch that applies the selected added and removed lines of `file` (ids from `file.hunks`;
    /// context ids are ignored) for `action`. When every changed line is selected the file's own header is
    /// kept (so a new, deleted, renamed or mode-changed file is staged or unstaged as a whole); otherwise
    /// the header is a plain modification of the path that exists on the side being patched.
    public static func patch(for file: FileDiff, selecting selection: Set<DiffLineID>, action: Action) throws -> Data {
        do {
            return try RustCore.call(request(file, selection, action)) { Data($0.bytes) }
        } catch let failure as CoreFailure {
            switch failure.kind {
            case "binary_file": throw BuildError.binaryFile
            case "combined_diff": throw BuildError.combinedDiff
            case "whitespace_filtered": throw BuildError.whitespaceFiltered
            case "empty_selection": throw BuildError.emptySelection
            // Numbers that git never writes.
            default: throw failure
            }
        }
    }

    /// Applies `patch` for `action` with git apply. This is a write: `env` must be the
    /// write environment, and it takes the runner's `mutate` lane itself, so never call it from inside a
    /// `mutate` body of the same runner (that deadlocks). Throws `GitError` when the patch does not apply.
    public static func apply(
        _ patch: Data, action: Action, runner: GitRunner, cwd: URL, env: [String: String]
    ) async throws {
        struct Request: Encodable {
            let action: String
            /// Only for "refuse".
            let paths: [String] = []
            let links = "inside"
            let path_rules = GitInvocation.Platform().path_rules
        }
        _ = try await runner.mutate {
            do {
                _ = try await runner.runOp(
                    "patch.apply", Request(action: action.rawValue), bytes: patch, cwd: cwd, env: env,
                    timeout: .seconds(60))
            } catch {
                throw GitError.from(error)
            }
        }
    }

    /// "patch.build" with `file` as a DIFF of histq_core.h that has only what goes into a patch: no modes, sections and
    /// line numbers.
    private static func request(
        _ file: FileDiff, _ selection: Set<DiffLineID>, _ action: Action
    ) throws -> CoreMessage {
        struct Request: Encodable {
            let action: String
            let selected: [Int]
        }
        let hunksAt = 8 + 60
        var linesAt = hunksAt + file.hunks.count * 36
        let textsAt = linesAt + file.hunks.reduce(0) { $0 + $1.lines.count } * 20
        var records: [UInt32] = [1, 0]
        var texts = Data()
        func put(_ numbers: Int...) {
            for number in numbers { records.append(UInt32(truncatingIfNeeded: number)) }
        }
        func put(_ text: Data?) {
            guard let text else { return put(0, 0) }
            put(textsAt + texts.count, text.count)
            texts.append(text)
        }

        put(file.oldPathBytes)
        put(file.newPathBytes)
        put(0, 0, 0, 0)
        put(file.header)
        put(hunksAt, file.hunks.count, 0, DiffReader.changes.firstIndex(of: file.change)!)
        put((file.isBinary ? 2 : 0) | (file.isCombined ? 4 : 0) | (file.ignoresWhitespace ? 8 : 0))
        for hunk in file.hunks {
            put(hunk.oldStart, hunk.oldCount, hunk.newStart, hunk.newCount, 0, 0, linesAt, hunk.lines.count, 0)
            linesAt += hunk.lines.count * 20
        }
        for line in file.hunks.lazy.flatMap(\.lines) {
            put(line.content)
            let kind = line.kind == .context ? 0 : line.kind == .added ? 1 : 2
            put(0, 0, kind | (line.noNewlineAtEnd ? 4 << 8 : 0))
        }
        let selectedAt = textsAt + texts.count
        precondition(selectedAt <= UInt32.max, "a diff of 4 GB")

        var bytes = records.withUnsafeBytes { Data($0) }
        bytes.append(texts)
        let selected = selection.flatMap { [$0.hunk, $0.line].map { UInt32(truncatingIfNeeded: $0) } }
        selected.withUnsafeBytes { bytes.append(contentsOf: $0) }
        return try CoreMessage(
            "patch.build", Request(action: action.rawValue, selected: [selectedAt, selected.count * 4]), bytes: bytes)
    }
}
