// The keyboard shortcut registry: key combos, the command catalog with its default keys, and the user's overrides
// (PrefKey.KeyboardShortcuts) with the rules that refuse or flag a new key. One source for the app menu, the commit
// panel, the graph and diff tables, the Settings page and every on-screen hint. The catalog and the rules are the Rust
// core's (core/histq-core/src/shortcuts.rs), with its table for Windows. UI-free: the app maps its key events in and out.
// The Swift side is HistqCore's Shortcuts/KeyBindings.swift.
//
// Windows: Ctrl takes the Mac's ⌘ and ⌃, Alt its ⌥ (the defaults read ⌘ as Ctrl and ⌥ as Alt). The stored strings stay
// the Mac's, so one prefs shape serves both: "@" is Ctrl, "~" Alt, "$" Shift; the Mac's "^" (⌃) reads as Ctrl and is
// written back as "@". The reserved keys are Windows' own.
using System.Text.Json.Serialization;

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
    /// <summary>The last combo made: a held key asks for the same one again and again.</summary>
    private static volatile Made? last;

    private readonly string? stored;
    private readonly string? display;

    /// <summary>Only the core makes one, and JSON reads it from a reply.</summary>
    [JsonConstructor]
    private KeyCombo(KeyModifiers modifiers, string key, string stored, string display)
    {
        Modifiers = modifiers;
        Key = key;
        this.stored = stored;
        this.display = display;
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
        if (last is not { } made || made.Modifiers != modifiers
            || !string.Equals(made.Token, token, StringComparison.Ordinal))
        {
            var request = new ShortcutRequest { Combo = new ShortcutRequest.Given(modifiers, token) };
            made = new Made(token, modifiers, request.Send<Found>("key").Combo);
            last = made;
        }

        return made.Combo;
    }

    /// <summary>
    /// Parses <see cref="Stored"/> (and the Mac's form). The prefix characters are also key characters ("@" alone is
    /// the @ key), so a prefix is taken only while more than one character remains and the prefixes come in the
    /// canonical order <c>^ ~ $ @</c> without repeats ("^@k" is Ctrl+K: both mean Ctrl); the rest must be a token. Null
    /// for null, an empty string or an unknown token.
    /// </summary>
    public static KeyCombo? Parse(string? stored) =>
        stored is null ? null : new ShortcutRequest { Stored = stored }.Send<Found>("parse").Combo;

    /// <summary>The prefs form: <c>~</c> Alt, <c>$</c> Shift, <c>@</c> Ctrl in that order (the Mac's canonical order),
    /// then the token ("$@n", "~@j", "$@tab").</summary>
    public string Stored => stored ?? "";

    /// <summary>How the key reads in menus, hints and Settings: Ctrl, Alt, Shift, then the key ("Ctrl+Shift+N",
    /// "Ctrl+Tab", "Ctrl+Enter", "F5").</summary>
    public string Display => display ?? "";

    /// <summary>Ctrl: such a combo works from any focus, so it must be unique across the app.</summary>
    public bool HasControl => Modifiers.HasFlag(KeyModifiers.Control);

    /// <summary>F1…F19.</summary>
    public bool IsFunctionKey => Key is ['f', >= '1' and <= '9', ..];

    /// <summary>The same key: the texts follow from it.</summary>
    public bool Equals(KeyCombo other) =>
        Modifiers == other.Modifiers && string.Equals(Key, other.Key, StringComparison.Ordinal);

    public override int GetHashCode() => HashCode.Combine(Modifiers, Key);

    /// <summary>A combo made from a token, or that there is none for it.</summary>
    private sealed record Made(string Token, KeyModifiers Modifiers, KeyCombo? Combo);

    private sealed record Found(KeyCombo? Combo);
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
/// order is the Settings row order. The ids and their order are the core's, too.</summary>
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
    public static IReadOnlyList<KeyCombo> Reserved => ShortcutCatalog.Shared.Reserved;

    private static readonly Dictionary<string, ShortcutCommand> ById =
        All.ToDictionary(command => command.Id, StringComparer.Ordinal);

    /// <summary>The command stored as <paramref name="id"/>; null for an unknown id.</summary>
    public static ShortcutCommand? FromId(string id) => ById.TryGetValue(id, out var command) ? command : null;

    extension(ShortcutGroup group)
    {
        /// <summary>The section title ("In Context" for <see cref="ShortcutGroup.Context"/>).</summary>
        public string Title => ShortcutCatalog.Shared.Groups[(int)group].Title;
    }

    extension(ShortcutCommand command)
    {
        /// <summary>The stored id, as on the Mac (<c>showInFinder</c>).</summary>
        public string Id => IdOf(command.ToString());

        /// <summary>The row and menu title.</summary>
        public string Title => command.Entry.Title;

        /// <summary>The Settings section the command is listed in.</summary>
        public ShortcutGroup Group => command.Entry.InGroup;

        /// <summary>Where the command's key works: the graph commands and Stage / Unstage File in the tables, the In
        /// Context rows in their own view, the rest from any focus.</summary>
        public ShortcutScope Scope => command.Entry.InScope;

        /// <summary>The keys the command has with no override: the first is the one shown, the rest are hidden
        /// alternates. The Mac's, with ⌘ and ⌃ as Ctrl and ⌥ as Alt.</summary>
        public IReadOnlyList<KeyCombo> Defaults => command.Entry.Defaults;

        private ShortcutCatalog.Command Entry => ShortcutCatalog.Shared.Commands[(int)command];
    }

    /// <summary>A member's id: its name with a lower-case first letter.</summary>
    internal static string IdOf(string name) => char.ToLowerInvariant(name[0]) + name[1..];
}

