// Every user-initiated write of a repository: checkout, commit, stage, fetch,
// pull, push, branches, remotes, worktrees, merge/rebase/cherry-pick/revert/reset, stashes, tags, continue/abort/skip,
// clone and init. Each public operation (but `optimizeRepository`, which git locks itself) takes the runner's `mutate`
// lane exactly once (compound operations run their steps inside that one lane; never call another public operation or
// `PatchBuilder.apply` from inside it: a nested `mutate` deadlocks).
//
// Safety: a user string never becomes an option. Paths go after `--` with `--literal-pathspecs` (no
// pathspec magic), revisions after `--end-of-options`, messages through stdin or `--message=`, new
// branch/tag/remote names are checked (no leading `-`, `git check-ref-format`; remote names
// `[A-Za-z0-9._-]+`), push refspecs are full refs (`refs/heads/x`, so a name can never mean `+force`), and
// a stash is named by its commit hash (its `stash@{n}` is looked up inside the lane). Merge, pull and revert pass `--no-edit`; continue/abort/skip run
// with `-c core.editor=true`, so git never waits for an editor.
//
// Token: with a `credential`, each network operation asks `GitInvocation.networkToken` first (inside its lane, for
// the remotes it contacts) and gets the tokens of the hosts it reaches only when the gate lets it; see `networkExec`.
//
// Undo: with a `journal`, the operations the journal can take back (commit, amend, checkout, reset, merge, rebase,
// cherry-pick, revert, am, local branch create/delete/rename, discard) are snapshotted before and after inside their
// own lane, so no other write can slip in between; `undo()` and `redo()` move between those snapshots.
import Foundation
import Synchronization

public enum GitOperationError: Error, Equatable, Sendable {
    case invalidBranchName(String)
    case invalidTagName(String)
    case invalidRemoteName(String)
    case invalidRemoteURL(String)
    /// An expected object id (force-with-lease) that is not 4 to 64 hex digits.
    case invalidObjectID(String)
    /// A path operation got no paths (`clean --`/`reset --` without paths would touch everything).
    case noPaths
    /// A `fetchRefspec` refspec that is not `<remote ref>:<new local branch>` (a force `+`, an option, a pattern).
    case invalidRefspec(String)
    /// A stash hash `git stash list` no longer has (dropped or popped meanwhile).
    case stashNotFound(String)
    case invalidMainline(Int)
    /// `continue`/`abort`/`skip` asked with no operation in progress.
    case noOperationInProgress
    /// The operation has no such step (`git merge` has no `--skip`).
    case unsupported(String)
    /// A new worktree's folder that is relative, has `..`, control characters, a missing parent or already exists.
    case invalidWorktreePath(String)
    /// A path `git worktree list` does not have.
    case notAWorktree(String)
    /// The main worktree cannot be removed.
    case mainWorktree(String)
    /// The worktree the operations run in (removing it deletes the caller's folder).
    case currentWorktree(String)
    /// A rebase with stashed local changes was rolled back: a commit did not replay cleanly (`localChanges` false) or
    /// the changes did not apply cleanly to the rebased branch (true). `paths` are the conflicted files.
    case rebaseWouldConflict(paths: [String], localChanges: Bool)
    /// `pullBranch` stopped on conflicts before changing `branch`: `paths` are the conflicted files (empty when git
    /// does not name them, as for a rebase).
    case pullWouldConflict(branch: String, paths: [String])
    /// `pullBranch` cannot merge or rebase `branch` without checking it out, for `reason`; `branch` was not changed.
    case pullNeedsCheckout(branch: String, reason: String)
    /// Git could leave the worktree through this path: a folder on the way is a link.
    case pathInsideLink(String)
    /// The system did not let Histq write or delete the file at `path`; `error` says why. After an undo or a redo it
    /// can be the undo history alone that was not saved.
    case disk(path: String, error: String)
    /// HEAD is no longer at `expected`. Only an app that sends what it expects gets this, as the next two only one with
    /// the path rules of Windows.
    case headMoved(expected: String)
    /// A path that is not UTF-8, as git quotes it.
    case unreadablePath(String)
    /// The repository's git folder is on a server that Histq does not connect to.
    case gitDirOnShare(String)
}

extension CoreFailure {
    /// The app's error for one of an op on a repository, whose kinds and fields histq_core.h has at OPERATIONS and
    /// UNDO; nil for any other kind, which is a `GitError`. Those of the ops that Swift still runs itself are here
    /// already.
    var operationError: (any Error)? {
        let reply = try? JSONSerialization.jsonObject(with: json) as? [String: Any]
        let fields = reply?["fields"] as? [String: Any] ?? [:]
        func text(_ key: String) -> String { fields[key] as? String ?? "" }
        func texts(_ key: String) -> [String] { fields[key] as? [String] ?? [] }
        func objects(_ key: String) -> [[String: Any]] { fields[key] as? [[String: Any]] ?? [] }
        switch kind {
        case "invalid_name": return Self.invalidName(text("what"), text("value"))
        case "no_paths": return GitOperationError.noPaths
        case "unsupported": return GitOperationError.unsupported(text("value"))
        case "stash_not_found": return GitOperationError.stashNotFound(text("hash"))
        case "no_operation": return GitOperationError.noOperationInProgress
        case "not_a_worktree": return GitOperationError.notAWorktree(text("path"))
        case "main_worktree": return GitOperationError.mainWorktree(text("path"))
        case "current_worktree": return GitOperationError.currentWorktree(text("path"))
        case "remote_group_loop":
            return GitOperationError.unsupported("the remote group \(text("name")), which contains itself")
        case "rebase_would_conflict":
            return GitOperationError.rebaseWouldConflict(
                paths: texts("paths"), localChanges: fields["local_changes"] as? Bool ?? false)
        case "pull_would_conflict":
            return GitOperationError.pullWouldConflict(branch: text("branch"), paths: texts("paths"))
        case "pull_needs_checkout":
            return GitOperationError.pullNeedsCheckout(branch: text("branch"), reason: text("reason"))
        case "path_inside_link": return GitOperationError.pathInsideLink(text("path"))
        case "disk": return GitOperationError.disk(path: text("path"), error: text("error"))
        case "head_moved": return GitOperationError.headMoved(expected: text("expected"))
        case "unreadable_path": return GitOperationError.unreadablePath(text("path"))
        case "git_dir_on_share": return GitOperationError.gitDirOnShare(text("path"))
        // The one of EDITABLE FILES has no path.
        case "unsafe_path": return (fields["path"] as? String).map(UndoError.unsafePath)
        case "undo_failed": return Self.undoError(text("reason"), text("path"))
        case "token_withheld":
            let error = Self.nested(fields["error"])
            let reason: NetworkTokenWithheld.Reason? = switch text("reason") {
            case "repo_network_config": .repoNetworkConfig(keys: texts("keys"))
            case "submodule_recursion": .submoduleRecursion(keys: texts("keys"))
            case "remote_group": .remoteGroup(name: text("name"))
            case "no_account": .noAccount(host: text("host"))
            default: nil
            }
            guard let reason, let error = error as? GitError else { return error }
            return NetworkTokenWithheld(reason: reason, error: error)
        case "remotes_failed":
            return RemoteFetchFailure(
                failures: objects("failures").map {
                    .init(remote: $0["remote"] as? String ?? "", error: Self.nested($0["error"]))
                },
                tags: fields["tags"] as? [String: [String: String]] ?? [:])
        case "submodules_failed":
            return SubmoduleUpdateFailure(
                failures: objects("failures").map {
                    .init(path: $0["path"] as? String ?? "", message: $0["message"] as? String ?? "")
                },
                skipped: objects("skipped").map {
                    SkippedSubmodule(path: $0["path"] as? String ?? "", mode: $0["mode"] as? String ?? "")
                })
        case "invalid_submodule": return Self.invalidSubmodule(text("what"), text("value"))
        case "pull_request_changed": return PullRequestDiffError.changed
        case "no_common_history": return PullRequestDiffError.noCommonHistory
        case "invalid_todo": return Self.invalidTodo(text("reason"), text("value"))
        case "demo_refused": return Self.demoRefused(text("reason"), text("path"))
        default: return nil
        }
    }

    /// The whole error that a field of another one holds.
    private static func nested(_ value: Any?) -> any Error {
        let object = value as? [String: Any] ?? [:]
        // It came out of JSON, so it goes back into it.
        let json = (try? JSONSerialization.data(withJSONObject: object)) ?? Data()
        return GitError.from(CoreFailure(kind: object["kind"] as? String ?? "unreadable", json: json))
    }

    private static func invalidName(_ what: String, _ value: String) -> GitOperationError? {
        switch what {
        case "branch": .invalidBranchName(value)
        case "tag": .invalidTagName(value)
        case "remote": .invalidRemoteName(value)
        case "refspec": .invalidRefspec(value)
        case "remote_url": .invalidRemoteURL(value)
        case "worktree_path": .invalidWorktreePath(value)
        case "object_id": .invalidObjectID(value)
        case "mainline": .invalidMainline(Int(value) ?? 0)
        default: nil
        }
    }

    /// Not "symlink_not_allowed", which only Windows gives.
    private static func undoError(_ reason: String, _ path: String) -> UndoError? {
        switch reason {
        case "nothing_to_undo": .nothingToUndo
        case "nothing_to_redo": .nothingToRedo
        case "repository_changed": .repositoryChanged
        case "operation_in_progress": .operationInProgress
        case "objects_missing": .objectsMissing
        case "unsafe_path": .unsafePath(path)
        case "unreadable_journal": .unreadableJournal
        case "conflict_gone": .conflictGone
        default: nil
        }
    }

    private static func invalidSubmodule(_ what: String, _ value: String) -> SubmoduleOperationError? {
        switch what {
        case "url": .invalidURL(value)
        case "path": .invalidPath(value)
        case "name": .invalidName(value)
        case "not_a_submodule": .notASubmodule(value)
        case "not_own_repository": .notItsOwnRepository(value)
        default: nil
        }
    }

    private static func invalidTodo(_ reason: String, _ value: String) -> RebaseTodoError? {
        switch reason {
        case "invalid_object_id": .invalidObjectID(value)
        case "not_a_commit": .notACommit(value)
        case "not_ancestor_of_head": .notAncestorOfHead(value)
        case "merge_commit": .mergeCommit(value)
        case "non_contiguous_selection": .nonContiguousSelection
        case "selection_too_small": .selectionTooSmall
        case "nothing_to_fold_into": .nothingToFoldInto(value)
        case "empty_message": .emptyMessage(value)
        case "commits_changed": .commitsChanged
        case "unsafe_path": .unsafePath(value)
        case "nothing_to_replay": .nothingToReplay(value)
        default: nil
        }
    }

    private static func demoRefused(_ reason: String, _ path: String) -> DemoRepository.RemoveError? {
        switch reason {
        case "not_a_demo": .notADemo(path)
        case "wrong_parent": .wrongParent(path)
        case "protected_folder": .protectedFolder(path)
        case "link_on_path": .linkOnPath(path)
        default: nil
        }
    }
}

/// A network command that failed to sign in after the token gate kept the GitHub token back for `reason`; `error` is
/// git's own failure.
public struct NetworkTokenWithheld: Error, Equatable, Sendable {
    public enum Reason: Equatable, Sendable {
        /// The repository's own config sets these network keys.
        case repoNetworkConfig(keys: [String])
        /// The repository has submodules and these recursion keys are on.
        case submoduleRecursion(keys: [String])
        /// A fetch of a remote whose URL is `https://<host>/…` for a host the profile has no account for.
        case noAccount(host: String)
        /// A fetch of the remote `name`, which a remote group of the same name (`remotes.<name>`) shadows.
        case remoteGroup(name: String)
    }

    public let reason: Reason
    public let error: GitError

    public init(reason: Reason, error: GitError) {
        self.reason = reason
        self.error = error
    }
}

/// A fetch of several remotes in which some failed (`fetchAll`): the others were still fetched. Each failure is git's
/// own (`GitError`), or `NetworkTokenWithheld` when its sign-in failed after the token was kept back.
public struct RemoteFetchFailure: Error, Sendable {
    public struct Failure: Sendable {
        public let remote: String
        public let error: any Error

        public init(remote: String, error: any Error) {
            self.remote = remote
            self.error = error
        }
    }

    public let failures: [Failure]
    /// The tags of each remote that fetched and was listed after it, name to peeled object id (`backgroundFetchAll`);
    /// empty elsewhere.
    public let tags: [String: [String: String]]

    public init(failures: [Failure], tags: [String: [String: String]] = [:]) {
        self.failures = failures
        self.tags = tags
    }
}

/// Why `pullRequestFiles` has no files to show.
public enum PullRequestDiffError: Error, Equatable, Sendable {
    /// A pull request from a fork: its branch is in another repository, which no remote fetches.
    case fromFork
    /// A pull request commit the fetch did not bring: a branch moved on the host since the pull request was read.
    case changed
    /// The two commits have no merge base (`git merge-base` exits 1).
    case noCommonHistory

    public var message: String {
        switch self {
        case .fromFork: "Files of pull requests from forks are shown on the web"
        case .changed: "The pull request changed on the host. Reload it to see its files."
        case .noCommonHistory: "These branches have no common history."
        }
    }
}

public struct GitOperations: Sendable {
    public enum ResetMode: String, Sendable { case soft, mixed, hard }

    public enum PullMode: Sendable {
        /// Fast-forward when possible, else a merge commit (`--no-rebase --ff --no-edit`).
        case fastForward
        /// Refuse unless a fast-forward is possible (`--no-rebase --ff-only`).
        case fastForwardOnly
        /// `--rebase`.
        case rebase
    }

    public enum MergeMode: Sendable {
        /// Fast-forward when possible, else a merge commit (`--ff`).
        case fastForward
        /// Refuse unless a fast-forward is possible (`--ff-only`, `GitError.nonFastForward`).
        case fastForwardOnly
        /// Always a merge commit (`--no-ff`).
        case noFastForward
    }

    /// Per-commit signing on top of the profile's `commit.gpgSign` default.
    public enum CommitSigning: Sendable {
        case profileDefault, sign, noSign
    }

    /// The profile's account tokens and what the token gate needs to decide, command by command, which git gets.
    public struct NetworkCredential: Sendable {
        public var profile: Profile?
        public var base: [String: String]
        public var credentials: [GitCredential]

        public init(profile: Profile?, base: [String: String], credentials: [GitCredential]) {
            self.profile = profile
            self.base = base
            self.credentials = credentials
        }
    }

