using System.Collections;
using Histq.App.Detail;
using Histq.App.Graph;
using Histq.App.Repo;
using Histq.App.Shell.Tabs;
using Histq.App.Sidebar;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Histq.App.History;

/// <summary>
/// HEAD's reflog in the graph's place (ported from ReflogView.swift at 52c12c9): the header (the Reflog badge, "HEAD",
/// close), then every move of HEAD, newest first: its index, what moved it (checkout, commit, reset...), its message,
/// the commit's short SHA and the date. Skeleton rows until it is read (one read, not streamed). A click on a row raises
/// <see cref="EntryClicked"/>: the layout selects its commit in the graph and keeps the reflog open; a right click (or
/// the menu key) on a row opens <see cref="RowMenu"/>'s items (the layout's: RepoMenus.reflog). The rows are a
/// virtualized ListView, each container with its own row element (<see cref="ReflogRowView"/>), given each entry it
/// shows: the texts are sanitized and the date formatted only then.
/// </summary>
internal sealed partial class ReflogView : Grid
{
    /// <summary>A row's height: one line of text.</summary>
    internal const double RowHeight = 30;

    private const string ReflogGlyph = "";
    private const string CloseGlyph = "";
    private static readonly double[] s_skeleton = [0.55, 0.7, 0.4, 0.62, 0.5, 0.75, 0.35, 0.6, 0.45, 0.66, 0.52, 0.3];

    private readonly GraphDateFormatter _dates;
    private readonly ListView _list;
    private readonly StackPanel _skeleton;
    private readonly TextBlock _notice;
    private readonly TextBlock _count;
    private IReadOnlyList<ReflogEntry>? _entries;

    internal ReflogView(GraphDateFormatter dates)
    {
        _dates = dates;
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        Grid header = FilesCard.Header(ReflogGlyph, "Reflog", 5);
        Brush secondary = PaletteResources.Brush("GraphSecondaryTextBrush");
        var head = new TextBlock
        {
            Text = "HEAD",
            FontSize = 12,
            Foreground = secondary,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(head, 2);
        header.Children.Add(head);
        _count = new TextBlock { FontSize = 12, Foreground = secondary, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(_count, 3);
        header.Children.Add(_count);
        Button close = FilesCard.HeaderButton(CloseGlyph, "Back to the graph", 4);
        ToolTipService.SetToolTip(close, "Back to the Graph (Esc)");
        close.Click += (_, _) => CloseRequested?.Invoke();
        header.Children.Add(close);
        Children.Add(header);

        var body = new Grid { Padding = new Thickness(6, 0, 6, 6) };
        Grid.SetRow(body, 1);
        _list = new ListView
        {
            SelectionMode = ListViewSelectionMode.Single,
            IsItemClickEnabled = true,
            // Arrow keys move the focus only; Enter or Space clicks (ItemClick), as a pointer does.
            SingleSelectionFollowsFocus = false,
            Visibility = Visibility.Collapsed,
        };
        AutomationProperties.SetName(_list, "Entries");
        _list.ChoosingItemContainer += OnChoosingItemContainer;
        _list.ContainerContentChanging += OnContainerContentChanging;
        _list.ItemClick += OnItemClick;
        _list.ContextRequested += OnContextRequested;
        _skeleton = new StackPanel { IsHitTestVisible = false };
        AutomationProperties.SetAccessibilityView(_skeleton, AccessibilityView.Raw);
        Brush fill = new SolidColorBrush(PaletteResources.Color("SkeletonFillColor"));
        foreach (double fraction in s_skeleton)
        {
            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Height = RowHeight,
                Padding = new Thickness(10, 0, 10, 0),
                Spacing = 8,
            };
            row.Children.Add(Bar(80, fill));
            row.Children.Add(Bar(320 * fraction, fill));
            row.Children.Add(Bar(52, fill));
            row.Children.Add(Bar(96, fill));
            _skeleton.Children.Add(row);
        }

        _notice = new TextBlock
        {
            FontSize = 13,
            Opacity = 0.6,
            Margin = new Thickness(10, 4, 10, 4),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };
        body.Children.Add(_list);
        body.Children.Add(_skeleton);
        body.Children.Add(_notice);
        Children.Add(body);
    }

    /// <summary>A row was clicked (or Enter / Space on it): its entry (raw).</summary>
    internal event Action<ReflogEntry>? EntryClicked;

    /// <summary>The close button: the layout closes the tool.</summary>
    internal event Action? CloseRequested;

    /// <summary>A row's menu items (its entry raw); no menu when null or when it makes none.</summary>
    internal Func<ReflogEntry, TabContextMenu.MenuActions, IEnumerable<MenuFlyoutItemBase>>? RowMenu { get; set; }

    /// <summary>Shows <paramref name="state"/>: the skeleton while loading, the entries (from the top, when they are
    /// another read's), "HEAD has no reflog." or a failure's notice. UI thread.</summary>
    internal void Show(ToolContent? state)
    {
        switch (state)
        {
            case ToolContent.Reflog reflog when reflog.Entries.Count == 0:
                ShowNoRows("HEAD has no reflog.");
                break;
            case ToolContent.Reflog reflog:
                if (!ReferenceEquals(reflog.Entries, _entries))
                {
                    _entries = reflog.Entries;
                    // Read once and never changed: the list itself, no copy and no notifications.
                    _list.ItemsSource = reflog.Entries as IList ?? reflog.Entries.ToList();
                }

                _count.Text = reflog.Entries.Count.ToString("N0", System.Globalization.CultureInfo.CurrentCulture);
                _list.Visibility = Visibility.Visible;
                _skeleton.Visibility = Visibility.Collapsed;
                _notice.Visibility = Visibility.Collapsed;
                break;
            case ToolContent.Failed failed:
                ShowNoRows(DisplayText.Sanitize(failed.Message));
                break;
            case ToolContent.Refused:
                ShowNoRows("Histq didn't read the reflog.");
                break;
            default:
                ShowNoRows(null);
                break;
        }
    }

    /// <summary>The view is dropped (another tool, the close, the tab): the rows' containers go. UI thread.</summary>
    internal void Release()
    {
        _entries = null;
        _list.ItemsSource = null;
    }

    /// <summary>No rows: <paramref name="notice"/>, or the skeleton when it is null.</summary>
    private void ShowNoRows(string? notice)
    {
        _entries = null;
        _list.ItemsSource = null;
        _list.Visibility = Visibility.Collapsed;
        _count.Text = "";
        _skeleton.Visibility = notice is null ? Visibility.Visible : Visibility.Collapsed;
        _notice.Visibility = notice is null ? Visibility.Collapsed : Visibility.Visible;
        _notice.Text = notice ?? "";
    }

    private void OnItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not ReflogEntry entry)
            return;
        _list.SelectedItem = entry;
        EntryClicked?.Invoke(entry);
    }

    /// <summary>A row's menu (<see cref="RowMenu"/>): from its container (the keyboard) or from an element inside it
    /// (the pointer), at the pointer when there is one.</summary>
    private void OnContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (RowMenu is not { } fill)
            return;
        for (var at = e.OriginalSource as DependencyObject; at is not null && !ReferenceEquals(at, _list);
             at = VisualTreeHelper.GetParent(at))
        {
            if (at is not ListViewItem container)
                continue;
            if (_list.ItemFromContainer(container) is not ReflogEntry entry)
                return;
            e.Handled = true;
            if (RefMenus.Build(actions => fill(entry, actions)) is not { } menu)
                return;
            if (e.TryGetPosition(container, out Windows.Foundation.Point point))
                menu.ShowAt(container, new FlyoutShowOptions { Position = point });
            else
                menu.ShowAt(container);
            return;
        }
    }

    /// <summary>Each container is made here with its own row element (kept in its Tag; no XAML template) and reused
    /// as it is: the list never prepares it with the entry as its content.</summary>
    private static void OnChoosingItemContainer(ListViewBase sender, ChoosingItemContainerEventArgs args)
    {
        if (args.ItemContainer is not ListViewItem { Tag: ReflogRowView })
        {
            var view = new ReflogRowView();
            args.ItemContainer = new ListViewItem
            {
                Content = view,
                Tag = view,
                MinHeight = RowHeight,
                Height = RowHeight,
                Padding = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch,
            };
        }

        args.IsContainerPrepared = true;
    }

    private void OnContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.Item is not ReflogEntry entry || args.ItemContainer is not ListViewItem container)
            return;
        // The container's own row element shows the entry, never the entry object itself.
        if (container.Tag is not ReflogRowView view)
        {
            view = new ReflogRowView();
            container.Tag = view;
        }

        if (!ReferenceEquals(container.Content, view))
            container.Content = view;
        string date = _dates.Format(entry.Date);
        view.Show(entry, date);
        AutomationProperties.SetName(container, DisplayText.ForAutomation(
            entry.Action + ", " + entry.Message + ", " + date));
        args.Handled = true;
    }

    private static Border Bar(double width, Brush fill) => new()
    {
        Width = width,
        Height = 10,
        CornerRadius = new CornerRadius(5),
        Background = fill,
        VerticalAlignment = VerticalAlignment.Center,
    };
}

