// The Commits tab of an open pull request, and the card a part's tab (Commits, Checks) shows its part in, whatever
// its state. Ported from PRDetailView.swift at 76522de (PRCommitsTab 6195, PRCommitDayHeading 6265, PRCommitRow 6282,
// PRPartLoading 7033; DiffNoticeCard from DiffView.swift 848). Differences from the Mac:
// - A click on a commit's row (or Enter on it) selects that commit in the graph as a click on its graph row does: the
//   graph shows again in the pull request's place and the detail shows the commit. When the graph has no row for it
//   (not fetched, or left out), nothing happens, the pull request stays. The Mac row has no click of its own (plan task
//   9.1 adds it); its short id opens the commit on the host and, on the host-like lists, its copy button copies the
//   full SHA, as on the Mac.
// - The rows are a virtualized ListView (the Mac's LazyVStack), each container with its own row element, the day
//   headings in containers of their own that take no click.
// - The card fills the panel's height, its list scrolling inside, as the Mac's does.
// Every host string shown (subject, message, author) goes through DisplayText.Sanitize. UI thread.
using System.Globalization;
using Histq.App.Repo;
using Histq.App.Settings;
using Histq.App.Support;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Histq.App.Hosting;

/// <summary>
/// The Commits of the tab's open pull request (PRCommitsTab): <see cref="Show"/> with its detail at every refresh of the
/// view while the tab is selected; the rows are made again only when the commits part, the load's "now", the date
/// format or the host changed, so a reply elsewhere on the page keeps the list's scroll. UI thread.
/// </summary>
internal sealed class PrCommitsTab
{
    /// <summary>The tab's icon (point.3.connected.trianglepath.dotted).</summary>
    internal const string CommitsGlyph = "";

    private const string CommitGlyph = "";
    private const string CopyGlyph = "";
    private const double RowHeight = 44;
    private const double HeadingHeight = 34;

    /// <summary>The day headings' format, GitLab's ("Nov 20, 2026"), in the pages' English.</summary>
    private static readonly CultureInfo s_english = CultureInfo.GetCultureInfo("en-US");

    private readonly RepoTabSession _session;
    private readonly Func<string, bool> _selectCommit;
    private readonly ListView _list;
    private readonly PrPartCard _card;

    /// <summary>What the rows were made from; null: nothing shown yet.</summary>
    private ShownKey? _shown;

    /// <summary>How the rows show now (the containers read it as they are given an item).</summary>
    private RowStyle? _style;

    /// <param name="selectCommit">Selects a commit's graph row by its SHA as a click does; false when the graph has no
    /// row for it (the layout's).</param>
    public PrCommitsTab(RepoTabSession session, Func<string, bool> selectCommit)
    {
        _session = session;
        _selectCommit = selectCommit;
        _list = new ListView
        {
            SelectionMode = ListViewSelectionMode.None,
            IsItemClickEnabled = true,
        };
        AutomationProperties.SetName(_list, "Commits");
        _list.ChoosingItemContainer += OnChoosingItemContainer;
        _list.ContainerContentChanging += OnContainerContentChanging;
        _list.ItemClick += OnItemClick;
        _card = new PrPartCard(CommitsGlyph, _list);
    }

    public FrameworkElement Element => _card.Element;

    /// <summary>Shows <paramref name="detail"/>'s commits: the list, its part's spinner while it loads, or why it is
    /// not there (the host's failure, or "Not loaded.").</summary>
    public void Show(PullRequestDetail detail)
    {
        Loadable<IReadOnlyList<HostedCommit>> commits = detail.Commits;
        HostingKind kind = _session.Hosting.Kind;
        PrPageLayout layout = PrPageLayout.For(kind);
        string? format = _session.PullDetail.DateFormat;
        var key = new ShownKey(commits, detail.Now, format, kind, layout.CommitsByDay, layout.CommitVerb);
        if (key == _shown)
            return;
        _shown = key;
        string title = PrTab.Commits.Title();
        switch (commits.State)
        {
            case LoadableState.Loaded when commits.Value is { } list:
                bool byDay = layout.CommitsByDay;
                _style = new RowStyle(
                    new PrPageDates(detail.Now, format), byDay, byDay ? layout.CommitVerb : "committed",
                    byDay && kind == HostingKind.GitLab ? 8 : 7, HostingStore.KindName(kind));
                // A new list: the rows are prepared anew with the style above, from the top.
                _list.ItemsSource = Items(list, byDay);
                _card.ShowLoaded(title, list.Count);
                break;
            case LoadableState.Failed:
                _list.ItemsSource = null;
                _card.ShowNotice(title, DisplayText.Sanitize(commits.Message));
                break;
            case LoadableState.Loading:
                _list.ItemsSource = null;
                _card.ShowLoading(title);
                break;
            default:
                _list.ItemsSource = null;
                _card.ShowNotice(title, "Not loaded.");
                break;
        }
    }

