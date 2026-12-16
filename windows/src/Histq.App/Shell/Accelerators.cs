using System.Runtime.InteropServices;
using Histq.App.Conflict;
using Histq.App.Editor;
using Histq.App.Terminal;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI.Core;

namespace Histq.App.Shell;

/// <summary>A command of the app menu's File and Edit menus (HistqApp.swift makeMainMenu), with its shortcut.</summary>
internal enum AppCommand
{
    NewWindow,
    NewTab,
    Open,
    CloseTab,
    ReopenClosedTab,
    CloseWindow,
    Exit,

    /// <summary>The selected tab's Undo / Redo through its operation journal (Edit menu, Ctrl+Z / Ctrl+Shift+Z and
    /// Ctrl+Y).</summary>
    Undo,
    Redo,

    /// <summary>Settings… (Ctrl+,, the Mac's Cmd+,): the app's one Settings window (<see cref="WindowManager.OpenSettings"/>).</summary>
    Settings,

    /// <summary>View › Show / Hide Terminal and the command bar's Terminal button (Ctrl+`, the Mac's ⌃`;
    /// KeyBindings.swift 219, 269, 303 at ee39bcc): the selected repo tab's drawer
    /// (<see cref="WindowTerminals.Toggle"/>).</summary>
    ToggleTerminal,
}

/// <summary>
/// The window's keyboard shortcuts, all in one place (the File menu of App/HistqApp.swift at 6fa6d40, Ctrl for Cmd, and
/// design header-and-tab-row.md §3.12): New Window Ctrl+Shift+N (in the window's workspace), New Tab Ctrl+T (Ctrl+N too, unlisted, as on the Mac),
/// Open… Ctrl+O, Close Tab Ctrl+W (the window closes with its last tab), Reopen Closed Tab Ctrl+Shift+T, Close Window
/// Ctrl+Shift+W, Exit Ctrl+Q; Ctrl+Tab / Ctrl+Shift+Tab cycle the shown tabs, Ctrl+1…8 select the nth shown tab and
/// Ctrl+9 the last (Windows additions); F10 opens the app menu; Ctrl+S saves the selected tab's file editor while its
/// Edit tab shows (Cmd-S at 52c12c9; the editor's text control takes it too); Undo Ctrl+Z and Redo Ctrl+Shift+Z or
/// Ctrl+Y step the selected tab's operation journal (GraphView.swift 388-400 at 52c12c9), only while the focus is not in
/// a text field, the editor or a dialog's text field (those keep their own text undo). Registered once on the window's root, so they work
/// wherever the focus is and each fires once; the menu items only show their text. Ctrl+F is the shown repo tab's own
/// (RepoLayoutView: the open diff's find in file while a diff shows, else the graph's search), so a kept tab's layout
/// leaves it to the tab on screen. Ctrl+, opens Settings (<see cref="WindowManager.OpenSettings"/>) wherever the focus
/// is, a text field too, as the Mac's Cmd+,. Ctrl+` toggles the selected repo tab's terminal drawer wherever the focus
/// is, the file editor too.
/// <para>
/// While a terminal page has the focus (<see cref="TerminalWebView.HasFocus"/>) none of these run, whether or not the
/// WebView2 control forwards the key: every key goes to the shell (Ctrl+W, Ctrl+T, Ctrl+Q, Ctrl+Z, Ctrl+S, F10, …), and
/// the app keys (Ctrl+`, Ctrl+Tab / Ctrl+Shift+Tab, Ctrl+Shift+N/T/W, Ctrl+, and Ctrl+1…9) come only as the page's
/// <c>shortcut</c> messages (<see cref="RunTerminalShortcut"/>), so each runs once.
/// </para>
/// </summary>
internal static class Accelerators
{
    private const VirtualKeyModifiers Ctrl = VirtualKeyModifiers.Control;
    private const VirtualKeyModifiers CtrlShift = VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift;

    /// <summary>The comma key (VK_OEM_COMMA): VirtualKey has no member for it.</summary>
    private const VirtualKey Comma = (VirtualKey)188;

    /// <summary>The backtick key of a US layout (VK_OEM_3): VirtualKey has no member for it.</summary>
    private const VirtualKey Backtick = (VirtualKey)192;

    /// <summary>MAPVK_VK_TO_CHAR: the key's unshifted character on the thread's layout, a dead key with the top bit
    /// set; 0 for none.</summary>
    private const uint MapVkToChar = 2;

    private static readonly (AppCommand Command, VirtualKey Key, VirtualKeyModifiers Modifiers)[] Shortcuts =
    [
        (AppCommand.NewWindow, VirtualKey.N, CtrlShift),
        (AppCommand.NewTab, VirtualKey.T, Ctrl),
        (AppCommand.NewTab, VirtualKey.N, Ctrl),
        (AppCommand.Open, VirtualKey.O, Ctrl),
        (AppCommand.CloseTab, VirtualKey.W, Ctrl),
        (AppCommand.ReopenClosedTab, VirtualKey.T, CtrlShift),
        (AppCommand.CloseWindow, VirtualKey.W, CtrlShift),
        (AppCommand.Exit, VirtualKey.Q, Ctrl),
        (AppCommand.ToggleTerminal, Backtick, Ctrl),
    ];

