// The AI chat's settings catalog: one row per app-wide switch and choice of Settings › General, Appearance, AI and
// Terminal (the AI may propose a value for it), and one locked row per setting only the user may change (a key, a
// binary Histq runs, a prompt, structured data, a privacy switch, the Profiles / SSH / Integrations pages), which the
// AI can only point to. Each row has a stable id (saved in chats), its Settings location (a `SettingsSearchItem`, so
// Open in Settings scrolls to the row and flashes it as a search result does), its `AISettingDescriptor` for
// `AISettingsTools`, and for a changeable row its read and write of the preference the page uses
// (`Preferences.defaults`, through the page's own special paths: `LayoutPreset.choose`, the file lists' fan-out,
// `SidebarSections.setHidden`).
// Values are the strings the tools pass: "on"/"off", a choice's stored value, numbers as their digits ("12", "10000").
//
// The rows are built once and kept until a preference changes (any write to `Preferences.defaults`, which the AI
// provider's choice is too) or the fonts are listed, so a chat card's redraw during a streaming answer only looks a row
// up; `revision` then bumps, so a card showing a current value redraws with the new one. The AI provider's rows point
// at the active provider's group and the option lists follow the pages (a value set by hand is listed too).
// Nothing is written until `apply`, which decodes the call again through `AISettingsTools.decode` against the rows of
// that moment, and refuses a locked row or a value no longer allowed. The terminal fonts are listed off the main thread (`loadFonts`); Apply checks a font synchronously instead.
import AppKit
import HistqCore

@MainActor
enum AISettingsCatalog {
    /// One catalog row. `read`, `write`, `label` and `canonical` take and give tool values; a locked row has no
    /// `read` or `write`.
    struct Row {
        let descriptor: AISettingDescriptor
        /// Where Settings shows it; group-level (`title` nil) for a whole group.
        let location: SettingsSearchItem
        let read: (@MainActor () -> String)?
        let write: (@MainActor (String) -> Void)?
        /// The value as Settings names it ("Compact", "12 pt", "On").
        var label: @MainActor (String) -> String = { $0 }
        /// The value to write for an allowed one; nil refuses it (an emoji that is not one).
        var canonical: @MainActor (String) -> String? = { $0 }

        var id: String { descriptor.id }
    }

    /// What `apply` changed: the tool values and their labels, before and after.
    struct Change: Equatable {
        let old: String
        let new: String
        let oldLabel: String
        let newLabel: String
    }

    /// The installed monospaced fonts, once `loadFonts` listed them.
    private static var fonts: [MonospacedFont]?
    private static let systemFontTitle = "SF Mono (system)"
    /// The default tab icon's read while it is an uploaded image: never the image's reference.
    private static let imageValue = "image"

    // MARK: - Reading the catalog

    /// Bumped each time the kept rows are dropped; a view that reads `value` redraws after a preference change.
    @Observable @MainActor
    final class Revision {
        fileprivate(set) var value = 0
    }

    static let revision = Revision()
    /// The rows of `rows`, until a preference changes or the fonts are listed.
    private static var keptRows: [Row]?
    private static var defaultsObserver: NSObjectProtocol?

    /// Every row, in the pages' order (General, Appearance, AI, Terminal, then the locked pages).
    static var rows: [Row] {
        if let keptRows { return keptRows }
        observeDefaults()
        let rows = build(fontCandidate: nil)
        #if DEBUG
        checkOnce(rows)
        #endif
        keptRows = rows
        return rows
    }

    /// Drops the kept rows and bumps `revision`.
    private static func dropRows() {
        keptRows = nil
        revision.value &+= 1
    }

    /// Once: any write to `Preferences.defaults` (a Settings page, the palette, Apply, the provider picker) drops the
    /// kept rows, so their options and the provider rows' locations are built again on the next read.
    private static func observeDefaults() {
        guard defaultsObserver == nil else { return }
        defaultsObserver = NotificationCenter.default.addObserver(
            forName: UserDefaults.didChangeNotification, object: Preferences.defaults, queue: .main
        ) { _ in
            MainActor.assumeIsolated { dropRows() }
        }
    }

