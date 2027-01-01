// Interactive rebase without an editor (task 9.2). A `RebaseTodo` lists the commits of the current branch from a
// commit X up to HEAD, each with an action (pick, reword, edit, squash, fixup, drop) in any order the user drags
// them to. The Rust core reads the commits and runs the rebase, with git's todo and the new messages in files of a
// folder the caller owns, so no message ever passes through argv or an editor. Merges are refused anywhere in the
// range: `rebase -i` would flatten them.
import Foundation

public enum RebaseTodoError: Error, Equatable, Sendable {
    /// Not 4 to 64 hex digits.
    case invalidObjectID(String)
    /// The id names no commit here.
    case notACommit(String)
    /// The commit is not on the current branch's first-parent line (or HEAD has no commit).
    case notAncestorOfHead(String)
    /// A merge commit is selected or lies between the commit and HEAD.
    case mergeCommit(String)
    /// The selected commits have other commits between them.
    case nonContiguousSelection
    /// A squash needs at least two commits.
    case selectionTooSmall
    /// A squash or fixup with no kept commit before it.
    case nothingToFoldInto(String)
    /// A new message with no text.
    case emptyMessage(String)
    /// The rows are not exactly the commits the rebase goes over by now (one would be dropped silently).
    case commitsChanged
    /// A path with a line break or NUL, which cannot go into a todo line or a shell word.
    case unsafePath(String)
    /// The current branch has no commit the named branch lacks.
    case nothingToReplay(String)

    /// A sentence for the UI.
    public var message: String {
        switch self {
        case .invalidObjectID(let text): "\(text) is not a commit id."
        case .notACommit(let text): "\(text) is not a commit in this repository."
        case .notAncestorOfHead(let text): "\(GitOperations.shortRevision(text)) is not on the current branch."
        case .mergeCommit(let oid):
            "\(GitOperations.shortRevision(oid)) is a merge commit; an interactive rebase would flatten it."
        case .nonContiguousSelection: "Only commits that follow each other can be squashed."
        case .selectionTooSmall: "Select at least two commits to squash."
        case .nothingToFoldInto(let oid): "\(GitOperations.shortRevision(oid)) has no earlier commit to be squashed into."
        case .emptyMessage(let oid): "The new message of \(GitOperations.shortRevision(oid)) is empty."
        case .commitsChanged: "The list of commits changed; start the interactive rebase again."
        case .unsafePath(let path): "\"\(path)\" cannot be used for the rebase files."
        case .nothingToReplay(let name): "The current branch has no commits that \(name) lacks."
        }
    }
}

public struct RebaseTodo: Sendable, Equatable {
    public enum Action: String, Sendable, CaseIterable, Codable {
        case pick, reword, edit, squash, fixup, drop
    }

    public struct Item: Sendable, Equatable, Identifiable {
        /// The full object id.
        public let commit: String
        public let subject: String
        /// The full original message.
        public let message: String
        public var action: Action
        /// The message of the commit this row ends up in: for pick, reword and edit the row's own commit, for squash
        /// and fixup the commit they fold into (the last one given in a group wins). nil keeps git's message.
        public var newMessage: String?

        public var id: String { commit }
    }

    public enum Base: Sendable, Equatable {
        /// Rebase onto this commit (full object id): the first commit's parent, or the tip of the branch rebased onto.
        case parent(String)
        /// The first commit has no parent: `git rebase -i --root`.
        case root
    }

    public let base: Base
    /// Oldest first, as git lists them; reorder and change actions freely, but keep every commit.
    public var items: [Item]
    /// What Undo calls the rebase.
    public let title: String

    // MARK: - Building

