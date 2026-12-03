// The keyboard shortcut registry: key combos, the command catalog with its default keys, and the user's overrides with
// the rules that refuse or flag a new key. One source for the main menu, the commit panel, the graph and diff tables,
// the Settings page and every on-screen hint. AppKit-free: the app maps its events and menu items in and out.

/// The modifier keys of a combo.
public struct KeyModifiers: OptionSet, Hashable, Sendable, Codable {
    public let rawValue: Int

    public init(rawValue: Int) {
        self.rawValue = rawValue
    }

    public static let command = KeyModifiers(rawValue: 1 << 0)
    public static let shift = KeyModifiers(rawValue: 1 << 1)
    public static let option = KeyModifiers(rawValue: 1 << 2)
    public static let control = KeyModifiers(rawValue: 1 << 3)
}

/// One key with its modifiers, always in a canonical form so equal keys compare equal however they were read.
///
/// `key` is a token: a single lowercase character ("k", "1", "=", "+", "/", "`", ",") or a named key (return, tab, up,
/// down, left, right, delete, escape, space, f1…f19). A letter typed with ⇧ is its lowercase letter plus `.shift`.
/// A non-letter character never carries `.shift`: the event already reports the shifted character ("+" from ⇧=,
/// "?" from ⇧/), so ⌘+ is "+" with ⌘, matched whether or not the keyboard needs ⇧ to type it.
public struct KeyCombo: Hashable, Sendable {
    public let modifiers: KeyModifiers
    public let key: String

    /// Every combo goes through here: rejects unknown tokens and drops `.shift` on a non-letter character.
    private init?(token: String, modifiers: KeyModifiers) {
        var modifiers = modifiers
        if Self.named.contains(where: { $0.token == token }) {
            self.key = token
            self.modifiers = modifiers
            return
        }
        guard token.count == 1, token == token.lowercased(), let scalar = token.unicodeScalars.first,
              !(0xF700...0xF8FF).contains(scalar.value),
              !token.unicodeScalars.contains(where: { $0.properties.isWhitespace || $0.properties.generalCategory == .control })
        else { return nil }
        if token.uppercased() == token { modifiers.remove(.shift) }
        self.key = token
        self.modifiers = modifiers
    }

    /// From an event's `charactersIgnoringModifiers` and modifiers. An uppercase letter becomes lowercase plus ⇧;
    /// AppKit's function-key characters (arrows, F1–F19), return, tab, backtab (⇧ added), delete, escape and space
    /// become named tokens. Nil for keys the registry has no token for (forward delete, Home, Page Up…).
    public init?(characters: String, modifiers: KeyModifiers) {
        var modifiers = modifiers
        let scalars = characters.unicodeScalars
        if scalars.count == 1, let scalar = scalars.first {
            let value = scalar.value
            let token: String? = switch value {
            case 0x19: "tab"
            case 0x7F: "delete"
            default: Self.named.first { $0.scalar == value }?.token
            }
            if let token {
                if value == 0x19 { modifiers.insert(.shift) }
                self.init(token: token, modifiers: modifiers)
                return
            }
        }
        let lower = characters.lowercased()
        if lower != characters { modifiers.insert(.shift) }
        self.init(token: lower, modifiers: modifiers)
    }

    /// From an AppKit menu item's key equivalent and modifier mask: the inverse of `menuKeyEquivalent` /
    /// `menuModifiers` ("N" with ⌘ is ⇧⌘N).
    public init?(menuKeyEquivalent: String, modifiers: KeyModifiers) {
        self.init(characters: menuKeyEquivalent, modifiers: modifiers)
    }

    /// The menu item key equivalent: AppKit spells ⇧ on a letter as the uppercase letter, named keys as their
    /// characters.
    public var menuKeyEquivalent: String {
        if let entry = Self.named.first(where: { $0.token == key }) {
            return String(Character(Unicode.Scalar(entry.scalar)!))
        }
        return modifiers.contains(.shift) ? key.uppercased() : key
    }

