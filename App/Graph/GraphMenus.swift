// The repo's context menus, built once as `MenuEntry` lists and shown both by the graph (an `NSMenu`) and by the sidebar
// and the file list (SwiftUI): the commit menu (checkout, create branch / tag here, cherry-pick, revert, reset,
// interactive rebase from here, squash the selected commits, copy, copy or save as a patch, also the selected commits),
// the WIP and stash menus (the WIP's changes as a patch), the branch, remote branch and tag menus (with Create Pull
// Request…; hide, solo and pin in the graph, a tag's hide), a graph badge's menu (its ref's menu, then its commit's),
// the Local and Remote cards' Hide Stale Branches, the Remote card's menus,
// the menu of a branch badge dropped on another (merge, rebase, fast-forward, create a pull request), the worktree menus
// (open in a tab, add, remove, prune), the submodule menus (open in a tab, initialize or update, sync, stage the new
// pointer, set the URL or branch, remove; add, update or sync all), checkout file from a commit, a file's history and blame, stash one WIP file or
// folder, ignore or exclude an untracked one, apply one file of a stash, copy or save one file's change as a patch,
// Apply Patch in the repository menu, and what a double-click checks out.
// Every action goes through `RepoSession.run`; a destructive one asks `RepoSession.confirm` first, naming its target.
import AppKit
import HistqCore
import SwiftUI

/// One item of a context menu.
struct MenuEntry {
    enum Kind {
        case action(@MainActor () -> Void)
        case submenu([MenuEntry])
        /// A submenu whose entries are built only when it is shown, so a SwiftUI menu reads them in its own view, never in
        /// the body that holds the menu (Move Tab to Window ›, which reads the other windows).
        case lazySubmenu(@MainActor () -> [MenuEntry])
        case separator
    }

    var title = ""
    var kind: Kind
    var isEnabled = true
    var isDestructive = false
    var isChecked = false
    /// Why a disabled item cannot run, shown on hover.
    var toolTip: String?
    /// Shown before the title, in its own colors (a profile's dot).
    var image: NSImage?

    static func action(_ title: String, enabled: Bool = true, destructive: Bool = false, checked: Bool = false,
                       toolTip: String? = nil, image: NSImage? = nil,
                       _ perform: @escaping @MainActor () -> Void) -> MenuEntry
    {
        MenuEntry(title: title, kind: .action(perform), isEnabled: enabled, isDestructive: destructive, isChecked: checked,
                  toolTip: toolTip, image: image)
    }

    static func submenu(_ title: String, _ entries: [MenuEntry]) -> MenuEntry {
        MenuEntry(title: title, kind: .submenu(entries), isEnabled: !entries.isEmpty)
    }

    /// `enabled`: a lazy submenu cannot tell by itself that it has no entries.
    static func lazySubmenu(_ title: String, enabled: Bool = true,
                            _ entries: @escaping @MainActor () -> [MenuEntry]) -> MenuEntry {
        MenuEntry(title: title, kind: .lazySubmenu(entries), isEnabled: enabled)
    }

    static var separator: MenuEntry { MenuEntry(kind: .separator) }

    /// A submenu's entries (a lazy one's built now); none for an action or a separator.
    @MainActor var children: [MenuEntry] {
        switch kind {
        case .submenu(let entries): entries
        case .lazySubmenu(let build): build()
        case .action, .separator: []
        }
    }

    var isSeparator: Bool {
        if case .separator = kind { true } else { false }
    }

    /// Without leading, trailing or doubled separators.
    static func tidy(_ entries: [MenuEntry]) -> [MenuEntry] {
        var result: [MenuEntry] = []
        for entry in entries where !(entry.isSeparator && (result.last?.isSeparator ?? true)) {
            result.append(entry)
        }
        if result.last?.isSeparator == true { result.removeLast() }
        return result
    }
}

// MARK: - Rendering

/// An `NSMenu` of entries (the graph's right-click and drop menus).
@MainActor
enum MenuBuilder {
    static func menu(_ entries: [MenuEntry]) -> NSMenu {
        let menu = NSMenu()
        menu.autoenablesItems = false
        for entry in MenuEntry.tidy(entries) {
            switch entry.kind {
            case .separator:
                menu.addItem(.separator())
            case .action(let perform):
                let item = ActionMenuItem(title: entry.title, perform: perform)
                item.isEnabled = entry.isEnabled
                item.state = entry.isChecked ? .on : .off
                item.toolTip = entry.toolTip
                item.image = entry.image
                // macOS 27 hides menu item images unless told not to.
                if #available(macOS 27, *), entry.image != nil { item.preferredImageVisibility = .visible }
                menu.addItem(item)
            case .submenu, .lazySubmenu:
                let item = NSMenuItem(title: entry.title, action: nil, keyEquivalent: "")
                item.submenu = Self.menu(entry.children)
                item.isEnabled = entry.isEnabled
                menu.addItem(item)
            }
        }
        return menu
    }

    @MainActor
    private final class ActionMenuItem: NSMenuItem {
        private let perform: @MainActor () -> Void

        init(title: String, perform: @escaping @MainActor () -> Void) {
            self.perform = perform
            super.init(title: title, action: #selector(fire), keyEquivalent: "")
            target = self
        }

        @available(*, unavailable)
        nonisolated required init(coder: NSCoder) { fatalError("init(coder:) is not used") }

        @objc private func fire() { perform() }
    }
}

/// The entries as SwiftUI menu items (a `.contextMenu` or a `Menu`).
struct MenuEntriesView: View {
    let entries: [MenuEntry]

    var body: some View {
        let entries = MenuEntry.tidy(entries)
        ForEach(entries.indices, id: \.self) { index in
            let entry = entries[index]
            switch entry.kind {
            case .separator:
                Divider()
            case .action(let perform):
                if let image = entry.image {
                    // A label, so the image shows; checked as a toggle.
                    let label = Label { Text(entry.title) } icon: { Image(nsImage: image) }.labelStyle(.titleAndIcon)
                    if entry.isChecked {
                        Toggle(isOn: Binding(get: { true }, set: { _ in perform() })) { label }
                            .disabled(!entry.isEnabled)
                    } else {
                        Button { perform() } label: { label }
                            .disabled(!entry.isEnabled)
                    }
                } else if entry.isChecked {
                    Toggle(entry.title, isOn: Binding(get: { true }, set: { _ in perform() }))
                        .disabled(!entry.isEnabled)
                } else {
                    Button(entry.title, role: entry.isDestructive ? .destructive : nil) { perform() }
                        .disabled(!entry.isEnabled)
                        .help(entry.toolTip ?? "")
                }
            case .submenu(let children):
                Menu(entry.title) { AnyView(MenuEntriesView(entries: children)) }
                    .disabled(!entry.isEnabled)
            case .lazySubmenu(let build):
                Menu(entry.title) { LazyMenuEntriesView(build: build) }
                    .disabled(!entry.isEnabled)
            }
        }
    }
}

/// A lazy submenu's or context menu's entries, built in this view's own body: what they read never redraws the view
/// holding the menu, and a context menu's are built only when it opens.
struct LazyMenuEntriesView: View {
    let build: @MainActor () -> [MenuEntry]

    var body: some View {
        MenuEntriesView(entries: build())
    }
}

// MARK: - Menus

/// The menus of the repo's commits, refs, stashes and remotes for one session.
@MainActor
enum RepoMenus {
    // MARK: Graph rows

    static func entries(for item: GraphItem, session: RepoSession) -> [MenuEntry] {
        switch item {
        case .wip: wip(session)
        case .stash(let hash): stash(hash, session)
        case .commit(let hash): commit(hash, session)
        case .worktree(let path): worktree(path, session)
        }
    }

    static func wip(_ session: RepoSession) -> [MenuEntry] {
        // A leading separator is dropped when there is no Compare (`MenuEntry.tidy`).
        compareSelection(.wip, session) + [
            .separator,
            .action("Stash All Changes") { session.run(.stashPush(message: nil), title: "Stash", key: .stash) },
            .separator,
        ] + wipPatch(session) + aiMenu(aiWorkingTree(session)) + [
            .separator,
            .action("Discard All Changes…", destructive: true) {
                session.confirm("Discard all changes in `\(session.url.lastPathComponent)`?",
                                message: "Every staged and unstaged change is lost, and untracked files are deleted. This cannot be undone.",
                                button: "Discard All", write: .discardAll(includingUntracked: true),
                                operation: "Discard all changes")
            },
        ]
    }

    /// The WIP row's "Copy as Patch" and "Save as Patch" submenus: its unstaged (with the untracked files), staged or
    /// all changes, each disabled when that part is empty. Both are disabled while files are conflicted: the diff would
    /// hold combined sections that do not apply. The items are disabled too, as the palette lists them on their own.
    private static func wipPatch(_ session: RepoSession) -> [MenuEntry] {
        let status = session.status.value
        // A nested repo's folder (`inner/`) is left out of the export.
        let hasUnstaged = status.map { !$0.unstaged.isEmpty || $0.untracked.contains { !$0.path.hasSuffix("/") } }
            ?? false
        let hasStaged = status.map { !$0.staged.isEmpty } ?? false
        let conflicted = status.map { !$0.conflicted.isEmpty } ?? false
        let reason = conflicted ? "Resolve the conflicted files first." : nil
        let parts: [(title: String, part: PatchFile.WorkingTreePart, hasChanges: Bool)] = [
            ("Unstaged Changes", .unstaged, hasUnstaged),
            ("Staged Changes", .staged, hasStaged),
            ("All Changes", .all, hasUnstaged || hasStaged),
        ]
        func submenu(_ title: String, ellipsis: String, _ perform: @escaping @MainActor (PatchExport) -> Void)
            -> MenuEntry
        {
            var entry = MenuEntry.submenu(title, parts.map { item in
                .action(item.title + ellipsis, enabled: item.hasChanges && !conflicted, toolTip: reason) {
                    perform(.workingTree(item.part))
                }
            })
            entry.isEnabled = !conflicted
            return entry
        }
        return [
            submenu("Copy as Patch", ellipsis: "") { session.copyPatch($0) },
            submenu("Save as Patch", ellipsis: "…") { session.savePatch($0) },
        ]
    }

    /// "Copy as Patch" and "Save as Patch…" of one file's change from `source`, after a separator. `originalPath` is
    /// a rename's old path.
    static func filePatch(path: String, originalPath: String?, source: PatchFile.FileSource, session: RepoSession)
        -> [MenuEntry]
    {
        let target = PatchExport.file(path: path, originalPath: originalPath, source: source)
        return [
            .separator,
            .action("Copy as Patch") { session.copyPatch(target) },
            .action("Save as Patch…") { session.savePatch(target) },
        ]
    }

    /// The WIP file and folder menus' entries `WIPPanel` does not build itself, after a separator: "Stash Changes in
    /// <name>" (`isFolder`: a folder row, `file.path` is its path). `untracked`: the row's files are all untracked,
    /// which adds the Ignore entries (`ignore`).
    static func wipExtras(_ file: FileChange, untracked: Bool, isFolder: Bool = false, session: RepoSession)
        -> [MenuEntry]
    {
        // git cannot stash a path the index deletes (a staged deletion, a staged rename's old path): it saves the
        // stash, then fails. So a rename is stashed by its new path and its old path's deletion stays staged.
        let deletedInIndex = session.status.value?.entries.contains { $0.path == file.path && $0.index == .deleted }
        guard deletedInIndex != true else { return [] }
        return [
            .separator,
            .action("Stash Changes in \(file.name)") {
                session.run(.stashPaths([file.path]), title: "Stash \(file.name)", key: .stash)
            },
        ] + (untracked ? ignore(file, isFolder: isFolder, session) : [])
    }

