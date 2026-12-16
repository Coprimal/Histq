// A file's diff in panel2, in place of the graph (Esc or close returns to it): a controls card (Follow renames in a
// file history, Diff / Split / Full file / Edit, File History and Blame, Checkout This Version, Previous / Next Change,
// Ignore Whitespace, Wrap Lines, close), then each part in its own card: one card per side of the change (a WIP file's Unstaged and Staged
// changes, a commit's changes), or a card that says why there are no lines (binary, too large, no change). The first
// card's header is the file's row (its status, folder / name, +N −M). An image whose diff is binary shows its versions
// before and after the change instead of lines. The diff loads off the main actor; until then the card's body is a skeleton.
import HistqCore
import ImageIO
import SwiftUI
import UniformTypeIdentifiers

/// A file whose diff panel2 shows: a WIP file (its unstaged and staged changes), a file of a commit or a stash, or a
/// file of a compare.
struct FileTarget: Hashable, Sendable {
    enum Source: Hashable, Sendable {
        case wip
        /// A commit or a stash, by its hash.
        case commit(String)
        /// A file of a compare, read-only: `base` against `head` (nil for the working tree).
        case compare(base: String, head: String?)
    }

    let source: Source
    let file: FileChange

    var path: String { file.path }

    /// A raster image by its extension (SVG is text: it keeps its line diff). Its binary diff shows as images.
    var isImage: Bool {
        guard let type = UTType(filenameExtension: (path as NSString).pathExtension) else { return false }
        return type.conforms(to: .image) && !type.conforms(to: .svg)
    }
}

/// An image decoded off the main actor, with the size of its file.
struct DiffImage: @unchecked Sendable {
    /// Immutable, so safe to share across actors. At most `maxDecodedSide` pixels on its long side.
    let image: CGImage
    /// The image's own size in pixels, upright (what the label shows and the most a pane draws it at).
    let pixelWidth: Int
    let pixelHeight: Int
    let byteCount: Int

    /// The longest side decoded: a small file can declare a huge image (a decompression bomb), and no pane is wider.
    private static let maxDecodedSide = 4096
    /// The formats decoded (sniffed from the bytes, not the extension): common web and photo formats only, so a
    /// repo's file never reaches ImageIO's rarer parsers.
    private static let decodedTypes: [UTType] = [.png, .jpeg, .gif, .webP, .bmp, .tiff, .heic, .heif, .ico]

    /// Turned upright by its EXIF orientation (a phone photo). Nil for no data, another format, or data ImageIO cannot
    /// decode.
    nonisolated init?(data: Data?) {
        guard let data, let source = CGImageSourceCreateWithData(data as CFData, nil),
              let type = CGImageSourceGetType(source).flatMap({ UTType($0 as String) }),
              Self.decodedTypes.contains(where: { type.conforms(to: $0) }),
              let properties = CGImageSourceCopyPropertiesAtIndex(source, 0, nil) as? [CFString: Any],
              let width = properties[kCGImagePropertyPixelWidth] as? Int,
              let height = properties[kCGImagePropertyPixelHeight] as? Int, width > 0, height > 0,
              let image = CGImageSourceCreateThumbnailAtIndex(source, 0, [
                  kCGImageSourceCreateThumbnailFromImageAlways: true,
                  kCGImageSourceCreateThumbnailWithTransform: true,
                  kCGImageSourceThumbnailMaxPixelSize: min(max(width, height), Self.maxDecodedSide),
                  kCGImageSourceShouldCacheImmediately: true,
              ] as CFDictionary)
        else { return nil }
        self.image = image
        // The decoded image is upright: scale its sides back to the file's size (a rotated photo swaps them).
        let factor = Double(max(width, height)) / Double(max(image.width, image.height))
        pixelWidth = Int((Double(image.width) * factor).rounded())
        pixelHeight = Int((Double(image.height) * factor).rounded())
        byteCount = data.count
    }
}

/// One card of an image's diff: the image before and after the change on one side (nil where that side has no file,
/// such as an added or deleted image, or where it does not decode).
struct ImageDiffSide: Sendable, Identifiable {
    let side: DiffSide
    let before: DiffImage?
    let after: DiffImage?

    var id: DiffSide { side }
}

/// Hunks with git's context, the same hunks side by side (old left, new right), or the whole file with its changes
/// marked.
enum DiffMode: String, Hashable, Sendable, CaseIterable {
    case diff, split, full

    var title: String {
        switch self {
        case .diff: "Diff"
        case .split: "Split"
        case .full: "Full file"
        }
    }
}

/// A loaded file diff. `loadID` changes with every load, so the tables know a reload (after a stage) from a redraw.
struct FileDiffDetail: Sendable {
    enum Content: Sendable {
        /// One card per side with changes.
        case sections([DiffSection])
        /// An image's versions, one card per side with changes.
        case images([ImageDiffSide])
        case binary
        /// Over `RepoSession.fileSizeLimit`: the largest side's size in bytes.
        case tooLarge(Int)
        /// git printed no diff for the file (it has no change left).
        case unchanged
        /// A submodule's pointer change, one per side that has one (`SubmoduleChangeCard`).
        case submodule([SubmodulePointer])
    }

