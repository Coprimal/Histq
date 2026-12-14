// A file's blame in panel2, in place of the graph: one card whose header is the blame's row (a "Blame" badge,
// "folder / name", the revision or "Working Tree", wrap and close), then the file's lines in a table. Each line has a
// gutter (the short sha, message, author and date of the commit that last changed it, on the first line of each run of
// lines from that commit), its number and its text in syntax colors. A click on a gutter selects that commit in
// panel3 and keeps the blame open.
//
// The blame streams off the main actor (`RepoSession.selectTool`): the file's lines first, then git's groups in batches.
// The rows (with their tokens) are built off the main actor once from the lines, then the table only draws the rows on
// screen; until then the card holds skeleton rows. The gutters fill as the groups arrive (only rows whose gutter
// changed are made again).
import AppKit
import HistqCore
import SwiftUI

/// Panel2 while a file's blame is open: the card and its header at once, then the lines (skeletons until loaded).
struct BlameView: View {
    let session: RepoSession
    let path: String
    /// The blamed commit-ish; nil for the working tree.
    let rev: String?
    @Environment(WindowModel.self) private var model
    @Environment(\.cardExtraPadding) private var extraPadding
    @Environment(\.cardExtraVerticalPadding) private var extraVerticalPadding
    @AppStorage(PrefKey.dateFormat.rawValue, store: Preferences.defaults) private var dateFormat = "MM/dd/yy @ HH:mm"
    @AppStorage(PrefKey.blameWrapLines.rawValue, store: Preferences.defaults) private var wrapLines = false
    /// The rows of the last loaded blame, for the tool select (`toolToken`) they were built for.
    @State private var built: BlameRows?

    var body: some View {
        let map: BlameMap? = if case .loaded(.blame(let map)) = session.toolState { map } else { nil }
        // Set once the lines are in: their rows are built then, off the main actor, once (later batches only fill the
        // gutters).
        let readyToken = map == nil ? nil : session.toolToken
        SectionCard(nil, contentPadding: 0) {
            BlameHeader(session: session, path: path, rev: rev, wrapLines: $wrapLines)
            Group {
                if case .failed(let message) = session.toolState {
                    notice(FileNotice(systemImage: "exclamationmark.triangle", message: message))
                        .onAppear { UITiming.content("\(session.toolDetail) failed") }
                } else if case .loaded(.binary) = session.toolState {
                    notice(FileNotice(systemImage: "doc.zipper",
                                      message: "Histq does not show the contents of binary files."))
                        .onAppear { UITiming.content(session.toolDetail) }
                } else if case .loaded(.tooLarge(let bytes)) = session.toolState {
                    notice(FileNotice(
                        systemImage: "doc.badge.clock",
                        message: "This file is \(ByteCountFormatter.string(fromByteCount: Int64(bytes), countStyle: .file)), "
                            + "over the \(ByteCountFormatter.string(fromByteCount: Int64(RepoSession.fileSizeLimit), countStyle: .file)) "
                            + "Histq blames."
                    ))
                    .onAppear { UITiming.content(session.toolDetail) }
                } else if let built, let map, readyToken == built.token {
                    BlameLines(session: session, blame: built, map: map, dateFormat: dateFormat, wrapLines: wrapLines)
                        .onAppear { UITiming.content(session.toolDetail) }
                } else {
                    PlaceholderCard(
                        token: session.toolToken, detail: session.toolDetail,
                        isCurrent: { [model, session, path, rev] in
                            model.selectedSession === session && session.openTool == .blame(path: path, rev: rev)
                        }
                    ) {
                        BlamePlaceholder()
                    }
                }
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .top)
        }
        .task(id: readyToken) {
            guard let readyToken, let map else { return }
            let rows = await BlameRowBuilder.build(map.text, path: path, token: readyToken)
            guard !Task.isCancelled else { return }
            built = rows
        }
    }

    /// A notice in place of the lines, at the card's insets.
    private func notice(_ notice: some View) -> some View {
        notice
            .frame(maxWidth: .infinity, alignment: .leading)
            .padding(.horizontal, SettingsMetrics.cardPadding + extraPadding)
            .padding(.bottom, SettingsMetrics.cardPadding + extraVerticalPadding)
    }
}

