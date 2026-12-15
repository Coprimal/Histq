// A repo tab's sidebar (panel 1): tabs Branches (Local, Remote, Worktrees, Submodules and Stashes cards, ahead/behind counts), Tags, and
// Pull requests & Issues (`PullRequestSections`: the GitHub lists, or the Connect card). Each section is its own collapsible card. A click
// selects a row at once and the graph jumps to its commit; a double-click checks it out (the single click never waits
// for it); a right-click opens the same menu as its badge in the graph. A branch the graph hides is dimmed, with an eye
// that shows it again; a pinned or soloed one has a pin or a scope. Branch and tag names with "/" show as a tree: a
// collapsible `backup` folder row with `backup/one` nested under it. The Local and Remote cards' header menus hide stale
// branches or show all. The Remote card's header menu also adds a remote and renames, removes, re-points or mirrors one. The Worktrees card lists the repo's worktrees (branch or HEAD, a pencil
// when one has uncommitted changes); a double-click opens another one in a tab, its header menu adds or prunes. The
// Submodules card, only in a repo that has some, lists them with their state; its header menu updates or syncs them.
import HistqCore
import SwiftUI

/// A sidebar tab. The raw value is its `-HistqSelect sidebar:<value>` name and its timing detail.
enum SidebarTab: String, CaseIterable, Hashable, Sendable {
    case branches, tags, prs

    /// `-HistqSelect sidebar:<value>`: the raw value, or `pullRequests` / `pr` for `prs`.
    init?(selectValue: String) {
        switch selectValue.lowercased() {
        case "pullrequests", "pull-requests", "pr", "issues": self = .prs
        default: self.init(rawValue: selectValue.lowercased())
        }
    }

    var title: String {
        switch self {
        case .branches: "Branches"
        case .tags: "Tags"
        case .prs: "Pull requests & Issues"
        }
    }

    /// The picker's label, beside the icon.
    var shortTitle: String {
        switch self {
        case .branches: "Branches"
        case .tags: "Tags"
        case .prs: "PRs"
        }
    }

    /// `title` in the connected host's words ("Merge requests & Issues" on GitLab).
    func title(_ kind: HostingKind) -> String {
        self == .prs ? "\(kind.pullRequestsNoun) & Issues" : title
    }

    /// `shortTitle` in the connected host's words ("MRs" on GitLab).
    func shortTitle(_ kind: HostingKind) -> String {
        self == .prs ? "\(kind.shortNoun)s" : shortTitle
    }

    var systemImage: String {
        switch self {
        case .branches: "lucide-git-branch"
        case .tags: "tag"
        case .prs: "lucide-git-pull-request-arrow"
        }
    }
}

/// A selectable sidebar row, by its short name (`main`, `origin/main`, `v1.0`).
enum SidebarItem: Hashable, Sendable {
    case local(String)
    case remote(String)
    case tag(String)

    /// The `select` line of the timing log: `branch main`, `branch origin/main`, `tag v1.0`.
    var timingDetail: String {
        switch self {
        case .local(let name), .remote(let name): "branch \(name)"
        case .tag(let name): "tag \(name)"
        }
    }

    /// The full ref name, a tag's too (`refName` is a branch's only): `refs/heads/main`, `refs/remotes/origin/main`,
    /// `refs/tags/v1.0`.
    var fullRefName: String {
        switch self {
        case .local(let name): "refs/heads/\(name)"
        case .remote(let name): "refs/remotes/\(name)"
        case .tag(let name): "refs/tags/\(name)"
        }
    }
}

/// Sizes of the sidebar (the PRs tab's rows use them too).
enum SidebarMetrics {
    /// Between two section cards, and above the first one.
    static let cardSpacing = SectionCardMetrics.spacing
    /// Inside a section card, around its rows.
    static let cardPadding: CGFloat = 6
    /// Between two rows' capsules: tighter than Settings', the lists are long.
    static let rowSpacing: CGFloat = 2
    /// A row's icon from its capsule's leading edge. The card header's icon starts after its padding (10), the chevron
    /// (12) and a gap (6), 28 pt into the card; a row starts at the card padding (6) plus this, so the rows' icons
    /// line up with the section's own icon.
    static let rowLeading: CGFloat = 28 - cardPadding
    /// Of `rowLeading`, the part inside a selectable row's capsule, before its icon: the rest (and a nested row's
    /// indent) lies outside, so the hover and selection capsules start where the row is indented, not at the card's
    /// edge.
    static let capsuleLeading: CGFloat = 10
    /// The "…" menu buttons in the section headers: their label's square, so the hover circle (5 pt around it) is
    /// 24 pt, as big as the tab row's New Tab and tab list buttons (`TabStripMetrics.buttonHeight`).
    static let menuIconSide: CGFloat = TabStripMetrics.buttonHeight - 10
    /// A row's icon slot (glyphs leading-aligned in it, under the section's icon) and the gap from it to the name:
    /// tight, so the name sits close to a narrow branch glyph (user, 2026-11-13).
    static let iconSlot: CGFloat = 20
    static let iconGap: CGFloat = 4
    /// The extra indent of a remote's branches under the remote's row: one step.
    static let nestedIndent: CGFloat = 16
    /// The section and row icons: Local is this Mac, Remote the cloud, each branch a branch.
    static let localImage = "lucide-laptop-minimal"
    static let remoteImage = "cloud"
    /// The checked-out branch and the current worktree: a filled check in place of their own glyph.
    static let currentImage = "checkmark.circle.fill"
    static let branchImage = "lucide-git-branch"
    /// The Worktrees card and each worktree's row: a folder with a branch.
    static let worktreeImage = "lucide-folder-git-2"
    /// A graph badge's local branch checked out in a linked worktree (not the main one): the worktree mark (the git
    /// mark of `worktreeImage`, as on a linked worktree's tab) in place of the laptop.
    static let linkedWorktreeImage = "lucide-folder-git-2-mark-badge"
    /// The Submodules card and each submodule's row: a box.
    static let submoduleImage = "shippingbox"
    /// The Stashes card and each stash's row: the tray of the graph's stash node.
    static let stashImage = "tray"

    /// A row's height at the text size: `SidebarItemStyle.height` (28) unless a line of text and 5 pt above and below
    /// need more. Not `SidebarItemStyle.height` itself, which the Settings sidebar shares.
    static func rowHeight(_ textSize: TextSize) -> CGFloat {
        max(SidebarItemStyle.height, textSize.lineHeight + 10)
    }
}

/// The sidebar of a repo tab: the tab picker across its width (icon and short name; the full name is the tooltip),
/// then its sections as cards in the panel's container: the expanded cards share its height and scroll inside (the PRs
/// tab's cards scroll together). The cards wait for the refs (capsule skeleton
/// rows in the same cards until then); the tab capsules and the cards' chevrons work at once.
struct SidebarView: View {
    @Bindable var session: RepoSession
    @AppStorage(PrefKey.sidebarSectionOrder.rawValue, store: Preferences.defaults) private var sectionOrder = ""
    @AppStorage(PrefKey.hiddenSidebarSections.rawValue, store: Preferences.defaults) private var hiddenSections = ""
    @Environment(\.textSize) private var textSize