    var loadID: Int
    let content: Content
    /// Read with `git diff -w`: the hunks are read-only, and no diff means only whitespace changed.
    var ignoresWhitespace = false

    init(loadID: Int, content: Content) {
        self.loadID = loadID
        self.content = content
    }

    /// The sections with changes; a binary side makes the whole file binary.
    init(loadID: Int, sections: [DiffSection]) {
        self.loadID = loadID
        content = sections.isEmpty ? .unchanged : sections.contains(where: \.isBinary) ? .binary : .sections(sections)
    }

    var additions: Int? {
        if case .sections(let sections) = content { sections.reduce(0) { $0 + $1.additions } } else { nil }
    }

    var deletions: Int? {
        if case .sections(let sections) = content { sections.reduce(0) { $0 + $1.deletions } } else { nil }
    }
}

/// Panel2 while a file is open: the controls card, then the diff's cards (skeletons until loaded). The controls and the
/// first card's header (the file's own row, `DiffFileHeader`) are there at once, so they work while the diff loads.
struct DiffView: View {
    let session: RepoSession
    let target: FileTarget
    @Environment(WindowModel.self) private var model
    @AppStorage(PrefKey.diffIgnoreWhitespace.rawValue, store: Preferences.defaults) private var ignoresWhitespace = false
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    var body: some View {
        VStack(spacing: SectionCardMetrics.spacing) {
            DiffControlsCard(session: session, target: target)
            if session.diffSearch.isOpen {
                FindBar(search: session.diffSearch, floats: false)
                    .transition(reduceMotion ? .opacity
                        : .modifier(active: FindBarSlide(hidden: true), identity: FindBarSlide(hidden: false)))
                    // Over the cards: closing, they move up at once and covered it before it slid away.
                    .zIndex(1)
            }
            cards
        }
        // The bar slides down and the cards make room for it (the graph's bar: `Motion.sheet`).
        .animation(reduceMotion ? nil : Motion.sheet, value: session.diffSearch.isOpen)
        // One pref for every window: a switch in Settings or another window's diff reads this file again (a no-op
        // when the session already has the value).
        .onChange(of: ignoresWhitespace, initial: true) { _, new in session.setIgnoresWhitespace(new) }
        // New rows (a load, another mode): the open search reads them again.
        // Initial too: back from the Edit tab (which unmounts this view) after a save.
        .onChange(of: session.fileDiff.value?.loadID, initial: true) { session.diffSearch.contentDidChange() }
        .onChange(of: session.diffMode) { session.diffSearch.contentDidChange() }
    }

    private var cards: some View {
        Group {
            switch session.fileDiff {
            case .idle, .loading:
                DiffCard(header: DiffFileHeader(target: target, counts: .loading),
                         contentPadding: target.isImage || target.file.isSubmodule ? SettingsMetrics.cardPadding : 0) {
                    PlaceholderCard(
                        token: session.fileToken, detail: session.fileDetail,
                        isCurrent: { [model, session] in model.selectedSession === session && session.openFile != nil }
                    ) {
                        if target.file.isSubmodule {
                            SubmoduleChangeCard(session: session, path: target.path, pointer: nil,
                                                isWIP: target.source == .wip)
                        } else if target.isImage { ImageDiffPlaceholder() } else { DiffPlaceholder() }
                    }
                }
            case .loaded(let detail):
                DiffContent(session: session, target: target, detail: detail)
                    .onAppear { UITiming.content(session.fileDetail) }
                    // A cached diff replaces the one on screen without a placeholder in between.
                    .onChange(of: session.fileToken) { UITiming.content(session.fileDetail) }
            case .failed(let message):
                DiffCard(header: DiffFileHeader(target: target, counts: .none),
                         contentPadding: SettingsMetrics.cardPadding) {
                    FileNotice(systemImage: "exclamationmark.triangle", message: message)
                }
                .onAppear { UITiming.content("\(session.fileDetail) failed") }
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .top)
    }
}

/// The diff's find bar coming in: it slides down inside its own place, clipped to it, so it seems to come out from
/// under the controls card (a plain move showed it through the gaps between the controls' groups), and fades in.
private struct FindBarSlide: ViewModifier {
    let hidden: Bool

    func body(content: Content) -> some View {
        content
            .offset(y: hidden ? -(FindBar<DiffSearch>.height + 2 * 6) : 0)
            .opacity(hidden ? 0 : 1)
            .clipped()
    }
}

/// A card of the open file. The first one's header is the file's row (`DiffFileHeader`), at a titled `SectionCard`
/// header's insets and height; a later one (`header` nil) has its side's title and `accessory` instead. The body keeps
/// one place in the view tree either way, so a side that becomes the first card or stops being it (a quiet reload after
/// a stage or an unstage) keeps its line table and the table's scroll offset.
private struct DiffCard<Content: View, Accessory: View>: View {
    let header: DiffFileHeader?
    /// The card's title and icon when it has no `header`.
    let title: String?
    let systemImage: String?
    /// Around the body, below the header (0 for the line tables, which run to the card's edges).
    let contentPadding: CGFloat
    @ViewBuilder let content: () -> Content
    @ViewBuilder let accessory: () -> Accessory
    @Environment(\.cardExtraPadding) private var extraPadding
    @Environment(\.cardExtraVerticalPadding) private var extraVerticalPadding