/// The blame card's header, at the open file's row's insets and height (`DiffFileHeader`): the "Blame" badge,
/// "folder / name" (the folder secondary, truncating from its head), the blamed revision, the wrap switch and close
/// (Esc, back to the graph).
private struct BlameHeader: View {
    let session: RepoSession
    let path: String
    let rev: String?
    @Binding var wrapLines: Bool
    @Environment(\.cardExtraPadding) private var extraPadding
    @Environment(\.cardExtraVerticalPadding) private var extraVerticalPadding

    var body: some View {
        let name = (path as NSString).lastPathComponent
        let folder = (path as NSString).deletingLastPathComponent
        HStack(spacing: 12) {
            HStack(spacing: 8) {
                Text("Blame")
                    .font(.caption.weight(.semibold))
                    .foregroundStyle(Color.accentColor)
                    .padding(.horizontal, 7)
                    .padding(.vertical, 2)
                    .background(Capsule().fill(Color.accentColor.opacity(0.18)))
                    .fixedSize()
                HStack(spacing: 0) {
                    if !folder.isEmpty {
                        // Every "/" gets one space on each side, as the one before the name (`DiffFileHeader`).
                        Text(folder.replacing("/", with: " / ") + " /")
                            .foregroundStyle(.secondary)
                            .lineLimit(1)
                            .truncationMode(.head)
                    }
                    Text(folder.isEmpty ? name : " " + name)
                        .lineLimit(1)
                        .layoutPriority(1)
                }
                .help(path)
                .accessibilityElement(children: .ignore)
                .accessibilityLabel("Blame of \(path)")
            }
            Spacer(minLength: 0)
            Group {
                if let rev {
                    Text(GitOperations.isObjectID(rev) ? String(rev.prefix(7)) : rev)
                        .font(.callout.monospaced())
                        .help(rev)
                } else {
                    Text("Working Tree")
                }
            }
            .foregroundStyle(.secondary)
            .lineLimit(1)
            .truncationMode(.middle)
            Button {
                wrapLines.toggle()
            } label: {
                IconImage("lucide-wrap-text", size: 16)
                    .foregroundStyle(wrapLines ? AnyShapeStyle(Color.accentColor) : AnyShapeStyle(.secondary))
                    .frame(width: 22, height: 22)
            }
            .buttonStyle(RowIconButtonStyle())
            .help(wrapLines ? "Don't Wrap Lines" : "Wrap Lines")
            .accessibilityLabel("Wrap lines")
            .accessibilityValue(wrapLines ? "On" : "Off")
            // Closes the blame, and a diff opened from it (Columns shows both). Esc goes to that diff's close first.
            Button {
                session.closePanel2()
            } label: {
                Image(systemName: "xmark")
                    .font(.system(size: 14, weight: .semibold))
                    .foregroundStyle(.secondary)
                    .frame(width: 22, height: 22)
            }
            .buttonStyle(RowIconButtonStyle())
            .keyboardShortcut(session.openFile == nil ? .cancelAction : nil)
            .help("Close the Blame (Esc)")
            .accessibilityLabel("Close the blame")
        }
        .padding(.horizontal, SettingsMetrics.cardPadding + extraPadding)
        .frame(height: 40)
        .padding(.top, extraVerticalPadding * 2 / 3)
    }
}

/// The loaded lines: the table fills the card and scrolls.
private struct BlameLines: View {
    let session: RepoSession
    let blame: BlameRows
    /// Each line's commit so far.
    let map: BlameMap
    let dateFormat: String
    let wrapLines: Bool

    var body: some View {
        let selectedHash: String? = if case .commit(let hash) = session.selection { hash } else { nil }
        if blame.rows.isEmpty {
            Text("Empty file.")
                .foregroundStyle(.secondary)
                .padding(.horizontal, 12)
                .padding(.bottom, 10)
                .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
        } else {
            BlameTable(blame: blame, map: map, selectedHash: selectedHash, dateFormat: dateFormat, wrapLines: wrapLines,
                       repo: session.url.lastPathComponent,
                       onSelect: { [session] hash in session.selectKeepingTool(hash) },
                       onClose: { [session] in session.closeFile() },
                       onTable: { [session] table in session.blameTable = table })
                .frame(maxHeight: .infinity)
        }
    }
}

