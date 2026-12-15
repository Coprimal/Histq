using System.Collections.ObjectModel;
using Histq.App.Detail;
using Histq.App.Graph;
using Histq.App.Repo;
using Histq.App.Shell;
using Histq.App.Shell.Dialogs;
using Histq.App.Shell.Tabs;
using Histq.App.Sidebar;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Histq.App.History;

/// <summary>
/// A file's history in the graph's place (ported from FileHistoryView.swift at 52c12c9, with the controls card's Follow
/// renames and close in its header): the header (the File History badge, the file's path, Follow renames, close), then
/// the commits that changed the file, newest first: the subject and the short SHA, then the date, the author and, when
/// a rename gave the file another path at that commit, that path. Skeleton rows until the first page; while more are
/// coming, a skeleton row ends the list. A click on a row raises <see cref="EntryClicked"/> (the layout selects its
/// commit and opens the file's diff at it, over this view; the diff's close shows it again). A row's menu (a right
/// click, Shift+F10, the menu key): Checkout This Version, always confirmed (none for a commit that deleted the file).
/// <para>
/// The rows are a virtualized ListView over a list this view owns: the session's pages grow one list, so the view
/// keeps how many of its entries it shows and appends only the new tail, in batches of <see cref="AppendBatch"/> per
/// dispatcher turn (a huge page never stalls the UI thread). Each container gets its own row element once
/// (<see cref="HistoryRowView"/>), given each entry it shows: the texts are sanitized and the date formatted only then.
/// </para>
/// </summary>
internal sealed partial class FileHistoryView : Grid
{
    /// <summary>A row's height: two lines of text.</summary>
    internal const double RowHeight = 46;

    /// <summary>The most rows appended in one dispatcher turn.</summary>
    private const int AppendBatch = 2000;

    private const string HistoryGlyph = "";
    private const string CloseGlyph = "";
    private static readonly double[] s_skeleton = [0.55, 0.7, 0.4, 0.62, 0.5, 0.75, 0.35, 0.6, 0.45, 0.66, 0.52, 0.3];

    private readonly RepoTool.History _tool;
    private readonly GraphDateFormatter _dates;
    private readonly ListView _list;
    private readonly StackPanel _skeleton;
    private readonly TextBlock _notice;
    private readonly TextBlock _count;
    private readonly FrameworkElement _more;

    /// <summary>The rows shown: the first entries of <see cref="_entries"/>, appended in batches.</summary>
    private ObservableCollection<FileHistoryEntry> _rows = [];

    /// <summary>The session's list the rows come from (it grows with each page); null before the first page.</summary>
    private IReadOnlyList<FileHistoryEntry>? _entries;
    private bool _done;

    /// <summary>An append of the rest is queued (it appends from whatever list shows then, or nothing).</summary>
    private bool _appendQueued;