/// <summary>
/// The user's key overrides over the defaults, as stored in <see cref="PrefKey.KeyboardShortcuts"/>: command id →
/// stored combos. A missing id keeps the defaults; an empty list means the user cleared the command's keys. Not
/// thread-safe.
/// </summary>
public sealed class ShortcutBindings
{
    /// <summary>With the combos ready: a view asks for them in every draw.</summary>
    private readonly Dictionary<ShortcutCommand, Override> overrides = [];

    /// <summary>Drops unknown ids, the read-only In Context ids, strings over 16 characters, malformed combos and
    /// combos <see cref="Refusal"/> refuses (a file from a newer, hand-edited or tampered build), and keeps at most 8
    /// combos per command. An id left with no combo only because all of its entries were dropped (or its list is null)
    /// falls back to the defaults; an explicitly empty list stays.</summary>
    public ShortcutBindings(IReadOnlyDictionary<string, string[]>? overrides = null)
    {
        if (overrides is not { Count: > 0 })
            return;
        foreach (var (id, one) in new ShortcutRequest { Overrides = overrides }.Send<Loaded>("load").Overrides)
            this.overrides[ShortcutCommands.FromId(id)!.Value] = one;
    }

    /// <summary>What is stored in the prefs, the Mac's shape <c>{id: ["@k", ...]}</c>.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Overrides =>
        overrides.ToDictionary(
            entry => entry.Key.Id, IReadOnlyList<string> (entry) => entry.Value.Stored, StringComparer.Ordinal);

    /// <summary>The command's keys: the override, else the defaults.</summary>
    public IReadOnlyList<KeyCombo> Combos(ShortcutCommand command) =>
        overrides.TryGetValue(command, out var one) ? one.Combos : command.Defaults;

    /// <summary>Whether the command has an override (an empty one included).</summary>
    public bool IsOverridden(ShortcutCommand command) => overrides.ContainsKey(command);

    /// <summary>Stores <paramref name="combos"/> for the command; keys equal to the defaults (same order) drop the
    /// override, so later default changes reach it. As on load, an In Context command is never changed and combos
    /// <see cref="Refusal"/> refuses are left out (at most 8 kept), whatever the caller passes.</summary>
    public void Set(ShortcutCommand command, IReadOnlyList<KeyCombo> combos)
    {
        var keys = combos.Where(combo => combo.Key is not null).Select(ShortcutRequest.Given.Of).ToArray();
        var request = new ShortcutRequest { Command = command.Id, Combos = keys };
        if (request.Send<Changed>("set").Override is { } one)
            overrides[command] = one;
        else
            overrides.Remove(command);
    }

    /// <summary>Removes every key of the command.</summary>
    public void Clear(ShortcutCommand command) => Set(command, []);

    /// <summary>Back to the command's defaults.</summary>
    public void Reset(ShortcutCommand command) => overrides.Remove(command);

    /// <summary>Back to every command's defaults.</summary>
    public void ResetAll() => overrides.Clear();