    public let runner: GitRunner
    /// The worktree the operations run in.
    public let cwd: URL
    /// The write environment (`GitInvocation.environment(profile:base:)`): identity, signing, ssh.
    public let env: [String: String]
    /// The environment of network operations (fetch, pull, push and their compound steps) that do not get the
    /// token. Defaults to `env`.
    public let networkEnv: [String: String]
    /// The tokens for network operations that pass the gate (`networkExec`); nil = never a token.
    public let credential: NetworkCredential?
    /// The time limit of one network command (git is stopped after it).
    public let networkTimeout: Duration
    /// When set, network commands stop at this instant instead (`withNetworkDeadline`).
    private var networkDeadline: ContinuousClock.Instant?
    /// Records the undoable operations of this worktree; nil = no undo.
    public let journal: UndoJournal?

    public init(
        runner: GitRunner, cwd: URL, env: [String: String], networkEnv: [String: String]? = nil,
        credential: NetworkCredential? = nil, networkTimeout: Duration = .seconds(600), journal: UndoJournal? = nil
    ) {
        self.runner = runner
        self.cwd = cwd
        self.env = env
        self.networkEnv = networkEnv ?? env
        self.credential = credential
        self.networkTimeout = networkTimeout
        self.journal = journal
    }

    /// The usual setup for `profile`: `env` (and `networkEnv`) is its write environment, and each of `credentials`
    /// goes only to the network operations the gate lets have it.
    public init(
        runner: GitRunner, cwd: URL, profile: Profile?, base: [String: String], credentials: [GitCredential] = [],
        networkTimeout: Duration = .seconds(600), journal: UndoJournal? = nil
    ) {
        self.init(
            runner: runner, cwd: cwd, env: GitInvocation.environment(profile: profile, base: base, access: .write),
            credential: credentials.isEmpty
                ? nil : NetworkCredential(profile: profile, base: base, credentials: credentials),
            networkTimeout: networkTimeout, journal: journal)
    }

    // MARK: - Checkout

    /// Switches to the local branch `name`. `autostash`: the local changes are stashed first and put back on the
    /// branch (see `restoreAutostash`); throws `GitError.autostashKept` when they stay in the stash.
    public func checkout(branch name: String, autostash: Bool = false) async throws {
        try await journaled(
            .checkout, "Checkout \(name)", mode: .carry, before: autostash ? Self.saveAutostash : nil,
            after: autostash ? Self.restoreAutostash : nil
        ) { ops in
            try await ops.exec(["checkout", "--end-of-options", name, "--"])
        }
    }

    /// Creates the local branch `localName` tracking `remoteBranch` (e.g. `origin/feature`) and switches to it.
    /// `autostash` as for `checkout(branch:autostash:)`.
    public func checkoutTracking(remoteBranch: String, as localName: String, autostash: Bool = false) async throws {
        try await validateBranchName(localName)
        try await journaled(
            .checkout, "Checkout \(localName)", mode: .carry, refs: ["refs/heads/\(localName)"],
            before: autostash ? Self.saveAutostash : nil,
            after: autostash ? Self.restoreAutostash : nil
        ) { ops in
            try await ops.exec(["checkout", "--track", "-b", localName, "--end-of-options", remoteBranch, "--"])
        }
    }

    /// Detaches HEAD at `revision`.
    public func checkout(commit revision: String) async throws {
        try await journaled(.checkout, "Checkout \(Self.shortRevision(revision))", mode: .carry) { ops in
            try await ops.exec(["checkout", "--detach", "--end-of-options", revision, "--"])
        }
    }

    /// Replaces `paths` in the index and working tree with their content at `revision`.
    public func checkoutFiles(_ paths: [String], from revision: String) async throws {
        try requirePaths(paths)
        try await write(["--literal-pathspecs", "checkout", "--end-of-options", revision, "--"] + paths)
    }

    // MARK: - Commit

    /// Commits the index with `message` (passed on stdin, kept as written).
    public func commit(message: String, signing: CommitSigning = .profileDefault) async throws {
        try await journaled(.commit, "Commit \"\(Self.subject(message))\"", mode: .index, completesOperation: true) { ops in
            try await ops.exec(["commit", "--file=-"] + Self.signingFlags(signing), stdin: Data(message.utf8))
        }
    }

    /// Amends HEAD with the index; `message` nil keeps the current message.
    public func amend(message: String?, signing: CommitSigning = .profileDefault) async throws {
        let flags = ["commit", "--amend"] + Self.signingFlags(signing)
        try await journaled(.amend, "Amend last commit", mode: .index) { ops in
            if let message {
                try await ops.exec(flags + ["--file=-"], stdin: Data(message.utf8))
            } else {
                try await ops.exec(flags + ["--no-edit"])
            }
        }
    }

    /// Replaces the message of `commit`, which must still be HEAD (else git refuses), keeping its tree, parents and
    /// author. Only the message changes: the index and working tree are left as they are. Git hooks do not run.
    /// `commit-tree` ignores `commit.gpgSign`, so with `.profileDefault` it is read here (the profile's config
    /// included) and the new commit is signed when it is true.
    public func editHeadMessage(_ commit: String, message: String, signing: CommitSigning = .profileDefault) async throws {
        guard Self.isObjectID(commit) else { throw GitOperationError.invalidObjectID(commit) }
        guard !message.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else {
            throw GitOperationError.unsupported("an empty commit message")
        }
        let text = message.hasSuffix("\n") ? message : message + "\n"
        try await journaled(.amend, "Edit message of \"\(Self.subject(message))\"", mode: .index) { ops in
            let info = try await ops.exec(
                ["log", "-1", "--no-show-signature", "--format=%P%x00%an%x00%ae%x00%ad", "--date=raw",
                 "--end-of-options", commit, "--"]
            ).text.trimmingCharacters(in: .newlines)
            let fields = info.split(separator: "\0", omittingEmptySubsequences: false).map(String.init)
            guard fields.count == 4 else { throw GitOperationError.invalidObjectID(commit) }
            let parents = fields[0].split(separator: " ").flatMap { ["-p", String($0)] }
            let author = ["GIT_AUTHOR_NAME": fields[1], "GIT_AUTHOR_EMAIL": fields[2], "GIT_AUTHOR_DATE": "@" + fields[3]]
            let new = try await ops.exec(
                ["commit-tree"] + (try await ops.profileSigningFlags(signing)) + parents + ["-F", "-", "\(commit)^{tree}"],
                stdin: Data(text.utf8), extraEnv: author
            ).text.trimmingCharacters(in: .whitespacesAndNewlines)
            try await ops.exec(["update-ref", "-m", "commit (amend): \(Self.subject(message))", "HEAD", new, commit])
        }
    }

    // MARK: - Stage, unstage, discard

    /// Stages `paths` (new, modified and deleted files). Undo puts the index back as it was.
    public func stage(_ paths: [String]) async throws {
        try requirePaths(paths)
        try await journaled(.stage, "Stage changes", mode: .index) { ops in
            try await ops.exec(["--literal-pathspecs", "add", "-A", "--"] + paths)
        }
    }

    public func stageAll() async throws {
        try await journaled(.stage, "Stage all changes", mode: .index) { ops in
            try await ops.exec(["add", "-A"])
        }
    }

    /// Resets the index entries of `paths` to HEAD (works on an unborn branch too).
    public func unstage(_ paths: [String]) async throws {
        try requirePaths(paths)
        try await journaled(.unstage, "Unstage changes", mode: .index) { ops in
            try await ops.exec(["--literal-pathspecs", "reset", "-q", "--"] + paths)
        }
    }

    public func unstageAll() async throws {
        try await journaled(.unstage, "Unstage all changes", mode: .index) { ops in
            try await ops.exec(["reset", "-q"])
        }
    }

    /// Discards the unstaged changes of tracked `paths` (the working tree takes the index version). A gitlink (a moved
    /// submodule) goes back to its recorded commit by a submodule update in the same lane, after the files' journaled
    /// restore and not journaled (the journal skips gitlinks), whatever its configured update mode; one that is not
    /// checked out is left alone. Throws `SubmoduleUpdateFailure` when a submodule failed to update or, not
    /// initialized, stays away from its recorded commit.
    public func discard(_ paths: [String]) async throws {
        try requirePaths(paths)
        let links = try await gitlinks(among: paths)
        let files = paths.filter { !links.all.contains($0) }
        guard !files.isEmpty else {
            guard !links.checkedOut.isEmpty else { return }
            try await lane { ops in try await ops.updateGitlinks(links.checkedOut) }
            return
        }
        let content = UndoJournal.ContentScope(paths: files, untrackedPaths: nil)
        // In `after`: it runs once the files' entry is recorded, so a failed submodule update keeps that entry.
        try await journaled(
            .discard, "Discard changes", mode: .discard, content: content,
            after: { ops, _, error in
                if error == nil, !links.checkedOut.isEmpty { try await ops.updateGitlinks(links.checkedOut) }
            }
        ) { ops in
            try await ops.exec(["--literal-pathspecs", "restore", "--worktree", "--"] + files)
        }
    }

    /// Deletes the untracked files or folders `paths`.
    public func removeUntracked(_ paths: [String]) async throws {
        try requirePaths(paths)
        let content = UndoJournal.ContentScope(paths: [], untrackedPaths: paths)
        try await journaled(.discard, "Delete untracked files", mode: .discard, content: content) { ops in
            try await ops.exec(["--literal-pathspecs", "clean", "-f", "-d", "-q", "--"] + paths)
        }
    }

    /// "Discard all unstaged": `restore .` (staged changes and untracked files stay). A moved submodule stays on its
    /// commit (unless the user's config sets `submodule.recurse`).
    public func discardAllUnstaged() async throws {
        let content = UndoJournal.ContentScope(paths: ["."], untrackedPaths: nil)
        try await journaled(.discard, "Discard all unstaged changes", mode: .discard, content: content) { ops in
            try await ops.exec(["restore", "--worktree", "--", "."])
        }
    }

    /// "Discard all": `reset --hard` (index and tracked files back to HEAD), plus `clean -fd` when
    /// `includingUntracked`. The caller confirms first. A moved submodule stays on its commit (unless the user's config
    /// sets `submodule.recurse`).
    public func discardAll(includingUntracked: Bool) async throws {
        // `reset --hard` covers the whole worktree, `clean` (no pathspec) only the folder of `cwd`.
        let content = UndoJournal.ContentScope(
            paths: ["."], untrackedPaths: includingUntracked ? ["."] : nil, wholeWorktree: true)
        try await journaled(.discard, "Discard all changes", mode: .discard, content: content) { ops in
            try await ops.exec(["reset", "-q", "--hard"])
            if includingUntracked { try await ops.exec(["clean", "-f", "-d", "-q"]) }
        }
    }

    // MARK: - Fetch, pull, push

    /// Fetches every remote `fetch --all` goes through (`fetchAllRemotes`), one `fetch [--prune] <remote>` each in
    /// `git remote` order, so the gate decides for each remote on its own: a remote on an account's host gets that
    /// host's token, any other runs with the user's own helpers. A remote that fails does not stop the others; then the
    /// repo's one remote throws its error as is, several throw `RemoteFetchFailure` naming each failed remote. All the
    /// remotes share one `networkTimeout`, as the single `fetch --all` did: each git fetch gets the time left once its
    /// remote passed the gate, and a remote reached after it fails with `GitError.timeout`. A remote named like a remote
    /// group (`remotes.<name>`) runs without the token, as git runs it (the group's members). Git failing to list the
    /// remotes falls back to one `fetch --all` without the token.
    public func fetchAll(prune: Bool = true) async throws {
        try await lane { ops in
            let deadline = ContinuousClock.now + ops.networkTimeout
            guard let remotes = try? await Self.fetchAllRemotes(runner: ops.runner, cwd: ops.cwd, env: ops.env) else {
                try await ops.networkExec(["fetch", "--all"] + (prune ? ["--prune"] : []), target: nil)
                return
            }
            var failures: [RemoteFetchFailure.Failure] = []
            for remote in remotes {
                guard deadline - .now > .zero else {
                    failures.append(.init(remote: remote, error: GitError.timeout))
                    continue
                }
                do {
                    try await ops.withNetworkDeadline(deadline).fetchRemote(remote, prune: prune)
                } catch let error as GitError {
                    failures.append(.init(remote: remote, error: error))
                } catch let error as NetworkTokenWithheld {
                    failures.append(.init(remote: remote, error: error))
                }
            }
            guard let first = failures.first else { return }
            if remotes.count == 1 { throw first.error }
            throw RemoteFetchFailure(failures: failures)
        }
    }

    /// Fetches the existing remote `remote` alone (`fetch [--prune] <remote>`), through the gate like every network
    /// command. The name must be one `git remote` lists (`team/fork` too) and not start with `-`, else
    /// `GitOperationError.invalidRemoteName`.
    public func fetch(remote: String, prune: Bool = true) async throws {
        let remotes = try await GitInvocation.remoteNames(runner: runner, cwd: cwd, env: env)
        guard !remote.hasPrefix("-"), remotes.contains(remote) else {
            throw GitOperationError.invalidRemoteName(remote)
        }
        try await lane { ops in try await ops.fetchRemote(remote, prune: prune) }
    }

    /// After a pull request of `branch` was merged on the host: asks `remote` whether it still has `branch`
    /// (`ls-remote` of `refs/heads/<branch>`, through the gate like a fetch of that remote) and, when it does not, deletes that branch's
    /// remote-tracking ref `refs/remotes/<remote>/<branch>` alone, whatever the prune setting. True when it deleted
    /// it; false when the remote still has the branch or there was no such ref. The names are checked as Fetch and
    /// `fetchRefspec` check them.
    public func pruneRemoteBranchIfDeleted(remote: String, branch: String) async throws -> Bool {
        let remotes = try await GitInvocation.remoteNames(runner: runner, cwd: cwd, env: env)
        guard !remote.hasPrefix("-"), remotes.contains(remote) else {
            throw GitOperationError.invalidRemoteName(remote)
        }
        try await validateBranchName(branch)
        return try await lane { ops in
            let listed = try await ops.networkExec(
                ["ls-remote", "--end-of-options", remote, "refs/heads/\(branch)"],
                target: .fetch(remotes: [remote]))
            // `<oid> TAB refs/heads/<branch>`: only an exact match counts (a pattern would also match `x/<branch>`).
            let stillThere = listed.text.split(separator: "\n").contains { $0.hasSuffix("\trefs/heads/\(branch)") }
            let tracking = "refs/remotes/\(remote)/\(branch)"
            guard !stillThere,
                  (try? await ops.exec(["rev-parse", "--verify", "--quiet", "--end-of-options", tracking])) != nil
            else { return false }
            try await ops.exec(["update-ref", "-d", "--end-of-options", tracking])
            return true
        }
    }