    internal FileHistoryView(RepoTool.History tool, GraphDateFormatter dates)
    {
        _tool = tool;
        _dates = dates;
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        Grid header = FilesCard.Header(HistoryGlyph, "File History", 6);
        var path = new TextBlock
        {
            Text = DisplayText.Sanitize(tool.Path),
            FontSize = 13,
            Foreground = PaletteResources.Brush("GraphSecondaryTextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        };
        ToolTipService.SetToolTip(path, path.Text);
        Grid.SetColumn(path, 2);
        header.Children.Add(path);
        _count = new TextBlock
        {
            FontSize = 12,
            Foreground = PaletteResources.Brush("GraphSecondaryTextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(_count, 3);
        header.Children.Add(_count);
        // Click, not Checked: only the user's toggle selects the history again (with --follow flipped).
        var follow = new CheckBox
        {
            Content = "Follow renames",
            IsChecked = tool.Follow,
            FontSize = 13,
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Center,
        };
        follow.Click += (_, _) => FollowToggled?.Invoke();
        Grid.SetColumn(follow, 4);
        header.Children.Add(follow);
        Button close = FilesCard.HeaderButton(CloseGlyph, "Back to the graph", 5);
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
        AutomationProperties.SetName(_list, "Commits");
        _list.ChoosingItemContainer += OnChoosingItemContainer;
        _list.ContainerContentChanging += OnContainerContentChanging;
        _list.ItemClick += OnItemClick;
        _list.ContextRequested += OnContextRequested;
        _more = SkeletonRow(0.55);
        AutomationProperties.SetName(_more, "Loading");
        _list.Footer = _more;
        _skeleton = new StackPanel { IsHitTestVisible = false };
        AutomationProperties.SetAccessibilityView(_skeleton, AccessibilityView.Raw);
        foreach (double fraction in s_skeleton)
            _skeleton.Children.Add(SkeletonRow(fraction));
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
    internal event Action<FileHistoryEntry>? EntryClicked;

    /// <summary>Follow renames was toggled: the layout selects the history again with it flipped.</summary>
    internal event Action? FollowToggled;

    /// <summary>The close button: the layout closes the tool.</summary>
    internal event Action? CloseRequested;

    /// <summary>
    /// Shows <paramref name="state"/>: the skeleton while loading, a new list's rows from the top, the same list's new
    /// tail appended (the scroll position kept), the empty history's or a failure's notice. UI thread.
    /// </summary>
    internal void Show(ToolContent? state)
    {
        switch (state)
        {
            case ToolContent.History history:
                if (!ReferenceEquals(history.Entries, _entries))
                    Reset(history.Entries);
                _done = history.Done;
                Append();
                if (_entries!.Count == 0)
                    ShowOnly(_done ? _notice : _skeleton, _done ? "No commit changed this file." : null);
                else
                    ShowOnly(_list, null);
                break;
            case ToolContent.Failed failed:
                Reset(null);
                ShowOnly(_notice, DisplayText.Sanitize(failed.Message));
                break;
            case ToolContent.Refused refused:
                Reset(null);
                ShowOnly(_notice, refused.Kind == ToolRefusal.UnsafePath
                    ? "Histq doesn't read this path: it is outside the worktree or below a linked folder."
                    : "Histq didn't read this file.");
                break;
            default:
                Reset(null);
                ShowOnly(_skeleton, null);
                break;
        }

        UpdateMore();
    }

    /// <summary>The view is dropped (another tool, the close, the tab): a queued append does nothing and the rows'
    /// containers go. UI thread.</summary>
    internal void Release()
    {
        _entries = null;
        _list.ItemsSource = null;
    }

    /// <summary>Starts over with <paramref name="entries"/> (null: none): no row shown.</summary>
    private void Reset(IReadOnlyList<FileHistoryEntry>? entries)
    {
        _entries = entries;
        _done = false;
        if (_rows.Count == 0)
            return;
        _rows = [];
        _list.ItemsSource = null;
    }

    /// <summary>Appends up to <see cref="AppendBatch"/> of the entries not shown yet, the rest on the next turns. The
    /// first rows go in as a new list (one notification, not one per row).</summary>
    private void Append()
    {
        if (_entries is not { } entries)
            return;
        int end = Math.Min(entries.Count, _rows.Count + AppendBatch);
        if (_rows.Count == 0 && end > 0)
        {
            _rows = new ObservableCollection<FileHistoryEntry>(Slice(entries, 0, end));
            _list.ItemsSource = _rows;
        }
        else
        {
            for (int index = _rows.Count; index < end; index++)
                _rows.Add(entries[index]);
        }

        _count.Text = _rows.Count.ToString("N0", System.Globalization.CultureInfo.CurrentCulture);
        if (_rows.Count < entries.Count && !_appendQueued)
        {
            _appendQueued = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                _appendQueued = false;
                Append();
                UpdateMore();
            });
        }
    }

    private static IEnumerable<FileHistoryEntry> Slice(IReadOnlyList<FileHistoryEntry> entries, int start, int end)
    {
        for (int index = start; index < end; index++)
            yield return entries[index];
    }

    /// <summary>The trailing skeleton row shows while more rows are coming (from git, or still to append).</summary>
    private void UpdateMore() =>
        _more.Visibility = _entries is { } entries && (!_done || _rows.Count < entries.Count)
            ? Visibility.Visible
            : Visibility.Collapsed;

    /// <summary>Shows <paramref name="shown"/> of the list, the skeleton and the notice (with
    /// <paramref name="notice"/>'s text), and hides the others.</summary>
    private void ShowOnly(FrameworkElement shown, string? notice)
    {
        _list.Visibility = ReferenceEquals(shown, _list) ? Visibility.Visible : Visibility.Collapsed;
        _skeleton.Visibility = ReferenceEquals(shown, _skeleton) ? Visibility.Visible : Visibility.Collapsed;
        _notice.Visibility = ReferenceEquals(shown, _notice) ? Visibility.Visible : Visibility.Collapsed;
        if (notice is not null)
            _notice.Text = notice;
        if (!ReferenceEquals(shown, _list))
            _count.Text = "";
    }

    private void OnItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not FileHistoryEntry entry)
            return;
        _list.SelectedItem = entry;
        EntryClicked?.Invoke(entry);
    }

    /// <summary>A row's menu: from its container (the keyboard) or from an element inside it (the pointer), at the
    /// pointer when there is one.</summary>
    private void OnContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        for (var at = e.OriginalSource as DependencyObject; at is not null && !ReferenceEquals(at, _list);
             at = VisualTreeHelper.GetParent(at))
        {
            if (at is not ListViewItem container)
                continue;
            if (_list.ItemFromContainer(container) is not FileHistoryEntry entry || MenuHost() is not { } host)
                return;
            e.Handled = true;
            if (RefMenus.Build(actions => Entries(entry, host, actions)) is not { } menu)
                return;
            if (e.TryGetPosition(container, out Windows.Foundation.Point point))
                menu.ShowAt(container, new FlyoutShowOptions { Position = point });
            else
                menu.ShowAt(container);
            return;
        }
    }

