// The undo journal of a worktree: where its file is, and what it has as values for the app, such as the title of the next
// undo. The Rust core (core/histq-core/src/ops/journal) records the operations, and it reads, checks and writes the
// file, undoes and redoes.
//
// Storage: one JSON file per worktree, at a URL the caller gives (the app keys it like `ProfileStore.repoKey`
// under its state folder). Nothing is written inside `.git` except through git's own object and ref commands.
//
// Known limits: a deleted or renamed branch gets its ref and upstream (`branch.<name>.remote`/`.merge`) back, not
// its reflog or its other `branch.<name>.*` settings; a merge, rebase, cherry-pick or revert that stops on
// conflicts becomes undoable once it completes (the before-snapshot is kept as `pending` until then).
import Foundation

public enum UndoError: Error, Equatable, Sendable {
    /// `GitOperations` was made without a journal.
    case noJournal
    case nothingToUndo
    case nothingToRedo
    /// The repository is not in the state the journal left it in (HEAD, a branch, the index or the discarded files
    /// changed since), so undoing or redoing would overwrite work.
    case repositoryChanged
    /// A merge, rebase, cherry-pick or revert is in progress.
    case operationInProgress
    /// `git gc` pruned an object the snapshot needs.
    case objectsMissing
    /// A recorded untracked file path that would land outside the worktree.
    case unsafePath(String)
    /// The journal file holds something that is not a journal Histq wrote.
    case unreadableJournal
    /// Git cannot bring a resolved file's conflict back (`checkout -m`): it has no record of it, or a side deleted it.
    case conflictGone

    /// A sentence for the UI.
    public var message: String {
        switch self {
        case .noJournal: "Undo is not available for this repository."
        case .nothingToUndo: "There is nothing to undo."
        case .nothingToRedo: "There is nothing to redo."
        case .repositoryChanged:
            "The repository changed since this operation (a commit, a staged file or a checkout Histq did not record, for example in a terminal), so it can no longer be undone or redone safely."
        case .operationInProgress: "Finish or abort the merge, rebase, cherry-pick, revert or patch apply first."
        case .objectsMissing: "Git has cleaned up the objects this operation needs (git gc), so it can no longer be undone or redone."
        case .unsafePath(let path): "\"\(path)\" would be written outside the repository."
        case .unreadableJournal: "The undo history of this repository cannot be read."
        case .conflictGone:
            "Git cannot bring back this file's conflict (it has no record of it, or one side deleted the file), so its resolution cannot be undone."
        }
    }
}

public struct UndoJournal: Sendable {
    /// The operations the journal records.
    public enum Kind: String, Codable, Sendable {
        case commit, amend, checkout, reset, merge, rebase, cherryPick, revert, am
        case createBranch, deleteBranch, renameBranch, discard
        case createTag, deleteTag, stage, unstage
        case stashSave, stashDrop, stashApply, stashPop, resolve
    }

    /// Operations that change something the journal cannot take back, with the reason for the greyed Undo tooltip.
    public enum NotUndoable: Sendable, CaseIterable {
        case push, fetch, pull, deleteRemoteBranch, renameRemoteBranch, deleteRemoteTag, pushTag

        public var reason: String {
            switch self {
            case .push: "A push changed the remote; Histq cannot take it back."
            case .fetch: "A fetch only updates remote branches; there is nothing local to undo."
            case .pull: "A pull also fetched from the remote; Histq cannot take it back."
            case .deleteRemoteBranch: "Deleting a remote branch changed the remote; Histq cannot take it back."
            case .renameRemoteBranch: "Renaming a remote branch changed the remote; Histq cannot take it back."
            case .deleteRemoteTag: "Deleting a remote tag changed the remote; Histq cannot take it back."
            case .pushTag: "Pushing a tag changed the remote; Histq cannot take it back."
            }
        }
    }