    /// The tags `remote` has (`ls-remote --tags <remote>`, through the gate like a fetch of that remote), name to
    /// peeled object id (`remoteTagObjects`). Git keeps no local ref for a remote's tags, so this asks the remote
    /// itself, within `timeout`. The name is checked as Fetch checks it. nil: the remote pushes elsewhere than it
    /// fetches, so its listing would not say what a push or delete there finds (the network is not asked).
    public func remoteTags(on remote: String, timeout: Duration = .seconds(20)) async throws -> [String: String]? {
        let remotes = try await GitInvocation.remoteNames(runner: runner, cwd: cwd, env: env)
        guard !remote.hasPrefix("-"), remotes.contains(remote) else {
            throw GitOperationError.invalidRemoteName(remote)
        }
        guard try await Self.pushesWhereItFetches(remote, runner: runner, cwd: cwd, env: env) else { return nil }
        let listed = try await lane { ops in
            try await ops.withNetworkDeadline(ContinuousClock.now + timeout).networkExec(
                ["ls-remote", "--tags", "--end-of-options", remote], target: .fetch(remotes: [remote]))
        }
        return Self.remoteTagObjects(fromListing: listed.text)
    }

    /// Whether `remote`'s push URLs (`remote get-url --push --all`: `pushurl`, `pushInsteadOf`) are its fetch URLs
    /// (`remote get-url --all`), as git rewrites both.
    static func pushesWhereItFetches(
        _ remote: String, runner: GitRunner, cwd: URL, env: [String: String]
    ) async throws -> Bool {
        let urls = { (push: Bool) async throws -> Set<Substring> in
            let args = ["remote", "get-url"] + (push ? ["--push"] : []) + ["--all", "--end-of-options", remote]
            let listed = try await runner.run(args, cwd: cwd, env: env, timeout: .seconds(10))
            return Set(listed.text.split(separator: "\n"))
        }
        return try await urls(false) == urls(true)
    }

    /// The tags of an `ls-remote --tags` listing, name to peeled object id: `<oid> TAB refs/tags/<name>` per line,
    /// and for an annotated tag `<peeled oid> TAB refs/tags/<name>^{}` too, which wins wherever it comes in the
    /// listing (a server that leaves it out gives the tag object). Other lines are skipped.
    static func remoteTagObjects(fromListing text: String) -> [String: String] {
        var objects: [String: String] = [:]
        var peeled: [String: String] = [:]
        for line in text.split(separator: "\n") {
            guard let tab = line.range(of: "\trefs/tags/") else { continue }
            let oid = String(line[..<tab.lowerBound])
            let ref = line[tab.upperBound...]
            if ref.hasSuffix("^{}") { peeled[String(ref.dropLast(3))] = oid } else { objects[String(ref)] = oid }
        }
        return objects.merging(peeled) { $1 }
    }

    /// A fetch nobody clicked (auto-fetch) of every remote `fetch --all` goes through (`fetchAllRemotes`), one
    /// `fetch [--prune] <remote>` each in the runner's write lane, with the background fetch environment and `profile`
    /// (a fetch is network: its SSH key). The repo may be downloaded, so its config, hooks and credential helpers run
    /// nothing (see `GitInvocation.Access.backgroundFetch`) and no gc or maintenance runs after it. The gate decides for
    /// each remote on its own: a remote on the host of one of `credentials` gets that host's token, any other the
    /// user's own helpers. A remote that fails does not stop the others; then `RemoteFetchFailure` names each failed
    /// remote with git's error, even in a repo with one remote. Listing the user's credential helpers, the remotes or
    /// the remote groups throws before anything runs, and so does a repo with its own network config
    /// (`GitInvocation.BackgroundFetchError.repoSetsNetworkConfig`, see `GitInvocation.credentialHelpers`): it is not
    /// fetched until the user asks. A remote named like a remote group of any config scope (`remotes.<name>`) is left
    /// out without a failure, since `git fetch <name>` would fetch the group's members, URLs nobody checked; a click
    /// on Fetch still fetches it. `timeout` bounds all the remotes together, from the moment the lane is free, so a
    /// fetch never holds the lane long: each git fetch gets the time left once its remote passed the gate, and a
    /// remote reached after it fails with `GitError.timeout`. Returns the tags of each remote that fetched, name to
    /// peeled object id, listed right after its fetch (`ls-remote --tags`) with the same environment, in the time
    /// left; a remote whose listing failed or got no time, or that pushes elsewhere than it fetches, is missing from
    /// it (a `RemoteFetchFailure` carries them too).
    @discardableResult
    public static func backgroundFetchAll(
        prune: Bool, profile: Profile?, base: [String: String], runner: GitRunner, cwd: URL,
        credentials: [GitCredential] = [], timeout: Duration = .seconds(120)
    ) async throws -> [String: [String: String]] {
        // A read environment, so a token helper is never listed and replayed as one of the user's helpers.
        let listingEnv = GitInvocation.environment(profile: nil, base: base, access: .read(filterDrivers: []))
        let helpers = try await GitInvocation.credentialHelpers(runner: runner, cwd: cwd, env: listingEnv)
        let groups = try await GitInvocation.remoteGroups(runner: runner, cwd: cwd, env: listingEnv)
        let remotes = try await fetchAllRemotes(runner: runner, cwd: cwd, env: listingEnv).filter { !groups.contains($0) }
        return try await runner.mutate {
            let deadline = ContinuousClock.now + timeout
            var failures: [RemoteFetchFailure.Failure] = []
            var tags: [String: [String: String]] = [:]
            for remote in remotes {
                guard deadline - .now > .zero else {
                    failures.append(.init(remote: remote, error: GitError.timeout))
                    continue
                }
                let environment = await backgroundEnvironment(
                    for: remote, profile: profile, base: base, helpers: helpers, credentials: credentials,
                    runner: runner, cwd: cwd)
                let args = ["fetch"] + (prune ? ["--prune"] : []) + ["--end-of-options", remote]
                // Measured after the gate, so the remotes together stay within `timeout`.
                let remaining = deadline - .now
                guard remaining > .zero else {
                    failures.append(.init(remote: remote, error: GitError.timeout))
                    continue
                }
                do {
                    _ = try await runner.run(args, cwd: cwd, env: environment, timeout: remaining)
                } catch let error as GitError {
                    failures.append(.init(remote: remote, error: error))
                    continue
                }
                // Its tags, for the tag menu; a listing that fails or gets no time only leaves the remote unknown, as
                // does a remote that pushes elsewhere than it fetches (or whose URLs could not be read).
                guard (try? await Self.pushesWhereItFetches(remote, runner: runner, cwd: cwd, env: listingEnv)) == true
                else { continue }
                tags[remote] = try await backgroundTagListing(
                    of: remote, env: environment, deadline: deadline, runner: runner, cwd: cwd)
            }
            if !failures.isEmpty { throw RemoteFetchFailure(failures: failures, tags: tags) }
            return tags
        }
    }

    /// The tags of every remote `fetch --all` goes through (`fetchAllRemotes`), name to peeled object id, listed in
    /// the background as a repo opens (`ls-remote --tags <remote>`, one remote after the other) with what
    /// `backgroundFetchAll` fetches a remote with: the background fetch environment, `profile`, and each remote gated
    /// on its own. It changes nothing locally, so it does not take the write lane. A remote named like a remote group,
    /// or that pushes elsewhere than it fetches (or whose URLs could not be read), is left out, and so is a remote
    /// whose listing failed or got no time: `timeout` bounds all the remotes together. Listing the user's credential
    /// helpers, the remotes or the remote groups throws before anything runs, and so does a repo with its own network
    /// config (`GitInvocation.BackgroundFetchError.repoSetsNetworkConfig`).
    public static func backgroundRemoteTags(
        profile: Profile?, base: [String: String], runner: GitRunner, cwd: URL,
        credentials: [GitCredential] = [], timeout: Duration = .seconds(30)
    ) async throws -> [String: [String: String]] {
        // A read environment, so a token helper is never listed and replayed as one of the user's helpers.
        let listingEnv = GitInvocation.environment(profile: nil, base: base, access: .read(filterDrivers: []))
        let helpers = try await GitInvocation.credentialHelpers(runner: runner, cwd: cwd, env: listingEnv)
        let groups = try await GitInvocation.remoteGroups(runner: runner, cwd: cwd, env: listingEnv)
        let remotes = try await fetchAllRemotes(runner: runner, cwd: cwd, env: listingEnv).filter { !groups.contains($0) }
        let deadline = ContinuousClock.now + timeout
        var tags: [String: [String: String]] = [:]
        for remote in remotes {
            guard deadline - .now > .zero else { break }
            guard (try? await pushesWhereItFetches(remote, runner: runner, cwd: cwd, env: listingEnv)) == true
            else { continue }
            let environment = await backgroundEnvironment(
                for: remote, profile: profile, base: base, helpers: helpers, credentials: credentials,
                runner: runner, cwd: cwd)
            tags[remote] = try await backgroundTagListing(
                of: remote, env: environment, deadline: deadline, runner: runner, cwd: cwd)
        }
        return tags
    }

    /// The environment of a background network command to `remote`: the background fetch access with the user's own
    /// `helpers`, `profile`, and the tokens of `credentials` the gate gives that remote (none off an account's host).
    private static func backgroundEnvironment(
        for remote: String, profile: Profile?, base: [String: String], helpers: [GitInvocation.ConfigEntry],
        credentials: [GitCredential], runner: GitRunner, cwd: URL
    ) async -> [String: String] {
        var matched: [GitCredential] = []
        if !credentials.isEmpty, case .attach(let gated) = await GitInvocation.networkToken(
            for: .fetch(remotes: [remote]), credentials: credentials, base: base, runner: runner, cwd: cwd)
        {
            matched = gated
        }
        return GitInvocation.environment(
            profile: profile, base: base, access: .backgroundFetch(credentialHelpers: helpers), credentials: matched)
    }

    /// `remote`'s tags (`ls-remote --tags`, `remoteTagObjects`) with `env`, in the time left before `deadline`; nil
    /// when no time is left or git fails.
    private static func backgroundTagListing(
        of remote: String, env: [String: String], deadline: ContinuousClock.Instant, runner: GitRunner, cwd: URL
    ) async throws -> [String: String]? {
        let left = deadline - .now
        guard left > .zero else { return nil }
        do {
            let listed = try await runner.run(
                ["ls-remote", "--tags", "--end-of-options", remote], cwd: cwd, env: env, timeout: left)
            return remoteTagObjects(fromListing: listed.text)
        } catch is GitError {
            return nil
        }
    }

    /// The remotes `git fetch --all` goes through: `git remote`, but those whose `remote.<name>.skipFetchAll` (or its
    /// older name `skipDefaultUpdate`) is true.
    public static func fetchAllRemotes(runner: GitRunner, cwd: URL, env: [String: String]) async throws -> [String] {
        let remotes = try await GitInvocation.remoteNames(runner: runner, cwd: cwd, env: env)
        let result = try await runner.run(
            ["config", "-z", "--type=bool", "--get-regexp", #"^remote\..*\.(skipfetchall|skipdefaultupdate)$"#],
            cwd: cwd, env: env, timeout: .seconds(10), allowedExitCodes: [0, 1])
        var skipped: [String: Bool] = [:]
        // `remote.<name>.<key>\n<true|false>\0` per entry, in git's order: the last one wins.
        for entry in result.stdout.split(separator: 0) {
            let parts = String(decoding: entry, as: UTF8.self).split(separator: "\n", maxSplits: 1)
            guard parts.count == 2, let dot = parts[0].lastIndex(of: ".") else { continue }
            let name = parts[0][parts[0].index(parts[0].startIndex, offsetBy: "remote.".count)..<dot]
            skipped[String(name)] = parts[1] == "true"
        }
        return remotes.filter { skipped[$0] != true }
    }

    /// Fetches one ref of `remote` into a local branch, never forced: `refspec` is `<ref>:<branch>`, e.g.
    /// `pull/12/head:pr/12` (a GitHub pull request's head). The ref is taken under `refs/` (`refs/pull/12/head`) and
    /// the branch under `refs/heads/`, both must pass `git check-ref-format`, neither may start with `-` or `+`, and the
    /// remote must be a remote name (not a URL or an option). An existing branch is only fast-forwarded (git refuses
    /// anything else, and a branch checked out anywhere). The token goes through the gate like every network command.
    public func fetchRefspec(remote: String, refspec: String) async throws {
        let parts = refspec.split(separator: ":", omittingEmptySubsequences: false).map(String.init)
        guard parts.count == 2, let source = parts.first, let branch = parts.last,
              !source.hasPrefix("-"), !source.hasPrefix("+"), !branch.hasPrefix("+"),
              !refspec.unicodeScalars.contains(where: { CharacterSet.whitespacesAndNewlines.contains($0) })
        else { throw GitOperationError.invalidRefspec(refspec) }
        let sourceRef = source.hasPrefix("refs/") ? source : "refs/\(source)"
        guard !source.isEmpty, await checkRefFormat(sourceRef) else { throw GitOperationError.invalidRefspec(refspec) }
        try await validateRemoteName(remote)
        try await validateBranchName(branch)
        try await lane { ops in
            try await ops.networkExec(
                ["fetch", "--end-of-options", remote, "\(sourceRef):refs/heads/\(branch)"],
                target: .fetch(remotes: [remote]))
        }
    }

    /// Pulls `remoteBranch` of `remote` into the local `branch` without checking it out (no worktree may have it
    /// checked out). In the lane: `fetch <remote> refs/heads/<remoteBranch>` through the gate (the tracking ref moves
    /// as a fetch moves it), then the fetched commit (FETCH_HEAD's: a refspec may not map the tracking ref) against
    /// the branch. Up to date: nothing more. Only behind: the branch moves to it, whatever `mode`. Diverged:
    /// `.fastForwardOnly` throws `GitError.nonFastForward`; `.fastForward` writes the merge in memory (`merge-tree
    /// --write-tree`, git 2.38) and commits it with pull's message (`fmt-merge-msg` of FETCH_HEAD), the fetched commit
    /// as second parent, signed as a commit is; `.rebase` replays the branch's own commits onto it in memory (`replay`,
    /// git 2.44, which drops those already upstream). The branch moves last (`update-ref <new> <old>`), so whatever
    /// stops before leaves it as it was. No hook runs. Throws `GitOperationError.pullWouldConflict` on conflicts and
    /// `.pullNeedsCheckout` when it cannot be done in memory (an older git, merge commits to rebase, or a rebase where
    /// commits are signed, which `replay` cannot do), both with nothing changed but the fetch; `GitError.other` when
    /// a worktree has the branch checked out.
    public func pullBranch(_ branch: String, remote: String, remoteBranch: String, mode: PullMode) async throws {
        try await validateRemoteName(remote)
        try await validateBranchName(branch)
        try await validateBranchName(remoteBranch)
        let ref = "refs/heads/\(branch)"
        try await lane { ops in
            let worktrees = try await ops.exec(["worktree", "list", "--porcelain", "-z"]).text
            var path: String?
            for line in worktrees.split(separator: "\0") {
                if line.hasPrefix("worktree ") { path = String(line.dropFirst("worktree ".count)) }
                if line == "branch \(ref)" {
                    throw GitError.other(exit: 1, stderrTail: "\(branch) is checked out in \(path ?? "a worktree"). "
                        + "Pull it there.")
                }
            }
            // As `pull`, before the fetch moves the tracking ref.
            let forkPoint = mode == .rebase ? await ops.forkPoint(of: branch) : nil
            try await ops.networkExec(
                ["fetch", "--end-of-options", remote, "refs/heads/\(remoteBranch)"], target: .fetch(remotes: [remote]))
            let fetched = try await ops.commitID("FETCH_HEAD")
            let local = try await ops.commitID(ref)
            let isAncestor = { (a: String, b: String) in
                try await ops.exec(["merge-base", "--is-ancestor", a, b], allowedExitCodes: [0, 1]).exitCode == 0
            }
            if try await isAncestor(fetched, local) { return }
            let tracking = "\(remote)/\(remoteBranch)"
            var new = fetched
            var reflog = "pull: fast-forward"
            if try await !isAncestor(local, fetched) {
                let version = GitVersion(parsing: try await ops.exec(["version"]).text) ?? GitVersion(0, 0)
                switch mode {
                case .fastForwardOnly:
                    throw GitError.nonFastForward(exit: 1, stderrTail: "\(branch) and \(tracking) have diverged, so "
                        + "\(branch) cannot be fast-forwarded.")
                case .fastForward:
                    guard version >= GitVersion(2, 38) else {
                        throw GitOperationError.pullNeedsCheckout(
                            branch: branch, reason: "git \(version) cannot merge without a checkout (2.38 or later can)")
                    }
                    new = try await ops.mergeInMemory(branch, local: local, fetched: fetched, tracking: tracking)
                    reflog = "pull: merge \(tracking)"
                case .rebase:
                    guard version >= GitVersion(2, 44) else {
                        throw GitOperationError.pullNeedsCheckout(
                            branch: branch, reason: "git \(version) cannot rebase without a checkout (2.44 or later can)")
                    }
                    new = try await ops.rebaseInMemory(branch, ref: ref, onto: fetched, from: forkPoint ?? fetched)
                    reflog = "pull: rebase onto \(tracking)"
                }
            }
            try await ops.exec(["update-ref", "-m", reflog, ref, new, local])
        }
    }

    /// `revision`'s commit id (inside the lane).
    private func commitID(_ revision: String) async throws -> String {
        try await exec(["rev-parse", "--verify", "--end-of-options", "\(revision)^{commit}"]).text
            .trimmingCharacters(in: .whitespacesAndNewlines)
    }

    /// `pullBranch`'s merge of `fetched` into `branch` at `local`, written without a working tree: the merge commit's
    /// id. Its message is `fmt-merge-msg`'s of FETCH_HEAD, as pull's ("Merge branch 'x' of <url> into y"), else one
    /// naming `tracking`.
    private func mergeInMemory(_ branch: String, local: String, fetched: String, tracking: String) async throws -> String {
        let merged = try await exec(["merge-tree", "--write-tree", "--name-only", "-z", local, fetched],
                                    allowedExitCodes: [0, 1])
        // `<tree>\0<conflicted path>\0…\0\0<messages>`.
        let fields = merged.text.split(separator: "\0", omittingEmptySubsequences: false).map(String.init)
        guard merged.exitCode == 0 else {
            let paths = fields.dropFirst().prefix { !$0.isEmpty }
            throw GitOperationError.pullWouldConflict(
                branch: branch, paths: paths.reduce(into: []) { if !$0.contains($1) { $0.append($1) } })
        }
        guard let tree = fields.first, Self.isObjectID(tree) else {
            throw GitError.other(exit: 1, stderrTail: "git merge-tree did not write a tree.")
        }
        let fetchHead = try await exec(["rev-parse", "--path-format=absolute", "--git-path", "FETCH_HEAD"]).text
            .trimmingCharacters(in: .newlines)
        var message = ""
        if let data = try? Data(contentsOf: URL(filePath: fetchHead)) {
            message = (try? await exec(["fmt-merge-msg", "--into-name", branch], stdin: data).text) ?? ""
        }
        if message.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            message = "Merge remote-tracking branch '\(tracking)' into \(branch)\n"
        }
        return try await exec(
            ["commit-tree"] + (try await profileSigningFlags(.profileDefault)) + ["-p", local, "-p", fetched, "-F", "-", tree],
            stdin: Data(message.utf8)
        ).text.trimmingCharacters(in: .whitespacesAndNewlines)
    }