    static var descriptors: [AISettingDescriptor] { rows.map(\.descriptor) }

    static func row(_ id: String) -> Row? { rows.first { $0.id == id } }

    /// The current value of every changeable row, by id (`AISettingsTools.listOutput`'s `current`).
    static func currentValues() -> [String: String] {
        Dictionary(uniqueKeysWithValues: rows.compactMap { row in row.read.map { (row.id, $0()) } })
    }

    /// Lists the installed monospaced fonts off the main thread, for the terminal font's options in `get_settings`.
    static func loadFonts() async {
        fonts = await TerminalSettings.monospacedFonts()
        dropRows()
    }

    /// The row's current value as Settings shows it; nil for a locked or unknown row.
    static func currentLabel(_ id: String) -> String? {
        guard let row = row(id), let read = row.read else { return nil }
        return row.label(read())
    }

    /// `value` as Settings shows it for row `id` (the card's "→ new"); nil when it can't be applied, so model text
    /// never reaches the card (only a normalized emoji).
    static func label(_ id: String, value: String) -> String? {
        validated(id: id, value: value).map { $0.row.label($0.value) }
    }

    /// The value Apply would write for `value`; nil when it can't be applied (unknown or locked row, value not
    /// allowed).
    static func check(id: String, value: String) -> String? {
        validated(id: id, value: value)?.value
    }

    /// Writes `value` to row `id` after decoding the proposal again (`AISettingsTools.decode`) against the rows of now;
    /// nil when it can't be applied. A value equal to the current one writes nothing, as the page's control would.
    static func apply(id: String, value: String) -> Change? {
        guard let (row, new) = validated(id: id, value: value), let read = row.read, let write = row.write else {
            return nil
        }
        let old = read()
        if old != new { write(new) }
        return Change(old: old, new: new, oldLabel: row.label(old), newLabel: row.label(new))
    }

    /// The changeable row and the canonical value of a `propose_setting_change` for `id` and `value`. The terminal font
    /// row offers only `value` (when it is an installed fixed-pitch font) and the system font here, so Apply never
    /// waits for the font list.
    private static func validated(id: String, value: String) -> (row: Row, value: String)? {
        let rows = id == terminalFontID ? build(fontCandidate: value) : Self.rows
        guard let data = try? JSONEncoder().encode(["setting": id, "value": value]) else { return nil }
        let call = AIToolCall(id: "apply", name: "propose_setting_change",
                              inputJSON: String(decoding: data, as: UTF8.self))
        guard case .success(.propose(let descriptor, let allowed))
                = AISettingsTools.decode(call, rows: rows.map(\.descriptor)),
              let row = rows.first(where: { $0.id == descriptor.id }), row.write != nil,
              let canonical = row.canonical(allowed)
        else { return nil }
        return (row, canonical)
    }

    // MARK: - Rows

    private static let terminalFontID = "terminal_font"

