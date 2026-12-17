// Ported from KeyBindings.swift at d4ecc67 (its tests, KeyBindingsTests.swift). Core tests for the keyboard shortcut
// registry: a combo reads and writes the Mac's stored strings (the Mac's "^" as Ctrl, written back as "@"); the stored
// overrides drop unknown ids, In Context ids, malformed and refused combos, keep a cleared list, and keys set back to
// the defaults drop the override; a Ctrl or F-key chord collides across scopes while any other key collides only among
// table commands, context rows never collide; reserved keys and global chords without Ctrl or an F-key are refused; and
// the shipped defaults pass their own rules.
namespace Histq.Core.Tests;

public sealed class KeyBindingsTests
{
    private static KeyCombo Combo(string stored) => KeyCombo.Parse(stored) ?? throw new InvalidOperationException(stored);

    [Fact]
    public void MacStringsRoundTrip()
    {
        foreach (var stored in (string[])["$@n", "$@tab", "@up", "~@j", "@`", "@return", "j", "~$@f5", "@@"])
            Assert.Equal(stored, Combo(stored).Stored);
        Assert.Equal("@`", Combo("^`").Stored);
        Assert.Equal("$@tab", Combo("^$tab").Stored);
        Assert.Equal(Combo("@k"), Combo("^@k"));
        Assert.Equal(Combo("@+"), Combo("$@+"));
        Assert.Equal("Ctrl+Alt+Shift+F5", Combo("~$@f5").Display);
        Assert.Null(KeyCombo.Parse(""));
        Assert.Null(KeyCombo.Parse("@bogus"));
        Assert.Null(KeyCombo.Parse("@K"));
        Assert.Null(KeyCombo.Parse("@~k"));
    }

