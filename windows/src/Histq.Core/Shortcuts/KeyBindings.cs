// Ported from KeyBindings.swift at d4ecc67. The keyboard shortcut registry: key combos, the command catalog with its
// default keys, and the user's overrides (PrefKey.KeyboardShortcuts) with the rules that refuse or flag a new key. One
// source for the app menu, the commit panel, the graph and diff tables, the Settings page and every on-screen hint.
// UI-free: the app maps its key events in and out.
//
// Windows: Ctrl takes the Mac's ⌘ and ⌃, Alt its ⌥ (the defaults read ⌘ as Ctrl and ⌥ as Alt). The stored strings stay
// the Mac's, so one prefs shape serves both: "@" is Ctrl, "~" Alt, "$" Shift; the Mac's "^" (⌃) reads as Ctrl and is
// written back as "@". The AppKit event and menu-item mappings are not ported. The reserved keys are Windows' own.
using System.Globalization;
using System.Text;

namespace Histq.Core;

/// <summary>The modifier keys of a combo.</summary>
[Flags]
public enum KeyModifiers
{
    None = 0,
    Control = 1 << 0,
    Shift = 1 << 1,
    Alt = 1 << 2,
}

/// <summary>
/// One key with its modifiers, always in a canonical form so equal keys compare equal however they were read.
/// <see cref="Key"/> is a token: a single lowercase character ("k", "1", "=", "+", "/", "`", ",") or a named key
/// (return, tab, up, down, left, right, delete, escape, space, f1…f19; "delete" is Backspace, the Mac's ⌫). A letter
/// typed with Shift is its lowercase letter plus <see cref="KeyModifiers.Shift"/>. A non-letter character never carries
/// Shift: the key already reports the shifted character ("+" from Shift+=), so Ctrl++ is "+" with Ctrl.
/// </summary>
public readonly record struct KeyCombo
{
    private KeyCombo(KeyModifiers modifiers, string key)
    {
        Modifiers = modifiers;
        Key = key;
    }

    /// <summary>The modifier keys.</summary>
    public KeyModifiers Modifiers { get; }

    /// <summary>The key's token.</summary>
    public string Key { get; }

    /// <summary>The combo of <paramref name="token"/> and <paramref name="modifiers"/>; null for an unknown token. Shift is
    /// dropped on a character that has no case.</summary>
    public static KeyCombo? Make(string? token, KeyModifiers modifiers)
    {
        if (token is null)
            return null;
        if (Array.Exists(Named, entry => entry.Token == token))
            return new KeyCombo(modifiers, token);
        if (new StringInfo(token).LengthInTextElements != 1
            || !string.Equals(token, token.ToLowerInvariant(), StringComparison.Ordinal)
            || token.EnumerateRunes().Any(rune => Rune.IsWhiteSpace(rune) || Rune.IsControl(rune)
                || rune.Value is >= 0xF700 and <= 0xF8FF))
            return null;
        if (string.Equals(token.ToUpperInvariant(), token, StringComparison.Ordinal))
            modifiers &= ~KeyModifiers.Shift;
        return new KeyCombo(modifiers, token);
    }

    /// <summary>
    /// Parses <see cref="Stored"/> (and the Mac's form). The prefix characters are also key characters ("@" alone is
    /// the @ key), so a prefix is taken only while more than one character remains and the prefixes come in the
    /// canonical order <c>^ ~ $ @</c> without repeats ("^@k" is Ctrl+K: both mean Ctrl); the rest must be a token. Null
    /// for null, an empty string or an unknown token.
    /// </summary>
    public static KeyCombo? Parse(string? stored)
    {
        if (stored is null)
            return null;
        var rest = stored.AsSpan();
        var modifiers = KeyModifiers.None;
        var next = 0;
        while (rest.Length > 1)
        {
            var first = rest[0];
            var index = Array.FindIndex(StoredPrefixes, next, entry => entry.Prefix == first);
            if (index < 0)
                break;
            modifiers |= StoredPrefixes[index].Modifier;
            next = index + 1;
            rest = rest[1..];
        }

        return Make(rest.ToString(), modifiers);
    }

    /// <summary>The prefs form: <c>~</c> Alt, <c>$</c> Shift, <c>@</c> Ctrl in that order (the Mac's canonical order),
    /// then the token ("$@n", "~@j", "$@tab").</summary>
    public string Stored
    {
        get
        {
            var text = new StringBuilder();
            if (Modifiers.HasFlag(KeyModifiers.Alt))
                text.Append('~');
            if (Modifiers.HasFlag(KeyModifiers.Shift))
                text.Append('$');
            if (Modifiers.HasFlag(KeyModifiers.Control))
                text.Append('@');
            return text.Append(Key).ToString();
        }
    }

    /// <summary>How the key reads in menus, hints and Settings: Ctrl, Alt, Shift, then the key ("Ctrl+Shift+N",
    /// "Ctrl+Tab", "Ctrl+Enter", "F5").</summary>
    public string Display
    {
        get
        {
            var text = new StringBuilder();
            if (Modifiers.HasFlag(KeyModifiers.Control))
                text.Append("Ctrl+");
            if (Modifiers.HasFlag(KeyModifiers.Alt))
                text.Append("Alt+");
            if (Modifiers.HasFlag(KeyModifiers.Shift))
                text.Append("Shift+");
            var key = Key;
            return text.Append(Array.Find(Named, entry => entry.Token == key).Display ?? Key.ToUpperInvariant())
                .ToString();
        }
    }

    /// <summary>Ctrl: such a combo works from any focus, so it must be unique across the app.</summary>
    public bool HasControl => Modifiers.HasFlag(KeyModifiers.Control);

    /// <summary>F1…F19.</summary>
    public bool IsFunctionKey => new StringInfo(Key).LengthInTextElements > 1 && Key.StartsWith('f');

    private static readonly (KeyModifiers Modifier, char Prefix)[] StoredPrefixes =
    [
        (KeyModifiers.Control, '^'), (KeyModifiers.Alt, '~'), (KeyModifiers.Shift, '$'), (KeyModifiers.Control, '@'),
    ];

    /// <summary>The named keys with their Windows names.</summary>
    private static readonly (string Token, string Display)[] Named =
    [
        ("return", "Enter"), ("tab", "Tab"), ("delete", "Backspace"), ("escape", "Esc"), ("space", "Space"),
        ("up", "Up"), ("down", "Down"), ("left", "Left"), ("right", "Right"),
        .. Enumerable.Range(1, 19).Select(number => ($"f{number}", $"F{number}")),
    ];
}