    private static func build(fontCandidate: String?) -> [Row] {
        let defaults = Preferences.defaults
        return [
            // General
            locked("default_profile", "Default Profile", .general, "New tabs", "Default profile"),
            choice("pull", "Pull", .general, "Pull and fetch", "Pull", key: .pullMode,
                   values: GeneralSettings.pullModes, label: GeneralSettings.pullTitle),
            choice("uncommitted_changes", "Uncommitted Changes", .general, "Pull and fetch", "Uncommitted changes",
                   key: .autoStash, values: ["ask", "always", "never"], label: GeneralSettings.autoStashTitle),
            intChoice("fetch_automatically", "Fetch Automatically", .general, "Pull and fetch", "Fetch automatically",
                      key: .autoFetchMinutes, values: GeneralSettings.offeredAutoFetchMinutes,
                      label: { $0 == 0 ? "Off" : "\($0) min" }),
            toggle("prune_on_fetch", "Prune on Fetch", .general, "Pull and fetch", "Prune on fetch",
                   key: .pruneOnFetch),
            toggle("update_submodules_automatically", "Update Submodules Automatically", .general, "Pull and fetch",
                   "Update submodules automatically", key: .autoUpdateSubmodules),
            choice("operation_toasts", "Operation Toasts", .general, "Notifications", "Operation toasts",
                   key: .toastLevel, values: ToastLevel.allCases.map(\.rawValue),
                   label: { ToastLevel(rawValue: $0)?.title ?? $0 }, read: { ToastLevel.current.rawValue }),
            locked("external_merge_tool", "External Merge Tool", .general, "Merge tool", "External merge tool"),
            locked("git_executable", "Git Executable", .general, "Git", "Git executable"),

            // Appearance
            choice("tab_position", "Tab Position", .appearance, "Tabs", "Tab position", key: .tabPosition,
                   values: [TabPosition.top.rawValue, TabPosition.left.rawValue],
                   label: { $0 == TabPosition.left.rawValue ? "Left" : "Top" }),
            defaultTabIcon(),
            defaultIconColor(),
            // Through `LayoutPreset.choose`, as the page and the View menu (Apply writes only a change).
            choice("panel_layout", "Layout", .appearance, "Panels", "Layout", key: .layoutPreset,
                   values: [LayoutPreset.classic, .stacked, .columns, .focus].map(\.rawValue),
                   label: { $0.capitalized }, read: { LayoutPreset.current.rawValue },
                   write: { LayoutPreset(rawValue: $0).map(LayoutPreset.choose) }),
            toggle("card_borders", "Card Borders", .appearance, "Panels", "Card borders", key: .cardBorders),
            choice("commit_avatars", "Commit Avatars", .appearance, "Avatars", "Commit avatars", key: .avatarMode,
                   values: ["generated", "real", "initials", "colored"], label: AppearanceSettings.avatarTitle),
            locked("author_emojis", "Author Emojis", .appearance, "Avatars", "Author emojis"),
            dateFormat(),
            choice("row_height", "Row Height", .appearance, "Commit list", "Row height", key: .rowDensity,
                   values: ["compact", "regular", "comfortable"], label: { $0.capitalized }),
            choice("text_size", "Text Size", .appearance, "Commit list", "Text size", key: .textSize,
                   values: TextSize.allCases.map(\.rawValue), label: { $0.capitalized }),
            choice("commit_order", "Commit Order", .appearance, "Commit list", "Commit order", key: .commitOrder,
                   values: ["date", "branch"], label: { $0 == "branch" ? "By branch" : "By date" }),
            choice("lane_colors", "Lane Colors", .appearance, "Commit list", "Lane colors", key: .laneColors,
                   values: LaneColors.allCases.map(\.rawValue), label: { LaneColors(rawValue: $0)?.title ?? $0 }),
            toggle("fade_other_worktrees", "Fade Other Worktrees", .appearance, "Commit list", "Fade other worktrees",
                   key: .graphFadeOtherWorktrees),
        ] + SidebarSectionID.allCases.map(sidebarSection) + [
            locked("sidebar_order", "Sidebar Order", .appearance, "Sidebar", nil),
            toggle("commit_message_column", "Commit Message Column", .appearance, "Graph columns", "Commit message",
                   key: .graphShowMessage),
            toggle("author_column", "Author Column", .appearance, "Graph columns", "Author", key: .graphShowAuthor),
            toggle("time_column", "Time Column", .appearance, "Graph columns", "Time", key: .graphShowDate),
            // Every card follows the new layout, as the page's `onChange` does.
            choice("file_list_layout", "File List Layout", .appearance, "File lists", "Layout", key: .fileListMode,
                   values: [FileListMode.tree.rawValue, FileListMode.path.rawValue],
                   label: { $0 == FileListMode.path.rawValue ? "Flat" : "Tree" },
                   write: { mode in
                       defaults.set(mode, forKey: PrefKey.fileListMode.rawValue)
                       for card in FileListCard.allCases { defaults.set(mode, forKey: card.key) }
                   }),
            toggle("file_sizes", "File Sizes", .appearance, "File lists", "File sizes", key: .showFileSizes),
            choice("commit_box", "Commit Box", .appearance, "WIP panel", "Commit box", key: .commitBoxPosition,
                   values: ["top", "bottom"], label: { $0.capitalized }),
            choice("staged_card", "Staged Card", .appearance, "WIP panel", "Staged", key: .stagedPosition,
                   values: ["above", "below"], label: { $0.capitalized }),
            choice("diff_default_view", "Diff Default View", .appearance, "Diff", "Default view", key: .diffDefaultMode,
                   values: DiffMode.allCases.map(\.rawValue), label: { DiffMode(rawValue: $0)?.title ?? $0 },
                   read: {
                       let stored = defaults.string(forKey: PrefKey.diffDefaultMode.rawValue) ?? ""
                       return (DiffMode(rawValue: stored) ?? .diff).rawValue
                   }),
            toggle("ignore_whitespace", "Ignore Whitespace", .appearance, "Diff", "Ignore whitespace",
                   key: .diffIgnoreWhitespace),
            doubleChoice("code_font_size", "Code Font Size", .appearance, "Diff", "Code font size", key: .codeFontSize,
                         values: AppearanceSettings.codeFontSizes),
            toggle("wrap_long_lines", "Wrap Long Lines", .appearance, "Diff", "Wrap long lines", key: .diffWrapLines),

            // AI
            toggle("show_ai_features", "Show AI Features", .ai, nil, "Show AI features", key: .aiShowFeatures),
            locked("active_provider", "Active Provider", .ai, "Provider", "Active provider"),
            providerRow("base_url", "Base URL", "Base URL"),
            providerRow("api_key", "API Key", "API key"),
            providerRow("model", "Model", "Model"),
            language("explanations_language", "Explanations Language", "Explanations", key: .aiResponseLanguage),
            language("commit_messages_language", "Commit Messages Language", "Commit messages",
                     key: .aiCommitLanguage),
            toggle("summary_only", "Summary-Only Commit Messages", .ai, "Commit messages", "Summary only",
                   key: .aiCommitSummaryOnly),
            // Its anchor is on the page, without a search index line.
            locked("commit_messages_instructions", "Commit Message Custom Instructions", .ai, "Commit messages",
                   "Custom instructions"),
            locked("explanations_instructions", "Explanation Custom Instructions", .ai, "Explanations",
                   "Custom instructions"),
            locked("read_repository", "Repository Reading in Chat", .ai, "Chat", "Let the chat read the repository"),
            intChoice("catch_up_warning", "Catch Up Warning", .ai, "Chat", "Catch Up warning above",
                      key: .aiCatchUpWarnTokens, values: AISettings.offeredCatchUpWarnTokens,
                      label: { "\($0 / 1_000)k tokens" }),
            locked("conflict_resolution_instructions", "Conflict Resolution Custom Instructions", .ai,
                   "Conflict resolution", "Custom instructions"),
            locked("pull_requests_instructions", "Pull Request Custom Instructions", .ai, "Pull requests",
                   "Custom instructions"),

            // Terminal
            terminalFont(candidate: fontCandidate),
            doubleChoice("terminal_font_size", "Terminal Font Size", .terminal, "Display", "Font size",
                         key: .terminalFontSize, values: TerminalSettings.offeredSizes),
            choice("terminal_cursor", "Terminal Cursor", .terminal, "Display", "Cursor", key: .terminalCursor,
                   values: ["block", "underline", "bar"], label: { $0.capitalized }),
            intChoice("terminal_scrollback", "Terminal Scrollback", .terminal, "Display", "Scrollback",
                      key: .terminalScrollback, values: TerminalSettings.offeredScrollbacks,
                      label: { "\($0.formatted()) lines" }),
            toggle("terminal_bold_text", "Terminal Bold Text", .terminal, "Display", "Bold text",
                   key: .terminalBoldText),
            toggle("open_terminal_with_each_new_tab", "Open Terminal with Each New Tab", .terminal, "New tabs",
                   "Open terminal with each new tab", key: .terminalOpenWithNewTab),
            locked("terminal_shell", "Terminal Shell", .terminal, "Shell", "Shell"),

            // Whole pages
            locked("profiles", "Profiles", .profiles, "Profiles", nil),
            locked("ssh", "SSH", .ssh, "SSH", nil),
            locked("integrations", "Integrations", .integrations, "Accounts", nil),
        ]
    }

