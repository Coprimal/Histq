using Histq.App.Shell;
using Histq.App.Support;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Histq.App.Graph;

/// <summary>What a graph row stands for (GraphItem in App/Graph/GraphView.swift at 6fa6d40): the selection follows it
/// across loads.</summary>
internal enum GraphItemKind
{
    Wip,
    Stash,
    Commit,
    Worktree,
}

/// <param name="Id">The stash's or commit's hash, the worktree's path; "wip" for the WIP row.</param>
internal readonly record struct GraphItem(GraphItemKind Kind, string Id);

/// <summary>
/// Which rows the graph search (or the author filter) dims while it has matches (GraphDimming in
/// App/Graph/GraphSearchBar.swift at 6fa6d40): the commits that do not match, the stashes that do not match, and the WIP
/// and worktree rows; only for the snapshot of <paramref name="Generation"/> and the commits the search saw.
/// </summary>
/// <param name="Matched"><c>Matched[i]</c>: <c>Commits[i]</c> matches.</param>
/// <param name="MatchedStashes">The matching stashes, by hash.</param>
internal sealed record GraphDimming(int Generation, long RowCount, bool[] Matched, IReadOnlySet<string> MatchedStashes)
{
    /// <summary>
    /// The search's and the author filter's dimming as one (GraphDimming.merged at 52c12c9), for
    /// <paramref name="snapshot"/>: a side counts only when it was made for that snapshot. With one such side, that side;
    /// with both, a row is matched by both: <c>Matched</c> is their AND (a commit past a side's bitmap is one that side
    /// has not seen yet, matched there) and <c>MatchedStashes</c> their intersection.
    /// </summary>
    public static GraphDimming? Merged(GraphDimming? search, GraphDimming? author, RepoSnapshot? snapshot)
    {
        bool searchFits = Fits(search, snapshot);
        bool authorFits = Fits(author, snapshot);
        if (!searchFits || !authorFits)
            return authorFits ? author : search ?? author;
        bool[] searched = search!.Matched;
        bool[] authored = author!.Matched;
        var matched = new bool[Math.Max(searched.Length, authored.Length)];
        for (int i = 0; i < matched.Length; i++)
            matched[i] = (i >= searched.Length || searched[i]) && (i >= authored.Length || authored[i]);
        IReadOnlySet<string> stashes = search.MatchedStashes.Where(author.MatchedStashes.Contains)
            .ToHashSet(StringComparer.Ordinal);
        return search with { Matched = matched, MatchedStashes = stashes };
    }

    private static bool Fits(GraphDimming? dimming, RepoSnapshot? snapshot) =>
        dimming is not null && snapshot is not null && dimming.Generation == snapshot.Generation
        && dimming.RowCount == snapshot.RowCount;
}

/// <summary>Which worktrees reach each commit (<see cref="WorktreeReach.Masks"/>, by commit index) and this worktree's
/// bit: a commit only other worktrees reach is faded with its lines.</summary>
internal sealed record WorktreeFade(ulong[] Masks, ulong Head);

/// <summary>The commits HEAD (<paramref name="Head"/>) reaches in the log of load <paramref name="LogGeneration"/>
/// (HeadReachMap in App/Repo/RepoSession.swift at 52c12c9): a Shift press on the checked-out branch keeps them.</summary>
internal sealed record HeadReachMap(HeadReach Reach, string? Head, int LogGeneration)
{
    /// <summary>It was computed for <paramref name="snapshot"/>'s log and <paramref name="head"/>.</summary>
    public bool IsFor(RepoSnapshot snapshot, string? head) =>
        LogGeneration == snapshot.Generation && Reach.Count == snapshot.Commits.Count
        && string.Equals(Head, head, StringComparison.Ordinal);
}

/// <summary>What a <see cref="GraphView"/> shows: a log snapshot, the repo's worktrees (another worktree's WIP row
/// shows its name and change counts), with graphFadeOtherWorktrees on which commits fade, and the commits' badges by
/// hash (<see cref="RefBadge.For"/>; none while the refs are not read). The sidebar reads the same data: the refs the
/// badges were made from (null while not read), and whether the worktree list was read yet.</summary>
internal sealed record GraphData(
    RepoSnapshot Snapshot, IReadOnlyList<WorktreeInfo> Worktrees, WorktreeFade? Fade,
    IReadOnlyDictionary<string, RefBadge[]>? Badges = null, Refs? Refs = null, bool WorktreesRead = false);

/// <summary>
/// The commit graph with its columns (ported from GraphView and GraphTableController, App/Graph/GraphView.swift at
/// 6fa6d40): the column titles over the rows, which <see cref="GraphCanvas"/> draws. The rows are the WIP row (when the
/// working tree has changes), a WIP row per other worktree with changes (labeled with its folder's name, grey and
/// faded), the stash rows, then the commits, as <see cref="RepoSnapshot.EntryAt"/> lays them.
/// <para>
/// Columns: their widths and the shown text columns are the app's (<see cref="WindowManager.GraphColumns"/>, the
/// graphColumnWidths and graphShow* preferences); the message column takes what the others leave, else the last shown
/// one; the graph column shows the width the user wants within the log's lanes. A drag of a title's right edge resizes
/// its column (the one right of the message column, and those after it, trade width with their right neighbour, as on
/// the Mac) and its end saves the widths for every graph; the header's context menu shows or hides the message, author
/// and date columns. Widths are set only from SizeChanged, pointer and settings events, never from a layout pass.
/// </para>
/// <para>
/// A new snapshot keeps the selected item (wip, stash, commit, worktree) selected wherever its row moved, and the top
/// rows on screen where they were (a new WIP row shows when the list was at its top). A right click on a row (or the
/// menu key on the selected one) asks for its menu (<see cref="RowMenuRequested"/>, <see cref="GraphMenus"/>; on a
/// badge, with that badge: its ref's menu), a double-click on a badge asks to activate it
/// (<see cref="BadgeActivated"/>); under
/// the rows the footer (<see cref="GraphFooter"/>) holds the author picker (<see cref="Authors"/>: the other authors'
/// rows dim, the branches without the author's commits fade, merged with the search's dimming) and, while branches are
/// left out, a chip that says how many and shows them all (<see cref="ShowVisibility"/>). Resting the pointer on a
/// lane line for 150 ms arms it (drawn bold); a click on it focuses it, fading every row, line and badge off it, and a
/// second click or Esc brings them back (<see cref="ClearLineFocus"/>). The selected commit's branches have their badges
/// lit. The row density, the lane palette, the date format, the avatar mode and the authors' emojis follow
/// <see cref="WindowManager.GraphLookChanged"/> live; a row's UI Automation name ends with its author's emoji when its
/// avatar shows one. Several rows can be selected (Ctrl and Shift presses on the canvas):
/// <see cref="SelectedItems"/> holds them in graph order, another worktree's row left out among several (it is a
/// selection alone, as on the Mac), and they stay selected across loads. A Shift press on the checked-out branch keeps
/// only its rows (<see cref="HeadRange"/>, with the session's <see cref="HeadReach"/>). Not ported yet: the lit
/// worktree following the selection (this worktree's always is), the Open Worktree pill, the text size, and the scroll
/// position of a tab whose layout was unmounted (a kept layout keeps its own).
/// </para>
/// </summary>
public sealed partial class GraphView : UserControl
{
    private readonly WindowManager _manager;
    private GraphDateFormatter _dates;
    private string _dateFormat;
    private readonly Dictionary<GraphColumn, GraphColumnHeader> _headers = [];

    private GraphColumnSettings _settings;
    private Dictionary<GraphColumn, double> _widths;
    private GraphColumnLayout? _layout;
    private double _layoutWidth = -1;
    private int _logLanes;

    private static readonly IReadOnlySet<string> NoBranches = System.Collections.Frozen.FrozenSet<string>.Empty;

    private static readonly IReadOnlyDictionary<string, PullRequestChip> NoPullRequests =
        System.Collections.Frozen.FrozenDictionary<string, PullRequestChip>.Empty;

    /// <summary>The open pull requests by remote branch (<see cref="SetPullRequests"/>): their chips on the
    /// badges.</summary>
    private IReadOnlyDictionary<string, PullRequestChip> _pullRequests = NoPullRequests;

    private SnapshotSource? _source;
    private GraphItem? _selected;

    /// <summary>The selected rows' items in graph order while several are (another worktree's row left out); empty for
    /// one or none (<see cref="_selected"/>).</summary>
    private List<GraphItem> _items = [];

    /// <summary>The search's dimming (<see cref="SetDimming"/>); the shown one is merged with the author filter's.</summary>
    private GraphDimming? _dimming;
    private readonly GraphAuthorFilter _authors;

    /// <summary>The branches left out (<see cref="ShowVisibility"/>): the footer shows while any is.</summary>
    private (int Hidden, bool Solo) _leftOut;

    /// <summary>The log and refs whose branch claims are being computed, and that run's cancellation.</summary>
    private (RepoSnapshot Snapshot, Refs Refs)? _claimsKey;
    private CancellationTokenSource? _claimsCancel;