/// <summary>Where a command's key works: a menu chord from any focus, a key of the focused graph or diff table, or a
/// fixed key of one view, listed read-only.</summary>
public enum ShortcutScope
{
    Global,
    Table,
    Context,
}

/// <summary>The Settings page sections, in order.</summary>
public enum ShortcutGroup
{
    App,
    File,
    Edit,
    View,
    Tabs,
    Repository,
    Graph,
    Commit,
    Help,
    Context,
}

/// <summary>Every command a key can trigger. The stored id (<see cref="ShortcutCommands"/>' <c>Id</c>) is the member
/// name with a lower-case first letter, the Mac's raw value: never rename a member, overrides are keyed by it. The member
/// order is the Settings row order.</summary>
public enum ShortcutCommand
{
    Settings,
    KeyboardShortcuts,
    CommandPalette,
    NewWindow,
    NewTab,
    Open,
    Clone,
    ApplyPatch,
    ApplyClipboardPatch,
    NewWorkspace,
    OpenWorkspace,
    SaveWorkspaceAs,
    CloseWorkspace,
    Save,
    CloseTab,
    ReopenClosedTab,
    CloseWindow,
    Find,
    ToggleTerminal,
    ToggleSidebar,
    ToggleDetail,
    ToggleTabPosition,
    LayoutClassic,
    LayoutStacked,
    LayoutColumns,
    LayoutFocus,
    ResetLayout,
    ZoomIn,
    ZoomOut,
    ActualSize,
    NextTab,
    PreviousTab,
    Tab1,
    Tab2,
    Tab3,
    Tab4,
    Tab5,
    Tab6,
    Tab7,
    Tab8,
    Tab9,
    FetchAll,
    Pull,
    Push,
    CreateBranch,
    Stash,
    PopStash,
    FileHistory,
    OpenInTerminal,
    ShowInFinder,
    NextCommit,
    PreviousCommit,
    FirstCommit,
    LastCommit,
    Commit,
    StageAllAndCommit,
    StageAll,
    UnstageAll,
    FocusCommitMessage,
    StageFile,
    UnstageFile,
    ShowOnboarding,
    CheckForUpdates,
    ContextEscape,
    ContextCommentSubmit,
    ContextAmendMessage,
    ContextPreviousMatch,
}