    /// "Edit File" of a WIP file row, after a separator: opens it in the file editor (`openEditor(path:)`); none when
    /// the row can't be edited (`canEdit`: conflicted, deleted, an image, a submodule, an untracked folder).
    static func editFile(_ file: FileChange, session: RepoSession) -> [MenuEntry] {
        guard session.canEdit(FileTarget(source: .wip, file: file)) else { return [] }
        return [
            .separator,
            .action("Edit File", image: NSImage.icon("square.and.pencil", accessibilityDescription: nil)) {
                session.openEditor(path: file.path)
            },
        ]
    }

    /// An untracked file's "Ignore <name>", "Ignore All *.<ext>" (when it has one) and "Ignore Folder <dir>" (its
    /// folder, when not at the top level), a folder row's "Ignore Folder <dir>", each adding a line to `.gitignore`;
    /// then the same in an "Exclude Locally" submenu, for `.git/info/exclude` (this clone only).
    private static func ignore(_ file: FileChange, isFolder: Bool, _ session: RepoSession) -> [MenuEntry] {
        let folder = isFolder ? file.path : file.folder
        let ext = isFolder ? "" : (file.name as NSString).pathExtension
        let lines = (isFolder ? [] : [(file.name, GitOperations.ignorePattern(file: file.path))])
            + (ext.isEmpty ? [] : [("All *.\(ext)", GitOperations.ignorePattern(extension: ext))])
            + (folder.isEmpty ? [] : [("Folder \(folder)", GitOperations.ignorePattern(folder: folder))])
        func entries(_ target: GitOperations.IgnoreFile, verb: String) -> [MenuEntry] {
            lines.map { name, pattern in
                .action("Ignore \(name)") {
                    session.run(.ignore(pattern: pattern, in: target), title: "\(verb) \(name)")
                }
            }
        }
        return [.separator] + entries(.gitignore, verb: "Ignore")
            + [.submenu("Exclude Locally", entries(.infoExclude, verb: "Exclude"))]
    }

    static func stash(_ hash: String, _ session: RepoSession) -> [MenuEntry] {
        let stash = session.log.value?.stashes.first { $0.hash == hash }
        let name = stash.map { "`\($0.selector)` (\($0.message))" } ?? "this stash"
        return [
            .action("Apply Stash") { session.run(.stashApply(hash: hash), title: "Apply \(stash?.selector ?? "stash")") },
            .action("Pop Stash") { session.run(.stashPop(hash: hash), title: "Pop \(stash?.selector ?? "stash")") },
            .separator,
            .action("Drop Stash…", destructive: true) {
                session.confirm("Drop \(name)?", message: "Its changes are lost. This cannot be undone.",
                                button: "Drop Stash", write: .stashDrop(hash: hash),
                                operation: "Drop \(stash?.selector ?? "stash")")
            },
            .separator,
            .action("Copy SHA") { copy(hash) },
        ]
    }

    /// `onBadge` (a graph badge's commit part): no author items (Filter by This Author, the author emoji), Copy / Save
    /// as Patch in one Patch submenu.
    static func commit(_ hash: String, _ session: RepoSession, onBadge: Bool = false) -> [MenuEntry] {
        let commit = session.log.value.flatMap { log -> Commit? in
            guard let index = log.commitIndex[hash], log.commits.indices.contains(index),
                  log.commits[index].hash == hash
            else { return nil }
            return log.commits[index]
        }
        let short = String(hash.prefix(7))
        let refs = session.refs.value
        let current = session.currentBranch
        let isHead = refs?.head.commit == hash
        let localHere = refs?.localBranches.filter { $0.commit == hash } ?? []
        let mainline = commit?.isMerge == true ? 1 : nil

        var entries: [MenuEntry] = localHere.map { branch in
            .action("Checkout \(branch.name)", enabled: branch.name != current) { checkout(.local(branch.name), session) }
        }
        entries.append(.action("Checkout This Commit (Detached)…", enabled: !(isHead && current == nil)) {
            confirmDetached(hash, session)
        })
        entries.append(.separator)
        entries += compareSelection(.commit(hash), session)
        entries += [
            .action("Compare with Working Tree") { session.selectCompare(base: hash, head: nil) },
            .separator,
            .submenu("Create Here", [
                .action("Branch…") { session.dialog = .createBranch(from: hash, label: short) },
                .action("Tag…") { session.dialog = .createTag(at: hash, label: short) },
                .action("Worktree…") { session.worktreeForm = WorktreeForm(source: .commit(hash), label: short) },
            ]),
            .separator,
            .action(mainline == nil ? "Cherry-pick Commit" : "Cherry-pick Merge (parent 1)", enabled: !isHead) {
                session.run(.cherryPick(hash, mainline: mainline), title: "Cherry-pick \(short)")
            },
            .action(mainline == nil ? "Revert Commit" : "Revert Merge (parent 1)") {
                session.run(.revert(hash, mainline: mainline), title: "Revert \(short)")
            },
            .submenu("Reset \(current ?? "HEAD") to Here", GitOperations.ResetMode.allModes.map { mode in
                .action(mode.menuTitle + "…", destructive: mode == .hard) {
                    session.dialog = .reset(to: hash, label: short, branch: current, mode: mode)
                }
            }),
            .separator,
        ]
        // The clicked row in a multi-selection: squash the selection; the rebase sheet shows the core's own refusal
        // when the loaded log missed something.
        let squash = session.squashSelection()
        if squash.commits.count >= 2, squash.commits.contains(hash) {
            entries.append(.action("Squash \(squash.commits.count) Commits…", enabled: squash.reason == nil,
                                   toolTip: squash.reason) { session.openSquash(squash.commits) })
        }
        let rebaseReason = session.rebaseUnavailableReason(from: hash)
        entries.append(.action("Interactive Rebase from Here…", enabled: rebaseReason == nil, toolTip: rebaseReason) {
            session.openInteractiveRebase(from: hash)
        })
        // The commit's refs, also those hidden behind the badge column's "+N".
        let refEntries = refItems(at: hash, refs: refs).map { item in
            MenuEntry.submenu(item.menuTitle, self.ref(item, session))
        }
        if !refEntries.isEmpty { entries += [.separator] + refEntries }
        var copies: [MenuEntry] = [
            .action("SHA") { copy(hash) },
            .action("Short SHA") { copy(short) },
            .action("Message", enabled: commit != nil) {
                guard let commit else { return }
                copy(commit.body.isEmpty ? commit.subject : commit.subject + "\n\n" + commit.body)
            },
        ]
        if let remote = linkRemote(session) {
            let link = webLink(remote: remote, .commit(hash), session)
            copies.append(.action("Link on \(remote)", enabled: link != nil, toolTip: link == nil ? noWebLink(remote) : nil) {
                if let link { copy(link) }
            })
        }
        // The clicked row in a multi-selection of commits: export them all, as one series.
        let selection = patchSelection(session)
        let several = selection.commits.count >= 2 && selection.commits.contains(hash)
        let patch: PatchExport = .commits(several ? selection.commits : [hash])
        let patchReason = several ? selection.reason : commit?.isMerge == true ? mergeHasNoPatch : nil
        let what = several ? " \(selection.commits.count) Commits" : ""
        let patchEntries: [MenuEntry] = [
            .action(onBadge ? "Copy\(what)" : "Copy\(what) as Patch", enabled: patchReason == nil, toolTip: patchReason) {
                session.copyPatch(patch)
            },
            .action(onBadge ? "Save\(what)…" : "Save\(what) as Patch…", enabled: patchReason == nil,
                    toolTip: patchReason) {
                session.savePatch(patch)
            },
        ]
        entries += [.separator] + (onBadge ? [.submenu("Patch", patchEntries)] : patchEntries)
        entries += aiMenu([aiCommit(hash, session)], extra: catchUpEntries(hash, session))
        let author = onBadge ? [] : commit.map {
            [authorFilter(email: $0.authorEmail, name: $0.authorName, session)]
                + authorEmoji(email: $0.authorEmail, name: $0.authorName, session)
        } ?? []
        return [.submenu("Copy", copies)] + author + [.separator] + entries
    }

    /// "Filter by This Author" (the commit menu, the detail's author menu): checked while the graph is filtered by this
    /// author, where choosing it again shows every author (`GraphAuthorFilter.toggle`).
    static func authorFilter(email: String, name: String, _ session: RepoSession) -> MenuEntry {
        let isFiltered = session.authorFilter.author?.id == AvatarStore.identity(email: email, name: name)
        return .action("Filter by This Author", checked: isFiltered) {
            session.authorFilter.toggle(email: email, name: name)
        }
    }

    /// An author's "Set Author Emoji…" (the emoji sheet) and, once one is set, "Remove Author Emoji" (the commit menu,
    /// the detail's author menu); nothing for an author who cannot have one (`AvatarStore.canSetEmoji`).
    static func authorEmoji(email: String, name: String, _ session: RepoSession) -> [MenuEntry] {
        let store = AvatarStore.shared
        guard store.canSetEmoji(email: email, name: name) else { return [] }
        var entries: [MenuEntry] = [
            .action("Set Author Emoji…") { session.dialog = .authorEmoji(email: email, name: name) },
        ]
        if store.emoji(email: email, name: name) != nil {
            entries.append(.action("Remove Author Emoji") { store.setEmoji(nil, email: email, name: name) })
        }
        return entries
    }

    private static let mergeHasNoPatch = "A merge commit has no single patch."

    /// The commits of a multi-selection that Copy as Patch and Save as Patch export, in graph order (newest first),
    /// and why they cannot (a merge commit, a stash or the WIP row in the selection); nil when they can.
    static func patchSelection(_ session: RepoSession) -> (commits: [String], reason: String?) {
        let items = session.graphSelection
        let commits = items.compactMap { item -> String? in
            if case .commit(let hash) = item { hash } else { nil }
        }
        guard commits.count == items.count else {
            return (commits, "Only commits make a patch: the selection has a stash or the working tree.")
        }
        guard let log = session.log.value else { return (commits, nil) }
        let hasMerge = commits.contains { hash in
            guard let index = log.commitIndex[hash], log.commits.indices.contains(index) else { return false }
            return log.commits[index].isMerge
        }
        return (commits, hasMerge ? mergeHasNoPatch + " Leave it out of the selection." : nil)
    }

    /// "Compare" for the clicked row of a 2-row selection that `comparePair` accepts; else nothing.
    private static func compareSelection(_ item: GraphItem, _ session: RepoSession) -> [MenuEntry] {
        guard session.graphSelection.contains(item), let pair = comparePair(session) else { return [] }
        return [.action("Compare") { session.selectCompare(base: pair.base, head: pair.head) }]
    }

    /// What a 2-row selection compares (the rule of `MultipleSelectionCard`'s Compare button): the older of two
    /// commits (lower in the log) with the newer, or a commit with the working tree (the WIP row); nil for any other
    /// selection (a stash, a commit not in the log).
    static func comparePair(_ session: RepoSession) -> (base: String, head: String?)? {
        let items = session.graphSelection
        guard items.count == 2 else { return nil }
        switch (items[0], items[1]) {
        case (.wip, .commit(let hash)), (.commit(let hash), .wip):
            return (hash, nil)
        case (.commit(let first), .commit(let second)):
            guard let index = session.log.value?.commitIndex, let a = index[first], let b = index[second] else {
                return nil
            }
            return a > b ? (first, second) : (second, first)
        default:
            return nil
        }
    }

    /// The diff a selection of several rows shows in the detail: commits that make a first-parent chain (each one's
    /// first parent the next, in graph order) show their changes together, the oldest one's first parent against the
    /// newest; else two rows show `comparePair`'s diff. Nil for any other selection (a stash or the WIP row among more
    /// than two rows, commits off one chain, a chain down to a root commit).
    static func combinedDiff(_ session: RepoSession) -> RepoSession.CombinedDiff? {
        let items = session.graphSelection
        guard items.count > 1 else { return nil }
        if let log = session.log.value {
            let indices = items.compactMap { item -> Int? in
                guard case .commit(let hash) = item, let index = log.commitIndex[hash],
                      log.commits.indices.contains(index), log.commits[index].hash == hash
                else { return nil }
                return index
            }
            if indices.count == items.count {
                let commits = indices.sorted().map { log.commits[$0] }
                let isChain = zip(commits, commits.dropFirst()).allSatisfy { $0.parents.first == $1.hash }
                if isChain, let base = commits.last?.parents.first {
                    return .init(base: base, head: commits[0].hash, isRange: true)
                }
            }
        }
        return comparePair(session).map { .init(base: $0.base, head: $0.head, isRange: false) }
    }

