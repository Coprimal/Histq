// The graph's commit search (⌘F, Edit › Find…): a repo tab's `GraphSearch` (the query, its matches off the main actor,
// the current match) and the bar that slides up over the bottom of the graph card. Going to a match selects its row as
// a click does and centres it when it is off screen; while a query has matches the other rows' text dims, and the lines,
// nodes and badges of the branches without a match fade (`BranchMap`). No filtering: the lanes stay whole.
import AppKit
import HistqCore
import SwiftUI

/// Which graph rows dim while a search has matches: the rows of commits that do not match, the stash rows that do not
/// match, and the WIP and worktree rows. `token` is new for each value, so the graph compares it, never the bitmap.
struct GraphDimming: Sendable {
    var token = 0
    /// The log snapshot the bitmap was computed for.
    var logGeneration = -1
    /// `matched[i]`: `commits[i]` matches. nil while nothing dims (no query, or no match).
    var matched: [Bool]?
    /// The matching stashes, by hash.
    var matchedStashes: Set<String> = []

    /// Whether `row` of `log` draws its text dimmed. Rows of commits the search has not seen yet (a later page) and
    /// any row of another snapshot do not.
    func isDimmed(row: Int, in log: LogSnapshot) -> Bool {
        guard let matched, logGeneration == log.generation else { return false }
        switch log.entry(at: row) {
        case .commit(let index): return index < matched.count ? !matched[index] : false
        case .synthetic(let synthetic, _): return !(synthetic.kind == .stash && matchedStashes.contains(synthetic.id))
        case nil: return false
        }
    }

    /// The search's and the author filter's dimming as one, with `token`. A side dims while its `matched` is set; with
    /// one such side (or the two of different log snapshots: the newer one, the author's on a tie), that side passes
    /// through. With both, a row is matched by both: `matched` is their AND over the longer one (a side's unseen
    /// commits count as matched), and `matchedStashes` their intersection.
    static func merged(_ search: GraphDimming, _ author: GraphDimming, token: Int) -> GraphDimming {
        guard let searched = search.matched, let authored = author.matched,
              search.logGeneration == author.logGeneration
        else {
            let searchFirst = search.matched != nil
                && (author.matched == nil || search.logGeneration > author.logGeneration)
            var side = searchFirst ? search : author.matched != nil ? author : GraphDimming()
            side.token = token
            return side
        }
        // A commit past one side's bitmap is one that side has not seen yet: it does not dim there.
        let matched = (0..<max(searched.count, authored.count)).map { index in
            (index >= searched.count || searched[index]) && (index >= authored.count || authored[index])
        }
        return GraphDimming(token: token, logGeneration: search.logGeneration, matched: matched,
                            matchedStashes: search.matchedStashes.intersection(author.matchedStashes))
    }
}

/// A repo tab's graph search. Each query change searches the log's commits and stash messages off the main actor
/// (`CommitSearch`, on an index of the log built once per snapshot) and cancels the search before it; a new log snapshot
/// searches again. A typed query goes to its first match at or after the selected row (wrapping to the first); a
/// new log keeps the current match when its row is still there.
@Observable
@MainActor
final class GraphSearch: FindBarModel {
    /// The bar shows.
    private(set) var isOpen = false
    var query = "" {
        didSet {
            guard query != oldValue else { return }
            UITiming.probe("find-key", query)
            search(jump: true)
        }
    }

    /// The table rows of the matching commits and stashes in `searched`'s snapshot, top row first. Only rows, as a word
    /// can match a million commits: `item(at:in:)` makes a match's item.
    private(set) var matches: [Int] = []
    /// `matches`' index of the current match; nil until the search goes to one.
    private(set) var current: Int?
    /// `matches` belong to the current query.
    private(set) var isFresh = true
    /// The last search failed: there are no matches to show, and the next one builds the index again.
    private(set) var didFail = false
    /// What the graph dims.
    private(set) var dimming = GraphDimming()
    /// New with each open (⌘F, also while open): the bar focuses its field and selects its text.
    private(set) var focusToken = 0
    /// New with each move to a match: the graph centres the selected row when it is off screen.
    private(set) var revealToken = 0

