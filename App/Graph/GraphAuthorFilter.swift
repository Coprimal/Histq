// The graph's author filter (a commit's Filter by This Author, the footer's author picker): a repo tab's
// `GraphAuthorFilter` (the author, the log's authors and the rows to dim, both built off the main actor). While an
// author is set the other authors' rows dim, and the lines, nodes and badges of the branches without a commit of theirs
// fade, as under a search (`GraphDimming`). No filtering: the lanes stay whole.
import Foundation
import HistqCore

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
    /// What the graph dims: every commit not by `author`, every stash, WIP and worktree row. With no commit by the
    /// author, every row dims.
    private(set) var dimming = GraphDimming()

    /// The tab's session, for its log.
    @ObservationIgnored weak var session: RepoSession?

    private typealias LogKey = GraphSearch.LogKey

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
        listTask?.cancel()
        dropAuthors()
        listTask = Task.detached(priority: .userInitiated) { [weak self] in
            guard let list = Self.authors(of: log.commits) else { return }
            let byID = Dictionary(list.map { ($0.id, $0) }, uniquingKeysWith: { first, _ in first })
            await self?.adopt(list, byID: byID, key: key)
        }
    }

    /// A new log snapshot: drops the author list (building it again while the picker is open) and marks the author's
    /// commits again. Called by the session for every `log` change.
    func logDidChange() {
        guard let log = session?.log.value else { return }
        let key = LogKey(log)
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
        markTask = Task.detached(priority: .userInitiated) { [weak self] in
            guard let matched = Self.matched(log.commits, id: id) else { return }
            await self?.adopt(matched, key: key, generation: generation)
        }
    }

    /// `matched[i]`: `commits[i]` is by the author `id`; nil when cancelled.
    private nonisolated static func matched(_ commits: [Commit], id: String) -> [Bool]? {
        var bitmap = [Bool](repeating: false, count: commits.count)
        for index in commits.indices {
            if index & 0xFFFF == 0, Task.isCancelled { return nil }
            let commit = commits[index]
            guard AvatarStore.identity(email: commit.authorEmail, name: commit.authorName) == id else { continue }
            bitmap[index] = true
        }
        return bitmap
    }

    private func adopt(_ matched: [Bool], key: LogKey, generation: Int) {
        guard generation == self.generation, author != nil, let log = session?.log.value, LogKey(log) == key
        else { return }
        let old = dimming
        // No commit by the author: still a bitmap, so every row dims.
        dimming = GraphDimming(token: dimming.token &+ 1, logGeneration: key.generation, matched: matched)
        Self.release(old)
    }

    /// The commits' authors, most commits first, then by name; nil when cancelled.
    private nonisolated static func authors(of commits: [Commit]) -> [GraphAuthor]? {
        var tallies: [String: (email: String, count: Int, names: [String: Int])] = [:]
        for index in commits.indices {
            if index & 0xFFFF == 0, Task.isCancelled { return nil }
            let commit = commits[index]
            let id = AvatarStore.identity(email: commit.authorEmail, name: commit.authorName)
            tallies[id, default: (commit.authorEmail, 0, [:])].count += 1
            tallies[id]?.names[commit.authorName, default: 0] += 1
        }
        guard !Task.isCancelled else { return nil }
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
