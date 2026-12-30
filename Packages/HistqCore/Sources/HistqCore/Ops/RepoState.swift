// What the repository is in the middle of (a stopped merge, rebase, cherry-pick, revert or `git am`), its conflicted
// paths and the names of the conflict editor's A and B panes, read by the Rust core. During a rebase git replays the
// branch's commits on top of the upstream, so stage :2 ("ours", pane A) is the upstream and stage :3 ("theirs", pane B)
// is the commit being replayed: the labels follow the stages, not the checked-out branch.
import Foundation

public struct RepoState: Sendable, Equatable {
    public enum Operation: String, Sendable, Equatable, Decodable {
        case none, merge, rebase, cherryPick, revert, am
    }

    public let operation: Operation
    /// Root-relative paths of the whole worktree with unmerged index entries, in index order (also set after a
    /// conflicting `stash pop`/`apply`, where `operation` is `.none`).
    public let conflictedPaths: [String]
    /// Pane A = stage :2, pane B = stage :3. Merge: the current branch / the merged ref. Rebase: the
    /// upstream (`onto`) / the commit being replayed. Cherry-pick and revert: the current branch / the
    /// picked (reverted) commit. Am: the current branch / "Patch N/M: <subject>". No operation: the current
    /// branch / "Incoming".
    public let labels: ConflictLabels

    public init(operation: Operation, conflictedPaths: [String], labels: ConflictLabels) {
        self.operation = operation
        self.conflictedPaths = conflictedPaths
        self.labels = labels
    }

    public var isOperationInProgress: Bool { operation != .none }

    /// Reads the state of the worktree at `cwd`. `env` must be the read environment for `cwd`.
    public static func read(runner: GitRunner, cwd: URL, env: [String: String]) async throws -> RepoState {
        struct State: Decodable {
            struct Labels: Decodable { let a, b: String }
            let operation: Operation?
            let conflicted_paths: [String]
            let labels: Labels
        }
        let state: State = try await reply(all: true, runner: runner, cwd: cwd, env: env).decode()
        return RepoState(
            operation: state.operation ?? Operation.none, conflictedPaths: state.conflicted_paths,
            labels: ConflictLabels(a: state.labels.a, b: state.labels.b))
    }

    /// The operation in progress alone, as `read` finds it, in one git process (`read` takes three or more): for
    /// callers that need neither its labels nor the conflicted paths.
    public static func readOperation(runner: GitRunner, cwd: URL, env: [String: String]) async throws -> Operation {
        struct State: Decodable { let operation: Operation? }
        let state: State = try await reply(all: false, runner: runner, cwd: cwd, env: env).decode()
        return state.operation ?? Operation.none
    }

    // MARK: - Helpers

    /// `all`: with the conflicted paths and the labels, else the operation alone.
    private static func reply(
        all: Bool, runner: GitRunner, cwd: URL, env: [String: String]
    ) async throws -> CoreMessage {
        try await GitOperations(runner: runner, cwd: cwd, env: env)
            .runOp("repo_state.read", ["conflicts": all, "labels": all])
    }

    /// The files and folders whose presence `readOperation` reads as an operation in progress (`rebase-apply/applying`,
    /// a `git am`, lives inside `rebase-apply`): none of them present means none is in progress.
    static let operationMarkers = ["MERGE_HEAD", "rebase-merge", "rebase-apply", "CHERRY_PICK_HEAD", "REVERT_HEAD"]

    /// Unique paths of `ls-files -u -z` records (`<mode> <object> <stage>\t<path>\0`), in order.
    static func conflictedPaths(runner: GitRunner, cwd: URL, env: [String: String]) async throws -> [String] {
        let result = try await runner.run(["--literal-pathspecs", "ls-files", "-u", "-z"], cwd: cwd, env: env)
        var seen = Set<String>()
        var paths: [String] = []
        for record in result.stdout.split(separator: 0) {
            guard let tab = record.firstIndex(of: 0x09) else { continue }
            let path = String(decoding: record[(tab + 1)...], as: UTF8.self)
            if seen.insert(path).inserted { paths.append(path) }
        }
        return paths
    }
}