    init(header: DiffFileHeader?, title: String? = nil, systemImage: String? = nil, contentPadding: CGFloat = 0,
         @ViewBuilder content: @escaping () -> Content, @ViewBuilder accessory: @escaping () -> Accessory) {
        self.header = header
        self.title = title
        self.systemImage = systemImage
        self.contentPadding = contentPadding
        self.content = content
        self.accessory = accessory
    }

    var body: some View {
        SectionCard(header == nil ? title : nil, systemImage: systemImage, contentPadding: 0) {
            if let header {
                header
            }
            VStack(alignment: .leading, spacing: 0) {
                content()
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            .padding(.horizontal, contentPadding == 0 ? 0 : contentPadding + extraPadding)
            .padding(.bottom, contentPadding == 0 ? 0 : contentPadding + extraVerticalPadding)
        } accessory: {
            accessory()
        }
    }
}

extension DiffCard where Accessory == EmptyView {
    init(header: DiffFileHeader?, title: String? = nil, systemImage: String? = nil, contentPadding: CGFloat = 0,
         @ViewBuilder content: @escaping () -> Content) {
        self.init(header: header, title: title, systemImage: systemImage, contentPadding: contentPadding,
                  content: content, accessory: { EmptyView() })
    }
}

/// The open file's row, the header of its first card: the status icon, "folder / name" (and the card's side, such as
/// Unstaged, when a second card follows), then the card's line counts (the mode switch is in the controls card). As
/// the row narrows, the folder truncates (the tooltip has the full path), then hides.
private struct DiffFileHeader: View {
    enum Counts {
        /// A skeleton until the diff is in.
        case loading
        case none
        case lines(additions: Int, deletions: Int)
    }

    let target: FileTarget
    /// The card's side, shown when the file has more than one card.
    var side: String?
    let counts: Counts
    @Environment(\.cardExtraPadding) private var extraPadding
    @Environment(\.cardExtraVerticalPadding) private var extraVerticalPadding

    /// The narrowest truncated folder; narrower, it hides.
    private static let folderMinWidth: CGFloat = 40

    var body: some View {
        HStack(spacing: 8) {
            title
            Spacer(minLength: 8)
            countsView
                .fixedSize()
        }
        .padding(.horizontal, SettingsMetrics.cardPadding + extraPadding)
        .frame(height: SectionCardMetrics.headerHeight)
        .padding(.top, extraVerticalPadding * 2 / 3)
    }

    private func folderText(_ folder: String) -> some View {
        // Every "/" gets one space on each side, as the one before the name.
        Text(folder.replacing("/", with: " / ") + " /")
            .foregroundStyle(.secondary)
            .lineLimit(1)
    }

    /// The status icon, "folder / name" in one font (the folder secondary, truncating from its head) and the side.
    private var title: some View {
        let file = target.file
        return HStack(spacing: 8) {
            Image(systemName: file.systemImage)
                .foregroundStyle(file.tint)
                .accessibilityHidden(true)
            HStack(spacing: 0) {
                if !file.folder.isEmpty {
                    // Whole, else truncated from its head while that still shows a few letters, else hidden: the
                    // name keeps its width.
                    ViewThatFits(in: .horizontal) {
                        folderText(file.folder)
                        folderText(file.folder)
                            .truncationMode(.head)
                            .frame(minWidth: Self.folderMinWidth, idealWidth: Self.folderMinWidth, alignment: .leading)
                        Color.clear
                            .frame(width: 0)
                    }
                }
                // A space, not stack spacing, after the folder's "/": the same gap as around its other "/".
                Text(file.folder.isEmpty ? file.name : " " + file.name)
                    .lineLimit(1)
                    .layoutPriority(1)
            }
            .help(file.originalPath.map { "\($0) → \(file.path)" } ?? file.path)
            .accessibilityElement(children: .ignore)
            // The status icon is hidden from VoiceOver and the status is not shown as text: the label says both.
            .accessibilityLabel(file.originalPath.map { "\(file.kindName): \($0) → \(file.path)" }
                                ?? "\(file.kindName): \(file.path)")
            .layoutPriority(1)
            if let side {
                Text(side)
                    .font(.settingsCaption)
                    .foregroundStyle(.secondary)
                    .lineLimit(1)
                    .fixedSize()
            }
        }
    }

