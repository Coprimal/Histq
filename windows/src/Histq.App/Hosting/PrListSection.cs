// The sidebar's PRs tab ("Pull requests & Issues"): the repo's code host lists in their own cards (My PRs, Review
// requested, All open, Issues assigned to me), or the Connect card without a connected account. A row shows the
// author's avatar, the number, the title, a Draft capsule and the checks state; a click selects it at once and raises
// ItemInvoked in the same call, so panel 2 can show its placeholder in the click's frame.
// Ported from PRListSection.swift at 76522de (PullRequestSections, ListCard, ListErrorRow, ConnectGitHubCard,
// HostedRowView, ChecksIcon, RepoSession.hostedRemoteHost and sshRemoteHint). Differences from the Mac:
// - The store's driver (GitHubDriver) is RepoTabSession.Hosting.cs; this section only draws the store's state, made
//   again on the session's HostingChanged (UI thread). A list's rows are made again only when its state changed (new
//   checks change the rows' icons in place), so the 120 s refresh keeps the scroll, the hover and the focus.
// - The cards are built in code in the look of the sidebar's other cards (SidebarView.MakeCard): the header's chevron,
//   icon, title, count (a skeleton bar while loading) and search button; the PRs tab's cards scroll together in one
//   ScrollViewer, as on the Mac. The rows are buttons (no ListView, whose own scrolling would fight the tab's).
// - The cards' collapsed state is the section's (the Mac keeps it in the store): one per repo tab, never saved.
// - Avatars are the author's initials on a neutral disc, the account's picture over them once loaded as HostAvatars
//   says (phase 18; the Mac shows a skeleton disc while it loads).
// - "Keychain" reads "Windows Credential Manager"; Connect and Reconnect open Settings › Integrations through the
//   caller's action (WindowManager.OpenSettings("integrations")).
// - The selection lives here until the session keeps the open item (task 8.2): ShowSelection follows it from outside.
// - The rows, the empty texts and the error rows follow the text size (TextScale, PRListSection.swift at d4ecc67); the
//   avatar keeps its 16 epx and a row its 28 epx (SidebarMetrics.rowHeight: 28 at every size).
// - Not ported: the DEBUG `-HistqToggleCard` probe, the UITiming log lines, and the reload when a list is shown again
//   in Settings (the sections are read once at launch here).
using System.Globalization;
using Histq.App.Graph;
using Histq.App.Repo;
using Histq.App.Settings;
using Histq.App.Shell.Tabs;
using Histq.App.Sidebar;
using Histq.App.Support;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using VirtualKey = Windows.System.VirtualKey;

namespace Histq.App.Hosting;

/// <summary>
/// The PRs tab's cards, the shown lists in the user's order (<see cref="SidebarSections"/>), for one repo tab's
/// <see cref="RepoTabSession.Hosting"/> store: skeleton rows while resolving or before a list's first read, a list's
/// error above the rows it kept (with Reconnect for a refused token), its empty text, then its rows; the Connect card
/// without an account (or with an account whose token is gone), the "No connected remote" card when no remote is on an
/// account's host; a failed action's notice above them all. UI thread only.
/// </summary>
internal sealed class PrListSection
{
    /// <summary>The PRs tab and the All open card (the Mac's lucide-git-pull-request-arrow).</summary>
    internal const string PullRequestGlyph = "";

    private const string MineGlyph = "";
    private const string ReviewGlyph = "";
    private const string IssueGlyph = "";
    private const string ConnectGlyph = "";
    private const string WarningGlyph = "";
    private const string DismissGlyph = "";
    private const string SearchGlyph = "";
    private const string SuccessGlyph = "";
    private const string FailureGlyph = "";
    private const string PendingGlyph = "";

    /// <summary>A row's height and the gap under it (SidebarRowStyle).</summary>
    private const double RowHeight = 28;

    /// <summary>The author's avatar (HostedRowView.avatarSize).</summary>
    private const double AvatarSize = 16;

    private readonly IReadOnlyList<HostingList> _lists;
    private readonly Action _openIntegrations;
    private readonly StackPanel _root;
    private readonly Dictionary<HostingList, ListCard> _cards = [];
    private readonly HashSet<HostingList> _collapsed = [];

    private readonly Brush _clear = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    private readonly Brush _hover = PaletteResources.Brush("HoverFillBrush");
    private readonly Brush _pressed = PaletteResources.Brush("PressedFillBrush");
    private readonly Brush _selectedFill = new SolidColorBrush(PaletteResources.Color("SelectedFillColor"));
    private readonly Brush _selectedBorder = new SolidColorBrush(PaletteResources.Color("SelectedBorderColor"));
    private readonly Brush _skeleton = new SolidColorBrush(PaletteResources.Color("SkeletonFillColor"));

    private RepoTabSession? _session;

    /// <summary>The selected row's item (the Mac's <c>session.openHosted</c>); null for none.</summary>
    private HostedItem? _selected;

    /// <summary>What the tab's cards were last laid out for (the notice, the connection's case, the kind…): a change
    /// lays them out again; the same layout only updates the lists.</summary>
    private string? _layout;