    /// The sections the user shows, in their order (`SidebarSections`).
    private var layout: SidebarSections { SidebarSections(order: sectionOrder, hidden: hiddenSections) }
    /// The session's tab, or Branches while that one is hidden.
    private var tab: SidebarTab { layout.shownTab(session.sidebarTab) }

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            CapsuleTabs(
                selection: Binding(get: { tab }, set: { session.selectSidebarTab($0) }),
                tabs: layout.tabs,
                title: { Text($0.shortTitle(session.github.kind)) },
                compact: true,
                help: { $0.title(session.github.kind) },
                fillsWidth: true,
                systemImage: \.systemImage)
                // In the frame of the shown tab's stop: Branches and Tags, or Pull Requests and Issues.
                .spotlightTarget(tab == .prs ? .sidebarPRs : .sidebarRefs)
            if tab == .prs {
                ScrollView {
                    cards
                }
                .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
                .spotlightTarget(.sidebarPRs)
            } else {
                // As the WIP panel's cards: the expanded cards share the sidebar's height and scroll inside; the
                // collapsed ones keep their header.
                cards
                    .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
            }
        }
    }

    private var cards: some View {
        VStack(alignment: .leading, spacing: SidebarMetrics.cardSpacing) {
            sections
        }
        // The panel's container pads the bottom.
        .padding(.top, SidebarMetrics.cardSpacing)
    }

    @ViewBuilder
    private var sections: some View {
        let branchIDs = layout.ids(in: .branches)
        switch (tab, session.refs) {
        case (.prs, _):
            PullRequestSections(session: session)
        // A Submodules card in a repo without any shows nothing, so it counts as hidden (not while still reading).
        case (.branches, _) where branchIDs.allSatisfy({ $0 == .submodules })
            && (branchIDs.isEmpty || session.submodules.value?.isEmpty == true):
            HiddenSectionsCard()
        case (.branches, .loaded(let refs)):
            BranchSections(session: session, refs: refs, ids: branchIDs)
                .onAppear { UITiming.content("sidebar \(session.url.lastPathComponent)") }
        case (.tags, .loaded(let refs)):
            let hidden = refs.tags.count { session.isHidden($0.refName) }
            let list = TagList(session: session, tags: refs.tags)
            SidebarSection(title: "Tags", systemImage: "tag", count: list.listed.count,
                           isExpanded: $session.tagsExpanded,
                           keepsOpenWhenEmpty: session.tagsFilter != .all) { query in
                TagRows(session: session, list: list, query: query)
            } accessory: {
                HiddenRowsToggle(title: "Tags", count: hidden, isShowing: $session.tagsShowHidden)
                Menu {
                    MenuEntriesView(entries: RepoMenus.tagsView(session))
                } label: {
                    Image(systemName: "ellipsis")
                        .foregroundStyle(.secondary)
                        // Square, so the hover circle (sized on the label's shorter side) clears the wide glyph.
                        .frame(width: SidebarMetrics.menuIconSide, height: SidebarMetrics.menuIconSide)
                }
                .menuStyle(.button)
                .buttonStyle(RowIconButtonStyle())
                .menuIndicator(.hidden)
                .fixedSize()
                .help("Tags")
                .accessibilityLabel("Tag actions")
            }
            .spotlightTarget(.sidebarRefs)
            .onAppear { UITiming.content("sidebar \(session.url.lastPathComponent)") }
        case (.branches, .idle), (.branches, .loading):
            ForEach(branchIDs, id: \.self) { id in
                switch id {
                case .local:
                    SidebarSection(title: "Local", systemImage: SidebarMetrics.localImage, count: nil,
                                   isExpanded: $session.localExpanded) { _ in
                        SkeletonRows(fractions: [0.45, 0.6, 0.35, 0.7, 0.5])
                    }
                    .spotlightTarget(.sidebarRefs)
                case .remote:
                    SidebarSection(title: "Remote", systemImage: SidebarMetrics.remoteImage, count: nil,
                                   isExpanded: $session.remoteExpanded) { _ in
                        SkeletonRows(fractions: [0.3, 0.55, 0.4])
                    }
                    .spotlightTarget(.sidebarRefs)
                case .worktrees:
                    SidebarSection(title: "Worktrees", systemImage: SidebarMetrics.worktreeImage, count: nil,
                                   isExpanded: $session.worktreesExpanded) { _ in
                        SkeletonRows(fractions: [0.4, 0.55])
                    }
                    .spotlightTarget(.sidebarStashesWorktrees)
                case .submodules:
                    // Read after the graph's first page, and only shown when the repo has some.
                    EmptyView()
                default:
                    EmptyView()
                }
            }
            SidebarSection(title: "Stashes", systemImage: SidebarMetrics.stashImage, count: nil,
                           isExpanded: $session.stashesExpanded) { _ in
                SkeletonRows(fractions: [0.5, 0.35])
            }
            .spotlightTarget(.sidebarStashesWorktrees)
        case (.tags, .idle), (.tags, .loading):
            SidebarSection(title: "Tags", systemImage: "tag", count: nil, isExpanded: $session.tagsExpanded) { _ in
                SkeletonRows(fractions: [0.3, 0.45, 0.35, 0.5])
            }
            .spotlightTarget(.sidebarRefs)
        case (_, .failed(let message)):
            Label(message, systemImage: "exclamationmark.triangle")
                .font(textSize.body)
                .foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)
                .padding(SidebarMetrics.cardPadding + 4)
                .frame(maxWidth: .infinity, alignment: .leading)
                .modifier(GlassCard(cornerRadius: SettingsMetrics.cardRadius))
        }
    }
}

/// The Local, Remote, Worktrees and Submodules cards, those of `ids` in its order. Remote branches are grouped by
/// remote inside their card.
private struct BranchSections: View {
    @Bindable var session: RepoSession
    let refs: Refs
    /// The Branches tab's visible sections (`SidebarSections`), in order.
    let ids: [SidebarSectionID]

    var body: some View {
        ForEach(ids, id: \.self) { id in
            switch id {
            // The spotlight's two groups (the refs; stashes, worktrees and submodules): each card reports its part.
            case .local: localCard.spotlightTarget(.sidebarRefs)
            case .remote: remoteCard.spotlightTarget(.sidebarRefs)
            case .worktrees: WorktreeSection(session: session).spotlightTarget(.sidebarStashesWorktrees)
            // Reports its part itself: a modifier on its EmptyView (no submodules) would add a gap to the stack.
            case .submodules: SubmoduleSection(session: session)
            default: EmptyView()
            }
        }
        StashSection(session: session).spotlightTarget(.sidebarStashesWorktrees)
    }

    // The headers count the listed rows: the hidden ones only while their card lists them.
    private var localCard: some View {
        let hiddenLocal = refs.localBranches.count { session.isHidden($0.refName) }
        return SidebarSection(title: "Local", systemImage: SidebarMetrics.localImage,
                       count: refs.localBranches.count - (session.localShowsHidden ? 0 : hiddenLocal),
                       isExpanded: $session.localExpanded) { query in
            let listed = refs.localBranches.filter { session.localShowsHidden || !session.isHidden($0.refName) }
            let branches = listed.filter { FileSearch.matches($0.name, query: query) }
            if refs.localBranches.isEmpty {
                EmptyRow(text: "No local branches")
            } else if listed.isEmpty {
                EmptyRow(text: "All branches are hidden")
            } else if branches.isEmpty {
                EmptyRow(text: "No matching branches")
            }
            RefTreeRows(session: session, refs: branches, name: \.name, folderPrefix: "refs/heads/", query: query) {
                branch, name, indent in
                // The checked-out branch shows a check in place of the branch icon.
                BranchRow(session: session, item: .local(branch.name), name: name,
                          systemImage: branch.isHead ? SidebarMetrics.currentImage : SidebarMetrics.branchImage,
                          indent: indent, fullName: branch.name) {
                    AheadBehind(branch: branch)
                }
            }
        } accessory: {
            HiddenRowsToggle(title: "Local", count: hiddenLocal, isShowing: $session.localShowsHidden)
            Menu {
                MenuEntriesView(entries: RepoMenus.branchView(session))
            } label: {
                Image(systemName: "ellipsis")
                    .foregroundStyle(.secondary)
                    // Square, so the hover circle (sized on the label's shorter side) clears the wide glyph.
                    .frame(width: SidebarMetrics.menuIconSide, height: SidebarMetrics.menuIconSide)
            }
            .menuStyle(.button)
            .buttonStyle(RowIconButtonStyle())
            .menuIndicator(.hidden)
            .fixedSize()
            .help("Local branches")
            .accessibilityLabel("Local branch actions")
        }
    }

