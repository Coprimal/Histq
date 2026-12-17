// View › Customize Command Bar…. Ported from HeaderToolbar.swift at d4ecc67 (Customize Toolbar: the allowed items,
// toolbarAllowedItemIdentifiers, and their palette labels, 398-413): the command bar's units (CommandBar.Units) in
// their order, one row each, with a check box per item (shown or hidden), Move Up / Move Down and Reset to Defaults.
// Every change is saved at once (PrefKey.CommandBarItems) and every window's bar follows it. Windows deviations: a list
// in a ContentDialog in place of AppKit's drag-and-drop sheet; the logo is not listed (it stays first, as on the Mac);
// no spaces; a unit moves only on its side (the leading dropdowns before the free middle, the buttons after it).
using Histq.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Histq.App.Shell.Dialogs;

/// <summary>
/// The Customize Command Bar dialog: each unit of the bar (<see cref="CommandBar.Units"/>) in the stored order, its
/// items' check boxes (a capsule's members one by one); Move Up and Move Down move the selected unit on its side; Reset to
/// Defaults stores the default (every item shown, the Mac's order). Each change is written through
/// <see cref="WindowManager.SetPreference"/>, which every window's bar follows. UI thread.
/// </summary>
internal sealed partial class CustomizeCommandBarDialog : ContentDialog
{
    private readonly WindowManager _manager;
    private readonly List<CommandBarUnit> _order;
    private readonly HashSet<string> _hidden;
    private readonly ListView _list = new() { SelectionMode = ListViewSelectionMode.Single };
    private readonly Button _up;
    private readonly Button _down;

    private CustomizeCommandBarDialog(XamlRoot root, WindowManager manager, string stored)
    {
        _manager = manager;
        XamlRoot = root;
        if (Application.Current.Resources.TryGetValue("DefaultContentDialogStyle", out object? style) && style is Style dialogStyle)
            Style = dialogStyle;
        Title = "Customize Command Bar";
        CloseButtonText = "Done";
        DefaultButton = ContentDialogButton.Close;
        AutomationProperties.SetName(this, "Customize Command Bar");

        IReadOnlyList<CommandBarItem> items = CommandBarItems.Parse(stored);
        _order = [.. CommandBar.Ordered(items)];
        _hidden = items.Where(item => !item.Shown).Select(item => item.Id).ToHashSet(StringComparer.Ordinal);

        AutomationProperties.SetName(_list, "Command bar items");
        // The list scrolls on its own, short enough that the actions under it and the dialog's button stay in the window
        // (the dialog's content does not scroll).
        _list.MaxHeight = ListHeight(root);
        _list.SelectionChanged += (_, _) => UpdateMoves();
        _up = Action("Move Up", () => Move(-1));
        _down = Action("Move Down", () => Move(1));
        Button reset = Action("Reset to Defaults", Reset);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(_up);
        actions.Children.Add(_down);
        actions.Children.Add(reset);

        var panel = new StackPanel { Spacing = 12, MinWidth = 420 };
        panel.Children.Add(new TextBlock
        {
            Text = "Show, hide and order the command bar's items in every window. The dropdowns stay at the leading edge, "
                + "the buttons at the trailing edge.",
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(_list);
        panel.Children.Add(actions);
        Content = panel;
        Fill(0);
    }

    /// <summary>Opens the dialog over <paramref name="root"/>'s window with the stored items (read off the UI thread);
    /// nothing while another dialog is up there.</summary>
    public static async Task OpenAsync(XamlRoot root, WindowManager manager)
    {
        // A window shows one ContentDialog at a time (DialogGate, per window).
        if (!DialogGate.TryEnter(root))
            return;
        try
        {
            string stored = await Task.Run(() => manager.Preferences.Get<string>(PrefKey.CommandBarItems));
            await new CustomizeCommandBarDialog(root, manager, stored).ShowAsync();
        }
        finally
        {
            DialogGate.Exit(root);
        }
    }

    /// <summary>At most a dozen rows, never taller than the window leaves beside the dialog's title, text, actions and
    /// button (as ActivityLogDialog.ListHeight).</summary>
    private static double ListHeight(XamlRoot root) => Math.Min(420, Math.Max(120, root.Size.Height - 340));

    private static Button Action(string text, Action click)
    {
        var button = new Button { Content = text };
        button.Click += (_, _) => click();
        return button;
    }

    /// <summary>The rows from <see cref="_order"/>, <paramref name="selected"/> selected.</summary>
    private void Fill(int selected)
    {
        _list.Items.Clear();
        foreach (CommandBarUnit unit in _order)
            _list.Items.Add(Row(unit));
        _list.SelectedIndex = selected;
        // The list scrolls: the moved row stays in view.
        if (selected < _list.Items.Count)
            _list.ScrollIntoView(_list.Items[selected]);
        UpdateMoves();
    }

    /// <summary>A unit's row: a check box per item, after the unit's title when it has several (a capsule).</summary>
    private StackPanel Row(CommandBarUnit unit)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Padding = new Thickness(0, 4, 0, 4) };
        AutomationProperties.SetName(row, unit.Title);
        if (unit.Members.Length > 1)
            row.Children.Add(new TextBlock { Text = unit.Title, VerticalAlignment = VerticalAlignment.Center, MinWidth = 110 });
        foreach ((string id, string label) in unit.Members)
        {
            var box = new CheckBox { Content = label, IsChecked = !_hidden.Contains(id), MinWidth = 0 };
            box.Click += (_, _) =>
            {
                // A check box click selects its row too, so Move Up / Move Down act on it.
                _list.SelectedItem = row;
                if (box.IsChecked == true)
                    _hidden.Remove(id);
                else
                    _hidden.Add(id);
                Save();
            };
            row.Children.Add(box);
        }

        return row;
    }

    /// <summary>Move Up / Move Down: only onto a unit of the same side.</summary>
    private void UpdateMoves()
    {
        int index = _list.SelectedIndex;
        _up.IsEnabled = index > 0 && _order[index - 1].Leading == _order[index].Leading;
        _down.IsEnabled = index >= 0 && index < _order.Count - 1 && _order[index + 1].Leading == _order[index].Leading;
    }

    private void Move(int by)
    {
        int index = _list.SelectedIndex;
        int target = index + by;
        if (index < 0 || target < 0 || target >= _order.Count || _order[target].Leading != _order[index].Leading)
            return;
        (_order[index], _order[target]) = (_order[target], _order[index]);
        Fill(target);
        Save();
    }

    /// <summary>Every item shown in the default order; stored as the empty default.</summary>
    private void Reset()
    {
        _order.Clear();
        _order.AddRange(CommandBar.Ordered(CommandBarItems.Defaults));
        _hidden.Clear();
        Fill(Math.Max(_list.SelectedIndex, 0));
        _ = _manager.SetPreference(PrefKey.CommandBarItems, string.Empty);
    }

    /// <summary>Stores every item (<see cref="CommandBarItems.Encode"/>) in the rows' order.</summary>
    private void Save() =>
        _ = _manager.SetPreference(PrefKey.CommandBarItems, CommandBarItems.Encode(
            _order.SelectMany(unit => unit.Members).Select(member => new CommandBarItem(member.Id, !_hidden.Contains(member.Id)))));
}