    /// <param name="lists">The PRs tab's shown lists, in the user's order.</param>
    /// <param name="openIntegrations">Opens Settings › Integrations (Connect, Reconnect).</param>
    internal PrListSection(IReadOnlyList<HostingList> lists, Action openIntegrations)
    {
        _lists = lists;
        _openIntegrations = openIntegrations;
        _root = new StackPanel { Spacing = PaletteResources.Double("CardSpacing") };
        AutomationProperties.SetName(_root, "Pull requests & Issues");
    }

    /// <summary>The cards, for the sidebar's ScrollViewer.</summary>
    internal FrameworkElement Root => _root;

    /// <summary>A row was clicked (or invoked with the keyboard): it is selected already; panel 2 shows its item
    /// (task 8.2). Raised in the click's own call, never later. UI thread.</summary>
    internal event Action<HostedItem>? ItemInvoked;

    /// <summary>The selected row's item; null for none.</summary>
    internal HostedItem? Selected => _selected;

    /// <summary>The tab's session: the cards show its store's state now and after each
    /// <see cref="RepoTabSession.HostingChanged"/> (<see cref="Refresh"/>, called by the sidebar).</summary>
    internal void Attach(RepoTabSession session)
    {
        _session = session;
        Refresh();
    }

    /// <summary>The store changed (or the tab's session came): lays the cards out again when the connection, the
    /// notice or the host's kind changed; otherwise only the lists whose state changed are made again. UI thread.</summary>
    internal void Refresh()
    {
        if (_session is not { } session)
        {
            // Before the session: the shown lists' skeleton cards, as while resolving.
            if (_layout is null)
                LayOut("none", null, HostingKind.GitHub, null, _lists);
            return;
        }

        HostingStore store = session.Hosting;
        HostingConnection connection = store.Connection;
        HostingKind kind = store.Kind;
        string? notice = store.ActionNotice is { } text ? DisplayText.Sanitize(text) : null;
        Profile? profile = session.CurrentProfile;
        List<HostingRemote> remotes = Remotes(session);
        string? hostedHost = HostedRemoteHost(profile, remotes);
        (string Name, string Host)? sshHint = SshRemoteHint(remotes);

        // A provider without issues has no Issues list (HostingStore does not read it either).
        IReadOnlyList<HostingList> lists = connection is HostingConnection.Connected
            ? [.. _lists.Where(list => list != HostingList.Assigned || store.Offers(HostingCapabilities.Issues))]
            : _lists;

        string layout;
        Func<UIElement>? card = null;
        switch (connection)
        {
            case HostingConnection.Resolving:
                layout = "resolving";
                break;
            case HostingConnection.NotConnected(var account):
                layout = $"connect|{account?.Kind}|{account?.Host}|{account?.Login}|{hostedHost}";
                card = () => ConnectCard(account, hostedHost);
                lists = [];
                break;
            case HostingConnection.NoRemote when hostedHost is not null:
                // A remote names a hosted repository on a host the profile has no account for.
                layout = $"connect||||{hostedHost}";
                card = () => ConnectCard(null, hostedHost);
                lists = [];
                break;
            case HostingConnection.NoRemote:
                layout = $"noRemote|{sshHint?.Name}|{sshHint?.Host}";
                card = () => NoRemoteCard(sshHint);
                lists = [];
                break;
            default:
                layout = "connected";
                break;
        }

        layout = $"{layout}|{kind}|{string.Join(',', lists)}|{notice}";
        if (!string.Equals(layout, _layout, StringComparison.Ordinal))
            LayOut(layout, notice, kind, card?.Invoke(), lists);

        foreach (HostingList list in lists)
        {
            if (_cards.TryGetValue(list, out ListCard? listCard))
                UpdateList(listCard, store, kind);
        }
    }

    /// <summary>A row's click (a pointer's, the keyboard's, a probe's): selects it at once, then raises
    /// <see cref="ItemInvoked"/> in the same call. UI thread.</summary>
    internal void Click(HostedItem item)
    {
        ShowSelection(item);
        ItemInvoked?.Invoke(item);
    }

    /// <summary>Selects the rows of <paramref name="item"/> (in every list that has it); none for null (panel 2 shows
    /// the graph's detail again). Raises nothing. UI thread.</summary>
    internal void ShowSelection(HostedItem? item)
    {
        if (Equals(item, _selected))
            return;
        _selected = item;
        foreach (ListCard card in _cards.Values)
        {
            foreach (RowView row in card.RowViews)
                Restyle(row);
        }
    }

    // Layout