    /// <summary>The dragged title's column, where the drag began (view X), the widths and layout then.</summary>
    private (GraphColumn Column, GraphColumnGrip Grip, double StartX, Dictionary<GraphColumn, double> Widths,
        GraphColumnLayout Layout)? _drag;

    private bool _released;

    /// <summary>The armed and the focused line (<see cref="LineFocus"/>), read by every source.</summary>
    private readonly LineFocus _lines = new();

    /// <summary>The hashes of the commits the armed and the focused line were armed from: a new log finds them
    /// again.</summary>
    private string? _armedAnchor;
    private string? _focusedAnchor;

    /// <summary>The line owner under the pointer whose dwell runs (or whose line is armed), -1 for none; moving along
    /// the line hands the dwell on (<see cref="IsLineStep"/>).</summary>
    private int _pendingLineOwner = -1;

    /// <summary>The line to arm is being looked for off the UI thread, by the run <see cref="_armRun"/>: an older run's
    /// line is dropped.</summary>
    private bool _isArming;
    private int _armRun;

    /// <summary>The last run that looks for the focused line in a new log; an older run's line is dropped.</summary>
    private int _focusRun;

    /// <summary>The 150 ms dwell before the pending line arms; made once.</summary>
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _lineDwell;

    /// <summary>The pointer is on a node of the pending or the armed line (the last hover): no pointing hand
    /// there.</summary>
    private bool _isOnLineNode;

