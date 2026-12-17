// Settings › Keyboard Shortcuts (M11 task 7.1). Ported from ShortcutsSettings.swift at d4ecc67: every shown command of
// the registry (ShortcutCommand) by group, its keys as caps. A click on a cap records a new key for it, "+" adds one, the
// arrow puts the command's defaults back, Reset All every command's; In Context rows are read-only. Each change is
// saved at once through ShortcutStore: the menus, tooltips and the palette follow it live.
// Windows: skeleton cards show until the stored keys are read (ShortcutStore.Loaded). While a cap records, the
// window's PreviewKeyDown takes every key before any control or Settings' own Ctrl+F (Accelerators.ComboOf maps it;
// Ctrl, Alt, Shift or Windows alone and held repeats are skipped); Alt+F4 still closes the window, as the Mac lets ⌘Q
// through. Backspace removes the key (the Mac's ⌫). Recording ends when the cap loses the focus (a click on another
// control, the search field), another pane shows, the window is deactivated or closes (the Mac: a click anywhere, the
// window resigning key). "+" shows on every editable row: the WIP panel takes every key of the Commit group here
// (Accelerators.Resolve), not only the first as on the Mac. A conflict asks in a ContentDialog before the key moves.
using Histq.App.Shell;
using Histq.App.Shell.Dialogs;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace Histq.App.Settings;

internal static partial class SettingsPanes
{
    static partial void CreateShortcuts(SettingsWindow window, ref UIElement? pane) => pane = new ShortcutsPane(window);
}

/// <summary>
/// Settings › Keyboard Shortcuts. Built once; its rows are fixed (tagged by command id for a reveal) and each row's caps
/// are drawn again on <see cref="ShortcutStore.Changed"/>, which it follows until the window closes. UI thread.
/// </summary>
internal sealed class ShortcutsPane : StackPanel, ISettingsRevealPane
{
    private static readonly KeyCombo AltF4 = KeyCombo.Parse("~f4")!.Value;

    private readonly SettingsWindow _window;
    private readonly ShortcutStore _store;
    private readonly UIElement? _root;
    private readonly StackPanel _skeletons = new() { Spacing = SettingsWindow.CardSpacing };
    private readonly StackPanel _content =
        new() { Spacing = SettingsWindow.CardSpacing, Visibility = Visibility.Collapsed };
    private readonly Button _resetAll = SettingsRows.Button("Reset All");
    private readonly Dictionary<ShortcutCommand, CommandRow> _rows = [];
    private readonly Dictionary<string, FrameworkElement> _revealRows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FrameworkElement> _revealGroups = new(StringComparer.Ordinal);

    /// <summary>The cap recording a key, and its button; null while none records.</summary>
    private Slot? _recording;
    private Button? _recordingCap;
    private bool _loaded;
    private bool _closed;

    internal ShortcutsPane(SettingsWindow window)
    {
        _window = window;
        _store = window.Manager.Shortcuts;
        _root = window.Content;
        Spacing = SettingsWindow.CardSpacing;

        _content.Children.Add(Header());
        foreach (ShortcutGroup group in Enum.GetValues<ShortcutGroup>())
        {
            List<ShortcutCommand> commands =
                [.. ShortcutCommands.All.Where(command => command.Group == group && !command.IsHidden)];
            if (commands.Count == 0)
                continue;
            StackPanel card = SettingsRows.Group(group.Title,
                group == ShortcutGroup.Context ? "These keys can't be changed." : null, out StackPanel rows);
            foreach (ShortcutCommand command in commands)
            {
                if (command != commands[0])
                    rows.Children.Add(SettingsRows.Divider());
                rows.Children.Add(Row(command));
            }

            _revealGroups[group.Title] = card;
            _content.Children.Add(card);
        }

        _skeletons.Children.Add(SettingsRows.SkeletonCard(1));
        _skeletons.Children.Add(SettingsRows.SkeletonCard(5));
        _skeletons.Children.Add(SettingsRows.SkeletonCard(6));
        Children.Add(_skeletons);
        Children.Add(_content);

        _store.Changed += OnChanged;
        window.PaneShown += OnPaneShown;
        window.Activated += OnActivated;
        if (_root is not null)
            _root.PreviewKeyDown += OnPreviewKeyDown;
        window.Closed += (_, _) =>
        {
            _closed = true;
            StopRecording();
            _store.Changed -= OnChanged;
            window.PaneShown -= OnPaneShown;
            window.Activated -= OnActivated;
            if (_root is not null)
                _root.PreviewKeyDown -= OnPreviewKeyDown;
        };
#if HISTQ_QA
        QaCreated?.Invoke(this);
#endif
        _ = LoadAsync();
    }

