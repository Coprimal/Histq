// The graph's author filter (a commit's Filter by This Author, the footer's author picker): a repo tab's
// `GraphAuthorFilter` (the author, the log's authors and the rows to dim, both built off the main actor). While an
// author is set the other authors' rows dim, and the lines, nodes and badges of the branches without a commit of theirs
// fade, as under a search (`GraphDimming`). No filtering: the lanes stay whole.
import Foundation
import HistqCore
import os

/// An author of the log's commits: one per `AvatarStore.identity(email:name:)`, whatever names its commits use.
struct GraphAuthor: Sendable, Hashable {
    /// `AvatarStore.identity(email:name:)`.
    let id: String
    /// The name the author's commits use most.
    let name: String
    let email: String
    /// The author's commits in the log, to sort the list by; 0 for an author filtered before the list was built.
    let count: Int
}

/// A repo tab's author filter. Setting an author shows it at once, then marks its commits off the main actor and
/// cancels the marking before it; a new log snapshot marks them again, keeping the current dimming until then. The
/// author list is built off the main actor when asked for, once per log snapshot.
@Observable
@MainActor
final class GraphAuthorFilter {
    /// The filtered author; nil while every row shows.
    private(set) var author: GraphAuthor?
    /// The footer's author picker shows its list.
    var isPickerOpen = false
    /// The log's authors, most commits first; nil until built, and while being built.
    private(set) var authors: [GraphAuthor]?
    /// The last build of `authors` failed; opening the picker builds them again.
    private(set) var didListFail = false
    /// What the graph dims: every commit not by `author`, every stash, WIP and worktree row. With no commit by the
    /// author, every row dims.
    private(set) var dimming = GraphDimming()

    /// The tab's session, for its log.
    @ObservationIgnored weak var session: RepoSession?

    private typealias LogKey = GraphSearch.LogKey
    private typealias Pairs = Task<[LogStore.Author], any Error>

    private static let logger = Logger(subsystem: "com.math2it.histq", category: "graph")

    /// The names and emails of a log snapshot's commits, asked for once for its list and its marks. Who of them are one
    /// author `AvatarStore.identity` says.
    @ObservationIgnored private var pairs: (key: LogKey, task: Pairs)?

    /// The log snapshot `dimming` was (or is being) computed for.
    @ObservationIgnored private var marked: LogKey?
    @ObservationIgnored private var markTask: Task<Void, Never>?
    /// New for each marking; a result of an older one is dropped.
    @ObservationIgnored private var generation = 0
    /// The log snapshot `authors` were (or are being) built for.
    @ObservationIgnored private var listed: LogKey?
    @ObservationIgnored private var listTask: Task<Void, Never>?
    /// `authors` by id, built with them; read through `author(id:)`.
    @ObservationIgnored private var authorsByID: [String: GraphAuthor] = [:]

    /// The author of `id`: from the list, else the filtered author while the list is being built.
    func author(id: String) -> GraphAuthor? {
        authorsByID[id] ?? (author?.id == id ? author : nil)
    }

    /// Filters by the author of `email` and `name` (a commit's): shown at once, its rows dim once marked.
    func set(email: String, name: String) {
        let id = AvatarStore.identity(email: email, name: name)
        guard id != author?.id else { return }
        let count = authorsByID[id]?.count ?? 0
        author = GraphAuthor(id: id, name: name, email: email, count: count)
        mark()
    }

    /// Clears the filter when it is this author's, else filters by it.
    func toggle(email: String, name: String) {
        if AvatarStore.identity(email: email, name: name) == author?.id {
            clear()
        } else {
            set(email: email, name: name)
        }
    }

    /// Shows every row again.
    func clear() {
        author = nil
        generation &+= 1
        markTask?.cancel()
        markTask = nil
        marked = nil
        let old = dimming
        dimming = GraphDimming(token: dimming.token &+ 1)
        Self.release(old)
    }

    /// Opens the footer's picker and builds its list.
    func openPicker() {
        isPickerOpen = true
        loadAuthors()
    }

    /// The picker's choice: an author's id, or "" for every author.
    func select(id: String) {
        guard !id.isEmpty else { return clear() }
        guard id != author?.id, let picked = authorsByID[id] else { return }
        set(email: picked.email, name: picked.name)
    }

    /// Builds the log's author list off the main actor, unless it is built or being built for this snapshot.
    func loadAuthors() {
        guard let log = session?.log.value else { return }
        let key = LogKey(log)
        guard key != listed else { return }
        listed = key
        didListFail = false
        listTask?.cancel()
        dropAuthors()
        let pairs = pairs(of: log)
        listTask = Task.detached(priority: .userInitiated) { [weak self] in
            do {
                let all = try await pairs.value
                try Task.checkCancellation()
                let list = Self.authors(of: all)
                let byID = Dictionary(list.map { ($0.id, $0) }, uniquingKeysWith: { first, _ in first })
                await self?.adopt(list, byID: byID, key: key)
            } catch {
                await self?.listFailed(error, pairs)
            }
        }
    }