    /// <summary>An entry's menu: Checkout This Version (ported from DiffView.swift's checkout button at 888c259, offered
    /// there for a commit's file the commit did not delete); none for a commit that deleted the file.</summary>
    private static List<MenuFlyoutItemBase> Entries(
        FileHistoryEntry entry, IRepoMenuHost host, TabContextMenu.MenuActions actions) =>
        entry.Status == 'D'
            ? []
            : [actions.Item("Checkout This Version", () => _ = CheckoutVersionAsync(host, entry),
                enabled: RepoPath.IsSafe(entry.Path))];

    /// <summary>
    /// Checkout This Version (ported from RepoSession.swift checkoutVersion at 888c259): always asks first, saying what
    /// the working tree loses (Cancel the default only when the status handed out lists the file), then writes the file
    /// (its path at that commit) as the entry's commit has it to the index and the working tree.
    /// </summary>
    private static async Task CheckoutVersionAsync(IRepoMenuHost host, FileHistoryEntry entry)
    {
        try
        {
            RepoTabSession session = host.Session;
            if (host.XamlRoot is not { } root)
                return;
            string name = entry.Path[(entry.Path.LastIndexOf('/') + 1)..];
            bool changed = session.HasLocalChange(entry.Path);
            (ConfirmChoice? choice, _) = await ConfirmDialog.ChooseAsync(root,
                new DialogText("Replace ").Code(name).Text(" with its version from ")
                    .Code(CompareTarget.Short(entry.Commit.Hash)).Text("?"),
                new DialogText(changed
                    ? "Its staged and unstaged changes are lost."
                    : "The file in the working tree and the index becomes this version."),
                "Checkout This Version", secondary: null, "Cancel", isDestructive: changed, asksAlways: false);
            if (choice == ConfirmChoice.Primary)
                await session.CheckoutVersionAsync(entry.Path, entry.Commit.Hash);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Checkout This Version (not run)", error);
        }
    }

    /// <summary>The repo layout the view is in, whose session the checkout runs in; null outside one.</summary>
    private IRepoMenuHost? MenuHost()
    {
        for (DependencyObject? parent = VisualTreeHelper.GetParent(this); parent is not null;
             parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is IRepoMenuHost host)
                return host;
        }