    /// <param name="name">The rows' name in UI Automation (the list of rows).</param>
    internal GraphView(WindowManager manager, string name)
    {
        _manager = manager;
        InitializeComponent();
        AutomationProperties.SetName(Rows, name);
        GraphLook look = manager.GraphLook;
        Rows.Metrics = look.Metrics.WithTextSize();
        Rows.Avatars = new AvatarRenderer(look.AvatarMode, look.AuthorEmojis, AvatarStore.Shared);
        AvatarStore.Shared.Changed += OnAvatarsChanged;
        _dateFormat = look.DateFormat;
        _dates = new GraphDateFormatter(_dateFormat);
        _settings = manager.GraphColumns;
        _widths = GraphColumns.Widths(_settings.EncodedWidths);

        foreach (GraphColumn column in GraphColumns.All)
        {
            HeaderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0) });
            var header = new GraphColumnHeader(column);
            Grid.SetColumn(header, (int)column);
            header.Grip.PointerPressed += OnGripPressed;
            header.Grip.PointerMoved += OnGripMoved;
            header.Grip.PointerReleased += OnGripReleased;
            header.Grip.PointerCaptureLost += OnGripCaptureLost;
            HeaderGrid.Children.Add(header);
            _headers[column] = header;
            TextScale.Apply(header);
        }

        Rows.RowSelected += OnRowSelected;
        Rows.RowsSelected += OnRowsSelected;
        Rows.RowContextRequested += OnRowContextRequested;
        Rows.BadgeDoubleTapped += OnBadgeDoubleTapped;
        Rows.BadgeDropped += OnBadgeDropped;
        Rows.PullRequestPressed += pull => PullRequestOpened?.Invoke(pull.Number);
        Rows.ContextRequested += OnRowsContextRequested;
        Rows.LineHovered += HoverLine;
        Rows.LinePressed = ToggleLineFocus;
        Rows.ShiftPressed = HeadRange;
        Rows.PreviewKeyDown += OnRowsPreviewKeyDown;
        _lineDwell = DispatcherQueue.CreateTimer();
        _lineDwell.Interval = TimeSpan.FromMilliseconds(150);
        _lineDwell.IsRepeating = false;
        _lineDwell.Tick += OnLineDwellTick;
        SizeChanged += (_, e) =>
        {
            if (e.NewSize.Width != e.PreviousSize.Width)
                ApplyLayout();
        };
        _manager.GraphColumnsChanged += OnGraphColumnsChanged;
        _manager.GraphLookChanged += OnGraphLookChanged;
        TextScale.Changed += OnTextScaleChanged;
        _authors = new GraphAuthorFilter(DispatcherQueue);
        Footer.Attach(_authors);
        _authors.Changed += UpdateFooter;
        _authors.DimmingChanged += ApplyDimming;
    }

    /// <summary>A row's menu is asked for (a right click, which selected it; the menu key or Shift+F10 on the selected
    /// one): its item, where in <see cref="Canvas"/> the menu opens (null: at the row) and the badge right-clicked
    /// (null: the row's own menu). UI thread.</summary>
    internal event Action<GraphItem, Windows.Foundation.Point?, RefBadge?>? RowMenuRequested;

    /// <summary>A badge was double-clicked: its row's item and the badge (the first click selected the row). UI
    /// thread.</summary>
    internal event Action<GraphItem, RefBadge>? BadgeActivated;

    /// <summary>A click on a badge's pull request chip, with its number (the Mac's onOpenPullRequest): the row's
    /// selection is left alone. UI thread.</summary>
    internal event Action<int>? PullRequestOpened;

    /// <summary>The visibility chip's Show All was clicked. UI thread.</summary>
    internal event Action? ShowAllRequested;

    /// <summary>The footer showed or hid (<see cref="FooterHeight"/>). UI thread.</summary>
    internal event Action? FooterChanged;

    /// <summary>The commits HEAD reaches in the shown log (the tab session's <see cref="HeadReachMap"/>), read at a Shift
    /// press; null, or a map for another log or HEAD, while it is computed.</summary>
    internal Func<HeadReachMap?>? HeadReach { get; set; }

    /// <summary>The graph's author filter (Filter by This Author, the footer's picker).</summary>
    internal GraphAuthorFilter Authors => _authors;

    /// <summary>What the footer takes of the graph's bottom: its fixed height while shown, else 0.</summary>
    internal double FooterHeight => Footer.Visibility == Visibility.Visible ? GraphFooter.FooterHeight : 0;

    /// <summary>The user selected a row or changed a selection of several (<see cref="SelectedItems"/>), or the
    /// selected rows changed in new data: the selected item (of several, the last one pressed), null for none. UI
    /// thread.</summary>
    internal event Action<GraphItem?>? SelectionChanged;

    /// <summary>The selected row's item (of several, the last one pressed); null for none.</summary>
    internal GraphItem? SelectedItem => _selected;

    /// <summary>The row a plain selection moves to when new data drops the selected row (the repo layout's port of
    /// dropVanishedSelection): given the item gone and the data shown, the item to select instead (used when it has a
    /// row), or null to leave nothing selected. Unset: nothing is selected.</summary>
    internal Func<GraphItem, GraphData, GraphItem?>? ReplaceVanished { get; set; }

    /// <summary>The selected rows' items in graph order (another worktree's row left out among several): one or none
    /// for a plain selection.</summary>
    internal IReadOnlyList<GraphItem> SelectedItems =>
        _items.Count > 0 ? _items : _selected is { } item ? [item] : [];

    /// <summary>A new snapshot (or other data) is shown. UI thread.</summary>
    internal event Action<GraphData>? DataChanged;

    /// <summary>What the graph shows; null before the first data.</summary>
    internal GraphData? Data => _source?.Data;

    /// <summary>The rows' canvas (the probes press its rows).</summary>
    internal GraphCanvas Canvas => Rows;

    /// <summary>The row of <paramref name="item"/> in the shown data; -1 when it is not there.</summary>
    internal long RowOf(GraphItem item) => _source?.RowOf(item) ?? -1;

    /// <summary>The item of <paramref name="row"/>; null outside the rows.</summary>
    internal GraphItem? ItemAt(long row) => _source?.ItemAt(row);

    /// <summary>
    /// Selects <paramref name="item"/>'s row as a click does (<see cref="SelectionChanged"/> is raised when it is another
    /// row than the selected one) and scrolls it to the middle when it is not wholly in view above
    /// <paramref name="bottomInset"/> epx (the open search bar); false when the item has no row.
    /// </summary>
    internal bool Select(GraphItem item, double bottomInset = 0)
    {
        long row = RowOf(item);
        if (row < 0)
            return false;
        Rows.SelectByUser(row);
        Rows.CenterIfHidden(row, bottomInset);
        return true;
    }

    /// <summary>
    /// The footer's chip while branches are left out (GraphVisibilityChip): "2 hidden · Show All", "Solo · Show All" or
    /// both; hidden for none. Its UI Automation name is its text.
    /// </summary>
    internal void ShowVisibility(int hidden, bool solo)
    {
        _leftOut = (hidden, solo);
        string summary = string.Join(" · ", new[]
        {
            hidden > 0 ? hidden.ToString(System.Globalization.CultureInfo.InvariantCulture) + " hidden" : null,
            solo ? "Solo" : null,
        }.OfType<string>());
        Visibility shown = summary.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!string.Equals(VisibilitySummary.Text, summary, StringComparison.Ordinal))
        {
            VisibilitySummary.Text = summary;
            AutomationProperties.SetName(VisibilityChip, summary + " · Show All");
        }

        if (VisibilityChip.Visibility != shown)
            VisibilityChip.Visibility = shown;
        UpdateFooter();
    }

    /// <summary>The footer shows while it has something to show (<see cref="GraphFooter.IsShown"/>).</summary>
    private void UpdateFooter()
    {
        Visibility shown = GraphFooter.IsShown(_leftOut.Hidden, _leftOut.Solo, _authors)
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (Footer.Visibility == shown)
            return;
        Footer.Visibility = shown;
        FooterChanged?.Invoke();
    }

    private void OnVisibilityChipClick(object sender, RoutedEventArgs e) => ShowAllRequested?.Invoke();

    private void OnRowContextRequested(long row, Windows.Foundation.Point position, RefBadge? badge)
    {
        if (ItemAt(row) is { } item)
            RowMenuRequested?.Invoke(item, position, badge);
    }

    private void OnBadgeDoubleTapped(long row, RefBadge badge)
    {
        if (ItemAt(row) is { } item)
            BadgeActivated?.Invoke(item, badge);
    }

    /// <summary>
    /// A branch badge dropped on another (GraphView.swift acceptDrop 2242-2254 at d4ecc67): the drop menu
    /// (<see cref="Sidebar.RefMenus.Drop"/>: Merge, Rebase, Fast-forward, Create Pull Request, each through its
    /// existing operation and confirm) opens where it was dropped, never an operation directly; none when it has no
    /// entry (a ref gone since the drag began). UI thread.
    /// </summary>
    private void OnBadgeDropped(
        long sourceRow, RefBadge source, long targetRow, RefBadge target, Windows.Foundation.Point at)
    {
        if (_released || GraphMenus.HostOf(this) is not { } host
            || Sidebar.RefMenus.RefOf(source) is not { } from || Sidebar.RefMenus.RefOf(target) is not { } to)
        {
            return;
        }

        Sidebar.RefMenus.MenuRef dragged = new(from.Kind, from.Name);
        Sidebar.RefMenus.MenuRef onto = new(to.Kind, to.Name);
        Microsoft.UI.Xaml.Controls.MenuFlyout? menu =
            Sidebar.RefMenus.Build(actions => Sidebar.RefMenus.Drop(dragged, onto, host, actions));
        menu?.ShowAt(Rows, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = at });
    }

    /// <summary>The menu key or Shift+F10 (no pointer position): the selected row's menu (of several, the last one
    /// pressed), its row scrolled into view first. A pointer's right click and a touch long-press are
    /// <see cref="GraphCanvas.RowContextRequested"/>.</summary>
    private void OnRowsContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (e.TryGetPosition(Rows, out _))
            return;
        e.Handled = true;
        if (_selected is not { } item)
            return;
        Rows.ScrollIntoView(RowOf(item));
        RowMenuRequested?.Invoke(item, null, null);
    }

    /// <summary>
    /// The graph's table keys from the live bindings (ported from GraphView.swift handleShortcut at d4ecc67): Next /
    /// Previous Commit (j / k by default) move the selection one row, clamped (the top row with none selected), First /
    /// Last Commit (Ctrl+Up / Ctrl+Down) select the first / last row; each scrolls it into view through the usual
    /// selection report. Before the rows' own keys (Up and Down there take no modifier), so a bare letter is used here;
    /// a move key is taken even at the end of the rows. Stage File / Unstage File are the WIP lists' keys on Windows.
    /// </summary>
    private void OnRowsPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (Accelerators.ComboOf(e.Key) is not { } combo)
            return;
        ShortcutBindings bindings = _manager.Shortcuts.Bindings;
        long selected = Rows.SelectedRow;
        long last = Rows.RowCount - 1;
        long row;
        if (bindings.Combos(ShortcutCommand.NextCommit).Contains(combo))
            row = selected < 0 ? 0 : selected + 1;
        else if (bindings.Combos(ShortcutCommand.PreviousCommit).Contains(combo))
            row = selected < 0 ? 0 : selected - 1;
        else if (bindings.Combos(ShortcutCommand.FirstCommit).Contains(combo))
            row = 0;
        else if (bindings.Combos(ShortcutCommand.LastCommit).Contains(combo))
            row = last;
        else
            return;
        e.Handled = true;
        if (last < 0)
            return;
        long target = Math.Clamp(row, 0, last);
        Rows.SelectByUser(target);
        Rows.ScrollIntoView(target);
    }

    /// <summary>The row density, the lane colors, the date format, the avatar mode or an author's emoji changed
    /// (<see cref="WindowManager.GraphLook"/>): the rows take the new height (the graph column its width) and palette,
    /// a new date format their dates, and the avatars are drawn again. Outside a draw and a layout pass.</summary>
    private void OnGraphLookChanged(object? sender, EventArgs e)
    {
        if (_released)
            return;
        GraphLook look = _manager.GraphLook;
        if (!string.Equals(look.DateFormat, _dateFormat, StringComparison.Ordinal))
        {
            _dateFormat = look.DateFormat;
            _dates = new GraphDateFormatter(_dateFormat);
            if (_source is { } source)
                source.Dates = _dates;
        }

        Rows.Metrics = look.Metrics.WithTextSize();
        AvatarRenderer? old = Rows.Avatars;
        Rows.Avatars = new AvatarRenderer(look.AvatarMode, look.AuthorEmojis, AvatarStore.Shared);
        old?.Dispose();
        _layoutWidth = -1;
        ApplyLayout();
        Rows.Redraw();
    }

    /// <summary>The text size changed (<see cref="TextScale"/>, ported from GraphView.swift 1015 at d4ecc67): the rows
    /// take its fonts and, a short row, its height (the graph column its width), the column titles their size. UI
    /// thread.</summary>
    private void OnTextScaleChanged()
    {
        if (_released)
            return;
        Rows.Metrics = _manager.GraphLook.Metrics.WithTextSize();
        foreach (GraphColumnHeader header in _headers.Values)
            TextScale.Apply(header);
        _layoutWidth = -1;
        ApplyLayout();
        Rows.Redraw();
    }

    /// <summary>Real avatars arrived (<see cref="AvatarStore.Changed"/>, every tab's graph hears it): the authors drawn
    /// with their local avatar ask again at the next draw (a frame only draws what is loaded), and the rows redraw when
    /// one of them is in this graph's renderer (GraphView.avatarsChanged at 76522de).</summary>
    private void OnAvatarsChanged(IReadOnlySet<string> identities)
    {
        if (!_released && Rows.Avatars is { } avatars && avatars.Forget(identities))
            Rows.Redraw();
    }

    /// <summary>
    /// The open pull requests by remote branch (the tab's <see cref="HostingStore.BranchPullRequests"/>, the Mac's
    /// GraphView.pullRequests): a local branch's badge shows its upstream's chip, a remote branch's badge its own. The
    /// store swaps its map only when its entries change, so the same map again (every quiet poll) does nothing; another
    /// one drops the shown rows' texts (each row's badges get their chips again when it is next drawn) and redraws,
    /// with no new layout. UI thread.
    /// </summary>
    internal void SetPullRequests(IReadOnlyDictionary<string, PullRequestChip>? pullRequests)
    {
        pullRequests ??= NoPullRequests;
        if (ReferenceEquals(pullRequests, _pullRequests))
            return;
        _pullRequests = pullRequests;
        if (_released || _source is not { } source)
            return;
        source.PullRequests = pullRequests;
        Rows.Redraw();
    }

    /// <summary>The search's dimming (null: none), kept for the snapshot it was made for. While it has matches, the
    /// lines, nodes and badges of the branches without a match fade too, once the branch claims are in.</summary>
    internal void SetDimming(GraphDimming? dimming)
    {
        _dimming = dimming;
        ApplyDimming();
    }

    /// <summary>The shown source takes the search's and the author filter's dimming merged
    /// (<see cref="GraphDimming.Merged"/>), and the rows are drawn again.</summary>
    private void ApplyDimming()
    {
        if (_released || _source is not { } source)
            return;
        source.Dimming = GraphDimming.Merged(_dimming, _authors.Dimming, source.Data.Snapshot);
        if (source.Dimming is not null)
            EnsureClaims();
        Rows.Redraw();
    }

    /// <summary>
    /// Computes which branch each commit of the shown snapshot is on (<see cref="BranchAttribution.Claims"/>, from the
    /// refs less the hidden ones) off the UI thread, unless the shown source has them or they are on their way; a newer
    /// run cancels this one. Nothing while the refs are not read. UI thread.
    /// </summary>
    private void EnsureClaims()
    {
        if (_released || _source is not { Claims: null } source || source.Data.Refs is not { } refs)
            return;
        RepoSnapshot snapshot = source.Data.Snapshot;
        if (_claimsKey is { } key && key.Snapshot.HasSameCommits(snapshot) && ReferenceEquals(key.Refs, refs))
            return;
        StopClaims();
        var cancel = new CancellationTokenSource();
        CancellationToken ct = cancel.Token;
        _claimsCancel = cancel;
        _claimsKey = (snapshot, refs);
        Microsoft.UI.Dispatching.DispatcherQueue dispatcher = DispatcherQueue;
        _ = Task.Run(() =>
        {
            try
            {
                IReadOnlySet<string> hidden = snapshot.Filter.Hidden;
                Refs shown = hidden.Count == 0
                    ? refs
                    : refs with
                    {
                        LocalBranches = [.. refs.LocalBranches.Where(branch => !hidden.Contains(branch.RefName))],
                        RemoteBranches = [.. refs.RemoteBranches.Where(branch => !hidden.Contains(branch.RefName))],
                    };
                (IReadOnlyList<string> names, int[] claims) = BranchAttribution.Claims(snapshot, shown, ct);
                // A cancelled run's claims are partial.
                var found = new BranchClaims(claims, names);
                if (!ct.IsCancellationRequested)
                    dispatcher.TryEnqueue(() => AdoptClaims(snapshot, refs, found));
            }
            catch (Exception error)
            {
                System.Diagnostics.Debug.WriteLine($"GraphView: branch claims failed: {error.Message}");
            }
        }, CancellationToken.None);
    }

    /// <summary>The claims of <paramref name="snapshot"/>'s commits and <paramref name="refs"/> are in: the shown source
    /// takes them when it still shows the same commits and refs, and the rows are drawn again.</summary>
    private void AdoptClaims(RepoSnapshot snapshot, Refs refs, BranchClaims claims)
    {
        if (_claimsKey is not { } key || !key.Snapshot.HasSameCommits(snapshot) || !ReferenceEquals(key.Refs, refs))
            return;
        StopClaims();
        if (_released || _source is not { } source || !source.Data.Snapshot.HasSameCommits(snapshot)
            || !ReferenceEquals(source.Data.Refs, refs))
        {
            return;
        }

        source.Claims = claims;
        UpdateLitBranches();
        Rows.Redraw();
    }

    /// <summary>
    /// Lights the badges of the branches that hold the one selected commit (refreshLitBranches in
    /// App/Graph/GraphView.swift at fa39b0c): its own branch badges, else the branch it is on (the claims, computed on
    /// first need). Only on a selection, data or claims change; the canvas redraws, no row text is made again.
    /// </summary>
    private void UpdateLitBranches()
    {
        IReadOnlySet<string> lit = WantedLitBranches();
        if (!lit.SetEquals(Rows.LitBranches))
            Rows.LitBranches = lit;
    }

    private IReadOnlySet<string> WantedLitBranches()
    {
        // Only for one selected commit, as on the Mac.
        if (_items.Count > 0 || _source is not { } source || _selected is not { Kind: GraphItemKind.Commit } item
            || !source.Data.Snapshot.CommitIndex.TryGetValue(item.Id, out int index))
        {
            return NoBranches;
        }

        if (source.Data.Badges?.GetValueOrDefault(item.Id) is { } badges)
        {
            HashSet<string>? own = null;
            foreach (RefBadge badge in badges)
            {
                if (badge.Kind == RefBadgeKind.Branch)
                    (own ??= new HashSet<string>(StringComparer.Ordinal)).Add(badge.Name);
            }

            if (own is not null)
                return own;
        }

        if (source.Claims is not { } claims)
        {
            EnsureClaims();
            return NoBranches;
        }

        return index < claims.Claims.Length && claims.Claims[index] is >= 0 and var claim
            ? new HashSet<string>(StringComparer.Ordinal) { claims.Names[claim] }
            : NoBranches;
    }

    /// <summary>Cancels the claims run in flight, if any.</summary>
    private void StopClaims()
    {
        _claimsCancel?.Cancel();
        _claimsCancel?.Dispose();
        _claimsCancel = null;
        _claimsKey = null;
    }

    /// <summary>
    /// Shows <paramref name="data"/>: the selected item stays selected where its row is now (none when it is gone), and
    /// unless the list was at its top, the first row on screen that is still there stays where it was. UI thread.
    /// </summary>
    internal void Show(GraphData data)
    {
        if (_released)
            return;
        SnapshotSource? old = _source;
        (long Row, GraphItem Item)[] anchor = [];
        bool atTop = Rows.FirstRow == 0 && Rows.PixelInRow == 0;
        if (old is not null && !atTop)
        {
            // The rows on screen; only the top one while the canvas has no height (a hidden tab).
            long first = Rows.FirstRow;
            long last = Math.Max(first, Rows.LastVisibleRow);
            anchor = Enumerable.Range(0, (int)(last - first + 1))
                .Select(i => (Row: first + i, Item: old.ItemAt(first + i)))
                .Where(pair => pair.Item is not null)
                .Select(pair => (pair.Row, pair.Item!.Value))
                .ToArray();
        }

        var source = new SnapshotSource(
            data, _dates, commit => Rows.Avatars?.EmojiOf(commit.AuthorEmail, commit.AuthorName), _lines)
        {
            Dimming = GraphDimming.Merged(_dimming, _authors.Dimming, data.Snapshot),
            PullRequests = _pullRequests,
        };
        // Data with the same commits and refs (a new status or new worktrees, say) keeps their claims.
        if (old?.Claims is { } claims && old.Data.Snapshot.HasSameCommits(data.Snapshot)
            && ReferenceEquals(old.Data.Refs, data.Refs))
        {
            source.Claims = claims;
        }

        _source = source;
        LineLogChanged(old?.Data.Snapshot, data.Snapshot);
        // The author filter marks the new snapshot (a later page of the same load keeps its marks meanwhile).
        _authors.LogDidChange(data.Snapshot);
        if (source.Dimming is not null)
            EnsureClaims();
        RepoSnapshot snapshot = data.Snapshot;
        // A load's first pages may need fewer lanes than the whole log: the column keeps the last log's until the load
        // completes, so it does not narrow and widen again on every refresh.
        _logLanes = snapshot.IsComplete ? snapshot.Lanes : Math.Max(snapshot.Lanes, _logLanes);
        double pixel = Rows.PixelInRow;
        long top = Rows.FirstRow;
        // The Shift anchor follows its item to its new row, as the selection does.
        GraphItem? anchorItem = old?.ItemAt(Rows.AnchorRow);
        Rows.SetSource(source);
        foreach ((long row, GraphItem item) in anchor)
        {
            if (source.RowOf(item) is >= 0 and var moved)
            {
                Rows.ScrollTo(top + (moved - row), pixel);
                break;
            }
        }

        bool changed = _items.Count > 0 ? KeepItems(source) : KeepSelected(source, data);
        Rows.SetAnchor(anchorItem is { } anchored ? source.RowOf(anchored) : -1);
        UpdateLitBranches();
        ApplyLayout();
        DataChanged?.Invoke(data);
        if (changed)
            SelectionChanged?.Invoke(_selected);
    }

    /// <summary>The selected item where its row is now in <paramref name="source"/>; when it is gone (true), the item
    /// <see cref="ReplaceVanished"/> gives for <paramref name="data"/> if it has a row, else none.</summary>
    private bool KeepSelected(SnapshotSource source, GraphData data)
    {
        long selected = _selected is { } wanted ? source.RowOf(wanted) : -1;
        if (selected < 0 && _selected is { } gone && ReplaceVanished?.Invoke(gone, data) is { } next
            && source.RowOf(next) is >= 0 and var row)
        {
            _selected = next;
            Rows.Select(row);
            return true;
        }

        bool lost = selected < 0 && _selected is not null;
        if (selected < 0)
            _selected = null;
        Rows.Select(selected);
        return lost;
    }

    /// <summary>The selected items where their rows are now in <paramref name="source"/>, those gone left out (one left
    /// is a plain selection of it); true when any is gone.</summary>
    private bool KeepItems(SnapshotSource source)
    {
        var kept = new List<GraphItem>(_items.Count);
        var rows = new List<long>(_items.Count);
        long[] moved = source.RowsOf(_items);
        for (int i = 0; i < moved.Length; i++)
        {
            if (moved[i] >= 0)
            {
                kept.Add(_items[i]);
                rows.Add(moved[i]);
            }
        }

        bool changed = kept.Count != _items.Count;
        if (kept.Count < 2)
        {
            _items = [];
            _selected = kept.Count == 1 ? kept[0] : null;
            Rows.Select(kept.Count == 1 ? rows[0] : -1);
            return changed;
        }

        // Graph order may change (a reload re-sorts by date): the items follow their rows.
        int[] order = [.. Enumerable.Range(0, kept.Count).OrderBy(i => rows[i])];
        _items = [.. order.Select(i => kept[i])];
        GraphItem primary = _selected is { } wanted && kept.Contains(wanted) ? wanted : _items[0];
        _selected = primary;
        Rows.SelectRows(source.RowOf(primary), rows);
        return changed;
    }

    /// <summary>The graph is gone for good (its repo layout was unmounted): stops following the settings and releases
    /// its canvas. UI thread, outside a layout pass.</summary>
    internal void Release()
    {
        if (_released)
            return;
        _released = true;
        _lineDwell.Stop();
        _lineDwell.Tick -= OnLineDwellTick;
        StopArming();
        FocusLine(null, null, null);
        _manager.GraphColumnsChanged -= OnGraphColumnsChanged;
        _manager.GraphLookChanged -= OnGraphLookChanged;
        TextScale.Changed -= OnTextScaleChanged;
        AvatarStore.Shared.Changed -= OnAvatarsChanged;
        _authors.Release();
        StopClaims();
        _source = null;
        Rows.Release();
        Rows.Avatars?.Dispose();
        Rows.Avatars = null;
    }

    private void OnRowSelected(long row)
    {
        _items = [];
        _selected = row >= 0 ? _source?.ItemAt(row) : null;
        UpdateLitBranches();
        SelectionChanged?.Invoke(_selected);
    }

    /// <summary>
    /// A Shift press (without Ctrl) on <paramref name="row"/>, before it selects (headRange in App/Graph/GraphView.swift
    /// at 52c12c9): on the checked-out branch (a commit HEAD reaches, or the WIP row), and when the rows selected before
    /// it are that branch's too, the range keeps only that branch's rows; the commits of other branches between, by
    /// date, and the other synthetic rows are left out. Else null: the whole range. The commits come from HEAD's reach
    /// (<see cref="HeadReach"/>); until it is ready for this log and HEAD, it is found here, for the press.
    /// </summary>
    private Predicate<long>? HeadRange(long row)
    {
        if (_source is not { } source || source.Data.Refs?.Head.Commit is not { } head)
            return null;
        RepoSnapshot snapshot = source.Data.Snapshot;
        if (!snapshot.CommitIndex.ContainsKey(head))
            return null;
        // The full name: here HeadReach is the property.
        Histq.Core.HeadReach reach = HeadReach?.Invoke() is { } map && map.IsFor(snapshot, head)
            ? map.Reach
            : Histq.Core.HeadReach.Of(snapshot, head);

        bool IsOnHead(long r) => snapshot.CommitIndexAt(r) is >= 0 and var index
            ? reach.Contains(index)
            : snapshot.EntryAt(r) is { Synthetic.Kind: GraphSyntheticRowKind.Wip };

        bool before = Rows.SelectedRows.Count > 0
            ? Rows.SelectedRows.All(IsOnHead)
            : Rows.SelectedRow < 0 || IsOnHead(Rows.SelectedRow);
        return IsOnHead(row) && before ? IsOnHead : null;
    }

    /// <summary>A Ctrl or Shift press changed a selection of several rows: their items in graph order, another
    /// worktree's row left out (it is a selection alone); one item left is a plain selection of it.</summary>
    private void OnRowsSelected()
    {
        if (_source is not { } source)
            return;
        long[] rows = [.. Rows.SelectedRows];
        Array.Sort(rows);
        GraphItem?[] all = source.ItemsAt(rows);
        var items = new List<GraphItem>(rows.Length);
        var itemRows = new List<long>(rows.Length);
        for (int i = 0; i < rows.Length; i++)
        {
            if (all[i] is { Kind: not GraphItemKind.Worktree } item)
            {
                items.Add(item);
                itemRows.Add(rows[i]);
            }
        }

        GraphItem? primary = source.ItemAt(Rows.SelectedRow);
        if (items.Count < 2)
        {
            _items = [];
            _selected = items.Count == 1 ? items[0] : primary;
        }
        else
        {
            _items = items;
            _selected = primary is { Kind: not GraphItemKind.Worktree } ? primary : items[^1];
        }

        // Another worktree's row among several is left out of the selection, on the canvas too (the Mac's table follows
        // the session's selection, which leaves it out); the anchor stays where it was.
        if (items.Count > 0 && items.Count != rows.Length && _selected is { } kept)
        {
            long anchor = Rows.AnchorRow;
            Rows.SelectRows(source.RowOf(kept), itemRows);
            Rows.SetAnchor(anchor);
        }

        UpdateLitBranches();
        SelectionChanged?.Invoke(_selected);
    }

    // Line focus (GraphView.swift at 52c12c9)

    /// <summary>
    /// The pointer is on <paramref name="hit"/> (<see cref="GraphLineHit.None"/>: it left, pressed, dragged or
    /// scrolled): the line under it arms after 150 ms on it (<see cref="LaneLine"/>), bold and clickable. Moving along
    /// the same line keeps the dwell running (it passes from one commit's segments to the next one's,
    /// <see cref="IsLineStep"/>), and so does crossing one of the line's own nodes, where the armed line stays armed but
    /// a press selects the row (no pointing hand). Another line or off the lines disarms it and starts over.
    /// </summary>
    private void HoverLine(GraphLineHit hit)
    {
        int line = hit.Line, node = hit.Node, pending = _pendingLineOwner;
        HashSet<int>? armed = _lines.Armed;
        _isOnLineNode = false;
        // Off the lines with nothing pending nor armed (most moves and every scroll step): nothing to stop.
        if (line < 0 && node < 0 && pending < 0 && armed is null)
        {
            Rows.ShowsLineHand = false;
            return;
        }

        if (line >= 0 && armed?.Contains(line) == true)
        {
            Rows.ShowsLineHand = true;
            return;
        }

        if (line >= 0 && (line == pending || (armed is null && pending >= 0 && IsLineStep(pending, line))))
        {
            _pendingLineOwner = line;
            Rows.ShowsLineHand = false;
            return;
        }

        if (node >= 0 && (armed?.Contains(node) == true
                          || (pending >= 0 && (pending == node || IsLineStep(pending, node)))))
        {
            _isOnLineNode = true;
            Rows.ShowsLineHand = false;
            return;
        }

        _lineDwell.Stop();
        StopArming();
        _pendingLineOwner = line;
        Rows.ShowsLineHand = false;
        DisarmLine();
        if (line >= 0)
            _lineDwell.Start();
    }

    private void OnLineDwellTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args) => ArmLine();

    /// <summary>The dwell on the pending owner's line ended: its line, found off the UI thread, arms, with the pointing
    /// hand unless the pointer is on one of its nodes. Not when the pointer went to another line or off the lines
    /// meanwhile (<see cref="HoverLine"/>), or when a new log came (<see cref="LineLogChanged"/>).</summary>
    private void ArmLine()
    {
        int owner = _pendingLineOwner;
        if (_released || owner < 0 || _source is not { } source || owner >= source.Data.Snapshot.Commits.Count)
            return;
        RepoSnapshot snapshot = source.Data.Snapshot;
        _isArming = true;
        int run = ++_armRun;
        FindLine(owner, snapshot, line =>
        {
            if (run != _armRun)
                return;
            _isArming = false;
            // The pointer may have moved along the line.
            if (!line.Contains(_pendingLineOwner))
                return;
            _lines.Armed = line;
            _armedAnchor = snapshot.Commits[owner].Hash;
            Rows.ShowsLineHand = !_isOnLineNode;
            Rows.Redraw();
        });
    }

    /// <summary>The line that is being looked for does not arm.</summary>
    private void StopArming()
    {
        _armRun++;
        _isArming = false;
    }

    /// <summary>Finds the line through <c>Commits[index]</c> of <paramref name="snapshot"/> (<see cref="LaneLine"/>) off
    /// the UI thread, and hands it to <paramref name="found"/> on it: empty for no line.</summary>
    private void FindLine(int index, RepoSnapshot snapshot, Action<HashSet<int>> found)
    {
        Microsoft.UI.Dispatching.DispatcherQueue dispatcher = DispatcherQueue;
        _ = Task.Run(() =>
        {
            HashSet<int> line = [];
            try
            {
                line = LaneLine.Commits(index, snapshot);
            }
            catch (Exception error)
            {
                CrashLog.Recovered("GraphView lane line (not found)", error);
            }

            dispatcher.TryEnqueue(() => found(line));
        });
    }

    /// <summary><paramref name="a"/> and <paramref name="b"/> are next to each other on one line: one is the other's
    /// first parent, in the same lane. O(1).</summary>
    private bool IsLineStep(int a, int b)
    {
        if (_source is not { } source)
            return false;
        RepoSnapshot snapshot = source.Data.Snapshot;
        int count = snapshot.Commits.Count;
        if (snapshot.Rows.Count != count || a < 0 || b < 0 || a >= count || b >= count
            || snapshot.Rows[a].Lane != snapshot.Rows[b].Lane)
        {
            return false;
        }

        Commit one = snapshot.Commits[a], other = snapshot.Commits[b];
        return (one.Parents is [var first, ..] && first == other.Hash)
            || (other.Parents is [var second, ..] && second == one.Hash);
    }

    /// <summary>Drops the armed line, if any, and its pointing hand.</summary>
    private void DisarmLine()
    {
        if (_lines.Armed is null)
            return;
        _lines.Armed = null;
        _armedAnchor = null;
        Rows.ShowsLineHand = false;
        Rows.Redraw();
    }

    /// <summary>A left press on <paramref name="hit"/>: on the armed line it focuses it, or brings the rest back when
    /// it is the focused line, in the press's frame and without I/O. False when the press is not on the armed
    /// line.</summary>
    private bool ToggleLineFocus(GraphLineHit hit)
    {
        if (_lines.Armed is not { } armed || _armedAnchor is not { } anchor || hit.Line < 0 || !armed.Contains(hit.Line)
            || _source is not { } source)
        {
            return false;
        }

        if (source.IsOnFocusedLine(hit.Line) == true)
        {
            FocusLine(null, null, null);
        }
        else
        {
            FocusLine(anchor, armed, source.Data.Snapshot);
            // The whole log just followed its first page: the armed line is still the first page's part of it.
            if (_isArming)
                FindFocusedLine();
        }

        Rows.Redraw();
        return true;
    }

    /// <summary>Esc in the graph with no search bar open: the focused line goes and every row shows again. False when
    /// no line is focused.</summary>
    internal bool ClearLineFocus()
    {
        if (_released || _lines.Focused is null)
            return false;
        FocusLine(null, null, null);
        Rows.Redraw();
        return true;
    }

    /// <summary>The focused line is <paramref name="line"/>, found in <paramref name="log"/> from its commit
    /// <paramref name="anchor"/>; all null for none. A run that still looks for the last one is dropped.</summary>
    private void FocusLine(string? anchor, HashSet<int>? line, RepoSnapshot? log)
    {
        _focusRun++;
        _focusedAnchor = anchor;
        _lines.Focus(line, log);
    }

    /// <summary>
    /// A new log (<paramref name="snapshot"/> after <paramref name="old"/>): the focused line is found again
    /// (<see cref="FindFocusedLine"/>). A reload (a new load or layout) also drops the armed line and its dwell; a new
    /// page of the same load only appends commits, so the dwell's owner and the armed line stay valid, and the armed line
    /// is found again to its end. The same commits and rows keep both.
    /// </summary>
    private void LineLogChanged(RepoSnapshot? old, RepoSnapshot snapshot)
    {
        bool reload = old is null || snapshot.Generation != old.Generation
            || snapshot.SyntheticRows.Count != old.SyntheticRows.Count || snapshot.Commits.Count < old.Commits.Count
            || snapshot.Hung.Count < old.Hung.Count;
        if (!reload && old!.HasSameCommits(snapshot) && ReferenceEquals(old.Rows, snapshot.Rows))
            return;
        if (reload)
        {
            _lineDwell.Stop();
            StopArming();
            _pendingLineOwner = -1;
            DisarmLine();
        }
        else if (_isArming || _lines.Armed is not null)
        {
            ArmLine();
        }

        FindFocusedLine();
    }

    /// <summary>Finds the focused line in the shown log from its anchor commit, off the UI thread; without that commit
    /// the line goes. Until it is found, <see cref="SnapshotSource.IsOnFocusedLine"/> goes by the log it was found
    /// in.</summary>
    private void FindFocusedLine()
    {
        if (_focusedAnchor is not { } anchor || _source is not { } source)
            return;
        // The commits that were looked up are the last log's.
        _lines.Moved.Clear();
        RepoSnapshot snapshot = source.Data.Snapshot;
        if (!snapshot.CommitIndex.TryGetValue(anchor, out int index))
        {
            FocusLine(null, null, null);
            return;
        }

        int run = ++_focusRun;
        FindLine(index, snapshot, line =>
        {
            if (run != _focusRun)
                return;
            if (line.Count == 0)
                FocusLine(null, null, null);
            else
                FocusLine(anchor, line, snapshot);
            Rows.Redraw();
        });
    }

    /// <summary>The armed line (under the pointer after the dwell: drawn bold, a click focuses it) and the focused line
    /// (every other row, line and badge fades), by their commits' indices (<see cref="LaneLine"/>); null for none.
    /// Shared by every <see cref="SnapshotSource"/>, which draw them.</summary>
    private sealed class LineFocus
    {
        public HashSet<int>? Armed;

        /// <summary>The focused line, by the indices of <see cref="Log"/>, the log it was found in.</summary>
        public HashSet<int>? Focused { get; private set; }

        public RepoSnapshot? Log { get; private set; }

        /// <summary>While the shown log is a newer one than <see cref="Log"/>: which of its commits, by index, are on the
        /// line, as asked so far (null: <see cref="Log"/> lacks the commit).</summary>
        public Dictionary<int, bool?> Moved { get; } = [];

        public void Focus(HashSet<int>? line, RepoSnapshot? log)
        {
            (Focused, Log) = (line, log);
            Moved.Clear();
        }
    }

    // Columns

    private void OnGraphColumnsChanged(object? sender, EventArgs e)
    {
        if (_released || _drag is not null)
            return;
        _settings = _manager.GraphColumns;
        _widths = GraphColumns.Widths(_settings.EncodedWidths);
        _layoutWidth = -1;
        ApplyLayout();
    }

    /// <summary>Lays the columns out in the view's width when anything they depend on changed: the titles' widths and
    /// grips, and the canvas's columns.</summary>
    private void ApplyLayout()
    {
        double width = ActualWidth;
        if (_released || width <= 0)
            return;
        GraphColumnLayout layout = GraphColumnLayout.Compute(width, _widths, _settings, Rows.Metrics, _logLanes);
        if (width == _layoutWidth && _layout is { } shown && layout.Fill == shown.Fill
            && layout.Spans.SequenceEqual(shown.Spans) && Rows.LogLanes == _logLanes)
        {
            return;
        }

        _layout = layout;
        _layoutWidth = width;
        GraphColumn? lastShown = GraphColumns.All.LastOrDefault(column => layout[column].IsShown);
        foreach (GraphColumn column in GraphColumns.All)
        {
            GraphColumnSpan span = layout[column];
            GraphColumnHeader header = _headers[column];
            HeaderGrid.ColumnDefinitions[(int)column].Width = new GridLength(span.Width);
            header.Visibility = span.IsShown ? Visibility.Visible : Visibility.Collapsed;
            header.Grip.Visibility = span.IsShown && column != lastShown ? Visibility.Visible : Visibility.Collapsed;
        }

        Rows.LogLanes = _logLanes;
        Rows.Columns = layout;
    }

    private void OnHeaderMenuOpening(object sender, object e)
    {
        ShowMessageItem.IsChecked = _settings.ShowMessage;
        ShowAuthorItem.IsChecked = _settings.ShowAuthor;
        ShowDateItem.IsChecked = _settings.ShowDate;
    }

    /// <summary>A column's toggle in the header menu: shown or hidden in every graph, and saved.</summary>
    private void OnShowColumnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleMenuFlyoutItem item)
            return;
        GraphColumn column = ReferenceEquals(item, ShowMessageItem) ? GraphColumn.Message
            : ReferenceEquals(item, ShowAuthorItem) ? GraphColumn.Author
            : GraphColumn.Date;
        _manager.SetGraphColumns(_settings.Showing(column, item.IsChecked));
    }

    private void OnGripPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not GraphColumnGrip grip || _drag is not null || _layout is not { } layout
            || !e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed || !grip.CapturePointer(e.Pointer))
        {
            return;
        }

        _drag = (grip.Column, grip, e.GetCurrentPoint(this).Position.X, new Dictionary<GraphColumn, double>(_widths), layout);
        e.Handled = true;
    }

    private void OnGripMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_drag is not { } drag || !ReferenceEquals(sender, drag.Grip))
            return;
        double dx = e.GetCurrentPoint(this).Position.X - drag.StartX;
        if (!double.IsFinite(dx))
            return;
        _widths = Dragged(drag.Column, dx, drag.Widths, drag.Layout);
        ApplyLayout();
        e.Handled = true;
    }

    private void OnGripReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_drag is not { } drag || !ReferenceEquals(sender, drag.Grip))
            return;
        EndDrag();
        drag.Grip.ReleasePointerCapture(e.Pointer);
        e.Handled = true;
    }

    private void OnGripCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_drag is { } drag && ReferenceEquals(sender, drag.Grip))
            EndDrag();
    }

    /// <summary>The drag ended: its widths become every graph's, and are saved.</summary>
    private void EndDrag()
    {
        _drag = null;
        if (_released)
            return;
        // From the app's settings now: a column shown or hidden in another window meanwhile stays so.
        _manager.SetGraphColumns(_manager.GraphColumns with { EncodedWidths = GraphColumns.Encode(_widths) });
        // With no net width change no event comes: take a toggle made elsewhere during the drag here too.
        if (_settings != _manager.GraphColumns)
            OnGraphColumnsChanged(this, EventArgs.Empty);
    }

    /// <summary>
    /// The widths after the right edge of <paramref name="column"/>'s title moved by <paramref name="dx"/> from where it
    /// was at the press (<paramref name="start"/>, <paramref name="layout"/>), as GraphTableView's border drags: left of
    /// the fill column the column itself resizes and the fill column takes the rest; the fill column's edge resizes the
    /// next shown column the other way; right of the fill column a column trades width with the next one. No column
    /// goes under its minimum, nor makes the fill column go under its own; the graph column stays within its lanes.
    /// </summary>
    private Dictionary<GraphColumn, double> Dragged(
        GraphColumn column, double dx, Dictionary<GraphColumn, double> start, GraphColumnLayout layout)
    {
        var widths = new Dictionary<GraphColumn, double>(start);
        GraphColumn[] shown = GraphColumns.All.Where(c => layout[c].IsShown).ToArray();
        int index = Array.IndexOf(shown, column);
        int fill = Array.IndexOf(shown, layout.Fill);
        if (index < 0 || index + 1 >= shown.Length)
            return widths;
        GraphColumn next = shown[index + 1];
        double fillRoom = layout[layout.Fill].Width - GraphColumns.MinWidth(layout.Fill);
        double width = layout[column].Width;
        if (index < fill)
        {
            double wanted = Math.Clamp(width + dx, GraphColumns.MinWidth(column), width + Math.Max(0, fillRoom));
            widths[column] = column == GraphColumn.Graph
                ? GraphColumnLayout.GraphWidth(wanted, Rows.Metrics, _logLanes)
                : wanted;
        }
        else if (index == fill)
        {
            double nextWidth = layout[next].Width;
            widths[next] = Math.Clamp(nextWidth - dx, GraphColumns.MinWidth(next), nextWidth + Math.Max(0, fillRoom));
        }
        else
        {
            double nextWidth = layout[next].Width;
            double most = Math.Max(GraphColumns.MinWidth(column), width + nextWidth - GraphColumns.MinWidth(next));
            double resized = Math.Clamp(width + dx, GraphColumns.MinWidth(column), most);
            widths[column] = resized;
            widths[next] = nextWidth - (resized - width);
        }

        return widths;
    }

    /// <summary>Which branch each commit of a snapshot is on: <c>Claims[i]</c> is <c>Commits[i]</c>'s, an index into
    /// <paramref name="Names"/> (-1 for none) (<see cref="BranchAttribution.Claims"/>; BranchMap in
    /// App/Repo/RepoSession.swift at fa39b0c).</summary>
    private sealed record BranchClaims(int[] Claims, IReadOnlyList<string> Names);

    /// <summary>
    /// The rows of one <see cref="GraphData"/> as the canvas reads them: each row's graph part, its texts (made safe to
    /// show: subjects, author names, stash messages and worktree names are sanitized here, the snapshot keeps them raw;
    /// formatted only for the rows drawn, kept for a few hundred rows), its fading, and the item it stands for.
    /// </summary>
    private sealed class SnapshotSource : GraphRowSource
    {
        private const int MaxCachedTexts = 512;

        private readonly RepoSnapshot _snapshot;
        private readonly GraphData _data;
        private GraphDateFormatter _dates;
        private readonly WorktreeChanges? _wipChanges;
        private readonly Dictionary<long, GraphRowText> _texts = [];
        private readonly Func<Commit, string?> _emojiOf;
        private readonly LineFocus _lines;
        private Dictionary<string, Stash>? _stashes;
        private GraphDimming? _dimming;
        private BranchClaims? _claims;
        private IReadOnlyDictionary<string, PullRequestChip> _pullRequests = NoPullRequests;

        /// <summary>The branches (<see cref="BranchClaims"/>) with a commit the dimming matches; null while nothing fades
        /// with its branch (no dimming of this snapshot, or no claims of its commits).</summary>
        private bool[]? _lit;

        /// <param name="emojiOf">The emoji a commit's avatar shows now; null for none.</param>
        /// <param name="lines">The graph's armed and focused line.</param>
        public SnapshotSource(GraphData data, GraphDateFormatter dates, Func<Commit, string?> emojiOf, LineFocus lines)
        {
            _emojiOf = emojiOf;
            _lines = lines;
            Data = data;
            _data = data;
            _snapshot = data.Snapshot;
            _dates = dates;
            _wipChanges = _snapshot.Status is { } status ? WorktreeChanges.Of(status) : null;
        }

        public GraphData Data { get; }

        /// <summary>The search's and the author filter's dimming; applies only to the snapshot it was made for.</summary>
        public GraphDimming? Dimming
        {
            get => _dimming;
            set
            {
                _dimming = value;
                Light();
            }
        }

        /// <summary>How the rows' dates read: another formatter drops the cached texts.</summary>
        public GraphDateFormatter Dates
        {
            set
            {
                _dates = value;
                _texts.Clear();
            }
        }

        /// <summary>The open pull requests by remote branch: a commit row's badges carry their chips
        /// (<see cref="RefBadge.WithPullRequests"/>, when the row's text is made). Another map drops the cached
        /// texts.</summary>
        public IReadOnlyDictionary<string, PullRequestChip> PullRequests
        {
            get => _pullRequests;
            set
            {
                if (ReferenceEquals(value, _pullRequests))
                    return;
                _pullRequests = value;
                _texts.Clear();
            }
        }

        /// <summary>The branch of each commit of the snapshot; null while not computed.</summary>
        public BranchClaims? Claims
        {
            get => _claims;
            set
            {
                _claims = value;
                Light();
            }
        }

        public override long Count => _snapshot.RowCount;

        /// <summary>The dimming when it was made for this snapshot; null otherwise.</summary>
        private GraphDimming? ShownDimming =>
            _dimming is { } dimming && dimming.Generation == _snapshot.Generation
            && dimming.RowCount == _snapshot.RowCount
                ? dimming
                : null;

        public override bool IsDimmed(long row)
        {
            if (ShownDimming is not { } dimming)
                return false;

            if (_snapshot.CommitIndexAt(row) is >= 0 and var index)
                return index < dimming.Matched.Length && !dimming.Matched[index];
            return _snapshot.EntryAt(row) switch
            {
                { Synthetic: { Kind: GraphSyntheticRowKind.Stash } stash } => !dimming.MatchedStashes.Contains(stash.Id),
                { Synthetic: not null } => true,
                _ => false,
            };
        }

        public override GraphRow RowAt(long row) => _snapshot.EntryAt(row)?.Row ?? default;

        /// <summary>The message, a WIP row's counts, then its badges in words ("Fix login [main (HEAD, local,
        /// remote); v1.0 (tag)]"), and the emoji its author's avatar shows ("· avatar 🔥"; only on a row that draws an
        /// avatar, not a merge), so UI Automation reads each row's refs and emoji.</summary>
        public override string NameOf(long row)
        {
            GraphRowText text = TextOf(row);
            string name = text.Changes is { KindSummary: { Length: > 0 } summary }
                ? text.Message + "  " + summary
                : text.Message;
            if (text.Badges is { Count: > 0 } badges)
                name += " [" + RefBadge.Describe(badges) + "]";
            return CommitOf(row) is { IsMerge: false } commit && _emojiOf(commit) is { } emoji
                ? name + " · avatar " + emoji
                : name;
        }

        public override Commit? CommitOf(long row) =>
            _snapshot.CommitIndexAt(row) is >= 0 and var index ? _snapshot.Commits[index] : null;

        public override GraphRowText TextOf(long row)
        {
            if (_texts.TryGetValue(row, out GraphRowText cached))
                return cached;
            if (_texts.Count >= MaxCachedTexts)
                _texts.Clear();
            GraphRowText text = MakeText(row);
            _texts[row] = text;
            return text;
        }

        /// <summary>Another worktree's WIP row always; a commit only another worktree reaches, with the fading on; a
        /// commit the search fades with its branch (<see cref="IsSearchFaded"/>), and a WIP or stash row it dims while
        /// branches fade; while a line is focused, every row off it (any WIP, stash or other worktree's row).</summary>
        public override bool IsFaded(long row) => _snapshot.CommitIndexAt(row) is >= 0 and var index
            ? IsSegmentFaded(index)
            : _snapshot.EntryAt(row) switch
            {
                { Synthetic.Kind: GraphSyntheticRowKind.WorktreeWip } => true,
                { Synthetic: not null } => _lines.Focused is not null || (_lit is not null && IsDimmed(row)),
                _ => false,
            };

        /// <summary>The lines of a commit only another worktree reaches (with the fading on), of one the search fades
        /// with its branch, or of one off the focused line; a synthetic row's line (below 0) while a line is
        /// focused.</summary>
        public override bool IsSegmentFaded(int owner) =>
            owner < 0
                ? _lines.Focused is not null
                : IsWorktreeFaded(owner) || IsSearchFaded(owner) || IsOnFocusedLine(owner) == false;

        public override bool IsSegmentBold(int owner) =>
            owner >= 0 && (_lines.Armed?.Contains(owner) == true || IsOnFocusedLine(owner) == true);

        /// <summary><c>Commits[index]</c> is on the focused line; null without one. In a new log whose line is not found
        /// yet, the log the line was found in answers, so the line stays as it is on screen; null also for a commit that
        /// one lacks, which then neither fades nor is bold.</summary>
        public bool? IsOnFocusedLine(int index)
        {
            if (_lines.Focused is not { } focused || _lines.Log is not { } log)
                return null;
            if (log.HasSameCommits(_snapshot))
                return focused.Contains(index);
            if (_lines.Moved.TryGetValue(index, out bool? known))
                return known;
            bool? isOn = index < _snapshot.Commits.Count
                && log.CommitIndex.TryGetValue(_snapshot.Commits[index].Hash, out int at)
                    ? focused.Contains(at)
                    : null;
            _lines.Moved[index] = isOn;
            return isOn;
        }

        public override int CommitIndexOf(long row) => _snapshot.CommitIndexAt(row);

        private bool IsWorktreeFaded(int owner)
        {
            if (_data.Fade is not { } fade || owner < 0 || owner >= fade.Masks.Length)
                return false;
            ulong mask = fade.Masks[owner];
            return mask != 0 && (mask & fade.Head) == 0;
        }

        /// <summary><c>Commits[index]</c> does not match the search and its branch has no commit that does, or it is on
        /// no branch (isSearchFaded(commit:) in App/Graph/GraphView.swift at fa39b0c). Nothing fades before the claims
        /// are in.</summary>
        private bool IsSearchFaded(int index)
        {
            if (_lit is not { } lit || _dimming is not { } dimming || _claims is not { } claims || index < 0
                || index >= dimming.Matched.Length || index >= claims.Claims.Length)
            {
                return false;
            }

            int claim = claims.Claims[index];
            return !dimming.Matched[index] && (claim < 0 || !lit[claim]);
        }

        /// <summary>Marks the branches with a matched commit (litBranches in App/Graph/GraphView.swift at fa39b0c), for
        /// a dimming of this snapshot and the claims of its commits; else nothing fades with its branch.</summary>
        private void Light()
        {
            _lit = null;
            if (ShownDimming is not { } dimming || _claims is not { } claims
                || claims.Claims.Length != _snapshot.Commits.Count)
            {
                return;
            }

            var lit = new bool[claims.Names.Count];
            int count = Math.Min(dimming.Matched.Length, claims.Claims.Length);
            for (int i = 0; i < count; i++)
            {
                int claim = claims.Claims[i];
                if (dimming.Matched[i] && claim >= 0 && claim < lit.Length)
                    lit[claim] = true;
            }

            _lit = lit;
        }

        public GraphItem? ItemAt(long row) => _snapshot.CommitIndexAt(row) is >= 0 and var index
            ? new GraphItem(GraphItemKind.Commit, _snapshot.Commits[index].Hash)
            : _snapshot.EntryAt(row) switch
            {
                { Synthetic: { } synthetic } => synthetic.Kind switch
                {
                    GraphSyntheticRowKind.Wip => new GraphItem(GraphItemKind.Wip, "wip"),
                    GraphSyntheticRowKind.Stash => new GraphItem(GraphItemKind.Stash, synthetic.Id),
                    _ => new GraphItem(GraphItemKind.Worktree, synthetic.Id),
                },
                _ => null,
            };

        /// <summary><see cref="ItemAt"/> of each of <paramref name="rows"/>, the commits' hashes read at once.</summary>
        public GraphItem?[] ItemsAt(IReadOnlyList<long> rows)
        {
            int[] commits = [.. rows.Select(_snapshot.CommitIndexAt)];
            IReadOnlyList<string> hashes = _snapshot.HashesAt([.. commits.Where(index => index >= 0)]);
            int next = 0;
            return [.. rows.Select((row, i) =>
                commits[i] >= 0 ? new GraphItem(GraphItemKind.Commit, hashes[next++]) : ItemAt(row))];
        }

        /// <summary>The row of <paramref name="item"/>; -1 when it is not in the log.</summary>
        public long RowOf(GraphItem item) => RowsOf([item])[0];

        /// <summary><see cref="RowOf"/> of each of <paramref name="items"/>, the commits found at once.</summary>
        public long[] RowsOf(IReadOnlyList<GraphItem> items)
        {
            IReadOnlyList<int> commits = _snapshot.IndicesOf(
                [.. items.Where(item => item.Kind == GraphItemKind.Commit).Select(item => item.Id)]);
            int next = 0;
            return [.. items.Select(item => item.Kind switch
            {
                GraphItemKind.Wip => _snapshot.RowOfSynthetic(GraphSyntheticRowKind.Wip, "wip"),
                GraphItemKind.Stash => _snapshot.RowOfSynthetic(GraphSyntheticRowKind.Stash, item.Id),
                GraphItemKind.Worktree => _snapshot.RowOfSynthetic(GraphSyntheticRowKind.WorktreeWip, item.Id),
                _ => commits[next++] is >= 0 and var index ? _snapshot.RowOfCommit(index) : -1L,
            })];
        }

        private GraphRowText MakeText(long row)
        {
            switch (_snapshot.EntryAt(row))
            {
                case { Synthetic: null, CommitIndex: var index }:
                    Commit commit = _snapshot.Commits[index];
                    // The snapshot's subject is raw (the search and Copy Message read it): made safe to draw and to
                    // read through UI Automation here, once per row (TextOf caches it).
                    // The row's badges with their pull request chips: the same array when none has one.
                    IReadOnlyList<RefBadge>? badges = _data.Badges?.GetValueOrDefault(commit.Hash);
                    return new GraphRowText(
                        DisplayText.Sanitize(commit.Subject), Author: DisplayText.Sanitize(commit.AuthorName),
                        Date: _dates.Format(commit.AuthorDate),
                        Badges: badges is null ? null : RefBadge.WithPullRequests(badges, _pullRequests));
                case { Synthetic: { Kind: GraphSyntheticRowKind.Stash } stash }:
                    Stash? found = Stash(stash.Id);
                    return new GraphRowText(
                        found is null ? "Stash" : DisplayText.Sanitize(found.Message), IsSecondary: true, IsItalic: true,
                        Date: found is null ? "" : _dates.Format(found.Date));
                case { Synthetic: { Kind: GraphSyntheticRowKind.WorktreeWip } worktree }:
                    WorktreeInfo? info = _data.Worktrees.FirstOrDefault(
                        w => string.Equals(w.Path, worktree.Id, StringComparison.Ordinal));
                    string folder = info?.Name ?? PathFlavor.Host.LastComponent(worktree.Id);
                    string name = DisplayText.Sanitize(folder);
                    // This tab's own WIP row stays "// WIP"; another worktree's says whose it is, and has its badge.
                    return new GraphRowText(
                        $"// WIP (on worktree {name})", IsSecondary: true, IsItalic: true, Changes: info?.Changes,
                        Badges: [RefBadge.ForWorktree(folder)]);
                case { Synthetic: not null }:
                    return new GraphRowText("// WIP", IsItalic: true, Changes: _wipChanges);
                default:
                    return new GraphRowText("");
            }
        }

        private Stash? Stash(string hash)
        {
            _stashes ??= _snapshot.Stashes.GroupBy(stash => stash.Hash, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
            return _stashes.GetValueOrDefault(hash);
        }
    }
}

