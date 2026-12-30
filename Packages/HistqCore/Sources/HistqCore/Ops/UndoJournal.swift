// Undo and redo of local operations (task 9.1): the recording and the file's format are here, while the Rust core reads
// the file, undoes and redoes. Before and after each undoable operation `GitOperations` takes a snapshot of HEAD (its
// branch or detached commit), the local branches the operation touches, the index (as a tree from `write-tree`) and,
// for a discard, the content it throws away (`stash create` for tracked files, `hash-object -w` for untracked ones).
// Undo puts the before-snapshot back, redo the after-snapshot, both only while the repository still is in the other
// snapshot's state: a commit made in a terminal (or anything else the journal did not see) makes them refuse with
// `UndoError.repositoryChanged` instead of overwriting work.
//
// Storage: one JSON file per worktree, at a URL the caller gives (the app keys it like `ProfileStore.repoKey`
// under its state folder). Nothing is written inside `.git` except through git's own object and ref commands.
//
// Reachability (a decision, not an oversight): the journal adds no refs. A ref such as `refs/histq/undo/<id>` would
// keep its objects safe from `git gc`, but `push --mirror` pushes every ref (it would publish discarded content)
// and every other tool's `log --all` would show it. Instead the journal relies on git's defaults: objects it
// created (stash and index commits, trees, blobs) are fresh, and `gc` only prunes unreachable objects older than
// `gc.pruneExpire` (2 weeks); undone commits stay in the reflog. The expiry counts from an object's own mtime, not
// from when it became unreachable, so an old commit whose only ref was a deleted branch (and that is in no reflog)
// can go at the next `gc`. Undo and redo therefore check every object they need first (`cat-file --batch-check`)
// and refuse with `UndoError.objectsMissing` rather than restore half a state.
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

        /// Stage and unstage change the index alone: no ref, no HEAD, no operation in progress.
        var changesIndexOnly: Bool { self == .stage || self == .unstage }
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

    /// What a discard throws away: the tracked `paths` (literal pathspecs relative to `cwd`, `.` for its folder) and,
    /// when it removes untracked files, the untracked files under `untrackedPaths` (relative to `cwd` too, as `clean`
    /// reads them). `wholeWorktree`: the tracked part is the whole worktree whatever folder `cwd` is (`reset --hard`).
    struct ContentScope: Sendable {
        var paths: [String]
        var untrackedPaths: [String]?
        var wholeWorktree = false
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

        /// Same HEAD, branch commits and index (upstreams are restored, never compared: setting one is not journaled).
        func matches(_ other: Snapshot) -> Bool {
            head == other.head && index == other.index
                && refs.map { [$0.name, $0.oid ?? ""] } == other.refs.map { [$0.name, $0.oid ?? ""] }
        }
    }

    struct UntrackedFile: Codable, Equatable, Sendable {
        enum FileKind: String, Codable, Sendable { case regular, executable, symlink }
        var path: String
        var blob: String
        var kind: FileKind
    }

    /// The before-state of the files a discard touched. Paths are relative to the worktree's top level, and every
    /// check, restore and redo of them runs from there (`topLevel`): a discard made from a subfolder comes back whole.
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
        /// The index modes recorded: a gitlink (submodule) is left out.
        static let modes: Set<String> = ["100644", "100755", "120000"]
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
        /// Stash kinds only (optional, so older journal files still decode). Undo uses these and not `before`/`after`
        /// (see `recordStash`).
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

    func save(_ state: State) throws {
        try FileManager.default.createDirectory(at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
        let encoder = JSONEncoder()
        encoder.dateEncodingStrategy = .iso8601
        try encoder.encode(state).write(to: file, options: .atomic)
    }

    // MARK: - Recording (inside the operation's write lane)

    /// The state an operation starts from.
    enum Start: Sendable {
        /// A new operation: its before-snapshot (with its discarded content).
        case fresh(names: [String], before: Snapshot, content: Content?)
        /// A merge, rebase, cherry-pick or revert (`RepoState.Operation`, described) was already in progress.
        /// `completes`: the operation is a commit, continue or skip, which may complete it.
        case continuing(operation: String, completes: Bool)
    }

    /// Takes the before-snapshot. nil when the operation cannot be journaled (the index has conflicts, the branch
    /// has no commit to stash against...): it still runs, and the next undo refuses because the state moved on.
    /// `noOperation`: the caller already found none of `RepoState.readOperation`'s files (no operation in progress).
    func begin(
        _ ops: GitOperations, refs: [String], content scope: ContentScope?, completesOperation: Bool,
        noOperation: Bool = false
    ) async -> Start? {
        // `RepoState.Operation.none`, not `Optional.none`.
        guard let operation = noOperation
            ? RepoState.Operation.none
            : try? await RepoState.readOperation(runner: ops.runner, cwd: ops.cwd, env: ops.env)
        else { return nil }
        if operation != .none {
            return .continuing(operation: String(describing: operation), completes: completesOperation)
        }
        do {
            var names = refs
            let head = try await Self.head(ops)
            if let headRef = head.ref, headRef.hasPrefix("refs/heads/"), !names.contains(headRef) {
                names.append(headRef)
            }
            let before = try await Self.capture(ops, names: names, upstreamOf: Set(refs), head: head)
            var content: Content?
            if let scope { content = try await Self.captureContent(ops, scope: scope) }
            return .fresh(names: names, before: before, content: content)
        } catch {
            return nil
        }
    }

    /// Records the operation once it ran (`succeeded` false when it threw). Never throws: the operation itself
    /// already happened, and a journal that cannot be written only means it cannot be undone.
    func finish(
        _ start: Start, kind: Kind, title: String, mode: Mode, refs: [String], succeeded: Bool, ops: GitOperations
    ) async {
        // A fresh stage or unstage moved the index alone: only the index is read again (`after` keeps HEAD and refs).
        if case .fresh(_, let before, _) = start, kind.changesIndexOnly {
            guard succeeded,
                  let index = try? await ops.exec(["write-tree"]).text.trimmingCharacters(in: .whitespacesAndNewlines)
            else { return }
            var after = before
            after.index = index
            guard !after.matches(before) else { return }
            var state = (try? load()) ?? State()
            append(Entry(
                id: UUID(), kind: kind, title: title, date: Date(), mode: mode, before: before, after: after,
                content: nil), to: &state)
            try? save(state)
            return
        }
        guard let operation = try? await RepoState.readOperation(runner: ops.runner, cwd: ops.cwd, env: ops.env) else {
            return
        }
        var state = (try? load()) ?? State()
        switch start {
        case .fresh(let names, let before, let content):
            if operation != .none {
                // Stopped on conflicts or at an `edit`: keep the before-snapshot until it completes.
                state.pending = Pending(
                    kind: kind, title: title, mode: mode, before: before, operation: String(describing: operation))
            } else if succeeded, let after = try? await Self.capture(ops, names: names, upstreamOf: Set(refs)) {
                // An operation that changed nothing (a checkout of the current branch) is not worth an entry.
                let discarded = content.map { $0.stash != nil || !$0.untracked.isEmpty } ?? false
                guard !after.matches(before) || discarded else { return }
                append(Entry(
                    id: UUID(), kind: kind, title: title, date: Date(), mode: mode, before: before, after: after,
                    content: content), to: &state)
            } else {
                return
            }
        case .continuing(let started, let completes):
            guard operation == .none, let pending = state.pending else { return }
            // Best effort: only a commit, continue or skip that ends an operation of the kind that stopped completes
            // its entry. `Pending` records the kind only, so one aborted in a terminal and started again there as the
            // same kind is not told apart. Anything else that ended it (a hard reset, a discard) threw the operation
            // away: its before-snapshot no longer describes an undo.
            guard completes, succeeded, pending.operation == started else {
                state.pending = nil
                try? save(state)
                return
            }
            let names = pending.before.refs.map(\.name)
            let upstreams = Set(pending.before.refs.filter { $0.upstream != nil }.map(\.name))
            guard let after = try? await Self.capture(ops, names: names, upstreamOf: upstreams) else { return }
            append(Entry(
                id: UUID(), kind: pending.kind, title: pending.title, date: Date(), mode: pending.mode,
                before: pending.before, after: after, content: nil), to: &state)
        }
        try? save(state)
    }

    /// Forgets the pending operation and its resolved files (it was aborted).
    func clearPending() {
        guard var state = try? load(), state.pending != nil || state.resolves != nil else { return }
        state.pending = nil
        state.resolves = nil
        try? save(state)
    }

    private func append(_ entry: Entry, to state: inout State, keepingPending: Bool = false) {
        state.undo.append(entry)
        if state.undo.count > limit { state.undo.removeFirst(state.undo.count - limit) }
        state.redo = []
        if !keepingPending { state.pending = nil }
    }

    // MARK: - Recording stashes (inside the operation's write lane)

    /// What a stash save starts from: every path `status` lists with its state, the stash list and the operation in
    /// progress.
    struct StashStart: Sendable {
        var states: [String: PathState]
        var stashes: [String]
        var operation: RepoState.Operation
    }

    /// Takes the state of every path `status` lists right before a `stash push` (the paths it touches are only known
    /// after it; a superset). nil when it cannot be taken: the push still runs, not undoable.
    func beginStashSave(_ cwdOps: GitOperations) async -> StashStart? {
        guard let ops = try? await Self.topLevel(cwdOps).ops,
            let operation = try? await RepoState.readOperation(runner: ops.runner, cwd: ops.cwd, env: ops.env),
            let stashes = try? await ops.stashList(),
            let changed = try? await Self.changedPaths(ops),
            let states = try? await Self.pathStates(changed, ops: ops)
        else { return nil }
        return StashStart(states: states, stashes: stashes.map(\.hash), operation: operation)
    }

    /// Records the stash a `stash push` saved, with the before- and after-state of every path it touched. Records
    /// nothing unless exactly one new stash is on top (an empty push adds none; one that ended a stopped pull's merge
    /// adds git's auto-stash above it), the operation in progress is the same, and every touched path was recorded
    /// before (a folder, a submodule or a conflict never is).
    func finishStashSave(_ start: StashStart, ops cwdOps: GitOperations) async {
        guard let ops = try? await Self.topLevel(cwdOps).ops,
            let stashes = try? await ops.stashList(), let stash = stashes.first,
            stashes.dropFirst().map(\.hash) == start.stashes,
            (try? await RepoState.readOperation(runner: ops.runner, cwd: ops.cwd, env: ops.env)) == start.operation,
            let touched = try? await Self.stashTouched(stash.hash, ops: ops), !touched.isEmpty,
            let after = try? await Self.pathStates(Array(touched), ops: ops)
        else { return }
        var paths: [StashedPath] = []
        for path in touched.sorted() {
            guard let old = start.states[path], let new = after[path] else { return }
            paths.append(StashedPath(path: path, before: old, after: new))
        }
        recordStash(
            .stashSave, title: "Stash changes", stash: StashRef(hash: stash.hash, message: stash.message), paths: paths)
    }

    /// What a stash apply or pop starts from: the stash, the paths it touches with their state, and the status.
    struct StashApplyStart: Sendable {
        var stash: StashRef
        var paths: [String: PathState]
        var status: [String: String]
    }

    /// Takes the state of every path the stash `hash` touches (its working tree against its base, and its untracked
    /// files; never `stash show`, which follows `diff.renames` and `stash.showIncludeUntracked`) and the status, right
    /// before a `stash apply` or `pop`. nil when one of them cannot be recorded (a conflict, a submodule, a folder):
    /// the apply still runs, not undoable.
    func beginStashApply(_ hash: String, ops cwdOps: GitOperations) async -> StashApplyStart? {
        guard let ops = try? await Self.topLevel(cwdOps).ops,
            let stash = try? await ops.stashList().first(where: { $0.hash == hash }),
            let touched = try? await Self.stashTouched(hash, index: false, ops: ops), !touched.isEmpty,
            let paths = try? await Self.pathStates(Array(touched), ops: ops), paths.count == touched.count,
            let status = try? await Self.statusRecords(ops)
        else { return nil }
        return StashApplyStart(stash: StashRef(hash: stash.hash, message: stash.message), paths: paths, status: status)
    }

    /// Records a clean `stash apply` or `pop` with the before- and after-state of every path it touched; returns
    /// whether it did. Records nothing when the index has conflicts or a path outside the recorded ones changed
    /// (merge-ort follows renames: the stash's edit of `a.txt` can land in `b.txt`), so undo never misses a change.
    func finishStashApply(_ start: StashApplyStart, pop: Bool, ops cwdOps: GitOperations) async -> Bool {
        guard let ops = try? await Self.topLevel(cwdOps).ops,
            let status = try? await Self.statusRecords(ops),
            !status.values.contains(where: { $0.hasPrefix("u ") }),
            Set(start.status.keys).union(status.keys).allSatisfy({
                start.paths[$0] != nil || start.status[$0] == status[$0]
            }),
            let after = try? await Self.pathStates(Array(start.paths.keys), ops: ops),
            let stashes = try? await ops.stashList()
        else { return false }
        var paths: [StashedPath] = []
        for (path, old) in start.paths.sorted(by: { $0.key < $1.key }) {
            guard let new = after[path] else { return false }
            paths.append(StashedPath(path: path, before: old, after: new))
        }
        return recordStash(
            pop ? .stashPop : .stashApply, title: pop ? "Pop stash" : "Apply stash", stash: start.stash, paths: paths,
            dropped: pop ? !stashes.contains { $0.hash == start.stash.hash } : nil)
    }

    /// Records a stash save, drop, apply or pop as its own entry: `refs/stash` is in no snapshot, so `finish`'s
    /// "changed nothing" guard does not apply, and the pending operation stays (a stash can be saved, dropped or
    /// applied while a merge is stopped). Its step never reads `before`/`after`: both are HEAD-less, with the stash
    /// commit as `index`. Returns whether the journal was written.
    @discardableResult
    func recordStash(_ kind: Kind, title: String, stash: StashRef, paths: [StashedPath]?, dropped: Bool? = nil) -> Bool {
        var state = (try? load()) ?? State()
        let unused = Snapshot(head: Head(ref: nil, commit: nil), refs: [], index: stash.hash)
        append(Entry(
            id: UUID(), kind: kind, title: title, date: Date(), mode: .index, before: unused, after: unused,
            content: nil, stash: stash, paths: paths, dropped: dropped), to: &state, keepingPending: true)
        return (try? save(state)) != nil
    }

    // MARK: - Recording resolves (inside the operation's write lane)

    /// The operation in progress and the conflicted `path` (relative to `ops.cwd`) from the top level, right before it
    /// is resolved. nil when it cannot be undone: no operation (a conflicting stash pop), or the path is not unmerged
    /// with both sides (`checkout -m` cannot rebuild a conflict where one side deleted the file).
    func beginResolve(_ path: String, ops cwdOps: GitOperations) async -> (key: OperationKey, path: String)? {
        guard let top = try? await Self.topLevel(cwdOps), let key = try? await Self.operationKey(top.ops),
            let unmerged = try? await top.ops.exec(
                ["--literal-pathspecs", "ls-files", "-u", "-z", "--", top.prefix + path]).text
        else { return nil }
        // `<mode> <blob> <stage>\t<path>` records.
        let stages = Set(unmerged.split(separator: "\0").compactMap {
            $0.split(separator: "\t").first?.split(separator: " ").last
        })
        guard stages.contains("2"), stages.contains("3") else { return nil }
        return (key, top.prefix + path)
    }

    /// Records the resolved state of the path `beginResolve` returned (its blobs stored) as a resolve entry of that
    /// operation, never through `append`: `pending` and the main lists stay as they are.
    func finishResolve(_ start: (key: OperationKey, path: String), title: String, ops cwdOps: GitOperations) async {
        guard let ops = try? await Self.topLevel(cwdOps).ops,
            let resolved = try? await Self.pathStates([start.path], ops: ops)[start.path]
        else { return }
        var state = (try? load()) ?? State()
        var resolves = state.resolves.flatMap { $0.operation == start.key ? $0 : nil } ?? Resolves(operation: start.key)
        let unused = Snapshot(head: Head(ref: nil, commit: nil), refs: [], index: String(repeating: "0", count: 40))
        resolves.undo.append(Entry(
            id: UUID(), kind: .resolve, title: title, date: Date(), mode: .index, before: unused, after: unused,
            content: nil, paths: [StashedPath(path: start.path, before: PathState(), after: resolved)]))
        if resolves.undo.count > limit { resolves.undo.removeFirst(resolves.undo.count - limit) }
        resolves.redo = []
        state.resolves = resolves
        try? save(state)
    }

    // MARK: - Snapshots

    /// The operation in progress (`OperationKey`); nil when there is none.
    static func operationKey(_ ops: GitOperations) async throws -> OperationKey? {
        let operation = try await RepoState.readOperation(runner: ops.runner, cwd: ops.cwd, env: ops.env)
        guard operation != .none else { return nil }
        func oid(_ name: String) async throws -> String? {
            trimmed(try await ops.exec(["rev-parse", "-q", "--verify", name], allowedExitCodes: [0, 1]).text)
        }
        var stop: String?
        for name in ["MERGE_HEAD", "REBASE_HEAD", "CHERRY_PICK_HEAD", "REVERT_HEAD"] where stop == nil {
            stop = try await oid(name)
        }
        // `git am` writes none of them, and a skip into the next conflict keeps HEAD: the patch number tells the
        // stops apart.
        if operation == .am {
            let path = try await ops.exec(
                ["rev-parse", "--path-format=absolute", "--git-path", "rebase-apply/next"]).text
            let next = trimmed(path).flatMap { try? String(contentsOf: URL(filePath: $0), encoding: .utf8) }
            stop = next.flatMap(trimmed)
        }
        return OperationKey(operation: String(describing: operation), stop: stop, head: try await oid("HEAD"))
    }

    static func headRef(_ ops: GitOperations) async throws -> String? {
        let text = try await ops.exec(["symbolic-ref", "-q", "HEAD"], allowedExitCodes: [0, 1]).text
        return trimmed(text)
    }

    /// HEAD's ref and commit from one `rev-parse` (detached: its ref line is `HEAD`). An unborn HEAD (git exits 128)
    /// or any other output is read as `headRef` and `rev-parse --verify` read it.
    static func head(_ ops: GitOperations) async throws -> Head {
        let lines = (try? await ops.exec(["rev-parse", "HEAD", "--symbolic-full-name", "HEAD"]))?.text
            .split(separator: "\n").map(String.init) ?? []
        if lines.count == 2, GitOperations.isObjectID(lines[0]), lines[1] == "HEAD" || lines[1].hasPrefix("refs/") {
            return Head(ref: lines[1] == "HEAD" ? nil : lines[1], commit: lines[0])
        }
        let commit = trimmed(
            try await ops.exec(["rev-parse", "-q", "--verify", "HEAD"], allowedExitCodes: [0, 1]).text)
        return Head(ref: try await headRef(ops), commit: commit)
    }

    /// HEAD, the branches `names` (in that order) and the index. `upstreamOf` lists the branches whose upstream is
    /// recorded too. `head`: HEAD when the caller just read it, else read here.
    /// Throws when the index has conflicts (`write-tree` refuses).
    static func capture(
        _ ops: GitOperations, names: [String], upstreamOf: Set<String>, head knownHead: Head? = nil
    ) async throws -> Snapshot {
        let head = if let knownHead { knownHead } else { try await Self.head(ops) }
        var oids: [String: String] = [:]
        if !names.isEmpty {
            // Patterns match a ref or a folder of refs: keep exact names only.
            let output = try await ops.exec(
                ["for-each-ref", "--format=%(objectname) %(refname)", "--end-of-options"] + names).text
            for line in output.split(separator: "\n") {
                let parts = line.split(separator: " ", maxSplits: 1).map(String.init)
                if parts.count == 2 { oids[parts[1]] = parts[0] }
            }
        }
        var refs: [RefValue] = []
        for name in names {
            var upstream: Upstream?
            if upstreamOf.contains(name), oids[name] != nil, let short = name.dropFirstPrefix("refs/heads/") {
                let remote = try await config("branch.\(short).remote", ops)
                let merge = try await config("branch.\(short).merge", ops)
                // An upstream undo would refuse to write back (a URL as remote) is not recorded: the branch still
                // comes back, without it.
                if let remote, let merge, await isValidUpstream(Upstream(remote: remote, merge: merge), ops: ops) {
                    upstream = Upstream(remote: remote, merge: merge)
                }
            }
            refs.append(RefValue(name: name, oid: oids[name], upstream: upstream))
        }
        let index = try await ops.exec(["write-tree"]).text.trimmingCharacters(in: .whitespacesAndNewlines)
        return Snapshot(head: head, refs: refs, index: index)
    }

    /// An upstream remote that can only be read as a remote's name: `.` (a local branch's upstream) or
    /// `[A-Za-z0-9._-]+` without a leading `.` or `-` and without `..`, never a URL (a later fetch would use it) or an
    /// option.
    static func isPlainRemote(_ remote: String) -> Bool {
        if remote == "." { return true }
        let allowed = remote.unicodeScalars.allSatisfy {
            $0.isASCII && (CharacterSet.alphanumerics.contains($0) || "._-".unicodeScalars.contains($0))
        }
        return allowed && !remote.isEmpty && !remote.hasPrefix(".") && !remote.hasPrefix("-") && !remote.contains("..")
    }

    /// An upstream undo may write back: a plain remote and a branch ref `git check-ref-format` accepts.
    static func isValidUpstream(_ upstream: Upstream, ops: GitOperations) async -> Bool {
        guard isPlainRemote(upstream.remote), upstream.merge.hasPrefix("refs/heads/") else { return false }
        return await ops.checkRefFormat(upstream.merge)
    }

    private static func config(_ key: String, _ ops: GitOperations) async throws -> String? {
        trimmed(try await ops.exec(["config", "--get", key], allowedExitCodes: [0, 1]).text)
    }

    /// Saves what a discard is about to throw away: tracked changes with `stash create` (which touches no ref),
    /// untracked files as blobs, every path recorded relative to the worktree's top level. Fails on an unborn branch
    /// (`stash create` needs a commit).
    static func captureContent(_ cwdOps: GitOperations, scope: ContentScope) async throws -> Content {
        let (ops, prefix) = try await topLevel(cwdOps)
        // `.` is the folder of `cwd` itself; git normalizes any other path joined to the prefix.
        func fromTop(_ path: String) -> String {
            path == "." ? (prefix.isEmpty ? "." : String(prefix.dropLast())) : prefix + path
        }
        let paths = scope.wholeWorktree ? ["."] : scope.paths.map(fromTop)
        let stash = paths.isEmpty ? nil : trimmed(try await ops.exec(["stash", "create"]).text)
        var untracked: [UntrackedFile] = []
        if let untrackedPaths = scope.untrackedPaths?.map(fromTop), !untrackedPaths.isEmpty {
            let listed = try await ops.exec(
                ["--literal-pathspecs", "ls-files", "-z", "--others", "--exclude-standard", "--"] + untrackedPaths)
            // A nested repository shows as `dir/`; `clean -fd` keeps it, so the journal does too.
            var files: [(path: String, kind: UntrackedFile.FileKind)] = []
            for path in listed.text.split(separator: "\0").map(String.init) where !path.hasSuffix("/") {
                var info = stat()
                guard lstat(ops.cwd.appending(path: path, directoryHint: .notDirectory).path, &info) == 0 else { continue }
                switch info.st_mode & S_IFMT {
                case S_IFLNK: files.append((path, .symlink))
                case S_IFREG: files.append((path, info.st_mode & 0o111 != 0 ? .executable : .regular))
                default: continue
                }
            }
            let blobs = try await hashes(of: files, ops: ops)
            untracked = zip(files, blobs).map { UntrackedFile(path: $0.path, blob: $1, kind: $0.kind) }
        }
        return Content(
            stash: stash, paths: paths, untracked: untracked, removesUntracked: scope.untrackedPaths != nil)
    }

    /// The same operations run from the worktree's top level, and the folder of `ops.cwd` inside it (`sub/`, or empty
    /// at the top). Inside the lane: only `exec` is called on the result.
    static func topLevel(_ ops: GitOperations) async throws -> (ops: GitOperations, prefix: String) {
        let lines = try await ops.exec(["rev-parse", "--show-toplevel", "--show-prefix"]).text
            .split(separator: "\n", omittingEmptySubsequences: false).map(String.init)
        guard let top = lines.first, !top.isEmpty else {
            throw GitError.other(exit: 0, stderrTail: "unexpected rev-parse output")
        }
        let root = GitOperations(
            runner: ops.runner, cwd: URL(filePath: top, directoryHint: .isDirectory), env: ops.env,
            networkEnv: ops.networkEnv, networkTimeout: ops.networkTimeout, journal: ops.journal)
        return (root, lines.count > 1 ? lines[1] : "")
    }

    /// Every path `status` lists (staged, unstaged and untracked files, a rename as its two paths), top-level relative.
    static func changedPaths(_ ops: GitOperations) async throws -> [String] {
        try await statusRecords(ops).keys.filter { !$0.hasSuffix("/") }
    }

    /// Every `status` record by its path (top-level relative; a nested repository as `dir/`).
    static func statusRecords(_ ops: GitOperations) async throws -> [String: String] {
        let output = try await ops.exec(["status", "--porcelain=v2", "-z", "--untracked-files=all", "--no-renames"])
        let records = output.text.split(separator: "\0").compactMap { record -> (String, String)? in
            // `1 XY sub mH mI mW hH hI <path>`, `u XY sub m1 m2 m3 mW h1 h2 h3 <path>`, `? <path>`.
            let fields: Int? = switch record.first {
            case "1": 8
            case "u": 10
            case "?": 1
            default: nil
            }
            guard let fields else { return nil }
            let parts = record.split(separator: " ", maxSplits: fields, omittingEmptySubsequences: false)
            return parts.count == fields + 1 ? (String(parts[fields]), String(record)) : nil
        }
        return Dictionary(records) { first, _ in first }
    }

    /// The state of each of `paths` (top-level relative), the file blobs stored. A path left out cannot be recorded: a
    /// conflict, a submodule or another mode, a folder, or one `lstat` cannot read.
    static func pathStates(_ paths: [String], ops: GitOperations) async throws -> [String: PathState] {
        var index: [String: PathState.IndexEntry] = [:]
        var skipped = Set<String>()
        // `<mode> <blob> <stage>\t<path>`, matched by exact path (a pathspec `a` would also match `a/b`).
        for record in try await ops.exec(["ls-files", "--stage", "-z"]).text.split(separator: "\0") {
            let parts = record.split(separator: "\t", maxSplits: 1)
            let fields = parts.first?.split(separator: " ") ?? []
            guard parts.count == 2, fields.count == 3 else { continue }
            let path = String(parts[1])
            if fields[2] == "0", PathState.modes.contains(String(fields[0])) {
                index[path] = PathState.IndexEntry(mode: String(fields[0]), blob: String(fields[1]))
            } else {
                skipped.insert(path)
            }
        }
        var states: [String: PathState] = [:]
        var files: [(path: String, kind: UntrackedFile.FileKind)] = []
        for path in paths where !skipped.contains(path) {
            var info = stat()
            guard lstat(ops.cwd.appending(path: path, directoryHint: .notDirectory).path, &info) == 0 else {
                if errno == ENOENT || errno == ENOTDIR { states[path] = PathState(index: index[path], file: nil) }
                continue
            }
            switch info.st_mode & S_IFMT {
            case S_IFLNK: files.append((path, .symlink))
            case S_IFREG: files.append((path, info.st_mode & 0o111 != 0 ? .executable : .regular))
            default: continue
            }
        }
        for (file, blob) in zip(files, try await hashes(of: files, ops: ops)) {
            states[file.path] = PathState(index: index[file.path], file: PathState.File(blob: blob, kind: file.kind))
        }
        return states
    }

    /// The paths the stash `hash` touched (top-level relative): its working tree and (`index`) index against its
    /// base, and its untracked files. A partial stash holds the whole index, so this can include staged files it left
    /// as they were.
    static func stashTouched(_ hash: String, index: Bool = true, ops: GitOperations) async throws -> Set<String> {
        var lists = [try await ops.exec(["diff-tree", "-r", "--name-only", "-z", "--no-renames", "\(hash)^1", hash]).text]
        if index {
            lists.append(
                try await ops.exec(["diff-tree", "-r", "--name-only", "-z", "--no-renames", "\(hash)^1", "\(hash)^2"]).text)
        }
        if try await ops.exec(["rev-parse", "-q", "--verify", "\(hash)^3"], allowedExitCodes: [0, 1]).exitCode == 0 {
            lists.append(try await ops.exec(["ls-tree", "-r", "--name-only", "-z", "\(hash)^3"]).text)
        }
        return Set(lists.flatMap { $0.split(separator: "\0").map(String.init) })
    }

    /// The blob ids of worktree files, which it stores. Regular files go to `hash-object --no-filters` (the
    /// bytes on disk, exactly as restore writes them back) in batches, so thousands of untracked files do not mean
    /// thousands of processes inside the write lane; a symlink is hashed as its target path, like git stores it.
    private static func hashes(
        of files: [(path: String, kind: UntrackedFile.FileKind)], ops: GitOperations
    ) async throws -> [String] {
        let flags = ["hash-object", "-w"]
        var blobs: [String?] = Array(repeating: nil, count: files.count)
        let regular = files.indices.filter { files[$0].kind != .symlink }
        for start in stride(from: 0, to: regular.count, by: 200) {
            let batch = Array(regular[start..<min(start + 200, regular.count)])
            let output = try await ops.exec(flags + ["--no-filters", "--"] + batch.map { files[$0].path }).text
            let ids = output.split(separator: "\n").map(String.init)
            guard ids.count == batch.count else { throw GitError.other(exit: 0, stderrTail: "unexpected hash-object output") }
            for (index, id) in zip(batch, ids) { blobs[index] = id }
        }
        for index in files.indices where files[index].kind == .symlink {
            let url = ops.cwd.appending(path: files[index].path, directoryHint: .notDirectory)
            let target = try FileManager.default.destinationOfSymbolicLink(atPath: url.path)
            blobs[index] = trimmed(try await ops.exec(flags + ["--stdin"], stdin: Data(target.utf8)).text)
        }
        return blobs.map { $0 ?? "" }
    }

    // MARK: - Paths

    /// A recorded path that stays inside the worktree and out of every repository's `.git` (a nested one too): not
    /// absolute, no empty, `.` or `..` component, and no component that names `.git` on a case-insensitive file
    /// system (APFS and HFS+ fold case; HFS+ also ignores the invisible code points git's `is_hfs_dotgit` drops).
    static func isSafePath(_ path: String) -> Bool {
        struct Request: Encodable {
            let path: String
            let rules = "macos"
        }
        struct Reply: Decodable { let safe: Bool }
        return RustCore.must {
            try RustCore.call(CoreMessage("paths.safe", Request(path: path))) { try $0.decode(Reply.self).safe }
        }
    }

    /// The URL of a file to write, inside `cwd`: an `isSafePath` path without a symlinked folder (each parent is
    /// checked with lstat from the worktree down and created when missing), so a planted link cannot send the write
    /// elsewhere.
    static func safeFile(_ path: String, in cwd: URL) throws -> URL {
        guard isSafePath(path) else { throw UndoError.unsafePath(path) }
        let parts = path.split(separator: "/", omittingEmptySubsequences: false)
        var folder = cwd
        for part in parts.dropLast() {
            folder = folder.appending(path: String(part), directoryHint: .isDirectory)
            var info = stat()
            if lstat(folder.path, &info) != 0 {
                guard errno == ENOENT, mkdir(folder.path, 0o755) == 0 else { throw UndoError.unsafePath(path) }
            } else if info.st_mode & S_IFMT != S_IFDIR {
                throw UndoError.unsafePath(path)
            }
        }
        return cwd.appending(path: path, directoryHint: .notDirectory)
    }

    static func trimmed(_ text: String) -> String? {
        let value = text.trimmingCharacters(in: .newlines)
        return value.isEmpty ? nil : value
    }
}

extension String {
    fileprivate func dropFirstPrefix(_ prefix: String) -> String? {
        guard utf8.starts(with: prefix.utf8) else { return nil }
        return String(decoding: utf8.dropFirst(prefix.utf8.count), as: UTF8.self)
    }
}