    /// <summary>Puts the notice, the lists' cards (or <paramref name="card"/>) in the tab, in that order.</summary>
    private void LayOut(string layout, string? notice, HostingKind kind, UIElement? card, IReadOnlyList<HostingList> lists)
    {
        _layout = layout;
        _root.Children.Clear();
        if (notice is not null)
            _root.Children.Add(NoticeCard(notice));
        if (card is not null)
            _root.Children.Add(card);
        foreach (HostingList list in lists)
        {
            if (!_cards.TryGetValue(list, out ListCard? listCard))
            {
                listCard = MakeListCard(list);
                _cards[list] = listCard;
            }

            // A new kind renames the card and its rows' references ("My MRs", "!12"): its rows are made again.
            if (listCard.Kind != kind)
            {
                listCard.Kind = kind;
                listCard.TitleText.Text = Title(list, kind);
                AutomationProperties.SetName(listCard.Root, listCard.TitleText.Text);
                AutomationProperties.SetName(listCard.Toggle, listCard.TitleText.Text);
                AutomationProperties.SetName(listCard.SearchButton, "Search " + listCard.TitleText.Text);
                listCard.Made = false;
            }

            _root.Children.Add(listCard.Root);
            UpdateCard(listCard);
        }
    }

    /// <summary>The cards' empty texts, error rows and rows at the text size now (the sidebar calls it when it changes
    /// and as it loads). UI thread.</summary>
    internal void ApplyTextScale()
    {
        foreach (ListCard card in _cards.Values)
        {
            TextScale.Apply(card.EmptyText);
            TextScale.Apply(card.ErrorHost);
            foreach (RowView row in card.RowViews)
                ScaleRow(row);
        }
    }

    /// <summary>A row's texts and icons at the text size, the Draft capsule as tall as its text needs
    /// (PRListSection.swift 367 at d4ecc67); its avatar (the first part) keeps its size, as on the Mac
    /// (HostedRowView.avatarSize).</summary>
    private static void ScaleRow(RowView row)
    {
        foreach (UIElement part in row.Content.Children.Skip(1))
        {
            TextScale.Apply(part);
            if (part is Border { Child: TextBlock } draft)
                draft.Height = TextScale.Scaled(16);
        }
    }

    /// <summary>The list's state and its rows' checks now: its rows are made again only when either changed.</summary>
    private void UpdateList(ListCard card, HostingStore store, HostingKind kind)
    {
        HostingListState state = store.Lists.GetValueOrDefault(card.List) ?? new HostingListState();
        IReadOnlyDictionary<string, ChecksState> checks = store.Checks;
        ChecksState?[] rowChecks = [.. (state.Rows ?? []).Select(row => CheckOf(row, checks))];
        if (card.Made && state.Equals(card.State))
        {
            // Only checks changed (they come after the lists): the rows' icons change in place, so the clicked row
            // keeps its button and the keyboard focus.
            if (!rowChecks.SequenceEqual(card.Checks) && rowChecks.Length == card.RowViews.Count)
            {
                for (int index = 0; index < rowChecks.Length; index++)
                    SetChecks(card.RowViews[index], rowChecks[index]);
                card.Checks = rowChecks;
            }

            return;
        }

        card.State = state;
        card.Checks = rowChecks;
        card.Made = true;

        // The error above the rows it kept.
        card.ErrorHost.Children.Clear();
        if (state.Error is { } error)
            card.ErrorHost.Children.Add(ErrorRow(error));
        card.ErrorHost.Visibility = state.Error is null ? Visibility.Collapsed : Visibility.Visible;

        card.RowsHost.Children.Clear();
        card.RowViews.Clear();
        if (state.Rows is { } rows)
        {
            for (int index = 0; index < rows.Count; index++)
            {
                RowView row = MakeRow(rows[index], rowChecks[index], kind);
                card.RowViews.Add(row);
                card.RowsHost.Children.Add(row.Button);
            }
        }

        ApplyFilter(card);
        UpdateCard(card);
    }

    private static ChecksState? CheckOf(HostedRow row, IReadOnlyDictionary<string, ChecksState> checks) =>
        row.HeadSHA is { } sha && checks.TryGetValue(sha, out ChecksState state) ? state : null;

    // A list's card

    /// <summary>One list's card and its state.</summary>
    private sealed class ListCard
    {
        public required HostingList List { get; init; }
        public required SidebarCard Root { get; init; }
        public required Button Toggle { get; init; }
        public required FontIcon Chevron { get; init; }
        public required TextBlock TitleText { get; init; }
        public required TextBlock CountText { get; init; }
        public required Border CountSkeleton { get; init; }
        public required Button SearchButton { get; init; }
        public required TextBox Filter { get; init; }
        public required StackPanel Body { get; init; }
        public required StackPanel ErrorHost { get; init; }
        public required TextBlock EmptyText { get; init; }
        public required StackPanel Skeleton { get; init; }
        public required StackPanel RowsHost { get; init; }

        /// <summary>The kind whose words its title and rows use; null before the first layout.</summary>
        public HostingKind? Kind { get; set; }

        /// <summary>The list's state and its rows' checks its rows were made from; <see cref="Made"/> false makes them
        /// again at the next update.</summary>
        public HostingListState? State { get; set; }
        public ChecksState?[] Checks { get; set; } = [];
        public bool Made { get; set; }

        public List<RowView> RowViews { get; } = [];
        public bool Searching { get; set; }

        /// <summary>No rows and no error to show: it stays collapsed, as the other sidebar cards.</summary>
        public bool IsEmpty => State is { Rows.Count: 0, Error: null };
    }