    /// <summary>Why <paramref name="combo"/> can't be given to <paramref name="command"/>, or null when it can. A menu
    /// chord needs Ctrl or an F-key, else it would type into text fields; a table key may be bare since it only works
    /// with the graph or diff focused.</summary>
    public string? Refusal(KeyCombo combo, ShortcutCommand command)
    {
        // No key at all is refused as a bare letter is.
        var given = new ShortcutRequest.Given(combo.Modifiers, combo.Key ?? "a");
        return new ShortcutRequest { Command = command.Id, Combo = given }.Send<Refused>("refusal").Refusal;
    }

    /// <summary>The command that already has <paramref name="combo"/>, other than <paramref name="excluding"/>. A Ctrl or
    /// F-key combo fires from any focus, so it collides across all scopes; any other key only works in the tables, so
    /// it collides only among table commands. Read-only context rows never collide: their keys only work inside their
    /// own view.</summary>
    public ShortcutCommand? Conflict(KeyCombo combo, ShortcutCommand excluding)
    {
        if (combo.Key is null)
            return null;
        var request = new ShortcutRequest
        {
            Command = excluding.Id,
            Combo = ShortcutRequest.Given.Of(combo),
            Overrides = overrides.ToDictionary(entry => entry.Key.Id, entry => entry.Value.Stored),
        };
        return request.Send<Conflicting>("conflict").Command is { } id ? ShortcutCommands.FromId(id) : null;
    }

    /// <summary>The keys of a command that has no longer its defaults, as the prefs keep them and ready.</summary>
    private sealed record Override(string[] Stored, KeyCombo[] Combos);

    private sealed record Loaded(Dictionary<string, Override> Overrides);

    private sealed record Changed(Override? Override);

    private sealed record Refused(string? Refusal);

    private sealed record Conflicting(string? Command);
}

/// <summary>A call <c>shortcuts.*</c> of histq_core.h: the table, and of the others only its own.</summary>
internal sealed record ShortcutRequest
{
    public string Table => "windows";

    public string? Command { get; init; }

    public string? Stored { get; init; }

    public Given? Combo { get; init; }

    public Given[]? Combos { get; init; }

    public IReadOnlyDictionary<string, string[]>? Overrides { get; init; }

    public T Send<T>(string call) =>
        NativeCore.Call(CoreMessage.Request("shortcuts." + call, this), reply => reply.Decode<T>());

    /// <summary>What the core reads of a <see cref="KeyCombo"/>.</summary>
    internal sealed record Given(KeyModifiers Modifiers, string Key)
    {
        public static Given Of(KeyCombo combo) => new(combo.Modifiers, combo.Key);
    }
}

/// <summary>What never changes, so it is loaded once. The groups and the commands stand in the order of their
/// enums.</summary>
internal sealed record ShortcutCatalog(
    ShortcutCatalog.Section[] Groups, ShortcutCatalog.Command[] Commands, KeyCombo[] Reserved)
{
    /// <summary>Lazy, so that a missing library throws its own exception and not a type initializer's.</summary>
    private static readonly Lazy<ShortcutCatalog> Loaded = new(() =>
    {
        var catalog = new ShortcutRequest().Send<ShortcutCatalog>("catalog");
        if (!catalog.Groups.Select(group => group.Id)
                .SequenceEqual(Enum.GetNames<ShortcutGroup>().Select(ShortcutCommands.IdOf))
            || !catalog.Commands.Select(command => command.Id)
                .SequenceEqual(ShortcutCommands.All.Select(command => command.Id)))
        {
            throw new InvalidOperationException(
                "ShortcutGroup and ShortcutCommand need the ids of the Rust core's catalog, in its order.");
        }

        return catalog;
    });

    public static ShortcutCatalog Shared => Loaded.Value;

    internal sealed record Section(string Id, string Title);

    internal sealed record Command(string Id, string Title, string Group, string Scope, KeyCombo[] Defaults)
    {
        // Not JSON's own enum converter, which takes 5 ms at its first use.
        [JsonIgnore]
        public ShortcutGroup InGroup { get; } = Enum.Parse<ShortcutGroup>(Group, ignoreCase: true);

        [JsonIgnore]
        public ShortcutScope InScope { get; } = Enum.Parse<ShortcutScope>(Scope, ignoreCase: true);
    }
}