    /// The local branches, remote branches and tags at `hash`, in the badge column's order.
    private static func refItems(at hash: String, refs: Refs?) -> [SidebarItem] {
        guard let refs else { return [] }
        return refs.localBranches.filter { $0.commit == hash }.map { .local($0.name) }
            + refs.remoteBranches.filter { $0.commit == hash }.map { .remote($0.name) }
            + refs.tags.filter { ($0.commit ?? $0.target) == hash }.map { .tag($0.name) }
    }

    // MARK: Refs

    /// The menu of a graph badge: its ref's menu (grouped), then its commit's, without what the ref's part already has
    /// (its own checkout and its submenu), and without "Interactive Rebase from Here…" when it cannot run (the ref is
    /// off the current branch). One "AI" submenu, before Reveal in Finder: a local branch's items, then the commit's.
    static func badge(_ ref: SidebarItem, on item: GraphItem, session: RepoSession) -> [MenuEntry] {
        guard case .commit(let hash) = item else {
            return self.ref(ref, session, grouped: true) + revealBranch(of: ref, session)
        }
        let isAI = { (entry: MenuEntry) -> Bool in
            if case .submenu = entry.kind { entry.title == "AI" } else { false }
        }
        let refEntries = self.ref(ref, session, grouped: true).filter { !isAI($0) }
        let branchAI: [AITarget] = if case .local(let name) = ref { [aiBranch(name, session)] } else { [] }
        // Reveal in Finder ends the menu.
        let reveal = aiMenu(branchAI + [aiCommit(hash, session)], extra: catchUpEntries(hash, session))
            + revealBranch(of: ref, session)
        let actionTitles = Set(refEntries.compactMap { entry -> String? in
            if case .action = entry.kind { entry.title } else { nil }
        })
        let commitEntries = commit(hash, session, onBadge: true).filter { entry in
            switch entry.kind {
            case .action:
                !actionTitles.contains(entry.title)
                    && !(entry.title == "Interactive Rebase from Here…" && !entry.isEnabled)
            case .submenu, .lazySubmenu: entry.title != ref.menuTitle && !isAI(entry)
            case .separator: true
            }
        }
        // One Copy submenu, at the top: the ref's copies, then the commit's.
        let isCopy = { (entry: MenuEntry) -> Bool in
            if case .submenu = entry.kind { entry.title == "Copy" } else { false }
        }
        guard let refCopy = refEntries.first(where: isCopy), case .submenu(let refCopies) = refCopy.kind,
              let commitCopy = commitEntries.first(where: isCopy), case .submenu(let commitCopies) = commitCopy.kind
        else { return refEntries + [.separator] + commitEntries + reveal }
        return [.submenu("Copy", refCopies + [.separator] + commitCopies), .separator]
            + refEntries.filter { !isCopy($0) } + [.separator] + commitEntries.filter { !isCopy($0) } + reveal
    }

    /// A local branch badge's "Reveal in Finder", after a separator; nothing for another ref.
    private static func revealBranch(of ref: SidebarItem, _ session: RepoSession) -> [MenuEntry] {
        if case .local(let name) = ref { [.separator, revealBranch(name, session)] } else { [] }
    }

    /// A local branch badge's "Reveal in Finder": the folder of the worktree that has it checked out (this repo's or a
    /// linked one). Disabled when no worktree has it, or that worktree's folder is missing.
    private static func revealBranch(_ name: String, _ session: RepoSession) -> MenuEntry {
        let worktree = session.worktrees.value?.first { $0.worktree.branch == "refs/heads/\(name)" }?.worktree
        let reason: String? = if worktree == nil { "\(name) is not checked out in any worktree." }
            else if worktree?.isPrunable == true { "Its worktree folder is missing." } else { nil }
        return .action("Reveal in Finder", enabled: reason == nil, toolTip: reason) {
            if let worktree { NSWorkspace.shared.activateFileViewerSelecting([URL(filePath: worktree.path)]) }
        }
    }

    /// `grouped` (a graph badge): a local branch's pull requests and deletes each in one submenu.
    static func ref(_ item: SidebarItem, _ session: RepoSession, grouped: Bool = false) -> [MenuEntry] {
        switch item {
        case .local(let name): local(name, grouped: grouped, session)
        case .remote(let name): remote(name, session)
        case .tag(let name): tag(name, session)
        }
    }

    private static func local(_ name: String, grouped: Bool = false, _ session: RepoSession) -> [MenuEntry] {
        let current = session.currentBranch
        let isCurrent = name == current
        let branch = session.refIndex.local[name]
        let upstream = branch?.upstream.flatMap { session.refIndex.remote[$0] }
        // Full refs, so a tag of the same name is never taken instead.
        let ref = "refs/heads/\(name)"
        var entries: [MenuEntry] = [
            .action("Checkout \(name)", enabled: !isCurrent) { checkout(.local(name), session) },
            .separator,
        ]
        entries += pull(name, isCurrent: isCurrent, upstream: upstream, session)
        entries += [
            .action("Push \(name)", enabled: session.pushTarget(of: name) != nil) { session.push(branch: name) },
            // Lazy: one entry per remote branch, which the palette leaves out for every other branch.
            .lazySubmenu("Set Upstream", enabled: session.refs.value?.remoteBranches.isEmpty == false) {
                let upstream = session.refIndex.local[name]?.upstream
                return (session.refs.value?.remoteBranches ?? []).map { remote in
                    .action(remote.name, checked: upstream == remote.name) {
                        session.run(.setUpstream(branch: name, upstream: remote.name),
                                    title: "Set the upstream of \(name) to \(remote.name)")
                    }
                }
            },
            .action("Add Worktree for \(name)…") {
                session.worktreeForm = WorktreeForm(source: .branch(name), label: name)
            },
            // In its own group, so it is not lost among Pull / Push. On another branch, first the checked-out
            // branch into it (e.g. a feature branch into main), then this branch into the default branch.
            .separator,
        ]
        var pullRequests: [MenuEntry] = []
        if let current, !isCurrent {
            pullRequests.append(pullRequestEntry(head: .local(current), base: .local(name), session))
        }
        pullRequests.append(pullRequestEntry(head: .local(name), base: nil, session))
        entries += grouped ? group("Create Pull Request", pullRequests, capitalized: true) : pullRequests
        if let current, !isCurrent {
            entries += [.separator] + integrate(name, ref: ref, commit: branch?.commit, into: current,
                                                twoWay: true, session)
        }
        entries += [.separator, .action("Rename \(name)…") { session.dialog = .renameBranch(name) }]
        var deletes: [MenuEntry] = [
            .action("Delete \(name)…", enabled: !isCurrent, destructive: true) {
                session.confirm("Delete branch `\(name)`?",
                                message: "The local branch is deleted; git refuses if it has commits no other branch has.",
                                button: "Delete Branch", write: .deleteBranch(name, force: false),
                                operation: "Delete branch \(name)")
            },
        ]
        if let upstream {
            deletes.append(deleteRemote(upstream, session))
            // Both at the same commit: one click deletes them together.
            if upstream.commit == branch?.commit {
                let short = localName(of: upstream)
                let both = "\(name) and \(upstream.name)"
                deletes.append(.action("Delete \(both)…", enabled: !isCurrent, destructive: true) {
                    session.confirm("Delete `\(name)` and `\(upstream.name)`?",
                                    message: "The local branch is deleted, then `\(short)` is deleted on "
                                        + "`\(upstream.remote)` for everyone. The remote branch cannot be brought back.",
                                    button: "Delete Both",
                                    write: .deleteBranchAndRemote(name, remote: upstream.remote, remoteBranch: short),
                                    operation: "Delete \(both)")
                })
            }
        }
        entries += grouped ? group("Delete", deletes) : deletes
        entries += visibility(ref, canHide: !isCurrent, session)
        entries += aiMenu([aiBranch(name, session)])
        let copies: [MenuEntry] = [.action("Branch Name") { copy(name) }] + (upstream.map { [copyLink(to: $0, session)] } ?? [])
        entries += [.separator, .submenu("Copy", copies)]
        return entries
    }

    /// A local branch's Pull submenu, each pull mode: the checked-out branch pulls as the toolbar does; another branch
    /// is pulled without a checkout (`RepoSession.pullBranch`). Greyed without an upstream.
    private static func pull(_ name: String, isCurrent: Bool, upstream: RemoteBranch?,
                             _ session: RepoSession) -> [MenuEntry] {
        guard let upstream else {
            return [.action("Pull \(name)", enabled: false, toolTip: "\(name) has no upstream.") {}]
        }
        let pull = { (mode: GitOperations.PullMode) in
            isCurrent ? session.pull(mode) : session.pullBranch(name, upstream: upstream, mode: mode)
        }
        return [.submenu("Pull \(name)", [
            .action("Fast-forward if possible") { pull(.fastForward) },
            .action("Fast-forward only") { pull(.fastForwardOnly) },
            .action("Rebase") { pull(.rebase) },
        ])]
    }

    private static func remote(_ name: String, _ session: RepoSession) -> [MenuEntry] {
        let current = session.currentBranch
        let branch = session.refIndex.remote[name]
        let ref = "refs/remotes/\(name)"
        var entries: [MenuEntry] = [
            .action("Checkout \(branch.map { localName(of: $0) } ?? name)") { checkout(.remote(name), session) },
        ]
        if let current {
            entries += integrate(name, ref: ref, commit: branch?.commit, into: current, session)
        }
        // Only a branch of the GitHub remote can be a pull request's head. As on a local branch, first the checked-out
        // branch into this one (pushed first when the host lacks its commits), unless it is this branch's own local
        // branch; then this branch into the default branch.
        if let branch, branch.remote == session.github.api?.remote {
            entries.append(.separator)
            if let current, gitHubBranch(of: .local(current), session) != localName(of: branch) {
                entries.append(pullRequestEntry(head: .local(current), base: .remote(name), session))
            }
            entries.append(pullRequestEntry(head: .remote(name), base: nil, session))
        }
        if let branch {
            entries += [.separator, deleteRemote(branch, session)]
        }
        entries += visibility(ref, canHide: true, session)
        let copies: [MenuEntry] = [.action("Branch Name") { copy(branch.map { localName(of: $0) } ?? name) }]
            + (branch.map { [copyLink(to: $0, session)] } ?? [])
        entries += [.separator, .submenu("Copy", copies)]
        return entries
    }