    /// "Interactive rebase from here" on `commit`: the current branch rebased onto `commit`'s parent, so the todo
    /// lists `commit` and every commit after it up to HEAD, all `pick`. `commit` must be an ancestor of HEAD with
    /// no merge from it to HEAD. A read: `env` may be the read environment.
    public static func fromCommit(
        _ commit: String, runner: GitRunner, cwd: URL, env: [String: String]
    ) async throws -> RebaseTodo {
        try await read(["from": commit], runner: runner, cwd: cwd, env: env)
    }

    /// "Interactive rebase onto <name>": the current branch rebased onto `upstream` (the tip of branch `name`), so the
    /// todo lists the commits of HEAD that `upstream` lacks, all `pick`. Like git's own todo it leaves out the commits
    /// whose change `upstream` already has (`--cherry-pick`): picked again, they would stop the rebase as empty.
    public static func onto(
        _ upstream: String, name: String, runner: GitRunner, cwd: URL, env: [String: String]
    ) async throws -> RebaseTodo {
        try await read(["onto": ["commit": upstream, "name": name]], runner: runner, cwd: cwd, env: env)
    }

    /// "Squash N commits": the selected commits (any order, at least two) must follow each other on the current
    /// branch's first-parent line with no merge among them or after them. The oldest is picked with all their messages,
    /// oldest first, as the default message (editable in `items[0].newMessage`), the others squashed into it, and
    /// every later commit picked.
    public static func squash(
        _ commits: [String], runner: GitRunner, cwd: URL, env: [String: String]
    ) async throws -> RebaseTodo {
        try await read(["squash": commits], runner: runner, cwd: cwd, env: env)
    }

    private struct Reply: Decodable {
        struct Row: Decodable {
            let commit: String
            let subject: String
            let message: String
            let action: Action
            let new_message: String?
        }
        let base: String?
        let title: String
        let rows: [Row]
    }

    /// `commits`: those of "rebase.todo" in histq_core.h.
    private static func read(
        _ commits: some Encodable, runner: GitRunner, cwd: URL, env: [String: String]
    ) async throws -> RebaseTodo {
        let reply: Reply = try await GitOperations(runner: runner, cwd: cwd, env: env)
            .runOp("rebase.todo", ["commits": commits]).decode()
        return RebaseTodo(
            base: reply.base.map(Base.parent) ?? .root,
            items: reply.rows.map {
                Item(commit: $0.commit, subject: $0.subject, message: $0.message, action: $0.action,
                     newMessage: $0.new_message)
            },
            title: reply.title)
    }
}

extension GitOperations {
    /// Runs `todo` on the current branch (journaled as a rebase, so a completed one can be undone). `folder` is an
    /// existing, empty folder the caller owns for the todo and message files: keep it until no rebase is in progress,
    /// because a rebase that stopped (conflict, `edit`) reads its message files only after `continueOperation`. A
    /// conflict throws `GitError.conflict` and leaves the rebase in progress (`RepoState`). Local changes ride along:
    /// when putting them back conflicts git keeps them in `refs/stash`, which throws `GitError.autostashKept`. A rebase
    /// that stops (`edit`, a conflict) holds them until it is continued or aborted: that returns true, and the conflict
    /// is not thrown.
    @discardableResult
    public func interactiveRebase(_ todo: RebaseTodo, files folder: URL) async throws -> Bool {
        struct Fields: Encodable {
            struct Row: Encodable {
                let commit: String
                let action: RebaseTodo.Action
                let new_message: GitInvocation.OrNull<String>
            }
            let base: GitInvocation.OrNull<String>
            let title: String
            let folder: String
            let rows: [Row]
        }
        struct Reply: Decodable { let outcome: String }
        let base: String? = if case .parent(let commit) = todo.base { commit } else { nil }
        let rows = todo.items.map {
            Fields.Row(commit: $0.commit, action: $0.action, new_message: .init(value: $0.newMessage))
        }
        let fields = Fields(base: .init(value: base), title: todo.title, folder: folder.path, rows: rows)
        return try await change("ops.rebase_todo", fields).decode(Reply.self).outcome == "autostash_pending"
    }
}