    [Fact]
    public void UnknownIdsAndMalformedCombosAreDroppedOnLoad()
    {
        var folder = Directory.CreateTempSubdirectory("histq-keys-");
        try
        {
            var file = Path.Combine(folder.FullName, Preferences.FileName);
            File.WriteAllText(file, """
                {"keyboardShortcuts": {"pull": ["^p", "@bogus"], "push": ["@nope"], "commit": [],
                 "noSuchCommand": ["@g"], "Pull": ["@g"], "1": ["@g"], "fetchAll": [null]}}
                """);
            var bindings = new ShortcutBindings(
                Preferences.Load(file).Get<Dictionary<string, string[]>>(PrefKey.KeyboardShortcuts));
            Assert.Equal(["commit", "pull"], bindings.Overrides.Keys.Order(StringComparer.Ordinal));
            Assert.Equal(["@p"], bindings.Overrides["pull"]);
            Assert.Equal([Combo("@p")], bindings.Combos(ShortcutCommand.Pull));
            Assert.Empty(bindings.Combos(ShortcutCommand.Commit));
            Assert.Equal(ShortcutCommand.Push.Defaults, bindings.Combos(ShortcutCommand.Push));
            Assert.Equal(ShortcutCommand.FetchAll.Defaults, bindings.Combos(ShortcutCommand.FetchAll));

            var preferences = Preferences.Load(file);
            preferences.Set(PrefKey.KeyboardShortcuts, bindings.Overrides);
            var stored = Preferences.Load(file).Get<Dictionary<string, string[]>>(PrefKey.KeyboardShortcuts);
            Assert.Equal(["commit", "pull"], stored.Keys.Order(StringComparer.Ordinal));
            Assert.Equal(["@p"], stored["pull"]);
            Assert.Empty(stored["commit"]);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    // A tampered file: a reserved key, a bare key on a global command and an In Context id are dropped at load, a list
    // left with nothing falls back to the defaults, a valid key beside them survives, and a list keeps 8 combos.
    [Fact]
    public void RefusedCombosAreDroppedOnLoad()
    {
        var folder = Directory.CreateTempSubdirectory("histq-keys-");
        try
        {
            var file = Path.Combine(folder.FullName, Preferences.FileName);
            File.WriteAllText(file, """
                {"keyboardShortcuts": {"newTab": ["@c"], "pull": ["g"], "contextEscape": ["@k"],
                 "contextAmendMessage": [], "push": ["@c", "$g", "@g"],
                 "fetchAll": ["f1", "f2", "f3", "f4", "f5", "f6", "f7", "f8", "f9"]}}
                """);
            var bindings = new ShortcutBindings(
                Preferences.Load(file).Get<Dictionary<string, string[]>>(PrefKey.KeyboardShortcuts));
            Assert.Equal(["fetchAll", "push"], bindings.Overrides.Keys.Order(StringComparer.Ordinal));
            Assert.Equal(ShortcutCommand.NewTab.Defaults, bindings.Combos(ShortcutCommand.NewTab));
            Assert.Equal(ShortcutCommand.Pull.Defaults, bindings.Combos(ShortcutCommand.Pull));
            Assert.Equal(ShortcutCommand.ContextEscape.Defaults, bindings.Combos(ShortcutCommand.ContextEscape));
            Assert.Equal(
                ShortcutCommand.ContextAmendMessage.Defaults, bindings.Combos(ShortcutCommand.ContextAmendMessage));
            Assert.Equal([Combo("@g")], bindings.Combos(ShortcutCommand.Push));
            Assert.Equal(["f1", "f2", "f3", "f4", "f5", "f6", "f7", "f8"], bindings.Overrides["fetchAll"]);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void SettingTheDefaultsDropsTheOverride()
    {
        var bindings = new ShortcutBindings();
        bindings.Set(ShortcutCommand.Commit, [Combo("~@p")]);
        Assert.True(bindings.IsOverridden(ShortcutCommand.Commit));
        bindings.Set(ShortcutCommand.Commit, ShortcutCommand.Commit.Defaults);
        Assert.False(bindings.IsOverridden(ShortcutCommand.Commit));
        Assert.Empty(bindings.Overrides);
    }

    [Fact]
    public void ConflictRules()
    {
        var bindings = new ShortcutBindings();
        Assert.Equal(ShortcutCommand.FetchAll, bindings.Conflict(Combo("@l"), ShortcutCommand.Pull));
        Assert.Equal(ShortcutCommand.FirstCommit, bindings.Conflict(Combo("@up"), ShortcutCommand.Pull));
        Assert.Equal(ShortcutCommand.StageFile, bindings.Conflict(Combo("s"), ShortcutCommand.NextCommit));
        Assert.Null(bindings.Conflict(Combo("j"), ShortcutCommand.Pull));
        Assert.Equal(ShortcutCommand.Commit, bindings.Conflict(Combo("@return"), ShortcutCommand.Push));
        Assert.Null(bindings.Conflict(Combo("@return"), ShortcutCommand.Commit));
        Assert.Null(bindings.Conflict(Combo("escape"), ShortcutCommand.NextCommit));
    }

    [Fact]
    public void RefusalRules()
    {
        var bindings = new ShortcutBindings();
        foreach (var reserved in (string[])["@c", "$@z", "~f4", "f10", "@q"])
            Assert.NotNull(bindings.Refusal(Combo(reserved), ShortcutCommand.NextCommit));
        Assert.NotNull(bindings.Refusal(Combo("g"), ShortcutCommand.Pull));
        Assert.NotNull(bindings.Refusal(Combo("$g"), ShortcutCommand.Pull));
        Assert.NotNull(bindings.Refusal(Combo("~g"), ShortcutCommand.Pull));
        Assert.NotNull(bindings.Refusal(Combo("f\u0301"), ShortcutCommand.Pull));
        Assert.Null(bindings.Refusal(Combo("@g"), ShortcutCommand.Pull));
        Assert.Null(bindings.Refusal(Combo("f5"), ShortcutCommand.Pull));
        Assert.Null(bindings.Refusal(Combo("$g"), ShortcutCommand.NextCommit));
        Assert.NotNull(bindings.Refusal(Combo("@g"), ShortcutCommand.ContextEscape));
    }

    // Ctrl takes both the Mac's ⌘ and ⌃: the Windows defaults still pass their own rules.
    [Fact]
    public void ShippedDefaultsPassTheirOwnRules()
    {
        var bindings = new ShortcutBindings();
        foreach (var command in ShortcutCommands.All.Where(command => command.Scope != ShortcutScope.Context))
        {
            foreach (var combo in command.Defaults)
            {
                Assert.True(bindings.Refusal(combo, command) is null, $"{command.Id} {combo.Stored}");
                Assert.True(bindings.Conflict(combo, command) is null, $"{command.Id} {combo.Stored}");
            }
        }
    }
}