        return null;
    }

    /// <summary>Each container is made here with its own row element (kept in its Tag; no XAML template) and reused
    /// as it is: the list never prepares it with the entry as its content.</summary>
    private static void OnChoosingItemContainer(ListViewBase sender, ChoosingItemContainerEventArgs args)
    {
        if (args.ItemContainer is not ListViewItem { Tag: HistoryRowView })
        {
            var view = new HistoryRowView();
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
        if (args.InRecycleQueue || args.Item is not FileHistoryEntry entry || args.ItemContainer is not ListViewItem container)
            return;
        // The container's own row element shows the entry, never the entry object itself.
        if (container.Tag is not HistoryRowView view)
        {
            view = new HistoryRowView();
            container.Tag = view;
        }

        if (!ReferenceEquals(container.Content, view))
            container.Content = view;
        string date = _dates.Format(entry.Commit.AuthorDate);
        view.Show(entry, date, renamed: !string.Equals(entry.Path, _tool.Path, StringComparison.Ordinal));
        AutomationProperties.SetName(container, DisplayText.ForAutomation(
            entry.Commit.Subject + ", " + entry.Commit.AuthorName + ", " + date));
        args.Handled = true;
    }

    /// <summary>A commit row's skeleton: a subject bar of <paramref name="fraction"/> and the SHA's, then the meta bar.</summary>
    private static Grid SkeletonRow(double fraction)
    {
        Brush fill = new SolidColorBrush(PaletteResources.Color("SkeletonFillColor"));
        var row = new Grid { Height = RowHeight, Padding = new Thickness(10, 0, 10, 0), RowSpacing = 8 };
        row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(Bar(320 * fraction, 10, fill));
        Border sha = Bar(52, 10, fill);
        Grid.SetColumn(sha, 1);
        row.Children.Add(sha);
        Border meta = Bar(150, 8, fill);
        Grid.SetRow(meta, 1);
        row.Children.Add(meta);
        return row;
    }

    private static Border Bar(double width, double height, Brush fill) => new()
    {
        Width = width,
        Height = height,
        CornerRadius = new CornerRadius(height / 2),
        Background = fill,
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Center,
    };
}

/// <summary>
/// A file history row's element (HistoryRow in FileHistoryView.swift, without the avatar): the subject and the short
/// SHA, then the date, "by" the author and, after a rename, the file's path then. Made once per container and given each
/// entry it shows (<see cref="Show"/>): texts are set (sanitized), nothing is added or removed.
/// </summary>
internal sealed partial class HistoryRowView : Grid
{
    private readonly TextBlock _subject;
    private readonly TextBlock _hash;
    private readonly TextBlock _date;
    private readonly TextBlock _author;
    private readonly TextBlock _path;

    public HistoryRowView()
    {
        Padding = new Thickness(10, 0, 10, 0);
        RowSpacing = 2;
        VerticalAlignment = VerticalAlignment.Center;
        Background = new SolidColorBrush(Colors.Transparent);
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Brush secondary = PaletteResources.Brush("GraphSecondaryTextBrush");
        _subject = Text(13, null);
        _hash = Text(12, secondary);
        _hash.FontFamily = new FontFamily("Cascadia Mono, Consolas");
        _hash.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(_hash, 1);
        _date = Text(11, secondary);
        _author = Text(11, secondary);
        _path = Text(11, secondary);
        _path.Opacity = 0.7;
        var meta = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        meta.Children.Add(_date);
        meta.Children.Add(_author);
        meta.Children.Add(_path);
        Grid.SetRow(meta, 1);
        Grid.SetColumnSpan(meta, 2);
        // The row's own name is the container's: its parts are not read again.
        AutomationProperties.SetAccessibilityView(_subject, AccessibilityView.Raw);
        AutomationProperties.SetAccessibilityView(_hash, AccessibilityView.Raw);
        AutomationProperties.SetAccessibilityView(meta, AccessibilityView.Raw);
        Children.Add(_subject);
        Children.Add(_hash);
        Children.Add(meta);
    }

    /// <summary>Shows <paramref name="entry"/> with its formatted <paramref name="date"/>; <paramref name="renamed"/>:
    /// the file had another path at this commit. UI thread.</summary>
    internal void Show(FileHistoryEntry entry, string date, bool renamed)
    {
        Commit commit = entry.Commit;
        _subject.Text = DisplayText.Sanitize(commit.Subject);
        ToolTipService.SetToolTip(_subject, _subject.Text);
        _hash.Text = CompareTarget.Short(commit.Hash);
        _date.Text = date;
        _author.Text = "by " + DisplayText.Sanitize(commit.AuthorName);
        _path.Text = renamed ? DisplayText.Sanitize(entry.Path) : "";
        _path.Visibility = renamed ? Visibility.Visible : Visibility.Collapsed;
    }

    private static TextBlock Text(double size, Brush? foreground)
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
        return text;
    }
}