    private var remoteCard: some View {
        let hiddenRemote = refs.remoteBranches.count { session.isHidden($0.refName) }
        return SidebarSection(title: "Remote", systemImage: SidebarMetrics.remoteImage,
                       count: refs.remoteBranches.count - (session.remoteShowsHidden ? 0 : hiddenRemote),
                       isExpanded: $session.remoteExpanded) { query in
            let shown = filteredRemotes(query)
            if remotes.isEmpty {
                EmptyRow(text: "No remotes")
            } else if shown.isEmpty {
                EmptyRow(text: "No matching branches")
            }
            ForEach(shown, id: \.name) { remote in
                RemoteRow(name: remote.name, url: session.remotes.first { $0.name == remote.name }?.url)
                    .contextMenu { MenuEntriesView(entries: RepoMenus.remote(named: remote.name, session)) }
                RefTreeRows(session: session, refs: remote.branches,
                            name: { String($0.name.dropFirst(remote.name.count + 1)) },
                            folderPrefix: "refs/remotes/\(remote.name)/", query: query,
                            indent: SidebarMetrics.nestedIndent) { branch, name, indent in
                    BranchRow(session: session, item: .remote(branch.name), name: name,
                              systemImage: SidebarMetrics.branchImage, indent: indent, fullName: branch.name) {
                        EmptyView()
                    }
                }
            }
        } accessory: {
            HiddenRowsToggle(title: "Remote", count: hiddenRemote, isShowing: $session.remoteShowsHidden)
            Menu {
                MenuEntriesView(entries: RepoMenus.remotes(session) + [.separator] + RepoMenus.branchView(session))
            } label: {
                Image(systemName: "ellipsis")
                    .foregroundStyle(.secondary)
                    // Square, so the hover circle (sized on the label's shorter side) clears the wide glyph.
                    .frame(width: SidebarMetrics.menuIconSide, height: SidebarMetrics.menuIconSide)
            }
            .menuStyle(.button)
            .buttonStyle(RowIconButtonStyle())
            .menuIndicator(.hidden)
            .fixedSize()
            .help("Remotes")
            .accessibilityLabel("Remote actions")
        }
    }

    /// Remote branches by remote: the remotes in git's order (also those with no fetched branch), then any other remote
    /// a branch names.
    private var remotes: [(name: String, branches: [RemoteBranch])] {
        var order: [String] = session.remotes.map(\.name)
        var groups: [String: [RemoteBranch]] = Dictionary(order.map { ($0, []) }, uniquingKeysWith: { a, _ in a })
        for branch in refs.remoteBranches {
            if groups[branch.remote] == nil { order.append(branch.remote) }
            guard session.remoteShowsHidden || !session.isHidden(branch.refName) else { continue }
            groups[branch.remote, default: []].append(branch)
        }
        return order.map { ($0, groups[$0] ?? []) }
    }

    /// The remotes whose name or a branch's full name (`origin/main`) matches `query`, with only their matching
    /// branches; all of them with an empty query.
    private func filteredRemotes(_ query: String) -> [(name: String, branches: [RemoteBranch])] {
        guard !query.isEmpty else { return remotes }
        return remotes.compactMap { remote in
            let branches = remote.branches.filter { FileSearch.matches($0.name, query: query) }
            guard !branches.isEmpty || FileSearch.matches(remote.name, query: query) else { return nil }
            return (remote.name, branches)
        }
    }
}

/// The Branches tab with Local, Remote, Worktrees and Submodules all hidden: says so, with the button to Settings ›
/// Appearance.
private struct HiddenSectionsCard: View {
    @Environment(WindowModel.self) private var model
    @Environment(\.textSize) private var textSize

    var body: some View {
        SectionCard("Branches", systemImage: SidebarTab.branches.systemImage) {
            VStack(alignment: .leading, spacing: 8) {
                Text("All sections are hidden")
                    .font(textSize.bodyMedium)
                Text("Local, Remote, Worktrees and Submodules are hidden in Settings › Appearance.")
                    .font(textSize.caption)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
                Button("Show Sections") { model.selectSettings(.appearance) }
                    .buttonStyle(RowTextButtonStyle(prominent: true))
                    .help("Settings › Appearance")
            }
        }
    }
}

/// The Worktrees card: its rows once the worktrees are read (after the graph's first page, so skeleton rows until
/// then), and the header's menu (Add Worktree, Prune).
private struct WorktreeSection: View {
    @Bindable var session: RepoSession

    var body: some View {
        SidebarSection(title: "Worktrees", systemImage: SidebarMetrics.worktreeImage, count: count,
                       isExpanded: $session.worktreesExpanded) { query in
            switch session.worktrees {
            case .idle, .loading:
                SkeletonRows(fractions: [0.4, 0.55])
            case .loaded(let worktrees):
                // By its folder name or its branch.
                let shown = worktrees.filter { FileSearch.matches("\($0.name) \($0.headLabel)", query: query) }
                if shown.isEmpty, !worktrees.isEmpty { EmptyRow(text: "No matching worktrees") }
                ForEach(shown, id: \.path) { info in
                    WorktreeRow(session: session, info: info)
                }
            case .failed(let message):
                EmptyRow(text: message)
            }
        } accessory: {
            Menu {
                MenuEntriesView(entries: RepoMenus.worktrees(session))
            } label: {
                Image(systemName: "ellipsis")
                    .foregroundStyle(.secondary)
                    // Square, so the hover circle (sized on the label's shorter side) clears the wide glyph.
                    .frame(width: SidebarMetrics.menuIconSide, height: SidebarMetrics.menuIconSide)
            }
            .menuStyle(.button)
            .buttonStyle(RowIconButtonStyle())
            .menuIndicator(.hidden)
            .fixedSize()
            .help("Worktrees")
            .accessibilityLabel("Worktree actions")
        }
    }

    /// Nil (a loading count) only while the worktrees load; a failed read shows its message, not a spinner.
    private var count: Int? {
        if case .failed = session.worktrees { return 0 }
        return session.worktrees.value?.count
    }
}

/// A worktree's row: a check for this tab's own (as the checked-out branch), a folder for the others; its folder name,
/// a pencil when it has uncommitted changes, then its branch or short HEAD. A click jumps the graph at once to its
/// changes' row when it has any (`selectWorktree`), else to its HEAD commit; a double-click opens another worktree in a
/// tab, recognized beside the single click (`simultaneousGesture`). Its context menu opens, removes or prunes.
private struct WorktreeRow: View {
    let session: RepoSession
    let info: WorktreeInfo
    @State private var hovered = false
    @Environment(\.textSize) private var textSize

    var body: some View {
        HStack(spacing: SidebarMetrics.iconGap) {
            IconImage(info.isCurrent ? SidebarMetrics.currentImage : SidebarMetrics.worktreeImage)
                .imageScale(info.isCurrent ? .large : .medium)
                .frame(width: SidebarMetrics.iconSlot, alignment: .leading)
                .foregroundStyle(nameColor)
            HStack(spacing: 4) {
                Text(info.name)
                    .font(textSize.body)
                    .lineLimit(1)
                    .truncationMode(.middle)
                    .foregroundStyle(nameColor)
                Spacer(minLength: 4)
                if let changes {
                    Image(systemName: "pencil")
                        .foregroundStyle(Color(nsColor: Palette.graphLanes[1]))
                        .help("Uncommitted changes: \(changes)")
                }
                Text(info.worktree.isPrunable ? "missing" : info.headLabel)
                    .font(textSize.caption)
                    .lineLimit(1)
                    .truncationMode(.middle)
            }
        }
        .foregroundStyle(.secondary)
        .padding(.leading, SidebarMetrics.capsuleLeading)
        .padding(.trailing, 10)
        .frame(minHeight: SidebarMetrics.rowHeight(textSize))
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(Capsule().fill(hovered ? Palette.hoverFill : .clear))
        .contentShape(Capsule())
        .padding(.leading, SidebarMetrics.rowLeading - SidebarMetrics.capsuleLeading)
        .animation(Motion.hover, value: hovered)
        .onHover { hovered = $0 }
        .onTapGesture { showHead() }
        .simultaneousGesture(TapGesture(count: 2).onEnded { open() })
        .contextMenu { MenuEntriesView(entries: RepoMenus.worktree(info.path, session)) }
        .help(info.path)
        .accessibilityElement(children: .combine)
        .accessibilityAddTraits(.isButton)
        .accessibilityLabel("Worktree \(info.name), \(info.headLabel)\(changes == nil ? "" : ", uncommitted changes")")
        .accessibilityAction { showHead() }
        .accessibilityAction(named: "Open in New Tab") { open() }
    }