    /// `pullBranch`'s rebase of `ref`'s commits after `base` (the fork point, as `pull --rebase`'s) onto `fetched`,
    /// written without a working tree: the new tip.
    private func rebaseInMemory(_ branch: String, ref: String, onto fetched: String, from base: String) async throws
        -> String
    {
        guard try await profileSigningFlags(.profileDefault).isEmpty else {
            throw GitOperationError.pullNeedsCheckout(
                branch: branch, reason: "commits are signed here, and only a checked-out rebase signs them")
        }
        // `print`: the ref update comes on stdout (an older replay's only way) and `update-ref` makes it here.
        let result = try await exec(
            ["-c", "replay.refAction=print", "replay", "--onto", fetched, "\(base)..\(ref)"],
            allowedExitCodes: Set(0...255))
        switch result.exitCode {
        case 0: break
        case 1: throw GitOperationError.pullWouldConflict(branch: branch, paths: [])
        default:
            let reason = result.stderrTail.trimmingCharacters(in: .whitespacesAndNewlines)
                .replacingOccurrences(of: "fatal: ", with: "")
            throw GitOperationError.pullNeedsCheckout(branch: branch, reason: reason.isEmpty ? "git replay failed" : reason)
        }
        // `update <ref> <new> <old>`.
        for line in result.text.split(separator: "\n") {
            let words = line.split(separator: " ").map(String.init)
            if words.count == 4, words[0] == "update", words[1] == ref, Self.isObjectID(words[2]) { return words[2] }
        }
        throw GitOperationError.pullNeedsCheckout(branch: branch, reason: "git replay did not rebase \(branch)")
    }

    /// The files of a pull request whose host has no diff API, diffed here: in the lane, `remote`'s branches
    /// `sourceBranch` and `targetBranch` are fetched through the gate with an empty refmap, no tags, no FETCH_HEAD and
    /// no submodule, so the objects arrive and no ref or FETCH_HEAD changes (a stale tracking ref stays stale; a
    /// `refs/histq/*` would show in `log --all`). Then `sourceCommit` is diffed against its merge base with
    /// `targetCommit`, as the host does (a conflicting pull request too), each file parsed as the hosts' diffs are.
    /// The diff takes `--submodule=short`: a global `diff.submodule=log|diff` would put `Submodule …` lines in the
    /// patches. Throws `PullRequestDiffError.fromFork` before any git for a pull request from a fork, `.changed` when
    /// either commit is still missing after the fetch, `.noCommonHistory` when they have no merge base, and
    /// `GitOperationError` for a remote that is not one of `git remote`, a branch name `validateBranchName` refuses or
    /// a commit that is not 40 or 64 hex digits.
    public func pullRequestFiles(
        remote: String, sourceBranch: String, targetBranch: String, sourceCommit: String, targetCommit: String,
        fromFork: Bool
    ) async throws -> [HostedPullRequestFile] {
        if fromFork { throw PullRequestDiffError.fromFork }
        for sha in [sourceCommit, targetCommit] where ![40, 64].contains(sha.utf8.count) || !Self.isObjectID(sha) {
            throw GitOperationError.invalidObjectID(sha)
        }
        let remotes = try await GitInvocation.remoteNames(runner: runner, cwd: cwd, env: env)
        guard !remote.hasPrefix("-"), remotes.contains(remote) else {
            throw GitOperationError.invalidRemoteName(remote)
        }
        try await validateBranchName(sourceBranch)
        try await validateBranchName(targetBranch)
        return try await lane { ops in
            try await ops.networkExec(
                ["fetch", "--refmap=", "--no-tags", "--no-write-fetch-head", "--no-recurse-submodules",
                 "--end-of-options", remote, "refs/heads/\(sourceBranch)", "refs/heads/\(targetBranch)"],
                target: .fetch(remotes: [remote]))
            for sha in [sourceCommit, targetCommit] {
                // `^{commit}`: a bare full-length id passes `--verify` even when its object is missing.
                let found = try await ops.exec(
                    ["rev-parse", "--verify", "--quiet", "--end-of-options", "\(sha)^{commit}"],
                    allowedExitCodes: [0, 1])
                if found.exitCode != 0 { throw PullRequestDiffError.changed }
            }
            let mergeBase = try await ops.exec(
                ["merge-base", "--end-of-options", targetCommit, sourceCommit], allowedExitCodes: [0, 1])
            if mergeBase.exitCode != 0 { throw PullRequestDiffError.noCommonHistory }
            let base = mergeBase.text.trimmingCharacters(in: .whitespacesAndNewlines)
            var arguments = DiffReader.compareArguments(base: base, head: sourceCommit, paths: [], context: nil)
            if let options = arguments.firstIndex(of: "--end-of-options") {
                arguments.insert("--submodule=short", at: options)
            }
            let diff = try await ops.exec(arguments)
            return BitbucketCloudClient.files(fromDiff: diff.stdout)
        }
    }

    /// Pulls the current branch's upstream. With the token, it is split so that only the fetch carries it: a
    /// hardened `fetch <remote>` (which marks the upstream for merge in FETCH_HEAD, as `pull` does), then, with the
    /// write environment and the repo's hooks as usual, `merge FETCH_HEAD` with the mode's flags (pull's own merge
    /// message), or for a rebase what `pull --rebase` runs: `rebase --onto <fetched> <fork point>`, the fetched
    /// commit being FETCH_HEAD's for-merge one (not `@{upstream}`, which a refspec may not map, as for a
    /// `refs/pull/<n>/head` checkout, or may leave stale) and the fork point `merge-base --fork-point @{upstream}
    /// HEAD` taken before the fetch, else the fetched commit itself. Without the token (an upstream on another
    /// host, a local one, none at all) it is one `git pull`, as before.
    ///
    /// `autostash` adds `--autostash` (git stashes the local changes and puts them back after). git exits 0 even when
    /// putting them back conflicts and keeps them in `refs/stash`: a new stash top throws `GitError.autostashKept`.
    /// A merge or rebase that stops on conflicts keeps them in `MERGE_AUTOSTASH` / `rebase-*/autostash` instead and
    /// puts them back on continue or abort: that returns `.autostashPending` (the conflict is not thrown).
    @discardableResult
    public func pull(_ mode: PullMode, autostash: Bool = false) async throws -> PullOutcome {
        let flags: [String] = switch mode {
        case .fastForward: ["--no-rebase", "--ff", "--no-edit"]
        case .fastForwardOnly: ["--no-rebase", "--ff-only"]
        case .rebase: ["--rebase"]
        }
        let auto = autostash ? ["--autostash"] : []
        return try await lane { ops in
            let top = autostash ? try await ops.stashTop() : nil
            // One already there belongs to an earlier stopped pull: this one's failure is its own.
            let pending = autostash ? await ops.autostashPending() : false
            do {
                let remote = ops.credential == nil ? nil : try? await ops.upstreamRemote()
                let decision = await ops.tokenDecision(for: remote.map { .fetch(remotes: [$0]) })
                if case .attach(let matched) = decision, let remote, let credential = ops.credential {
                    // As `pull`, before the fetch moves the tracking ref; nil without one or without a fork point.
                    let forkPoint = mode == .rebase ? await ops.forkPoint() : nil
                    try await ops.exec(
                        ["fetch", "--end-of-options", remote], network: true,
                        environment: ops.tokenEnvironment(.fetch, credential, matched))
                    let candidates = try await ops.mergeCandidates()
                    switch mode {
                    case .fastForward: try await ops.exec(["merge"] + auto + ["--ff", "--no-edit", "FETCH_HEAD"])
                    case .fastForwardOnly: try await ops.exec(["merge"] + auto + ["--ff-only", "FETCH_HEAD"])
                    case .rebase:
                        guard candidates.count == 1, let fetched = candidates.first else {
                            throw GitError.other(exit: 1, stderrTail: "Cannot rebase onto multiple branches.")
                        }
                        try await ops.exec(["rebase"] + auto + ["--onto", fetched, forkPoint ?? fetched])
                    }
                } else {
                    try await ops.withheldExec(decision) { try await ops.exec(["pull"] + flags + auto, network: true) }
                }
            } catch {
                guard autostash else { throw error }
                if let now = try await ops.stashTop(), now != top { throw GitError.autostashKept(now) }
                guard !pending, await ops.autostashPending() else { throw error }
                return .autostashPending
            }
            if autostash, let now = try await ops.stashTop(), now != top { throw GitError.autostashKept(now) }
            return .done
        }
    }

    /// What `pull` did with an auto-stash that did not simply come back.
    public enum PullOutcome: Sendable, Equatable {
        /// Pulled; the local changes (if any were stashed) are back.
        case done
        /// The merge or rebase stopped on conflicts; git holds the local changes until it is continued or aborted.
        case autostashPending
    }

    /// The object ids the fetch marked for merge in FETCH_HEAD. Fails as `git pull` does when there is none (the
    /// upstream branch was deleted on the remote, or no `branch.<name>.merge`).
    private func mergeCandidates() async throws -> [String] {
        let path = try await runner.run(
            ["rev-parse", "--path-format=absolute", "--git-path", "FETCH_HEAD"], cwd: cwd, env: env).text
        let fetchHead = (try? String(contentsOfFile: path.trimmingCharacters(in: .newlines), encoding: .utf8)) ?? ""
        // `<oid>\t<empty or not-for-merge>\t<description>` per line.
        let candidates = fetchHead.split(separator: "\n").compactMap { line -> String? in
            let fields = line.split(separator: "\t", omittingEmptySubsequences: false)
            guard fields.count >= 2, fields[1].isEmpty, Self.isObjectID(String(fields[0])) else { return nil }
            return String(fields[0])
        }
        guard candidates.isEmpty else { return candidates }
        throw GitError.other(
            exit: 1, stderrTail: "Your configuration specifies a branch to merge from the remote, but no such ref "
                + "was fetched.")
    }

    /// `merge-base --fork-point @{upstream} HEAD` (with `branch`: its upstream and it), as `pull --rebase` computes
    /// it; nil when the upstream is not a tracking ref (git cannot resolve `@{upstream}`) or has no fork point, and
    /// `pull` then rebases from the fetched commit too.
    private func forkPoint(of branch: String? = nil) async -> String? {
        let upstream = branch.map { "\($0)@{upstream}" } ?? "@{upstream}"
        let result = try? await runner.run(
            ["merge-base", "--fork-point", upstream, branch.map { "refs/heads/\($0)" } ?? "HEAD"], cwd: cwd, env: env,
            allowedExitCodes: [0, 1, 128])
        let text = result?.exitCode == 0 ? result?.text.trimmingCharacters(in: .newlines) : nil
        return text.flatMap { Self.isObjectID($0) ? $0 : nil }
    }