    @ViewBuilder private var countsView: some View {
        switch counts {
        case .loading:
            SkeletonLine(width: 56, height: 11)
        case .none:
            EmptyView()
        case .lines(let additions, let deletions):
            HStack(spacing: 6) {
                Text("+\(additions)")
                    .foregroundStyle(Color(nsColor: Palette.diffAddedSign))
                Text("−\(deletions)")
                    .foregroundStyle(Color(nsColor: Palette.diffRemovedSign))
            }
            .font(.callout.monospacedDigit().weight(.medium))
            .accessibilityElement(children: .ignore)
            .accessibilityLabel("\(additions) added, \(deletions) removed")
        }
    }
}

/// The action panel above an open file (`DiffControlsCard`, the editor's controls card), the card beside the mode tabs'
/// own track (user 2026-11-22): a capsule as tall as the track, its `rowHeight` row of buttons centered in it. The
/// icon buttons (`iconSize`, a 28 pt hover circle) sit `(height - iconSize) / 2` from the ends, so the last one's circle
/// is concentric with the capsule's round end and keeps 4 pt clear of its edge (user 2026-11-23).
struct ActionPanelRow: ViewModifier {
    /// The panel's height: the mode tabs' compact track beside it (24 + 2 × `CapsuleTabs.fillInset`).
    static let height: CGFloat = 36
    /// The buttons' row.
    static let rowHeight: CGFloat = 26
    /// An icon button's frame and glyph size.
    static let iconSize: CGFloat = 18
    static let iconFont: CGFloat = 12
    /// False: the capsule hugs its buttons (the diff's History / Blame toggles) instead of filling the row.
    var fills = true

    func body(content: Content) -> some View {
        content
            .padding(.horizontal, (Self.height - Self.iconSize) / 2)
            .padding(.vertical, (Self.height - Self.rowHeight) / 2)
            .frame(maxWidth: fills ? .infinity : nil, alignment: .leading)
            .modifier(GlassCard(cornerRadius: Self.height / 2))
    }
}

/// The row above the open file's diff: the mode tabs in their own track (Diff / Split / Full file, and Edit for an
/// editable file; none for a submodule or an image's versions), the File History and Blame toggles in a capsule of
/// their own (a tracked file), Checkout This Version as an icon in its own round card (a commit's file), then at the
/// trailing end the action panel (`ActionPanelRow`, hugging its buttons) with Follow renames (while a file history
/// shows), Previous / Next Change, Ignore Whitespace and Wrap Lines, and close (Esc) in its own round card
/// (user 2026-11-24, 2026-11-25).
/// `target` nil (a file history with no diff open yet): Follow renames and close, at the same height.
struct DiffControlsCard: View {
    let session: RepoSession
    let target: FileTarget?
    @AppStorage(PrefKey.layoutPreset.rawValue, store: Preferences.defaults) private var storedPreset = "classic"
    @AppStorage(PrefKey.diffWrapLines.rawValue, store: Preferences.defaults) private var wrapLines = true

    /// Between the groups of buttons, and between the buttons of a group.
    private static let groupSpacing: CGFloat = 16
    private static let buttonSpacing: CGFloat = 12

    var body: some View {
        HStack(spacing: SectionCardMetrics.spacing) {
            if let target {
                if hasModes(target) {
                    FileModeTabs(session: session, target: target)
                        .fixedSize()
                }
                toolToggles(target)
                checkout(target)
            }
            Spacer(minLength: 0)
            HStack(spacing: Self.groupSpacing) {
                followRenames
                if target != nil {
                    viewControls
                }
            }
            .frame(height: ActionPanelRow.rowHeight)
            .modifier(ActionPanelRow(fills: false))
            closeButton
        }
    }

    /// An image's versions have no modes; an image type git diffs as text (XBM, EPS) keeps them.
    private func hasModes(_ target: FileTarget) -> Bool {
        !target.file.isSubmodule && (!target.isImage
            || session.fileDiff.value.map({ if case .sections = $0.content { true } else { false } }) == true)
    }

    /// The file history's "Follow renames" switch (reads the history again).
    @ViewBuilder private var followRenames: some View {
        if case .fileHistory(let path, let rev, let follow)? = session.historyTool {
            HStack(spacing: 8) {
                Toggle("Follow renames", isOn: Binding(
                    get: { follow },
                    set: { session.selectTool(.fileHistory(path: path, rev: rev, follow: $0)) }))
                    .toggleStyle(CompactSwitch())
                Text("Follow renames")
                    .foregroundStyle(.secondary)
                    .lineLimit(1)
                    .fixedSize()
            }
            .help("Also list the commits before the file was renamed (slower)")
        }
    }

    /// File History and Blame (a tracked file, not a submodule), toggles in their own capsule. History is on while the
    /// diff shows a file history's commit; switching it off closes the history and keeps the diff. Blame replaces the
    /// diff (its header's close comes back), so it is off here; disabled for a deleted file or an image.
    @ViewBuilder private func toolToggles(_ target: FileTarget) -> some View {
        let file = target.file
        if file.kind != .untracked, !file.isSubmodule {
            let rev = RepoSession.blameRev(of: target.source)
            let historyOn = session.historyTool != nil
            HStack(spacing: Self.buttonSpacing) {
                Self.iconButton("clock.arrow.circlepath", help: historyOn ? "Close File History" : "File History",
                                isOn: historyOn) {
                    if historyOn {
                        session.closeFileHistory()
                    } else {
                        session.selectTool(.fileHistory(path: file.path, rev: rev, follow: false))
                    }
                }
                Self.iconButton("person.text.rectangle", help: "Blame", isOn: false) {
                    session.selectTool(.blame(path: file.path, rev: rev))
                }
                .disabled(file.kind == .deleted || target.isImage)
            }
            .frame(height: ActionPanelRow.rowHeight)
            .modifier(ActionPanelRow(fills: false))
        }
    }