    /// This tab's own worktree's check and name in bright white, as the checked-out branch's.
    private var nameColor: Color { info.isCurrent ? .white : .secondary }

    /// This tab's own changes come from its status, another worktree's from its own read.
    private var changes: String? {
        if info.isCurrent {
            guard let status = session.status.value, !status.entries.isEmpty else { return nil }
            return WorktreeChanges(status).detail
        }
        return info.isDirty ? info.changes?.detail : nil
    }

    private func showHead() {
        session.selectWorktree(info)
    }

    private func open() {
        guard !info.isCurrent, !info.worktree.isPrunable else { return }
        session.openWorktree(info.path)
    }
}

/// The Submodules card, only in a repo that has submodules (read after the graph's first page): its submodules in
/// index order, each nested one under its parent, and the header's menu (Update All, Sync All).
private struct SubmoduleSection: View {
    @Bindable var session: RepoSession

    var body: some View {
        switch session.submodules {
        case .loaded(let submodules) where !submodules.isEmpty:
            SidebarSection(title: "Submodules", systemImage: SidebarMetrics.submoduleImage, count: submodules.count,
                           isExpanded: $session.submodulesExpanded) { query in
                // By its name, its path or its branch.
                let shown = submodules.filter { FileSearch.matches("\($0.name) \($0.path) \(branch($0))", query: query) }
                if shown.isEmpty { EmptyRow(text: "No matching submodules") }
                ForEach(shown) { submodule in
                    SubmoduleRow(session: session, submodule: submodule,
                                 depth: submodules.count { submodule.path.hasPrefix($0.path + "/") })
                }
            } accessory: {
                Menu {
                    MenuEntriesView(entries: RepoMenus.submodules(session))
                } label: {
                    Image(systemName: "ellipsis")
                        .foregroundStyle(.secondary)
                        // Square, so the hover circle (sized on the label's shorter side) clears the wide glyph.
                        .frame(width: SidebarMetrics.menuIconSide, height: SidebarMetrics.menuIconSide)
                }
                .menuStyle(.button)
                .buttonStyle(RowIconButtonStyle())
                .menuIndicator(.hidden)
                .fixedSize()
                .help("Submodules")
                .accessibilityLabel("Submodule actions")
            }
            .spotlightTarget(.sidebarStashesWorktrees)
        case .failed(let message):
            // The repo has a `.gitmodules` the read could not list.
            SidebarSection(title: "Submodules", systemImage: SidebarMetrics.submoduleImage, count: 0,
                           isExpanded: $session.submodulesExpanded) { _ in
                EmptyRow(text: message)
            }
            .spotlightTarget(.sidebarStashesWorktrees)
        default:
            EmptyView()
        }
    }

    private func branch(_ submodule: Submodule) -> String {
        if case .checkedOut(_, let branch?) = submodule.state { branch } else { "" }
    }

}

/// A submodule's row: a box, its name (a nested one's path, indented under its parent), its state chips (not
/// initialized or not checked out; new commits when its checkout is off the recorded commit; its uncommitted changes;
/// its branch), then the recorded commit. A click selects it at once; a double-click, recognized beside the single
/// click (`simultaneousGesture`), opens it in a tab, or initializes and checks out a top-level one with no checkout.
private struct SubmoduleRow: View {
    let session: RepoSession
    let submodule: Submodule
    /// How many submodules it is nested in.
    let depth: Int
    @State private var hovered = false
    @Environment(\.textSize) private var textSize

    var body: some View {
        let selected = session.selection == .submodule(submodule.path)
        HStack(spacing: SidebarMetrics.iconGap) {
            Image(systemName: SidebarMetrics.submoduleImage)
                .frame(width: SidebarMetrics.iconSlot, alignment: .leading)
            HStack(spacing: 4) {
                Text(depth == 0 ? submodule.name : submodule.path)
                    .font(textSize.body)
                    .lineLimit(1)
                    .truncationMode(.middle)
                    // The name first; the chips and the commit take what is left.
                    .layoutPriority(1)
                Spacer(minLength: 4)
                // The chips and the recorded commit when they fit, else the commit goes, then whole chips, the branch
                // first (all of them are in the tooltip). The first chip always stays: the name truncates for it.
                ViewThatFits(in: .horizontal) {
                    HStack(spacing: 4) {
                        chipViews(chips)
                        Text(submodule.recordedCommit.prefix(7))
                            .font(textSize.caption)
                            .monospaced()
                            .lineLimit(1)
                            .fixedSize()
                    }
                    ForEach(Array(stride(from: chips.count, through: min(chips.count, 1), by: -1)), id: \.self) {
                        count in
                        HStack(spacing: 4) { chipViews(Array(chips.prefix(count))) }
                    }
                }
            }
        }
        .foregroundStyle(selected ? Color.primary : Color.secondary)
        .padding(.leading, SidebarMetrics.capsuleLeading)
        .padding(.trailing, 10)
        .frame(minHeight: SidebarMetrics.rowHeight(textSize))
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(Capsule().fill(selected ? Palette.selectedFill : hovered ? Palette.hoverFill : .clear))
        .overlay(Capsule().strokeBorder(selected ? Palette.selectedBorder : .clear, lineWidth: 1))
        .contentShape(Capsule())
        .padding(.leading, SidebarMetrics.rowLeading - SidebarMetrics.capsuleLeading
                    + CGFloat(depth) * SidebarMetrics.nestedIndent)
        .animation(Motion.hover, value: hovered)
        .onHover { hovered = $0 }
        .onTapGesture { select() }
        .simultaneousGesture(TapGesture(count: 2).onEnded { open() })
        .contextMenu { MenuEntriesView(entries: RepoMenus.submodule(submodule.path, session)) }
        .help(([submodule.path, submodule.url, chips.isEmpty ? nil : chips.joined(separator: " · ")])
            .compactMap(\.self).joined(separator: "\n"))
        .accessibilityElement(children: .combine)
        .accessibilityAddTraits(selected ? [.isButton, .isSelected] : .isButton)
        .accessibilityLabel(([ "Submodule \(submodule.path)"] + chips).joined(separator: ", "))
        .accessibilityAction { select() }
        .accessibilityAction(named: "Open in New Tab") { open() }
    }

    private func chipViews(_ chips: [String]) -> some View {
        ForEach(chips, id: \.self) { chip in
            Text(chip)
                .font(textSize.caption)
                .lineLimit(1)
                .fixedSize()
                .padding(.horizontal, 6)
                .background(Capsule().fill(Palette.inputSurface))
        }
    }

    private var isCheckedOut: Bool {
        if case .checkedOut = submodule.state { true } else { false }
    }

    private var chips: [String] {
        var chips: [String] = []
        switch submodule.state {
        case .notInitialized: chips.append("Not initialized")
        case .notCheckedOut: chips.append("Not checked out")
        case .checkedOut: break
        }
        if submodule.isMoved { chips.append("New commits") }
        if submodule.changeCount > 0 {
            chips.append(submodule.changeCount == 1 ? "1 change" : "\(submodule.changeCount) changes")
        }
        if case .checkedOut(_, let branch?) = submodule.state { chips.append(branch) }
        return chips
    }

    private func select() {
        session.selectSubmodule(submodule.path)
    }