    // MARK: - Row builders

    private static func item(_ section: SettingsSection, _ group: String?, _ title: String?) -> SettingsSearchItem {
        SettingsSearchItem(section: section, group: group, title: title)
    }

    private static func locked(_ id: String, _ title: String, _ section: SettingsSection, _ group: String?,
                               _ rowTitle: String?) -> Row
    {
        let location = item(section, group, rowTitle)
        return Row(descriptor: .locked(id: id, title: title, path: location.path), location: location, read: nil,
                   write: nil)
    }

    /// A switch stored as a bool under `key`: "on" / "off".
    private static func toggle(_ id: String, _ title: String, _ section: SettingsSection, _ group: String?,
                               _ rowTitle: String, key: PrefKey) -> Row
    {
        toggle(id, title, item(section, group, rowTitle),
               read: { Preferences.defaults.bool(forKey: key.rawValue) },
               write: { Preferences.defaults.set($0, forKey: key.rawValue) })
    }

    private static func toggle(_ id: String, _ title: String, _ location: SettingsSearchItem,
                               read: @escaping @MainActor () -> Bool,
                               write: @escaping @MainActor (Bool) -> Void) -> Row
    {
        Row(descriptor: AISettingDescriptor(id: id, title: title, path: location.path, kind: .toggle),
            location: location, read: { read() ? "on" : "off" }, write: { write($0 == "on") },
            label: { $0 == "on" ? "On" : "Off" })
    }