    /// Checkout This Version (a commit's file that the commit did not delete): an icon in its own round card, as close.
    @ViewBuilder private func checkout(_ target: FileTarget) -> some View {
        if case .commit = target.source, target.file.kind != .deleted {
            Self.roundButton("arrow.down.doc") { session.checkoutVersion(of: target) }
                .help("Checkout This Version: replace the file in the working tree with this commit's version")
                .accessibilityLabel("Checkout This Version")
        }
    }

    /// Find in File, Previous / Next Change (only with lines), then Ignore Whitespace and Wrap Lines.
    private var viewControls: some View {
        let hasLines = session.fileDiff.value.map { if case .sections = $0.content { true } else { false } } ?? false
        let finds = session.diffSearch.isOpen
        return HStack(spacing: Self.groupSpacing) {
            HStack(spacing: Self.buttonSpacing) {
                Self.iconButton("magnifyingglass", help: finds ? "Close Find in File"
                                    : ShortcutStore.shared.help("Find in File", .find),
                                isOn: finds) {
                    if finds { session.diffSearch.close() } else { session.diffSearch.open() }
                }
                Self.iconButton("arrow.up", help: "Previous Change") { session.jumpToChange(.previous) }
                Self.iconButton("arrow.down", help: "Next Change") { session.jumpToChange(.next) }
            }
            .disabled(!hasLines)
            HStack(spacing: Self.buttonSpacing) {
                Self.iconButton("paragraphsign",
                                help: session.ignoresWhitespace ? "Show Whitespace Changes"
                                    : "Ignore Whitespace Changes (the hunks can't be staged or reverted then)",
                                isOn: session.ignoresWhitespace) {
                    session.setIgnoresWhitespace(!session.ignoresWhitespace)
                }
                Self.iconButton("text.alignleft", help: wrapLines ? "Don't Wrap Lines" : "Wrap Lines",
                                isOn: wrapLines) {
                    wrapLines.toggle()
                }
            }
        }
    }

    /// An icon button in its own round card, as tall as the action panel; the hover circle is concentric with it.
    private static func roundButton(_ icon: String, _ action: @escaping () -> Void) -> some View {
        Button(action: action) {
            Image(systemName: icon)
                .font(.system(size: ActionPanelRow.iconFont, weight: .semibold))
                .foregroundStyle(.secondary)
                .frame(width: ActionPanelRow.iconSize, height: ActionPanelRow.iconSize)
        }
        .buttonStyle(RowIconButtonStyle())
        .padding((ActionPanelRow.height - ActionPanelRow.iconSize) / 2)
        .modifier(GlassCard(cornerRadius: ActionPanelRow.height / 2))
    }

    private var closeButton: some View {
        Self.roundButton("xmark") { session.closeFileAsking() }
        // While the find bar shows, Esc closes it first (its field's own Esc, the table's).
        .keyboardShortcut(target != nil && session.diffSearch.isOpen ? nil : .cancelAction)
        .help(closesPane ? "Close the diff (Esc)"
            : closesHistory ? "Close the File History (Esc)" : "Back to the \(backName) (Esc)")
        .accessibilityLabel(closesPane ? "Close the diff"
            : closesHistory ? "Close the file history" : "Back to the \(backName.lowercased())")
    }

    /// An icon button (a tool, a jump, a switch shown on with the selected fill and the accent color), the close
    /// button's look. The editor's controls card uses it for its Wrap Lines.
    static func iconButton(_ icon: String, help: String, isOn: Bool? = nil,
                            _ action: @escaping () -> Void) -> some View {
        Button(action: action) {
            IconImage(icon)
                .font(.system(size: ActionPanelRow.iconFont, weight: .semibold))
                .foregroundStyle(isOn == true ? Color.accentColor : .secondary)
                .frame(width: ActionPanelRow.iconSize, height: ActionPanelRow.iconSize)
        }
        .buttonStyle(RowIconButtonStyle(isOn: isOn == true))
        .help(help)
        .accessibilityLabel(help)
        .accessibilityAddTraits(isOn == true ? .isSelected : [])
    }

    /// Stacked, not opened from a tool: close (and Esc) hides the bottom pane under the graph, which stays in view.
    /// Columns: close empties column 4 beside the graph (a blame or reflog it was opened from stays over panel 2, a
    /// file history in panel 1).
    private var closesPane: Bool {
        switch LayoutPreset.resolved(storedPreset) {
        case .stacked: target != nil && session.returnTool == nil
        case .columns: target != nil
        case .classic, .focus: false
        }
    }

    /// Columns, a file history with no diff open (column 4's controls card): close ends the history; the graph is
    /// already in view.
    private var closesHistory: Bool {
        target == nil && LayoutPreset.resolved(storedPreset) == .columns
    }