    /// Merge `name` (full `ref`, tip `commit`) into the checked-out branch `current` (each merge mode; Fast-forward only
    /// fast-forwards `current` to it), rebase `current` onto it (plain or interactive), compare with it.
    /// `twoWay` (a local branch) also offers the other direction next to each: merge `current` into `name` (checked
    /// out first) and fast-forward `name` to `current` (no checkout), e.g. a branch `current` was started from. When
    /// another worktree has `name` checked out, both run inside that worktree instead.
    private static func integrate(_ name: String, ref: String, commit: String?, into current: String,
                                  twoWay: Bool = false, _ session: RepoSession) -> [MenuEntry] {
        let rebaseReason = commit == nil ? "\(name) has no commit." : session.rebaseOntoUnavailableReason()
        let currentRef = "refs/heads/\(current)"
        let other = otherWorktree(holding: name, session)
        let otherReason = other.flatMap(mergeInWorktreeUnavailableReason)
        let otherTip = other.map { otherReason ?? "Runs in worktree \($0.name)" }
        let mergeBack = mergeSubmenu("Merge \(current) into \(name)", enabled: otherReason == nil,
                                     toolTip: otherTip) { mode in
            if let other {
                session.run(.mergeInWorktree(path: other.path, branch: name, revision: currentRef, mode: mode),
                            title: "Merge \(current) into \(name) (in worktree \(other.name))")
            } else {
                session.run(.merge(currentRef, checkoutFirst: name, mode: mode), title: "Merge \(current) into \(name)")
            }
        }
        let fastForwardBack = MenuEntry.action("Fast-forward \(name) to \(current)", enabled: otherReason == nil,
                                               toolTip: otherTip) {
            if let other {
                session.run(.mergeInWorktree(path: other.path, branch: name, revision: currentRef,
                                             mode: .fastForwardOnly),
                            title: "Fast-forward \(name) to \(current) (in worktree \(other.name))")
            } else {
                session.run(.fastForward(name, to: currentRef), title: "Fast-forward \(name) to \(current)")
            }
        }
        return [
            mergeSubmenu("Merge \(name) into \(current)") { mode in
                session.run(.merge(ref, checkoutFirst: nil, mode: mode), title: "Merge \(name) into \(current)")
            },
        ] + (twoWay ? [mergeBack, fastForwardBack] : []) + [
            .action("Rebase \(current) onto \(name)") {
                session.rebase(onto: ref, title: "Rebase \(current) onto \(name)")
            },
            .action("Interactive Rebase \(current) onto \(name)…", enabled: rebaseReason == nil, toolTip: rebaseReason) {
                if let commit { session.openInteractiveRebase(onto: commit, name: name) }
            },
            .action("Compare with Current Branch") {
                session.selectCompare(base: "refs/heads/\(current)", head: ref)
            },
        ]
    }

    /// `entries` as one submenu `title`, each child's title without its leading "`title` " (the next letter
    /// `capitalized` or not); a single entry stays as it is.
    private static func group(_ title: String, _ entries: [MenuEntry], capitalized: Bool = false) -> [MenuEntry] {
        guard entries.count > 1 else { return entries }
        return [.submenu(title, entries.map { entry in
            var entry = entry
            if entry.title.hasPrefix(title + " ") {
                let rest = entry.title.dropFirst(title.count + 1)
                entry.title = capitalized ? rest.prefix(1).uppercased() + rest.dropFirst() : String(rest)
            }
            return entry
        })]
    }

    /// A "Merge X into Y" submenu's choices: the item's title, the palette row's suffix, the mode.
    nonisolated static let mergeChoices: [(title: String, palette: String, mode: GitOperations.MergeMode)] = [
        ("Fast-forward if possible", "fast-forward if possible", .fastForward),
        ("Fast-forward only", "fast-forward only", .fastForwardOnly),
        ("Always create a merge commit (no fast-forward)", "always create a merge commit", .noFastForward),
    ]

    /// Whether a menu title is a "Merge X into Y" submenu's.
    nonisolated static func isMergeSubmenu(_ title: String) -> Bool {
        title.hasPrefix("Merge ") && title.contains(" into ")
    }

    /// `enabled`/`toolTip` go on each choice: a submenu has neither, and the palette reads its choices'.
    private static func mergeSubmenu(_ title: String, enabled: Bool = true, toolTip: String? = nil,
                                     merge: @escaping @MainActor (GitOperations.MergeMode) -> Void) -> MenuEntry {
        .submenu(title, mergeChoices.map { choice in
            .action(choice.title, enabled: enabled, toolTip: toolTip) { merge(choice.mode) }
        })
    }

    /// The other worktree that has the local branch `name` checked out; nil when none (or the list is not read yet).
    private static func otherWorktree(holding name: String, _ session: RepoSession) -> WorktreeInfo? {
        session.worktrees.value?.first { !$0.isCurrent && $0.worktree.branch == "refs/heads/\(name)" }
    }

    /// The last remote URL `webLink` parsed: the palette asks for the link of every remote branch, thousands with the
    /// same URL. Only what the URL's text gives, so it never goes stale.
    private static var lastParsedRemote: (url: String, remote: RemoteURL?, accountHost: String?)?

    private static func parsedRemote(_ url: String) -> (url: String, remote: RemoteURL?, accountHost: String?) {
        if let last = lastParsedRemote, last.url == url { return last }
        let parsed = (url: url, remote: RemoteURL(url), accountHost: HostingStore.accountHost(forRemoteURL: url))
        lastParsedRemote = parsed
        return parsed
    }

    /// The web page of `target` (a branch, a commit) of the repository `remote`'s URL names: the connected provider's
    /// page when `remote` is its remote, else in GitLab's (or Azure DevOps') URL layout when the profile has such an
    /// account on the remote's host (`HostingStore.accountHost(forRemoteURL:)`), else in GitHub's; nil when the URL
    /// names no host/owner/repo.
    private static func webLink(remote: String, _ target: HostedWebTarget, _ session: RepoSession) -> String? {
        if let api = session.github.api, api.remote == remote {
            return api.client.webURL(target, in: api.repository)?.absoluteString
        }
        guard let url = session.remotes.first(where: { $0.name == remote })?.url else { return nil }
        let parsed = parsedRemote(url)
        let account = parsed.accountHost.flatMap { session.profile?.account(forHost: $0) }
        if let account, account.kind == .azureDevOps {
            // As GitLab's below: no request, no token.
            guard let repo = AzureDevOpsClient.repository(fromRemoteURL: url) else { return nil }
            return AzureDevOpsClient(token: { _ in throw HostingError.unauthorized }).webURL(target, in: repo)?
                .absoluteString
        }
        if let host = parsed.remote?.host, let account, account.kind == .gitlab {
            // No request is made: the client only lays out the URL, so it gets no token.
            guard let repo = account.kind.repository(fromRemoteURL: url, basePath: account.basePath),
                  let client = try? GitLabClient(host: host, basePath: account.basePath, token: { _ in
                      throw HostingError.unauthorized
                  })
            else { return nil }
            return client.webURL(target, in: repo)?.absoluteString
        }
        guard let repo = parsed.remote,
              repo.segments.count == 2, isSafeSegment(repo.segments[0], extra: "-_"),
              isSafeSegment(repo.segments[1], extra: "-_.")
        else { return nil }
        let path = switch target {
        case .repository: ""
        case .branch(let name): "/tree/" + (name.addingPercentEncoding(withAllowedCharacters: .urlPathAllowed) ?? name)
        case .commit(let sha): "/commit/" + sha
        case .pullRequest(let number): "/pull/\(number)"
        case .issue(let number): "/issues/\(number)"
        }
        return "https://\(repo.host)/\(repo.segments[0])/\(repo.segments[1])\(path)"
    }

    /// ASCII letters, digits and `extra`: an owner (`-_`) or repository name (`-_.`) put into a link as it is.
    private static func isSafeSegment(_ text: String, extra: String) -> Bool {
        !text.isEmpty && text.unicodeScalars.allSatisfy {
            $0.isASCII && (CharacterSet.alphanumerics.contains($0) || extra.unicodeScalars.contains($0))
        }
    }

    private static func noWebLink(_ remote: String) -> String {
        "The URL of \(remote) is not a host/owner/repository URL."
    }

    /// Copy › "Link to <remote branch>": its page on the remote's host.
    private static func copyLink(to branch: RemoteBranch, _ session: RepoSession) -> MenuEntry {
        let link = webLink(remote: branch.remote, .branch(localName(of: branch)), session)
        return .action("Link to \(branch.name)", enabled: link != nil,
                       toolTip: link == nil ? noWebLink(branch.remote) : nil) {
            if let link { copy(link) }
        }
    }

    /// The remote a commit's link points at: the connected provider's remote, else `origin`, else the first one.
    private static func linkRemote(_ session: RepoSession) -> String? {
        session.github.api?.remote ?? session.remotes.first { $0.name == "origin" }?.name ?? session.remotes.first?.name
    }

    /// The graph's view of a branch or tag (`ref`, a full ref name): Hide / Show, then for a branch Solo / Unsolo, Pin
    /// to Left / Unpin. A branch hidden as stale shows only once "Hide Stale Branches" is off.
    private static func visibility(
        _ ref: String, canHide: Bool, soloAndPin: Bool = true, _ session: RepoSession
    ) -> [MenuEntry] {
        var entries: [MenuEntry] = [.separator]
        if session.isHidden(ref) {
            let stale = session.view.hideStale && session.isStale(ref) && !session.isPinned(ref)
            entries.append(.action("Show", enabled: !stale,
                                   toolTip: stale ? "Hidden as a stale branch: turn off Hide Stale Branches" : nil) {
                session.show(ref)
            })
        } else if canHide {
            entries.append(.action("Hide") { session.hide(ref) })
        }
        guard soloAndPin else { return entries }
        entries += [
            session.isSoloed(ref) ? .action("Unsolo") { session.unsolo(ref) } : .action("Solo") { session.solo(ref) },
            session.isPinned(ref)
                ? .action("Unpin") { session.unpin(ref) } : .action("Pin to Left") { session.pin(ref) },
        ]
        return entries
    }

    private static func deleteRemote(_ branch: RemoteBranch, _ session: RepoSession) -> MenuEntry {
        let short = localName(of: branch)
        return .action("Delete \(branch.name) from \(branch.remote)…", destructive: true) {
            session.confirm("Delete `\(short)` from the remote `\(branch.remote)`?",
                            message: "The branch is deleted on `\(branch.remote)` for everyone. This cannot be undone from here.",
                            button: "Delete Remote Branch", write: .deleteRemoteBranch(short, remote: branch.remote),
                            operation: "Delete \(branch.name)")
        }
    }

    private static func tag(_ name: String, _ session: RepoSession) -> [MenuEntry] {
        let remotes = session.remotes.map(\.name)
        // Push where the remote is not known to have the tag, Delete where it is not known to lack it.
        let pushRemotes = remotes.filter { session.remoteTags[$0].map { $0[name] != nil } != true }
        let deleteRemotes = remotes.filter { session.remoteTags[$0].map { $0[name] != nil } != false }
        var entries: [MenuEntry] = []
        if pushRemotes.count == 1 {
            entries += [.action("Push \(name) to \(pushRemotes[0])") {
                session.run(.pushTag(name, remote: pushRemotes[0]), title: "Push \(name) to \(pushRemotes[0])")
            }, .separator]
        } else if !pushRemotes.isEmpty {
            entries += [.submenu("Push \(name) to", pushRemotes.map { remote in
                .action(remote) { session.run(.pushTag(name, remote: remote), title: "Push \(name) to \(remote)") }
            }), .separator]
        }
        entries.append(.action("Delete \(name)…", destructive: true) {
            session.confirm("Delete tag `\(name)`?", message: "The local tag is deleted; remotes keep theirs.",
                            button: "Delete Tag", write: .deleteTag(name), operation: "Delete tag \(name)")
        })
        entries += deleteRemotes.map { deleteRemoteTag(name, from: $0, session) }
        entries += visibility("refs/tags/\(name)", canHide: true, soloAndPin: false, session)
        entries += [.separator, .submenu("Copy", [.action("Tag Name") { copy(name) }])]
        return entries
    }

    /// The menu of a tag only `remotes` have (the Tags card's dimmed row): Fetch from each, Delete from each (the
    /// local tag menu's confirm), then Copy › Tag Name.
    static func remoteOnlyTag(_ name: String, remotes: [String], _ session: RepoSession) -> [MenuEntry] {
        var entries: [MenuEntry] = remotes.map { remote in
            .action("Fetch from \(remote)") {
                session.run(.fetchTag(name, remote: remote), title: "Fetch \(name) from \(remote)")
            }
        }
        entries.append(.separator)
        entries += remotes.map { deleteRemoteTag(name, from: $0, session) }
        entries += [.separator, .submenu("Copy", [.action("Tag Name") { copy(name) }])]
        return entries
    }