    /// A choice of `values`, stored as a string under `key` unless `read` / `write` replace the plain read and write.
    private static func choice(_ id: String, _ title: String, _ section: SettingsSection, _ group: String?,
                               _ rowTitle: String, key: PrefKey, values: [String],
                               label: @escaping @MainActor (String) -> String,
                               read: (@MainActor () -> String)? = nil,
                               write: (@MainActor (String) -> Void)? = nil) -> Row
    {
        let location = item(section, group, rowTitle)
        let options = values.map { AISettingOption(value: $0, label: label($0)) }
        return Row(descriptor: AISettingDescriptor(id: id, title: title, path: location.path, kind: .choice(options)),
                   location: location,
                   read: read ?? { Preferences.defaults.string(forKey: key.rawValue) ?? "" },
                   write: write ?? { Preferences.defaults.set($0, forKey: key.rawValue) },
                   label: label)
    }

    /// A choice of whole numbers, stored as an Int.
    private static func intChoice(_ id: String, _ title: String, _ section: SettingsSection, _ group: String,
                                  _ rowTitle: String, key: PrefKey, values: [Int],
                                  label: @escaping @MainActor (Int) -> String) -> Row
    {
        choice(id, title, section, group, rowTitle, key: key, values: values.map(String.init),
               label: { Int($0).map(label) ?? $0 },
               read: { String(Preferences.defaults.integer(forKey: key.rawValue)) },
               write: { Int($0).map { Preferences.defaults.set($0, forKey: key.rawValue) } })
    }