    /// The tab's session, for its log, its selection and `selectGraph`.
    @ObservationIgnored weak var session: RepoSession?
    /// The graph table, which takes the focus back when the bar closes.
    @ObservationIgnored weak var table: NSView?
    /// The open bar's field anchor (`GraphSearchBar`), from which `field` finds its text field.
    @ObservationIgnored weak var fieldAnchor: FieldAnchor.Box?
    /// The open bar's text field: the keyboard goes to it when the tab shows (`WindowModel.focusShownTab`). nil while
    /// closed or not in a window yet.
    var field: NSTextField? { isOpen ? fieldAnchor?.textField() : nil }

    /// A log snapshot as far as a search over it goes (also `GraphAuthorFilter`'s).
    struct LogKey: Equatable {
        let generation: Int
        let count: Int
        /// The table rows: a stash whose base is not in the log gets its row only once the log is complete.
        let rows: Int

        init(_ log: LogSnapshot) {
            generation = log.generation
            count = log.commits.count
            rows = log.rowCount
        }
    }

    /// The log snapshot `matches` were computed on.
    @ObservationIgnored private var searched: LogKey?
    /// The index of `indexKey`'s snapshot, built (or being built) off the main actor.
    @ObservationIgnored private var indexKey: LogKey?
    @ObservationIgnored private var indexTask: Task<CommitSearch.Index, Never>?
    @ObservationIgnored private var searchTask: Task<Void, Never>?
    /// New for each search; a result of an older one is dropped.
    @ObservationIgnored private var generation = 0
    /// The current match, kept across a new log.
    @ObservationIgnored private var currentItem: GraphItem?
    /// The typed query has not gone to a match yet (no log, no match in the pages read so far, or a new log landed
    /// before its result): the next result, also of a new log, still goes to its first match.
    @ObservationIgnored private var pendingJump = false

    /// Opens the bar (or, while open, focuses it again) and starts indexing the log, so the first keystroke only
    /// searches.
    func open() {
        isOpen = true
        focusToken &+= 1
        if let log = session?.log.value { _ = index(for: log) }
    }

    #if DEBUG
    /// DEBUG `-HistqFindWalk`: waits for the open bar's index build, so the next open does not run beside it.
    func waitForIndex() async {
        _ = await indexTask?.value
    }
    #endif

    /// Esc: closes the bar, clears the query and the dimming, keeps the selection; the graph gets the focus back.
    func close() {
        guard isOpen else { return }
        isOpen = false
        query = ""
        Self.release(indexTask.take())
        indexKey = nil
        guard let table, let window = table.window else { return }
        // The field editor resigns on its own turn: after it.
        DispatchQueue.main.async { [weak table] in
            guard let table, table.window === window else { return }
            window.makeFirstResponder(table)
        }
    }

    /// A new log snapshot: searches it again while a query is typed. Called by the session for every `log` change.
    func logDidChange() {
        guard isOpen, let log = session?.log.value, LogKey(log) != searched
        else { return }
        search(jump: pendingJump)
    }

    /// Enter, ↓: the next match, from the last to the first.
    func next() {
        // While a new query is searched, `matches` are the last query's: its result goes to a match itself.
        guard isFresh, !matches.isEmpty else { return }
        go(to: current.map { ($0 + 1) % matches.count } ?? firstAtOrAfterSelection())
    }

    /// Shift-Enter, ↑: the previous match, from the first to the last.
    func previous() {
        guard isFresh, !matches.isEmpty else { return }
        go(to: current.map { ($0 - 1 + matches.count) % matches.count } ?? firstAtOrAfterSelection())
    }

    var hasMatches: Bool { !matches.isEmpty }
    var isShown: Bool { session?.isShown != false }
    var fieldTitle: String { "Find commits" }
    var fieldPrompt: String { "Find commit or stash message, or hash" }