    /// "Delete <name> from <remote>…": asks first, the tag is deleted there for everyone.
    private static func deleteRemoteTag(_ name: String, from remote: String, _ session: RepoSession) -> MenuEntry {
        .action("Delete \(name) from \(remote)…", destructive: true) {
            session.confirm("Delete tag `\(name)` from the remote `\(remote)`?",
                            message: "The tag is deleted on `\(remote)` for everyone.", button: "Delete Remote Tag",
                            write: .deleteRemoteTag(name, remote: remote), operation: "Delete \(name) from \(remote)")
        }
    }

    /// The Tags card's menu: All Tags, Local Only or Remote Only (the checked one lists), then Check Remote Tags.
    static func tagsView(_ session: RepoSession) -> [MenuEntry] {
        let filter = session.tagsFilter
        return [
            .action("All Tags", checked: filter == .all) { session.tagsFilter = .all },
            .action("Local Only", checked: filter == .localOnly) { session.tagsFilter = .localOnly },
            .action("Remote Only", checked: filter == .remoteOnly) { session.tagsFilter = .remoteOnly },
            .separator,
            .action("Check Remote Tags") { session.checkRemoteTags() },
        ]
    }

    /// The Local and Remote cards' menus: Hide Stale Branches (checked while on), then Show All Branches.
    static func branchView(_ session: RepoSession) -> [MenuEntry] {
        let hideStale = session.view.hideStale
        return [
            .action("Hide Stale Branches", checked: hideStale) { session.setHideStale(!hideStale) },
            .action("Show All Branches", enabled: session.hiddenCount > 0 || session.isSoloActive) { session.showAll() },
        ]
    }

    // MARK: Remotes

    /// The Remote card's menu: Add Remote, then one submenu per remote.
    static func remotes(_ session: RepoSession) -> [MenuEntry] {
        var entries: [MenuEntry] = [.action("Add Remote…") { session.dialog = .addRemote }]
        if !session.remotes.isEmpty {
            entries.append(.separator)
            entries += session.remotes.map { remote in .submenu(remote.name, self.remote(named: remote.name, session)) }
        }
        return entries
    }

    /// One remote's actions: fetch it, rename, set URL, push mirror and remove (both confirmed, naming the remote).
    static func remote(named name: String, _ session: RepoSession) -> [MenuEntry] {
        let url = session.remotes.first { $0.name == name }?.url ?? ""
        return [
            .action("Fetch \(name)") { session.fetch(remote: name) },
            .separator,
            .action("Rename \(name)…") { session.dialog = .renameRemote(name) },
            .action("Set URL…") { session.dialog = .setRemoteURL(name, url: url) },
            .separator,
            .action("Push Mirror to \(name)…", destructive: true) {
                session.confirm("Push a mirror to `\(name)`?",
                                message: "Every branch and tag of `\(name)` (`\(url)`) is replaced by this repository's: refs that do not exist here are deleted on `\(name)`.",
                                button: "Push Mirror", write: .pushMirror(remote: name), operation: "Push mirror to \(name)")
            },
            .action("Remove \(name)…", destructive: true) {
                session.confirm("Remove the remote `\(name)`?",
                                message: "Its remote-tracking branches are deleted here; the repository at `\(url)` is not touched.",
                                button: "Remove Remote", write: .removeRemote(name), operation: "Remove remote \(name)")
            },
            .separator,
            .action("Copy URL") { copy(url) },
        ]
    }

    // MARK: Worktrees

    /// A worktree's menu (its sidebar row, its graph row): open it in a tab, remove it (confirmed; never the main one or
    /// this tab's own; losing its changes only through its own Force Remove item), prune, copy its path, reveal it in Finder.
    static func worktree(_ path: String, _ session: RepoSession) -> [MenuEntry] {
        let info = session.worktrees.value?.first { $0.path == path }
        let name = info?.name ?? URL(filePath: path).lastPathComponent
        let canOpen = info.map { !$0.isCurrent && !$0.worktree.isPrunable } ?? false
        let reason = info.flatMap(removeUnavailableReason)
        var entries: [MenuEntry] = [
            .action("Open in New Tab", enabled: canOpen) {
                session.openWorktree(path)
            },
            .separator,
            .action("Remove \(name)…", enabled: info != nil && reason == nil, destructive: true, toolTip: reason) {
                let branch = info?.worktree.branch.map { " The branch `\(RefBadge.shortBranch($0))` is kept." } ?? ""
                session.confirm("Remove the worktree `\(name)`?",
                                message: "Its folder `\(ProfileLibrary.abbreviated(path))` is deleted.\(branch) Git "
                                    + "refuses when it has uncommitted changes or untracked files.",
                                button: "Remove Worktree", write: .removeWorktree(path, force: false),
                                operation: "Remove worktree \(name)")
            },
        ]
        if let info, info.isDirty, reason == nil {
            entries.append(.action("Force Remove \(name)…", destructive: true) {
                confirmForceRemove(path, name: name, changes: info.changes?.detail, session)
            })
        }
        entries += [.separator] + worktrees(session).dropFirst()
        let missing = info?.worktree.isPrunable ?? false
        entries += [
            .separator,
            .action("Copy Path") { copy(path) },
            .action("Reveal in Finder", enabled: !missing, toolTip: missing ? "Its folder is missing." : nil) {
                NSWorkspace.shared.activateFileViewerSelecting([URL(filePath: path)])
            },
        ]
        return entries
    }

    /// The Worktrees card's menu: Add Worktree, Prune.
    static func worktrees(_ session: RepoSession) -> [MenuEntry] {
        let prunable = session.worktrees.value?.contains { $0.worktree.isPrunable } ?? false
        return [
            .action("Add Worktree…") { session.worktreeForm = WorktreeForm(source: nil, label: nil) },
            .action("Prune Worktrees", enabled: prunable,
                    toolTip: prunable ? nil : "No worktree's folder is missing: nothing to prune.") {
                session.run(.pruneWorktrees, title: "Prune worktrees")
            },
        ]
    }

    // MARK: Submodules

    /// A submodule's menu (its sidebar row, the palette): open it in a tab (once checked out), initialize or update it,
    /// sync its URL, stage its new pointer (once its checkout moved), set its URL or branch, copy its path or URL, reveal
    /// it in Finder, remove it (confirmed). A nested one's pointer and URL live in its parent submodule, so it only opens,
    /// copies and reveals. A path the list does not have gets its items disabled.
    static func submodule(_ path: String, _ session: RepoSession) -> [MenuEntry] {
        let list = session.submodules.value ?? []
        let submodule = list.first { $0.path == path }
        let isNested = SubmoduleDetail.isNested(path, in: list)
        let state = submodule?.state
        let isCheckedOut = if case .checkedOut? = state { true } else { false }
        let isInitialized = if case .notInitialized? = state { false } else { submodule != nil }
        let canWrite = submodule != nil && !isNested
        let nested: String? = isNested ? "A nested submodule: act on it from its parent submodule's tab." : nil
        let verb = isCheckedOut ? "Update" : "Initialize"
        let isMoved = submodule?.isMoved ?? false
        let url = submodule?.url
        return [
            .action("Open in New Tab", enabled: isCheckedOut,
                    toolTip: submodule != nil && !isCheckedOut ? "It has no checkout: initialize it first." : nil) {
                session.openSubmodule(path)
            },
            .separator,
            .action(verb, enabled: canWrite, toolTip: nested) {
                session.run(.updateSubmodules([path], initialize: !isCheckedOut), title: "\(verb) submodule \(path)")
            },
            .action("Sync URL", enabled: canWrite && isInitialized,
                    toolTip: nested ?? (canWrite && !isInitialized ? "Not initialized: nothing to sync." : nil)) {
                session.run(.syncSubmodules([path]), title: "Sync submodule URL \(path)")
            },
            .action("Stage New Pointer", enabled: canWrite && isMoved,
                    toolTip: nested ?? (canWrite && isCheckedOut && !isMoved
                        ? "Its checkout is on the recorded commit." : nil)) {
                session.run(.stage([path]), title: "Stage submodule pointer \(path)")
            },
            .separator,
            .action("Set URL…", enabled: canWrite, toolTip: nested) { session.dialog = .setSubmoduleURL(path) },
            .action("Set Branch…", enabled: canWrite, toolTip: nested) { session.dialog = .setSubmoduleBranch(path) },
            .separator,
            .submenu("Copy", [
                .action("Path") { copy(path) },
                .action("URL", enabled: url != nil, toolTip: url == nil ? "No URL in .gitmodules." : nil) {
                    copy(url ?? "")
                },
            ]),
            .action("Reveal in Finder", enabled: submodule != nil) {
                Task {
                    guard let url = await session.submoduleURL(path) else { return }
                    NSWorkspace.shared.activateFileViewerSelecting([url])
                }
            },
            .separator,
            .action("Remove…", enabled: canWrite, destructive: true, toolTip: nested) {
                confirmRemoveSubmodule(path, session)
            },
        ]
    }

    /// The Submodules card's menu and the repo menu's Submodules submenu: add a submodule, update (checking out each
    /// recorded commit) or sync the URLs of every submodule.
    static func submodules(_ session: RepoSession) -> [MenuEntry] {
        let hasSubmodules = session.submodules.value?.isEmpty == false
        let none = hasSubmodules ? nil : "This repository has no submodules."
        return [
            .action("Add Submodule…") { session.dialog = .addSubmodule },
            .separator,
            .action("Update All", enabled: hasSubmodules, toolTip: none) {
                session.run(.updateSubmodules([], initialize: false), title: "Update submodules")
            },
            .action("Sync All", enabled: hasSubmodules, toolTip: none) {
                session.run(.syncSubmodules([]), title: "Sync submodule URLs")
            },
        ]
    }

    /// Removing a submodule (its menu, its detail's Remove…): names what is lost.
    static func confirmRemoveSubmodule(_ path: String, _ session: RepoSession) {
        session.confirm("Remove the submodule `\(path)`?",
                        message: "Its folder, its clone in `.git/modules` and any commits not pushed from it are "
                            + "deleted, and the removal is staged. This cannot be undone.",
                        button: "Remove Submodule", write: .removeSubmodule(path, force: false),
                        operation: "Remove submodule \(path)")
    }

    // MARK: Repository

    /// The repository's own actions (the toolbar's repo menu, the palette): Show Reflog, Optimize Repository
    /// (confirmed; disabled while one runs: it is outside the write lane, so a second one would redo the work or fail on
    /// git's lock), Apply Patch… and Apply Patch from Clipboard (the preview; disabled during an operation), the
    /// Submodules submenu.
    static func repository(_ session: RepoSession) -> [MenuEntry] {
        let operation = "Optimize repository"
        let applyReason = session.repoState?.isOperationInProgress == true ? UndoError.operationInProgress.message : nil
        return [
            .action("Show Reflog") { session.selectTool(.reflog) },
            .action("Optimize Repository…", enabled: !session.running.contains { $0.title == operation }) {
                session.confirm("Optimize the repository?",
                                message: "Writes a commit-graph file so history and the graph load faster in big "
                                    + "repositories. It is safe: no branch, file or change is touched. It can take a "
                                    + "while on a large repository.",
                                button: "Optimize", write: .optimizeRepository, operation: operation,
                                isDestructive: false)
            },
            .separator,
            .action("Apply Patch…", enabled: applyReason == nil, toolTip: applyReason) {
                session.chooseAndPreviewPatch()
            },
            .action("Apply Patch from Clipboard", enabled: applyReason == nil, toolTip: applyReason) {
                session.previewClipboardPatch()
            },
            .separator,
            .submenu("Submodules", submodules(session)),
        ]
    }

    /// A reflog entry's menu: its commit, which may be in no branch any more, checked out (detached, confirmed), a branch
    /// from it, its SHA.
    static func reflog(_ hash: String, _ session: RepoSession) -> [MenuEntry] {
        let short = String(hash.prefix(7))
        let isHead = session.refs.value?.head.commit == hash
        return [
            .action("Checkout This Commit (Detached)…", enabled: !(isHead && session.currentBranch == nil)) {
                confirmDetached(hash, session)
            },
            .action("Create Branch Here…") { session.dialog = .createBranch(from: hash, label: short) },
            .separator,
            .action("Copy SHA") { copy(hash) },
        ]
    }