    /// <summary>The shortcut a menu item shows: the command's first one ("Ctrl+Shift+T"); Redo shows Windows' own
    /// Ctrl+Y (Ctrl+Shift+Z works too); Settings shows Ctrl+,; Toggle Terminal Ctrl+`.</summary>
    public static string ShortcutText(AppCommand command)
    {
        if (command == AppCommand.Settings)
            return "Ctrl+,";
        if (command == AppCommand.ToggleTerminal)
            return "Ctrl+`";
        if (command is AppCommand.Undo or AppCommand.Redo)
            return command == AppCommand.Undo ? "Ctrl+Z" : "Ctrl+Y";
        var (_, key, modifiers) = Array.Find(Shortcuts, shortcut => shortcut.Command == command);
        return (modifiers.HasFlag(VirtualKeyModifiers.Control) ? "Ctrl+" : string.Empty)
            + (modifiers.HasFlag(VirtualKeyModifiers.Shift) ? "Shift+" : string.Empty)
            + key;
    }

    /// <summary>Runs <paramref name="command"/> in <paramref name="window"/> (a menu click or its shortcut).</summary>
    public static void Run(AppCommand command, MainWindow window)
    {
        switch (command)
        {
            case AppCommand.NewWindow:
                window.Manager.NewWindow(window);
                break;
            case AppCommand.NewTab:
                window.Apply(model => model.OpenTab(null));
                break;
            case AppCommand.Open:
                window.Manager.ChooseFolder(window);
                break;
            case AppCommand.CloseTab:
                // Asks first about the tab's unsaved editor text; the window closes with its last tab. By id: another tab
                // may be selected while a Save runs.
                if (window.Tabs.SelectedTabId is { } selected)
                    _ = window.Manager.CloseTabsAsync(window, [selected], model => model.CloseTab(selected));
                else
                    _ = window.Manager.CloseTabsAsync(window, [], model => model.CloseSelectedTab());
                break;
            case AppCommand.ReopenClosedTab:
                // At once: the reopened tab's folder is checked off the UI thread (WindowTabs.FolderChecksNeeded). An
                // archive entry popping out asks first about the popped-out tab's unsaved editor text.
                _ = window.Manager.TryOpenArchivedAsync(window, model => model.ReopensArchived,
                    model => model.ReopenClosedTab());
                break;
            case AppCommand.CloseWindow:
                // Asks first about its tabs' unsaved editor text.
                _ = window.Manager.TryCloseWindowAsync(window);
                break;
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
            case AppCommand.Settings:
                window.Manager.OpenSettings();
                break;
            case AppCommand.ToggleTerminal:
                // Nothing on a Welcome tab (no mounted repo layout): WindowTerminals checks.
                if (window.Tabs.SelectedTabId is { } tab)
                    window.Terminals.Toggle(tab);
                break;
        }
    }

    /// <summary>
    /// An app key pressed in a focused terminal page (terminal.js onKey's <c>shortcut</c> message; the XAML handlers
    /// leave keys alone then): toggle-terminal, next-tab, prev-tab, new-window, reopen-tab, close-window, settings and
    /// tab-1…tab-9 run their command in <paramref name="window"/>; any other name does nothing.
    /// </summary>
    internal static void RunTerminalShortcut(MainWindow window, string name)
    {
        switch (name)
        {
            case "toggle-terminal":
                Run(AppCommand.ToggleTerminal, window);
                break;
            case "next-tab":
                Cycle(window, 1);
                break;
            case "prev-tab":
                Cycle(window, -1);
                break;
            case "new-window":
                Run(AppCommand.NewWindow, window);
                break;
            case "reopen-tab":
                Run(AppCommand.ReopenClosedTab, window);
                break;
            case "close-window":
                Run(AppCommand.CloseWindow, window);
                break;
            case "settings":
                Run(AppCommand.Settings, window);
                break;
            case ['t', 'a', 'b', '-', >= '1' and <= '9' and var digit]:
                SelectNth(window, digit - '1');
                break;
        }
    }