    /// "3 of 12", "No results", "Search failed", or nothing without a query; with " · loading" while the log is still
    /// being read.
    var summary: String {
        guard !query.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return "" }
        let text = didFail ? "Search failed" : matches.isEmpty ? (isFresh ? "No results" : "")
            : "\(current.map { $0 + 1 } ?? 0) of \(matches.count)"
        let loading = session?.log.value?.isComplete == false
        return loading ? (text.isEmpty ? "loading" : text + " · loading") : text
    }

    // MARK: Searching

    /// The index of `log`'s commits, then its stashes (as commits with the stash's message): the one being built for
    /// this snapshot, else a new build off the main actor.
    private func index(for log: LogSnapshot) -> Task<CommitSearch.Index, Never> {
        let key = LogKey(log)
        if key == indexKey, let indexTask { return indexTask }
        let mainStart = DispatchTime.now().uptimeNanoseconds
        let task = Task.detached(priority: .userInitiated) {
            let start = DispatchTime.now().uptimeNanoseconds
            let stashes = log.stashes.map {
                Commit(hash: $0.hash, parents: [], authorName: "", authorEmail: "", authorDate: $0.date,
                       committerDate: $0.date, subject: $0.message, body: "")
            }
            let index = await CommitSearch.Index(log.store, then: stashes)
            let ms = Double(DispatchTime.now().uptimeNanoseconds - start) / 1_000_000
            UITiming.probe("find-index-build", "\(log.commits.count + stashes.count) " + String(format: "%.1f", ms))
            return index
        }
        indexKey = key
        Self.release(indexTask.take())
        indexTask = task
        UITiming.findIndex(since: mainStart)
        return task
    }

    /// Drops `value`, the last reference to an old index or old matches, off the main actor: freeing a million
    /// elements is not the main actor's work.
    private nonisolated static func release<T: Sendable>(_ value: consuming T) {
        Task.detached(priority: .utility) { [value] in _ = value }
    }

    /// Searches the session's log for `query` off the main actor, cancelling the search before it. `jump`: a typed
    /// query, which goes to its first match at or after the selection; otherwise (a new log) the current match stays.
    private func search(jump: Bool) {
        generation &+= 1
        searchTask?.cancel()
        searchTask = nil
        didFail = false
        let query = query
        let blank = query.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
        if jump || blank { pendingJump = !blank }
        guard !blank, let log = session?.log.value else {
            matches = []
            current = nil
            currentItem = nil
            searched = nil
            isFresh = true
            if dimming.matched != nil { dimming = GraphDimming(token: dimming.token &+ 1) }
            return
        }
        isFresh = false
        let generation = generation
        let key = LogKey(log)
        let indexTask = index(for: log)
        searchTask = Task.detached(priority: .userInitiated) { [weak self] in
            let index = await indexTask.value
            guard !Task.isCancelled else { return }
            if index.didFail {
                await self?.fail(generation: generation)
                return
            }
            let found = Self.placed(CommitSearch.matches(in: index, query: query), in: log)
            guard !Task.isCancelled else { return }
            await self?.adopt(found, key: key, generation: generation, jump: jump)
        }
    }

    /// A search's matches as the graph shows them.
    private struct Found: Sendable {
        var rows: [Int] = []
        var matched: [Bool]?
        var stashes: Set<String> = []
    }

    /// The rows of the index's matches (`log.commits`, then `log.stashes`), top row first; a stash without a row yet
    /// (its base not read yet) is left out.
    private nonisolated static func placed(_ found: [Int], in log: LogSnapshot) -> Found {
        var rows: [Int] = []
        var bitmap = [Bool](repeating: false, count: log.commits.count)
        var stashes: Set<String> = []
        for item in found {
            if item < log.commits.count {
                bitmap[item] = true
                rows.append(log.row(ofCommit: item))
            } else if log.stashes.indices.contains(item - log.commits.count) {
                let hash = log.stashes[item - log.commits.count].hash
                guard let row = log.row(where: { $0.kind == .stash && $0.id == hash }) else { continue }
                stashes.insert(hash)
                rows.append(row)
            }
        }
        // Commits come in row order; a stash's row is among them.
        if !stashes.isEmpty { rows.sort() }
        return Found(rows: rows, matched: rows.isEmpty ? nil : bitmap, stashes: stashes)
    }

    /// The commit or stash at table row `row` of `log`.
    private static func item(at row: Int, in log: LogSnapshot) -> GraphItem? {
        switch log.entry(at: row) {
        case .commit(let index): .commit(log.commits[index].hash)
        case .synthetic(let synthetic, _): synthetic.kind == .stash ? .stash(synthetic.id) : nil
        case nil: nil
        }
    }

    /// The table row of a commit or stash in `log`.
    private static func row(of item: GraphItem?, in log: LogSnapshot) -> Int? {
        switch item {
        case .commit(let hash): log.commitIndex[hash].map { log.row(ofCommit: $0) }
        case .stash(let hash): log.row { $0.kind == .stash && $0.id == hash }
        default: nil
        }
    }

    private func adopt(_ found: Found, key: LogKey, generation: Int, jump: Bool) {
        guard generation == self.generation, let log = session?.log.value, LogKey(log) == key else { return }
        do {
            // The old matches' last references go to `release` when this scope ends, before the jump below.
            let old = (matches, dimming)
            matches = found.rows
            dimming = GraphDimming(token: dimming.token &+ 1, logGeneration: key.generation, matched: found.matched,
                                   matchedStashes: found.stashes)
            Self.release(old)
        }
        searched = key
        isFresh = true
        if jump {
            current = nil
            currentItem = nil
            if found.rows.isEmpty {
                // The whole log has no match: a later log (a refresh) does not move the selection on its own.
                if log.isComplete { pendingJump = false }
                return logResult()
            }
            go(to: firstAtOrAfterSelection())
        } else {
            current = Self.row(of: currentItem, in: log).flatMap { found.rows.firstIndex(of: $0) }
            if current == nil { currentItem = nil }
            logResult()
        }
    }

    /// The index could not be built (`CommitSearch.Index` logged why). `searched` is nil then, so the next log update
    /// searches again, and so does typing; `pendingJump` and `currentItem` are kept for it.
    private func fail(generation: Int) {
        guard generation == self.generation else { return }
        Self.release(indexTask.take())
        indexKey = nil
        Self.release((matches, dimming))
        matches = []
        current = nil
        searched = nil
        isFresh = true
        didFail = true
        if dimming.matched != nil { dimming = GraphDimming(token: dimming.token &+ 1) }
        logResult()
    }

    /// `matches`' index of the first match at or after the selected row (the WIP row is above every match), else the
    /// first match.
    private func firstAtOrAfterSelection() -> Int {
        guard let session, let log = session.log.value else { return 0 }
        let anchor = Self.row(of: session.graphSelection.first, in: log) ?? 0
        return matches.firstIndex { $0 >= anchor } ?? 0
    }

    /// Selects match `position` as a click on its row does, and asks the graph to centre it.
    private func go(to position: Int) {
        guard let session, let log = session.log.value, matches.indices.contains(position),
              LogKey(log) == searched, let item = Self.item(at: matches[position], in: log)
        else { return }
        current = position
        currentItem = item
        pendingJump = false
        if session.graphSelection != [item] { session.selectGraph([item]) }
        revealToken &+= 1
        logResult()
    }

    /// DEBUG timing line: `find <query> matches=<m> current=<n> commit=<sha>` (`current` counts from 1, as the bar
    /// shows it; 0 and `-` without a current match).
    private func logResult() {
        UITiming.find("\(query) matches=\(matches.count) current=\(current.map { $0 + 1 } ?? 0) "
            + "commit=\(currentItem.map(Self.hash) ?? "-")")
    }

    private static func hash(_ item: GraphItem) -> String {
        switch item {
        case .commit(let hash), .stash(let hash): hash
        case .wip: "wip"
        case .worktree(let path): path
        }
    }
}

