using System.Runtime.InteropServices;
using Histq.App.Conflict;
using Histq.App.Editor;
using Histq.App.Palette;
using Histq.App.Repo;
using Histq.App.Shell.Dialogs;
using Histq.App.Shell.Tabs;
using Histq.App.Support;
using Histq.App.Terminal;
using Histq.Core;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI.Core;

namespace Histq.App.Shell;

/// <summary>The fixed keys outside <see cref="ShortcutBindings"/> (reserved, no Mac command id): Undo Ctrl+Z, Redo
/// Ctrl+Y or Ctrl+Shift+Z, Exit Ctrl+Q (the app menu's Quit). Toggle Terminal is
/// <see cref="ShortcutCommand.ToggleTerminal"/>, kept here for its QA callers.</summary>
internal enum AppCommand
{
    Exit,

    /// <summary>The selected tab's Undo / Redo through its operation journal (Edit menu, Ctrl+Z / Ctrl+Shift+Z and
    /// Ctrl+Y).</summary>
    Undo,
    Redo,

    /// <summary><see cref="ShortcutCommand.ToggleTerminal"/>.</summary>
    ToggleTerminal,
}

/// <summary>Where the keyboard focus is when a key is resolved (<see cref="Accelerators.Resolve"/>).</summary>
internal enum KeyFocus
{
    /// <summary>Anywhere but text or a terminal page.</summary>
    Root,

    /// <summary>A text control with its own undo (<see cref="Accelerators.HasTextFocus"/>).</summary>
    Text,

    /// <summary>A terminal page (<see cref="TerminalWebView.HasFocus"/>).</summary>
    Terminal,
}

/// <summary>
/// The window's keyboard shortcuts, all in one place, read from the live bindings (<see cref="ShortcutStore"/>; the
/// Mac's menu key equivalents, HistqApp.swift makeMainMenu and applyShortcuts at d4ecc67, Ctrl for Cmd). One
/// <c>PreviewKeyDown</c> on the window's root maps the key to a <see cref="KeyCombo"/> (<see cref="ComboOf"/>) and runs
/// the global command it is bound to now (<see cref="Resolve"/>), before the focused control sees it, so each fires once
/// wherever the focus is and a rebound command never fires from its old key; the menu items only show their text. The
/// fixed keys stay outside the bindings: Undo / Redo (only with the focus outside text, which keeps its own undo), Exit
/// and F10 (the app menu; only without modifiers, so Shift+F10 reaches the focused control). Windows: Ctrl+9 selects the
/// last tab (Windows' convention; the Mac's Cmd+9 the ninth). The Commit group (Commit, Stage All & Commit, Stage All,
/// Unstage All, Focus Commit Message) is never run here: the WIP panel runs it while it shows
/// (<see cref="Detail.WipPanel"/>). The commands with no Windows action yet (Create Branch, Open in Terminal) resolve
/// but leave the key to the focused control. Keyboard Shortcuts opens Settings › Keyboard Shortcuts. Command
/// Palette toggles the palette (<see cref="CommandPalette"/>), File History opens the file search
/// (<see cref="FileSearchModal"/>); while one of them shows, its popup takes the keys typed in it.
/// <para>
/// Ctrl+Alt chords are left alone while a text control has the focus (AltGr is Ctrl+Alt: typing wins). A dialog up in
/// the window takes the key and nothing runs (the tabs behind an unsaved-edit prompt never switch). A held key repeats
/// only the tab and zoom commands.
/// </para>
/// <para>
/// While a terminal page has the focus (<see cref="TerminalWebView.HasFocus"/>) none of these run, whether or not the
/// WebView2 control forwards the key: every key goes to the shell (Ctrl+W, Ctrl+T, Ctrl+Q, Ctrl+Z, Ctrl+S, F10, …), and
/// the app keys (Ctrl+`, Ctrl+Tab / Ctrl+Shift+Tab, Ctrl+Shift+N/T/W, Ctrl+, and Ctrl+1…9) come only as the page's
/// <c>shortcut</c> messages (<see cref="RunTerminalShortcut"/>), so each runs once, and only for the command bound to
/// that key now.
/// </para>
/// </summary>
internal static class Accelerators
{
    /// <summary>The backtick key of a US layout (VK_OEM_3): VirtualKey has no member for it.</summary>
    private const VirtualKey Backtick = (VirtualKey)192;