    /// A new log snapshot: drops the author list (building it again while the picker is open) and marks the author's
    /// commits again. Called by the session for every `log` change.
    func logDidChange() {
        guard let log = session?.log.value else { return }
        let key = LogKey(log)
        if let pairs, pairs.key != key {
            pairs.task.cancel()
            Self.release(self.pairs.take()?.task)
        }
        if key != listed {
            if listed != nil {
                listed = nil
                listTask?.cancel()
                listTask = nil
                dropAuthors()
            }
            if isPickerOpen { loadAuthors() }
        }
        if author != nil, key != marked { mark() }
    }

    // MARK: Building

    /// `log`'s `pairs`, being asked for or there already.
    private func pairs(of log: LogSnapshot) -> Pairs {
        let key = LogKey(log)
        if let pairs, pairs.key == key { return pairs.task }
        pairs?.task.cancel()
        let task = Task.detached(priority: .userInitiated) { try await log.store.authors() }
        pairs = (key, task)
        return task
    }

    /// Marks the author's commits in the session's log off the main actor, cancelling the marking before it. The
    /// current dimming stays until the new one lands.
    private func mark() {
        generation &+= 1
        markTask?.cancel()
        markTask = nil
        guard let id = author?.id, let log = session?.log.value else { return }
        let generation = generation
        let key = LogKey(log)
        marked = key
        let pairs = pairs(of: log)
        markTask = Task.detached(priority: .userInitiated) { [weak self] in
            do {
                let matched = try await log.store.rows(by: pairs.value.filter {
                    AvatarStore.identity(email: $0.email, name: $0.name) == id
                })
                await self?.adopt(matched, key: key, generation: generation)
            } catch {
                await self?.markFailed(error, pairs)
            }
        }
    }

    /// The picker says so until it is opened again, which builds the list again.
    private func listFailed(_ error: any Error, _ pairs: Pairs) {
        guard isFailure(error, pairs) else { return }
        listed = nil
        didListFail = true
    }

    /// Without its marks the filter would show what an older one dims, or nothing. So there is none, and choosing the
    /// author again marks again.
    private func markFailed(_ error: any Error, _ pairs: Pairs) {
        if isFailure(error, pairs) { clear() }
    }

    /// Whether `error` ended the running task and is no cancel. It is logged then, and the core is asked anew for `pairs`.
    private func isFailure(_ error: any Error, _ pairs: Pairs) -> Bool {
        // A task that a later one replaced is cancelled, on the main actor as this is.
        guard !(error is CancellationError), !Task.isCancelled else { return false }
        Self.logger.error("author filter failed: \(error, privacy: .public)")
        if self.pairs?.task == pairs { self.pairs = nil }
        return true
    }

    private func adopt(_ matched: [Bool], key: LogKey, generation: Int) {
        guard generation == self.generation, author != nil, let log = session?.log.value, LogKey(log) == key
        else { return }
        let old = dimming
        // No commit by the author: still a bitmap, so every row dims.
        dimming = GraphDimming(token: dimming.token &+ 1, logGeneration: key.generation, matched: matched)
        Self.release(old)
    }

    /// The authors of `pairs` (newest commit first), most commits first, then by name.
    private nonisolated static func authors(of pairs: [LogStore.Author]) -> [GraphAuthor] {
        var tallies: [String: (email: String, count: Int, names: [String: Int])] = [:]
        for pair in pairs {
            let id = AvatarStore.identity(email: pair.email, name: pair.name)
            tallies[id, default: (pair.email, 0, [:])].count += pair.count
            tallies[id]?.names[pair.name, default: 0] += pair.count
        }
        let list = tallies.map { id, tally in
            let name = tally.names.max { $0.value < $1.value || ($0.value == $1.value && $0.key > $1.key) }?.key ?? ""
            return GraphAuthor(id: id, name: name, email: tally.email, count: tally.count)
        }
        return list.sorted {
            if $0.count != $1.count { return $0.count > $1.count }
            let order = $0.name.localizedStandardCompare($1.name)
            return order == .orderedSame ? $0.id < $1.id : order == .orderedAscending
        }
    }

    private func adopt(_ list: [GraphAuthor], byID: [String: GraphAuthor], key: LogKey) {
        guard key == listed, let log = session?.log.value, LogKey(log) == key else { return }
        dropAuthors()
        authors = list
        authorsByID = byID
    }

    /// Empties `authors` and `authorsByID`, releasing them off the main actor.
    private func dropAuthors() {
        Self.release(authors.take())
        let byID = authorsByID
        authorsByID = [:]
        Self.release(byID)
    }

    /// Drops `value`, the last reference to an old list or bitmap, off the main actor: freeing a million elements is
    /// not the main actor's work.
    private nonisolated static func release<T: Sendable>(_ value: consuming T) {
        Task.detached(priority: .utility) { [value] in _ = value }
    }
}
