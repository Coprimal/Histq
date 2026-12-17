using Histq.App.Shell.Dialogs;
using Histq.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Histq.App.Shell.Tabs;

/// <summary>
/// The closed groups button's flyout (design header-and-tab-row.md §3.8, ported from ClosedGroupsPopover,
/// App/Window/ClosedGroups.swift at 6fa6d40): one row per closed group, most recently closed first, with its 10 epx
/// color square, its name in that color and its tab count; no search. A click (or Enter) opens the group at once (at
/// the end of the normal tabs, expanded, its first tab selected) and closes the flyout. A row's right click: Open
/// Group, Open Group in New Window (a new window through the window manager), Delete Group (asks first), then a "Tabs
/// in Group" header and one item per tab, each opening the group with that tab selected. It hides when no closed group
/// is left. The rows are a virtualized list (follow-up #55): only the rows in view are made, each recycled row filled
/// from its group alone (no index, no hover state kept), so a window with many closed groups opens the list at once.
/// </summary>
internal sealed partial class ClosedGroupsFlyout : TabFlyout
{
    /// <summary>A name's greatest width in a row, so the tab count after it always shows.</summary>
    private const double NameMaxWidth = 170;

    private ListView? _rows;

    public ClosedGroupsFlyout(ITabsView strip)
        : base(strip, strip.Vertical ? FlyoutPlacementMode.RightEdgeAlignedBottom : FlyoutPlacementMode.BottomEdgeAlignedLeft)
    {
    }

    public void Open(FrameworkElement button) => ShowAt(button);

    protected override UIElement? Build(WindowTabs model)
    {
        if (model.ClosedGroups.Count == 0)
            return null;
        StackPanel panel = Panel();
        _rows = new ListView
        {
            MaxHeight = ListMaxHeight,
            Padding = new Thickness(10, 0, 10, 0),
            SelectionMode = ListViewSelectionMode.None,
            IsItemClickEnabled = true,
        };
        AutomationProperties.SetName(_rows, "Closed groups");
        _rows.ChoosingItemContainer += OnChoosingContainer;
        _rows.ContainerContentChanging += OnContainerChanging;
        _rows.ItemClick += (_, e) =>
        {
            if (e.ClickedItem is SavedClosedTabGroup group)
            {
                Guid id = group.Id;
                Act(() => OpenGroup(id, null));
            }
        };
        Fill(model);
        panel.Children.Add(_rows);
        return panel;
    }

    protected override bool Update(WindowTabs model)
    {
        if (model.ClosedGroups.Count == 0)
            return false;
        Fill(model);
        return true;
    }

    protected override void Opened() => FocusRow(0);

    private void Fill(WindowTabs model)
    {
        if (_rows is null)
            return;
        // Focus on a row that goes would fall out of the flyout: it moves to the same group's new row, else the first.
        bool hadFocus = HasFocusIn(_rows);
        Guid? focused = hadFocus && FocusedGroup() is { } id ? id : null;
        List<SavedClosedTabGroup> groups = [.. model.ClosedGroups];
        _rows.ItemsSource = groups;
        if (hadFocus)
            FocusRow(Math.Max(0, groups.FindIndex(group => group.Id == focused)));
    }

    /// <summary>The group of the row that has the keyboard focus; null for none.</summary>
    private Guid? FocusedGroup()
    {
        if (_rows?.XamlRoot is not { } root || FocusManager.GetFocusedElement(root) is not DependencyObject focused)
            return null;
        for (DependencyObject? node = focused; node is not null && !ReferenceEquals(node, _rows);
             node = VisualTreeHelper.GetParent(node))
        {
            if (node is ListViewItem { Tag: GroupRowView row })
                return row.Group;
        }

        return null;
    }

    /// <summary>Focuses row <paramref name="index"/> once the list has made it (it is in view after a scroll to
    /// it).</summary>
    private void FocusRow(int index)
    {
        if (_rows is not { } list || list.ItemsSource is not List<SavedClosedTabGroup> groups || index >= groups.Count)
            return;
        list.ScrollIntoView(groups[index]);
        list.DispatcherQueue.TryEnqueue(() =>
        {
            if (ReferenceEquals(list.ItemsSource, groups) && list.ContainerFromIndex(index) is ListViewItem row)
                row.Focus(FocusState.Programmatic);
        });
    }

    /// <summary>Each container is made here with its own row view, kept in its Tag (no XAML template), as the Clone
    /// dialog's repository list makes its rows.</summary>
    private static void OnChoosingContainer(ListViewBase sender, ChoosingItemContainerEventArgs args)
    {
        if (args.ItemContainer is not ListViewItem { Tag: GroupRowView })
        {
            var row = new GroupRowView();
            args.ItemContainer = new ListViewItem
            {
                Content = row,
                Tag = row,
                MinHeight = RowHeight,
                Padding = new Thickness(8, 0, 8, 0),
                Margin = new Thickness(0, 0, 0, RowSpacing),
                CornerRadius = new CornerRadius(6),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
            };
        }

        args.IsContainerPrepared = true;
    }