    /// <summary>Another pull request opens: its commits are shown anew, from the top.</summary>
    public void Reset()
    {
        _shown = null;
        _style = null;
        _list.ItemsSource = null;
    }

    /// <summary>The view is dropped: the rows' containers go.</summary>
    public void Release()
    {
        Reset();
        _card.Release();
    }

    /// <summary><paramref name="commits"/> in their order; with <paramref name="byDay"/>, each run of one day (the author
    /// date's, in the local time zone) under its heading, a commit without a date under the heading before it
    /// ("Unknown date" first), as PRCommitsTab.days.</summary>
    private static List<object> Items(IReadOnlyList<HostedCommit> commits, bool byDay)
    {
        var items = new List<object>(commits.Count + (byDay ? 8 : 0));
        string? day = null;
        foreach (HostedCommit commit in commits)
        {
            if (byDay)
            {
                string title = commit.Commit.Author?.Date is { } date
                    ? date.ToLocalTime().ToString("MMM d, yyyy", s_english)
                    : day ?? "Unknown date";
                if (!string.Equals(title, day, StringComparison.Ordinal))
                {
                    items.Add(new DayHeading(title));
                    day = title;
                }
            }

            items.Add(commit);
        }

        return items;
    }

    /// <summary>A row's click (or Enter): its commit is selected in the graph when the graph has a row for it.</summary>
    private void OnItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is HostedCommit commit)
            _selectCommit(commit.Sha);
    }

    /// <summary>Each container is made here with its own element (kept in its Tag; no XAML template): a commit's row or
    /// a day heading, by the item's kind; a container is reused only for an item of its kind.</summary>
    private void OnChoosingItemContainer(ListViewBase sender, ChoosingItemContainerEventArgs args)
    {
        bool heading = args.Item is DayHeading;
        object? tag = (args.ItemContainer as ListViewItem)?.Tag;
        if (heading ? tag is not HeadingView : tag is not CommitRow)
            args.ItemContainer = heading ? new HeadingView().Container : new CommitRow(this).Container;
        args.IsContainerPrepared = true;
    }

    private void OnContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.ItemContainer is not ListViewItem container || _style is not { } style)
            return;
        if (args.Item is DayHeading heading && container.Tag is HeadingView headingView)
            headingView.Show(heading.Title);
        else if (args.Item is HostedCommit commit && container.Tag is CommitRow row)
            row.Show(commit, style);
        args.Handled = true;
    }

    /// <summary>Opens <paramref name="sha"/>'s page, built by the client from its own host (never a host-given
    /// URL).</summary>
    private void OpenCommit(string sha) =>
        BrowserLaunch.Open(_session.Hosting.WebUrl(new HostedWebTarget.Commit(sha))?.AbsoluteUri);

    /// <summary>A commit message as a tooltip: each line sanitized (its line breaks kept), at most 30 lines.</summary>
    private static string MessageTip(string message)
    {
        string[] lines = message.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        IEnumerable<string> shown = lines.Take(30).Select(line => DisplayText.Sanitize(line));
        return string.Join("\n", lines.Length > 30 ? shown.Append("…") : shown);
    }

    /// <summary>What the rows were made from (the part by reference: a new load or reload is a new one).</summary>
    private sealed record ShownKey(
        Loadable<IReadOnlyList<HostedCommit>> Commits, DateTimeOffset Now, string? Format, HostingKind Kind, bool ByDay,
        string Verb);

    /// <summary>How a commit's row shows: the dates, the host-like list (a copy button beside the short id), the
    /// caption's verb, the short id's length (GitLab 8, else 7) and the host's product name.</summary>
    private sealed record RowStyle(PrPageDates Dates, bool ByDay, string Verb, int IdLength, string HostName);

    /// <summary>A day heading's item (a class: two headings of one day are still two items).</summary>
    private sealed class DayHeading(string title)
    {
        public string Title { get; } = title;
    }

    /// <summary>A day heading of the host-like list (PRCommitDayHeading): the date, a hairline under it. It takes no
    /// click, hover or focus.</summary>
    private sealed class HeadingView
    {
        private readonly TextBlock _title;

        public HeadingView()
        {
            _title = new TextBlock
            {
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap,
            };
            var line = new Border
            {
                Height = 1,
                Background = PaletteResources.Brush("SheetCardBorderBrush"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            var stack = new StackPanel
            {
                Spacing = 4,
                Padding = new Thickness(8, 8, 8, 2),
                VerticalAlignment = VerticalAlignment.Bottom,
            };
            stack.Children.Add(_title);
            stack.Children.Add(line);
            Container = new ListViewItem
            {
                Content = stack,
                Tag = this,
                Height = HeadingHeight,
                MinHeight = HeadingHeight,
                Padding = new Thickness(0),
                IsHitTestVisible = false,
                IsTabStop = false,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch,
            };
            AutomationProperties.SetHeadingLevel(Container, AutomationHeadingLevel.Level3);
        }

        public ListViewItem Container { get; }

        public void Show(string title)
        {
            _title.Text = title;
            AutomationProperties.SetName(Container, title);
        }
    }

    /// <summary>A commit's row (PRCommitRow): its subject, "&lt;author&gt; &lt;verb&gt; &lt;time&gt;" (the absolute
    /// date as a tooltip), its short id, which opens it on the host, and on the host-like list a copy button; the
    /// message as the row's tooltip. Made once per container and given each commit it shows.</summary>
    private sealed class CommitRow
    {
        private readonly TextBlock _subject;
        private readonly TextBlock _caption;
        private readonly TextBlock _shaText;
        private readonly Button _sha;
        private readonly Button _copy;
        private readonly Grid _root;
        private HostedCommit? _commit;

        public CommitRow(PrCommitsTab owner)
        {
            _root = new Grid { ColumnSpacing = 8, Padding = new Thickness(8, 0, 8, 0) };
            _root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var icon = new FontIcon { Glyph = CommitGlyph, FontSize = 13, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
            _root.Children.Add(icon);

            _subject = new TextBlock
            {
                FontSize = 13,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap,
            };
            _caption = new TextBlock
            {
                FontSize = 11,
                Opacity = 0.6,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap,
            };
            var texts = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            texts.Children.Add(_subject);
            texts.Children.Add(_caption);
            Grid.SetColumn(texts, 1);
            _root.Children.Add(texts);

            _shaText = new TextBlock
            {
                FontFamily = new FontFamily(SettingsRows.MonoFont),
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
            };
            _sha = PrUi.TextButton("");
            _sha.Content = _shaText;
            _sha.MinHeight = 24;
            _sha.Padding = new Thickness(8, 0, 8, 0);
            _sha.VerticalAlignment = VerticalAlignment.Center;
            _sha.Click += (_, _) =>
            {
                if (_commit is { } commit)
                    owner.OpenCommit(commit.Sha);
            };
            Grid.SetColumn(_sha, 2);
            _root.Children.Add(_sha);

            _copy = PrUi.IconButton(CopyGlyph, "Copy commit SHA", "Copy commit SHA", size: 11);
            _copy.Click += (_, _) =>
            {
                if (_commit is { } commit)
                    PrUi.Copy(commit.Sha);
            };
            Grid.SetColumn(_copy, 3);
            _root.Children.Add(_copy);

            Container = new ListViewItem
            {
                Content = _root,
                Tag = this,
                Height = RowHeight,
                MinHeight = RowHeight,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(8),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch,
            };
        }

        public ListViewItem Container { get; }

        public void Show(HostedCommit commit, RowStyle style)
        {
            _commit = commit;
            string message = commit.Commit.Message;
            string subject = DisplayText.Sanitize(
                message.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.TrimEnd('\r'));
            string author = DisplayText.Sanitize(commit.Author?.Login ?? commit.Commit.Author?.Name ?? "ghost");
            _subject.Text = subject;
            if (commit.Commit.Author?.Date is { } date)
            {
                _caption.Text = $"{author} {style.Verb} {style.Dates.Relative(date)}";
                ToolTipService.SetToolTip(_caption, style.Dates.Absolute(date));
            }
            else
            {
                _caption.Text = author;
                ToolTipService.SetToolTip(_caption, null);
            }

            string shortSha = DisplayText.Sanitize(commit.Sha[..Math.Min(style.IdLength, commit.Sha.Length)]);
            _shaText.Text = shortSha;
            string open = $"Open this commit on {style.HostName}";
            ToolTipService.SetToolTip(_sha, open);
            AutomationProperties.SetName(_sha, open);
            _copy.Visibility = style.ByDay ? Visibility.Visible : Visibility.Collapsed;
            ToolTipService.SetToolTip(Container, MessageTip(message));
            AutomationProperties.SetName(Container, $"{subject}, {_caption.Text}, {shortSha}");
        }
    }
}

/// <summary>
/// The card of a pull request part's tab (Commits, Checks): its icon, title and count over the part's content, which
/// fills the card's height (SectionCard with a count); while the part loads, the title with a skeleton count and a
/// spinner faded in after SpinnerDelay (PRPartLoading); a failed or unread part, a warning card with the reason
/// (DiffNoticeCard). UI thread.
/// </summary>
internal sealed class PrPartCard
{
    private const string WarningGlyph = "";

    private readonly string _glyph;
    private readonly FontIcon _icon;
    private readonly TextBlock _title;
    private readonly TextBlock _count;
    private readonly Border _countSkeleton;
    private readonly StackPanel _heading;
    private readonly Border _body;
    private readonly FrameworkElement _content;
    private readonly ProgressRing _spinner;
    private readonly TextBlock _notice;

    /// <param name="glyph">The tab's icon.</param>
    /// <param name="content">The loaded part's view; it gets the card's remaining height.</param>
    public PrPartCard(string glyph, FrameworkElement content)
    {
        _glyph = glyph;
        _content = content;
        var header = new Grid
        {
            ColumnSpacing = 6,
            Padding = new Thickness(12, 0, 8, 0),
            MinHeight = PaletteResources.Double("CardHeaderHeight"),
        };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _icon = new FontIcon { Glyph = glyph, FontSize = 13, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAccessibilityView(_icon, AccessibilityView.Raw);
        header.Children.Add(_icon);
        _title = PrUi.HeaderTitle("");
        _count = new TextBlock { FontSize = 13, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center };
        _countSkeleton = PrUi.SkeletonBar(14, 11);
        _heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        _heading.Children.Add(_title);
        _heading.Children.Add(_count);
        _heading.Children.Add(_countSkeleton);
        AutomationProperties.SetHeadingLevel(_heading, AutomationHeadingLevel.Level2);
        Grid.SetColumn(_heading, 1);
        header.Children.Add(_heading);

        _spinner = new ProgressRing
        {
            Width = 24,
            Height = 24,
            IsActive = false,
            Visibility = Visibility.Collapsed,
            Opacity = 0,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            OpacityTransition = new ScalarTransition { Duration = PaletteResources.TimeSpan("MotionStandardDuration") },
        };
        _notice = new TextBlock
        {
            FontSize = 13,
            Opacity = 0.6,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            VerticalAlignment = VerticalAlignment.Top,
        };
        var area = new Grid();
        area.Children.Add(content);
        area.Children.Add(_spinner);
        area.Children.Add(_notice);
        _body = new Border { Child = area };

        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(header);
        Grid.SetRow(_body, 1);
        grid.Children.Add(_body);
        Element = PrUi.Card(grid, new Thickness(0));
    }

    public Border Element { get; }

    /// <summary>The part is in: <paramref name="count"/> beside the title, the content in the card.</summary>
    public void ShowLoaded(string title, int count)
    {
        string number = count.ToString(CultureInfo.InvariantCulture);
        SetHeader(title, _glyph, number, loading: false);
        _body.Padding = new Thickness(6, 0, 6, 6);
        Show(_content);
    }

    /// <summary>The part still loads: a skeleton count, then a spinner after SpinnerDelay.</summary>
    public void ShowLoading(string title)
    {
        SetHeader(title, _glyph, null, loading: true);
        _body.Padding = new Thickness(6, 0, 6, 6);
        Show(_spinner);
    }

    /// <summary>The part is not there: the warning icon and <paramref name="message"/> (already sanitized).</summary>
    public void ShowNotice(string title, string message)
    {
        SetHeader(title, WarningGlyph, null, loading: false);
        _notice.Text = message;
        _body.Padding = new Thickness(12, 0, 12, 12);
        Show(_notice);
    }

    /// <summary>The view is dropped: the spinner stops.</summary>
    public void Release() => PrUi.SetSpinner(_spinner, false);

    private void SetHeader(string title, string glyph, string? count, bool loading)
    {
        _title.Text = title;
        _icon.Glyph = glyph;
        _count.Text = count ?? "";
        _count.Visibility = count is null ? Visibility.Collapsed : Visibility.Visible;
        _countSkeleton.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(_heading, count is null ? title : $"{title}, {count}");
        AutomationProperties.SetName(Element, title);
    }

    private void Show(FrameworkElement shown)
    {
        _content.Visibility = shown == _content ? Visibility.Visible : Visibility.Collapsed;
        _notice.Visibility = shown == _notice ? Visibility.Visible : Visibility.Collapsed;
        PrUi.SetSpinner(_spinner, shown == _spinner);
    }
}