    /// <summary>A command's row: its keys' strip, and the caption under its title (the hint, or why a key was
    /// refused).</summary>
    private sealed record CommandRow(StackPanel Keys, TextBlock Caption, string? Hint);

    /// <summary>A cap: the command and the key's place in its keys (one past the last for "+").</summary>
    private readonly record struct Slot(ShortcutCommand Command, int Index);

    /// <summary>Shows the rows once the stored keys are read (at once when they are already).</summary>
    private async Task LoadAsync()
    {
        await _store.Loaded;
        if (_closed)
            return;
        ShowAllKeys();
        _skeletons.Visibility = Visibility.Collapsed;
        _content.Visibility = Visibility.Visible;
        _loaded = true;
        ContentShown?.Invoke(this, EventArgs.Empty);
    }

    // MARK: Rows

    /// <summary>How the caps work, and Reset All while any command has keys of its own.</summary>
    private Grid Header()
    {
        var header = new Grid { ColumnSpacing = 12, MinHeight = 28, Margin = new Thickness(12, 0, 12, 0) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var text = new TextBlock
        {
            Text = "Click a key to change it; while it records, Esc cancels and Backspace removes it.",
            FontSize = 13,
            Foreground = SettingsRows.Secondary,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        header.Children.Add(text);
        _resetAll.VerticalAlignment = VerticalAlignment.Center;
        _resetAll.Visibility = Visibility.Collapsed;
        ToolTipService.SetToolTip(_resetAll, "Give every command its default keys");
        _resetAll.Click += (_, _) =>
        {
            StopRecording();
            _store.ResetAll();
        };
        Grid.SetColumn(_resetAll, 1);
        header.Children.Add(_resetAll);
        return header;
    }

    private Grid Row(ShortcutCommand command)
    {
        // J / K / Ctrl+Up / Ctrl+Down move the graph's selection; S / U also work in the open diff.
        string? hint = command.Scope != ShortcutScope.Table ? null
            : command.Group == ShortcutGroup.Graph ? "In the graph" : "In the graph or the open diff";
        StackPanel label = SettingsRows.Label(command.Title, hint, out TextBlock caption);
        var keys = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        Grid row = SettingsRows.Row(label, keys);
        _rows[command] = new CommandRow(keys, caption, hint);
        _revealRows[command.Id] = row;
        return row;
    }

    private void ShowAllKeys()
    {
        foreach (ShortcutCommand command in _rows.Keys)
            ShowKeys(command);
        _resetAll.Visibility = _store.Bindings.Overrides.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>A cap per key, then "+" and, when the keys differ from the defaults, the reset arrow. Plain caps on a
    /// read-only row.</summary>
    private void ShowKeys(ShortcutCommand command)
    {
        StackPanel keys = _rows[command].Keys;
        keys.Children.Clear();
        IReadOnlyList<KeyCombo> combos = _store.Combos(command);
        if (command.Scope == ShortcutScope.Context)
        {
            foreach (KeyCombo combo in combos)
                keys.Children.Add(ReadOnlyCap(combo.Display));
            return;
        }

        for (int index = 0; index < combos.Count; index++)
            keys.Children.Add(Cap(new Slot(command, index), combos[index].Display));
        keys.Children.Add(AddButton(new Slot(command, combos.Count)));
        if (_store.Bindings.IsOverridden(command))
        {
            keys.Children.Add(IconButton("", "Reset to Default", () => ResetCommand(command)));
        }
    }

    private Button Cap(Slot slot, string title)
    {
        Button cap = SettingsRows.Button(title);
        Restyle(cap, recording: false, title);
        cap.Click += (_, _) => Record(slot);
        return cap;
    }

    private Button AddButton(Slot slot) =>
        IconButton("", slot.Index == 0 ? "Add a key" : "Add another key", () => Record(slot));

    /// <summary>A small round button showing <paramref name="glyph"/>, named and tipped <paramref name="name"/>.</summary>
    private static Button IconButton(string glyph, string name, Action click)
    {
        var button = new Button
        {
            Content = new FontIcon { Glyph = glyph, FontSize = 11 },
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(14),
        };
        AutomationProperties.SetName(button, name);
        ToolTipService.SetToolTip(button, name);
        button.Click += (_, _) => click();
        return button;
    }

    /// <summary>A read-only key: its text on a capsule.</summary>
    private static Border ReadOnlyCap(string text) =>
        new()
        {
            Height = 24,
            Padding = new Thickness(12, 0, 12, 0),
            CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush(PaletteResources.Color("InputSurfaceColor")),
            Child = new TextBlock
            {
                Text = text,
                FontSize = 13,
                Foreground = SettingsRows.Secondary,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };

    /// <summary>A cap as it shows: the key, or "Press a key" in the accent style while it records.</summary>
    private static void Restyle(Button cap, bool recording, string title)
    {
        cap.Content = recording ? "Press a key" : title;
        if (recording && Application.Current.Resources.TryGetValue("AccentButtonStyle", out object? accent)
            && accent is Style style)
            cap.Style = style;
        else
            cap.ClearValue(StyleProperty);
        string name = recording ? "Press a key" : $"Change {title}";
        AutomationProperties.SetName(cap, name);
        ToolTipService.SetToolTip(cap, recording ? "Esc cancels, Backspace removes the key" : name);
    }

    private void OnChanged()
    {
        if (!_loaded || _closed)
            return;
        StopRecording();
        ShowAllKeys();
    }

    // MARK: Recording

    /// <summary>The cap of <paramref name="slot"/> records, in the click's call: an existing key's cap turns into "Press
    /// a key"; "+" is replaced by an empty cap that records and takes the focus.</summary>
    private void Record(Slot slot)
    {
        if (_recording == slot)
            return;
        StopRecording();
        StackPanel keys = _rows[slot.Command].Keys;
        if (_closed || !_loaded || slot.Command.Scope == ShortcutScope.Context || slot.Index >= keys.Children.Count
            || keys.Children[slot.Index] is not Button at)
            return;
        Button cap = at;
        if (slot.Index >= _store.Combos(slot.Command).Count)
        {
            cap = SettingsRows.Button(string.Empty);
            cap.Click += (_, _) => Record(slot);
            cap.Loaded += (_, _) =>
            {
                if (ReferenceEquals(_recordingCap, cap))
                    cap.Focus(FocusState.Programmatic);
            };
            keys.Children[slot.Index] = cap;
        }
        else
        {
            cap.Focus(FocusState.Programmatic);
        }

        Restyle(cap, recording: true, string.Empty);
        _recording = slot;
        _recordingCap = cap;
        _window.IsRecordingShortcut = true;
        cap.LostFocus += OnCapLostFocus;
    }

    /// <summary>Ends a recording: its cap shows its key again ("+" again for a new one) and a refusal goes.</summary>
    private void StopRecording()
    {
        if (_recording is not { } slot)
            return;
        _recording = null;
        _window.IsRecordingShortcut = false;
        Button? cap = _recordingCap;
        _recordingCap = null;
        CommandRow row = _rows[slot.Command];
        SettingsRows.SetCaption(row.Caption, row.Hint, null);
        if (cap is null)
            return;
        cap.LostFocus -= OnCapLostFocus;
        IReadOnlyList<KeyCombo> combos = _store.Combos(slot.Command);
        if (slot.Index < combos.Count)
            Restyle(cap, recording: false, combos[slot.Index].Display);
        else if (row.Keys.Children.IndexOf(cap) is var at and >= 0)
            row.Keys.Children[at] = AddButton(slot);
    }

    private void OnCapLostFocus(object sender, RoutedEventArgs e) => StopRecording();

    private void OnPaneShown(object? sender, string id)
    {
        if (!string.Equals(id, "shortcuts", StringComparison.Ordinal))
            StopRecording();
    }

    private void OnActivated(object sender, WindowActivatedEventArgs e)
    {
        if (e.WindowActivationState == WindowActivationState.Deactivated)
            StopRecording();
    }

    /// <summary>While a cap records, every key of the window is its (but Alt+F4 and a modifier alone).</summary>
    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_recording is not { } slot || _closed
            || e.Key is VirtualKey.Control or VirtualKey.Shift or VirtualKey.Menu or VirtualKey.LeftWindows
                or VirtualKey.RightWindows or (>= VirtualKey.LeftShift and <= VirtualKey.RightMenu))
            return;
        KeyCombo? combo = Accelerators.ComboOf(e.Key);
        if (combo == AltF4)
            return;
        e.Handled = true;
        if (!e.KeyStatus.WasKeyDown)
            Take(combo, slot);
    }

    /// <summary>A key typed while <paramref name="slot"/> records. Esc cancels, Backspace removes the slot's key; a
    /// refused key keeps the cap recording with the reason under the row; a key another command has asks before it
    /// moves here.</summary>
    private void Take(KeyCombo? typed, Slot slot)
    {
        ShortcutCommand command = slot.Command;
        CommandRow row = _rows[command];
        List<KeyCombo> combos = [.. _store.Combos(command)];
        if (typed is not { } combo)
        {
            SettingsRows.SetCaption(row.Caption, row.Hint, "This key can't be used.");
            return;
        }

        if (combo.Modifiers == KeyModifiers.None && combo.Key == "escape")
        {
            StopRecording();
            return;
        }

        if (combo.Modifiers == KeyModifiers.None && combo.Key == "delete")
        {
            StopRecording();
            if (slot.Index < combos.Count)
            {
                combos.RemoveAt(slot.Index);
                _store.Set(command, combos);
            }

            return;
        }

        if (_store.Bindings.Refusal(combo, command) is { } refusal)
        {
            SettingsRows.SetCaption(row.Caption, row.Hint, refusal);
            return;
        }

        StopRecording();
        // Already one of the command's keys: nothing changes.
        if (combos.Contains(combo))
            return;
        if (slot.Index < combos.Count)
            combos[slot.Index] = combo;
        else
            combos.Add(combo);
        if (_store.Bindings.Conflict(combo, command) is not { } other)
        {
            _store.Set(command, combos);
            return;
        }

        _ = ConfirmReassignAsync([(combo, other)], command, () => _store.Set(command, combos));
    }

    /// <summary>The row's reset arrow: the defaults come back, after asking when another command has one of them
    /// now.</summary>
    private void ResetCommand(ShortcutCommand command)
    {
        StopRecording();
        List<(KeyCombo Combo, ShortcutCommand Other)> taken = [];
        foreach (KeyCombo combo in command.Defaults)
        {
            if (_store.Bindings.Conflict(combo, command) is { } other)
                taken.Add((combo, other));
        }

        if (taken.Count == 0)
            _store.Reset(command);
        else
            _ = ConfirmReassignAsync(taken, command, () => _store.Reset(command));
    }

    /// <summary>Asks before <paramref name="taken"/>'s keys move to <paramref name="command"/> ("Ctrl+Shift+S is used by
    /// Stage All. Reassign?"); Reassign takes each key off the command that has it now, then runs
    /// <paramref name="assign"/>.</summary>
    private async Task ConfirmReassignAsync(List<(KeyCombo Combo, ShortcutCommand Other)> taken,
        ShortcutCommand command, Action assign)
    {
        if (_window.Content?.XamlRoot is not { } root)
            return;
        string title = taken.Count == 1
            ? $"{taken[0].Combo.Display} is used by {Sentence(taken[0].Other)}"
            : $"{string.Join(" and ", taken.Select(entry => entry.Combo.Display))} are used by other commands";
        (ConfirmChoice? choice, _) = await ConfirmDialog.ChooseAsync(root, new DialogText(title),
            new DialogText($"Reassign to {Sentence(command)}?"), "Reassign", null, "Cancel", isDestructive: false,
            asksAlways: false);
        if (choice != ConfirmChoice.Primary || _closed)
            return;
        foreach ((KeyCombo combo, ShortcutCommand other) in taken)
            _store.Set(other, [.. _store.Combos(other).Where(key => key != combo)]);
        assign();
    }

    /// <summary>A command's title in a sentence, without the menu's ellipsis.</summary>
    private static string Sentence(ShortcutCommand command) =>
        command.Title.Replace("…", string.Empty, StringComparison.Ordinal);

    // MARK: Reveal

    public bool IsContentShown => _loaded;

    public event EventHandler? ContentShown;

    public FrameworkElement? RevealRow(string rowId) => _revealRows.GetValueOrDefault(rowId);

    public FrameworkElement? RevealGroup(string title) => _revealGroups.GetValueOrDefault(title);

#if HISTQ_QA
    /// <summary>QA: a pane was built (UI thread), before it is in the window.</summary>
    internal static event Action<ShortcutsPane>? QaCreated;

    /// <summary>QA (the shortcut probe): <paramref name="combo"/> given to <paramref name="command"/>'s key at
    /// <paramref name="index"/> as a recorded key is: the cap records (its click's path), then takes the key (the key
    /// handler's path, without the key event). False when the cap could not record.</summary>
    internal bool QaRecord(ShortcutCommand command, int index, KeyCombo combo)
    {
        var slot = new Slot(command, index);
        Record(slot);
        if (_recording != slot)
            return false;
        Take(combo, slot);
        return true;
    }

    /// <summary>QA: the row's reset arrow clicked (its click's path).</summary>
    internal void QaReset(ShortcutCommand command) => ResetCommand(command);

    /// <summary>QA: the text of the command's first cap; null without one.</summary>
    internal string? QaCapText(ShortcutCommand command) =>
        _rows[command].Keys.Children.FirstOrDefault() is Button { Content: string text } ? text : null;

    /// <summary>QA: the command's row shows its reset arrow.</summary>
    internal bool QaResetShown(ShortcutCommand command) =>
        _rows[command].Keys.Children.OfType<Button>().Any(button =>
            string.Equals(AutomationProperties.GetName(button), "Reset to Default", StringComparison.Ordinal));
#endif
}