    private func open() {
        if isCheckedOut {
            session.openSubmodule(submodule.path)
        } else if depth == 0 {
            update()
        }
    }

    private func update() {
        let initialize = !isCheckedOut
        session.run(.updateSubmodules([submodule.path], initialize: initialize),
                    title: "\(initialize ? "Initialize" : "Update") submodule \(submodule.path)")
    }
}

/// The Stashes card, last in the Branches tab and collapsed by default: the repo's stashes, newest first, read with the
/// graph's log (skeleton rows until its first page).
private struct StashSection: View {
    @Bindable var session: RepoSession

    var body: some View {
        let stashes = session.log.value?.stashes
        SidebarSection(title: "Stashes", systemImage: SidebarMetrics.stashImage, count: stashes?.count,
                       isExpanded: $session.stashesExpanded) { query in
            if let stashes {
                let shown = stashes.filter { FileSearch.matches("\($0.selector) \($0.message)", query: query) }
                if stashes.isEmpty {
                    EmptyRow(text: "No stashes")
                } else if shown.isEmpty {
                    EmptyRow(text: "No matching stashes")
                }
                ForEach(shown) { stash in
                    StashRow(session: session, stash: stash)
                }
            } else {
                SkeletonRows(fractions: [0.5, 0.35])
            }
        }
    }
}

/// A stash's row: a tray, its message, then its `stash@{n}`. A click selects its row in the graph and shows its
/// detail at once; its context menu is the graph row's (Apply, Pop, Drop).
private struct StashRow: View {
    let session: RepoSession
    let stash: Stash
    @State private var hovered = false
    @Environment(\.textSize) private var textSize

    var body: some View {
        let selected = session.graphSelection == [.stash(stash.hash)]
        HStack(spacing: SidebarMetrics.iconGap) {
            Image(systemName: SidebarMetrics.stashImage)
                .frame(width: SidebarMetrics.iconSlot, alignment: .leading)
            HStack(spacing: 4) {
                Text(stash.message)
                    .font(textSize.body)
                    .lineLimit(1)
                    .truncationMode(.tail)
                Spacer(minLength: 4)
                Text(stash.selector)
                    .font(textSize.caption)
                    .lineLimit(1)
            }
        }
        .foregroundStyle(selected ? Color.primary : Color.secondary)
        .padding(.leading, SidebarMetrics.capsuleLeading)
        .padding(.trailing, 10)
        .frame(minHeight: SidebarMetrics.rowHeight(textSize))
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(Capsule().fill(selected ? Palette.selectedFill : hovered ? Palette.hoverFill : .clear))
        .overlay(Capsule().strokeBorder(selected ? Palette.selectedBorder : .clear, lineWidth: 1))
        .contentShape(Capsule())
        .padding(.leading, SidebarMetrics.rowLeading - SidebarMetrics.capsuleLeading)
        .animation(Motion.hover, value: hovered)
        .onHover { hovered = $0 }
        .onTapGesture { select() }
        .contextMenu { MenuEntriesView(entries: RepoMenus.stash(stash.hash, session)) }
        .help("\(stash.selector): \(stash.message)")
        .accessibilityElement(children: .combine)
        .accessibilityAddTraits(selected ? [.isButton, .isSelected] : .isButton)
        .accessibilityLabel("Stash \(stash.selector), \(stash.message)")
        .accessibilityAction { select() }
    }

    /// A sidebar click shows the graph, in Stacked too (as `selectWorktree`).
    private func select() {
        session.selectGraph([.stash(stash.hash)], keepsPanel2: false)
    }
}

/// A row of the Tags card: a local tag with where it lives, or a tag only some remotes have (no local ref).
private enum TagListItem {
    case local(TagRef, TagRemoteStatus)
    case remoteOnly(name: String, remotes: [String])

    /// The tag's short name, which the card's tree splits and its search matches.
    var name: String {
        switch self {
        case .local(let tag, _): tag.name
        case .remoteOnly(let name, _): name
        }
    }
}

/// The Tags card's rows before its search, from one pass over the local tags and the remotes' listings
/// (`TagRemoteStatus.classify`, no git): those `RepoSession.tagsFilter` keeps, then without the hidden local tags
/// unless the card lists them.
private struct TagList {
    /// Whether every remote whose listing can tell (`RepoSession.remoteTagsUnlistable` left out) is listed: until
    /// then Local Only has nothing to go by, and Remote Only may miss some.
    let isChecked: Bool
    /// The empty row of Local Only and Remote Only while `isChecked` is false, with its tooltip: Check Remote Tags
    /// clears it only when some remote can be listed.
    let uncheckedText: String
    let uncheckedHelp: String
    /// The rows the filter keeps, hidden ones included: All is the local tags and the remote-only ones by name.
    let filtered: [TagListItem]
    /// `filtered` without the hidden local tags while the card leaves them out: the header's count. A remote-only
    /// tag has no local ref to hide.
    let listed: [TagListItem]

    @MainActor init(session: RepoSession, tags: [TagRef]) {
        let listable = session.remotes.map(\.name).filter { !session.remoteTagsUnlistable.contains($0) }
        let status = TagRemoteStatus.classify(local: tags, remotes: listable, listed: session.remoteTags)
        let remoteOnly = status.remoteOnly.map { TagListItem.remoteOnly(name: $0.name, remotes: $0.remotes) }
        let local = tags.map { TagListItem.local($0, status.local[$0.name] ?? .unknown) }
        isChecked = !listable.isEmpty && listable.allSatisfy { session.remoteTags[$0] != nil }
        (uncheckedText, uncheckedHelp) = if !listable.isEmpty {
            ("Remote tags not checked yet", "Check Remote Tags in the card's menu")
        } else if session.remotes.isEmpty {
            ("No remotes", "This repository has no remote")
        } else {
            ("No remote can be checked", "Each remote pushes elsewhere than it fetches")
        }
        filtered = switch session.tagsFilter {
        case .all: remoteOnly.isEmpty ? local : (local + remoteOnly).sorted { $0.name < $1.name }
        case .localOnly: local.filter { if case .local(_, .localOnly) = $0 { true } else { false } }
        case .remoteOnly: remoteOnly
        }
        listed = filtered.filter {
            guard case .local(let tag, _) = $0 else { return true }
            return session.tagsShowHidden || !session.isHidden(tag.refName)
        }
    }
}

private struct TagRows: View {
    let session: RepoSession
    let list: TagList
    let query: String

    var body: some View {
        let shown = list.listed.filter { FileSearch.matches($0.name, query: query) }
        if session.tagsFilter != .all && !list.isChecked && list.filtered.isEmpty {
            EmptyRow(text: list.uncheckedText)
                .help(list.uncheckedHelp)
        } else if list.filtered.isEmpty {
            EmptyRow(text: emptyText)
        } else if list.listed.isEmpty {
            EmptyRow(text: "All tags are hidden")
        } else if shown.isEmpty {
            EmptyRow(text: "No matching tags")
        }
        RefTreeRows(session: session, refs: shown, name: \.name, folderPrefix: "refs/tags/", query: query) {
            item, name, indent in
            switch item {
            case .local(let tag, let status):
                BranchRow(session: session, item: .tag(tag.name), name: name,
                          systemImage: tag.isAnnotated ? "tag.fill" : "tag", indent: indent, fullName: tag.name,
                          iconHelp: tag.isAnnotated
                            ? "Annotated tag: its own object, with a message, author and date"
                            : "Lightweight tag: only a name pointing at a commit, no message") {
                    TagStatusMark(status: status)
                }
            case .remoteOnly(let fullName, let remotes):
                RemoteOnlyTagRow(session: session, name: name, fullName: fullName, remotes: remotes, indent: indent)
            }
        }
    }

    /// The filter's own words when it keeps no tag.
    private var emptyText: String {
        switch session.tagsFilter {
        case .all: "No tags"
        case .localOnly: "No local-only tags"
        case .remoteOnly: "No remote-only tags"
        }
    }
}