    /// <summary>A container shows a group: its row, name, tooltip and menu all from that group.</summary>
    private void OnContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.ItemContainer is not ListViewItem { Tag: GroupRowView row } container
            || args.Item is not SavedClosedTabGroup group)
            return;
        if (!ReferenceEquals(container.Content, row))
            container.Content = row;
        string name = GroupName(group.Name);
        string count = TabCount(group.Tabs.Count);
        row.Show(group.Id, name, count, GroupBrush(group.Color));
        AutomationProperties.SetName(container, name.Length == 0 ? $"Group, {count}" : $"Group {name}, {count}");
        ToolTipService.SetToolTip(
            container, string.Join(", ", group.Tabs.Select(tab => DisplayText.Sanitize(tab.Title))));
        container.ContextFlyout = Menu(group);
        args.Handled = true;
    }

    /// <summary>One closed group's row: its color square, its name in that color (when it has one), then its tab count
    /// (never cut: a long name gives way first, at <see cref="NameMaxWidth"/>).</summary>
    private sealed partial class GroupRowView : StackPanel
    {
        private readonly Border _square = Square(Secondary(), 10, null);
        private readonly TextBlock _name = Title(string.Empty);
        private readonly TextBlock _count = Title(string.Empty, Secondary());

        public GroupRowView()
        {
            Orientation = Orientation.Horizontal;
            Spacing = 8;
            _name.MaxWidth = NameMaxWidth;
            Children.Add(_square);
            Children.Add(_name);
            Children.Add(_count);
        }

        /// <summary>The group shown now.</summary>
        public Guid Group { get; private set; }

        public void Show(Guid group, string name, string count, Brush color)
        {
            Group = group;
            _square.Background = color;
            _name.Text = name;
            _name.Foreground = color;
            _name.Visibility = name.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            _count.Text = count;
        }
    }

    /// <summary>A row's right-click menu.</summary>
    private MenuFlyout Menu(SavedClosedTabGroup group)
    {
        Guid id = group.Id;
        var menu = new MenuFlyout();
        menu.Items.Add(Item("Open Group", () => Act(() => OpenGroup(id, null))));
        menu.Items.Add(Item("Open Group in New Window", () => Act(() => OpenInNewWindow(id))));
        menu.Items.Add(Item("Delete Group", () => AfterClose(() => _ = ConfirmDeleteAsync(Strip.Window, id))));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(new MenuFlyoutItem { Text = "Tabs in Group", IsEnabled = false });
        for (int index = 0; index < group.Tabs.Count; index++)
        {
            int tab = index;
            menu.Items.Add(Item(DisplayText.Sanitize(group.Tabs[index].Title), () => Act(() => OpenGroup(id, tab))));
        }

        return menu;
    }

    private static MenuFlyoutItem Item(string text, Action action)
    {
        var item = new MenuFlyoutItem { Text = text };
        item.Click += (_, _) => action();
        return item;
    }

    /// <summary>Opens the closed group here, with its tab <paramref name="tab"/> selected (its first for null); its
    /// folders are checked off the UI thread.</summary>
    private void OpenGroup(Guid id, int? tab) => Strip.Window?.Apply(model => model.OpenClosedGroup(id, tab));

    /// <summary>Open Group in New Window: the group leaves the closed groups and a new window opens with it.</summary>
    private void OpenInNewWindow(Guid id)
    {
        if (Strip.Window is not { } window)
            return;
        WindowTabs.GroupWindow? opened = null;
        window.Apply(model => opened = model.OpenClosedGroupInNewWindow(id));
        if (opened is not null)
            window.Manager.OpenGroupWindow(window, opened);
    }

    /// <summary>A closed group's Delete Group: asks first, then its tabs go on the reopen stack as one batch.</summary>
    private static async Task ConfirmDeleteAsync(MainWindow? window, Guid id)
    {
        try
        {
            if (window?.Content?.XamlRoot is not { } root
                || window.Tabs.ClosedGroups.FirstOrDefault(group => group.Id == id) is not { } group)
                return;
            bool confirmed = await ConfirmDialog.AskAsync(root, GroupFlyout.DeleteGroupTitle(group.Name),
                $"It leaves Closed Groups. Ctrl+Shift+T brings its {TabCount(group.Tabs.Count)} back.",
                "Delete Group");
            if (confirmed)
                window.Apply(model => model.DeleteClosedGroup(id));
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Delete closed group (dialog not shown)", error);
        }
    }
}