    /// The remote `pull` fetches from: `branch.<current branch>.remote`. Throws on a detached HEAD or without one.
    private func upstreamRemote() async throws -> String {
        let branch = try await runner.run(["symbolic-ref", "--short", "-q", "HEAD"], cwd: cwd, env: env).text
            .trimmingCharacters(in: .newlines)
        return try await runner.run(["config", "--get", "branch.\(branch).remote"], cwd: cwd, env: env).text
            .trimmingCharacters(in: .newlines)
    }

    /// Pushes the local `branch` to `remoteBranch` (default: the same name) on `remote`. `setUpstream`
    /// adds `-u`. `forceWithLease` is the sha the remote branch must still have
    /// (`--force-with-lease=refs/heads/<remoteBranch>:<sha>`); otherwise the push is refused
    /// (`GitError.nonFastForward`).
    public func push(
        branch: String, to remote: String, as remoteBranch: String? = nil, setUpstream: Bool = false,
        forceWithLease expected: String? = nil
    ) async throws {
        let target = "refs/heads/" + (remoteBranch ?? branch)
        var args = ["push"]
        if setUpstream { args.append("-u") }
        if let expected {
            guard Self.isObjectID(expected) else { throw GitOperationError.invalidObjectID(expected) }
            args.append("--force-with-lease=\(target):\(expected)")
        }
        try await push(args + ["--end-of-options", remote, "refs/heads/\(branch):\(target)"], to: remote)
    }

    /// Mirrors every ref to `remote` (`push --mirror`: deletes remote refs missing here). The caller confirms.
    public func pushMirror(to remote: String) async throws {
        try await push(["push", "--mirror", "--end-of-options", remote], to: remote)
    }

    /// One push to `remote` in the lane, through the token gate.
    private func push(_ args: [String], to remote: String) async throws {
        try await lane { ops in try await ops.networkExec(args, target: .push(remote: remote)) }
    }

    // MARK: - Branches

    /// Creates `name` at `revision` (a commit or branch); `checkout` also switches to it.
    public func createBranch(_ name: String, from revision: String, checkout: Bool = false) async throws {
        try await validateBranchName(name)
        try await journaled(
            .createBranch, "Create branch \(name)", mode: checkout ? .carry : .index, refs: ["refs/heads/\(name)"]
        ) { ops in
            if checkout {
                try await ops.exec(["checkout", "-b", name, "--end-of-options", revision, "--"])
            } else {
                try await ops.exec(["branch", "--end-of-options", name, revision])
            }
        }
    }

    public func renameBranch(_ name: String, to newName: String) async throws {
        try await validateBranchName(newName)
        try await journaled(
            .renameBranch, "Rename branch \(name) to \(newName)", mode: .index,
            refs: ["refs/heads/\(name)", "refs/heads/\(newName)"]
        ) { ops in
            try await ops.exec(["branch", "-m", "--end-of-options", name, newName])
        }
    }

    /// `-d` (refuses an unmerged branch) or `-D` with `force`.
    public func deleteBranch(_ name: String, force: Bool = false) async throws {
        try await journaled(.deleteBranch, "Delete branch \(name)", mode: .index, refs: ["refs/heads/\(name)"]) { ops in
            try await ops.exec(["branch", force ? "-D" : "-d", "--end-of-options", name])
        }
    }

    /// Renames a branch on `remote`: pushes `<remote>/<name>` as `newName`, then deletes `name` there.
    public func renameRemoteBranch(_ name: String, to newName: String, on remote: String) async throws {
        try await validateBranchName(newName)
        try await lane { ops in
            try await ops.networkExec(
                ["push", "--end-of-options", remote, "refs/remotes/\(remote)/\(name):refs/heads/\(newName)"],
                target: .push(remote: remote))
            try await ops.networkExec(
                ["push", "--end-of-options", remote, ":refs/heads/\(name)"], target: .push(remote: remote))
        }
    }

    public func deleteRemoteBranch(_ name: String, on remote: String) async throws {
        try await push(["push", "--end-of-options", remote, ":refs/heads/\(name)"], to: remote)
    }

    /// Sets the upstream of `branch` to `upstream` (e.g. `origin/main`).
    public func setUpstream(of branch: String, to upstream: String) async throws {
        try await write(["branch", "--set-upstream-to=\(upstream)", "--end-of-options", branch])
    }

    // MARK: - Remotes

    public func addRemote(_ name: String, url: String) async throws {
        try await validateRemoteName(name)
        try Self.validateRemoteURL(url)
        try await write(["remote", "add", "--end-of-options", name, url])
    }

    public func removeRemote(_ name: String) async throws {
        try await write(["remote", "remove", "--end-of-options", name])
    }

    public func renameRemote(_ name: String, to newName: String) async throws {
        try await validateRemoteName(newName)
        try await write(["remote", "rename", "--end-of-options", name, newName])
    }

    public func setRemoteURL(_ name: String, url: String) async throws {
        try Self.validateRemoteURL(url)
        try await write(["remote", "set-url", "--end-of-options", name, url])
    }

    // MARK: - Worktrees

    /// What a new worktree checks out.
    public enum WorktreeSource: Sendable, Equatable {
        /// An existing local branch by its short name (`develop`); git refuses one checked out elsewhere.
        case branch(String)
        /// A commit by its full or abbreviated object id (resolve a name with `rev-parse` first): detached, or the
        /// start of a new branch.
        case commit(String)
    }

    /// Adds a worktree at `path` (absolute; its parent must exist and it must not) checking out `source`, or a new
    /// branch `newBranch` started there. Not journaled: undo never touches another worktree's files.
    public func addWorktree(at path: String, from source: WorktreeSource, newBranch: String? = nil) async throws {
        if let newBranch { try await validateBranchName(newBranch) }
        if case .branch(let name) = source {
            // A short name: `refs/heads/x` would be taken as a commit and detach. Checked as a ref that exists, so a
            // name git would DWIM into a remote-tracking branch or a commit never gets that far.
            guard Self.isSafeName(name), await checkRefFormat("refs/heads/\(name)") else {
                throw GitOperationError.invalidBranchName(name)
            }
        }
        let args = try Self.addWorktreeArguments(path: path, source: source, newBranch: newBranch)
        try await lane { ops in
            if case .branch(let name) = source {
                let exists = try await ops.exec(
                    ["show-ref", "--verify", "--quiet", "refs/heads/\(name)"], allowedExitCodes: [0, 1])
                guard exists.exitCode == 0 else { throw GitOperationError.invalidBranchName(name) }
            }
            try await ops.exec(args)
        }
    }

    /// `worktree add [-b <new> | --detach] --end-of-options <path> <commit-ish>`: the path and the revision can never
    /// be read as options. Throws for a bad path, a commit that is not an object id, or a new branch name with a
    /// leading `-` (`addWorktree` also checks it with `check-ref-format`).
    public static func addWorktreeArguments(path: String, source: WorktreeSource, newBranch: String?) throws
        -> [String]
    {
        try validateWorktreePath(path)
        var args = ["worktree", "add"]
        if let newBranch {
            guard isSafeName(newBranch) else { throw GitOperationError.invalidBranchName(newBranch) }
            args += ["-b", newBranch]
        }
        let revision: String
        switch source {
        case .branch(let name):
            guard isSafeName(name) else { throw GitOperationError.invalidBranchName(name) }
            revision = name
        case .commit(let id):
            guard isObjectID(id) else { throw GitOperationError.invalidObjectID(id) }
            if newBranch == nil { args.append("--detach") }
            revision = id
        }
        return args + ["--end-of-options", path, revision]
    }

    /// A new worktree's folder: absolute, not `/`, no control characters, no `.`/`..` component, its parent an
    /// existing folder and itself not there yet.
    public static func validateWorktreePath(_ path: String) throws {
        let components = path.split(separator: "/", omittingEmptySubsequences: false).dropFirst()
        guard path.hasPrefix("/"), path.count > 1, !path.hasSuffix("/"),
              !path.unicodeScalars.contains(where: { CharacterSet.controlCharacters.contains($0) }),
              !components.contains(where: { $0.isEmpty || $0 == "." || $0 == ".." })
        else { throw GitOperationError.invalidWorktreePath(path) }
        var isFolder: ObjCBool = false
        let parent = (path as NSString).deletingLastPathComponent
        guard FileManager.default.fileExists(atPath: parent, isDirectory: &isFolder), isFolder.boolValue,
              (try? FileManager.default.attributesOfItem(atPath: path)) == nil
        else { throw GitOperationError.invalidWorktreePath(path) }
    }

    /// Removes the linked worktree `path` (as `git worktree list` gives it) and its folder. Refuses the main worktree
    /// and the one these operations run in (git would delete the folder under the caller), and any path the list,
    /// read in the same lane, does not have. Git refuses a worktree with changes or untracked files unless `force`;
    /// pass it only after the user chose to lose them.
    public func removeWorktree(_ path: String, force: Bool = false) async throws {
        try await lane { ops in
            let listed = try await ops.exec(StashWorktreeReader.worktreeArguments).stdout
            guard let worktree = StashWorktreeReader.parseWorktrees(listed).first(where: { $0.path == path }) else {
                throw GitOperationError.notAWorktree(path)
            }
            guard !worktree.isMain else { throw GitOperationError.mainWorktree(path) }
            let target = URL(filePath: path).resolvingSymlinksInPath().path
            let here = ops.cwd.resolvingSymlinksInPath().path
            guard here != target, !here.hasPrefix(target.hasSuffix("/") ? target : target + "/") else {
                throw GitOperationError.currentWorktree(path)
            }
            try await ops.exec(Self.removeWorktreeArguments(path: path, force: force))
        }
    }

    /// `worktree remove [--force] --end-of-options <path>`.
    public static func removeWorktreeArguments(path: String, force: Bool) -> [String] {
        ["worktree", "remove"] + (force ? ["--force"] : []) + ["--end-of-options", path]
    }

    /// Drops the records of worktrees whose folder is gone (`git worktree prune`).
    public func pruneWorktrees() async throws {
        try await write(["worktree", "prune"])
    }

    // MARK: - Maintenance

    /// Writes the commit-graph (with changed-path Bloom filters) so the log and the graph read faster in big repos.
    /// No timeout (a local write has none; a huge repo takes minutes) and not journaled: it changes no ref, index or
    /// working tree. Outside the lane, so the writes started meanwhile don't wait minutes behind it: git takes its own
    /// `commit-graph-chain.lock` (as `git maintenance` does when it runs the same write beside other commands).
    public func optimizeRepository() async throws {
        try await exec(["commit-graph", "write", "--reachable", "--split", "--changed-paths"])
    }

    // MARK: - Ignore

    /// Where `ignore(pattern:in:)` adds its line.
    public enum IgnoreFile: Sendable {
        /// The `.gitignore` at the worktree's top level (committed, shared).
        case gitignore
        /// `info/exclude` in the git dir (`rev-parse --git-path`; a linked worktree uses the main repo's): this clone only.
        case infoExclude
    }

    /// Appends `pattern` as one line to `file`, in one lane. The existing bytes stay as they are (a missing final
    /// newline is added first); the result is written to a temp file and renamed, keeping the file's mode. A
    /// symlinked file or `info` folder throws `UndoError.unsafePath` (a missing `info` folder is made); an empty
    /// pattern or one with a line break throws `GitOperationError.unsupported`. Not journaled: undo covers refs, the
    /// index and HEAD, not this file.
    public func ignore(pattern: String, in file: IgnoreFile) async throws {
        guard !pattern.isEmpty, !pattern.contains(where: \.isNewline) else {
            throw GitOperationError.unsupported("an ignore pattern that is empty or has a line break")
        }
        try await lane { ops in
            let args = switch file {
            case .gitignore: ["rev-parse", "--show-toplevel"]
            // Not `--path-format=absolute`: it resolves a symlinked `info` folder, which must be refused instead.
            case .infoExclude: ["rev-parse", "--git-path", "info/exclude"]
            }
            let text = try await ops.exec(args).text
            let path = text.hasSuffix("\n") ? String(text.dropLast()) : text
            let target = switch file {
            case .gitignore: URL(filePath: path, directoryHint: .isDirectory).appending(path: ".gitignore")
            case .infoExclude:
                // Relative to cwd as a folder (a cwd URL without a trailing slash would resolve against its parent).
                URL(filePath: path, relativeTo: URL(filePath: ops.cwd.path, directoryHint: .isDirectory)).absoluteURL
            }
            try Self.appendLine(Data((pattern + "\n").utf8), to: target)
        }
    }

    /// Appends `line` to `file` (atomic write, mode kept): refuses a symlinked file or parent folder, makes a missing
    /// parent folder, adds a final newline to content that lacks one.
    private static func appendLine(_ line: Data, to file: URL) throws {
        var info = stat()
        let folder = file.deletingLastPathComponent().path
        if lstat(folder, &info) != 0 {
            guard errno == ENOENT, mkdir(folder, 0o755) == 0 else { throw UndoError.unsafePath(file.path) }
        } else if info.st_mode & S_IFMT != S_IFDIR {
            throw UndoError.unsafePath(file.path)
        }
        var content = Data()
        var mode: mode_t?
        if lstat(file.path, &info) == 0 {
            guard info.st_mode & S_IFMT == S_IFREG else { throw UndoError.unsafePath(file.path) }
            content = try Data(contentsOf: file)
            mode = info.st_mode & 0o7777
        } else if errno != ENOENT {
            throw UndoError.unsafePath(file.path)
        }
        if let last = content.last, last != UInt8(ascii: "\n") { content.append(UInt8(ascii: "\n")) }
        content.append(line)
        try content.write(to: file, options: .atomic)
        if let mode { try FileManager.default.setAttributes([.posixPermissions: mode], ofItemAtPath: file.path) }
    }

    /// The ignore line for one file, anchored at the top level: `/<path>` (`path` relative to the worktree's top
    /// level, as `git status` gives it).
    public static func ignorePattern(file path: String) -> String { "/" + ignoreEscaped(path) }

    /// The ignore line for every file ending in `.<ext>`, in any folder: `*.<ext>`.
    public static func ignorePattern(extension ext: String) -> String { "*." + ignoreEscaped(ext) }

    /// The ignore line for one folder (relative to the top level, no trailing slash), anchored: `/<dir>/`.
    public static func ignorePattern(folder path: String) -> String { "/" + ignoreEscaped(path) + "/" }