    /// <summary>Registers every shortcut on <paramref name="scope"/> (the window's root) for
    /// <paramref name="window"/>; F10 runs <paramref name="openAppMenu"/>.</summary>
    public static void Register(UIElement scope, MainWindow window, Action openAppMenu)
    {
        foreach (var (command, key, modifiers) in Shortcuts)
            Add(scope, key, modifiers, () => Run(command, window));

        for (int n = 0; n < 9; n++)
        {
            int nth = n;
            Add(scope, VirtualKey.Number1 + n, Ctrl, () => SelectNth(window, nth));
        }

        Add(scope, VirtualKey.F10, VirtualKeyModifiers.None, openAppMenu);
        Add(scope, VirtualKey.S, Ctrl, () => window.SelectedSession?.SaveShownEditor());

        // Ctrl+Tab on the way down, before the focused control can take Tab for focus moves (an accelerator on Tab is
        // the fallback should this not see it in the VM).
        // Ctrl+Q and Ctrl+1…9 too: the file editor's text control takes them (format keys of its own: line spacing for
        // Ctrl+1, 2 and 5), so their accelerators never fire while the editor has the focus (VM-checked).
        // Ctrl+Z, Ctrl+Shift+Z and Ctrl+Y here as well, and only with the focus outside text: this runs before the
        // focused control sees the key, so a text field, the editor (its own PreviewKeyDown steps its text undo) and a
        // dialog's text field get it untouched, and the journal never steps then.
        // Ctrl+, here too (no accelerator: VirtualKey has no comma), and with the focus in text as well: it is app-level.
        // Ctrl+` too, so the file editor's text control never takes it, and matched by its character on a layout whose
        // backtick is on another key.
        // A focused terminal page keeps every key (its app keys come as shortcut messages).
        scope.PreviewKeyDown += (_, e) =>
        {
            if (!IsDown(VirtualKey.Control) || IsDown(VirtualKey.Menu) || IsDown(VirtualKey.LeftWindows)
                || IsDown(VirtualKey.RightWindows) || TerminalWebView.HasFocus(scope.XamlRoot))
                return;
            bool shift = IsDown(VirtualKey.Shift);
            bool history = e.Key == VirtualKey.Z || (e.Key == VirtualKey.Y && !shift);
            if (history && (scope.XamlRoot is not { } focusRoot || HasTextFocus(focusRoot)))
                return;
            bool settings = e.Key == Comma && !shift;
            bool terminal = !shift && IsBacktick(e.Key);
            bool ours = history || settings || terminal || e.Key == VirtualKey.Tab
                || (!shift && (e.Key == VirtualKey.Q || e.Key is >= VirtualKey.Number1 and <= VirtualKey.Number9));
            // A dialog up in this window (an unsaved-edit prompt) keeps them: the tabs behind it never switch.
            if (ours && scope.XamlRoot is { } root
                && VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(popup => popup.Child is ContentDialog))
            {
                e.Handled = true;
                return;
            }

            if (e.Key == VirtualKey.Tab)
            {
                e.Handled = true;
                Cycle(window, shift ? -1 : 1);
            }
            else if (e.Key == VirtualKey.Q && !shift)
            {
                e.Handled = true;
                Run(AppCommand.Exit, window);
            }
            else if (e.Key is >= VirtualKey.Number1 and <= VirtualKey.Number9 && !shift)
            {
                e.Handled = true;
                SelectNth(window, e.Key - VirtualKey.Number1);
            }
            else if (history)
            {
                e.Handled = true;
                // A held key repeats nothing: one press, one step.
                if (!e.KeyStatus.WasKeyDown)
                    Run(e.Key == VirtualKey.Z && !shift ? AppCommand.Undo : AppCommand.Redo, window);
            }
            else if (settings)
            {
                e.Handled = true;
                if (!e.KeyStatus.WasKeyDown)
                    Run(AppCommand.Settings, window);
            }
            else if (terminal)
            {
                e.Handled = true;
                if (!e.KeyStatus.WasKeyDown)
                    Run(AppCommand.ToggleTerminal, window);
            }
        };
    }

    /// <summary>Ctrl+`'s key: VK_OEM_3, or the key whose character (unshifted, not a dead key) is a backtick on the
    /// current keyboard layout (terminal.js matches the same way).</summary>
    private static bool IsBacktick(VirtualKey key)
    {
        if (key == Backtick)
            return true;
        if (key is < VirtualKey.Space or >= VirtualKey.Number0 and <= VirtualKey.Z)
            return false;
        // A dead key's value has its top bit set, so it never equals the character.
        return MapVirtualKeyW((uint)key, MapVkToChar) == '`';
    }

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKeyW(uint code, uint mapType);

    /// <summary>The keyboard focus is in a text control that has its own undo (a TextBox, also inside an AutoSuggestBox
    /// or a NumberBox, a RichEditBox, a PasswordBox), in the file editor or in the conflict Output (its own undo of
    /// ticks and region edits): walked up the visual tree.</summary>
    private static bool HasTextFocus(XamlRoot root)
    {
        for (var node = FocusManager.GetFocusedElement(root) as DependencyObject; node is not null;
             node = VisualTreeHelper.GetParent(node))
        {
            if (node is TextBox or RichEditBox or PasswordBox or FileEditorView or ConflictOutputView)
                return true;
        }

        return false;
    }

    private static void Add(UIElement scope, VirtualKey key, VirtualKeyModifiers modifiers, Action action)
    {
        var accelerator = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
        accelerator.Invoked += (_, args) =>
        {
            // A focused terminal page keeps the key (the shell's Ctrl+W, F10, …).
            if (TerminalWebView.HasFocus(scope.XamlRoot))
                return;
            args.Handled = true;
            action();
        };
        scope.KeyboardAccelerators.Add(accelerator);
    }

    private static bool IsDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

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