    /// The menu item modifier mask that goes with `menuKeyEquivalent`: without ⇧ when the uppercase letter carries it.
    public var menuModifiers: KeyModifiers {
        isNamed ? modifiers : modifiers.subtracting(.shift)
    }

    /// How the key reads in menus, hints and Settings: ⌃⌥⇧⌘ then the key ("⇧⌘N", "⌃⇥", "⌘↩", "F5").
    public var display: String {
        var text = ""
        for (modifier, glyph) in Self.modifierGlyphs where modifiers.contains(modifier) {
            text += glyph
        }
        return text + (Self.named.first { $0.token == key }?.glyph ?? key.uppercased())
    }

    /// The plist form: modifier prefix `^` ⌃, `~` ⌥, `$` ⇧, `@` ⌘ in that order, then the token ("$@n", "^tab").
    public var stored: String {
        var text = ""
        for (modifier, prefix) in Self.storedPrefixes where modifiers.contains(modifier) {
            text.append(prefix)
        }
        return text + key
    }

    /// Parses `stored`. The prefix characters are also key characters ("@" alone is the @ key), so a prefix is taken
    /// only while more than one character remains and the prefixes come in canonical order without repeats; the rest
    /// must be a token. Nil for an empty string or an unknown token.
    public init?(stored: String) {
        var rest = Substring(stored)
        var modifiers: KeyModifiers = []
        var next = 0
        while rest.count > 1, let first = rest.first,
              let index = Self.storedPrefixes[next...].firstIndex(where: { $0.prefix == first }) {
            modifiers.insert(Self.storedPrefixes[index].modifier)
            next = index + 1
            rest = rest.dropFirst()
        }
        self.init(token: String(rest), modifiers: modifiers)
    }

    /// ⌘ or ⌃: such a combo works from any focus, so it must be unique across the app.
    public var hasCommandOrControl: Bool {
        !modifiers.isDisjoint(with: [.command, .control])
    }

    public var isFunctionKey: Bool {
        key.count > 1 && key.hasPrefix("f")
    }

    private var isNamed: Bool {
        key.count > 1
    }

    private static let modifierGlyphs: [(KeyModifiers, String)] = [
        (.control, "⌃"), (.option, "⌥"), (.shift, "⇧"), (.command, "⌘"),
    ]

    private static let storedPrefixes: [(modifier: KeyModifiers, prefix: Character)] = [
        (.control, "^"), (.option, "~"), (.shift, "$"), (.command, "@"),
    ]

    /// Named keys with AppKit's character for each (arrows and F-keys are its private-use function-key characters).
    private static let named: [(token: String, scalar: UInt32, glyph: String)] = [
        ("return", 0x0D, "↩"), ("tab", 0x09, "⇥"), ("delete", 0x08, "⌫"), ("escape", 0x1B, "⎋"),
        ("space", 0x20, "Space"), ("up", 0xF700, "↑"), ("down", 0xF701, "↓"), ("left", 0xF702, "←"),
        ("right", 0xF703, "→"),
    ] + (1...19).map { ("f\($0)", 0xF703 + UInt32($0), "F\($0)") }
}

/// Where a command's key works: a menu chord from any focus, a key of the focused graph or diff table, or a fixed key
/// of one view, listed read-only.
public enum ShortcutScope: Sendable {
    case global, table, context
}

/// The Settings page sections.
public enum ShortcutGroup: String, CaseIterable, Sendable {
    case app, file, edit, view, tabs, repository, graph, commit, help, context

    public var title: String {
        switch self {
        case .app: "App"
        case .file: "File"
        case .edit: "Edit"
        case .view: "View"
        case .tabs: "Tabs"
        case .repository: "Repository"
        case .graph: "Graph"
        case .commit: "Commit"
        case .help: "Help"
        case .context: "In Context"
        }
    }
}