    /// How an operation moved the index and the working tree, which says how to move them back.
    enum Mode: String, Codable, Sendable {
        /// Only the index (commit, amend, soft and mixed reset, branch operations): `read-tree <tree>`.
        case index
        /// Index and files together, carrying local changes (checkout, merge, rebase, cherry-pick, revert):
        /// `read-tree -m -u <current> <target>`, which refuses rather than overwrite a changed file.
        case carry
        /// Like `carry`, plus content the operation threw away (discard, hard reset), restored from `Content`.
        case discard
    }

    struct Head: Codable, Equatable, Sendable {
        /// The full branch ref HEAD points at; nil when detached.
        var ref: String?
        /// HEAD's commit; nil on an unborn branch.
        var commit: String?
    }

    struct Upstream: Codable, Equatable, Sendable {
        var remote: String
        var merge: String
    }

    struct RefValue: Codable, Equatable, Sendable {
        /// A full local branch ref, `refs/heads/<name>`, or a tag ref, `refs/tags/<name>`.
        var name: String
        /// nil when the branch or tag does not exist (an annotated tag's own object id, not its commit).
        var oid: String?
        /// Only recorded for branches the operation creates, deletes or renames.
        var upstream: Upstream?
    }

    struct Snapshot: Codable, Equatable, Sendable {
        var head: Head
        var refs: [RefValue]
        /// The index as a tree (`write-tree`).
        var index: String
    }

    struct UntrackedFile: Codable, Equatable, Sendable {
        enum FileKind: String, Codable, Sendable { case regular, executable, symlink }
        var path: String
        var blob: String
        var kind: FileKind
    }

    /// The before-state of the files a discard touched. Paths are relative to the worktree's top level.
    struct Content: Codable, Equatable, Sendable {
        /// `stash create` of the tracked changes (its tree is the working tree); nil when there were none.
        var stash: String?
        var paths: [String]
        var untracked: [UntrackedFile]
        /// Whether the discard removed untracked files (redo removes the recorded ones again).
        var removesUntracked: Bool
    }

    /// The stash a stash entry saved or dropped: its commit and its reflog message (`stash store -m` puts both back).
    struct StashRef: Codable, Equatable, Sendable {
        var hash: String
        var message: String
    }

    /// One path's stage-0 index entry and worktree file (its bytes as a blob from `hash-object -w --no-filters`);
    /// nil when absent.
    struct PathState: Codable, Equatable, Sendable {
        struct IndexEntry: Codable, Equatable, Sendable {
            var mode: String
            var blob: String
        }
        struct File: Codable, Equatable, Sendable {
            var blob: String
            var kind: UntrackedFile.FileKind
        }
        var index: IndexEntry?
        var file: File?
    }

    /// A path a stash save, apply or pop touched (top-level relative), before and after it.
    struct StashedPath: Codable, Equatable, Sendable {
        var path: String
        var before: PathState
        var after: PathState
    }

    public struct Entry: Codable, Identifiable, Sendable {
        public let id: UUID
        public let kind: Kind
        /// What the UI names it, e.g. `Commit "Fix login"` (shown as "Undo Commit "Fix login"").
        public let title: String
        public let date: Date
        let mode: Mode
        let before: Snapshot
        let after: Snapshot
        let content: Content?
        /// Stash kinds only (optional, so older journal files still decode). Undo uses these and not `before`/`after`.
        var stash: StashRef?
        /// The paths a stash save, apply or pop touched.
        var paths: [StashedPath]?
        /// A stash pop: whether it dropped the stash (undo stores it back, redo drops it again).
        var dropped: Bool?
    }

    /// An operation that stopped (conflicts, an `edit` stop) and becomes an entry once it completes.
    struct Pending: Codable, Sendable {
        var kind: Kind
        var title: String
        var mode: Mode
        var before: Snapshot
        /// `RepoState.Operation` in progress when it stopped, so another operation's completion never uses it.
        var operation: String
    }

    /// A stopped merge, rebase, cherry-pick or revert, told apart from its next stop or the next run of the same kind
    /// without `pending` (nil when it started outside Histq): `RepoState.Operation`, the commit it stopped at and HEAD.
    struct OperationKey: Codable, Equatable, Sendable {
        var operation: String
        /// `MERGE_HEAD`, `REBASE_HEAD`, `CHERRY_PICK_HEAD` or `REVERT_HEAD`, the first that exists; for `git am`, the
        /// number of the patch it stopped at (`rebase-apply/next`).
        var stop: String?
        var head: String?
    }