    /// <summary>MAPVK_VK_TO_VSC: the key's scan code.</summary>
    private const uint MapVkToScan = 0;

    /// <summary>ToUnicodeEx's flag that leaves the keyboard state alone (a pending dead key stays pending).</summary>
    private const uint NoStateChange = 4;

    /// <summary>The fixed keys (reserved, so no binding takes them): their id, combo, and whether they run with the
    /// focus in text.</summary>
    private static readonly (string Id, KeyCombo Combo, bool InText)[] FixedKeys =
    [
        ("undo", Combo("@z"), false),
        ("redo", Combo("@y"), false),
        ("redo", Combo("$@z"), false),
        ("exit", Combo("@q"), true),
        ("appMenu", Combo("f10"), true),
    ];

    /// <summary>The terminal page's <c>shortcut</c> names (terminal.js appKey) and their default keys: M10's app-kept
    /// set, the only keys that leave a focused terminal.</summary>
    private static readonly Dictionary<string, KeyCombo> TerminalNames = new(StringComparer.Ordinal)
    {
        ["toggle-terminal"] = Combo("@`"),
        ["next-tab"] = Combo("@tab"),
        ["prev-tab"] = Combo("$@tab"),
        ["new-window"] = Combo("$@n"),
        ["reopen-tab"] = Combo("$@t"),
        ["close-window"] = Combo("$@w"),
        ["settings"] = Combo("@,"),
        ["tab-1"] = Combo("@1"),
        ["tab-2"] = Combo("@2"),
        ["tab-3"] = Combo("@3"),
        ["tab-4"] = Combo("@4"),
        ["tab-5"] = Combo("@5"),
        ["tab-6"] = Combo("@6"),
        ["tab-7"] = Combo("@7"),
        ["tab-8"] = Combo("@8"),
        ["tab-9"] = Combo("@9"),
    };

    /// <summary>The shortcut a fixed menu item shows: Undo Ctrl+Z, Redo Windows' own Ctrl+Y (Ctrl+Shift+Z works too),
    /// Exit Ctrl+Q (Toggle Terminal's is its live key, <see cref="ShortcutStore.Display"/>).</summary>
    public static string ShortcutText(AppCommand command) => command switch
    {
        AppCommand.Undo => "Ctrl+Z",
        AppCommand.Redo => "Ctrl+Y",
        AppCommand.Exit => "Ctrl+Q",
        _ => "",
    };

    /// <summary>Runs <paramref name="command"/> in <paramref name="window"/> (a menu click or its key).</summary>
    public static void Run(AppCommand command, MainWindow window)
    {
        switch (command)
        {
            case AppCommand.Exit:
                window.Manager.QuitAll();
                break;
            case AppCommand.Undo:
            case AppCommand.Redo:
                // The session checks again (a write running, a dialog up in this window, nothing to step): a refused
                // step does nothing. The window's root, never null: Undo stays off while a dialog is up in it.
                if (window.SelectedSession is { } session && window.Content?.XamlRoot is { } root)
                    _ = command == AppCommand.Undo ? session.UndoAsync(root) : session.RedoAsync(root);
                break;
            case AppCommand.ToggleTerminal:
                Run(ShortcutCommand.ToggleTerminal, window);
                break;
        }
    }