/// Every command a key can trigger. Raw values are the stored ids: never rename them, overrides are keyed by them.
/// The case order is the Settings row order.
public enum ShortcutCommand: String, CaseIterable, Sendable {
    case settings, keyboardShortcuts, commandPalette
    case newWindow, newTab, open, clone, applyPatch, applyClipboardPatch, newWorkspace, openWorkspace, saveWorkspaceAs,
         closeWorkspace, save, closeTab, reopenClosedTab, closeWindow
    case find
    case toggleTerminal, toggleSidebar, toggleDetail, toggleTabPosition, layoutClassic, layoutStacked, layoutColumns,
         layoutFocus, resetLayout, zoomIn, zoomOut, actualSize, enterFullScreen
    case nextTab, previousTab, tab1, tab2, tab3, tab4, tab5, tab6, tab7, tab8, tab9
    case fetchAll, pull, push, createBranch, stash, popStash, fileHistory, openInTerminal, showInFinder
    case nextCommit, previousCommit, firstCommit, lastCommit
    case commit, stageAllAndCommit, stageAll, unstageAll, focusCommitMessage, stageFile, unstageFile
    case showOnboarding, checkForUpdates
    case contextEscape, contextCommentSubmit, contextAmendMessage, contextPreviousMatch

    /// Combos no command may take: macOS's own (Quit, Hide, Minimize) and the text editing keys every field needs.
    public static let reserved: [KeyCombo] = ["@q", "@h", "~@h", "@m", "@x", "@c", "@v", "@a", "@z", "$@z", "@y"]
        .map(combo)

    public var title: String {
        switch self {
        case .settings: "Settings…"
        case .keyboardShortcuts: "Keyboard Shortcuts"
        case .commandPalette: "Command Palette…"
        case .newWindow: "New Window"
        case .newTab: "New Tab"
        case .open: "Open…"
        case .clone: "Clone…"
        case .applyPatch: "Apply Patch…"
        case .applyClipboardPatch: "Apply Patch from Clipboard"
        case .newWorkspace: "New Workspace"
        case .openWorkspace: "Open Workspace…"
        case .saveWorkspaceAs: "Save Workspace As…"
        case .closeWorkspace: "Close Workspace"
        case .save: "Save"
        case .closeTab: "Close Tab"
        case .reopenClosedTab: "Reopen Closed Tab"
        case .closeWindow: "Close Window"
        case .find: "Find…"
        case .toggleTerminal: "Toggle Terminal"
        case .toggleSidebar: "Toggle Sidebar"
        case .toggleDetail: "Toggle Detail"
        case .toggleTabPosition: "Toggle Tab Position"
        case .layoutClassic: "Classic Layout"
        case .layoutStacked: "Stacked Layout"
        case .layoutColumns: "Columns Layout"
        case .layoutFocus: "Focus Layout"
        case .resetLayout: "Reset Layout"
        case .zoomIn: "Zoom In"
        case .zoomOut: "Zoom Out"
        case .actualSize: "Actual Size"
        case .enterFullScreen: "Enter Full Screen"
        case .nextTab: "Select Next Tab"
        case .previousTab: "Select Previous Tab"
        case .tab1, .tab2, .tab3, .tab4, .tab5, .tab6, .tab7, .tab8, .tab9: "Select Tab \(rawValue.dropFirst(3))"
        case .fetchAll: "Fetch All"
        case .pull: "Pull"
        case .push: "Push"
        case .createBranch: "Create Branch…"
        case .stash: "Stash"
        case .popStash: "Pop Stash"
        case .fileHistory: "File History…"
        case .openInTerminal: "Open in Terminal"
        case .showInFinder: "Show in Finder"
        case .nextCommit: "Next Commit"
        case .previousCommit: "Previous Commit"
        case .firstCommit: "First Commit"
        case .lastCommit: "Last Commit"
        case .commit: "Commit"
        case .stageAllAndCommit: "Stage All & Commit"
        case .stageAll: "Stage All"
        case .unstageAll: "Unstage All"
        case .focusCommitMessage: "Focus Commit Message"
        case .stageFile: "Stage File"
        case .unstageFile: "Unstage File"
        case .showOnboarding: "Show Onboarding…"
        case .checkForUpdates: "Check for Updates…"
        case .contextEscape: "Close or Go Back"
        case .contextCommentSubmit: "Send Reply / Save Comment"
        case .contextAmendMessage: "Update Commit Message"
        case .contextPreviousMatch: "Previous Match"
        }
    }