/// What a `FindBar` searches: the graph's commits (`GraphSearch`) or the open file's lines (`DiffSearch`).
@MainActor
protocol FindBarModel: AnyObject, Observable {
    var query: String { get set }
    /// "3 of 12", "No results", or nothing without a query.
    var summary: String { get }
    var hasMatches: Bool { get }
    /// The matches belong to the current query (its search is done).
    var isFresh: Bool { get }
    /// New with each open (⌘F, also while open): the bar focuses its field and selects its text.
    var focusToken: Int { get }
    /// The bar's tab shows: a hidden tab's bar never takes the focus.
    var isShown: Bool { get }
    /// The open bar's field anchor, from which the model finds its text field.
    var fieldAnchor: FieldAnchor.Box? { get set }
    /// The field's label and placeholder.
    var fieldTitle: String { get }
    var fieldPrompt: String { get }
    func next()
    func previous()
    func close()
}

/// The graph's search bar.
typealias GraphSearchBar = FindBar<GraphSearch>

/// A search bar: a capsule field with the magnifying glass, the match count, the previous and next buttons and a close
/// button. Enter goes to the next match, Shift-Enter to the previous one, Esc closes the bar. `floats` (the graph's):
/// over the bottom of the graph card, in a raised card; otherwise a card of its own in a column of cards (the diff's).
struct FindBar<Search: FindBarModel>: View {
    @Bindable var search: Search
    var floats = true
    @FocusState private var fieldFocused: Bool
    @State private var anchor = FieldAnchor.Box()