/// The blame's skeleton under its header: rows of gutter bars, a line number and a text bar.
private struct BlamePlaceholder: View {
    private static let widths: [CGFloat] = [0.55, 0.7, 0.4, 0.62, 0.5, 0.75, 0.35, 0.6, 0.45, 0.66, 0.52, 0.3]
    @AppStorage(PrefKey.codeFontSize.rawValue, store: Preferences.defaults) private var fontSize = 12.0

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            ForEach(Self.widths.indices, id: \.self) { index in
                HStack(spacing: 10) {
                    SkeletonLine(width: 44, height: 9)
                    SkeletonLine(width: 140, height: 9)
                    SkeletonLine(width: 60, height: 9)
                    SkeletonLine(width: 84, height: 9)
                    SkeletonLine(width: 20, height: 9)
                    SkeletonLine(fraction: Self.widths[index], height: 10)
                }
                .padding(.horizontal, 10)
                .frame(height: DiffLayout.Metrics.of(fontSize).lineHeight)
            }
        }
        .padding(.bottom, 8)
        // The loaded lines fill the card: so do their skeletons.
        .frame(maxHeight: .infinity, alignment: .top)
    }
}

// MARK: - Rows

/// One line of the blame, ready to draw (its commit comes from the `BlameMap`, at the same index).
struct BlameRow: Sendable {
    /// Its number in the blamed file.
    let line: Int
    let text: String
    let tokens: [SyntaxToken]
    /// Its width in characters as it draws (a tab counts as `DiffLayout.tabWidth`; a long line's visible part and its
    /// mark, `LongLine`): a line that fits needs no measuring to wrap.
    let columns: Int
}

/// A blame's rows, for the tool select `token` they were built for.
struct BlameRows: Sendable {
    let token: Int
    let rows: [BlameRow]
    /// The longest line in characters (a tab counts as `DiffLayout.tabWidth`), and the largest line number.
    let longest: Int
    let largestLine: Int
}

/// Builds a blame's rows, off the main actor.
enum BlameRowBuilder {
    /// The lines in file order, scanned with one state from the first, so a line inside a block comment is colored
    /// right.
    @concurrent
    static func build(_ lines: [String], path: String, token: Int) async -> BlameRows {
        let language = LanguageTable.language(forPath: path)
        var state = ScanState()
        var rows: [BlameRow] = []
        rows.reserveCapacity(lines.count)
        var longest = 0
        for (index, line) in lines.enumerated() {
            let text = DiffRowBuilder.display(line)
            let tokens = SyntaxScanner.scan(line: text, state: &state, language: language)
            let drawn = LongLine.measured(text)
            let tabs = drawn.utf16.count { $0 == 0x09 }
            let columns = drawn.utf16.count + tabs * (DiffLayout.tabWidth - 1)
            rows.append(BlameRow(line: index + 1, text: text, tokens: tokens, columns: columns))
            longest = max(longest, columns)
        }
        return BlameRows(token: token, rows: rows, longest: longest, largestLine: lines.count)
    }
}

// MARK: - Table

/// The blame's table. `blame.token` and `dateFormat` say which rows it shows, `map` their commits so far (a line not
/// blamed yet has an empty gutter); `selectedHash` marks the gutter of that commit's lines; `wrapLines` wraps long lines
/// at the card's width instead of scrolling sideways. A click on a committed line's gutter calls `onSelect` with its
/// commit; Esc calls `onClose`.
private struct BlameTable: NSViewRepresentable {
    let blame: BlameRows
    let map: BlameMap
    let selectedHash: String?
    let dateFormat: String
    let wrapLines: Bool
    /// The tab's repo folder name, for the `focus` timing line.
    let repo: String
    let onSelect: @MainActor (String) -> Void
    let onClose: @MainActor () -> Void
    /// Gets the table once made (the session's `blameTable`, the keyboard's target when the tab shows).
    var onTable: @MainActor (NSView) -> Void = { _ in }
    /// The code font size: a new one lays the rows out again at it.
    @AppStorage(PrefKey.codeFontSize.rawValue, store: Preferences.defaults) private(set) var fontSize = 12.0
    @Environment(\.tabIsShown) private var tabIsShown

    func makeCoordinator() -> BlameTableController { BlameTableController() }