/// <summary>
/// A reflog row's element (ReflogRow in ReflogView.swift, with the entry's index first): the index, the action, the
/// message, the short SHA and the date. Made once per container and given each entry it shows (<see cref="Show"/>):
/// texts are set (sanitized), nothing is added or removed.
/// </summary>
internal sealed partial class ReflogRowView : Grid
{
    private readonly TextBlock _index;
    private readonly TextBlock _action;
    private readonly TextBlock _message;
    private readonly TextBlock _hash;
    private readonly TextBlock _date;

    public ReflogRowView()
    {
        Padding = new Thickness(10, 0, 10, 0);
        ColumnSpacing = 8;
        Background = new SolidColorBrush(Colors.Transparent);
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Brush secondary = PaletteResources.Brush("GraphSecondaryTextBrush");
        _index = Text(12, secondary, 0);
        _action = Text(13, secondary, 1);
        _message = Text(13, null, 2);
        _hash = Text(12, secondary, 3);
        _hash.FontFamily = new FontFamily("Cascadia Mono, Consolas");
        _date = Text(12, secondary, 4);
        foreach (TextBlock part in new[] { _index, _action, _message, _hash, _date })
        {
            // The row's own name is the container's: its parts are not read again.
            AutomationProperties.SetAccessibilityView(part, AccessibilityView.Raw);
            Children.Add(part);
        }
    }

    /// <summary>Shows <paramref name="entry"/> with its formatted <paramref name="date"/>. UI thread.</summary>
    internal void Show(ReflogEntry entry, string date)
    {
        string action = DisplayText.Sanitize(entry.Action);
        string message = DisplayText.Sanitize(entry.Message);
        string index = entry.Index.ToString(System.Globalization.CultureInfo.InvariantCulture);
        _index.Text = index;
        _action.Text = action;
        _message.Text = message;
        _hash.Text = CompareTarget.Short(entry.Hash);
        _date.Text = date;
        ToolTipService.SetToolTip(_message, "HEAD@{" + index + "}: " + action + ": " + message);
    }

    private static TextBlock Text(double size, Brush? foreground, int column)
    {
        var text = new TextBlock
        {
            FontSize = size,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        };
        if (foreground is not null)
            text.Foreground = foreground;
        Grid.SetColumn(text, column);
        return text;
    }
}
