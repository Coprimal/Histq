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
        let state: State = try await GitOperations(runner: runner, cwd: cwd, env: env)
            .runOp("repo_state.read", ["conflicts": true, "labels": true]).decode()
        return RepoState(
            operation: state.operation ?? Operation.none, conflictedPaths: state.conflicted_paths,
            labels: ConflictLabels(a: state.labels.a, b: state.labels.b))
    }
}