/// <summary>The command catalog: ids, titles, groups, scopes and default keys.</summary>
public static class ShortcutCommands
{
    /// <summary>Every command, in the Settings row order.</summary>
    public static IReadOnlyList<ShortcutCommand> All { get; } = Enum.GetValues<ShortcutCommand>();

    /// <summary>Combos no command may take: Windows' own (Alt+F4, F10, Exit) and the text editing keys every field
    /// needs, Undo and Redo included.</summary>
    public static IReadOnlyList<KeyCombo> Reserved { get; } =
        ((string[])["@c", "@v", "@x", "@a", "@z", "@y", "$@z", "~f4", "f10", "@q"]).Select(Combo).ToArray();

    private static readonly Dictionary<string, ShortcutCommand> ById =
        All.ToDictionary(command => command.Id, StringComparer.Ordinal);

    /// <summary>The command stored as <paramref name="id"/>; null for an unknown id.</summary>
    public static ShortcutCommand? FromId(string id) => ById.TryGetValue(id, out var command) ? command : null;

    extension(ShortcutGroup group)
    {
        /// <summary>The section title ("In Context" for <see cref="ShortcutGroup.Context"/>).</summary>
        public string Title => group == ShortcutGroup.Context ? "In Context" : group.ToString();
    }

    extension(ShortcutCommand command)
    {
        /// <summary>The stored id, as on the Mac (<c>showInFinder</c>).</summary>
        public string Id
        {
            get
            {
                var name = command.ToString();
                return char.ToLowerInvariant(name[0]) + name[1..];
            }
        }

        /// <summary>The Mac commands with no Windows meaning: kept so their stored ids stay known, never shown.</summary>
        public bool IsHidden => command is ShortcutCommand.ShowOnboarding or ShortcutCommand.CheckForUpdates;