    /// <summary>
    /// Runs the global <paramref name="command"/> in <paramref name="window"/> (a menu click or its key), each behind
    /// the same check as its menu item or button: Apply Patch with a repo tab whose rows are in and no operation
    /// running, the side panels' toggles as View's items (<see cref="CanToggleSidebar"/>), the Repository commands as the
    /// command bar's buttons (<see cref="CommandBar.RunRepoCommand"/>). A pending command (<see cref="IsPending"/>)
    /// and the Commit group do nothing here.
    /// </summary>
    public static void Run(ShortcutCommand command, MainWindow window)
    {
        WindowManager manager = window.Manager;
        RepoTabSession? session = window.SelectedSession;
        switch (command)
        {
            case ShortcutCommand.Settings:
                manager.OpenSettings();
                break;
            case ShortcutCommand.KeyboardShortcuts:
                manager.OpenSettings("shortcuts");
                break;
            case ShortcutCommand.NewWindow:
                manager.NewWindow(window);
                break;
            case ShortcutCommand.NewTab:
                window.Apply(model => model.OpenTab(null));
                break;
            case ShortcutCommand.Open:
                manager.ChooseFolder(window);
                break;
            case ShortcutCommand.Clone:
                _ = manager.CloneAsync(window);
                break;
            case ShortcutCommand.ApplyPatch when CanApplyPatch(session):
                _ = ApplyPatchDialog.FromFileAsync(window, session!);
                break;
            case ShortcutCommand.ApplyClipboardPatch when CanApplyPatch(session):
                _ = ApplyPatchDialog.FromClipboardAsync(window, session!);
                break;
            case ShortcutCommand.NewWorkspace:
                manager.NewWorkspace(window);
                break;
            case ShortcutCommand.OpenWorkspace:
                manager.ChooseWorkspace(window);
                break;
            case ShortcutCommand.SaveWorkspaceAs:
                manager.SaveWorkspaceAs(window);
                break;
            case ShortcutCommand.CloseWorkspace when window.Workspace is { IsClosing: false }:
                manager.CloseWorkspace(window);
                break;
            case ShortcutCommand.Save:
                session?.SaveShownEditor();
                break;
            case ShortcutCommand.CloseTab:
                // Asks first about the tab's unsaved editor text; the window closes with its last tab. By id: another tab
                // may be selected while a Save runs.
                if (window.Tabs.SelectedTabId is { } selected)
                    _ = manager.CloseTabsAsync(window, [selected], model => model.CloseTab(selected));
                else
                    _ = manager.CloseTabsAsync(window, [], model => model.CloseSelectedTab());
                break;
            case ShortcutCommand.ReopenClosedTab:
                // At once: the reopened tab's folder is checked off the UI thread (WindowTabs.FolderChecksNeeded). An
                // archive entry popping out asks first about the popped-out tab's unsaved editor text.
                _ = manager.TryOpenArchivedAsync(window, model => model.ReopensArchived,
                    model => model.ReopenClosedTab());
                break;
            case ShortcutCommand.CloseWindow:
                // Asks first about its tabs' unsaved editor text.
                _ = manager.TryCloseWindowAsync(window);
                break;
            case ShortcutCommand.Find:
                // The shown repo tab's: the open diff's find in file (the editor's while it shows), else the graph's.
                (window.SelectedMenuHost as RepoLayoutView)?.Find();
                break;
            case ShortcutCommand.ToggleTerminal:
                // Nothing on a Welcome tab (no mounted repo layout): WindowTerminals checks.
                if (window.Tabs.SelectedTabId is { } tab)
                    window.Terminals.Toggle(tab);
                break;
            case ShortcutCommand.ToggleSidebar when CanToggleSidebar(window):
                manager.ToggleSidebar();
                break;
            case ShortcutCommand.ToggleDetail when CanToggleDetail(window):
                manager.ToggleDetail();
                break;
            case ShortcutCommand.ToggleTabPosition:
                manager.SetTabPosition(window.TabPosition == TabPosition.Left ? TabPosition.Top : TabPosition.Left);
                break;
            case ShortcutCommand.LayoutClassic:
                manager.SetLayoutPreset(LayoutPreset.Classic);
                break;
            case ShortcutCommand.LayoutStacked:
                manager.SetLayoutPreset(LayoutPreset.Stacked);
                break;
            case ShortcutCommand.LayoutColumns:
                manager.SetLayoutPreset(LayoutPreset.Columns);
                break;
            case ShortcutCommand.LayoutFocus:
                manager.SetLayoutPreset(LayoutPreset.Focus);
                break;
            case ShortcutCommand.ResetLayout:
                manager.ResetLayout();
                break;
            case ShortcutCommand.ZoomIn:
                _ = manager.ZoomCodeFont(1);
                break;
            case ShortcutCommand.ZoomOut:
                _ = manager.ZoomCodeFont(-1);
                break;
            case ShortcutCommand.ActualSize:
                _ = manager.ZoomCodeFont(0);
                break;
            case ShortcutCommand.NextTab:
                Cycle(window, 1);
                break;
            case ShortcutCommand.PreviousTab:
                Cycle(window, -1);
                break;
            case >= ShortcutCommand.Tab1 and <= ShortcutCommand.Tab9:
                SelectNth(window, command - ShortcutCommand.Tab1);
                break;
            case ShortcutCommand.FetchAll or ShortcutCommand.Pull or ShortcutCommand.Push or ShortcutCommand.Stash
                or ShortcutCommand.PopStash:
                window.CommandBar.RunRepoCommand(command);
                break;
            case ShortcutCommand.ShowInFinder when session is not null && window.Tabs.SelectedIndex is { } index
                && window.Tabs.Tabs[index].Path is { } path:
                ExplorerReveal.Show(window, "Show in Explorer", path, "The repository's folder is gone.");
                break;
            case ShortcutCommand.CommandPalette:
                // Opens the palette over the window, or closes it (HistqApp.swift togglePalette at d4ecc67).
                CommandPalette.Toggle(window);
                break;
            case ShortcutCommand.FileHistory when session is not null:
                // Repository › File History…: the file search that opens a file's history (showFileHistory at d4ecc67).
                FileSearchModal.Show(window, session, FileSearchMode.History);
                break;
        }
    }