    /// The files resolved during the operation `operation` (kind `.resolve`, one path each: `after` the resolved
    /// state, `before` the conflicted file `checkout -m` wrote back, set by undo). Their own lists: they never touch
    /// `pending` or the main lists, and they are forgotten once the operation moved on.
    struct Resolves: Codable, Sendable {
        var operation: OperationKey
        var undo: [Entry] = []
        var redo: [Entry] = []
    }

    /// The journal file's content.
    public struct State: Codable, Sendable {
        var version = 1
        /// Oldest first; `undo.last` is undone next.
        public internal(set) var undo: [Entry] = []
        /// `redo.last` is redone next.
        public internal(set) var redo: [Entry] = []
        var pending: Pending?
        /// Optional, so older journal files still decode.
        var resolves: Resolves?

        public var nextUndo: Entry? { undo.last }
        public var nextRedo: Entry? { redo.last }
        /// What Undo and Redo step while an operation is in progress (`load(_ ops:)` leaves out another operation's).
        public var nextResolveUndo: Entry? { resolves?.undo.last }
        public var nextResolveRedo: Entry? { resolves?.redo.last }
    }

    /// The journal file (its folder is created on first write).
    public let file: URL
    /// The most entries kept for undo.
    public let limit: Int

    public init(file: URL, limit: Int = 50) {
        self.file = file
        self.limit = limit
    }

    /// The recorded history (empty when the file does not exist yet). Safe to call any time: writes are atomic.
    public func load() throws -> State {
        struct Request: Encodable {
            let journal: String
            let limits: Limits
        }
        do {
            let request = try CoreMessage("undo.read", Request(journal: file.path, limits: Limits(entries: limit)))
            return try Self.state(RustCore.call(request) { Data($0.bytes) })
        } catch {
            throw GitError.from(error)
        }
    }

    /// The recorded history as Undo and Redo see it: stage and unstage entries the index moved on from and the resolved
    /// files of another operation are left out, so the next titles name what Undo and Redo will do. Only reads (the
    /// file and the index), so it may run outside the write lane. `ops` need not have this journal.
    public func load(_ ops: GitOperations) async throws -> State {
        try Self.state(await ops.runOp("undo.load", ["skip_stale": true], journal: self).bytes)
    }

    enum Direction: String, Encodable { case undo, redo }

    /// Moves the repository from the last entry's after-state back to its before-state (undo) or forward again (redo),
    /// inside the write lane. The entry it returns has only what names it: its snapshots are empty.
    func step(_ direction: Direction, ops: GitOperations) async throws -> Entry {
        struct Stepped: Decodable {
            let id: UUID
            let kind: Kind
            let title: String
            let date: Date
        }
        let reply = try await ops.runOp("undo.step", ["direction": direction], journal: self, writes: true)
        let entry = try Self.decoder.decode(Stepped.self, from: reply.json)
        let unused = Snapshot(head: Head(ref: nil, commit: nil), refs: [], index: "")
        return Entry(
            id: entry.id, kind: entry.kind, title: entry.title, date: entry.date, mode: .index, before: unused,
            after: unused, content: nil)
    }

    /// The LIMITS of histq_core.h. On the Mac only the number of entries has one.
    struct Limits: Encodable {
        let file = GitInvocation.OrNull<Int>(value: nil)
        let entry = GitInvocation.OrNull<Int>(value: nil)
        let content_paths = GitInvocation.OrNull<Int>(value: nil)
        let entries: Int
    }

    /// The HISTORY of histq_core.h.
    private static func state(_ history: Data) throws -> State {
        guard let state = try? decoder.decode(State.self, from: history) else { throw UndoError.unreadableJournal }
        return state
    }

    private static var decoder: JSONDecoder {
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .iso8601
        return decoder
    }
}