    /// `text` with gitignore's special characters backslash-escaped so it matches only itself: `\ * ? [` anywhere, a
    /// leading `#` (comment) or `!` (negation), and each trailing space (git trims unescaped ones).
    private static func ignoreEscaped(_ text: String) -> String {
        let kept = text.count - text.reversed().prefix { $0 == " " }.count
        var escaped = ""
        for (offset, char) in text.enumerated() {
            if "\\*?[".contains(char) || offset == 0 && "#!".contains(char) || offset >= kept { escaped.append("\\") }
            escaped.append(char)
        }
        return escaped
    }

    // MARK: - Merge, rebase, cherry-pick, revert, reset

    /// Merges `revision` into the current branch; nil `mode` passes no flag (git's config decides). A conflict throws
    /// `GitError.conflict` and leaves the merge in progress (see `RepoState`); `.fastForwardOnly` throws
    /// `GitError.nonFastForward` when the branches diverged.
    public func merge(_ revision: String, mode: MergeMode? = nil) async throws {
        let flags: [String] = switch mode {
        case nil: []
        case .fastForward: ["--ff"]
        case .fastForwardOnly: ["--ff-only"]
        case .noFastForward: ["--no-ff"]
        }
        try await journaled(.merge, "Merge \(Self.shortRevision(revision))", mode: .carry) { ops in
            // An empty `merge.suppressDest` keeps "into <branch>" in the message for every branch (git drops it for main).
            try await ops.exec(["-c", "merge.suppressDest=", "merge", "--no-edit"] + flags + ["--end-of-options", revision])
        }
    }

    /// Whether `ancestor` is an ancestor of (or the same commit as) `descendant` (`merge-base --is-ancestor`). Throws
    /// when git fails otherwise (an unknown revision).
    public func isAncestor(_ ancestor: String, of descendant: String) async throws -> Bool {
        let result = try await runner.run(
            ["merge-base", "--is-ancestor", "--end-of-options", ancestor, descendant], cwd: cwd, env: env,
            allowedExitCodes: [0, 1])
        return result.exitCode == 0
    }

    /// Rebases the current branch onto `upstream`. `autostash`: the tracked local changes are stashed first (untracked
    /// files stay where they are) and put back on the rebased branch, and nothing changes when anything conflicts: a
    /// commit that does not replay cleanly (the rebase is aborted) or changes that do not apply cleanly to the rebased
    /// branch (a trial apply, then a hard reset to where the branch was). Both throw
    /// `GitOperationError.rebaseWouldConflict` once the branch and the changes are back as they were.
    public func rebase(onto upstream: String, autostash: Bool = false) async throws {
        let saved = StashHash()
        let save: @Sendable (GitOperations) async throws -> String? = { ops in
            let hash = try await ops.saveAutostash(includeUntracked: false)
            saved.value.withLock { $0 = hash }
            return hash
        }
        try await journaled(
            .rebase, "Rebase onto \(Self.shortRevision(upstream))", mode: .carry, before: autostash ? save : nil,
            after: autostash ? Self.restoreAutostash : nil
        ) { ops in
            if let hash = saved.value.withLock({ $0 }) {
                try await ops.rebaseOrRollBack(onto: upstream, stash: hash)
            } else {
                try await ops.exec(["rebase", "--end-of-options", upstream])
            }
        }
    }

    /// `rebase(onto:autostash:)`'s body with the changes in the stash `hash`: the tree is clean, so a failure leaves
    /// it as the stash push did and `restoreAutostash` pops the stash back. A clean trial apply is reset away too:
    /// the real one runs in `after`, once the journal has recorded the rebase.
    private func rebaseOrRollBack(onto upstream: String, stash hash: String) async throws {
        let original = try await exec(["rev-parse", "--verify", "HEAD"]).text.trimmingCharacters(in: .newlines)
        do {
            try await exec(["rebase", "--end-of-options", upstream])
        } catch {
            guard (try? await RepoState.readOperation(runner: runner, cwd: cwd, env: env)) == .rebase else { throw error }
            let paths = await unmergedPaths()
            try await exec(["rebase", "--abort"])
            throw GitOperationError.rebaseWouldConflict(paths: paths, localChanges: false)
        }
        let ref = try await stashRef(hash)
        let clean = await appliesCleanly(["stash", "apply", "--index", "--end-of-options", ref])
        let paths = clean ? [] : await unmergedPaths()
        try await exec(["reset", "-q", "--hard"] + (clean ? [] : ["--end-of-options", original, "--"]))
        if !clean { throw GitOperationError.rebaseWouldConflict(paths: paths, localChanges: true) }
    }

    /// The stash `rebase(onto:autostash:)`'s `before` pushed, for its body.
    private final class StashHash: Sendable {
        let value = Mutex<String?>(nil)
    }

    /// The unmerged paths, relative to the top level.
    private func unmergedPaths() async -> [String] {
        let text = (try? await exec(["diff", "--name-only", "--diff-filter=U", "-z"]))?.text ?? ""
        return text.split(separator: "\0").map(String.init)
    }

    /// Fast-forwards the local `branch` to `source`, a full ref (`refs/heads/x`, `refs/remotes/origin/x`). Refused
    /// (`GitError.nonFastForward`) unless `branch` is an ancestor of `source`. The checked-out branch moves with
    /// `merge --ff-only` (its index and files follow); another branch with a local `fetch . <source>:refs/heads/<branch>`,
    /// which also refuses a branch checked out in another worktree.
    public func fastForward(_ branch: String, to source: String) async throws {
        try await validateBranchName(branch)
        guard source.hasPrefix("refs/"), await checkRefFormat(source) else {
            throw GitOperationError.invalidBranchName(source)
        }
        try await lane { ops in
            let head = try await ops.exec(["symbolic-ref", "-q", "HEAD"], allowedExitCodes: [0, 1])
            if head.text.trimmingCharacters(in: .whitespacesAndNewlines) == "refs/heads/\(branch)" {
                try await ops.exec(["merge", "--ff-only", "--end-of-options", source])
            } else {
                // Nothing for a submodule comes from here.
                try await ops.exec(
                    ["fetch", "--no-write-fetch-head", "--no-recurse-submodules", "--end-of-options", ".",
                     "\(source):refs/heads/\(branch)"])
            }
        }
    }

    /// Cherry-picks `commits` in order; `mainline` (1 or 2) picks a merge relative to that parent.
    public func cherryPick(_ commits: [String], mainline: Int? = nil) async throws {
        guard !commits.isEmpty else { throw GitOperationError.unsupported("cherry-pick without commits") }
        let flags = try Self.mainlineFlags(mainline)
        let title = commits.count == 1 ? "Cherry-pick \(Self.shortRevision(commits[0]))" : "Cherry-pick \(commits.count) commits"
        try await journaled(.cherryPick, title, mode: .carry) { ops in
            try await ops.exec(["cherry-pick"] + flags + ["--end-of-options"] + commits)
        }
    }

    /// Reverts `commit`; a merge needs `mainline` (1 = keep the first parent's side, 2 = the second's).
    public func revert(_ commit: String, mainline: Int? = nil) async throws {
        let flags = try Self.mainlineFlags(mainline)
        try await journaled(.revert, "Revert \(Self.shortRevision(commit))", mode: .carry) { ops in
            try await ops.exec(["revert", "--no-edit"] + flags + ["--end-of-options", commit])
        }
    }

    // MARK: - Patches

    /// What `applyPatchToWorkingTree` did.
    public enum PatchApplyOutcome: Sendable {
        /// Plain `git apply`: the changes are unstaged, new files untracked.
        case applied
        /// `git apply --3way` merged it cleanly: the result is staged.
        case merged
        /// `git apply --3way` left conflicted files to resolve.
        case conflicts
    }

    /// Applies `patch` (a diff or a mail series, on stdin) to the working tree from the worktree's top level, not
    /// journaled: plain `apply` when `apply --check` passes, else `apply --3way`. Its exit 1 means conflicts or a
    /// refusal (nothing written), so the outcome comes from the unmerged paths before and after; a refusal throws.
    public func applyPatchToWorkingTree(_ patch: Data) async throws -> PatchApplyOutcome {
        try await lane { cwdOps in
            let ops = try await UndoJournal.topLevel(cwdOps).ops
            let unmerged = { Set(try await RepoState.conflictedPaths(runner: ops.runner, cwd: ops.cwd, env: ops.env)) }
            let unmergedBefore = try await unmerged()
            let check = try await ops.exec(
                ["apply", "--check", "--whitespace=nowarn"], stdin: patch, allowedExitCodes: [0, 1])
            if check.exitCode == 0 {
                try await ops.exec(["apply", "--whitespace=nowarn"], stdin: patch)
                return .applied
            }
            let result = try await ops.exec(
                ["apply", "--3way", "--whitespace=nowarn"], stdin: patch, allowedExitCodes: [0, 1])
            if !(try await unmerged()).subtracting(unmergedBefore).isEmpty { return .conflicts }
            guard result.exitCode == 0 else {
                throw GitError.other(exit: result.exitCode, stderrTail: result.stderrTail)
            }
            return .merged
        }
    }

    /// Applies the mail series `patch` (`count` patches, on stdin) as commits with `git am --3way` from the
    /// worktree's top level. A conflict leaves the am session for continue, skip or abort, pending in the journal
    /// like a stopped cherry-pick. A stop without conflicts (a patch that does not apply) is aborted before the error
    /// is rethrown, only when no operation was in progress before, am is in progress now and nothing is unmerged, so
    /// an am started elsewhere is never thrown away (`am --abort` keeps unrelated local changes).
    public func applyMailbox(_ patch: Data, count: Int) async throws {
        let title = count == 1 ? "Apply patch" : "Apply \(count) patches"
        try await journaled(.am, title, mode: .carry) { cwdOps in
            let ops = try await UndoJournal.topLevel(cwdOps).ops
            let operation = { try await RepoState.readOperation(runner: ops.runner, cwd: ops.cwd, env: ops.env) }
            let before = try await operation()
            do {
                try await ops.exec(["am", "--3way"], stdin: patch)
            } catch {
                if before == .none, (try? await operation()) == .am,
                   (try? await RepoState.conflictedPaths(runner: ops.runner, cwd: ops.cwd, env: ops.env))?.isEmpty
                    == true
                {
                    _ = try? await ops.exec(Self.sequencerArguments(.am, "--abort"))
                }
                throw error
            }
        }
    }

    /// Moves the current branch to `revision`: soft keeps index and files, mixed keeps files, hard resets both.
    public func reset(to revision: String, mode: ResetMode) async throws {
        // A hard reset throws the working tree's changes away: the journal keeps them like a discard.
        let content: UndoJournal.ContentScope? =
            mode == .hard ? .init(paths: ["."], untrackedPaths: nil, wholeWorktree: true) : nil
        try await journaled(
            .reset, "Reset to \(Self.shortRevision(revision))", mode: mode == .hard ? .discard : .index, content: content
        ) { ops in
            try await ops.exec(["reset", "-q", "--\(mode.rawValue)", "--end-of-options", revision, "--"])
        }
    }

    /// "Uncommit": soft reset to `HEAD~1` (the commit's changes stay staged).
    public func uncommit() async throws {
        try await reset(to: "HEAD~1", mode: .soft)
    }

    // MARK: - Conflicts

    /// Resolves the conflicted `path` (relative to `cwd`): writes `content` to it (`writeResolution`; nil deletes it)
    /// and stages it, in one lane. While a merge, rebase, cherry-pick or revert is stopped, undo puts the conflict back
    /// as long as that operation is still at the same stop.
    public func resolve(path: String, content: Data?) async throws {
        try await lane { ops in
            let start = await ops.journal?.beginResolve(path, ops: ops)
            try Self.writeResolution(content, to: path, cwd: ops.cwd)
            try await ops.exec(["--literal-pathspecs", "add", "-A", "--", path])
            if let start { await ops.journal?.finishResolve(start, title: "Resolve \(path)", ops: ops) }
        }
    }

    /// Writes a resolution into the working tree: atomically (a temporary file renamed over the old one, so a crash
    /// never leaves half a file and a symlink is replaced, not followed), keeping the old file's permissions. nil
    /// deletes the file. `path` must stay inside `cwd` (`UndoJournal.safeFile`: no absolute path, no `..`, no `.git`,
    /// no folder that is a symlink out; missing folders are created).
    public static func writeResolution(_ content: Data?, to path: String, cwd: URL) throws {
        let file = try UndoJournal.safeFile(path, in: cwd)
        let fm = FileManager.default
        // attributesOfItem does not follow a symlink at the file itself; the atomic write and the removal replace or
        // remove that link, never its target.
        let attributes = try? fm.attributesOfItem(atPath: file.path)
        guard let content else {
            if attributes != nil { try fm.removeItem(at: file) }
            return
        }
        try content.write(to: file, options: .atomic)
        if attributes?[.type] as? FileAttributeType == .typeRegular, let mode = attributes?[.posixPermissions] {
            try fm.setAttributes([.posixPermissions: mode], ofItemAtPath: file.path)
        }
    }

    // MARK: - Continue, abort, skip

    /// A continue that completes the operation makes it undoable as a whole (back to before it started).
    public func continueOperation(_ operation: RepoState.Operation) async throws {
        let args = try Self.sequencerArguments(operation, "--continue")
        try await journaled(Self.journalKind(operation), "Continue", mode: .carry, completesOperation: true) { ops in
            try await ops.exec(args)
        }
    }

    /// `merge --abort` / `rebase --abort` also put back an auto-stash the stopped pull holds.
    public func abortOperation(_ operation: RepoState.Operation) async throws {
        let args = try Self.sequencerArguments(operation, "--abort")
        try await lane { ops in
            try await ops.exec(args)
            ops.journal?.clearPending()
        }
    }

    /// Skips the current commit of a rebase, cherry-pick or revert (`git merge` has no `--skip`).
    public func skipOperation(_ operation: RepoState.Operation) async throws {
        if operation == .merge { throw GitOperationError.unsupported("git merge has no --skip") }
        let args = try Self.sequencerArguments(operation, "--skip")
        try await journaled(Self.journalKind(operation), "Skip", mode: .carry, completesOperation: true) { ops in
            try await ops.exec(args)
        }
    }

    // MARK: - Stashes

    /// Stashes the working tree and index (`-u`: untracked files too). With `paths`, only their changes leave the
    /// working tree (git still records the whole index in the stash). Undo puts the touched paths back as they were
    /// and drops the stash (`UndoJournal.finishStashSave`).
    public func stashPush(message: String? = nil, includeUntracked: Bool = true, paths: [String] = []) async throws {
        let args = ["stash", "push"] + (includeUntracked ? ["-u"] : []) + (message.map { ["--message=\($0)"] } ?? [])
        let push = paths.isEmpty ? args : ["--literal-pathspecs"] + args + ["--"] + paths
        try await lane { ops in
            let start = await ops.journal?.beginStashSave(ops)
            try await ops.exec(push)
            if let start { await ops.journal?.finishStashSave(start, ops: ops) }
        }
    }