/// A local tag's mark at its row's end (`TagRemoteStatus`): a cloud when the remotes that have it agree, "Local only"
/// when no remote has it, an orange triangle when one has it at another commit; nothing while unknown.
private struct TagStatusMark: View {
    let status: TagRemoteStatus
    @Environment(\.textSize) private var textSize

    var body: some View {
        switch status {
        case .synced(let remotes):
            let text = "On \(remotes.joined(separator: ", "))"
            IconImage(SidebarMetrics.remoteImage)
                .imageScale(.small)
                .help(text)
                .accessibilityLabel(text)
        case .localOnly(let checked):
            Text("Local only")
                .font(textSize.caption)
                .foregroundStyle(.secondary)
                .lineLimit(1)
                .fixedSize()
                .help("Not on \(checked.joined(separator: ", ")) (not pushed, or deleted there)")
        case .mismatch(let mismatches):
            let text = mismatches.map {
                "\($0.remote) has it at \($0.remoteObject.prefix(7)), this repo at \($0.localObject.prefix(7))"
            }.joined(separator: "\n")
            Image(systemName: "exclamationmark.triangle")
                .imageScale(.small)
                .foregroundStyle(.orange)
                .help(text)
                .accessibilityLabel(text)
        case .unknown, .remoteOnly:
            EmptyView()
        }
    }
}

/// A tag only `remotes` have: `BranchRow`'s look, dimmed, never selected (no local ref to show), with a cloud and a
/// Fetch button at its end (a menu of the remotes when several have it). Its context menu fetches, deletes it from a
/// remote or copies its name.
private struct RemoteOnlyTagRow: View {
    let session: RepoSession
    /// Its last name component (`one` of `backup/one`).
    let name: String
    let fullName: String
    let remotes: [String]
    var indent: CGFloat = 0
    @State private var hovered = false
    @Environment(\.textSize) private var textSize

    var body: some View {
        let onRemotes = "On \(remotes.joined(separator: ", ")), not in this repo"
        HStack(spacing: SidebarMetrics.iconGap) {
            IconImage("tag")
                .frame(width: SidebarMetrics.iconSlot, alignment: .leading)
                .opacity(0.5)
            HStack(spacing: 4) {
                Text(name)
                    .font(textSize.body)
                    .lineLimit(1)
                    .truncationMode(.middle)
                    .opacity(0.5)
                Spacer(minLength: 4)
                IconImage(SidebarMetrics.remoteImage)
                    .imageScale(.small)
                    .opacity(0.5)
                    .help(onRemotes)
                fetchControl
            }
        }
        .foregroundStyle(Color.secondary)
        .padding(.leading, SidebarMetrics.capsuleLeading)
        .padding(.trailing, 10)
        .frame(minHeight: SidebarMetrics.rowHeight(textSize))
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(Capsule().fill(hovered ? Palette.hoverFill : .clear))
        .contentShape(Capsule())
        .padding(.leading, SidebarMetrics.rowLeading - SidebarMetrics.capsuleLeading + indent)
        .animation(Motion.hover, value: hovered)
        .onHover { hovered = $0 }
        .contextMenu { MenuEntriesView(entries: RepoMenus.remoteOnlyTag(fullName, remotes: remotes, session)) }
        .help(fullName)
        .accessibilityElement(children: .ignore)
        .accessibilityLabel("Tag \(fullName), \(onRemotes)")
        // One action per remote: "Fetch from origin".
        .accessibilityActions {
            ForEach(remotes, id: \.self) { remote in
                Button("Fetch from \(remote)") { fetch(remote) }
            }
        }
    }

    /// Fetch from the one remote, or a menu of the remotes.
    @ViewBuilder private var fetchControl: some View {
        if remotes.count == 1 {
            Button { fetch(remotes[0]) } label: { Text("Fetch").font(textSize.caption) }
                .buttonStyle(RowIconButtonStyle(capsule: true))
                .help("Fetch \(fullName) from \(remotes[0])")
        } else {
            Menu {
                ForEach(remotes, id: \.self) { remote in
                    Button(remote) { fetch(remote) }
                }
            } label: {
                Text("Fetch").font(textSize.caption)
            }
            .menuStyle(.button)
            .buttonStyle(RowIconButtonStyle(capsule: true))
            .menuIndicator(.hidden)
            .fixedSize()
            .help("Fetch \(fullName) from a remote")
        }
    }

    private func fetch(_ remote: String) {
        session.run(.fetchTag(fullName, remote: remote), title: "Fetch \(fullName) from \(remote)")
    }
}

/// A card's refs as a tree (`RefTree`): `backup/one` and `backup/two` under a `backup` folder row, each level one
/// `nestedIndent` further in. A click on a folder collapses or expands it (`RepoSession.collapsedRefFolders`, keyed
/// by `folderPrefix` and its path); while the card searches, every folder holding a match is open.
private struct RefTreeRows<Ref, Row: View>: View {
    let session: RepoSession
    let refs: [Ref]
    /// The name the tree splits: the short name, a remote's branch without its remote.
    let name: (Ref) -> String
    /// The full ref prefix of `name` (`refs/heads/`, `refs/remotes/origin/`).
    let folderPrefix: String
    let query: String
    /// The indent of the top level past `SidebarMetrics.rowLeading`.
    var indent: CGFloat = 0
    /// A ref's row, given its last name component and its indent.
    @ViewBuilder let row: (_ ref: Ref, _ name: String, _ indent: CGFloat) -> Row

    var body: some View {
        let rows = RefTree.rows(refs, name: name) {
            query.isEmpty && session.collapsedRefFolders.contains(folderPrefix + $0)
        }
        ForEach(rows) { treeRow in
            let rowIndent = indent + CGFloat(treeRow.depth) * SidebarMetrics.nestedIndent
            switch treeRow.kind {
            case .folder(let path):
                RefFolderRow(session: session, key: folderPrefix + path, name: treeRow.name,
                             isSearching: !query.isEmpty, indent: rowIndent)
            case .ref(let ref):
                row(ref, treeRow.name, rowIndent)
            }
        }
    }
}

/// A folder of refs (`backup` of `backup/one`): a folder icon, its name, then a chevron; a click collapses or expands
/// it at once. Not while the card searches, which shows every match.
private struct RefFolderRow: View {
    let session: RepoSession
    /// Its key in `RepoSession.collapsedRefFolders`: the full ref prefix (`refs/tags/backup`).
    let key: String
    let name: String
    let isSearching: Bool
    let indent: CGFloat
    @State private var hovered = false
    @Environment(\.textSize) private var textSize

    var body: some View {
        let collapsed = !isSearching && session.collapsedRefFolders.contains(key)
        HStack(spacing: SidebarMetrics.iconGap) {
            Image(systemName: "folder")
                .frame(width: SidebarMetrics.iconSlot, alignment: .leading)
            Text(name)
                .font(textSize.body)
                .lineLimit(1)
                .truncationMode(.middle)
            Spacer(minLength: 4)
            Image(systemName: "chevron.right")
                .imageScale(.small)
                .rotationEffect(.degrees(collapsed ? 0 : 90))
                .opacity(isSearching ? 0 : 1)
        }
        .foregroundStyle(.secondary)
        .padding(.leading, SidebarMetrics.capsuleLeading)
        .padding(.trailing, 10)
        .frame(minHeight: SidebarMetrics.rowHeight(textSize))
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(Capsule().fill(hovered && !isSearching ? Palette.hoverFill : .clear))
        .contentShape(Capsule())
        .padding(.leading, SidebarMetrics.rowLeading - SidebarMetrics.capsuleLeading + indent)
        .animation(Motion.hover, value: hovered)
        .animation(Motion.standard, value: collapsed)
        .onHover { hovered = $0 }
        .onTapGesture(perform: toggle)
        .help(key.split(separator: "/").dropFirst(2).joined(separator: "/"))
        .accessibilityElement(children: .ignore)
        .accessibilityAddTraits(.isButton)
        .accessibilityLabel("Folder \(name), \(collapsed ? "collapsed" : "expanded")")
        .accessibilityAction { toggle() }
    }