    /// Why a worktree cannot be removed from this tab; nil when it can.
    private static func removeUnavailableReason(_ info: WorktreeInfo) -> String? {
        if info.worktree.isMain { return "The main worktree cannot be removed." }
        if info.isCurrent { return "This tab's own worktree: remove it from another worktree's tab." }
        if info.worktree.isPrunable { return "Its folder is gone: Prune Worktrees removes its record." }
        if info.worktree.isLocked { return "It is locked: unlock it with git worktree unlock first." }
        return nil
    }

    /// Why a merge cannot run inside another worktree; nil when it can. A lock only blocks prune/move/remove.
    private static func mergeInWorktreeUnavailableReason(_ info: WorktreeInfo) -> String? {
        if info.worktree.isPrunable { return "Its worktree \(info.name) is gone: Prune Worktrees removes its record." }
        if !FileManager.default.fileExists(atPath: info.path) { return "The folder of worktree \(info.name) is missing." }
        return nil
    }

    /// The forced removal, which deletes the worktree's changes with its folder.
    static func confirmForceRemove(_ path: String, name: String, changes: String?, _ session: RepoSession) {
        let what = changes.map { "Its uncommitted changes (\($0)), its untracked files" } ?? "Its uncommitted changes"
        session.confirm("Force remove the worktree `\(name)`?",
                        message: "\(what) and its folder `\(ProfileLibrary.abbreviated(path))` are deleted. This "
                            + "cannot be undone.",
                        button: "Force Remove", write: .removeWorktree(path, force: true),
                        operation: "Force remove worktree \(name)")
    }

    // MARK: Drag and drop

    /// A branch badge dropped on another: merge `source` into `target`, rebase `source` onto `target`, fast-forward
    /// `target` to `source`. A branch that is not checked out is checked out first (merge into it, rebase it); one
    /// another worktree has checked out is merged and fast-forwarded inside that worktree.
    static func drop(_ source: SidebarItem, onto target: SidebarItem, _ session: RepoSession) -> [MenuEntry] {
        guard source != target, let sourceName = source.branchName, let targetName = target.branchName,
              let sourceRef = source.refName, let targetRef = target.refName
        else { return [] }
        let current = session.currentBranch
        let other = targetName == current ? nil : otherWorktree(holding: targetName, session)
        let otherReason = other.flatMap(mergeInWorktreeUnavailableReason)
        let otherTip = other.map { otherReason ?? "Runs in worktree \($0.name)" }
        var entries: [MenuEntry] = []
        if case .local = target {
            entries.append(mergeSubmenu("Merge \(sourceName) into \(targetName)", enabled: otherReason == nil,
                                        toolTip: otherTip) { mode in
                if let other {
                    return session.run(.mergeInWorktree(path: other.path, branch: targetName, revision: sourceRef,
                                                        mode: mode),
                                       title: "Merge \(sourceName) into \(targetName) (in worktree \(other.name))")
                }
                session.run(.merge(sourceRef, checkoutFirst: targetName == current ? nil : targetName, mode: mode),
                            title: "Merge \(sourceName) into \(targetName)")
            })
        }
        if case .local = source {
            entries.append(.action("Rebase \(sourceName) onto \(targetName)") {
                let title = "Rebase \(sourceName) onto \(targetName)"
                if sourceName == current { return session.rebase(onto: targetRef, title: title) }
                session.run(.rebase(onto: targetRef, checkoutFirst: sourceName), title: title)
            })
        }
        if case .local = target {
            // The checked-out branch moves with a journaled fast-forward-only merge, so it can be undone.
            entries.append(.action("Fast-forward \(targetName) to \(sourceName)", enabled: otherReason == nil,
                                   toolTip: otherTip) {
                let title = "Fast-forward \(targetName) to \(sourceName)"
                if let other {
                    return session.run(.mergeInWorktree(path: other.path, branch: targetName, revision: sourceRef,
                                                        mode: .fastForwardOnly),
                                       title: "\(title) (in worktree \(other.name))")
                }
                let write: RepoSession.Write = targetName == current
                    ? .merge(sourceRef, checkoutFirst: nil, mode: .fastForwardOnly) : .fastForward(targetName, to: sourceRef)
                session.run(write, title: title)
            })
        }
        entries += [.separator, pullRequestEntry(head: source, base: target, session)]
        return entries
    }

    // MARK: Pull requests

    /// The branch on the tab's GitHub remote that `item` stands for, by its name there: a remote branch of that remote,
    /// a local branch's upstream on it, or else the remote branch of the same name. nil when it is not on that remote
    /// (or GitHub is not connected): GitHub opens a pull request only from a branch it has.
    static func gitHubBranch(of item: SidebarItem, _ session: RepoSession) -> String? {
        guard let remote = session.github.api?.remote, session.refs.value != nil else { return nil }
        let onRemote = { (name: String?) in
            name.flatMap { session.refIndex.remote[$0] }.flatMap { $0.remote == remote ? $0 : nil }
        }
        switch item {
        case .local(let name):
            let upstream = session.refIndex.local[name]?.upstream
            let branch = onRemote(upstream) ?? onRemote("\(remote)/\(name)")
            return branch.map(localName(of:))
        case .remote(let name):
            return onRemote(name).map(localName(of:))
        case .tag:
            return nil
        }
    }

    /// The menu entry that opens the Create Pull Request form for `head` into `base` (else the default branch). A local
    /// head GitHub lacks, or with commits its branch there lacks, is pushed first ("Push X and Create Pull Request…"):
    /// the form opens once the push went through, never after a refused one. The title names the head when it is not
    /// plain from the menu: with a base, a local branch that is not checked out, or a remote branch.
    static func pullRequestEntry(head: SidebarItem, base: SidebarItem?, _ session: RepoSession) -> MenuEntry {
        let headName = head.branchName ?? ""
        let into = base?.branchName.map { " into \($0)" } ?? ""
        // A remote head is named too: its menu also offers the checked-out branch into it.
        let namesHead = switch head {
        case .local(let name): base != nil || name != session.currentBranch
        case .remote, .tag: true
        }
        let push: RepoSession.Write? = if case .local(let name) = head { pushBeforePullRequest(name, session) } else { nil }
        let reason = createPullRequestUnavailableReason(head: head, base: base, session, pushing: push != nil)
        let noun = session.github.kind.pullRequestNoun.capitalized
        guard let push, case .push(let branch, let remote, let remoteBranch, _, _) = push else {
            return .action("Create \(noun)\(namesHead ? " from \(headName)" : "")\(into)…", enabled: reason == nil, toolTip: reason) {
                openCreatePullRequest(head: head, base: base, session)
            }
        }
        return .action("Push \(headName) and Create \(noun)\(into)…", enabled: reason == nil, toolTip: reason) {
            session.run(push, title: "Push \(branch) to \(remote)/\(remoteBranch ?? branch)") {
                openCreatePullRequest(head: head, base: base, session)
            }
        }
    }

    /// The push the local branch `name` needs before it can head a pull request: to the GitHub remote when GitHub has
    /// no branch for it (setting the upstream when it has none or it is gone), or to its upstream there when it is ahead of it. Nil
    /// when GitHub has all its commits, when its branch there has commits it lacks (that push would be refused), when
    /// its branch there is only a same-name branch that is not its upstream (ahead/behind count against the upstream
    /// only), or without GitHub.
    static func pushBeforePullRequest(_ name: String, _ session: RepoSession) -> RepoSession.Write? {
        guard let remote = session.github.api?.remote,
              let branch = session.refIndex.local[name] else { return nil }
        guard let gitHubName = gitHubBranch(of: .local(name), session) else {
            return .push(branch: name, remote: remote, remoteBranch: nil,
                         setUpstream: branch.upstream == nil || branch.upstreamGone, forceWithLease: nil)
        }
        guard branch.upstream == "\(remote)/\(gitHubName)", branch.ahead > 0, branch.behind == 0 else { return nil }
        return .push(branch: name, remote: remote, remoteBranch: gitHubName, setUpstream: false, forceWithLease: nil)
    }

    /// Why Create Pull Request… is disabled for `head` (into `base`, or the default branch): GitHub not connected, or a
    /// head that is not on the GitHub remote and is not `pushing` there first. nil when it can run.
    static func createPullRequestUnavailableReason(head: SidebarItem, base: SidebarItem?, _ session: RepoSession,
                                                   pushing: Bool = false) -> String?
    {
        guard let remote = session.github.api?.remote else {
            return switch session.github.connection {
            case .resolving: "The account is still connecting."
            case .noRemote where session.hostedRemoteHost == nil:
                "No remote of this repository has a connected account."
            case .notConnected(let account?):
                "\(account.providerName) is not connected for this tab: connect it in Settings › Integrations."
            case .notConnected(nil), .noRemote, .connected:
                "Connect an account" + (session.hostedRemoteHost.map { " for \($0)" } ?? "")
                    + " to this tab's profile in Settings › Integrations."
            }
        }
        let noun = session.github.kind.pullRequestNoun.lowercased()
        guard let headName = head.branchName else { return "Only a branch can be a \(noun)'s head." }
        let headBranch = gitHubBranch(of: head, session)
        if headBranch == nil, !pushing {
            return "Push \(headName) to \(remote) first: the host opens a \(noun) only from a branch it has."
        }
        guard let base else {
            // The form's base is another branch of the GitHub remote: without one, its Base picker is empty.
            let others = session.refs.value?.remoteBranches.filter { $0.remote == remote && localName(of: $0) != headBranch }
            return others?.isEmpty == false ? nil : "\(remote) has no other branch for \(headName) to go into."
        }
        guard let baseBranch = gitHubBranch(of: base, session) else {
            return "\(base.branchName ?? "The target") is not on \(remote): "
                + "a \(noun) goes into a branch the host has."
        }
        return headBranch == baseBranch ? "Both are the same branch on \(remote)." : nil
    }

    /// Opens the Create Pull Request form for `head` (and `base`, else the default branch), by their names on the
    /// hosting remote.
    static func openCreatePullRequest(head: SidebarItem, base: SidebarItem?, _ session: RepoSession) {
        guard let headBranch = gitHubBranch(of: head, session) else { return }
        session.pullRequestForm = PullRequestForm(head: headBranch, base: base.flatMap { gitHubBranch(of: $0, session) })
    }

    // MARK: Checkout

    /// A double-click on a graph row: the commit's local branch when it has exactly one, else the commit itself
    /// (detached, confirmed). Another worktree's WIP row opens that worktree's tab (or switches to it) on its changes.
    /// This worktree's WIP and stash rows do nothing.
    static func activate(_ item: GraphItem, session: RepoSession) {
        if case .worktree(let path) = item { return session.openWorktree(path) }
        guard case .commit(let hash) = item else { return }
        let local = session.refs.value?.localBranches.filter { $0.commit == hash } ?? []
        if local.count == 1 {
            checkout(.local(local[0].name), session)
        } else if session.refs.value?.head != .detached(commit: hash) {
            confirmDetached(hash, session)
        }
    }

    /// Checks out a sidebar or badge ref: a local branch; a remote branch through its local branch (created tracking
    /// it when there is none, brought up to it when it tracks it: `checkout(_:catchingUpTo:_:)`); a tag as a detached
    /// HEAD (confirmed). The toolbar's branch button shows it running (`ActionBarAction.checkout`), wherever it started.
    static func checkout(_ item: SidebarItem, _ session: RepoSession) {
        let refs = session.refs.value
        switch item {
        case .local(let name):
            guard name != session.currentBranch else { return }
            checkoutAskingIfDirty(name: name, session) { .checkoutBranch(name, autostash: $0) }
        case .remote(let name):
            guard let branch = refs?.remoteBranches.first(where: { $0.name == name }) else { return }
            let localName = localName(of: branch)
            if let local = refs?.localBranches.first(where: { $0.upstream == name })
                ?? refs?.localBranches.first(where: { $0.name == localName })
            {
                checkout(local, catchingUpTo: branch, session)
            } else {
                checkoutAskingIfDirty(name: localName, session) {
                    .checkoutTracking(remoteBranch: name, as: localName, autostash: $0)
                }
            }
        case .tag(let name):
            guard let tag = refs?.tags.first(where: { $0.name == name }) else { return }
            confirmDetached(tag.commit ?? tag.target, tag: name, session)
        }
    }