    /// <summary>The commands that resolve but have no Windows action in this build: their key goes on to the focused
    /// control and their menu item, if any, is greyed.</summary>
    internal static bool IsPending(ShortcutCommand command) =>
        command is ShortcutCommand.CreateBranch or ShortcutCommand.OpenInTerminal;

    /// <summary>Apply Patch…'s check (RepoMenus.repository at 888c259): a repo tab with its rows and no operation
    /// running.</summary>
    internal static bool CanApplyPatch(RepoTabSession? session) =>
        session is { HasRows: true, ApplyPatchMenuReason: null };

    /// <summary>View › Hide / Show Sidebar's check (HistqApp.swift canTogglePanel at d4ecc67): a repo tab, not in
    /// Focus.</summary>
    internal static bool CanToggleSidebar(MainWindow window) =>
        window.SelectedSession is not null && window.Manager.CurrentLayoutPreset != LayoutPreset.Focus;

    /// <summary>View › Hide / Show Detail's check: as the sidebar's, and no pull request open outside Stacked.</summary>
    internal static bool CanToggleDetail(MainWindow window)
    {
        LayoutPreset preset = window.Manager.CurrentLayoutPreset;
        return window.SelectedSession is { } session && preset != LayoutPreset.Focus
            && !(session.OpenHosted is HostedItem.PullRequest && preset != LayoutPreset.Stacked);
    }

    /// <summary>
    /// The global command <paramref name="combo"/> runs with the focus at <paramref name="focus"/>, or null: from a
    /// terminal page only an app-kept key (M10's set, <see cref="TerminalNames"/>), from text no Ctrl+Alt chord (AltGr).
    /// <paramref name="wip"/>: only the Commit group (the WIP panel's keys), else everything but it. Hidden commands
    /// never resolve. Pure: nothing runs (the QA probe asks it too).
    /// </summary>
    internal static ShortcutCommand? Resolve(ShortcutBindings bindings, KeyCombo combo, KeyFocus focus, bool wip = false)
    {
        if (focus == KeyFocus.Terminal && !TerminalNames.ContainsValue(combo))
            return null;
        if (focus == KeyFocus.Text && combo.HasControl && combo.Modifiers.HasFlag(KeyModifiers.Alt))
            return null;
        foreach (ShortcutCommand command in ShortcutCommands.All)
        {
            if (command.Scope == ShortcutScope.Global && !command.IsHidden
                && (command.Group == ShortcutGroup.Commit) == wip && bindings.Combos(command).Contains(combo))
                return command;
        }

        return null;
    }