        /// <summary>The row and menu title.</summary>
        public string Title => command switch
        {
            ShortcutCommand.Settings => "Settings…",
            ShortcutCommand.KeyboardShortcuts => "Keyboard Shortcuts",
            ShortcutCommand.CommandPalette => "Command Palette…",
            ShortcutCommand.NewWindow => "New Window",
            ShortcutCommand.NewTab => "New Tab",
            ShortcutCommand.Open => "Open…",
            ShortcutCommand.Clone => "Clone…",
            ShortcutCommand.ApplyPatch => "Apply Patch…",
            ShortcutCommand.ApplyClipboardPatch => "Apply Patch from Clipboard",
            ShortcutCommand.NewWorkspace => "New Workspace",
            ShortcutCommand.OpenWorkspace => "Open Workspace…",
            ShortcutCommand.SaveWorkspaceAs => "Save Workspace As…",
            ShortcutCommand.CloseWorkspace => "Close Workspace",
            ShortcutCommand.Save => "Save",
            ShortcutCommand.CloseTab => "Close Tab",
            ShortcutCommand.ReopenClosedTab => "Reopen Closed Tab",
            ShortcutCommand.CloseWindow => "Close Window",
            ShortcutCommand.Find => "Find…",
            ShortcutCommand.ToggleTerminal => "Toggle Terminal",
            ShortcutCommand.ToggleSidebar => "Toggle Sidebar",
            ShortcutCommand.ToggleDetail => "Toggle Detail",
            ShortcutCommand.ToggleTabPosition => "Toggle Tab Position",
            ShortcutCommand.LayoutClassic => "Classic Layout",
            ShortcutCommand.LayoutStacked => "Stacked Layout",
            ShortcutCommand.LayoutColumns => "Columns Layout",
            ShortcutCommand.LayoutFocus => "Focus Layout",
            ShortcutCommand.ResetLayout => "Reset Layout",
            ShortcutCommand.ZoomIn => "Zoom In",
            ShortcutCommand.ZoomOut => "Zoom Out",
            ShortcutCommand.ActualSize => "Actual Size",
            ShortcutCommand.NextTab => "Select Next Tab",
            ShortcutCommand.PreviousTab => "Select Previous Tab",
            >= ShortcutCommand.Tab1 and <= ShortcutCommand.Tab9 => $"Select Tab {command.Id[3..]}",
            ShortcutCommand.FetchAll => "Fetch All",
            ShortcutCommand.Pull => "Pull",
            ShortcutCommand.Push => "Push",
            ShortcutCommand.CreateBranch => "Create Branch…",
            ShortcutCommand.Stash => "Stash",
            ShortcutCommand.PopStash => "Pop Stash",
            ShortcutCommand.FileHistory => "File History…",
            ShortcutCommand.OpenInTerminal => "Open in Terminal",
            ShortcutCommand.ShowInFinder => "Show in Explorer",
            ShortcutCommand.NextCommit => "Next Commit",
            ShortcutCommand.PreviousCommit => "Previous Commit",
            ShortcutCommand.FirstCommit => "First Commit",
            ShortcutCommand.LastCommit => "Last Commit",
            ShortcutCommand.Commit => "Commit",
            ShortcutCommand.StageAllAndCommit => "Stage All & Commit",
            ShortcutCommand.StageAll => "Stage All",
            ShortcutCommand.UnstageAll => "Unstage All",
            ShortcutCommand.FocusCommitMessage => "Focus Commit Message",
            ShortcutCommand.StageFile => "Stage File",
            ShortcutCommand.UnstageFile => "Unstage File",
            ShortcutCommand.ShowOnboarding => "Show Onboarding…",
            ShortcutCommand.CheckForUpdates => "Check for Updates…",
            ShortcutCommand.ContextEscape => "Close or Go Back",
            ShortcutCommand.ContextCommentSubmit => "Send Reply / Save Comment",
            ShortcutCommand.ContextAmendMessage => "Update Commit Message",
            ShortcutCommand.ContextPreviousMatch => "Previous Match",
            _ => throw new ArgumentOutOfRangeException(nameof(command), command, "Not a shortcut command."),
        };

        /// <summary>The Settings section the command is listed in.</summary>
        public ShortcutGroup Group => command switch
        {
            <= ShortcutCommand.CommandPalette => ShortcutGroup.App,
            <= ShortcutCommand.CloseWindow => ShortcutGroup.File,
            ShortcutCommand.Find => ShortcutGroup.Edit,
            <= ShortcutCommand.ActualSize => ShortcutGroup.View,
            <= ShortcutCommand.Tab9 => ShortcutGroup.Tabs,
            <= ShortcutCommand.ShowInFinder => ShortcutGroup.Repository,
            <= ShortcutCommand.LastCommit => ShortcutGroup.Graph,
            <= ShortcutCommand.UnstageFile => ShortcutGroup.Commit,
            <= ShortcutCommand.CheckForUpdates => ShortcutGroup.Help,
            _ => ShortcutGroup.Context,
        };

        /// <summary>Where the command's key works: the graph commands and Stage / Unstage File in the tables, the In
        /// Context rows in their own view, the rest from any focus.</summary>
        public ShortcutScope Scope => command.Group switch
        {
            ShortcutGroup.Graph => ShortcutScope.Table,
            ShortcutGroup.Context => ShortcutScope.Context,
            _ => command is ShortcutCommand.StageFile or ShortcutCommand.UnstageFile
                ? ShortcutScope.Table
                : ShortcutScope.Global,
        };