    /// Where close (and Esc) returns: the tool the diff was opened from, else the graph (a file history closes with
    /// its diff).
    private var backName: String {
        switch session.returnTool {
        case .fileHistory?: "Graph"
        case .blame?: "Blame"
        case .reflog?: "Reflog"
        case nil: "Graph"
        }
    }
}

/// The loaded diff: a card per side (filling the panel together; the first one's header is the file's row), or a card
/// that says why there are no lines.
private struct DiffContent: View {
    let session: RepoSession
    let target: FileTarget
    let detail: FileDiffDetail
    @AppStorage(PrefKey.diffWrapLines.rawValue, store: Preferences.defaults) private var wrapLines = true

    var body: some View {
        switch detail.content {
        case .sections(let sections):
            // The cards with lines fill panel2 and share its height equally (each table scrolls); a side without
            // lines fits its text.
            VStack(spacing: SectionCardMetrics.spacing) {
                ForEach(sections) { section in
                    sectionCard(section, in: sections)
                }
                if sections.allSatisfy({ $0.rows(session.diffMode).isEmpty }) {
                    Spacer(minLength: 0)
                }
            }
        case .images(let sides):
            VStack(spacing: SectionCardMetrics.spacing) {
                ForEach(sides) { side in
                    ImageDiffCard(side: side, header: side.id == sides.first?.id
                        ? header(side: sides.count > 1 ? side.side.title : nil, counts: .none) : nil)
                }
            }
        case .binary:
            noticeCard(FileNotice(systemImage: "doc.zipper",
                                  message: "Histq does not show the contents of binary files."))
        case .tooLarge(let bytes):
            noticeCard(FileNotice(
                systemImage: "doc.badge.clock",
                message: "This file is \(ByteCountFormatter.string(fromByteCount: Int64(bytes), countStyle: .file)), "
                    + "over the \(ByteCountFormatter.string(fromByteCount: Int64(RepoSession.fileSizeLimit), countStyle: .file)) "
                    + "Histq shows at once."
            ) {
                Button("Load Anyway") { session.loadFileAnyway() }
                    .buttonStyle(RowTextButtonStyle(formRow: true))
            })
        case .unchanged where detail.ignoresWhitespace:
            noticeCard(FileNotice(systemImage: "paragraphsign", message: "Only whitespace changed in this file.") {
                Button("Show Whitespace Changes") { session.setIgnoresWhitespace(false) }
                    .buttonStyle(RowTextButtonStyle(formRow: true))
            })
        case .unchanged:
            noticeCard(FileNotice(systemImage: "checkmark.circle", message: "This file has no changes to show."))
        case .submodule(let pointers):
            // One card per side, sharing panel2's height as the sections do.
            VStack(spacing: SectionCardMetrics.spacing) {
                ForEach(pointers) { pointer in
                    let isFirst = pointer.id == pointers.first?.id
                    DiffCard(header: isFirst ? header(side: pointers.count > 1 ? pointer.side.title : nil,
                                                      counts: .none) : nil,
                             title: pointer.side.title, systemImage: pointer.side.systemImage,
                             contentPadding: SettingsMetrics.cardPadding) {
                        SubmoduleChangeCard(session: session, path: target.path, pointer: pointer,
                                            isWIP: target.source == .wip)
                    }
                }
            }
        }
    }

    private func header(side: String?, counts: DiffFileHeader.Counts) -> DiffFileHeader {
        DiffFileHeader(target: target, side: side, counts: counts)
    }

    private func noticeCard(_ notice: some View) -> some View {
        DiffCard(header: header(side: nil, counts: .none), contentPadding: SettingsMetrics.cardPadding) { notice }
    }

    /// The first side's card has the file's row as its header (naming the side when another card follows); the others
    /// keep their side's title, with the line counts as their accessory. One `DiffCard` for both, so the body keeps its
    /// table when the side moves to or from the first place.
    private func sectionCard(_ section: DiffSection, in sections: [DiffSection]) -> some View {
        let isFirst = section.id == sections.first?.id
        return DiffCard(
            header: isFirst ? header(side: sections.count > 1 ? section.side.title : nil,
                                     counts: .lines(additions: section.additions, deletions: section.deletions)) : nil,
            title: section.side.title, systemImage: section.side.systemImage
        ) {
            sectionBody(section, isFirst: isFirst)
        } accessory: {
            HStack(spacing: 6) {
                Text("+\(section.additions)")
                    .foregroundStyle(Color(nsColor: Palette.diffAddedSign))
                Text("−\(section.deletions)")
                    .foregroundStyle(Color(nsColor: Palette.diffRemovedSign))
            }
            .font(.settingsCaption.monospacedDigit())
            .accessibilityElement(children: .ignore)
            .accessibilityLabel("\(section.additions) added, \(section.deletions) removed")
        }
    }