    /// <summary>The fixed key <paramref name="combo"/> is with the focus at <paramref name="focus"/> ("undo", "redo",
    /// "exit", "appMenu"), or null: none from a terminal page, no Undo / Redo from text.</summary>
    private static string? Fixed(KeyCombo combo, KeyFocus focus)
    {
        if (focus == KeyFocus.Terminal)
            return null;
        foreach ((string id, KeyCombo key, bool inText) in FixedKeys)
        {
            if (key == combo && (inText || focus != KeyFocus.Text))
                return id;
        }

        return null;
    }

#if HISTQ_QA
    /// <summary>
    /// QA (the AI chat probe's Ctrl+W stamp): a key reached <see cref="Register"/>'s root handler, told before it is
    /// mapped or run. A shortcut's command runs in that handler (Ctrl+W closes the tab and stops its chat turn in the same
    /// call), so a probe handler added later on the same root would only see the key after the command ran.
    /// </summary>
    internal static event Action<MainWindow, VirtualKey>? QaKeyDown;

    /// <summary>
    /// QA (the shortcut probe): the id of what <paramref name="combo"/> would run, nothing run. <paramref name="context"/>
    /// is "root", "text", "terminal" or "wip" (the WIP panel shown: its Commit group first, then the root's). A fixed
    /// key answers "undo", "redo", "exit" or "appMenu"; a global command its Mac id (a pending one too); else null.
    /// </summary>
    internal static string? QaResolve(ShortcutBindings bindings, KeyCombo combo, string context)
    {
        if (string.Equals(context, "wip", StringComparison.Ordinal)
            && Resolve(bindings, combo, KeyFocus.Root, wip: true) is { } commit)
            return commit.Id;
        KeyFocus focus = context switch
        {
            "text" => KeyFocus.Text,
            "terminal" => KeyFocus.Terminal,
            _ => KeyFocus.Root,
        };
        return Fixed(combo, focus) ?? Resolve(bindings, combo, focus)?.Id;
    }
#endif

    /// <summary>
    /// An app key pressed in a focused terminal page (terminal.js onKey's <c>shortcut</c> message; the XAML handlers
    /// leave keys alone then): the name's default key (toggle-terminal Ctrl+`, next-tab Ctrl+Tab, prev-tab
    /// Ctrl+Shift+Tab, new-window Ctrl+Shift+N, reopen-tab Ctrl+Shift+T, close-window Ctrl+Shift+W, settings Ctrl+,,
    /// tab-1…tab-9 Ctrl+1…9) runs the command bound to that key now, if any, in <paramref name="window"/>; any other
    /// name does nothing.
    /// </summary>
    internal static void RunTerminalShortcut(MainWindow window, string name)
    {
        if (TerminalNames.TryGetValue(name, out KeyCombo combo)
            && Resolve(window.Manager.Shortcuts.Bindings, combo, KeyFocus.Terminal) is { } command
            && !IsPending(command))
            Run(command, window);
    }