    /// <summary>A row: its item, its button, the capsule and title its selection restyles, its checks icon and its
    /// text folded for the filter.</summary>
    private sealed class RowView
    {
        public required HostedItem Item { get; init; }
        public required HostedRow Row { get; init; }
        public required HostingKind Kind { get; init; }
        public required Button Button { get; init; }
        public required Border Capsule { get; init; }
        public required Grid Content { get; init; }
        public required TextBlock TitleText { get; init; }
        public required string Title { get; init; }
        public string? Login { get; init; }
        public required string Folded { get; init; }
        public ChecksState? Checks { get; set; }
        public FontIcon? ChecksIcon { get; set; }
    }

    private ListCard MakeListCard(HostingList list)
    {
        var root = CardRoot();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // The header: the toggle (chevron, icon, title), the count, the search button.
        var header = new Grid { Height = PaletteResources.Double("CardHeaderHeight"), Padding = new Thickness(4, 0, 6, 0), ColumnSpacing = 4 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var chevron = new FontIcon { Glyph = SidebarView.ExpandedGlyph, FontSize = 9, Width = 12 };
        var title = new TextBlock { Text = list.Title, FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        label.Children.Add(chevron);
        label.Children.Add(new FontIcon { Glyph = Glyph(list), FontSize = 13 });
        label.Children.Add(title);
        var toggle = new Button
        {
            Content = label,
            Height = 28,
            Padding = new Thickness(6, 0, 6, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(14),
        };
        TabStrip.StyleButton(toggle, _clear, _hover, _pressed);
        header.Children.Add(toggle);

        var count = new TextBlock { FontSize = 12, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(count, 1);
        header.Children.Add(count);
        // While the list loads: a skeleton bar in the count's place (SectionCard's countIsLoading).
        var countSkeleton = new Border
        {
            Width = 14,
            Height = 11,
            CornerRadius = new CornerRadius(5.5),
            Background = _skeleton,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetAccessibilityView(countSkeleton, AccessibilityView.Raw);
        Grid.SetColumn(countSkeleton, 1);
        header.Children.Add(countSkeleton);

        var search = new Button
        {
            Content = new FontIcon { Glyph = SearchGlyph, FontSize = 12 },
            Width = 24,
            Height = 24,
            Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(12),
            Visibility = Visibility.Collapsed,
        };
        TabStrip.StyleButton(search, _clear, _hover, _pressed);
        Grid.SetColumn(search, 2);
        header.Children.Add(search);
        root.Children.Add(header);

        var filter = new TextBox
        {
            PlaceholderText = "Filter by title or number",
            Margin = new Thickness(8, 0, 8, 6),
            Visibility = Visibility.Collapsed,
            MaxLength = 200,
        };
        AutomationProperties.SetName(filter, "Filter " + list.Title);
        Grid.SetRow(filter, 1);
        root.Children.Add(filter);

        // The body: the error, the empty text, the skeleton until the first read, the rows.
        var body = new StackPanel { Padding = new Thickness(6, 0, 6, 6) };
        Grid.SetRow(body, 2);
        var errorHost = new StackPanel { Visibility = Visibility.Collapsed };
        var empty = new TextBlock
        {
            FontSize = 13,
            Opacity = 0.6,
            Margin = new Thickness(10, 4, 10, 4),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };
        TextScale.Apply(empty);
        var bars = new StackPanel { IsHitTestVisible = false };
        AutomationProperties.SetAccessibilityView(bars, AccessibilityView.Raw);
        double[] fractions = list == HostingList.AllOpen ? [0.7, 0.5, 0.6] : [0.6, 0.45];
        foreach (double fraction in fractions)
        {
            var row = new Grid { Height = RowHeight, Padding = new Thickness(10, 0, 10, 0), ColumnSpacing = 4 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(new Border { Width = 14, Height = 14, CornerRadius = new CornerRadius(7), Background = _skeleton, HorizontalAlignment = HorizontalAlignment.Left });
            var bar = new Border { Width = 180 * fraction, Height = 11, CornerRadius = new CornerRadius(5.5), Background = _skeleton, HorizontalAlignment = HorizontalAlignment.Left };
            Grid.SetColumn(bar, 1);
            row.Children.Add(bar);
            bars.Children.Add(row);
        }

        var rows = new StackPanel();
        AutomationProperties.SetName(rows, list.Title);
        body.Children.Add(errorHost);
        body.Children.Add(empty);
        body.Children.Add(bars);
        body.Children.Add(rows);
        root.Children.Add(body);

        var card = new ListCard
        {
            List = list,
            Root = root,
            Toggle = toggle,
            Chevron = chevron,
            TitleText = title,
            CountText = count,
            CountSkeleton = countSkeleton,
            SearchButton = search,
            Filter = filter,
            Body = body,
            ErrorHost = errorHost,
            EmptyText = empty,
            Skeleton = bars,
            RowsHost = rows,
        };
        toggle.Click += (_, _) => ToggleExpanded(card);
        search.Click += (_, _) => ToggleSearch(card);
        filter.TextChanged += (_, _) => ApplyFilter(card);
        filter.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Escape)
            {
                CloseSearch(card);
                e.Handled = true;
            }
        };
        return card;
    }

    /// <summary>The card's header and parts for its state: a list with no rows (and no error) stays collapsed.</summary>
    private void UpdateCard(ListCard card)
    {
        HostingListState? state = card.State;
        bool loading = state is null || (state.Rows is null && state.Error is null);
        bool open = !card.IsEmpty && !_collapsed.Contains(card.List);
        card.Chevron.Glyph = open ? SidebarView.ExpandedGlyph : SidebarView.CollapsedGlyph;
        card.CountText.Text = state?.Rows is { } rows ? rows.Count.ToString(CultureInfo.InvariantCulture) : "";
        card.CountText.Visibility = loading ? Visibility.Collapsed : Visibility.Visible;
        card.CountSkeleton.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        bool searchable = state?.Rows is not null && !card.IsEmpty;
        card.SearchButton.Visibility = searchable ? Visibility.Visible : Visibility.Collapsed;
        string searchTip = card.Searching ? "Close Search" : "Search " + card.TitleText.Text;
        ToolTipService.SetToolTip(card.SearchButton, searchTip);
        if (card.Searching)
            card.SearchButton.Foreground = PaletteResources.Brush("BrandAccentBrush");
        else
            card.SearchButton.ClearValue(Control.ForegroundProperty);
        card.Filter.Visibility = open && searchable && card.Searching ? Visibility.Visible : Visibility.Collapsed;
        card.Body.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        card.Skeleton.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ToggleExpanded(ListCard card)
    {
        if (card.IsEmpty)
            return;
        if (!_collapsed.Remove(card.List))
            _collapsed.Add(card.List);
        UpdateCard(card);
    }

    private void ToggleSearch(ListCard card)
    {
        if (card.Searching)
        {
            CloseSearch(card);
            return;
        }

        card.Searching = true;
        _collapsed.Remove(card.List);
        UpdateCard(card);
        ApplyFilter(card);
        // Next turn, once the field is in the tree.
        DispatcherQueue.GetForCurrentThread().TryEnqueue(() => card.Filter.Focus(FocusState.Programmatic));
    }

    private void CloseSearch(ListCard card)
    {
        if (!card.Searching)
            return;
        card.Searching = false;
        card.Filter.Text = "";
        UpdateCard(card);
        ApplyFilter(card);
    }

    /// <summary>Shows the rows that match the card's filter by title or number (all while it is closed); the empty
    /// text says why none shows.</summary>
    private static void ApplyFilter(ListCard card)
    {
        string[] words = card.Searching ? SidebarFilter.Words(card.Filter.Text) : [];
        int shown = 0;
        foreach (RowView row in card.RowViews)
        {
            bool matches = words.Length == 0 || SidebarFilter.Matches(row.Folded, words);
            row.Button.Visibility = matches ? Visibility.Visible : Visibility.Collapsed;
            if (matches)
                shown++;
        }

        HostingListState? state = card.State;
        string? empty = state?.Rows is not { } rows ? null
            : rows.Count == 0 && state.Error is null ? EmptyText(card.List, card.Kind ?? HostingKind.GitHub)
            : shown == 0 && rows.Count > 0 ? "No matches"
            : null;
        card.EmptyText.Text = empty ?? "";
        card.EmptyText.Visibility = empty is null ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>A failed read: the host's reason, and for a refused token the way to reconnect (ListErrorRow).</summary>
    private StackPanel ErrorRow(HostingListError error)
    {
        var panel = new StackPanel { Spacing = 6, Padding = new Thickness(10, 4, 10, 4) };
        var line = new Grid { ColumnSpacing = 6 };
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        line.Children.Add(new FontIcon { Glyph = WarningGlyph, FontSize = 11, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) });
        var message = Caption(DisplayText.Sanitize(error.Message));
        Grid.SetColumn(message, 1);
        line.Children.Add(message);
        panel.Children.Add(line);
        if (error.Reconnect)
        {
            panel.Children.Add(Caption("Reconnect in Settings › Integrations."));
            Button reconnect = SettingsRows.Button("Reconnect");
            reconnect.HorizontalAlignment = HorizontalAlignment.Left;
            reconnect.Click += (_, _) => _openIntegrations();
            panel.Children.Add(reconnect);
        }

        TextScale.Apply(panel);
        return panel;
    }

    // Rows

    /// <summary>A pull request's or an issue's row: the author's avatar, the number, the title, then a Draft capsule
    /// and the checks state. A click selects it and panel 2 shows it at once; there is no double-click action.</summary>
    private RowView MakeRow(HostedRow row, ChecksState? checks, HostingKind kind)
    {
        string reference = kind.Reference(row.Item);
        string title = DisplayText.Sanitize(row.Title);
        string? login = row.AuthorLogin is { } author ? DisplayText.Sanitize(author) : null;

        var grid = new Grid { ColumnSpacing = 4 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        grid.Children.Add(Avatar(row, login));
        var number = new TextBlock
        {
            Text = reference,
            FontSize = 11,
            Opacity = 0.6,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.NoWrap,
        };
        Grid.SetColumn(number, 1);
        grid.Children.Add(number);
        var titleText = new TextBlock
        {
            Text = title,
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        };
        Grid.SetColumn(titleText, 2);
        grid.Children.Add(titleText);
        if (row.IsDraft)
        {
            var draft = new Border
            {
                Height = 16,
                Padding = new Thickness(6, 0, 6, 0),
                CornerRadius = new CornerRadius(8),
                Background = PaletteResources.Brush("TabFillBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = "Draft", FontSize = 11, VerticalAlignment = VerticalAlignment.Center },
            };
            Grid.SetColumn(draft, 3);
            grid.Children.Add(draft);
        }

        // The capsule: a neutral fill with its border when selected (BranchRow's look), in the content so the Button's
        // hover and pressed fills never hide it.
        var capsule = new Border
        {
            Child = grid,
            Height = RowHeight,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(1),
        };
        var button = new Button
        {
            Content = capsule,
            Height = RowHeight,
            Margin = new Thickness(0, 0, 0, 2),
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            CornerRadius = new CornerRadius(14),
        };
        TabStrip.StyleButton(button, _clear, _hover, _pressed);
        ToolTipService.SetToolTip(button, login is null ? $"{title}\n{reference}" : $"{title}\n{reference} by {login}");
        HostedItem item = row.Item;
        button.Click += (_, _) => Click(item);

        var view = new RowView
        {
            Item = item,
            Row = row,
            Kind = kind,
            Button = button,
            Capsule = capsule,
            Content = grid,
            TitleText = titleText,
            Title = title,
            Login = login,
            Folded = SidebarFilter.Fold($"{reference} {title}"),
        };
        // Also its look and its UI Automation name (Restyle).
        SetChecks(view, checks);
        ScaleRow(view);
        return view;
    }

    /// <summary>The row's checks icon (ChecksIcon): a green check, a red cross, or a gold clock while runs are
    /// unfinished; none when the commit has no check runs or they are unknown. Its UI Automation name follows.</summary>
    private void SetChecks(RowView row, ChecksState? checks)
    {
        if (row.Checks == checks && (row.ChecksIcon is not null) == checks.HasValue)
            return;
        if (row.ChecksIcon is not null)
        {
            row.Content.Children.Remove(row.ChecksIcon);
            row.ChecksIcon = null;
        }

        row.Checks = checks;
        if (checks is { } state)
        {
            var icon = new FontIcon
            {
                Glyph = state switch
                {
                    ChecksState.Success => SuccessGlyph,
                    ChecksState.Failure => FailureGlyph,
                    _ => PendingGlyph,
                },
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                // The diff's added and removed signs and the conflict editor's gold.
                Foreground = state switch
                {
                    ChecksState.Success => PaletteResources.Brush("DiffAddedSignBrush"),
                    ChecksState.Failure => PaletteResources.Brush("DiffRemovedSignBrush"),
                    _ => new SolidColorBrush(PaletteResources.Color("ConflictToneColor")),
                },
            };
            ToolTipService.SetToolTip(icon, ChecksText(state));
            Grid.SetColumn(icon, 4);
            row.Content.Children.Add(icon);
            row.ChecksIcon = icon;
            TextScale.Apply(icon);
        }

        Restyle(row);
    }

    /// <summary>The row's look for the selection: a neutral capsule with its border when selected (BranchRow's look),
    /// its title then in full white; the hover capsule otherwise.</summary>
    private void Restyle(RowView row)
    {
        bool selected = Equals(row.Item, _selected);
        row.Capsule.Background = selected ? _selectedFill : _clear;
        row.Capsule.BorderBrush = selected ? _selectedBorder : _clear;
        row.TitleText.Opacity = selected ? 1 : SidebarRow.SecondaryOpacity;
        // The Mac's isSelected trait: ", selected" ends the name, as "hidden" and "pinned" end the ref rows' names.
        AutomationProperties.SetName(
            row.Button, SpokenText(row.Row, row.Title, row.Login, row.Checks, row.Kind) + (selected ? ", selected" : ""));
    }

    /// <summary>The author's initials on a neutral disc (AvatarRenderer's initials look), their picture over them once
    /// loaded as <see cref="HostAvatars"/> says for the tab's repository (none without an author: authorAvatars at
    /// 76522de); <paramref name="login"/> is the sanitized login shown.</summary>
    private AvatarDisc Avatar(HostedRow row, string? login)
    {
        var disc = new AvatarDisc(AvatarSize)
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
        };
        HostedUser? author = row.AuthorLogin is { } raw ? new HostedUser(row.AuthorID ?? 0, raw, row.AuthorAvatarURL) : null;
        HostAvatars avatars = author is not null && _session is { } session ? HostAvatars.Of(session.Hosting) : HostAvatars.Drawn;
        disc.ShowAccount(login ?? "?", avatars, author);
        return disc;
    }

    private static string SpokenText(HostedRow row, string title, string? login, ChecksState? checks, HostingKind kind)
    {
        string noun = row.Item is HostedItem.Issue ? "Issue" : kind.PullRequestNoun;
        var parts = new List<string> { $"{noun} {row.Number.ToString(CultureInfo.InvariantCulture)}", title };
        if (login is not null)
            parts.Add("by " + login);
        if (row.IsDraft)
            parts.Add("draft");
        if (checks is { } state)
            parts.Add(ChecksText(state));
        return string.Join(", ", parts);
    }

    private static string ChecksText(ChecksState state) => state switch
    {
        ChecksState.Success => "checks passed",
        ChecksState.Failure => "checks failed",
        _ => "checks running",
    };

    // The other cards

    /// <summary>Without a connected account: what is missing, and the button to Settings › Integrations
    /// (ConnectGitHubCard). <paramref name="account"/>: the profile's account whose token is not stored; null for
    /// none. <paramref name="host"/>: <see cref="HostedRemoteHost"/>.</summary>
    private Border ConnectCard(HostingAccount? account, string? host)
    {
        var body = new StackPanel { Spacing = 8 };
        string? provider = account is null ? null : HostingStore.ProviderName(account);
        body.Children.Add(BodyMedium(provider is null ? "Connect an account" : "Reconnect " + provider));
        string detail = account is null
            ? "Pull requests and issues of this repository show here once this tab's profile has an account for "
                + (host ?? "its host") + "."
            : $"The token of {DisplayText.Sanitize(account.Login)} on {DisplayText.Sanitize(account.Host)} is not in Windows Credential Manager.";
        body.Children.Add(Caption(detail));
        // Short, so it stays on one line in the narrow card: the host is in the text above it.
        Button button = SettingsRows.Button(account is null ? "Connect an account" : "Reconnect", prominent: true);
        button.HorizontalAlignment = HorizontalAlignment.Left;
        ToolTipService.SetToolTip(button, "Settings › Integrations");
        button.Click += (_, _) => _openIntegrations();
        body.Children.Add(button);
        return InfoCard(provider ?? "Integrations", ConnectGlyph, body);
    }

    /// <summary>No remote of the repo is on a connected account's host: says so, and why an ssh remote is not
    /// matched.</summary>
    private static Border NoRemoteCard((string Name, string Host)? sshHint)
    {
        var body = new StackPanel { Spacing = 4 };
        body.Children.Add(BodyMedium("No connected remote"));
        body.Children.Add(Caption("No remote of this repository has a connected account."));
        if (sshHint is { } hint)
        {
            body.Children.Add(Caption(
                $"{DisplayText.Sanitize(hint.Name)} uses SSH on {DisplayText.Sanitize(hint.Host)}: connect an account for that host in "
                + "Settings › Integrations. Host aliases from ~/.ssh/config are not matched to accounts."));
        }

        return InfoCard("Integrations", WarningGlyph, body);
    }

    /// <summary>An action that failed after its detail gave way to another one (PRActionErrorCard): the message and a
    /// dismiss button, which clears it in the store.</summary>
    private Border NoticeCard(string message)
    {
        Brush red = PaletteResources.Brush("DiffRemovedSignBrush");
        var grid = new Grid { ColumnSpacing = 8, Padding = new Thickness(8) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var icon = new FontIcon { Glyph = WarningGlyph, FontSize = 13, Foreground = red, Margin = new Thickness(4, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
        grid.Children.Add(icon);
        var text = new TextBlock
        {
            Text = message,
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        var dismiss = new Button
        {
            Content = new FontIcon { Glyph = DismissGlyph, FontSize = 11, Opacity = 0.6 },
            Width = 24,
            Height = 24,
            Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(12),
        };
        TabStrip.StyleButton(dismiss, _clear, _hover, _pressed);
        AutomationProperties.SetName(dismiss, "Dismiss the error");
        ToolTipService.SetToolTip(dismiss, "Dismiss");
        dismiss.Click += (_, _) =>
        {
            if (_session is { } session)
                session.Hosting.ActionNotice = null;
        };
        Grid.SetColumn(dismiss, 2);
        grid.Children.Add(dismiss);

        var card = new Border
        {
            Child = grid,
            Background = PaletteResources.Brush("SheetCardBrush"),
            BorderBrush = red,
            BorderThickness = new Thickness(1),
            CornerRadius = (CornerRadius)Application.Current.Resources["CardCornerRadius"],
        };
        AutomationProperties.SetName(card, message);
        return card;
    }

    /// <summary>A card that does not collapse: its icon and title, then <paramref name="content"/> (SectionCard without
    /// isExpanded).</summary>
    private static Border InfoCard(string title, string glyph, UIElement content)
    {
        var stack = new StackPanel();
        var header = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Height = PaletteResources.Double("CardHeaderHeight"),
            Padding = new Thickness(12, 0, 12, 0),
        };
        header.Children.Add(new FontIcon { Glyph = glyph, FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
        header.Children.Add(new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        stack.Children.Add(header);
        var body = new Border { Child = content, Padding = new Thickness(12, 0, 12, 12) };
        stack.Children.Add(body);
        var card = new Border
        {
            Child = stack,
            Background = PaletteResources.Brush("SheetCardBrush"),
            BorderBrush = PaletteResources.Brush("SheetCardBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = (CornerRadius)Application.Current.Resources["CardCornerRadius"],
        };
        AutomationProperties.SetName(card, title);
        return card;
    }

    private static SidebarCard CardRoot()
    {
        var root = new SidebarCard
        {
            Background = PaletteResources.Brush("SheetCardBrush"),
            BorderBrush = PaletteResources.Brush("SheetCardBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = (CornerRadius)Application.Current.Resources["CardCornerRadius"],
        };
        return root;
    }

    private static TextBlock BodyMedium(string text) =>
        new() { Text = text, FontSize = 13, FontWeight = FontWeights.Medium, TextWrapping = TextWrapping.Wrap };

    private static TextBlock Caption(string text) =>
        new() { Text = text, FontSize = 12, Opacity = 0.6, TextWrapping = TextWrapping.Wrap };

    // Words

    /// <summary>The list's title in the kind's words ("My MRs" on GitLab).</summary>
    internal static string Title(HostingList list, HostingKind kind) =>
        list == HostingList.Mine ? $"My {kind.ShortNoun}s" : list.Title;

    /// <summary>The list's empty text in the kind's words ("No open merge requests" on GitLab).</summary>
    private static string EmptyText(HostingList list, HostingKind kind) => list switch
    {
        HostingList.Mine => $"No open {kind.PullRequestsNoun.ToLowerInvariant()} of yours",
        HostingList.AllOpen => $"No open {kind.PullRequestsNoun.ToLowerInvariant()}",
        _ => list.EmptyText,
    };

    private static string Glyph(HostingList list) => list switch
    {
        HostingList.Mine => MineGlyph,
        HostingList.ReviewRequested => ReviewGlyph,
        HostingList.AllOpen => PullRequestGlyph,
        _ => IssueGlyph,
    };

    // Remotes

    /// <summary>The tab's remotes as last read, origin first, with their fetch URLs (one with no URL read is left
    /// out).</summary>
    private static List<HostingRemote> Remotes(RepoTabSession session)
    {
        var remotes = new List<HostingRemote>();
        foreach (string name in session.RemoteNames ?? [])
        {
            if (session.RemoteUrlOf(name) is { } url)
                remotes.Add(new HostingRemote(name, url));
        }

        return [.. remotes.Where(remote => remote.Name == "origin"), .. remotes.Where(remote => remote.Name != "origin")];
    }

    /// <summary>
    /// The host of the first https remote (origin first) whose URL names a hosted repository on a host the profile has
    /// no account for; null when none does (RepoSession.hostedRemoteHost). Never an ssh remote's host, which may be an
    /// SSH alias from ~/.ssh/config (<c>git@github.com-work:…</c>), nor a host the profile has an account on under
    /// another port.
    /// </summary>
    internal static string? HostedRemoteHost(Profile? profile, IReadOnlyList<HostingRemote> remotes)
    {
        var accountNames = new HashSet<string>(
            (profile?.Accounts ?? []).Select(account => HostName(account.Host)), StringComparer.Ordinal);
        return remotes.Where(remote => IsHttps(remote.Url))
            .Select(remote => HostedHost(remote.Url))
            .OfType<string>()
            .FirstOrDefault(host => !accountNames.Contains(HostName(host)));
    }

    /// <summary>The name and host of the first ssh remote (origin first) whose URL names a hosted repository; null
    /// when none does (RepoSession.sshRemoteHint).</summary>
    internal static (string Name, string Host)? SshRemoteHint(IReadOnlyList<HostingRemote> remotes)
    {
        foreach (HostingRemote remote in remotes)
        {
            if (!IsHttps(remote.Url) && HostedHost(remote.Url) is { } host)
                return (remote.Name, host);
        }

        return null;
    }

    /// <summary>The host of a remote URL whose path can name a hosted repository (at least two segments: GitHub's
    /// <c>owner/repo</c>, GitLab's <c>group/sub/project</c>); null otherwise.</summary>
    private static string? HostedHost(string url) =>
        RemoteUrl.Parse(url) is { Segments.Count: >= 2 } parsed ? parsed.Host : null;

    /// <summary>The URL starts with <c>https://</c>, ASCII letters in any case (Swift's <c>lowercased().hasPrefix</c>
    /// against an ASCII literal).</summary>
    private static bool IsHttps(string url)
    {
        const string prefix = "https://";
        if (url.Length < prefix.Length)
            return false;
        for (int index = 0; index < prefix.Length; index++)
        {
            char character = url[index];
            if (character is >= 'A' and <= 'Z')
                character = (char)(character + ('a' - 'A'));
            if (character != prefix[index])
                return false;
        }

        return true;
    }

    /// <summary><paramref name="host"/> without its <c>:port</c>, lowercase (ASCII).</summary>
    private static string HostName(string host)
    {
        int colon = host.IndexOf(':', StringComparison.Ordinal);
        string name = colon < 0 ? host : host[..colon];
        return string.Create(name.Length, name, (span, source) =>
        {
            for (int index = 0; index < source.Length; index++)
                span[index] = source[index] is >= 'A' and <= 'Z' ? (char)(source[index] + ('a' - 'A')) : source[index];
        });
    }
}