    /// The local branch of a remote branch, checked out (when it is not already) and brought up to it when it tracks
    /// it and is behind: only behind, it is fast-forwarded (before the checkout, which then lands on the new tip);
    /// diverged, the user picks Merge (as Pull "fast-forward if possible" does: a merge commit), Checkout Only, or
    /// Cancel.
    private static func checkout(_ local: LocalBranch, catchingUpTo remote: RemoteBranch, _ session: RepoSession) {
        guard local.upstream == remote.name, local.behind > 0 else { return checkout(.local(local.name), session) }
        let isCurrent = local.name == session.currentBranch
        if local.ahead == 0 {
            let title = "Fast-forward \(local.name) to \(remote.name)"
            if isCurrent {
                return session.run(.merge(remote.refName, checkoutFirst: nil, mode: .fastForwardOnly), title: title)
            }
            return session.run(.fastForward(local.name, to: remote.refName), title: title) {
                checkout(.local(local.name), session)
            }
        }
        let commits = { (count: Int) in "\(count) \(count == 1 ? "commit" : "commits")" }
        session.confirm("`\(local.name)` and `\(remote.name)` have diverged",
                        message: "`\(remote.name)` (1) has \(commits(local.behind)) that `\(local.name)` (2) does not have, "
                            + "and (2) has \(commits(local.ahead)) of its own, so it cannot be fast-forwarded. "
                            + "Merge brings (1) into (2) with a merge commit"
                            + (isCurrent ? "." : "; Checkout Only checks (2) out as it is."),
                        button: isCurrent ? "Merge" : "Checkout & Merge",
                        write: .merge(remote.refName, checkoutFirst: isCurrent ? nil : local.name, mode: .fastForward),
                        operation: "Merge \(remote.name) into \(local.name)", key: isCurrent ? nil : .checkout,
                        isDestructive: false,
                        secondary: isCurrent ? nil : ("Checkout Only", .checkoutBranch(local.name)))
    }

    /// A clean working tree checks out at once. With changes, `PrefKey.autoStash` picks: "always" stashes them first
    /// and puts them back on the branch (`write(true)`), "never" carries them (`write(false)`: git stops when they
    /// conflict and nothing changes), "ask" asks: Stash & Checkout, Carry Changes or Cancel, with "Always do this".
    private static func checkoutAskingIfDirty(
        name: String, _ session: RepoSession, _ write: (_ autostash: Bool) -> RepoSession.Write
    ) {
        let title = "Checkout \(name)"
        let preference = Preferences.defaults.string(forKey: PrefKey.autoStash.rawValue)
        // A moved or edited submodule is not a change the checkout carries: the submodule update deals with it.
        guard session.status.value?.entries.contains(where: { !$0.isSubmodule }) == true, preference != "never" else {
            session.run(write(false), title: title, key: .checkout)
            return
        }
        if preference == "always" { return session.run(write(true), title: title, key: .checkout) }
        session.confirm("Checkout `\(name)` with uncommitted changes?",
                        message: "Stash & Checkout puts your changes in a stash and brings them back on `\(name)`. "
                            + "Carry Changes takes them along as they are; if they conflict with `\(name)`, the "
                            + "checkout stops and nothing changes.",
                        button: "Stash & Checkout", write: write(true), operation: title, key: .checkout,
                        isDestructive: false, secondary: ("Carry Changes", write(false)), asksAlways: true)
    }

    /// The toolbar's branch menu: the local branches (the current one checked), then a Remote Branches submenu, each
    /// checked out as `checkout(_:_:)` does.
    static func branchPicker(_ session: RepoSession) -> [MenuEntry] {
        guard let refs = session.refs.value else { return [] }
        let current = session.currentBranch
        var entries: [MenuEntry] = refs.localBranches.map { branch in
            .action(branch.name, checked: branch.name == current) { checkout(.local(branch.name), session) }
        }
        if !refs.remoteBranches.isEmpty {
            entries += [.separator, .submenu("Remote Branches", refs.remoteBranches.map { branch in
                .action(branch.name) { checkout(.remote(branch.name), session) }
            })]
        }
        return entries
    }

    /// The toolbar's Pull ▾ menu: fetch all, then each pull mode.
    static func pull(_ session: RepoSession) -> [MenuEntry] {
        let enabled = session.currentBranch != nil
        return [
            .action("Fetch All") { session.fetchAll() },
            .separator,
            .action("Pull (fast-forward if possible)", enabled: enabled) { session.pull(.fastForward) },
            .action("Pull (fast-forward only)", enabled: enabled) { session.pull(.fastForwardOnly) },
            .action("Pull (rebase)", enabled: enabled) { session.pull(.rebase) },
        ]
    }

    /// The toolbar's Push ▾ menu: push, or force push with lease (confirmed).
    static func push(_ session: RepoSession) -> [MenuEntry] {
        guard let branch = session.currentBranch, let target = session.pushTarget(of: branch) else { return [] }
        return [
            .action("Push") { session.push(branch: branch, key: .push) },
            .action("Force Push (with lease)…", enabled: target.lease != nil) {
                session.push(branch: branch, force: true, key: .push)
            },
        ]
    }

    /// Confirms a detached checkout of `hash`: a tag by its name (`tag`), a bare commit by its short hash with its
    /// subject in the message, since a hash alone does not say which commit it is.
    private static func confirmDetached(_ hash: String, tag: String? = nil, _ session: RepoSession) {
        let label = tag ?? String(hash.prefix(7))
        var message = "No branch will be checked out; commits made there belong to no branch until you create one."
        if tag == nil, let log = session.log.value, let index = log.commitIndex[hash],
           log.commits.indices.contains(index)
        {
            message = "\"\(log.commits[index].subject)\"\n\n" + message
        }
        session.confirm("Check out \(tag == nil ? "commit" : "tag") `\(label)` as a detached HEAD?",
                        message: message, button: "Checkout", write: .checkoutCommit(hash),
                        operation: "Checkout \(label)", key: .checkout, isDestructive: false)
    }

    /// "Checkout File from This Commit" in a commit's file list (confirmed when the file has local changes), then its
    /// File History and Blame at the commit. A deleted file has only its history, a submodule neither.
    static func checkoutFile(_ file: FileChange, commit: String, session: RepoSession) -> [MenuEntry] {
        let tools = file.isSubmodule ? []
            : fileTools(path: file.path, rev: commit, blame: file.kind != .deleted, session: session)
        guard file.kind != .deleted else { return tools }
        let short = String(commit.prefix(7))
        let write = RepoSession.Write.checkoutFiles([file.path], from: commit)
        return [
            .action("Checkout File from This Commit") {
                let isChanged = session.status.value?.entries.contains { $0.path == file.path } ?? false
                if isChanged {
                    session.confirm("Replace `\(file.name)` with its version from `\(short)`?",
                                    message: "Its staged and unstaged changes are lost.", button: "Checkout File",
                                    write: write, operation: "Checkout \(file.name) from \(short)")
                } else {
                    session.run(write, title: "Checkout \(file.name) from \(short)")
                }
            },
            .separator,
        ] + tools
    }

    /// A stash's file: "Apply This File" (confirmed when the file has local changes), then its File History and Blame
    /// at the stash. Its untracked files come from the stash's untracked-files commit and have no history or blame;
    /// nor does a submodule.
    static func stashFile(_ file: FileChange, stash hash: String, session: RepoSession) -> [MenuEntry] {
        // "View all files" lists the files the stash did not change: nothing of the stash to apply.
        guard file.kind != .unchanged else {
            return fileTools(path: file.path, rev: hash, blame: true, session: session)
        }
        let untracked = file.kind == .untracked
        let write = RepoSession.Write.stashRestoreFile(hash: hash, path: file.path, untracked: untracked)
        let operation = "Apply \(file.name) from stash"
        let apply = MenuEntry.action("Apply This File") {
            let isChanged = session.status.value?.entries.contains { $0.path == file.path } ?? false
            if isChanged {
                session.confirm("Replace `\(file.name)` with its version from the stash?",
                                message: "Its unstaged changes are lost.", button: "Apply File",
                                write: write, operation: operation)
            } else {
                session.run(write, title: operation)
            }
        }
        guard !untracked, !file.isSubmodule else { return [apply] }
        return [apply, .separator]
            + fileTools(path: file.path, rev: hash, blame: file.kind != .deleted, session: session)
    }

    /// "File History" and "Blame" of a tracked file at `rev` (nil: HEAD's history, the working tree's blame), shown in
    /// panel2. `blame` false leaves Blame out (a deleted file has no lines to blame).
    static func fileTools(path: String, rev: String?, blame: Bool = true, session: RepoSession) -> [MenuEntry] {
        let history = MenuEntry.action(
            "File History", image: NSImage.icon("clock.arrow.circlepath", accessibilityDescription: nil)
        ) { session.selectTool(.fileHistory(path: path, rev: rev, follow: false)) }
        guard blame else { return [history] }
        return [
            history,
            .action("Blame", image: NSImage.icon("person.text.rectangle", accessibilityDescription: nil)) {
                session.selectTool(.blame(path: path, rev: rev))
            },
        ]
    }

    // MARK: AI

    /// What one pair of "AI" items acts on. `noun` names it in a submenu of several ("Explain Branch", "Add Branch to
    /// AI Chat"); `reason` disables both items (nothing to explain).
    struct AITarget {
        let noun: String
        var reason: String?
        let explain: @MainActor () -> Void
        let add: @MainActor () -> Void
    }

    /// The "AI" submenu, after a separator: each target's Explain (a new chat that sends at once; disabled with the
    /// set-up hint until a provider is set up), then each one's Add to AI Chat (it only attaches, so it stays enabled).
    /// One target: "Explain" and "Add to AI Chat". `extra` follows after a separator, disabled with the set-up hint
    /// too. Nothing while Settings › AI › Show AI features is off.
    static func aiMenu(_ targets: [AITarget], extra: [MenuEntry] = []) -> [MenuEntry] {
        let setup = AISetup.shared
        guard setup.showFeatures, !targets.isEmpty else { return [] }
        let hint = setup.isReady ? nil : AISetup.setUpHint
        let several = targets.count > 1
        let explains = targets.map { target in
            let reason = target.reason ?? hint
            return MenuEntry.action(several ? "Explain \(target.noun)" : "Explain", enabled: reason == nil,
                                    toolTip: reason, target.explain)
        }
        let adds = targets.map { target in
            MenuEntry.action(several ? "Add \(target.noun) to AI Chat" : "Add to AI Chat", enabled: target.reason == nil,
                             toolTip: target.reason, target.add)
        }
        let extras = extra.map { entry in
            var entry = entry
            if let hint, entry.isEnabled {
                entry.isEnabled = false
                entry.toolTip = hint
            }
            return entry
        }
        return [.separator, .submenu("AI", explains + adds + (extras.isEmpty ? [] : [.separator] + extras))]
    }