    func makeNSView(context: Context) -> NSScrollView {
        let table = BlameTableView()
        table.repo = repo
        table.style = .plain
        table.backgroundColor = .clear
        table.gridStyleMask = []
        table.intercellSpacing = .zero
        table.usesAutomaticRowHeights = false
        table.rowHeight = DiffLayout.lineHeight
        table.allowsEmptySelection = true
        table.allowsColumnReordering = false
        table.allowsColumnResizing = false
        table.columnAutoresizingStyle = .noColumnAutoresizing
        table.focusRingType = .none
        table.headerView = nil
        let column = NSTableColumn(identifier: NSUserInterfaceItemIdentifier("line"))
        column.resizingMask = []
        table.addTableColumn(column)

        let scroll = NSScrollView()
        scroll.documentView = table
        scroll.drawsBackground = false
        scroll.borderType = .noBorder
        scroll.hasVerticalScroller = true
        // Unless lines wrap, a long line scrolls sideways.
        scroll.hasHorizontalScroller = true
        scroll.autohidesScrollers = true
        scroll.isHidden = !tabIsShown

        context.coordinator.attach(table)
        onTable(table)
        return scroll
    }

    func updateNSView(_ scroll: NSScrollView, context: Context) {
        // The tab showing again moves the keyboard itself (`WindowModel.focusShownTab`).
        if scroll.isHidden == tabIsShown { scroll.isHidden = !tabIsShown }
        context.coordinator.update(self)
    }
}

/// Column positions of the blame's rows: the gutter (sha, message, author, date), the line number, then the text. The
/// content width fits the longest line, so the table scrolls sideways unless lines wrap.
private struct BlameLayout {
    /// The gutter's fonts keep their size whatever the code font size.
    @MainActor static let shaFont = NSFont.monospacedSystemFont(ofSize: 11, weight: .regular)
    @MainActor static let authorFont = NSFont.systemFont(ofSize: 11)
    @MainActor static let dateFont = NSFont.monospacedDigitSystemFont(ofSize: 11, weight: .regular)
    static let padding: CGFloat = 8
    static let messageWidth: CGFloat = 170
    static let authorWidth: CGFloat = 72
    /// Right of a wrapped line's text.
    static let trailingPadding: CGFloat = 12

    let shaWidth: CGFloat
    let dateWidth: CGFloat
    let numberWidth: CGFloat
    let contentWidth: CGFloat

    var messageX: CGFloat { Self.padding + shaWidth + Self.padding }
    var authorX: CGFloat { messageX + Self.messageWidth + Self.padding }
    var dateX: CGFloat { authorX + Self.authorWidth + Self.padding }
    var gutterWidth: CGFloat { dateX + dateWidth + Self.padding }
    var textX: CGFloat { gutterWidth + numberWidth + Self.padding }

    /// The text's width when lines wrap in a column `column` wide (a few characters at least).
    @MainActor func wrapWidth(column: CGFloat) -> CGFloat {
        max(DiffLayout.charWidth * 8, column - textX - Self.trailingPadding)
    }

    @MainActor init(blame: BlameRows, formatter: DateFormatter) {
        shaWidth = ("0000000" as NSString).size(withAttributes: [.font: Self.shaFont]).width
        // The widest date of the format: month names and unpadded fields change its width.
        let calendar = Calendar(identifier: .gregorian)
        dateWidth = (1...12).compactMap { calendar.date(from: DateComponents(year: 2028, month: $0, day: 28, hour: 22)) }
            .map { (formatter.string(from: $0) as NSString).size(withAttributes: [.font: Self.dateFont]).width }
            .max()?.rounded(.up) ?? 0
        let digits = max(3, String(blame.largestLine).count)
        numberWidth = CGFloat(digits) * DiffLayout.charWidth + 14
        contentWidth = Self.padding + shaWidth + Self.padding + Self.messageWidth + Self.padding + Self.authorWidth
            + Self.padding + dateWidth + Self.padding + numberWidth + Self.padding
            + CGFloat(blame.longest) * DiffLayout.charWidth + 24
    }

    init() {
        shaWidth = 0
        dateWidth = 0
        numberWidth = 40
        contentWidth = 0
    }
}