    public var group: ShortcutGroup {
        switch self {
        case .settings, .keyboardShortcuts, .commandPalette: .app
        case .newWindow, .newTab, .open, .clone, .applyPatch, .applyClipboardPatch, .newWorkspace, .openWorkspace,
             .saveWorkspaceAs, .closeWorkspace, .save, .closeTab, .reopenClosedTab, .closeWindow: .file
        case .find: .edit
        case .toggleTerminal, .toggleSidebar, .toggleDetail, .toggleTabPosition, .layoutClassic, .layoutStacked,
             .layoutColumns, .layoutFocus, .resetLayout, .zoomIn, .zoomOut, .actualSize, .enterFullScreen: .view
        case .nextTab, .previousTab, .tab1, .tab2, .tab3, .tab4, .tab5, .tab6, .tab7, .tab8, .tab9: .tabs
        case .fetchAll, .pull, .push, .createBranch, .stash, .popStash, .fileHistory, .openInTerminal,
             .showInFinder: .repository
        case .nextCommit, .previousCommit, .firstCommit, .lastCommit: .graph
        case .commit, .stageAllAndCommit, .stageAll, .unstageAll, .focusCommitMessage, .stageFile, .unstageFile: .commit
        case .showOnboarding, .checkForUpdates: .help
        case .contextEscape, .contextCommentSubmit, .contextAmendMessage, .contextPreviousMatch: .context
        }
    }

    public var scope: ShortcutScope {
        switch group {
        case .graph: .table
        case .context: .context
        default: self == .stageFile || self == .unstageFile ? .table : .global
        }
    }

    /// The keys a command has with no override: the first is the one shown, the rest are hidden alternates.
    public var defaults: [KeyCombo] {
        let stored: [String] = switch self {
        case .settings: ["@,"]
        case .keyboardShortcuts: ["@/"]
        case .commandPalette: ["@k", "@p"]
        case .newWindow: ["$@n"]
        case .newTab: ["@t", "@n"]
        case .open: ["@o"]
        case .save: ["@s"]
        case .closeTab: ["@w"]
        case .reopenClosedTab: ["$@t"]
        case .closeWindow: ["$@w"]
        case .find: ["@f"]
        case .toggleTerminal: ["^`"]
        case .toggleSidebar: ["@j"]
        case .toggleDetail: ["~@j"]
        case .layoutFocus: ["~@f"]
        case .zoomIn: ["@=", "@+"]
        case .zoomOut: ["@-"]
        case .actualSize: ["@0"]
        case .enterFullScreen: ["^@f"]
        case .nextTab: ["^tab"]
        case .previousTab: ["^$tab"]
        case .tab1, .tab2, .tab3, .tab4, .tab5, .tab6, .tab7, .tab8, .tab9: ["@" + rawValue.dropFirst(3)]
        case .fetchAll: ["@l"]
        case .createBranch: ["@b"]
        case .fileHistory: ["$@h"]
        case .openInTerminal: ["~@t"]
        case .showInFinder: ["~@o"]
        case .nextCommit: ["j"]
        case .previousCommit: ["k"]
        case .firstCommit: ["@up"]
        case .lastCommit: ["@down"]
        case .commit: ["@return"]
        case .stageAllAndCommit: ["$@return"]
        case .stageAll: ["$@s"]
        case .unstageAll: ["$@u"]
        case .focusCommitMessage: ["$@m"]
        case .stageFile: ["s"]
        case .unstageFile: ["u"]
        case .contextEscape: ["escape"]
        case .contextCommentSubmit, .contextAmendMessage: ["@return"]
        case .contextPreviousMatch: ["$return"]
        default: []
        }
        return stored.map(Self.combo)
    }

