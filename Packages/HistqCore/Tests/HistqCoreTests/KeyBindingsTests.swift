// Core tests for the keyboard shortcut registry (task 1.3): a combo reads the same from an event, a menu item and the
// plist; overrides fall back to the defaults, keep a cleared list and drop what they can't read; a ⌘/⌃ chord collides
// across scopes while a bare key collides only among table commands, context rows never collide, reserved keys and
// bare menu chords are refused; and the shipped defaults pass their own rules.
import HistqCore
import Testing

struct KeyBindingsTests {
    static func combo(_ stored: String) throws -> KeyCombo {
        try #require(KeyCombo(stored: stored))
    }

    @Test func comboNormalizesBothWays() throws {
        let event = try #require(KeyCombo(characters: "N", modifiers: .command))
        #expect(event.stored == "$@n")
        #expect(event.menuKeyEquivalent == "N")
        #expect(event.menuModifiers == .command)
        #expect(KeyCombo(menuKeyEquivalent: "N", modifiers: .command) == event)

        let plus = try #require(KeyCombo(characters: "+", modifiers: [.shift, .command]))
        #expect(plus == (try Self.combo("@+")))
        #expect(plus.stored == "@+")
    }

    @Test func storedRoundTrip() throws {
        for stored in ["$@n", "^$tab", "@up", "~@j", "^`", "@return", "j"] {
            #expect(try Self.combo(stored).stored == stored)
        }
        #expect(KeyCombo(stored: "") == nil)
        #expect(KeyCombo(stored: "@bogus") == nil)
    }

    @Test func missingOverrideKeepsDefaults() {
        let bindings = ShortcutBindings()
        #expect(bindings.combos(.commit) == ShortcutCommand.commit.defaults)
        #expect(!bindings.isOverridden(.commit))
    }

    @Test func emptyListClearsTheCommand() {
        let bindings = ShortcutBindings(overrides: ["commit": []])
        #expect(bindings.combos(.commit).isEmpty)
        #expect(bindings.isOverridden(.commit))
    }

    @Test func malformedEntryDroppedValidKept() throws {
        let bindings = ShortcutBindings(overrides: ["pull": ["~@p", "@bogus"]])
        #expect(bindings.combos(.pull) == [try Self.combo("~@p")])
        #expect(bindings.plist == ["pull": ["~@p"]])
    }

    @Test func unknownIdDropped() {
        let bindings = ShortcutBindings(overrides: ["noSuchCommand": ["@g"]])
        #expect(bindings.plist.isEmpty)
    }

    @Test func setToDefaultsRemovesTheOverride() throws {
        var bindings = ShortcutBindings()
        bindings.set([try Self.combo("~@p")], for: .commit)
        #expect(bindings.isOverridden(.commit))
        bindings.set(ShortcutCommand.commit.defaults, for: .commit)
        #expect(!bindings.isOverridden(.commit))
    }

    @Test func resetAndResetAllRestoreDefaults() throws {
        var bindings = ShortcutBindings()
        bindings.clear(.commit)
        bindings.set([try Self.combo("~@p")], for: .pull)
        bindings.reset(.commit)
        #expect(bindings.combos(.commit) == ShortcutCommand.commit.defaults)
        #expect(bindings.isOverridden(.pull))
        bindings.resetAll()
        #expect(bindings.combos(.pull) == ShortcutCommand.pull.defaults)
        #expect(bindings.plist.isEmpty)
    }

    @Test func commandChordCollidesAcrossScopes() throws {
        let bindings = ShortcutBindings()
        #expect(bindings.conflict(for: try Self.combo("@l"), excluding: .pull) == .fetchAll)
        #expect(bindings.conflict(for: try Self.combo("@up"), excluding: .pull) == .firstCommit)
    }

    @Test func bareKeyCollidesOnlyAmongTableCommands() throws {
        let bindings = ShortcutBindings()
        #expect(bindings.conflict(for: try Self.combo("s"), excluding: .nextCommit) == .stageFile)
        #expect(bindings.conflict(for: try Self.combo("j"), excluding: .pull) == nil)
    }

    @Test func contextRowsNeverCollide() throws {
        let bindings = ShortcutBindings()
        let commandReturn = try Self.combo("@return")
        #expect(bindings.conflict(for: commandReturn, excluding: .push) == .commit)
        #expect(bindings.conflict(for: commandReturn, excluding: .commit) == nil)
        #expect(bindings.conflict(for: try Self.combo("escape"), excluding: .nextCommit) == nil)
    }

    @Test func reservedAndBareMenuChordsRefused() throws {
        let bindings = ShortcutBindings()
        #expect(bindings.refusal(for: try Self.combo("@c"), command: .pull) != nil)
        #expect(bindings.refusal(for: try Self.combo("g"), command: .pull) != nil)
        #expect(bindings.refusal(for: try Self.combo("~$g"), command: .pull) != nil)
        #expect(bindings.refusal(for: try Self.combo("^g"), command: .pull) == nil)
        #expect(bindings.refusal(for: try Self.combo("f5"), command: .pull) == nil)
        #expect(bindings.refusal(for: try Self.combo("g"), command: .nextCommit) == nil)
    }

    @Test func shippedDefaultsPassTheirOwnRules() {
        let bindings = ShortcutBindings()
        for command in ShortcutCommand.allCases where command.scope != .context {
            for combo in command.defaults {
                #expect(bindings.refusal(for: combo, command: command) == nil, "\(command) \(combo.stored)")
                #expect(bindings.conflict(for: combo, excluding: command) == nil, "\(command) \(combo.stored)")
            }
        }
    }

    @Test func noTwoCommandsShareADefault() {
        let combos = ShortcutCommand.allCases.filter { $0.scope != .context }.flatMap(\.defaults)
        #expect(Set(combos).count == combos.count)
    }
}