    /// <summary>Takes every shortcut on <paramref name="scope"/> (the window's root) for <paramref name="window"/>;
    /// F10 runs <paramref name="openAppMenu"/>.</summary>
    public static void Register(UIElement scope, MainWindow window, Action openAppMenu)
    {
        // On the way down, before the focused control: Ctrl+Tab before a control takes Tab for focus moves, Ctrl+1…9,
        // Ctrl+Q and the others before the file editor's text control takes them as format keys of its own.
        scope.PreviewKeyDown += (_, e) =>
        {
#if HISTQ_QA
            QaKeyDown?.Invoke(window, e.Key);
#endif
            if (!MayBeShortcut(e.Key) || scope.XamlRoot is not { } root || TerminalWebView.HasFocus(root) || ComboOf(e.Key) is not { } combo)
                return;
            KeyFocus focus = HasTextFocus(root) ? KeyFocus.Text : KeyFocus.Root;
            string? fixedKey = Fixed(combo, focus);
            ShortcutCommand? command = fixedKey is null ? Resolve(window.Manager.Shortcuts.Bindings, combo, focus) : null;
            if (fixedKey is null && (command is not { } found || IsPending(found)))
                return;
            e.Handled = true;
            // A dialog up in this window (an unsaved-edit prompt) keeps them: the tabs behind it never switch.
            if (DialogUp(root))
                return;
            bool repeat = e.KeyStatus.WasKeyDown;
            if (command is { } bound)
            {
                if (!repeat || bound is ShortcutCommand.NextTab or ShortcutCommand.PreviousTab
                        or ShortcutCommand.ZoomIn or ShortcutCommand.ZoomOut
                        or (>= ShortcutCommand.Tab1 and <= ShortcutCommand.Tab9))
                    Run(bound, window);
            }
            else if (!repeat)
            {
                // A held key repeats nothing: one press, one step.
                switch (fixedKey)
                {
                    case "undo":
                        Run(AppCommand.Undo, window);
                        break;
                    case "redo":
                        Run(AppCommand.Redo, window);
                        break;
                    case "exit":
                        Run(AppCommand.Exit, window);
                        break;
                    default:
                        openAppMenu();
                        break;
                }
            }
        };
    }

    /// <summary>A global key has Ctrl or is an F-key (<see cref="ShortcutBindings.Refusal"/>): anything else is typing,
    /// left alone at once, before any mapping.</summary>
    internal static bool MayBeShortcut(VirtualKey key) =>
        IsDown(VirtualKey.Control) || key is >= VirtualKey.F1 and <= VirtualKey.F24;

