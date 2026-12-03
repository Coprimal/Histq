// The app side of the keyboard shortcut registry: the user's overrides from `PrefKey.keyboardShortcuts`, and the maps
// from a command's keys to SwiftUI shortcuts, menu items, key events and help text. Views that read it update live.
import AppKit
import HistqCore
import Observation
import SwiftUI

@Observable
@MainActor
final class ShortcutStore {
    static let shared = ShortcutStore()

    private(set) var bindings: ShortcutBindings

    /// Run after every change, for what SwiftUI doesn't observe (the main menu's key equivalents).
    @ObservationIgnored private var observers: [@MainActor () -> Void] = []

    /// Drops the stored keys the Settings page would refuse (a hand-edited plist binding ⌘C or a bare menu key, any
    /// In Context override); a command left with none of its own falls back to its defaults. Malformed entries never get past
    /// `ShortcutBindings`. Written back with the next change.
    private init() {
        let stored = Preferences.defaults.dictionary(forKey: PrefKey.keyboardShortcuts.rawValue) as? [String: [String]]
        var bindings = ShortcutBindings(overrides: stored ?? [:])
        for command in ShortcutCommand.allCases where bindings.isOverridden(command) {
            // In Context keys never change, not even to none.
            if command.scope == .context {
                bindings.reset(command)
                continue
            }
            let combos = bindings.combos(command)
            let kept = combos.filter { bindings.refusal(for: $0, command: command) == nil }
            guard kept.count != combos.count else { continue }
            if kept.isEmpty { bindings.reset(command) } else { bindings.set(kept, for: command) }
        }
        self.bindings = bindings
    }

    /// The command's keys: the first is the one shown, the rest are hidden alternates.
    func combos(_ id: ShortcutCommand) -> [KeyCombo] {
        bindings.combos(id)
    }

    /// The shown key ("⌘↩"), or nil when the command has none.
    func display(_ id: ShortcutCommand) -> String? {
        combos(id).first?.display
    }

    /// A help tooltip with the key: "Commit (⌘↩)", or just the title when the command has none.
    func help(_ title: String, _ id: ShortcutCommand) -> String {
        display(id).map { "\(title) (\($0))" } ?? title
    }

    /// The first key as a SwiftUI shortcut; nil when unbound. An F-key is AppKit's function-key character, as
    /// SwiftUI's own arrows and Home are.
    func swiftUI(_ id: ShortcutCommand) -> KeyboardShortcut? {
        guard let combo = combos(id).first else { return nil }
        let key: KeyEquivalent
        switch combo.key {
        case "return": key = .return
        case "tab": key = .tab
        case "up": key = .upArrow
        case "down": key = .downArrow
        case "left": key = .leftArrow
        case "right": key = .rightArrow
        case "delete": key = .delete
        case "escape": key = .escape
        case "space": key = .space
        default:
            let character = combo.isFunctionKey ? combo.menuKeyEquivalent.first : combo.key.first
            guard combo.key.count == 1 || combo.isFunctionKey, let character else { return nil }
            key = KeyEquivalent(character)
        }
        var modifiers: EventModifiers = []
        if combo.modifiers.contains(.command) { modifiers.insert(.command) }
        if combo.modifiers.contains(.shift) { modifiers.insert(.shift) }
        if combo.modifiers.contains(.option) { modifiers.insert(.option) }
        if combo.modifiers.contains(.control) { modifiers.insert(.control) }
        return KeyboardShortcut(key, modifiers: modifiers)
    }

    /// Whether a key-down event is one of the command's keys. Only ⌘⇧⌥⌃ count (caps lock, fn and the numeric pad flag
    /// are ignored).
    func matches(_ id: ShortcutCommand, event: NSEvent) -> Bool {
        guard let characters = event.charactersIgnoringModifiers,
              let combo = KeyCombo(characters: characters, modifiers: Self.modifiers(event.modifierFlags))
        else { return false }
        return combos(id).contains(combo)
    }

    /// Sets the menu item's key equivalent and mask from the command's first key, or clears them when it has none.
    func apply(_ id: ShortcutCommand, to item: NSMenuItem) {
        guard let combo = combos(id).first else {
            item.keyEquivalent = ""
            item.keyEquivalentModifierMask = []
            return
        }
        item.keyEquivalent = combo.menuKeyEquivalent
        item.keyEquivalentModifierMask = Self.flags(combo.menuModifiers)
    }

    func set(_ combos: [KeyCombo], for id: ShortcutCommand) {
        bindings.set(combos, for: id)
        save()
    }

    func clear(_ id: ShortcutCommand) {
        bindings.clear(id)
        save()
    }

    func reset(_ id: ShortcutCommand) {
        bindings.reset(id)
        save()
    }

    func resetAll() {
        bindings.resetAll()
        save()
    }

    /// Runs `body` after every change of the keys.
    func observe(_ body: @escaping @MainActor () -> Void) {
        observers.append(body)
    }

    /// Writes the overrides (no key when there are none), then tells the observers.
    private func save() {
        let plist = bindings.plist
        if plist.isEmpty {
            Preferences.defaults.removeObject(forKey: PrefKey.keyboardShortcuts.rawValue)
        } else {
            Preferences.defaults.set(plist, forKey: PrefKey.keyboardShortcuts.rawValue)
        }
        for body in observers {
            body()
        }
    }

    /// The registry's modifiers of an event's flags (⌘⇧⌥⌃ only).
    static func modifiers(_ flags: NSEvent.ModifierFlags) -> KeyModifiers {
        let flags = flags.intersection(.deviceIndependentFlagsMask)
        var modifiers: KeyModifiers = []
        if flags.contains(.command) { modifiers.insert(.command) }
        if flags.contains(.shift) { modifiers.insert(.shift) }
        if flags.contains(.option) { modifiers.insert(.option) }
        if flags.contains(.control) { modifiers.insert(.control) }
        return modifiers
    }

    /// The AppKit modifier mask for a combo's modifiers (a menu item's `keyEquivalentModifierMask`).
    static func flags(_ modifiers: KeyModifiers) -> NSEvent.ModifierFlags {
        var flags: NSEvent.ModifierFlags = []
        if modifiers.contains(.command) { flags.insert(.command) }
        if modifiers.contains(.shift) { flags.insert(.shift) }
        if modifiers.contains(.option) { flags.insert(.option) }
        if modifiers.contains(.control) { flags.insert(.control) }
        return flags
    }
}
