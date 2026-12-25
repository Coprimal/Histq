// The keyboard shortcut registry: key combos, the command catalog with its default keys, and the user's overrides with
// the rules that refuse or flag a new key. One source for the main menu, the commit panel, the graph and diff tables,
// the Settings page and every on-screen hint. The catalog and the rules are the Rust core's
// (core/histq-core/src/shortcuts.rs), with its table for macOS. Here is what AppKit needs, without AppKit itself: the
// app maps its events and menu items in and out.
import Synchronization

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
    /// How the key reads in menus, hints and Settings: ⌃⌥⇧⌘ then the key ("⇧⌘N", "⌃⇥", "⌘↩", "F5").
    public let display: String
    /// The plist form: modifier prefix `^` ⌃, `~` ⌥, `$` ⇧, `@` ⌘ in that order, then the token ("$@n", "^tab").
    public let stored: String

    fileprivate init(_ combo: Combo) {
        modifiers = combo.modifiers
        key = combo.key
        display = combo.display
        stored = combo.stored
    }

    public static func == (one: KeyCombo, other: KeyCombo) -> Bool {
        one.modifiers == other.modifiers && one.key == other.key
    }

    public func hash(into hasher: inout Hasher) {
        hasher.combine(modifiers)
        hasher.combine(key)
    }

    /// A combo made from characters, or that there is none for them.
    private struct Made {
        let token: String
        let modifiers: KeyModifiers
        let combo: KeyCombo?
    }

    /// The last one: a view compares each key event with several commands.
    private static let last = Mutex<Made?>(nil)

    /// Rejects unknown tokens and drops `.shift` on a non-letter character.
    private init?(token: String, modifiers: KeyModifiers) {
        var made = Self.last.withLock { $0 }
        // Not `==`, which takes "é" in one and in two code points for the same: `key` is the token as it came.
        if made?.modifiers != modifiers || made?.token.utf8.elementsEqual(token.utf8) != true {
            let combo = Request(combo: .init(modifiers: modifiers, key: token)).combo("key")
            made = Made(token: token, modifiers: modifiers, combo: combo)
            Self.last.withLock { $0 = made }
        }
        guard let combo = made?.combo else { return nil }
        self = combo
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

    /// Parses `stored`. The prefix characters are also key characters ("@" alone is the @ key), so a prefix is taken
    /// only while more than one character remains and the prefixes come in canonical order without repeats; the rest
    /// must be a token. Nil for an empty string or an unknown token.
    public init?(stored: String) {
        guard let combo = Request(stored: stored).combo("parse") else { return nil }
        self = combo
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

    /// AppKit's character for each named key (arrows and F-keys are its private-use function-key characters).
    private static let named: [(token: String, scalar: UInt32)] = [
        ("return", 0x0D), ("tab", 0x09), ("delete", 0x08), ("escape", 0x1B), ("space", 0x20),
        ("up", 0xF700), ("down", 0xF701), ("left", 0xF702), ("right", 0xF703),
    ] + (1...19).map { ("f\($0)", 0xF703 + UInt32($0)) }
}

/// Where a command's key works: a menu chord from any focus, a key of the focused graph or diff table, or a fixed key
/// of one view, listed read-only.
public enum ShortcutScope: Sendable {
    case global, table, context

    /// By their names in the core.
    fileprivate static let named: [String: ShortcutScope] = ["global": .global, "table": .table, "context": .context]
}

/// The Settings page sections.
public enum ShortcutGroup: String, CaseIterable, Sendable {
    case app, file, edit, view, tabs, repository, graph, commit, help, context

    public var title: String { Catalog.shared.groupTitles[self]! }
}

/// Every command a key can trigger. Raw values are the stored ids: never rename them, overrides are keyed by them.
/// The case order is the Settings row order. The ids and their order are the core's, too.
public enum ShortcutCommand: String, CaseIterable, Sendable {
    case settings, keyboardShortcuts, commandPalette
    case newWindow, newTab, open, clone, applyPatch, applyClipboardPatch, newWorkspace, openWorkspace, saveWorkspaceAs,
         closeWorkspace, save, closeTab, reopenClosedTab, closeWindow
    case find
    case toggleTerminal, toggleSidebar, toggleDetail, toggleTabPosition, layoutClassic, layoutStacked, layoutColumns,
         layoutFocus, resetLayout, zoomIn, zoomOut, actualSize
    case nextTab, previousTab, tab1, tab2, tab3, tab4, tab5, tab6, tab7, tab8, tab9
    case fetchAll, pull, push, createBranch, stash, popStash, fileHistory, openInTerminal, showInFinder
    case nextCommit, previousCommit, firstCommit, lastCommit
    case commit, stageAllAndCommit, stageAll, unstageAll, focusCommitMessage, stageFile, unstageFile
    case showOnboarding, checkForUpdates
    case contextEscape, contextCommentSubmit, contextAmendMessage, contextPreviousMatch

    /// Combos no command may take: macOS's own (Quit, Hide, Minimize) and the text editing keys every field needs.
    public static var reserved: [KeyCombo] { Catalog.shared.reserved }

    public var title: String { entry.title }
    public var group: ShortcutGroup { entry.group }
    public var scope: ShortcutScope { entry.scope }

    /// The keys a command has with no override: the first is the one shown, the rest are hidden alternates.
    public var defaults: [KeyCombo] { entry.defaults }

    private var entry: Catalog.Command { Catalog.shared.commands[self]! }
}

/// The user's key overrides over the defaults, as stored in the plist: command id → stored combos. A missing id keeps
/// the defaults; an empty list means the user cleared the command's keys.
public struct ShortcutBindings: Equatable, Sendable {
    /// By command id, with the combos ready: a view asks for them in every draw.
    private var kept: [String: Override]

    public var overrides: [String: [String]] {
        kept.mapValues(\.stored)
    }

    /// Drops unknown ids and malformed combos (a file from a newer or hand-edited build). An id left with no combo
    /// only because all of its entries were malformed falls back to the defaults; an explicitly empty list stays.
    public init(overrides: [String: [String]] = [:]) {
        struct Reply: Decodable { let overrides: [String: Override.Reply] }
        let reply: Reply = Request(overrides: overrides).send("load")
        kept = reply.overrides.mapValues(Override.init)
    }

    public static func == (one: ShortcutBindings, other: ShortcutBindings) -> Bool {
        one.overrides == other.overrides
    }

    public var plist: [String: [String]] {
        overrides
    }

    public func combos(_ command: ShortcutCommand) -> [KeyCombo] {
        kept[command.rawValue]?.combos ?? command.defaults
    }

    public func isOverridden(_ command: ShortcutCommand) -> Bool {
        kept[command.rawValue] != nil
    }

    /// Stores `combos` for the command; keys equal to the defaults drop the override, so later default changes reach it.
    public mutating func set(_ combos: [KeyCombo], for command: ShortcutCommand) {
        struct Reply: Decodable { let `override`: Override.Reply? }
        let reply: Reply = Request(command: command.rawValue, combos: combos.map(Request.Key.init)).send("set")
        kept[command.rawValue] = reply.override.map(Override.init)
    }

    public mutating func clear(_ command: ShortcutCommand) {
        set([], for: command)
    }

    public mutating func reset(_ command: ShortcutCommand) {
        kept.removeValue(forKey: command.rawValue)
    }

    public mutating func resetAll() {
        kept.removeAll()
    }

    /// Why `combo` can't be given to `command`, or nil when it can. A menu chord needs ⌘, ⌃ or an F-key, else it
    /// would type into text fields; a table key may be bare since it only works with the graph or diff focused.
    public func refusal(for combo: KeyCombo, command: ShortcutCommand) -> String? {
        struct Reply: Decodable { let refusal: String? }
        let reply: Reply = Request(command: command.rawValue, combo: .init(combo)).send("refusal")
        return reply.refusal
    }

    /// The command that already has `combo`, other than `excluding`. A ⌘/⌃/F-key combo fires from any focus, so it
    /// collides across all scopes; a bare key only works in the tables, so it collides only among table commands.
    /// Read-only context rows never collide: their keys only work inside their own view.
    public func conflict(for combo: KeyCombo, excluding: ShortcutCommand) -> ShortcutCommand? {
        struct Reply: Decodable { let command: String? }
        let request = Request(command: excluding.rawValue, combo: .init(combo), overrides: overrides)
        let reply: Reply = request.send("conflict")
        return reply.command.flatMap(ShortcutCommand.init(rawValue:))
    }
}

// MARK: - The calls "shortcuts.*" of histq_core.h

/// What a call sends: "table", and of the others only its own.
private struct Request: Encodable {
    struct Key: Encodable {
        let modifiers: KeyModifiers
        let key: String
    }

    let table = "macos"
    var command: String?
    var stored: String?
    var combo: Key?
    var combos: [Key]?
    var overrides: [String: [String]]?

    func send<Reply: Decodable>(_ call: String) -> Reply {
        RustCore.must { try RustCore.call(CoreMessage("shortcuts." + call, self)) { try $0.decode() } }
    }

    func combo(_ call: String) -> KeyCombo? {
        struct Reply: Decodable { let combo: Combo? }
        let reply: Reply = send(call)
        return reply.combo.map(KeyCombo.init)
    }
}

extension Request.Key {
    fileprivate init(_ combo: KeyCombo) {
        self.init(modifiers: combo.modifiers, key: combo.key)
    }
}

private struct Combo: Decodable {
    let modifiers: KeyModifiers
    let stored: String
    let display: String
    let key: String
}

/// The keys of a command that has no longer its defaults.
private struct Override {
    struct Reply: Decodable {
        let stored: [String]
        let combos: [Combo]
    }

    let stored: [String]
    let combos: [KeyCombo]

    init(_ reply: Reply) {
        stored = reply.stored
        combos = reply.combos.map(KeyCombo.init)
    }
}

/// What never changes, so it is loaded once.
private struct Catalog {
    struct Command {
        let title: String
        let group: ShortcutGroup
        let scope: ShortcutScope
        let defaults: [KeyCombo]
    }

    static let shared = Catalog()

    let groupTitles: [ShortcutGroup: String]
    let commands: [ShortcutCommand: Command]
    let reserved: [KeyCombo]

    private init() {
        struct Reply: Decodable {
            struct Group: Decodable { let id, title: String }
            struct Command: Decodable {
                let id, title, group, scope: String
                let defaults: [Combo]
            }

            let groups: [Group]
            let commands: [Command]
            let reserved: [Combo]
        }
        let reply: Reply = Request().send("catalog")
        guard reply.groups.map(\.id) == ShortcutGroup.allCases.map(\.rawValue),
              reply.commands.map(\.id) == ShortcutCommand.allCases.map(\.rawValue)
        else { fatalError("ShortcutGroup and ShortcutCommand need the ids of the Rust core's catalog, in its order") }
        groupTitles = Dictionary(uniqueKeysWithValues: zip(ShortcutGroup.allCases, reply.groups.map(\.title)))
        let commands = reply.commands.map {
            Command(title: $0.title, group: ShortcutGroup(rawValue: $0.group)!, scope: ShortcutScope.named[$0.scope]!,
                    defaults: $0.defaults.map(KeyCombo.init))
        }
        self.commands = Dictionary(uniqueKeysWithValues: zip(ShortcutCommand.allCases, commands))
        reserved = reply.reserved.map(KeyCombo.init)
    }
}