    static var height: CGFloat { 26 }
    /// The floating bar with its card and margins: what it covers of the graph's bottom (`GraphView.bottomInset`).
    static var overlayHeight: CGFloat { height + 2 * 6 + 2 * 8 }

    var body: some View {
        HStack(spacing: 8) {
            field
            Button { search.previous() } label: {
                Image(systemName: "chevron.up")
                    .font(.system(size: 11, weight: .semibold))
            }
            .buttonStyle(RaisedButtonStyle(height: Self.height - 2))
            .disabled(!search.hasMatches)
            .help("Previous match (⇧↩)")
            .accessibilityLabel("Previous match")
            Button { search.next() } label: {
                Image(systemName: "chevron.down")
                    .font(.system(size: 11, weight: .semibold))
            }
            .buttonStyle(RaisedButtonStyle(height: Self.height - 2))
            .disabled(!search.hasMatches)
            .help("Next match (↩)")
            .accessibilityLabel("Next match")
            Button { search.close() } label: {
                Image(systemName: "xmark")
                    .font(.system(size: 11, weight: .semibold))
                    .foregroundStyle(.secondary)
            }
            .buttonStyle(RowIconButtonStyle())
            .padding(.horizontal, 4)
            .help("Close (Esc)")
            .accessibilityLabel("Close search")
        }
        .padding(.horizontal, 8)
        .padding(.vertical, 6)
        // Floating: a raised card over the graph's last rows, opaque, so the rows under it do not show through.
        .modifier(GlassCard(cornerRadius: SettingsMetrics.cardRadius, raised: floats))
        .modifier(OpaqueSurface(isOn: floats))
        .padding(floats ? 8 : 0)
        .onAppear {
            search.fieldAnchor = anchor
            focusField()
        }
        .onChange(of: search.focusToken) { focusField() }
    }

    private var field: some View {
        HStack(spacing: 6) {
            Image(systemName: "magnifyingglass")
                .foregroundStyle(.secondary)
                .accessibilityHidden(true)
            TextField(search.fieldTitle, text: $search.query, prompt: Text(search.fieldPrompt))
                .textFieldStyle(.plain)
                .labelsHidden()
                .autocorrectionDisabled()
                .focused($fieldFocused)
                .background(FieldAnchor(box: anchor))
                .onKeyPress(keys: [.return, .escape]) { press in handleKey(press) }
                .onExitCommand { search.close() }
            Text(search.summary)
                .font(.settingsCaption)
                .monospacedDigit()
                .foregroundStyle(.secondary)
                .lineLimit(1)
                .fixedSize()
        }
        .padding(.horizontal, 10)
        .frame(height: Self.height)
        .background(Capsule().fill(Palette.inputSurface))
        .overlay(Capsule().strokeBorder(fieldFocused ? Color.accentColor : Palette.surfaceBorder,
                                        lineWidth: fieldFocused ? 1.5 : 1))
        .focusEffectDisabled()
    }