    /// Gives `table` the keyboard once it is in a window and the table the key was pressed in has let go of it (that
    /// one goes away as the file moves), unless something else took it meanwhile.
    private static func refocus(_ table: NSView, triesLeft: Int) {
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.05) { [weak table] in
            guard let table else { return }
            let window = table.window
            let responder = window?.firstResponder
            if window == nil || (responder is DiffTableView && responder !== table) {
                if triesLeft > 0 { refocus(table, triesLeft: triesLeft - 1) }
                return
            }
            guard let window, responder === window || responder == nil else { return }
            window.makeFirstResponder(table)
        }
    }

    @ViewBuilder private func sectionBody(_ section: DiffSection, isFirst: Bool) -> some View {
        let rows = section.rows(session.diffMode)
        if rows.isEmpty {
            Text(modeOnlyText(section))
                .foregroundStyle(.secondary)
                .padding(.horizontal, 12)
                .padding(.bottom, 10)
        } else {
            DiffLineTable(
                section: section, mode: session.diffMode, loadID: detail.loadID, file: target.path,
                repo: session.url.lastPathComponent,
                reverts: session.revertsCommitHunks, readOnly: detail.ignoresWhitespace, wraps: wrapLines,
                jump: session.diffJump, isFirst: isFirst, search: session.diffSearch.tableSearch(for: section.side),
                onTable: { [session] table in
                    guard isFirst else { return }
                    session.diffTable = table
                    // After S / U from this table: the new side's table takes the keyboard once it is in the window
                    // (made before it is added, so wait for that a few run-loop turns).
                    guard session.diffTableRefocus, table.window?.firstResponder !== table else { return }
                    session.diffTableRefocus = false
                    Self.refocus(table, triesLeft: 20)
                },
                onApply: { [session] action, lines, file in session.apply(action, lines: lines, of: file) },
                onClose: { [session] in
                    // Esc in the table: the find bar first, then the file.
                    if session.diffSearch.isOpen { session.diffSearch.close() } else { session.closeFileAsking() }
                },
                onStageFile: { [session] unstage in unstage ? session.unstageOpenFile() : session.stageOpenFile() })
                .frame(maxHeight: .infinity)
        }
    }

    /// A side without lines: a mode change, or an empty file added or deleted.
    private func modeOnlyText(_ section: DiffSection) -> String {
        if let diff = section.diff, diff.isModeChange, let old = diff.oldMode, let new = diff.newMode {
            return "Mode changed from \(old) to \(new)."
        }
        return section.side == .file ? "Empty file." : "No line changes."
    }
}

/// One side of an image's diff: Before and After next to each other, or one above the other when that shows them
/// larger (a narrow, tall panel2), one pane when the file exists on one side only. Each image is scaled down to fit,
/// never up, over a checkerboard that shows transparency.
private struct ImageDiffCard: View {
    let side: ImageDiffSide
    /// The file's row, on the first side's card, in place of the side's title.
    let header: DiffFileHeader?

    private static let spacing: CGFloat = 12
    /// A pane's label row and the gap under it.
    private static let labelHeight: CGFloat = 24

    var body: some View {
        DiffCard(header: header, title: side.side.title, systemImage: side.side.systemImage,
                 contentPadding: SettingsMetrics.cardPadding) { panes }
    }

    private var panes: some View {
        GeometryReader { proxy in
            let layout = Self.stacks(side, in: proxy.size)
                ? AnyLayout(VStackLayout(spacing: Self.spacing))
                : AnyLayout(HStackLayout(alignment: .top, spacing: Self.spacing))
            layout {
                if let before = side.before {
                    ImagePane(title: "Before", tint: Color(nsColor: Palette.diffRemovedSign), image: before)
                }
                if let after = side.after {
                    ImagePane(title: side.side == .file ? "This version" : "After",
                              tint: side.side == .file ? nil : Color(nsColor: Palette.diffAddedSign), image: after)
                }
            }
        }
        .frame(maxHeight: .infinity)
    }

    /// Whether Before and After show larger one above the other than side by side in `size`: the smaller of their two
    /// scales decides. A single image never stacks.
    private static func stacks(_ side: ImageDiffSide, in size: CGSize) -> Bool {
        guard let before = side.before, let after = side.after else { return false }
        func scale(_ width: CGFloat, _ height: CGFloat) -> CGFloat {
            [before, after].map { image in
                min(1, max(0, width) / CGFloat(image.pixelWidth), max(0, height - labelHeight) / CGFloat(image.pixelHeight))
            }.min() ?? 0
        }
        let sideBySide = scale((size.width - spacing) / 2, size.height)
        let stacked = scale(size.width, (size.height - spacing) / 2)
        return stacked > sideBySide
    }
}

/// A label (Before or After, the pixel size and the file size) centered above the image.
private struct ImagePane: View {
    let title: String
    let tint: Color?
    let image: DiffImage