    /// The registry's own literals, so a typo traps at once (the core tests read every default).
    private static func combo(_ stored: String) -> KeyCombo {
        guard let combo = KeyCombo(stored: stored) else { preconditionFailure("Bad shortcut literal \(stored)") }
        return combo
    }
}

/// The user's key overrides over the defaults, as stored in the plist: command id → stored combos. A missing id keeps
/// the defaults; an empty list means the user cleared the command's keys.
public struct ShortcutBindings: Equatable, Sendable {
    public private(set) var overrides: [String: [String]]

    /// Drops unknown ids and malformed combos (a file from a newer or hand-edited build). An id left with no combo
    /// only because all of its entries were malformed falls back to the defaults; an explicitly empty list stays.
    public init(overrides: [String: [String]] = [:]) {
        var kept: [String: [String]] = [:]
        for (id, list) in overrides where ShortcutCommand(rawValue: id) != nil {
            let valid = list.compactMap(KeyCombo.init(stored:)).map(\.stored)
            if valid.isEmpty, !list.isEmpty { continue }
            kept[id] = valid
        }
        self.overrides = kept
    }

    public var plist: [String: [String]] {
        overrides
    }

    public func combos(_ command: ShortcutCommand) -> [KeyCombo] {
        guard let list = overrides[command.rawValue] else { return command.defaults }
        return list.compactMap(KeyCombo.init(stored:))
    }

    public func isOverridden(_ command: ShortcutCommand) -> Bool {
        overrides[command.rawValue] != nil
    }

    /// Stores `combos` for the command; keys equal to the defaults drop the override, so later default changes reach it.
    public mutating func set(_ combos: [KeyCombo], for command: ShortcutCommand) {
        if combos == command.defaults {
            overrides.removeValue(forKey: command.rawValue)
        } else {
            overrides[command.rawValue] = combos.map(\.stored)
        }
    }

    public mutating func clear(_ command: ShortcutCommand) {
        set([], for: command)
    }

    public mutating func reset(_ command: ShortcutCommand) {
        overrides.removeValue(forKey: command.rawValue)
    }

    public mutating func resetAll() {
        overrides.removeAll()
    }

    /// Why `combo` can't be given to `command`, or nil when it can. A menu chord needs ⌘, ⌃ or an F-key, else it
    /// would type into text fields; a table key may be bare since it only works with the graph or diff focused.
    public func refusal(for combo: KeyCombo, command: ShortcutCommand) -> String? {
        if command.scope == .context { return "This key can't be changed." }
        if ShortcutCommand.reserved.contains(combo) { return "\(combo.display) is reserved by macOS." }
        if command.scope == .global, !combo.hasCommandOrControl, !combo.isFunctionKey { return "Add ⌘ or ⌃ to this key." }
        return nil
    }

    /// The command that already has `combo`, other than `excluding`. A ⌘/⌃/F-key combo fires from any focus, so it
    /// collides across all scopes; a bare key only works in the tables, so it collides only among table commands.
    /// Read-only context rows never collide: their keys only work inside their own view.
    public func conflict(for combo: KeyCombo, excluding: ShortcutCommand) -> ShortcutCommand? {
        let anywhere = combo.hasCommandOrControl || combo.isFunctionKey
        if !anywhere, excluding.scope != .table { return nil }
        return ShortcutCommand.allCases.first { command in
            command != excluding && command.scope != .context && (anywhere || command.scope == .table)
                && combos(command).contains(combo)
        }
    }
}