    /// A choice of point sizes, stored as a Double; a size set by hand is offered too, as the pages do.
    private static func doubleChoice(_ id: String, _ title: String, _ section: SettingsSection, _ group: String,
                                     _ rowTitle: String, key: PrefKey, values: [Double]) -> Row
    {
        let stored = Preferences.defaults.double(forKey: key.rawValue)
        let sizes = values.contains(stored) ? values : (values + [stored]).sorted()
        return choice(id, title, section, group, rowTitle, key: key, values: sizes.map(number),
                      label: { "\($0) pt" },
                      read: { number(Preferences.defaults.double(forKey: key.rawValue)) },
                      write: { Double($0).map { Preferences.defaults.set($0, forKey: key.rawValue) } })
    }

    /// "12" for 12.0, "12.5" for 12.5: locale-free, so a read matches its option.
    private static func number(_ value: Double) -> String {
        value == value.rounded() ? String(Int(value)) : String(value)
    }

    /// Settings › Appearance › Sidebar: one section shown or hidden (`SidebarSections.setHidden`).
    private static func sidebarSection(_ section: SidebarSectionID) -> Row {
        let id = switch section {
        case .local: "sidebar_section_local"
        case .remote: "sidebar_section_remote"
        case .worktrees: "sidebar_section_worktrees"
        case .submodules: "sidebar_section_submodules"
        case .tags: "sidebar_section_tags"
        case .mine: "sidebar_section_my_prs"
        case .reviewRequested: "sidebar_section_review_requested"
        case .allOpen: "sidebar_section_all_open"
        case .assigned: "sidebar_section_issues"
        }
        return toggle(id, "Sidebar Section \(section.title)", item(.appearance, "Sidebar", nil),
                      read: { !SidebarSections.hiddenIDs.contains(section) },
                      write: { SidebarSections.setHidden(section, !$0) })
    }

    /// One emoji, or empty for the book. An uploaded image is never offered: its read is "image", which no proposal
    /// can write, and a proposal of an image reference is refused.
    private static func defaultTabIcon() -> Row {
        let key = PrefKey.defaultTabEmoji.rawValue
        let location = item(.appearance, "Tabs", "Default tab icon")
        let canonical: @MainActor (String) -> String? = { value in
            if value.isEmpty { return "" }
            guard !CustomIcon.isRef(value) else { return nil }
            return TabEmoji.normalized(value)
        }
        return Row(descriptor: AISettingDescriptor(id: "default_tab_icon", title: "Default Tab Icon",
                                                   path: location.path, kind: .text(maxLength: 16)),
                   location: location,
                   read: {
                       let stored = Preferences.defaults.string(forKey: key) ?? ""
                       return CustomIcon.isRef(stored) ? imageValue : stored
                   },
                   write: { Preferences.defaults.set($0, forKey: key) },
                   label: { value in
                       if value.isEmpty { return "None" }
                       return value == imageValue ? "Image" : canonical(value) ?? value
                   },
                   canonical: canonical)
    }

    /// A lane color by name, stored as its index in `ProfileColors.hexes`; "default" (-1) is the tab's text color.
    private static func defaultIconColor() -> Row {
        let names = ProfileColors.hexes.indices.map { TabIcon.colorName($0).lowercased() }
        let key = PrefKey.defaultTabIconColor.rawValue
        return choice("default_icon_color", "Default Icon Color", .appearance, "Tabs", "Default icon color",
                      key: .defaultTabIconColor, values: ["default"] + names,
                      label: { value in names.firstIndex(of: value).map(TabIcon.colorName) ?? "Default" },
                      read: {
                          let index = Preferences.defaults.integer(forKey: key)
                          return names.indices.contains(index) ? names[index] : "default"
                      },
                      write: { Preferences.defaults.set(names.firstIndex(of: $0) ?? -1, forKey: key) })
    }