    var body: some View {
        let width = image.pixelWidth
        let height = image.pixelHeight
        VStack(spacing: 8) {
            HStack(spacing: 6) {
                Text(title)
                    .font(.settingsCaption.weight(.semibold))
                    .foregroundStyle(tint ?? .secondary)
                Text("\(width) × \(height) · "
                     + ByteCountFormatter.string(fromByteCount: Int64(image.byteCount), countStyle: .file))
                    .font(.settingsCaption.monospacedDigit())
                    .foregroundStyle(.secondary)
                    .lineLimit(1)
            }
            // One image pixel per point, as a browser shows it; smaller when the pane is.
            Image(decorative: image.image, scale: 1)
                .resizable()
                .aspectRatio(contentMode: .fit)
                .background(Checkerboard())
                .overlay { Rectangle().strokeBorder((tint ?? Color.secondary).opacity(0.6), lineWidth: 1) }
                .frame(maxWidth: CGFloat(width), maxHeight: CGFloat(height), alignment: .top)
                .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .top)
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .top)
        .accessibilityElement(children: .ignore)
        .accessibilityLabel("\(title): \(width) by \(height) pixels")
    }
}

/// Grey squares behind an image, so its transparent parts show.
private struct Checkerboard: View {
    var body: some View {
        Canvas { context, size in
            let cell: CGFloat = 8
            context.fill(Path(CGRect(origin: .zero, size: size)), with: .color(Color(white: 0.4)))
            var squares = Path()
            for row in 0 ..< Int((size.height / cell).rounded(.up)) {
                for column in stride(from: row % 2, to: Int((size.width / cell).rounded(.up)), by: 2) {
                    squares.addRect(CGRect(x: CGFloat(column) * cell, y: CGFloat(row) * cell, width: cell, height: cell))
                }
            }
            context.fill(squares, with: .color(Color(white: 0.55)))
        }
    }
}

/// A card with a message instead of lines (binary, too large, no change, a failed read), and an optional action. The
/// PR detail's Files changed tab uses it too.
struct DiffNoticeCard<Action: View>: View {
    let title: String
    let systemImage: String
    let message: String
    @ViewBuilder let action: () -> Action

    var body: some View {
        SectionCard(title, systemImage: systemImage) {
            VStack(alignment: .leading, spacing: 10) {
                Text(message)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
                    .textSelection(.enabled)
                action()
            }
            // Fills panel2 like the line cards, no empty space below.
            .frame(maxHeight: .infinity, alignment: .topLeading)
        }
    }
}

/// The body of the open file's card when it has no lines (binary, too large, no change, a failed read): the reason's
/// icon and message, and an optional action. The blame's card uses it too.
struct FileNotice<Action: View>: View {
    let systemImage: String
    let message: String
    @ViewBuilder let action: () -> Action

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            Label {
                Text(message)
                    .fixedSize(horizontal: false, vertical: true)
                    .textSelection(.enabled)
            } icon: {
                IconImage(systemImage)
            }
            .foregroundStyle(.secondary)
            action()
        }
        // Fills panel2 like the line cards, no empty space below.
        .frame(maxHeight: .infinity, alignment: .topLeading)
    }
}

extension FileNotice where Action == EmptyView {
    init(systemImage: String, message: String) {
        self.init(systemImage: systemImage, message: message) { EmptyView() }
    }
}

extension DiffNoticeCard where Action == EmptyView {
    init(title: String, systemImage: String, message: String) {
        self.init(title: title, systemImage: systemImage, message: message) { EmptyView() }
    }
}

/// The diff's skeleton, under the file's row: a hunk header bar and line rows (number gutters and text capsules).
struct DiffPlaceholder: View {
    private static let widths: [CGFloat] = [0.55, 0.7, 0.4, 0.62, 0.5, 0.75, 0.35, 0.6, 0.45, 0.66, 0.52, 0.3]
    @AppStorage(PrefKey.codeFontSize.rawValue, store: Preferences.defaults) private var fontSize = 12.0

    var body: some View {
        let metrics = DiffLayout.Metrics.of(fontSize)
        VStack(alignment: .leading, spacing: 0) {
            HStack(spacing: 8) {
                SkeletonLine(fraction: 0.35, height: 10)
                SkeletonLine(width: 72, height: 18)
            }
            .padding(.horizontal, 10)
            .frame(height: metrics.hunkHeight)
            ForEach(Self.widths.indices, id: \.self) { index in
                HStack(spacing: 10) {
                    SkeletonLine(width: 20, height: 9)
                    SkeletonLine(width: 20, height: 9)
                    SkeletonLine(fraction: Self.widths[index], height: 10)
                }
                .padding(.horizontal, 10)
                .frame(height: metrics.lineHeight)
            }
        }
        .padding(.bottom, 8)
        // The loaded cards fill panel2: so does their skeleton.
        .frame(maxHeight: .infinity, alignment: .top)
    }
}

/// An image diff's skeleton, under the file's row: two image boxes side by side.
private struct ImageDiffPlaceholder: View {
    var body: some View {
        HStack(alignment: .top, spacing: 12) {
            ForEach(0 ..< 2, id: \.self) { _ in
                VStack(alignment: .leading, spacing: 8) {
                    SkeletonLine(width: 120, height: 10)
                    RoundedRectangle(cornerRadius: 4)
                        .fill(Palette.skeletonFill)
                        .skeletonPulse()
                        .frame(maxWidth: .infinity, maxHeight: 240)
                }
            }
        }
        .frame(maxHeight: .infinity, alignment: .top)
    }
}