    /// "Catch Up From Here…" (the commits above the clicked one) and, when it is one of several selected commits,
    /// "Catch Up on N Commits…" (those commits): the Catch Up sheet, from a commit row or a graph badge.
    private static func catchUpEntries(_ hash: String, _ session: RepoSession) -> [MenuEntry] {
        let commitIndex = session.log.value?.commitIndex
        let index = commitIndex?[hash]
        let reason: String? = if commitIndex == nil { "The graph is still loading." }
            else if index == nil { "This commit is not in the loaded graph." }
            else if index == 0 { "No newer commits above this one." }
            else { nil }
        var entries: [MenuEntry] = [.action("Catch Up From Here…", enabled: reason == nil, toolTip: reason) {
            session.openCatchUp(above: hash)
        }]
        let selection = session.aiSelection
        if selection.count >= 2, selection.contains(hash), let commitIndex {
            let found = selection.filter { commitIndex[$0] != nil }
            if found.count >= 2 {
                entries.append(.action("Catch Up on \(found.count) Commits…") {
                    session.openCatchUp(commits: found)
                })
            }
        }
        return entries
    }

    /// The clicked commit, or the selected commits (`aiSelection`, as one reference) when it is one of several.
    private static func aiCommit(_ hash: String, _ session: RepoSession) -> AITarget {
        let selection = session.aiSelection
        let reference = AIChatReference.commits(selection.count >= 2 && selection.contains(hash) ? selection : [hash])
        return AITarget(noun: "Commit", explain: { session.explainInChat(refs: [reference]) },
                        add: { session.addToAIChat([reference]) })
    }

    /// Local branch `name` against its base (`branchReference`). The card opens in the click; the base may be read off
    /// the main actor first, and a branch without one gets a warning toast.
    private static func aiBranch(_ name: String, _ session: RepoSession) -> AITarget {
        func withReference(_ perform: @escaping @MainActor (AIChatReference) -> Void) {
            session.aiChat.isExpanded = true
            Task {
                guard let reference = await session.branchReference(name) else {
                    session.postToast(.warning("AI Chat", detail: "\(name) has no base branch to compare with."))
                    return
                }
                perform(reference)
            }
        }
        return AITarget(noun: "Branch", explain: { withReference { session.explainInChat(refs: [$0]) } },
                        add: { withReference { session.addToAIChat([$0]) } })
    }

    /// The WIP row's staged and unstaged changes, each off when that part is empty (an unread status leaves both on).
    private static func aiWorkingTree(_ session: RepoSession) -> [AITarget] {
        let status = session.status.value
        return [(true, "Staged", status?.staged.isEmpty), (false, "Unstaged", status?.unstaged.isEmpty)]
            .map { staged, noun, isEmpty in
                let reference = AIChatReference.wip(staged: staged)
                return AITarget(noun: noun, reason: isEmpty == true ? "No \(noun.lowercased()) changes." : nil,
                                explain: { session.explainInChat(refs: [reference]) },
                                add: { session.addToAIChat([reference]) })
            }
    }

    /// A commit's file row (the commit details): the file's change in that commit.
    static func aiFile(path: String, commit hash: String, session: RepoSession) -> [MenuEntry] {
        let reference = AIChatReference.fileInCommit(hash: hash, path: path)
        return aiMenu([AITarget(noun: "File", explain: { session.explainInChat(refs: [reference]) },
                                add: { session.addToAIChat([reference]) })])
    }

    /// The open pull request's page (`pullRequestReference`, built at the click).
    static func aiPullRequest(_ pull: HostedPullRequest, session: RepoSession) -> [MenuEntry] {
        aiMenu([AITarget(noun: "Pull Request",
                         explain: { session.explainInChat(refs: [session.pullRequestReference(pull)]) },
                         add: { session.addToAIChat([session.pullRequestReference(pull)]) })])
    }

    // MARK: DEBUG

    #if DEBUG
    /// DEBUG `-HistqRun "<menu>|<title>[|<title>…][;;<next>…]"`: picks menu items by title and runs them, one step after
    /// the other, as a click would (a confirmation is accepted; forms are not supported). `<menu>` is `wip`,
    /// `commit:<sha>`, `stash:<sha>`, `local:<name>`, `remote:<name>`, `tag:<name>`, `badge:<local|remote|tag>:<name>`
    /// (a graph badge), `remotes`, `file:<sha>:<path>`, `wipfile:<path>` (a WIP file's `editFile` and `wipExtras`),
    /// `stashfile:<sha>:<path>` (a tracked file of a stash), `drop:<local|remote>:<name>><local|remote>:<name>`,
    /// `branches` (the toolbar's branch menu), `repo` (`repository`, the toolbar's repo menu), `reflog:<sha>` (a
    /// reflog entry's menu), `submodule:<path>` (a submodule's menu) or `submodules` (the Submodules card's menu); a
    /// submodule root waits for the submodule list (`RepoSession`'s launch). Each step's outcome goes to
    /// `operations.txt` in the state folder. For QA on fixture copies only.
    static func debugRun(_ spec: String, session: RepoSession) async {
        for step in spec.components(separatedBy: ";;") {
            guard let perform = debugAction(step, session) else {
                debugLog("missing \(step)")
                continue
            }
            perform()
            if let confirmation = session.confirmation {
                session.confirmation = nil
                session.run(confirmation.write, title: confirmation.operation, key: confirmation.key,
                            then: confirmation.afterSuccess)
            }
            while !session.running.isEmpty { try? await Task.sleep(for: .milliseconds(50)) }
            debugLog(session.failure.map { "fail \(step): \($0.message)" } ?? "ok \(step)")
            session.failure = nil
            try? await Task.sleep(for: .milliseconds(300))
        }
        debugLog("done")
    }

    /// DEBUG `-HistqShow "<menu>|<title>[|<title>…]"`: picks one menu item as `-HistqRun` does and runs it, but leaves
    /// the confirmation or form it opens on screen (QA shots of the modals; `-HistqFormName` then submits a form).
    static func debugShow(_ step: String, session: RepoSession) {
        guard let perform = debugAction(step, session) else {
            // What the menu has instead: each top-level title, with why it is off.
            let root = step.components(separatedBy: "|")[0]
            let titles = debugMenu(root, session).filter { !$0.title.isEmpty }
                .map { $0.isEnabled ? $0.title : "\($0.title) [off: \($0.toolTip ?? "")]" }
            return debugLog("missing \(step); has: " + titles.joined(separator: " / "))
        }
        perform()
    }

    /// The enabled action at `<menu>|<title>[|<title>…]`, through its submenus.
    private static func debugAction(_ step: String, _ session: RepoSession) -> (@MainActor () -> Void)? {
        var titles = step.components(separatedBy: "|")
        let root = titles.removeFirst()
        var entries = debugMenu(root, session)
        var found: MenuEntry?
        for (index, title) in titles.enumerated() {
            found = entries.first { $0.title == title }
            if index < titles.count - 1 { entries = found?.children ?? [] }
        }
        guard let found, case .action(let perform) = found.kind, found.isEnabled else { return nil }
        return perform
    }

    private static func debugMenu(_ root: String, _ session: RepoSession) -> [MenuEntry] {
        let parts = root.split(separator: ":", maxSplits: 1).map(String.init)
        let value = parts.count > 1 ? parts[1] : ""
        switch parts.first {
        case "wip": return wip(session)
        case "commit": return commit(value, session)
        case "stash": return stash(value, session)
        case "local": return ref(.local(value), session)
        case "remote": return ref(.remote(value), session)
        case "tag": return ref(.tag(value), session)
        case "badge":
            // `badge:<local|remote|tag>:<name>`: the graph badge's menu, on the ref's commit.
            let parts = value.split(separator: ":", maxSplits: 1).map(String.init)
            guard parts.count == 2, let refs = session.refs.value else { return [] }
            let name = parts[1]
            let (item, hash): (SidebarItem, String?) = switch parts[0] {
            case "local": (.local(name), refs.localBranches.first { $0.name == name }?.commit)
            case "remote": (.remote(name), refs.remoteBranches.first { $0.name == name }?.commit)
            default: (.tag(name), refs.tags.first { $0.name == name }.map { $0.commit ?? $0.target })
            }
            guard let hash else { return [] }
            return badge(item, on: .commit(hash), session: session)
        case "remotes": return remotes(session)
        case "pull": return pull(session)
        case "push": return push(session)
        case "branches": return branchPicker(session)
        case "worktrees": return worktrees(session)
        case "repo": return repository(session)
        case "reflog": return reflog(value, session)
        case "submodules": return submodules(session)
        case "submodule": return submodule(value, session)
        case "worktree":
            // By folder name or path.
            let info = session.worktrees.value?.first { $0.name == value || $0.path == value }
            return worktree(info?.path ?? value, session)
        case "file":
            let file = value.split(separator: ":", maxSplits: 1).map(String.init)
            guard file.count == 2 else { return [] }
            return checkoutFile(FileChange(kind: .modified, path: file[1]), commit: file[0], session: session)
                + aiFile(path: file[1], commit: file[0], session: session)
        case "wipfile":
            let entry = session.status.value?.entries.first { $0.path == value }
            let untracked = entry?.kind == .untracked
            let file = FileChange(kind: untracked ? .untracked : .modified, path: value, originalPath: entry?.originalPath)
            return editFile(file, session: session) + wipExtras(file, untracked: untracked, session: session)
        case "stashfile":
            let file = value.split(separator: ":", maxSplits: 1).map(String.init)
            guard file.count == 2 else { return [] }
            return stashFile(FileChange(kind: .modified, path: file[1]), stash: file[0], session: session)
        case "drop":
            let ends = value.components(separatedBy: ">").map(debugItem)
            guard ends.count == 2, let source = ends[0], let target = ends[1] else { return [] }
            return drop(source, onto: target, session)
        default: return []
        }
    }

    private static func debugItem(_ text: String) -> SidebarItem? {
        let parts = text.split(separator: ":", maxSplits: 1).map(String.init)
        guard parts.count == 2 else { return nil }
        return parts[0] == "local" ? .local(parts[1]) : parts[0] == "remote" ? .remote(parts[1]) : nil
    }

    /// Appends a line to `operations.txt` in the state folder (also the palette's `-HistqPaletteRun`).
    static func debugLog(_ line: String) {
        let url = StatePaths.root.appending(path: "operations.txt", directoryHint: .notDirectory)
        let data = Data((line + "\n").utf8)
        if let handle = try? FileHandle(forWritingTo: url) {
            _ = try? handle.seekToEnd()
            try? handle.write(contentsOf: data)
            try? handle.close()
        } else {
            try? data.write(to: url)
        }
    }
    #endif

    // MARK: Helpers

    /// `origin/feature/x` → `feature/x`.
    static func localName(of branch: RemoteBranch) -> String {
        String(branch.name.dropFirst(branch.remote.count + 1))
    }

    static func copy(_ text: String) {
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(text, forType: .string)
    }
}

extension RefBadge {
    /// The ref a badge stands for; nil for a detached HEAD.
    var sidebarItem: SidebarItem? {
        switch kind {
        case .branch(let isLocal, _, _): isLocal ? .local(name) : .remote(name)
        case .tag: .tag(name)
        case .head, .worktree: nil
        }
    }
}

extension RefBadge {
    /// `refs/heads/wt` → `wt`.
    static func shortBranch(_ ref: String) -> String {
        ref.hasPrefix("refs/heads/") ? String(ref.dropFirst("refs/heads/".count)) : ref
    }
}

extension SidebarItem {
    /// A branch's name (`main`, `origin/main`); nil for a tag.
    var branchName: String? {
        switch self {
        case .local(let name), .remote(let name): name
        case .tag: nil
        }
    }

    /// The full ref of a branch (`refs/heads/main`, `refs/remotes/origin/main`).
    var refName: String? {
        switch self {
        case .local(let name): "refs/heads/\(name)"
        case .remote(let name): "refs/remotes/\(name)"
        case .tag: nil
        }
    }

    var menuTitle: String {
        switch self {
        case .local(let name): "Branch \(name)"
        case .remote(let name): "Remote Branch \(name)"
        case .tag(let name): "Tag \(name)"
        }
    }
}

extension GitOperations.ResetMode {
    static let allModes: [GitOperations.ResetMode] = [.soft, .mixed, .hard]

    var menuTitle: String {
        switch self {
        case .soft: "Soft"
        case .mixed: "Mixed"
        case .hard: "Hard"
        }
    }
}