    /// The page's date formats, plus a format set by hand; each named by today's date in it.
    private static func dateFormat() -> Row {
        let stored = Preferences.defaults.string(forKey: PrefKey.dateFormat.rawValue) ?? ""
        let formats = AppearanceSettings.dateFormats
        return choice("date_format", "Date Format", .appearance, "Commit list", "Date format", key: .dateFormat,
                      values: formats.contains(stored) || stored.isEmpty ? formats : formats + [stored],
                      label: { format in
                          let formatter = DateFormatter()
                          formatter.dateFormat = format
                          return formatter.string(from: .now)
                      })
    }

    /// Settings › AI › Language: a fixed list; an unknown stored value reads as English, as the page shows it.
    private static func language(_ id: String, _ title: String, _ rowTitle: String, key: PrefKey) -> Row {
        choice(id, title, .ai, "Language", rowTitle, key: key, values: AIResponseLanguage.allCases.map(\.rawValue),
               label: { AIResponseLanguage(rawValue: $0)?.displayName ?? $0 },
               read: {
                   (AIResponseLanguage(rawValue: Preferences.defaults.string(forKey: key.rawValue) ?? "") ?? .english)
                       .rawValue
               })
    }

    /// A row of the active provider's group (named after it): a provider without that row (Base URL is the custom
    /// server's only) points at its group.
    private static func providerRow(_ id: String, _ title: String, _ rowTitle: String) -> Row {
        let provider = AISetup.shared.provider
        let hasRow = id != "base_url" || provider == .custom
        return locked(id, title, .ai, provider.displayName, hasRow ? rowTitle : nil)
    }

    /// The installed monospaced fonts (once listed) by family, "" for the system font; the stored font is listed
    /// under its own name when it is not installed (any more), as the page does. With `candidate` (Apply), only the
    /// system font and `candidate`, when it is an installed fixed-pitch font.
    private static func terminalFont(candidate: String?) -> Row {
        let key = PrefKey.terminalFontName.rawValue
        let stored = Preferences.defaults.string(forKey: key) ?? ""
        var names: [String]
        if let candidate {
            names = candidate.isEmpty || !isUsableFont(candidate) ? [] : [candidate]
        } else {
            names = (fonts ?? []).map(\.name)
            if !stored.isEmpty, !names.contains(stored) { names.append(stored) }
        }
        let families = Dictionary((fonts ?? []).map { ($0.name, $0.family) }, uniquingKeysWith: { first, _ in first })
        return choice(terminalFontID, "Terminal Font", .terminal, "Display", "Font", key: .terminalFontName,
                      values: [""] + names,
                      label: { name in
                          if name.isEmpty { return systemFontTitle }
                          return families[name] ?? NSFont(name: name, size: 12)?.familyName ?? name
                      })
    }

    /// An installed font, by its PostScript name as the page stores it (not a family or a hidden face), that draws
    /// every glyph at one width.
    private static func isUsableFont(_ name: String) -> Bool {
        guard !name.hasPrefix("."), let font = NSFont(name: name, size: 12), font.fontName == name else { return false }
        return font.isFixedPitch || font.fontDescriptor.symbolicTraits.contains(.monoSpace)
    }

    // MARK: - DEBUG self-check

    #if DEBUG
    private static var checked = false

    /// Once: ids are unique and every changeable row's location is a line of `SettingsSearchItem.all`, so its reveal
    /// finds the row. A failure logs `catalog error <id>` to ai.log, then stops a debug run.
    private static func checkOnce(_ rows: [Row]) {
        guard !checked else { return }
        checked = true
        var ids = Set<String>()
        for row in rows {
            let place = row.location
            let indexed = row.descriptor.locked || SettingsSearchItem.all.contains {
                $0.section == place.section && $0.group == place.group && $0.title == place.title
            }
            guard ids.insert(row.id).inserted, indexed else {
                AIStub.log("catalog error \(row.id)")
                assertionFailure("AISettingsCatalog: catalog error \(row.id)")
                continue
            }
        }
    }
    #endif
}