    /// What a `stash apply` or `pop` did.
    public struct StashApplyOutcome: Equatable, Sendable {
        /// It applied without conflicts. false: it left conflicted files to resolve (a pop then kept the stash).
        public var applied: Bool
        /// Undo can take it back: the journal recorded it (`UndoJournal.finishStashApply`).
        public var undoable: Bool
    }

    /// The stash ops take the stash's commit hash; a hash no longer listed throws `GitOperationError.stashNotFound`.
    /// Undo puts the paths the stash touched back as they were and, for a pop, stores the stash back.
    @discardableResult
    public func stashPop(_ hash: String) async throws -> StashApplyOutcome {
        try await stash("pop", hash)
    }

    @discardableResult
    public func stashApply(_ hash: String) async throws -> StashApplyOutcome {
        try await stash("apply", hash)
    }

    /// Undo stores the stash back at the top, with its message.
    public func stashDrop(_ hash: String) async throws {
        try await lane { ops in
            let stashes = try await ops.stashList()
            guard let position = stashes.firstIndex(where: { $0.hash == hash }) else {
                throw GitOperationError.stashNotFound(hash)
            }
            try await ops.exec(["stash", "drop", "--end-of-options", "stash@{\(position)}"])
            ops.journal?.recordStash(
                .stashDrop, title: "Drop stash", stash: UndoJournal.StashRef(hash: hash, message: stashes[position].message),
                paths: nil)
        }
    }

    /// Writes `path` as the stash `hash` has it into the working tree (the index stays); `untracked`: from the stash's
    /// untracked-files commit (`<hash>^3`).
    public func stashRestoreFile(_ hash: String, path: String, untracked: Bool) async throws {
        guard Self.isObjectID(hash) else { throw GitOperationError.invalidObjectID(hash) }
        try await write(
            ["--literal-pathspecs", "restore", "--source=\(hash)\(untracked ? "^3" : "")", "--worktree", "--", path])
    }

    /// One `stash apply` or `pop` of the stash whose commit is `hash`, its `stash@{n}` looked up in the lane. One that
    /// stops on conflicts returns `applied: false` instead of throwing; one git refused (nothing applied) throws.
    private func stash(_ verb: String, _ hash: String) async throws -> StashApplyOutcome {
        try await lane { ops in
            let ref = try await ops.stashRef(hash)
            // `:/`: the whole worktree, also when `cwd` is a subfolder.
            let unmerged = { (try? await ops.exec(["ls-files", "--unmerged", "--", ":/"]))?.stdout.isEmpty == false }
            let wasUnmerged = await unmerged()
            let start = await ops.journal?.beginStashApply(hash, ops: ops)
            do {
                try await ops.exec(["stash", verb, "--end-of-options", ref])
            } catch {
                guard !wasUnmerged, await unmerged() else { throw error }
                return StashApplyOutcome(applied: false, undoable: false)
            }
            guard let start, let journal = ops.journal else { return StashApplyOutcome(applied: true, undoable: false) }
            return StashApplyOutcome(
                applied: true, undoable: await journal.finishStashApply(start, pop: verb == "pop", ops: ops))
        }
    }

    /// `stash@{n}` of the stash whose commit is `hash`, from `stash list` (git takes no bare sha as a stash
    /// reference). Only call it from inside `lane`, so the index cannot go stale.
    private func stashRef(_ hash: String) async throws -> String {
        guard let index = try await stashList().firstIndex(where: { $0.hash == hash }) else {
            throw GitOperationError.stashNotFound(hash)
        }
        return "stash@{\(index)}"
    }

    /// The stashes, `stash@{0}` first: commit hash and reflog message (what `stash store -m` takes). Inside `lane`.
    func stashList() async throws -> [(hash: String, message: String)] {
        try await exec(["stash", "list", "--format=%H %gs"]).text.split(separator: "\n").map { line in
            let parts = line.split(separator: " ", maxSplits: 1, omittingEmptySubsequences: false)
            return (String(parts[0]), parts.count > 1 ? String(parts[1]) : "")
        }
    }

    /// The commit `refs/stash` points to; nil without stashes. Inside `lane`.
    func stashTop() async throws -> String? {
        let result = try await exec(["rev-parse", "-q", "--verify", "refs/stash"], allowedExitCodes: [0, 1])
        return result.exitCode == 0 ? result.text.trimmingCharacters(in: .newlines) : nil
    }

    /// `journaled`'s hooks for an auto-stash.
    private static let saveAutostash: @Sendable (GitOperations) async throws -> String? = { try await $0.saveAutostash() }
    private static let restoreAutostash: @Sendable (GitOperations, String?, (any Error)?) async throws -> Void = {
        try await $0.restoreAutostash($1, failure: $2)
    }

    /// `journaled`'s `before:` for an auto-stash: `stash push -u` (`-u` only with `includeUntracked`). Returns the new
    /// stash's hash; nil when there was nothing to save (an empty push leaves `refs/stash` as it was, so nothing is
    /// put back later).
    private func saveAutostash(includeUntracked: Bool = true) async throws -> String? {
        let top = try await stashTop()
        try await exec(["stash", "push"] + (includeUntracked ? ["-u"] : []))
        let saved = try await stashTop()
        return saved == top ? nil : saved
    }

    /// `journaled`'s `after:` for the auto-stash `hash`. When the body failed, `stash pop --index` (the tree is as the
    /// push left it). Else `stash apply --index`, and only when git refused before changing anything (status as
    /// before, e.g. "Conflicts in index") one plain `stash apply`. Only a clean `--index` apply (exit 0, nothing
    /// unmerged) drops the stash; anything else keeps it and throws `GitError.autostashKept` (a plain apply ignores
    /// the stashed index, so staged-only content would exist only in the stash).
    private func restoreAutostash(_ hash: String?, failure: (any Error)?) async throws {
        guard let hash else { return }
        // Every way out but a clean restore names the stash: the changes may be nowhere else.
        guard let ref = try? await stashRef(hash) else { throw GitError.autostashKept(hash) }
        if failure != nil {
            guard await appliesCleanly(["stash", "pop", "--index", "--end-of-options", ref]) else {
                throw GitError.autostashKept(hash)
            }
            return
        }
        let status = ["status", "--porcelain=v1", "-z", "--untracked-files=all"]
        let before = try? await exec(status).stdout
        if await appliesCleanly(["stash", "apply", "--index", "--end-of-options", ref]) {
            guard (try? await exec(["stash", "drop", "--end-of-options", ref])) != nil else {
                throw GitError.autostashKept(hash)
            }
            return
        }
        if let before, (try? await exec(status))?.stdout == before {
            _ = try? await exec(["stash", "apply", "--end-of-options", ref])
        }
        throw GitError.autostashKept(hash)
    }

    /// Runs a `stash apply` or `pop`: true when it exited 0 and left no unmerged entry.
    private func appliesCleanly(_ args: [String]) async -> Bool {
        guard (try? await exec(args)) != nil else { return false }
        return (try? await exec(["ls-files", "--unmerged"]))?.stdout.isEmpty == true
    }

    private static let autostashFiles = ["MERGE_AUTOSTASH", "rebase-merge/autostash", "rebase-apply/autostash"]

    /// Whether a stopped merge or rebase holds an auto-stash (`MERGE_AUTOSTASH`, `rebase-merge/autostash`,
    /// `rebase-apply/autostash`), which git puts back on continue or abort.
    func autostashPending() async -> Bool {
        let names = Self.autostashFiles
        guard let paths = try? await exec(["rev-parse", "--path-format=absolute"] + names.flatMap { ["--git-path", $0] })
        else { return false }
        return paths.text.split(separator: "\n").contains { FileManager.default.fileExists(atPath: String($0)) }
    }

    // MARK: - Tags

    /// A lightweight tag, or an annotated one when `message` is given (passed on stdin).
    /// Undo deletes it; undo of a delete puts back the same ref value (an annotated tag's own object).
    public func createTag(_ name: String, at revision: String, message: String? = nil) async throws {
        try await validateTagName(name)
        try await journaled(.createTag, "Create tag \(name)", mode: .index, refs: ["refs/tags/\(name)"]) { ops in
            if let message {
                try await ops.exec(["tag", "-a", "--file=-", "--end-of-options", name, revision], stdin: Data(message.utf8))
            } else {
                try await ops.exec(["tag", "--end-of-options", name, revision])
            }
        }
    }

    public func deleteTag(_ name: String) async throws {
        try await journaled(.deleteTag, "Delete tag \(name)", mode: .index, refs: ["refs/tags/\(name)"]) { ops in
            try await ops.exec(["tag", "-d", "--end-of-options", name])
        }
    }

    public func pushTag(_ name: String, to remote: String) async throws {
        try await push(["push", "--end-of-options", remote, "refs/tags/\(name):refs/tags/\(name)"], to: remote)
    }

    public func deleteRemoteTag(_ name: String, on remote: String) async throws {
        try await validateTagName(name)
        try await push(["push", "--end-of-options", remote, ":refs/tags/\(name)"], to: remote)
    }

    /// Fetches the tag `name` alone from `remote` into `refs/tags/<name>`, through the gate like every fetch. Never
    /// forced: git refuses to overwrite a local tag of that name that points elsewhere. The remote name is checked as
    /// Fetch checks it.
    public func fetchTag(_ name: String, from remote: String) async throws {
        try await validateTagName(name)
        let remotes = try await GitInvocation.remoteNames(runner: runner, cwd: cwd, env: env)
        guard !remote.hasPrefix("-"), remotes.contains(remote) else {
            throw GitOperationError.invalidRemoteName(remote)
        }
        try await lane { ops in
            try await ops.networkExec(
                ["fetch", "--no-tags", "--no-write-fetch-head", "--end-of-options", remote,
                 "refs/tags/\(name):refs/tags/\(name)"],
                target: .fetch(remotes: [remote]))
        }
    }

    // MARK: - Clone and init

    /// Clones `url` into `destination` (which must not exist; its parent must), reporting git's
    /// `--progress` lines (stderr, split on `\r` and `\n`) as they arrive. `env` is
    /// `GitInvocation.cloneEnvironment(url:profile:base:credentials:runner:)`. Cancelling the task stops git, and so does
    /// `timeout` (1 h by default; nil = no limit, for huge repos).
    public static func clone(
        url: String, into destination: URL, runner: GitRunner, env: [String: String],
        timeout: Duration? = .seconds(3600),
        progress: @escaping @Sendable (String) -> Void
    ) async throws {
        try validateRemoteURL(url)
        let parent = destination.deletingLastPathComponent()
        try await runner.mutate {
            let lines = await runner.stream(
                ["clone", "--progress", "--", url, destination.path], cwd: parent, env: env, timeout: timeout)
            for try await line in lines where line.source == .stderr {
                progress(line.text)
            }
            // A cancelled stream finishes without an error.
            try Task.checkCancellation()
        }
    }

    /// Creates an empty repository at `destination` (created if missing; its parent must exist).
    public static func initRepository(at destination: URL, runner: GitRunner, env: [String: String]) async throws {
        let parent = destination.deletingLastPathComponent()
        _ = try await runner.mutate {
            try await runner.run(["init", "-q", "--", destination.path], cwd: parent, env: env)
        }
    }

    // MARK: - Undo and redo

    /// Puts the repository back in the state before the last journaled operation and returns that operation.
    /// Throws `UndoError` (`.repositoryChanged` when something else changed HEAD, a touched branch, the index or
    /// the discarded files since; `.objectsMissing` after `git gc` pruned what it needs).
    @discardableResult
    public func undo() async throws -> UndoJournal.Entry {
        guard let journal else { throw UndoError.noJournal }
        return try await lane { ops in try await journal.step(.undo, ops: ops) }
    }

    /// Replays the last undone operation's after-state and returns that operation. Throws like `undo()`.
    @discardableResult
    public func redo() async throws -> UndoJournal.Entry {
        guard let journal else { throw UndoError.noJournal }
        return try await lane { ops in try await journal.step(.redo, ops: ops) }
    }

    // MARK: - Validation

    /// A new local branch name: not empty, no leading `-`, not `HEAD`, and `refs/heads/<name>` passes
    /// `git check-ref-format`.
    public func validateBranchName(_ name: String) async throws {
        guard Self.isSafeName(name), name != "HEAD", await checkRefFormat("refs/heads/\(name)") else {
            throw GitOperationError.invalidBranchName(name)
        }
    }

    /// A new tag name: not empty, no leading `-`, and `refs/tags/<name>` passes `git check-ref-format`.
    public func validateTagName(_ name: String) async throws {
        guard Self.isSafeName(name), await checkRefFormat("refs/tags/\(name)") else {
            throw GitOperationError.invalidTagName(name)
        }
    }

    /// A new remote name: `[A-Za-z0-9._-]+`, no leading `-`, and `refs/remotes/<name>/x` passes
    /// `git check-ref-format` (no `..`, no leading `.`, no `.lock` suffix).
    public func validateRemoteName(_ name: String) async throws {
        let allowed = name.unicodeScalars.allSatisfy {
            $0.isASCII && (CharacterSet.alphanumerics.contains($0) || "._-".unicodeScalars.contains($0))
        }
        guard Self.isSafeName(name), allowed, await checkRefFormat("refs/remotes/\(name)/x") else {
            throw GitOperationError.invalidRemoteName(name)
        }
    }

    /// A remote URL or path: not empty, no leading `-` (ssh/transport option injection), no control characters.
    public static func validateRemoteURL(_ url: String) throws {
        guard !url.isEmpty, !url.hasPrefix("-"),
            !url.unicodeScalars.contains(where: { CharacterSet.controlCharacters.contains($0) })
        else { throw GitOperationError.invalidRemoteURL(url) }
    }

    /// 4 to 64 ASCII hex digits.
    public static func isObjectID(_ text: String) -> Bool {
        (4...64).contains(text.utf8.count)
            && text.utf8.allSatisfy { (48...57).contains($0) || (97...102).contains($0) || (65...70).contains($0) }
    }

    // MARK: - Helpers

    private static func isSafeName(_ name: String) -> Bool {
        !name.isEmpty && !name.hasPrefix("-")
    }

    func checkRefFormat(_ ref: String) async -> Bool {
        let result = try? await runner.run(["check-ref-format", ref], cwd: cwd, env: env, allowedExitCodes: [0, 1])
        return result?.exitCode == 0
    }

    private func requirePaths(_ paths: [String]) throws {
        if paths.isEmpty { throw GitOperationError.noPaths }
    }