    private func toggle() {
        guard !isSearching else { return }
        if session.collapsedRefFolders.contains(key) {
            session.collapsedRefFolders.remove(key)
        } else {
            session.collapsedRefFolders.insert(key)
        }
    }
}

/// A section of the sidebar in its own collapsible `SectionCard`: its rows, tightly stacked. `count` nil while the
/// refs load. `keepsOpenWhenEmpty` lets a card with no rows open, for an empty row that says why (the Tags card's
/// filter). `accessory` sits at the header's end (the Remote card's menu). Once loaded, the header's search button
/// opens a field above the rows, and `content` gets its query (empty while closed) to show the matching rows only.
private struct SidebarSection<Content: View, Accessory: View>: View {
    let title: String
    let systemImage: String
    let count: Int?
    @Binding var isExpanded: Bool
    var keepsOpenWhenEmpty = false
    @ViewBuilder let content: (_ query: String) -> Content
    @ViewBuilder let accessory: () -> Accessory
    @State private var isSearching = false
    @State private var query = ""

    var body: some View {
        // A card with no rows stays collapsed (its chevron does nothing) and opens again once it has some, unless it
        // keeps open to say why it has none.
        let isEmpty = count == 0 && !keepsOpenWhenEmpty
        let expanded = Binding(get: { isExpanded && !isEmpty }, set: { if !isEmpty { isExpanded = $0 } })
        SectionCard(title, systemImage: systemImage, count: count, countIsLoading: count == nil,
                    isExpanded: expanded, contentPadding: SidebarMetrics.cardPadding) {
            VStack(alignment: .leading, spacing: 0) {
                if isSearching {
                    CardSearchField(prompt: "Filter by name", isSearching: $isSearching, query: $query)
                }
                // Its share of the sidebar's height, scrolling inside when the rows don't fit.
                // Lazy: only the visible rows are built (thousands of refs).
                CardScrollView {
                    LazyVStack(alignment: .leading, spacing: SidebarMetrics.rowSpacing) {
                        content(isSearching ? query : "")
                    }
                }
                .frame(maxHeight: .infinity)
            }
        } accessory: {
            HStack(spacing: 10) {
                // Not while loading (the loaded card is another view, which would drop the open field), nor empty.
                if let count, count > 0 {
                    CardSearchButton(title: title, isSearching: $isSearching, query: $query, isExpanded: expanded)
                }
                accessory()
            }
        }
    }
}

extension SidebarSection where Accessory == EmptyView {
    init(title: String, systemImage: String, count: Int?, isExpanded: Binding<Bool>,
         @ViewBuilder content: @escaping (_ query: String) -> Content) {
        self.init(title: title, systemImage: systemImage, count: count, isExpanded: isExpanded, content: content,
                  accessory: { EmptyView() })
    }
}

/// A sidebar card's search button, at its header's end (in the accent color while open): opens the card's
/// `CardSearchField` (expanding a collapsed card), or closes it and clears the query.
struct CardSearchButton: View {
    let title: String
    @Binding var isSearching: Bool
    @Binding var query: String
    @Binding var isExpanded: Bool

    var body: some View {
        Button {
            if isSearching {
                isSearching = false
                query = ""
            } else {
                isSearching = true
                isExpanded = true
            }
        } label: {
            Image(systemName: "magnifyingglass")
                .foregroundStyle(isSearching ? AnyShapeStyle(Color.accentColor) : AnyShapeStyle(.secondary))
                // The "…" menus' square, so both hover circles are the same size.
                .frame(width: SidebarMetrics.menuIconSide, height: SidebarMetrics.menuIconSide)
        }
        .buttonStyle(RowIconButtonStyle())
        .help(isSearching ? "Close Search" : "Search \(title)")
        .accessibilityLabel(isSearching ? "Close search" : "Search \(title)")
    }
}

/// A card header's eye button while some of its rows are hidden (`RepoSession.isHidden`): lists them, dimmed, so their
/// eye or menu can show them again, or leaves them out again. The graph keeps them hidden either way.
private struct HiddenRowsToggle: View {
    let title: String
    let count: Int
    @Binding var isShowing: Bool

    var body: some View {
        if count > 0 {
            Button {
                isShowing.toggle()
            } label: {
                Image(systemName: isShowing ? "eye" : "eye.slash")
                    .foregroundStyle(isShowing ? AnyShapeStyle(Color.accentColor) : AnyShapeStyle(.secondary))
                    .frame(width: SidebarMetrics.menuIconSide, height: SidebarMetrics.menuIconSide)
            }
            .buttonStyle(RowIconButtonStyle())
            .help(isShowing ? "Leave Out Hidden \(title) Items" : "List \(count) Hidden \(title) Items")
            .accessibilityLabel(isShowing ? "Leave out hidden \(title) items" : "List \(count) hidden \(title) items")
        }
    }
}

/// A sidebar card's search field, above its rows: it takes the focus as it opens, and Escape closes it and clears
/// the query.
struct CardSearchField: View {
    let prompt: String
    @Binding var isSearching: Bool
    @Binding var query: String
    @FocusState private var focused: Bool
    @Environment(\.tabIsShown) private var tabIsShown

    var body: some View {
        TextField(prompt, text: $query, prompt: Text(prompt))
            .textFieldStyle(.settings)
            .labelsHidden()
            .focused($focused)
            // Next run-loop turn, once the field is in the window. Not in a hidden tab: its card, collapsed while it
            // had no rows, can show it again there when rows come back.
            .onAppear { if tabIsShown { DispatchQueue.main.async { focused = true } } }
            .onKeyPress(.escape) {
                isSearching = false
                query = ""
                return .handled
            }
            .padding(.bottom, 6)
    }
}

/// The text of an empty section.
struct EmptyRow: View {
    let text: String
    @Environment(\.textSize) private var textSize

    var body: some View {
        Text(text)
            .font(textSize.body)
            .foregroundStyle(.secondary)
            .padding(.leading, SidebarMetrics.rowLeading)
            .padding(.trailing, 10)
            .frame(height: SidebarMetrics.rowHeight(textSize))
    }
}

/// A remote's row in the Remote card ("origin"): its owner's logo (in real avatar mode) or a server icon, and its
/// name, its branches indented under it. Its context menu renames, removes or re-points the remote.
private struct RemoteRow: View {
    let name: String
    /// The remote's URL; nil for a remote only fetched branches name.
    let url: String?
    @State private var ownerAvatar: NSImage?
    @Environment(\.displayScale) private var scale
    @Environment(\.textSize) private var textSize
    private static let avatarSide: CGFloat = 16

    var body: some View {
        HStack(spacing: SidebarMetrics.iconGap) {
            Group {
                if let ownerAvatar {
                    Image(nsImage: ownerAvatar)
                        .resizable()
                        .interpolation(.high)
                        .frame(width: Self.avatarSide, height: Self.avatarSide)
                        .clipShape(RoundedRectangle(cornerRadius: 3, style: .continuous))
                } else {
                    Image(systemName: "server.rack")
                }
            }
            .frame(width: SidebarMetrics.iconSlot, alignment: .leading)
            Text(name)
                .font(textSize.bodyMedium)
                .lineLimit(1)
                .truncationMode(.middle)
        }
        .foregroundStyle(.secondary)
        .padding(.leading, SidebarMetrics.rowLeading)
        .padding(.trailing, 10)
        .frame(minHeight: SidebarMetrics.rowHeight(textSize))
        .frame(maxWidth: .infinity, alignment: .leading)
        .contentShape(Rectangle())
        .help(name)
        .accessibilityElement(children: .combine)
        .accessibilityLabel("Remote \(name)")
        .onAppear(perform: loadAvatar)
        .onChange(of: url) { loadAvatar() }
        .onReceive(NotificationCenter.default.publisher(for: AvatarStore.didChange)) { note in
            // No identity: the avatar mode changed.
            let changed = note.userInfo?[AvatarStore.emailKey] as? String
            if changed == nil || changed == url.flatMap(AvatarStore.ownerIdentity(ofRemoteURL:)) { loadAvatar() }
        }
    }