/// The blame table: its one column is as wide as the longest line or the card, whichever is wider (as wide as the card
/// when lines wrap). Esc asks to go back; a click on a gutter selects its commit (no row selection).
private final class BlameTableView: NSTableView {
    var contentWidth: CGFloat = 0 {
        didSet { if contentWidth != oldValue { tile() } }
    }
    /// Lines wrap at the card's width: a new width measures the rows' heights again.
    var wrapLines = false {
        didSet { if wrapLines != oldValue { tile() } }
    }
    /// The column width the rows' heights were last measured at, while lines wrap.
    private var measuredWidth: CGFloat = 0
    var gutterWidth: CGFloat = 0 {
        didSet { if gutterWidth != oldValue { window?.invalidateCursorRects(for: self) } }
    }
    weak var controller: BlameTableController?
    /// Takes the keyboard once, when it first shows, so Esc works without a click (`DiffTableView`'s way).
    private var tookFocus = false
    /// The tab's repo folder name, for the `focus` timing line.
    var repo = ""

    override func viewDidMoveToWindow() {
        super.viewDidMoveToWindow()
        // In a hidden tab it waits until the tab shows (`WindowModel.focusShownTab`).
        guard let window, !tookFocus, !isHiddenOrHasHiddenAncestor else { return }
        tookFocus = true
        if window.makeFirstResponder(self) { UITiming.focus(repo, "blame") }
    }

    /// A new card width fits the column again (and measures wrapped rows again): the table is not told otherwise.
    override func viewDidMoveToSuperview() {
        super.viewDidMoveToSuperview()
        NotificationCenter.default.removeObserver(self, name: NSView.frameDidChangeNotification, object: nil)
        guard let clip = superview as? NSClipView else { return }
        clip.postsFrameChangedNotifications = true
        NotificationCenter.default.addObserver(self, selector: #selector(clipResized),
                                               name: NSView.frameDidChangeNotification, object: clip)
    }

    @objc private func clipResized(_ note: Notification) { tile() }

    override func tile() {
        super.tile()
        guard let clip = enclosingScrollView?.contentView, let column = tableColumns.first else { return }
        let width = wrapLines ? clip.bounds.width : max(contentWidth, clip.bounds.width)
        if abs(column.width - width) > 0.5 { column.width = width }
        if wrapLines, abs(measuredWidth - width) > 0.5, numberOfRows > 0 {
            measuredWidth = width
            noteHeightOfRows(withIndexesChanged: IndexSet(integersIn: 0..<numberOfRows))
        }
    }

    override func resetCursorRects() {
        super.resetCursorRects()
        addCursorRect(NSRect(x: 0, y: 0, width: gutterWidth, height: bounds.height), cursor: .pointingHand)
    }

    override func mouseDown(with event: NSEvent) {
        let point = convert(event.locationInWindow, from: nil)
        if point.x < gutterWidth {
            controller?.clickGutter(row: row(at: point))
        } else {
            super.mouseDown(with: event)
        }
    }

    override func keyDown(with event: NSEvent) {
        // Escape: back to the graph.
        if event.keyCode == 53 {
            controller?.close()
        } else {
            super.keyDown(with: event)
        }
    }
}

/// The table's data source and delegate: it keeps the rows it shows and reloads only when they or the marked commit
/// change; more lines blamed make again only the rows with a view whose gutter changed.
@MainActor
private final class BlameTableController: NSObject, NSTableViewDataSource, NSTableViewDelegate {
    private weak var table: BlameTableView?
    private var view: BlameTable?
    private var blame: BlameRows?
    private var map: BlameMap?
    private var layout = BlameLayout()
    private let formatter = DateFormatter()

    private struct Shown: Equatable {
        let token: Int
        /// The lines blamed so far (`BlameMap.blamed`).
        let blamed: Int
        let dateFormat: String
        let selectedHash: String?
        let wrapLines: Bool
        let fontSize: Double
    }

    private var shown: Shown?

    private static let lineID = NSUserInterfaceItemIdentifier("blameLine")

    override init() {
        formatter.locale = Locale(identifier: Locale.current.identifier)
        super.init()
    }