/// <summary>
/// A column's title (GraphHeaderCell in App/Graph/GraphCells.swift at 6fa6d40): small uppercase secondary text, a
/// hairline at its right edge, and the grip that resizes the column. In UI Automation a header item named after the
/// column's stored name (refs, graph, message, author, date).
/// </summary>
internal sealed partial class GraphColumnHeader : Grid
{
    public GraphColumnHeader(GraphColumn column)
    {
        Column = column;
        Background = new SolidColorBrush(Colors.Transparent);
        AutomationProperties.SetName(this, GraphColumns.Key(column));
        ToolTipService.SetToolTip(this, GraphColumns.Title(column));

        var title = new TextBlock
        {
            Text = GraphColumns.Title(column).ToUpperInvariant(),
            FontSize = PaletteResources.Double("GraphHeaderFontSize"),
            FontWeight = FontWeights.SemiBold,
            CharacterSpacing = 57,
            Foreground = PaletteResources.Brush("GraphSecondaryTextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 4, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        };
        AutomationProperties.SetAccessibilityView(title, AccessibilityView.Raw);
        Children.Add(title);
        Children.Add(new Border
        {
            Width = 1,
            Margin = new Thickness(0, 6, 0, 6),
            HorizontalAlignment = HorizontalAlignment.Right,
            Background = PaletteResources.Brush("GraphSeparatorBrush"),
            IsHitTestVisible = false,
        });
        Grip = new GraphColumnGrip(column);
        Children.Add(Grip);
    }

    public GraphColumn Column { get; }

    /// <summary>The right edge's resize handle; hidden on the last shown column.</summary>
    public GraphColumnGrip Grip { get; }

    protected override AutomationPeer OnCreateAutomationPeer() => new HeaderAutomationPeer(this);

    private sealed partial class HeaderAutomationPeer(GraphColumnHeader owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.HeaderItem;

        protected override string GetClassNameCore() => nameof(GraphColumnHeader);

        protected override bool IsControlElementCore() => true;
    }
}

/// <summary>A title's right edge, 6 epx wide, that drags the column's width: the column-resize pointer, hidden from UI
/// Automation.</summary>
internal sealed partial class GraphColumnGrip : Grid
{
    public GraphColumnGrip(GraphColumn column)
    {
        Column = column;
        Width = 6;
        HorizontalAlignment = HorizontalAlignment.Right;
        Background = new SolidColorBrush(Colors.Transparent);
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
    }

    public GraphColumn Column { get; }
}