    /// Focuses the field and selects its text, so ⌘F then typing replaces the query. Not in a hidden tab (a kept-alive
    /// layout rebuilt by a layout change): checked when it runs.
    private func focusField() {
        // The bar is installed on this turn: ask for the focus on the next one, as the palette does.
        DispatchQueue.main.async {
            guard search.isShown else { return }
            fieldFocused = true
            // SwiftUI can hold the request until its next update (the next key or mouse event, so the graph kept the
            // focus after ⌘F): on the turn after, AppKit focuses the field itself when it still has not got it.
            DispatchQueue.main.async {
                guard search.isShown, let field = anchor.textField(), let window = field.window
                else { return }
                if field.currentEditor() == nil || window.firstResponder !== field.currentEditor() {
                    window.makeFirstResponder(field)
                }
                field.currentEditor()?.selectAll(nil)
            }
        }
    }

    private func handleKey(_ press: KeyPress) -> KeyPress.Result {
        // Return commits an IME syllable: it must not move to a match.
        if (NSApp.keyWindow?.firstResponder as? NSTextView)?.hasMarkedText() == true { return .ignored }
        switch press.key {
        case .escape:
            search.close()
        case .return:
            guard press.phase == .down || press.phase == .repeat else { return .handled }
            if press.modifiers.contains(.shift) { search.previous() } else { search.next() }
        default:
            return .ignored
        }
        return .handled
    }
}

/// The floating bar's card surface (`Palette.surface`, opaque); the cards' own surface otherwise.
private struct OpaqueSurface: ViewModifier {
    let isOn: Bool

    func body(content: Content) -> some View {
        if isOn { content.environment(\.cardSurface, Palette.surface) } else { content }
    }
}

/// An empty AppKit view behind the search field, at its frame: finds the field's `NSTextField` (the editable one under
/// it in the window) for `GraphSearchBar.focusField`'s AppKit fallback. Clicks pass through it.
struct FieldAnchor: NSViewRepresentable {
    let box: Box

    @MainActor
    final class Box {
        weak var view: NSView?

        /// The editable text field under the anchor, nil before the anchor is in a window. Searched from the anchor's
        /// nearest ancestor outwards, up to the window's content, so this bar's field is found before another tab's at
        /// the same place; hidden views are skipped.
        func textField() -> NSTextField? {
            guard let view, let content = view.window?.contentView else { return nil }
            let frame = view.convert(view.bounds, to: nil)
            var searched: NSView = view
            while searched !== content, let ancestor = searched.superview {
                if let match = Self.field(in: ancestor, under: frame, skipping: searched) { return match }
                searched = ancestor
            }
            return nil
        }

        /// The field in `view`'s subtree, but not in `skipped` (already searched).
        private static func field(in view: NSView, under frame: NSRect, skipping skipped: NSView? = nil)
            -> NSTextField? {
            for subview in view.subviews where subview !== skipped && !subview.isHidden {
                if let field = subview as? NSTextField, field.isEditable,
                   field.convert(field.bounds, to: nil).intersects(frame) {
                    return field
                }
                if let match = field(in: subview, under: frame) { return match }
            }
            return nil
        }
    }

    private final class PassThroughView: NSView {
        override func hitTest(_ point: NSPoint) -> NSView? { nil }
    }

    func makeNSView(context: Context) -> NSView {
        let view = PassThroughView()
        box.view = view
        return view
    }

    func updateNSView(_ view: NSView, context: Context) {
        box.view = view
    }
}