    func attach(_ table: BlameTableView) {
        self.table = table
        table.controller = self
        table.dataSource = self
        table.delegate = self
        #if DEBUG
        NotificationCenter.default.addObserver(
            self, selector: #selector(walkStep(_:)), name: UIWalkStep.requested, object: nil)
        #endif
    }

    func update(_ view: BlameTable) {
        self.view = view
        guard let table else { return }
        let key = Shown(token: view.blame.token, blamed: view.map.blamed, dateFormat: view.dateFormat,
                        selectedHash: view.selectedHash, wrapLines: view.wrapLines, fontSize: view.fontSize)
        DiffLayout.use(view.fontSize)
        guard key != shown else { return }
        let before = map
        map = view.map
        // Only more lines blamed (a batch of the stream): the rows with a view (on screen or kept for scrolling) whose
        // gutter changed are made again (their commit, or the one above, which decides the run's first line); heights
        // stay.
        if let shown, let before,
           Shown(token: shown.token, blamed: key.blamed, dateFormat: shown.dateFormat, selectedHash: shown.selectedHash,
                 wrapLines: shown.wrapLines, fontSize: shown.fontSize) == key
        {
            self.shown = key
            let owners = view.map.owners
            var changed = IndexSet()
            table.enumerateAvailableRowViews { _, row in
                guard owners.indices.contains(row), before.owners.indices.contains(row) else { return }
                if owners[row] != before.owners[row] || (row > 0 && owners[row - 1] != before.owners[row - 1]) {
                    changed.insert(row)
                }
            }
            if !changed.isEmpty { table.reloadData(forRowIndexes: changed, columnIndexes: [0]) }
            return
        }
        if shown?.token != key.token || shown?.dateFormat != key.dateFormat || shown?.fontSize != key.fontSize {
            table.rowHeight = DiffLayout.lineHeight
            blame = view.blame
            formatter.dateFormat = view.dateFormat
            layout = BlameLayout(blame: view.blame, formatter: formatter)
            table.contentWidth = layout.contentWidth
            table.gutterWidth = layout.gutterWidth
        }
        shown = key
        table.wrapLines = view.wrapLines
        // Only the rows on screen are made again, the scroll offset stays.
        table.reloadData()
    }

    func close() {
        view?.onClose()
    }

    /// A committed line's gutter selects its commit; a "Not Committed Yet" line's, or one not blamed yet, does nothing.
    func clickGutter(row: Int) {
        guard let commit = commit(at: row) else { return }
        if commit.isCommitted { view?.onSelect(commit.hash) }
    }

    /// Row `row`'s commit; nil until blamed.
    private func commit(at row: Int) -> BlameMap.Commit? {
        guard let map, map.owners.indices.contains(row) else { return nil }
        return map.commit(at: row)
    }

    #if DEBUG
    /// DEBUG `-HistqUIWalk blame-gutter` for this table's tab (its session's `blameTable`): the gutter click on row
    /// `<arg>` + index − 1 (0-based).
    @objc private func walkStep(_ note: Notification) {
        guard let request = UIWalkStep.request(note), request.step == .blameGutter, let table,
              (note.object as? RepoSession)?.blameTable === table
        else { return }
        let row = (request.arg.flatMap { Int($0) } ?? 0) + request.index - 1
        clickGutter(row: row)
        request.step.done(request.index, "row=\(row) commit=\(commit(at: row)?.hash.prefix(7) ?? "-")")
    }
    #endif

    // MARK: Data

    func numberOfRows(in tableView: NSTableView) -> Int { blame?.rows.count ?? 0 }

    func tableView(_ tableView: NSTableView, viewFor tableColumn: NSTableColumn?, row: Int) -> NSView? {
        guard let blame, blame.rows.indices.contains(row) else { return nil }
        let data = blame.rows[row]
        let commit = commit(at: row)
        // The first line of a run from one commit (as `BlameReader.read` groups them): the gutter shows it there.
        let isFirst = commit != nil && (row == 0 || map?.owners[row - 1] != map?.owners[row])
        let cell = tableView.makeView(withIdentifier: Self.lineID, owner: nil) as? BlameLineCellView ?? {
            let cell = BlameLineCellView()
            cell.identifier = Self.lineID
            return cell
        }()
        cell.row = data
        cell.commit = commit
        cell.isFirst = isFirst
        cell.date = if isFirst, let commit, commit.isCommitted { formatter.string(from: commit.authorDate) } else { "" }
        cell.isSeparated = isFirst && row > 0
        cell.isMarked = commit?.isCommitted == true && commit?.hash == shown?.selectedHash
        cell.layout = layout
        cell.wrapLines = shown?.wrapLines ?? false
        cell.toolTip = commit.map { commit in
            commit.isCommitted
                ? "\(commit.hash.prefix(7)) \(commit.summary)\n\(commit.authorName), \(formatter.string(from: commit.authorDate))"
                : "Not Committed Yet"
        }
        cell.needsDisplay = true
        return cell
    }

    /// One line's height, or as many as the line takes wrapped at the column's width; a line that fits is not
    /// measured.
    func tableView(_ tableView: NSTableView, heightOfRow row: Int) -> CGFloat {
        guard shown?.wrapLines == true, let blame, blame.rows.indices.contains(row),
              let width = tableView.tableColumns.first?.width else { return DiffLayout.lineHeight }
        let data = blame.rows[row]
        let textWidth = layout.wrapWidth(column: width)
        if CGFloat(data.columns) * DiffLayout.charWidth <= textWidth { return DiffLayout.lineHeight }
        // The text as it draws: a long line's visible part and its mark.
        let size = LongLine.attributed(data.text, tokens: [], attributes: BlameLineCellView.Style.current.wrappedText)
            .text.boundingRect(with: NSSize(width: textWidth, height: .greatestFiniteMagnitude),
                          options: [.usesLineFragmentOrigin])
        return max(DiffLayout.lineHeight, size.height.rounded(.up))
    }

    /// No row selection: a click either selects a commit (gutter) or does nothing.
    func tableView(_ tableView: NSTableView, selectionIndexesForProposedSelection proposed: IndexSet) -> IndexSet {
        IndexSet()
    }
}

/// A line: its gutter (the commit on the first line of its run, a tinted band for lines not committed yet, a mark for
/// the selected commit's lines; empty until blamed), its number, then its text in syntax colors.
private final class BlameLineCellView: NSView {
    var row: BlameRow? {
        didSet { setAccessibilityLabel(row?.text) }
    }
    /// Nil until the line is blamed.
    var commit: BlameMap.Commit?
    /// The first line of its commit's run: the gutter shows the commit here.
    var isFirst = false
    /// The commit's date, on the first line of a committed run; empty otherwise.
    var date = ""
    /// The first line of a run after another: a hairline above it.
    var isSeparated = false
    /// A line of the selected commit.
    var isMarked = false
    var layout = BlameLayout()
    /// The text wraps at the cell's width.
    var wrapLines = false