        /// <summary>The keys the command has with no override: the first is the one shown, the rest are hidden
        /// alternates. The Mac's, with ⌘ and ⌃ as Ctrl and ⌥ as Alt.</summary>
        public IReadOnlyList<KeyCombo> Defaults
        {
            get
            {
                string[] stored = command switch
                {
                    ShortcutCommand.Settings => ["@,"],
                    ShortcutCommand.KeyboardShortcuts => ["@/"],
                    ShortcutCommand.CommandPalette => ["@k", "@p"],
                    ShortcutCommand.NewWindow => ["$@n"],
                    ShortcutCommand.NewTab => ["@t", "@n"],
                    ShortcutCommand.Open => ["@o"],
                    ShortcutCommand.Save => ["@s"],
                    ShortcutCommand.CloseTab => ["@w"],
                    ShortcutCommand.ReopenClosedTab => ["$@t"],
                    ShortcutCommand.CloseWindow => ["$@w"],
                    ShortcutCommand.Find => ["@f"],
                    ShortcutCommand.ToggleTerminal => ["@`"],
                    ShortcutCommand.ToggleSidebar => ["@j"],
                    ShortcutCommand.ToggleDetail => ["~@j"],
                    ShortcutCommand.LayoutFocus => ["~@f"],
                    ShortcutCommand.ZoomIn => ["@=", "@+"],
                    ShortcutCommand.ZoomOut => ["@-"],
                    ShortcutCommand.ActualSize => ["@0"],
                    ShortcutCommand.NextTab => ["@tab"],
                    ShortcutCommand.PreviousTab => ["$@tab"],
                    >= ShortcutCommand.Tab1 and <= ShortcutCommand.Tab9 => ["@" + command.Id[3..]],
                    ShortcutCommand.FetchAll => ["@l"],
                    ShortcutCommand.CreateBranch => ["@b"],
                    ShortcutCommand.FileHistory => ["$@h"],
                    ShortcutCommand.OpenInTerminal => ["~@t"],
                    ShortcutCommand.ShowInFinder => ["~@o"],
                    ShortcutCommand.NextCommit => ["j"],
                    ShortcutCommand.PreviousCommit => ["k"],
                    ShortcutCommand.FirstCommit => ["@up"],
                    ShortcutCommand.LastCommit => ["@down"],
                    ShortcutCommand.Commit => ["@return"],
                    ShortcutCommand.StageAllAndCommit => ["$@return"],
                    ShortcutCommand.StageAll => ["$@s"],
                    ShortcutCommand.UnstageAll => ["$@u"],
                    ShortcutCommand.FocusCommitMessage => ["$@m"],
                    ShortcutCommand.StageFile => ["s"],
                    ShortcutCommand.UnstageFile => ["u"],
                    ShortcutCommand.ContextEscape => ["escape"],
                    ShortcutCommand.ContextCommentSubmit or ShortcutCommand.ContextAmendMessage => ["@return"],
                    ShortcutCommand.ContextPreviousMatch => ["$return"],
                    _ => [],
                };
                return stored.Select(Combo).ToArray();
            }
        }
    }

    /// <summary>The registry's own literals, so a typo throws at once (the core tests read every default).</summary>
    private static KeyCombo Combo(string stored) =>
        KeyCombo.Parse(stored) ?? throw new InvalidOperationException($"Bad shortcut literal {stored}");
}

/// <summary>
/// The user's key overrides over the defaults, as stored in <see cref="PrefKey.KeyboardShortcuts"/>: command id →
/// stored combos. A missing id keeps the defaults; an empty list means the user cleared the command's keys. Not
/// thread-safe.
/// </summary>
public sealed class ShortcutBindings
{
    /// <summary>The most combos kept per command, and the longest stored string read: bounded input.</summary>
    private const int MaxCombos = 8, MaxStoredLength = 16;

    private readonly Dictionary<string, IReadOnlyList<string>> overrides = new(StringComparer.Ordinal);