    /// <summary>
    /// The combo of a key pressed now (Ctrl, Alt and Shift as held; null with a Windows key held or for a key with no
    /// token). A letter is its key's letter (Windows' letter keys follow the layout), a top-row or keypad digit its digit
    /// (Ctrl+1 on any layout, as terminal.js), VK_OEM_3 the backtick (as terminal.js); another key is the character the
    /// layout types for it with Shift as held ("+" for Shift+= on a US layout; a dead key none), read without touching
    /// the keyboard state.
    /// </summary>
    internal static KeyCombo? ComboOf(VirtualKey key)
    {
        if (IsDown(VirtualKey.LeftWindows) || IsDown(VirtualKey.RightWindows))
            return null;
        bool shift = IsDown(VirtualKey.Shift);
        KeyModifiers modifiers = (IsDown(VirtualKey.Control) ? KeyModifiers.Control : KeyModifiers.None)
            | (IsDown(VirtualKey.Menu) ? KeyModifiers.Alt : KeyModifiers.None)
            | (shift ? KeyModifiers.Shift : KeyModifiers.None);
        string? token = key switch
        {
            >= VirtualKey.A and <= VirtualKey.Z => ((char)('a' + (key - VirtualKey.A))).ToString(),
            >= VirtualKey.Number0 and <= VirtualKey.Number9 when !shift => ((char)('0' + (key - VirtualKey.Number0))).ToString(),
            >= VirtualKey.NumberPad0 and <= VirtualKey.NumberPad9 => ((char)('0' + (key - VirtualKey.NumberPad0))).ToString(),
            VirtualKey.Add => "+",
            VirtualKey.Subtract => "-",
            VirtualKey.Enter => "return",
            VirtualKey.Tab => "tab",
            VirtualKey.Back => "delete",
            VirtualKey.Escape => "escape",
            VirtualKey.Space => "space",
            VirtualKey.Up => "up",
            VirtualKey.Down => "down",
            VirtualKey.Left => "left",
            VirtualKey.Right => "right",
            >= VirtualKey.F1 and <= VirtualKey.F19 => "f" + (key - VirtualKey.F1 + 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
            Backtick when !shift => "`",
            _ => LayoutCharacter(key, shift),
        };
        return KeyCombo.Make(token, modifiers);
    }

    /// <summary>The character <paramref name="key"/> types on the thread's keyboard layout with only Shift as given,
    /// lowercased (a cased letter keeps Shift as a modifier); null for none or a dead key. ToUnicodeEx's no-state-change
    /// flag keeps a pending dead key for the text that follows.</summary>
    private static string? LayoutCharacter(VirtualKey key, bool shift)
    {
        if (key is < VirtualKey.Space or (>= VirtualKey.LeftWindows and <= VirtualKey.Sleep)
            or (>= VirtualKey.F1 and <= VirtualKey.F24) or (>= VirtualKey.Shift and <= VirtualKey.Menu)
            or (>= VirtualKey.LeftShift and <= VirtualKey.RightMenu))
            return null;
        var state = new byte[256];
        if (shift)
            state[(int)VirtualKey.Shift] = 0x80;
        var buffer = new char[4];
        int count = ToUnicodeEx((uint)key, MapVirtualKeyW((uint)key, MapVkToScan), state, buffer, buffer.Length,
            NoStateChange, GetKeyboardLayout(0));
        return count is 1 or 2 ? new string(buffer, 0, count).ToLowerInvariant() : null;
    }

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKeyW(uint code, uint mapType);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ToUnicodeEx(uint key, uint scanCode, byte[] keyState, [Out] char[] buffer, int bufferSize,
        uint flags, IntPtr layout);

    [DllImport("user32.dll")]
    private static extern IntPtr GetKeyboardLayout(uint thread);

    /// <summary>The keyboard focus is in a text control that has its own undo (a TextBox, also inside an AutoSuggestBox
    /// or a NumberBox, a RichEditBox, a PasswordBox), in the file editor or in the conflict Output (its own undo of
    /// ticks and region edits): walked up the visual tree.</summary>
    internal static bool HasTextFocus(XamlRoot root)
    {
        for (var node = FocusManager.GetFocusedElement(root) as DependencyObject; node is not null;
             node = VisualTreeHelper.GetParent(node))
        {
            if (node is TextBox or RichEditBox or PasswordBox or FileEditorView or ConflictOutputView)
                return true;
        }

        return false;
    }

    /// <summary>A ContentDialog is up in <paramref name="root"/>'s window.</summary>
    internal static bool DialogUp(XamlRoot root) =>
        VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(popup => popup.Child is ContentDialog);

    private static bool IsDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    /// <summary>A literal of this file; a typo throws at once.</summary>
    private static KeyCombo Combo(string stored) =>
        KeyCombo.Parse(stored) ?? throw new InvalidOperationException($"Bad shortcut literal {stored}");

    /// <summary>Ctrl+Tab / Ctrl+Shift+Tab: the next (previous) shown tab, round the end.</summary>
    private static void Cycle(MainWindow window, int step)
    {
        IReadOnlyList<Guid> shown = window.Tabs.ShownTabs;
        if (shown.Count < 2)
            return;
        int at = window.Tabs.SelectedTabId is { } selected ? IndexOf(shown, selected) : -1;
        int next = at < 0 ? 0 : (at + step + shown.Count) % shown.Count;
        window.Apply(model => model.SelectTab(shown[next]));
    }

    /// <summary>Ctrl+1…8: the nth shown tab (0-based <paramref name="n"/>); Ctrl+9 (n 8): the last.</summary>
    private static void SelectNth(MainWindow window, int n)
    {
        IReadOnlyList<Guid> shown = window.Tabs.ShownTabs;
        if (shown.Count == 0 || (n < 8 && n >= shown.Count))
            return;
        Guid id = n < 8 ? shown[n] : shown[^1];
        window.Apply(model => model.SelectTab(id));
    }

    private static int IndexOf(IReadOnlyList<Guid> ids, Guid id)
    {
        for (int index = 0; index < ids.Count; index++)
        {
            if (ids[index] == id)
                return index;
        }

        return -1;
    }
}