    override var isFlipped: Bool { true }
    override var isOpaque: Bool { false }

    override init(frame: NSRect) {
        super.init(frame: frame)
        setAccessibilityElement(true)
        setAccessibilityRole(.staticText)
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { fatalError("init(coder:) is not used") }

    /// The code's attributes at one code font size (the gutter's do not change with it).
    @MainActor
    struct Style {
        let text: [NSAttributedString.Key: Any]
        /// A wrapped line's text: each line `DiffLayout.lineHeight` tall, the glyphs centered in it as an unwrapped
        /// line's (`BlameTableController` measures the rows' heights with it too).
        let wrappedText: [NSAttributedString.Key: Any]
        let number: [NSAttributedString.Key: Any]

        private static var styles: [CGFloat: Style] = [:]

        /// The attributes at the current code font size, made once per size.
        static var current: Style {
            let metrics = DiffLayout.metrics
            if let style = styles[metrics.size] { return style }
            let paragraph = NSMutableParagraphStyle()
            paragraph.tabStops = []
            paragraph.defaultTabInterval = CGFloat(DiffLayout.tabWidth) * metrics.charWidth
            paragraph.lineBreakMode = .byClipping
            let wrapped = NSMutableParagraphStyle()
            wrapped.tabStops = []
            wrapped.defaultTabInterval = CGFloat(DiffLayout.tabWidth) * metrics.charWidth
            wrapped.lineBreakMode = .byWordWrapping
            wrapped.minimumLineHeight = metrics.lineHeight
            wrapped.maximumLineHeight = metrics.lineHeight
            let natural = NSLayoutManager().defaultLineHeight(for: metrics.font)
            let numberParagraph = NSMutableParagraphStyle()
            numberParagraph.alignment = .right
            let style = Style(
                text: [.font: metrics.font, .foregroundColor: Palette.diffText, .paragraphStyle: paragraph],
                wrappedText: [.font: metrics.font, .foregroundColor: Palette.diffText, .paragraphStyle: wrapped,
                              .baselineOffset: (metrics.lineHeight - natural) / 2],
                number: [.font: metrics.numberFont, .foregroundColor: Palette.diffLineNumber,
                         .paragraphStyle: numberParagraph])
            styles[metrics.size] = style
            return style
        }

        static let sha: [NSAttributedString.Key: Any] = [
            .font: BlameLayout.shaFont, .foregroundColor: Palette.diffLineNumber,
        ]
        static let message: [NSAttributedString.Key: Any] = {
            let style = NSMutableParagraphStyle()
            style.lineBreakMode = .byTruncatingTail
            return [.font: BlameLayout.authorFont, .foregroundColor: NSColor.labelColor, .paragraphStyle: style]
        }()
        static let author: [NSAttributedString.Key: Any] = {
            let style = NSMutableParagraphStyle()
            style.lineBreakMode = .byTruncatingTail
            return [.font: BlameLayout.authorFont, .foregroundColor: NSColor.secondaryLabelColor,
                    .paragraphStyle: style]
        }()
        static let date: [NSAttributedString.Key: Any] = [
            .font: BlameLayout.dateFont, .foregroundColor: Palette.diffLineNumber,
        ]
        static let notCommitted: [NSAttributedString.Key: Any] = [
            .font: BlameLayout.authorFont, .foregroundColor: Palette.conflictA,
        ]
        static let separator = NSColor.white.withAlphaComponent(0.08)
    }

    override func draw(_ dirtyRect: NSRect) {
        guard let row else { return }
        let height = bounds.height
        // The gutter and the number sit on the first line of a wrapped row.
        let lineHeight = DiffLayout.lineHeight
        let gutter = NSRect(x: 0, y: 0, width: layout.gutterWidth, height: height)
        if commit?.isCommitted == false {
            Palette.conflictAFill.setFill()
            gutter.fill(using: .sourceOver)
        } else if isMarked {
            Palette.graphSelection.setFill()
            gutter.fill(using: .sourceOver)
        }
        if isSeparated {
            Style.separator.setFill()
            NSRect(x: 0, y: 0, width: bounds.width, height: 1).fill(using: .sourceOver)
        }
        let style = Style.current
        // The gutter's text and the number, each centered on the first line.
        let smallY = (lineHeight - BlameLayout.dateFont.boundingRectForFont.height) / 2
        if isFirst, let commit {
            if commit.isCommitted {
                NSString(string: String(commit.hash.prefix(7)))
                    .draw(at: NSPoint(x: BlameLayout.padding, y: smallY), withAttributes: Style.sha)
                // Truncated with "…": the row's tooltip has the whole message.
                NSString(string: commit.summary).draw(
                    in: NSRect(x: layout.messageX, y: smallY, width: BlameLayout.messageWidth, height: lineHeight),
                    withAttributes: Style.message)
                NSString(string: commit.authorName).draw(
                    in: NSRect(x: layout.authorX, y: smallY, width: BlameLayout.authorWidth, height: lineHeight),
                    withAttributes: Style.author)
                NSString(string: date).draw(
                    in: NSRect(x: layout.dateX, y: smallY, width: layout.dateWidth, height: lineHeight),
                    withAttributes: Style.date)
            } else {
                NSString(string: "Not Committed Yet")
                    .draw(at: NSPoint(x: BlameLayout.padding, y: smallY), withAttributes: Style.notCommitted)
            }
        }
        NSString(string: "\(row.line)").draw(
            in: NSRect(x: layout.gutterWidth, y: (lineHeight - DiffLayout.numberFont.boundingRectForFont.height) / 2,
                       width: layout.numberWidth - 8, height: lineHeight),
            withAttributes: style.number)

        #if DEBUG || HISTQ_PERF
        let drawStart = DispatchTime.now().uptimeNanoseconds
        #endif
        // A long line: its visible part, then the "line truncated" mark.
        let text = LongLine.attributed(row.text, tokens: row.tokens,
                                       attributes: wrapLines ? style.wrappedText : style.text).text
        if wrapLines {
            text.draw(with: NSRect(x: layout.textX, y: 0, width: layout.wrapWidth(column: bounds.width), height: height),
                      options: [.usesLineFragmentOrigin])
        } else {
            let textY = (lineHeight - (DiffLayout.font.ascender - DiffLayout.font.descender)) / 2
            text.draw(at: NSPoint(x: layout.textX, y: textY))
        }
        #if DEBUG || HISTQ_PERF
        UITiming.rowDraw("blame", since: drawStart, length: row.text.utf16.count)
        #endif
    }
}