    /// The gitlinks (mode 160000, stage 0 in the index: a conflicted one stays with the files) among `paths`, by exact
    /// path, and those of them whose submodule is checked out (has its own `.git`). A read: runs before the lane.
    private func gitlinks(among paths: [String]) async throws -> (all: Set<String>, checkedOut: [String]) {
        let output = try await runner.run(
            ["--literal-pathspecs", "ls-files", "-s", "-z", "--"] + paths, cwd: cwd, env: env)
        var all = Set<String>()
        // `<mode> <sha> <stage>\t<path>` per entry.
        for record in output.stdout.split(separator: 0) {
            guard let tab = record.firstIndex(of: UInt8(ascii: "\t")) else { continue }
            let fields = String(decoding: record[..<tab], as: UTF8.self).split(separator: " ")
            guard fields.count == 3, fields[0] == "160000", fields[2] == "0" else { continue }
            let path = String(decoding: record[record.index(after: tab)...], as: UTF8.self)
            if paths.contains(path) { all.insert(path) }
        }
        let checkedOut = all.sorted().filter {
            SubmoduleReader.isCheckout(cwd.appending(path: $0, directoryHint: .isDirectory), inside: cwd)
        }
        return (all, checkedOut)
    }

    /// Puts the submodules at `gitlinks` back on their recorded commits (this level only, never initialized here).
    /// Only calls `exec`: it runs inside the caller's lane.
    private func updateGitlinks(_ gitlinks: [String]) async throws {
        let report = try await updateLevel(gitlinks, initialize: false, recursive: false, prefix: "", restoring: true)
        guard report.failures.isEmpty else { throw report }
    }

    private static func signingFlags(_ signing: CommitSigning) -> [String] {
        switch signing {
        case .profileDefault: []
        case .sign: ["--gpg-sign"]
        case .noSign: ["--no-gpg-sign"]
        }
    }

    /// `signingFlags` for `commit-tree`, which ignores `commit.gpgSign`: with `.profileDefault` it is read here (the
    /// profile's config included), `--gpg-sign` when it is true. Inside the lane.
    private func profileSigningFlags(_ signing: CommitSigning) async throws -> [String] {
        guard case .profileDefault = signing else { return Self.signingFlags(signing) }
        let gpgSign = try await exec(["config", "--type=bool", "--get", "commit.gpgSign"], allowedExitCodes: [0, 1])
            .text.trimmingCharacters(in: .whitespacesAndNewlines)
        return gpgSign == "true" ? ["--gpg-sign"] : []
    }

    private static func mainlineFlags(_ mainline: Int?) throws -> [String] {
        guard let mainline else { return [] }
        guard mainline >= 1 else { throw GitOperationError.invalidMainline(mainline) }
        return ["-m", String(mainline)]
    }

    static func sequencerArguments(_ operation: RepoState.Operation, _ step: String) throws -> [String] {
        let verb: String = switch operation {
        case .none: throw GitOperationError.noOperationInProgress
        case .merge: "merge"
        case .rebase: "rebase"
        case .cherryPick: "cherry-pick"
        case .revert: "revert"
        case .am: "am"
        }
        return ["-c", "core.editor=true", verb, step]
    }

    /// Runs an undoable operation in the lane between the journal's before- and after-snapshots (when there is a
    /// journal). `refs` are the branches or tags it creates, deletes or renames (the journal adds HEAD's branch itself).
    /// `completesOperation`: a commit, continue or skip, which may complete a merge, rebase, cherry-pick or revert
    /// that stopped earlier (it then becomes undoable as a whole). A stopped pull's auto-stash that git keeps in
    /// `refs/stash` during the operation throws `GitError.autostashKept`. `before` runs in the lane before the
    /// before-snapshot and returns a value for `after`, which runs once the entry is recorded (with the body's error
    /// when it threw, which is then rethrown); both also run without a journal.
    func journaled(
        _ kind: UndoJournal.Kind, _ title: String, mode: UndoJournal.Mode, refs: [String] = [],
        content: UndoJournal.ContentScope? = nil, completesOperation: Bool = false,
        before: (@Sendable (GitOperations) async throws -> String?)? = nil,
        after: (@Sendable (GitOperations, String?, (any Error)?) async throws -> Void)? = nil,
        _ body: @escaping @Sendable (GitOperations) async throws -> Void
    ) async throws {
        try await lane { ops in
            // A stopped pull's auto-stash comes back on a commit, continue or skip, and a reset, checkout or stash push
            // that drops a merge's state saves it: git keeps it in `refs/stash` and exits 0. Read before `before`,
            // whose stash push is such a drop. Without `before`, the same `rev-parse` looks for the files of
            // `RepoState.readOperation`: when none exists no operation is in progress, and `begin` need not read it.
            let stashes = Self.autostashFiles.count
            let files = Self.autostashFiles
                + RepoState.operationMarkers
            let found = before != nil ? nil : (try? await ops.exec(
                ["rev-parse", "--path-format=absolute"] + files.flatMap { ["--git-path", $0] }))?.text
                .split(separator: "\n").map { FileManager.default.fileExists(atPath: String($0)) }
            let read = found?.count == files.count
            let held = read ? found?.prefix(stashes).contains(true) == true : await ops.autostashPending()
            let noOperation = read && found?.dropFirst(stashes).contains(true) == false
            let top = held ? try await ops.stashTop() : nil
            let saved = try await before?(ops) ?? nil
            let start = await ops.journal?.begin(
                ops, refs: refs, content: content, completesOperation: completesOperation, noOperation: noOperation)
            do {
                try await body(ops)
            } catch {
                if let start {
                    await ops.journal?.finish(
                        start, kind: kind, title: title, mode: mode, refs: refs, succeeded: false, ops: ops)
                }
                try await after?(ops, saved, error)
                throw error
            }
            if let start {
                await ops.journal?.finish(start, kind: kind, title: title, mode: mode, refs: refs, succeeded: true, ops: ops)
            }
            try await after?(ops, saved, nil)
            if held, let now = try await ops.stashTop(), now != top { throw GitError.autostashKept(now) }
        }
    }

    private static func journalKind(_ operation: RepoState.Operation) -> UndoJournal.Kind {
        switch operation {
        case .none, .merge: .merge
        case .rebase: .rebase
        case .cherryPick: .cherryPick
        case .am: .am
        case .revert: .revert
        }
    }

    /// The first line of a commit message, cut for a menu title.
    static func subject(_ message: String) -> String {
        let line = message.split(separator: "\n", omittingEmptySubsequences: true).first.map(String.init) ?? ""
        return line.count > 50 ? String(line.prefix(49)) + "…" : line
    }

    /// An object id cut to 7 digits for a title; names stay as they are.
    static func shortRevision(_ revision: String) -> String {
        isObjectID(revision) && revision.count > 7 ? String(revision.prefix(7)) : revision
    }

    /// Runs the op `name` of OPERATIONS or UNDO in histq_core.h, its gits in `cwd` with `env`. `fields`: what its
    /// request has besides the REPO. `journal`: another one than that of these operations. `writes`: only call it from
    /// inside `lane` then, and what it did counts more than a cancel (`RustCore.write`).
    func runOp(
        _ name: String, _ fields: some Encodable, journal: UndoJournal? = nil, writes: Bool = false
    ) async throws -> CoreMessage {
        let request = RepoRequest(journal: journal ?? self.journal, fields: fields)
        do {
            return try await runner.runOp(name, request, cwd: cwd, env: env, writes: writes)
        } catch {
            throw GitError.from(error)
        }
    }

    /// One write in the lane.
    @discardableResult
    private func write(_ args: [String], stdin: Data? = nil, network: Bool = false) async throws -> GitResult {
        try await lane { ops in try await ops.exec(args, stdin: stdin, network: network) }
    }

    /// Runs `body` in the runner's write lane. `body` must only call `exec`, never another public operation.
    func lane<T: Sendable>(_ body: @escaping @Sendable (GitOperations) async throws -> T) async throws -> T {
        let ops = self
        return try await runner.mutate { try await body(ops) }
    }

    /// Runs one command without taking the lane: only call it from inside `lane` (or for `optimizeRepository`).
    /// `extraEnv` adds to the environment of this one command (the interactive rebase's sequence editor); `environment` replaces it (a
    /// token-carrying command).
    @discardableResult
    func exec(
        _ args: [String], stdin: Data? = nil, network: Bool = false, allowedExitCodes: Set<Int32> = [0],
        extraEnv: [String: String] = [:], environment: [String: String]? = nil
    ) async throws -> GitResult {
        var timeout = network ? networkTimeout : nil
        if network, let networkDeadline {
            timeout = networkDeadline - .now
            guard let left = timeout, left > .zero else { throw GitError.timeout }
        }
        return try await runner.run(
            args, cwd: cwd, env: (environment ?? (network ? networkEnv : env)).merging(extraEnv) { $1 }, stdin: stdin,
            timeout: timeout, allowedExitCodes: allowedExitCodes)
    }

    // MARK: - Token

    /// Runs one network command (inside the lane). The gate decides first: with `.attach` (every URL `target`
    /// contacts is `https://<profile host>/…` and the repo sets no network key) git gets the token in the hardened
    /// `.network` environment, with no hook at all for a fetch. A push keeps the repo's pre-push hook, run without
    /// the token by a wrapper (`GitInvocation.prePushHooksFolder`), unless it is git-lfs's stub, whose upload needs
    /// it. Anything else runs with `networkEnv` and no token. A nil `target` (git could not list the remotes) is no
    /// token.
    @discardableResult
    func networkExec(_ args: [String], target: GitInvocation.NetworkTarget?) async throws -> GitResult {
        let decision = await tokenDecision(for: target)
        guard case .attach(let matched) = decision, let credential else {
            return try await withheldExec(decision) { try await exec(args, network: true) }
        }
        guard case .push = target else {
            return try await exec(args, network: true, environment: tokenEnvironment(.fetch, credential, matched))
        }
        // The write environment of the credential's profile: where git finds the hook, and what the hook sees.
        let hookEnv = GitInvocation.environment(profile: credential.profile, base: credential.base, access: .write)
        let hooks = try await GitInvocation.prePushHooksFolder(
            runner: runner, cwd: cwd, env: hookEnv, credentials: matched)
        defer { try? FileManager.default.removeItem(at: hooks) }
        return try await exec(
            args, network: true, environment: tokenEnvironment(.push(hooksPath: hooks.path), credential, matched))
    }

    func tokenDecision(for target: GitInvocation.NetworkTarget?) async -> GitInvocation.TokenDecision {
        guard let credential else { return .noToken }
        guard let target else { return .lookupFailed }
        return await GitInvocation.networkToken(
            for: target, credentials: credential.credentials, base: credential.base, runner: runner, cwd: cwd)
    }

    /// The token-carrying environment of `kind` with `matched` alone: the credentials the gate's `.attach` gave for
    /// this command, never the whole set of `credential`.
    func tokenEnvironment(
        _ kind: GitInvocation.NetworkKind, _ credential: NetworkCredential, _ matched: [GitCredential]
    ) -> [String: String] {
        GitInvocation.environment(
            profile: credential.profile, base: credential.base, access: .network(kind), credentials: matched)
    }

    /// Runs a network command that did not get the token; when the repo's own network config, its submodule recursion
    /// or a remote group named like the fetched remote kept it back and git then could not sign in, throws
    /// `NetworkTokenWithheld` so the message can say why.
    func withheldExec<T: Sendable>(_ decision: GitInvocation.TokenDecision, _ body: () async throws -> T)
        async throws -> T
    {
        do {
            return try await body()
        } catch let error as GitError {
            guard case .auth = error else { throw error }
            switch decision {
            case .repoNetworkConfig(let keys): throw NetworkTokenWithheld(reason: .repoNetworkConfig(keys: keys), error: error)
            case .submoduleRecursion(let keys):
                throw NetworkTokenWithheld(reason: .submoduleRecursion(keys: keys), error: error)
            case .remoteGroup(let name): throw NetworkTokenWithheld(reason: .remoteGroup(name: name), error: error)
            case .attach, .noToken, .otherURL, .lookupFailed: throw error
            }
        }
    }

    /// A copy whose network commands stop at `deadline` (one remote of a Fetch All, within the shared limit): each
    /// gets the time left when git starts, after the gate, and none starts once it passed (`GitError.timeout`).
    private func withNetworkDeadline(_ deadline: ContinuousClock.Instant) -> GitOperations {
        var copy = self
        copy.networkDeadline = deadline
        return copy
    }

    /// `fetch [--prune] <remote>` through the gate (inside the lane). When git could not sign in to a remote whose
    /// fetch URL is `https://<host>/…` on a host the profile has no account for, throws `NetworkTokenWithheld` with
    /// `.noAccount`, so the message can say so.
    func fetchRemote(_ remote: String, prune: Bool) async throws {
        do {
            try await networkExec(
                ["fetch"] + (prune ? ["--prune"] : []) + ["--end-of-options", remote],
                target: .fetch(remotes: [remote]))
        } catch let error as GitError {
            guard case .auth = error, let host = await hostWithoutAccount(remote) else { throw error }
            throw NetworkTokenWithheld(reason: .noAccount(host: host), error: error)
        }
    }

    /// The host of the first fetch URL of `remote` (as git rewrites it) that is https on a host none of the profile's
    /// accounts has (a usable token or not: an account whose token is unusable is still an account); nil when there
    /// is none or git cannot list them.
    private func hostWithoutAccount(_ remote: String) async -> String? {
        let accountHosts = Set((credential?.credentials ?? []).compactMap { HostingHTTP.validatedHost($0.host) })
        guard let urls = try? await runner.run(
            ["remote", "get-url", "--all", "--end-of-options", remote], cwd: cwd, env: env, timeout: .seconds(10)).text
        else { return nil }
        for url in urls.split(separator: "\n") where url.hasPrefix("https://") {
            let authority = url.dropFirst("https://".count).prefix { $0 != "/" }
            // A userinfo part (`user@`) is not the host.
            guard let host = authority.split(separator: "@").last.flatMap({ HostingHTTP.validatedHost(String($0)) }),
                  !accountHosts.contains(host)
            else { continue }
            return host
        }
        return nil
    }
}

/// The REPO of histq_core.h but for its GIT, with the rules of the Mac, beside the `fields` of the op itself.
private struct RepoRequest<Fields: Encodable>: Encodable {
    struct Rules: Encodable {
        let path = GitInvocation.Platform().path_rules
        /// Git itself never writes through a link here.
        let links = "inside"
        let directory_renames = true
        let autostash_config = true
        let listed_remotes = false
        let protocol_from_user = true
    }

    let journal: UndoJournal?
    let fields: Fields

    private enum Key: CodingKey { case journal, limits, rules }

    func encode(to encoder: any Encoder) throws {
        try fields.encode(to: encoder)
        var container = encoder.container(keyedBy: Key.self)
        try container.encode(journal?.file.path, forKey: .journal)
        try container.encode(UndoJournal.Limits(entries: journal?.limit ?? 0), forKey: .limits)
        try container.encode(Rules(), forKey: .rules)
    }
}