    private func loadAvatar() {
        ownerAvatar = url.flatMap {
            AvatarStore.shared.ownerAvatar(ofRemoteURL: $0, pixels: Int((Self.avatarSide * scale).rounded(.up)))
        }
    }
}

/// A selectable row: icon, name (truncated in the middle), the eye, then `trailing` (the ahead/behind counts, a tag's
/// remote mark). A click selects
/// it and jumps the graph to its commit before anything loads; a double-click checks it out, recognized beside the
/// single click (`simultaneousGesture`), so the single click never waits for it. Its context menu is its badge's.
private struct BranchRow<Trailing: View>: View {
    let session: RepoSession
    let item: SidebarItem
    let name: String
    let systemImage: String
    /// Past `SidebarMetrics.rowLeading`: a remote's branches sit one step in from the remote's row, a folder's refs one
    /// step in from the folder's.
    var indent: CGFloat = 0
    /// The full name (`backup/one`) for the tooltip and VoiceOver when `name` is only its last part; `name` otherwise.
    var fullName: String? = nil
    /// The icon's own tooltip (a tag's kind); the row's name otherwise.
    var iconHelp: String? = nil
    @ViewBuilder let trailing: () -> Trailing
    @State private var hovered = false
    @Environment(\.textSize) private var textSize

    var body: some View {
        let selected = session.sidebarSelection == item
        let ref = item.fullRefName
        // A ref the graph leaves out, listed only while its card shows the hidden rows: its icon and name dimmed, with
        // a slashed eye at the end that shows it again.
        let dimmed = session.isHidden(ref) ? 0.5 : 1.0
        let checkedOut = systemImage == SidebarMetrics.currentImage
        HStack(spacing: SidebarMetrics.iconGap) {
            // Leading-aligned in its slot, so every glyph starts where the section header's icon does.
            IconImage(systemImage)
                // The checked-out branch's check reads at a glance (a step bigger than the branch glyphs).
                .imageScale(checkedOut ? .large : .medium)
                .frame(width: SidebarMetrics.iconSlot, alignment: .leading)
                .opacity(dimmed)
                .help(iconHelp ?? fullName ?? name)
            HStack(spacing: 4) {
                Text(name)
                    .font(textSize.body)
                    .lineLimit(1)
                    .truncationMode(.middle)
                    .opacity(dimmed)
                    .accessibilityLabel(fullName ?? name)
                Spacer(minLength: 4)
                if session.isPinned(ref) { Image(systemName: "pin.fill").imageScale(.small) }
                if session.isSoloed(ref) { Image(systemName: "scope").imageScale(.small) }
                // The eye before `trailing`, so the one a hover adds never pushes the counts or the tag's mark aside.
                if session.isHidden(ref) { showButton(ref) } else if hovered && !checkedOut { hideButton(ref) }
                trailing()
            }
        }
        // The checked-out branch's check and name in bright white, selected or not (user, 2026-11-19).
        .foregroundStyle(checkedOut ? Color.white : selected ? Color.primary : Color.secondary)
        // The look of `SidebarItemStyle`: a neutral capsule when selected, a hover capsule otherwise.
        .padding(.leading, SidebarMetrics.capsuleLeading)
        .padding(.trailing, 10)
        .frame(minHeight: SidebarMetrics.rowHeight(textSize))
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(Capsule().fill(selected ? Palette.selectedFill : hovered ? Palette.hoverFill : .clear))
        .overlay(Capsule().strokeBorder(selected ? Palette.selectedBorder : .clear, lineWidth: 1))
        .contentShape(Capsule())
        .padding(.leading, SidebarMetrics.rowLeading - SidebarMetrics.capsuleLeading + indent)
        .animation(Motion.hover, value: hovered)
        .onHover { hovered = $0 }
        .onTapGesture { session.selectRef(item) }
        .simultaneousGesture(TapGesture(count: 2).onEnded { RepoMenus.checkout(item, session) })
        // Built when the menu opens, not in every row's body (thousands of refs).
        .contextMenu {
            LazyMenuEntriesView {
                let start = DispatchTime.now().uptimeNanoseconds
                let entries = RepoMenus.ref(item, session)
                UITiming.menuBuilt("sidebar", since: start)
                return entries
            }
        }
        .help(fullName ?? name)
        .accessibilityElement(children: .combine)
        .accessibilityAddTraits(selected ? [.isButton, .isSelected] : .isButton)
        .accessibilityAction { session.selectRef(item) }
        .accessibilityAction(named: "Checkout") { RepoMenus.checkout(item, session) }
    }

    /// A hidden branch's or tag's eye: a click shows it again (not a branch hidden as stale while that is on).
    private func showButton(_ ref: String) -> some View {
        let stale = session.view.hideStale && session.isStale(ref) && !session.isPinned(ref)
        return Button { session.show(ref) } label: { Image(systemName: "eye.slash") }
            .buttonStyle(RowIconButtonStyle())
            .padding(.trailing, eyeTrailing)
            .disabled(stale)
            .help(stale ? "Hidden as a stale branch: turn off Hide Stale Branches" : "Show Again")
            .accessibilityLabel("Show \(name)")
    }

    /// A shown branch's or tag's eye, while the row is hovered: a click hides it (as the menu's Hide does).
    private func hideButton(_ ref: String) -> some View {
        Button { session.hide(ref) } label: { Image(systemName: "eye") }
            .buttonStyle(RowIconButtonStyle())
            .padding(.trailing, eyeTrailing)
            .help("Hide")
            .accessibilityLabel("Hide \(name)")
    }

    /// The eye's trailing padding: last in a row without `trailing`, it sits 5 pt into the row's trailing padding so
    /// its hover circle (5 pt around the glyph) meets the capsule's edge; before a mark it keeps its place.
    private var eyeTrailing: CGFloat { Trailing.self == EmptyView.self ? -5 : 0 }
}

/// `↑2 ↓1` against the upstream; "gone" when the upstream was deleted. Nothing when in sync or without upstream.
private struct AheadBehind: View {
    let branch: LocalBranch
    @Environment(\.textSize) private var textSize

    var body: some View {
        HStack(spacing: 4) {
            if branch.upstreamGone {
                Text("gone")
            } else {
                if branch.ahead > 0 { Text("\(Image(systemName: "arrow.up"))\(branch.ahead)") }
                if branch.behind > 0 { Text("\(Image(systemName: "arrow.down"))\(branch.behind)") }
            }
        }
        .font(textSize.caption)
        .monospacedDigit()
        .foregroundStyle(.secondary)
        .accessibilityElement(children: .combine)
        .accessibilityLabel(accessibilityText)
    }

    private var accessibilityText: String {
        if branch.upstreamGone { return "upstream gone" }
        return [branch.ahead > 0 ? "\(branch.ahead) ahead" : nil, branch.behind > 0 ? "\(branch.behind) behind" : nil]
            .compactMap { $0 }.joined(separator: ", ")
    }
}

/// A section card's rows while the refs load: icon circles and name capsules of the given widths (a fraction of the
/// row).
struct SkeletonRows: View {
    let fractions: [CGFloat]
    @Environment(\.textSize) private var textSize

    var body: some View {
        ForEach(fractions.indices, id: \.self) { index in
            HStack(spacing: SidebarMetrics.iconGap) {
                SkeletonLine(width: 14, height: 14)
                    .frame(width: SidebarMetrics.iconSlot, alignment: .leading)
                SkeletonLine(fraction: fractions[index], height: 11)
            }
            .padding(.leading, SidebarMetrics.rowLeading)
            .padding(.trailing, 10)
            .frame(height: SidebarMetrics.rowHeight(textSize))
        }
        .allowsHitTesting(false)
        .accessibilityHidden(true)
    }
}