    /// <summary>Drops unknown ids, the read-only In Context ids, strings over 16 characters, malformed combos and
    /// combos <see cref="Refusal"/> refuses (a file from a newer, hand-edited or tampered build), and keeps at most 8
    /// combos per command. An id left with no combo only because all of its entries were dropped (or its list is null)
    /// falls back to the defaults; an explicitly empty list stays.</summary>
    public ShortcutBindings(IReadOnlyDictionary<string, string[]>? overrides = null)
    {
        foreach (var (id, list) in overrides ?? new Dictionary<string, string[]>())
        {
            if (ShortcutCommands.FromId(id) is not { } command || command.Scope == ShortcutScope.Context
                || list is null)
                continue;
            var valid = list.Where(stored => stored is { Length: <= MaxStoredLength })
                .Select(KeyCombo.Parse).OfType<KeyCombo>()
                .Where(combo => Refusal(combo, command) is null)
                .Take(MaxCombos).Select(combo => combo.Stored).ToArray();
            if (valid.Length == 0 && list.Length > 0)
                continue;
            this.overrides[id] = valid;
        }
    }

    /// <summary>What is stored in the prefs, the Mac's shape <c>{id: ["@k", ...]}</c>.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Overrides => overrides;

    /// <summary>The command's keys: the override, else the defaults.</summary>
    public IReadOnlyList<KeyCombo> Combos(ShortcutCommand command) =>
        overrides.TryGetValue(command.Id, out var list)
            ? list.Select(KeyCombo.Parse).OfType<KeyCombo>().ToArray()
            : command.Defaults;

    /// <summary>Whether the command has an override (an empty one included).</summary>
    public bool IsOverridden(ShortcutCommand command) => overrides.ContainsKey(command.Id);

    /// <summary>Stores <paramref name="combos"/> for the command; keys equal to the defaults (same order) drop the
    /// override, so later default changes reach it. As on load, an In Context command is never changed and combos
    /// <see cref="Refusal"/> refuses are left out (at most 8 kept), whatever the caller passes.</summary>
    public void Set(ShortcutCommand command, IReadOnlyList<KeyCombo> combos)
    {
        if (command.Scope == ShortcutScope.Context)
            return;
        combos = combos.Where(combo => combo.Key is not null && Refusal(combo, command) is null).Take(MaxCombos)
            .ToArray();
        if (combos.SequenceEqual(command.Defaults))
            overrides.Remove(command.Id);
        else
            overrides[command.Id] = combos.Select(combo => combo.Stored).ToArray();
    }

    /// <summary>Removes every key of the command.</summary>
    public void Clear(ShortcutCommand command) => Set(command, []);

    /// <summary>Back to the command's defaults.</summary>
    public void Reset(ShortcutCommand command) => overrides.Remove(command.Id);

    /// <summary>Back to every command's defaults.</summary>
    public void ResetAll() => overrides.Clear();

    /// <summary>Why <paramref name="combo"/> can't be given to <paramref name="command"/>, or null when it can. A menu
    /// chord needs Ctrl or an F-key, else it would type into text fields; a table key may be bare since it only works
    /// with the graph or diff focused.</summary>
    public string? Refusal(KeyCombo combo, ShortcutCommand command)
    {
        if (command.Scope == ShortcutScope.Context)
            return "This key can't be changed.";
        if (ShortcutCommands.Reserved.Contains(combo))
            return $"{combo.Display} is reserved by Windows.";
        if (command.Scope == ShortcutScope.Global && !combo.HasControl && !combo.IsFunctionKey)
            return "Add Ctrl to this key.";
        return null;
    }

    /// <summary>The command that already has <paramref name="combo"/>, other than <paramref name="excluding"/>. A Ctrl or
    /// F-key combo fires from any focus, so it collides across all scopes; any other key only works in the tables, so
    /// it collides only among table commands. Read-only context rows never collide: their keys only work inside their
    /// own view.</summary>
    public ShortcutCommand? Conflict(KeyCombo combo, ShortcutCommand excluding)
    {
        var anywhere = combo.HasControl || combo.IsFunctionKey;
        if (!anywhere && excluding.Scope != ShortcutScope.Table)
            return null;
        foreach (var command in ShortcutCommands.All)
        {
            if (command != excluding && command.Scope != ShortcutScope.Context
                && (anywhere || command.Scope == ShortcutScope.Table) && Combos(command).Contains(combo))
                return command;
        }

        return null;
    }
}
