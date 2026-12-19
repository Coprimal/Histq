using Histq.App.AI.Chat;
using Histq.App.Conflict;
using Histq.App.Detail;
using Histq.App.Diff;
using Histq.App.Graph;
using Histq.App.History;
using Histq.App.Onboarding;
using Histq.App.Settings;
using Histq.App.Shell;
using Histq.App.Shell.Dialogs;
using Histq.App.Sidebar;
using Histq.App.Support;
using Histq.App.Terminal;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Windows.ApplicationModel.DataTransfer;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using VirtualKey = Windows.System.VirtualKey;

namespace Histq.App.Repo;

/// <summary>
/// A repo tab (ported from RepoLayoutView, App/Repo/RepoLayoutView.swift at 6fa6d40, its Classic layout): sidebar |
/// commit graph | detail. The sidebar (<see cref="SidebarView"/>) lists the refs, worktrees and stashes of the graph's
/// own data; a click on one of its rows selects that row's commit (or changes' row) in the graph and scrolls it into
/// view in the same call, as on the Mac (RepoSession.selectRef); a ref whose commit is not in the first page yet is
/// revealed once the rows come.
/// <para>
/// It holds the graph's view of the repo (<see cref="RepoViewState"/>: hidden, soloed and pinned branches, hide stale),
/// as on the Mac: a workspace window's from its workspace, else the folder's own file (read by the session before the
/// first rows). The ref and commit menus (<see cref="IRepoMenuHost"/>: the sidebar's rows, the graph's rows) change it
/// in the click's frame: the sidebar and the graph footer's "N hidden · Show All" chip follow at once (<see
/// cref="LogFilter.For"/> on this thread), the session reads the log again through it, and it is saved
/// (<see cref="WindowManager.SaveRepoView"/>).
/// </para> Made by <see cref="TabContentHost"/> in the same call as the tab's selection, so its cards and
/// the graph's placeholder show in that frame; its <see cref="RepoTabSession"/> reads the log off the UI thread and the
/// graph (<see cref="GraphView"/>, which takes the XAML's plain canvas's place in code) shows the rows as they come. It
/// stays mounted while another tab shows, among the last tabs shown; shown again, it has its session read the worktrees
/// (and the status) again.
/// <para>
/// The detail column shows what the graph's selection is (RepoLayoutView.swift's loaded / placeholder switch at
/// fa39b0c): one commit or stash row is <see cref="CommitDetailPanel"/>; the WIP row is <see cref="WipPanel"/> (its
/// cards, writes and commit box; a write's failure is the session's toast, a status change after it reopens or closes
/// an open WIP file's diff); another worktree's row is
/// <see cref="WorktreeChangesPanel"/> (its read-only changes); several rows are <see cref="MultipleSelectionPanel"/>; a
/// sidebar submodule row is <see cref="SubmodulePanel"/> (the graph's selection cleared; a submodule gone from a new list
/// gives way to the default row); a
/// Compare (a menu item, the multiple selection's Compare button, the compare's swap) is
/// <see cref="CompareDetailPanel"/> until the next selection. Each is swapped in in the click's frame with its
/// placeholder; the other panels' reads are cancelled. The panels other than the commit detail are made the first time
/// they are needed.
/// </para>
/// <para>
/// A files card's click opens the file's diff (<see cref="DiffView"/>, made the first time it is needed) in the graph's
/// place, as on the Mac (RepoLayoutView.swift's panel2 overlays): its header and skeleton in the click's frame, its
/// lines once read. The graph stays alive behind it: its card is collapsed (as a kept tab's layout is), never released,
/// so it keeps its rows, selection and scroll, and the session goes on feeding it. Back, Esc, another graph selection,
/// a sidebar ref or a compare close the diff and show the graph again. The search bar is shared (FindBar at 368befe):
/// Ctrl+F opens the graph's bar over the graph, or the open diff's find in file bar above its card while a diff shows;
/// Esc closes the diff's bar before the diff.
/// </para>
/// <para>
/// A row of the sidebar's PRs tab opens its pull request or issue in the graph's place (RepoLayoutView.swift's panel2
/// overlays, 476-488 at 76522de): the row is selected and the session starts the load in the click's call, and in that
/// frame the graph's card collapses and the hosted card shows its placeholder (skeleton bars, a spinner fading in after
/// SpinnerDelay); the pull request's or the issue's view (<see cref="IHostedDetailView"/>) shows from that frame,
/// drawing its own placeholder until its detail is in. An open pull request hides the detail and its divider, the card
/// taking their room (RepoLayoutView.hidesDetail, Classic); an issue keeps them. A graph selection, a sidebar ref, a
/// compare, a file or a tool opened, or Esc closes it and clears the PRs tab's selection.
/// </para> When it is unmounted (the tab closed or no longer kept, its window closed)
/// <see cref="Close"/> stops the load.
/// <para>
/// The side panels' widths are the app's (<see cref="WindowManager.PanelWidths"/>, the panelWidths preference), fitted in
/// this layout's width (<see cref="PanelWidths.Fitted"/>) whenever it changes size or the widths change. The two gaps are
/// dividers: a drag moves the panel's edge (<see cref="PanelWidths.DraggingSidebar"/>,
/// <see cref="PanelWidths.DraggingDetail"/>) and its end saves the widths for every layout. Widths are written only when
/// they change, from SizeChanged and pointer events, never from a layout pass.
/// </para>
/// <para>
/// The layout preset and the side panels' toggles (<see cref="WindowManager.CurrentLayoutPreset"/>,
/// <see cref="WindowManager.ShowSidebar"/>, <see cref="WindowManager.ShowDetail"/>; RepoLayoutView.swift at d4ecc67)
/// place the panels in one function, <see cref="ApplyPlacement"/>, run in the click's call for every layout of every
/// window (the kept ones too) and after each change of what panel 2 shows. Classic: what panel 2 shows covers the
/// graph, as above. Stacked: the graph stays on top and the open file, tool or pull request shows in a pane under it,
/// with a split that drags (stackedSplit). Columns: the open file's diff shows in a 4th column after the detail (an
/// empty card while none is open), its widths apart (columnsWidths); a conflict, a tool or a pull request still cover
/// the graph. Focus: the sidebar and the detail are hidden and panel 2 takes the row. A hidden side panel gives its
/// columns to panel 2 (its cards span them), so the column widths stay as they are. The file history stays a panel-2
/// tool (the Mac shows it in panel 1 with its own width).
/// </para>
/// </summary>
public sealed partial class RepoLayoutView : UserControl, IRepoMenuHost
{
    private readonly MainWindow _window;
    private readonly string _path;

    /// <summary>The graph's view, the refs last read, and what the graph leaves out for them (UI thread).</summary>
    private RepoViewState _view = RepoViewState.Empty;
    private bool _viewKnown;
    private Refs? _refs;
    private LogFilter _visibility = LogFilter.None;
    private readonly RepoTabSession _session;
    private readonly GraphView _graph;
    private readonly GraphSearchBar _search;
    private readonly CommitDetailPanel _detail;
    private CompareDetailPanel? _compareDetail;
    private MultipleSelectionPanel? _multipleDetail;
    private WorktreeChangesPanel? _worktreeDetail;
    private SubmodulePanel? _submoduleDetail;
    private WipPanel? _wipDetail;

    /// <summary>The operation banner over panel 2 (row 0 of column 2): above the graph, a diff or a tool alike.</summary>
    private readonly OperationBanner _banner;

    /// <summary>The graph's card (the graph and its search bar), collapsed while a diff shows in its place.</summary>
    private readonly Border _graphCard;

    /// <summary>The AI chat's bubble and card over panel 2 (row 1 of column 2), above what panel 2 shows.</summary>
    private readonly AIChatBubble _aiBubble;

    /// <summary>Row 2 of panel 2 (ported from RepoLayoutView.swift at ee39bcc, 343-350): the drag handle (the 8 epx gap
    /// under panel 2's cards) over the tab's terminal drawer; collapsed while the drawer is hidden, the graph taking
    /// the room.</summary>
    private readonly Grid _terminalArea;

    /// <summary>The tab's terminal drawer, made the first time it shows and kept (collapsed) while it is hidden; null
    /// until then.</summary>
    private TerminalDrawer? _terminal;

    /// <summary>The tab's id in the window (found by its folder), once known.</summary>
    private Guid? _tabId;

    /// <summary>The handle's drag: the pointer's Y in the layout and the drawer's height when it began.</summary>
    private (double StartY, double StartHeight)? _terminalDrag;

    /// <summary>The drawer's height while its handle is dragged; written to the window when the drag ends.</summary>
    private double? _terminalDragHeight;

    /// <summary>The bubble's z-index: over the graph, a diff, the conflict editor, a tool and a pull request, which are
    /// added to the grid after it.</summary>
    private const int AIBubbleZIndex = 100;

    /// <summary>The open file's diff; null until the first file is opened.</summary>
    private DiffView? _diff;

    /// <summary>The open conflicted file's editor (in the diff's place); null until the first conflict is opened.</summary>
    private ConflictEditorView? _conflictEditor;

    /// <summary>The open tool's card in the graph's place (under an open diff); null until the first tool opens.</summary>
    private Border? _toolCard;

    /// <summary>The tool <see cref="_toolCard"/> holds a view for; null while no tool is open.</summary>
    private RepoTool? _hostedTool;

    /// <summary>The open pull request's or issue's card in the graph's place; null until the first one opens.</summary>
    private HostedCard? _hostedCard;

    /// <summary>The pull request view <see cref="CreatePullRequestView"/> made (once, with the first pull request
    /// opened); null while none is plugged in.</summary>
    private IHostedDetailView? _pullView;
    private bool _pullViewAsked;

    /// <summary>The issue view <see cref="CreateIssueView"/> made (once, with the first issue opened); null while none is
    /// plugged in.</summary>
    private IHostedDetailView? _issueView;
    private bool _issueViewAsked;

    /// <summary>The app, not the user, is selecting in the graph: the selection keeps the tool open. A tool's row
    /// selecting its commit (RepoSession.selectKeepingTool, opensHistoryEntry), or new data (<see cref="OnLoaded"/>).
    /// </summary>
    private bool _keepsTool;

    /// <summary>The diff is being closed by Back or Esc: the graph takes the focus back (a sidebar ref or a parent link
    /// keeps it where it went).</summary>
    private bool _focusGraphOnClose;

    /// <summary>The open WIP file is being reopened on its other side after a status change: the focus stays where it is
    /// (the commit box, a file row).</summary>
    private bool _keepFocusOnOpen;

    /// <summary>The files cards show trees (fileListMode), else paths: every detail panel of this layout follows it.</summary>
    private bool _tree;
    private readonly SidebarView _sidebar;
    private GraphDateFormatter _dates;

    /// <summary>The graphs' look this layout last followed (<see cref="OnGraphLookChanged"/>).</summary>
    private GraphLook _look;

    /// <summary>The detail's skeleton card, shown while no row is selected (the detail panel's cards otherwise).</summary>
    private readonly Border _detailCard;
    private readonly DispatcherQueueTimer _spinnerTimer;

    /// <summary>The first data's default selection (the WIP row when the worktree has changes, else HEAD) was made, or
    /// is no longer wanted (a row was selected first).</summary>
    private bool _defaultSelected;

    /// <summary>The selected row new data dropped, while the row its selection moves to has not come yet (a status read
    /// ahead of the log that has the new HEAD); null once moved, or another selection was made.</summary>
    private GraphItem? _vanished;

    /// <summary>The widths the columns have now (fitted); the start of a drag.</summary>
    private PanelWidths _shown;

    /// <summary>The widths while a divider is dragged; null otherwise.</summary>
    private PanelWidths? _dragWidths;

    /// <summary>The dragged divider, where the drag began (layout X) and the widths shown then (Columns' own
    /// too).</summary>
    private (PanelDivider Divider, double StartX, PanelWidths Start, ColumnsWidths ColumnsStart)? _drag;

    /// <summary>Columns: the widths the four columns have now (fitted); null in the other presets.</summary>
    private ColumnsWidths? _shownColumns;

    /// <summary>Columns: the widths while a divider is dragged; null otherwise.</summary>
    private ColumnsWidths? _columnsDrag;

    /// <summary>Columns: column 4's card while no diff shows there; null until it first shows.</summary>
    private Border? _diffColumnCard;

    /// <summary>Stacked: the gap between the graph and the pane under it, which drags the split; null until a pane
    /// first opens in Stacked.</summary>
    private DrawerHandle? _splitHandle;

    /// <summary>Stacked: the split's drag: the pointer's Y in the layout and the graph's height when it
    /// began.</summary>
    private (double StartY, double StartHeight)? _splitDrag;

    /// <summary>Stacked: the graph's height while the split is dragged; the split is written when the drag
    /// ends.</summary>
    private double? _splitDragHeight;

    /// <summary>Stacked: the graph and a pane share panel 2's row now (their heights and margins are set).</summary>
    private bool _stackedPaneShown;

    private bool _closed;

    /// <summary>A fetch's unknown host key, until its failure's toast takes it (<see cref="OnWriteFailed"/>). UI
    /// thread.</summary>
    private (Func<CancellationToken, Task<HostKeyTrust.Host?>> Host, Func<Task> Retry, string Key)? _untrustedHost;

    /// <summary>Whether the layout was shown when its visibility last changed.</summary>
    private bool _isShown = true;

    /// <summary>A sidebar row's graph items that had no row yet (only the first page is in): revealed when the rows
    /// come, until the log is complete or another row is selected.</summary>
    private IReadOnlyList<GraphItem>? _pendingReveal;

    /// <summary>The commit whose message was just edited: the next data with another HEAD selects the new HEAD (when
    /// that commit, or nothing, is still selected), as on the Mac.</summary>
    private string? _editedHead;

    internal RepoLayoutView(MainWindow window, string path)
    {
        _window = window;
        _path = path;
        // The text size and the card borders (Appearance), followed from the first repo layout on.
        TextScale.Start(_window.Manager.Preferences);
        PaletteResources.FollowCardBorders(_window.Manager.Preferences);
        InitializeComponent();
        Grid graphHost;
        (_graph, graphHost, _graphCard) = SwapInGraphView();
        _search = new GraphSearchBar(_graph);
        graphHost.Children.Add(_search);
        // The search bar floats over the graph's rows, right above the graph's footer while it shows.
        _graph.FooterChanged += () => _search.Margin = new Thickness(0, 0, 0, _graph.FooterHeight);
        _look = _window.Manager.GraphLook;
        _dates = new GraphDateFormatter(_look.DateFormat);
        _detailCard = DetailPanel.Children.OfType<Border>().First();
        _graph.SelectionChanged += OnSelectionChanged;
        _graph.ReplaceVanished = ReplaceVanished;
        _sidebar = new SidebarView(_window.Manager.SidebarSections);
        SidebarPanel.Children.Add(_sidebar);
        _sidebar.RowInvoked += OnSidebarRowInvoked;
        _sidebar.HostedInvoked += OnHostedInvoked;
        _sidebar.SetHost(this);
        _graph.RowMenuRequested += OnGraphRowMenuRequested;
        _graph.BadgeActivated += OnGraphBadgeActivated;
        // A badge's pull request chip opens it in panel 2 as a PRs tab row does (the Mac's onOpenPullRequest).
        _graph.PullRequestOpened += number => OnHostedInvoked(new HostedItem.PullRequest(number));
        _graph.ShowAllRequested += () => ((IRepoMenuHost)this).ShowAll();

        // Find (Ctrl+F by default) comes from the window's shortcuts (Accelerators), to the selected tab's layout.
        KeyDown += OnLayoutKeyDown;

        GraphSpinner.OpacityTransition = new ScalarTransition
        {
            Duration = PaletteResources.TimeSpan("MotionStandardDuration"),
        };
        _spinnerTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _spinnerTimer.Interval = PaletteResources.TimeSpan("SpinnerDelay");
        _spinnerTimer.IsRepeating = false;
        _spinnerTimer.Tick += (_, _) => ShowSpinner();
        _spinnerTimer.Start();

        SizeChanged += (_, _) =>
        {
            ApplyWidths();
            ApplyTerminalHeight();
        };
        _window.Manager.PanelWidthsChanged += OnPanelWidthsChanged;
        _window.Manager.LayoutChanged += OnLayoutChanged;
        _window.Manager.GraphLookChanged += OnGraphLookChanged;
        foreach (PanelDivider divider in new[] { SidebarDivider, DetailDivider, DiffDivider })
        {
            divider.PointerPressed += OnDividerPressed;
            divider.PointerMoved += OnDividerMoved;
            divider.PointerReleased += OnDividerReleased;
            divider.PointerCaptureLost += OnDividerCaptureLost;
        }

        // A workspace's own view of the repo; else the session reads the folder's file (ViewLoaded).
        RepoViewState? stored = _window.Manager.WorkspaceView(_window, path);
        if (stored is not null)
            (_view, _viewKnown) = (stored, true);
        // A launch folder's session already reading since the launch (none with a workspace's stored view: it read the
        // folder's own), else a new one.
        _session = (stored is null ? GitWarmup.TakeSession(path) : null)
            ?? new RepoTabSession(
                path, _window.Manager.Preferences, _window.Manager.GraphLook.FadeOtherWorktrees,
                ((App)Application.Current).StatePaths.Root, DispatcherQueue.GetForCurrentThread(), stored);
        _tree = !string.Equals(
            _window.Manager.Preferences.Get<string>(PrefKey.FileListMode), "path", StringComparison.Ordinal);
        _detail = new CommitDetailPanel(_session, _tree, _window.Manager) { Visibility = Visibility.Collapsed };
        DetailPanel.Children.Add(_detail);
        _detail.ParentClicked += OnParentClicked;
        _detail.CopyRequested += (text, what) => ((IRepoMenuHost)this).Copy(text, what);
        _detail.RevealRequested += relative => ExplorerReveal.ShowInRepo(_window, _session.WorktreeRoot, relative);
        _detail.TreeModeChanged += OnTreeModeChanged;
        _detail.HeadMessageEdited += hash => _editedHead = hash;
        _session.ViewLoaded += OnViewLoaded;
        _session.FileSelected += OnFileSelected;
        _session.ToolChanged += OnToolChanged;
        _session.HostedChanged += OnHostedChanged;
        _session.PullDetailChanged += OnPullDetailChanged;
        _session.IssueDetailChanged += OnIssueDetailChanged;
        // The graph's PR chips follow the store's map (the same map again draws nothing new); a layout made again for
        // a kept session shows the chips it already has.
        _session.HostingChanged += () => _graph.SetPullRequests(_session.Hosting.BranchPullRequests);
        _graph.SetPullRequests(_session.Hosting.BranchPullRequests);
        _session.Loaded += OnLoaded;
        _session.Failed += OnFailed;
        _session.FolderGone += () => _window.Manager.ShowFolderGone(_session);
        _session.WriteFailed += OnWriteFailed;
        _session.HostKeyUntrusted += OnHostKeyUntrusted;
        _session.OperationSucceeded += OnOperationSucceeded;
        _session.LeaveKept += OnLeaveKept;
        _session.SubmodulesChanged += OnSubmodulesChanged;
        _session.AskLeave = AskLeaveAsync;
        _session.AskConflictLeave = name => !_closed && XamlRoot is { } root
            ? ConflictDialogs.AskLeaveAsync(root, name)
            : Task.FromResult(LeaveAnswer.Cancel);
        _session.FlushConflictEdits = () => _conflictEditor?.FlushEdits();
        _session.ShowConflictMerge = merge => _conflictEditor?.ShowSessionMerge(merge) == true;
        _session.AskConflictSave = () => !_closed && XamlRoot is { } root
            ? ConflictDialogs.AskSaveAsync(root)
            : Task.FromResult(ConflictSaveAnswer.Cancel);
        _session.PatchConflictsLeft += OnPatchConflictsLeft;
        _session.AskSync = AskSyncAsync;
        _session.AskPushNewBranch = request => !_closed && XamlRoot is { } root
            ? OperationDialogs.PushNewBranchAsync(
                root, request.Branch, request.Remotes, request.DefaultRemote, _session.BranchNameProblemAsync)
            : Task.FromResult<PushNewBranchAnswer?>(null);
        // Before Attach: it shows the operation handed out with the first data.
        _banner = new OperationBanner(_session, FocusPanel2);
        Grid.SetColumn(_banner, 2);
        PanelsGrid.Children.Add(_banner);
        // The AI chat (M9 task 7.4): a Canvas measures to nothing, so the M4 layout's sizes stay as they are, and its empty
        // space passes clicks to panel 2 under it. Its chat is the session's, made here on the UI thread.
        _aiBubble = new AIChatBubble(_window.Manager, _session.AIChat);
        Grid.SetColumn(_aiBubble, 2);
        Grid.SetRow(_aiBubble, 1);
        Canvas.SetZIndex(_aiBubble, AIBubbleZIndex);
        PanelsGrid.Children.Add(_aiBubble);
        _terminalArea = TerminalArea();
        _banner.SizeChanged += (_, _) => ApplyTerminalHeight();
        _window.Terminals.StateChanged += OnTerminalStateChanged;
        ShowTerminal();
        ApplyPlacement();
        _graph.HeadReach = () => _session.Reach;
        _session.Attach(DispatcherQueue.GetForCurrentThread());
        _session.Start();
        _ = BindProfileAsync();
        RegisterPropertyChangedCallback(VisibilityProperty, OnVisibilityChanged);
    }

    /// <summary>
    /// Binds the session's profile (a launch session's too: <see cref="GitWarmup"/> leaves it unbound): the tab's saved
    /// choice, else the repo's remembered one or the default profile, read off the UI thread
    /// (<see cref="RepoTabSession.BindProfileAsync"/>); a choice the repo resolved to is saved on the tab, so its dot
    /// shows it and the next launch restores it (as the Mac saves a resolved tab's profile). From now until
    /// <see cref="Close"/>, each change of the profiles reads the session's profile again by its id. UI thread.
    /// </summary>
    private async Task BindProfileAsync()
    {
        try
        {
            ProfileLibrary library = _window.Manager.ProfileLibrary;
            library.Changed += OnProfilesChanged;
            SavedProfile? resolved = await _session.BindProfileAsync(ProfileTab()?.Profile, library, WorkspaceProfiles());
            // Never over a choice the tab got meanwhile (a pick, a restore).
            if (_closed || resolved is not { } choice || ProfileTab() is not { Profile: null } tab)
                return;
            _window.Apply(tabs => tabs.SetProfile(tab.Id, choice));
        }
        catch (Exception error)
        {
            CrashLog.Recovered("RepoLayoutView profile (not bound)", error);
        }
    }

    /// <summary>The window's tab of this repo (a window has one tab per folder); null when it is gone.</summary>
    private WindowTabs.Tab? ProfileTab()
    {
        PathFlavor host = PathFlavor.Host;
        string key = host.Standardized(_path);
        return _window.Tabs.Tabs.FirstOrDefault(tab => tab.Path is { } path && host.KeysEqual(host.Standardized(path), key));
    }

    /// <summary>The profiles changed (read, edited, deleted, imported): the session reads its profile again by its id,
    /// in the window's scope as it is now. UI thread.</summary>
    private void OnProfilesChanged(object? sender, EventArgs e)
    {
        if (!_closed)
            _ = _session.RefreshProfileAsync(WorkspaceProfiles());
    }

    /// <summary>The profiles the window's workspace embeds, a copy; null for an Untitled window.</summary>
    private List<Profile>? WorkspaceProfiles() => _window.Workspace is { } workspace ? [.. workspace.Profiles] : null;

    /// <summary>The keyboard focus goes to what panel 2 shows (the open diff's lines, the open tool's card, else the
    /// graph): the operation banner collapses with the focus inside it.</summary>
    internal void FocusPanel2()
    {
        if (_diff is { Visibility: Visibility.Visible } diff)
            diff.Lines.Focus(FocusState.Programmatic);
        else if (_conflictEditor is { Visibility: Visibility.Visible } conflict)
            conflict.FocusContent();
        else if (_toolCard is { Visibility: Visibility.Visible } card)
            card.Focus(FocusState.Programmatic);
        else if (IsHostedOpen)
            _hostedCard!.Card.Focus(FocusState.Programmatic);
        else
            _graph.Canvas.Focus(FocusState.Programmatic);
    }

    /// <summary>The AI chat's bubble and card of this tab (the chat probe reads them, task 7.5).</summary>
    internal AIChatBubble ChatBubble => _aiBubble;

    /// <summary>Unmounted: stops the load (and the AI chat's turn), the spinner's timer and the widths' updates, and
    /// releases the graph's canvas. Idempotent; UI thread, outside a layout pass.</summary>
    internal void Close()
    {
        if (_closed)
            return;
        _closed = true;
        _window.Manager.ProfileLibrary.Changed -= OnProfilesChanged;
        // The page goes; the shell keeps running (the window's, until its tab leaves).
        _window.Terminals.StateChanged -= OnTerminalStateChanged;
        _terminal?.Release();
        // The bubble first: the chat's turn, stopped by the session's Dispose, then redraws nothing in a closing layout.
        _aiBubble.Release();
        _session.Dispose();
        // Its toasts stay (the Mac's are the window's), without the actions and Ask AI that ran in this session.
        _window.ReleaseToasts(this);
        _spinnerTimer.Stop();
        _window.Manager.PanelWidthsChanged -= OnPanelWidthsChanged;
        _window.Manager.LayoutChanged -= OnLayoutChanged;
        _window.Manager.GraphLookChanged -= OnGraphLookChanged;
        _search.Release();
        _detail.Release();
        _compareDetail?.Release();
        _multipleDetail?.Release();
        _worktreeDetail?.Release();
        _submoduleDetail?.Release();
        _wipDetail?.Release();
        _diff?.Release();
        _conflictEditor?.Release();
        ReleaseToolView();
        _hostedCard?.Release();
        _pullView?.Release();
        _issueView?.Release();
        _graph.Release();
    }

    // Graph

    /// <summary>
    /// Puts a <see cref="GraphView"/> where the XAML has its plain canvas (<c>CommitGraph</c>), its rows named as that
    /// canvas was in UI Automation, and releases that canvas. The graph card's grid is found from <c>PanelsGrid</c> down
    /// (its child in the third column, the graph's card), never through a Parent. Constructor only.
    /// </summary>
    private (GraphView Graph, Grid Host, Border Card) SwapInGraphView()
    {
        var graph = new GraphView(_window.Manager, AutomationProperties.GetName(CommitGraph));
        var card = PanelsGrid.Children.OfType<Border>().First(border => Grid.GetColumn(border) == 2);
        var host = (Grid)card.Child;
        host.Children[host.Children.IndexOf(CommitGraph)] = graph;
        CommitGraph.Release();
        return (graph, host, card);
    }

    // Search and detail

    /// <summary>Edit › Find… (<see cref="ShortcutCommand.Find"/>, Ctrl+F by default; the selected tab's layout): the open
    /// diff's find in file while a diff shows (the graph's search stays closed behind it), else the graph's search.
    /// UI thread.</summary>
    internal void Find()
    {
        // A focused terminal page keeps its keys (the shell's): Accelerators never runs Find from it.
        if (_closed || !_isShown)
            return;
        if (IsDiffOpen)
        {
            _diff!.OpenFind();
            return;
        }

        // The conflict editor has no find yet: the graph's search stays closed behind it.
        if (GraphFailure.Visibility == Visibility.Visible || IsToolOpen || IsConflictOpen || IsHostedOpen)
            return;
        _search.Open();
    }

    /// <summary>Esc in the layout: closes the open diff's find bar, else the open diff (the tool or the graph shows
    /// again), else the open tool (the graph shows again), else the open pull request or issue (not from a text box,
    /// and an Esc its view handled never comes here), else the graph's open search bar, else (in the graph's rows) the
    /// focused line.</summary>
    private void OnLayoutKeyDown(object sender, KeyRoutedEventArgs e)
    {
        // A focused terminal page keeps Esc (the shell's): the diff or tool above it stays.
        if (e.Key != VirtualKey.Escape || TerminalWebView.HasFocus(XamlRoot))
            return;
        if (IsDiffOpen)
        {
            if (_diff!.IsFindOpen)
                _diff.CloseFind();
            else
                CloseDiff(focusGraph: true);
            e.Handled = true;
        }
        else if (IsConflictOpen)
        {
            CloseDiff(focusGraph: true);
            e.Handled = true;
        }
        else if (IsToolOpen)
        {
            _session.CloseTool();
            e.Handled = true;
        }
        else if (IsHostedOpen)
        {
            // Not from a text box (a reply, the description): the Mac's back button is off while one is edited.
            if (e.OriginalSource is TextBox or RichEditBox)
                return;
            _session.CloseHosted();
            e.Handled = true;
        }
        else if (_search.IsOpen)
        {
            _search.Close();
            e.Handled = true;
        }
        else if (HasFocusInside(_graph.Canvas) && _graph.ClearLineFocus())
        {
            e.Handled = true;
        }
    }

    // Diff

    /// <summary>A file's diff shows in the graph's place.</summary>
    private bool IsDiffOpen => _diff is { Visibility: Visibility.Visible };

    /// <summary>A conflicted file's editor shows in the graph's place.</summary>
    private bool IsConflictOpen => _conflictEditor is { Visibility: Visibility.Visible };

    /// <summary>An open file (its diff, or a conflicted file's editor) shows in the graph's place.</summary>
    private bool IsFileOpen => IsDiffOpen || IsConflictOpen;

    /// <summary>
    /// A files card's click opened <paramref name="target"/> (null: the file was closed): in this frame the graph's card
    /// collapses (never released: it keeps its rows, selection and scroll) and the diff shows the file's header and its
    /// lines' skeleton, the lines once read off the UI thread; the lines take the focus. A conflicted WIP file
    /// (<see cref="FileTarget.IsConflict"/>) shows the conflict editor instead (RepoLayoutView.swift's panel2 at
    /// d4011a0), its cards' skeletons in this frame, its panes once the session read the stages; the diff and the
    /// editor give way to each other. Closed, the graph shows again and the diff's read is cancelled; the graph takes
    /// the focus when the focus was inside the diff or Back or Esc closed it. Either way the detail panels' files cards
    /// draw the open file's row selected, or none (the Mac binds the row to the session's open file).
    /// </summary>
    private void OnFileSelected(FileTarget? target)
    {
        if (_closed)
            return;
        ShowOpenFileRows();
        if (target is null)
        {
            bool focusGraph = _focusGraphOnClose;
            _focusGraphOnClose = false;
            FrameworkElement? open = IsDiffOpen ? _diff : IsConflictOpen ? _conflictEditor : null;
            if (open is null)
                return;
            focusGraph |= HasFocusInside(open);
            if (SetShown(open, false) is not false)
                return;
            _diff?.Cancel();
            _conflictEditor?.Cancel();
            // An open tool shows again under the diff, else the graph.
            if (_toolCard is { } tool && _hostedTool is not null)
            {
                SetShown(tool, true);
                ApplyPlacement();
                if (focusGraph)
                    FocusToolNext();
                return;
            }

            ApplyPlacement();
            if (focusGraph)
                _graph.Canvas.Focus(FocusState.Programmatic);
            return;
        }

        // A file opened over a pull request or issue closes it (RepoSession.selectFile).
        _session.CloseHosted();
        if (target.IsConflict)
        {
            ConflictEditorView editor = ConflictPanel();
            if (_diff is { } shownDiff && SetShown(shownDiff, false) is false)
                shownDiff.Cancel();
            editor.Open(target);
            if (_toolCard is { } card)
                SetShown(card, false);
            SetShown(editor, true);
            ApplyPlacement();
            if (_keepFocusOnOpen)
                return;
            // Laid out on this turn, focused on the next.
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_closed && IsConflictOpen)
                    editor.FocusContent();
            });
            return;
        }

        DiffView diff = DiffPanel();
        if (_conflictEditor is { } shownEditor && SetShown(shownEditor, false) is false)
            shownEditor.Cancel();
        diff.Open(target);
        // Columns: the diff shows in column 4, beside the tool it was opened from.
        if (_toolCard is { } toolCard && _window.Manager.CurrentLayoutPreset != LayoutPreset.Columns)
            SetShown(toolCard, false);
        SetShown(diff, true);
        ApplyPlacement();
        if (_keepFocusOnOpen)
            return;
        // The lines are the keyboard's target (DiffLineTable's onTable); laid out on this turn, focused on the next.
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_closed && IsDiffOpen)
                diff.Lines.Focus(FocusState.Programmatic);
        });
    }

    /// <summary>Shift+F10 or the Menu key in the open diff with no line selected (a click on a file's row gives the
    /// diff's lines the keyboard, as the Mac's diff table takes the first responder), or in the conflict editor's panes
    /// or Output: the open file's row menu in the detail panel that shows it (a conflicted file's: the WIP panel's
    /// Conflicted card, tried first there). Nothing when no shown Files card lists it (a diff opened from a tool).</summary>
    private void ShowOpenFileMenu()
    {
        if (_closed)
            return;
        _ = _detail.ShowOpenFileMenu() || _compareDetail?.ShowOpenFileMenu() is true
            || _multipleDetail?.ShowOpenFileMenu() is true || _wipDetail?.ShowOpenFileMenu() is true;
    }

    /// <summary>The detail panels' files cards draw the open file's row selected, or none.</summary>
    private void ShowOpenFileRows()
    {
        _detail.ShowOpenFile();
        _compareDetail?.ShowOpenFile();
        _multipleDetail?.ShowOpenFile();
        _wipDetail?.ShowOpenFile();
    }

    /// <summary>A way out of the edited file stayed (the leave prompt's Cancel): the clicked row gives the selection
    /// back to the edited file's. The graph keeps the row a click moved to (its detail shows under the edited
    /// file). A way out dropped while another one's prompt is up leaves that one's focus wish as it is.</summary>
    private void OnLeaveKept()
    {
        if (!_session.LeavePending)
            _focusGraphOnClose = false;
        if (_closed)
            return;
        ShowOpenFileRows();
        // A pull request or issue whose open waited for the prompt: its row gives the selection back.
        _sidebar.ShowHostedSelection(_session.OpenHosted);
    }

    /// <summary>
    /// An apply to the working tree left conflicts and nothing was selected since (RepoSession.swift 6630 at d4011a0):
    /// the WIP row is selected as a click selects it, then the first conflicted file <paramref name="path"/> opens in the
    /// conflict editor (its placeholder in this frame). No WIP row, or unsaved text or choices open (leaving would
    /// ask): nothing is selected.
    /// </summary>
    private void OnPatchConflictsLeft(string path)
    {
        if (_closed || _session.LeaveAsks || _session.IsConflictDirty
            || !_graph.Select(new GraphItem(GraphItemKind.Wip, "wip")))
        {
            return;
        }

        _session.SelectConflict(path);
    }

    /// <summary>The leave prompt in this tab's window; Cancel once the tab is closed or out of a window.</summary>
    private Task<LeaveAnswer> AskLeaveAsync(string fileName) =>
        !_closed && XamlRoot is { } root ? LeaveDialog.AskAsync(root, fileName) : Task.FromResult(LeaveAnswer.Cancel);

    /// <summary>A sync flow's confirmation (Stash &amp; Pull, Force Push, Checkout &amp; Pull) in this tab's window;
    /// null (not shown) once the tab is closed or out of a window, or while another dialog is up. "Always do this"
    /// ticked with the prompt's button queues <see cref="PrefKey.AutoStash"/> "always" on the manager's write worker
    /// (ModalHost's accept, remember "always", at 888c259).</summary>
    private async Task<ConfirmChoice?> AskSyncAsync(SyncPrompt prompt)
    {
        if (_closed || XamlRoot is not { } root)
            return null;
        (ConfirmChoice? choice, bool always) = await ConfirmDialog.ChooseAsync(root, prompt.Title, prompt.Message,
            prompt.Button, prompt.Secondary, prompt.Cancel, prompt.IsDestructive, prompt.AsksAlways);
        if (always && choice == ConfirmChoice.Primary && prompt.AsksAlways)
            _ = _window.Manager.SetPreference(PrefKey.AutoStash, "always");
        return choice;
    }

    /// <summary>The keyboard focus is on <paramref name="element"/> or inside it (walked up the visual tree, never
    /// through FrameworkElement.Parent).</summary>
    private bool HasFocusInside(UIElement element)
    {
        if (XamlRoot is null)
            return false;
        for (var node = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject; node is not null;
             node = VisualTreeHelper.GetParent(node))
        {
            if (ReferenceEquals(node, element))
                return true;
        }

        return false;
    }

    /// <summary>Back, Esc (<paramref name="focusGraph"/>: the graph takes the focus back), another selection: the
    /// session's open file is cleared, which closes the diff (once the leave prompt's Save or Don't Save goes on, when
    /// the editor's text is unsaved).</summary>
    private void CloseDiff(bool focusGraph = false)
    {
        if (!IsFileOpen)
            return;
        // Taken (and cleared) by the close; a close that waits for the leave prompt keeps it until then, or until its
        // Cancel (OnLeaveKept). With a prompt already up this close is dropped, so the pending way out's wish stays.
        if (!_session.LeavePending)
            _focusGraphOnClose = focusGraph;
        _session.SelectFile(null);
    }

    private DiffView DiffPanel()
    {
        if (_diff is { } made)
            return made;
        var diff = new DiffView(_session, _window.Manager)
        {
            Visibility = Visibility.Collapsed,
            // A commit picked in the graph (not a stash, a compare or a worktree): its lines can be reverted
            // (RepoSession.revertsCommitHunks at fa39b0c).
            RevertsCommit = target => _graph.SelectedItem is { Kind: GraphItemKind.Commit } selected
                && _graph.SelectedItems.Count <= 1
                && string.Equals(selected.Id, target.Commit, StringComparison.Ordinal),
        };
        Grid.SetColumn(diff, 2);
        Grid.SetRow(diff, 1);
        diff.SizeChanged += OnPaneSizeChanged;
        diff.CloseRequested += () => CloseDiff(focusGraph: true);
        diff.Lines.FileMenuRequested += ShowOpenFileMenu;
        PanelsGrid.Children.Add(diff);
        return _diff = diff;
    }

    private ConflictEditorView ConflictPanel()
    {
        if (_conflictEditor is { } made)
            return made;
        var editor = new ConflictEditorView(_session, _window.Manager) { Visibility = Visibility.Collapsed };
        Grid.SetColumn(editor, 2);
        Grid.SetRow(editor, 1);
        editor.SizeChanged += OnPaneSizeChanged;
        editor.CloseRequested += () => CloseDiff(focusGraph: true);
        editor.FileMenuRequested += ShowOpenFileMenu;
        PanelsGrid.Children.Add(editor);
        return _conflictEditor = editor;
    }

    // Tools

    /// <summary>A tool (a file's history, its blame, the reflog) shows in the graph's place.</summary>
    private bool IsToolOpen => _toolCard is { Visibility: Visibility.Visible };

    /// <summary>
    /// The session's tool opened, changed or closed (RepoLayoutView.swift's panel2 tool): opened, in this frame the
    /// graph's card collapses (never released, as for the diff) and the tool's view shows with its placeholder, made
    /// again only when another tool opens (a page or a batch leaves it to the view; a notice that collapses the focused
    /// lines or rows hands the keyboard to the card, so Esc still closes the tool); closed, the graph shows again (an
    /// open diff stays over it) and takes the focus back when it was inside the tool.
    /// </summary>
    private void OnToolChanged(RepoTool? tool)
    {
        if (_closed)
            return;
        if (tool is null)
        {
            if (_toolCard is not { } card || _hostedTool is null)
                return;
            bool focusGraph = HasFocusInside(card);
            _hostedTool = null;
            ReleaseToolView();
            card.Child = null;
            bool hidden = SetShown(card, false) is false;
            ApplyPlacement();
            if (!hidden || IsFileOpen)
                return;
            if (focusGraph)
                _graph.Canvas.Focus(FocusState.Programmatic);
            return;
        }

        Border host = ToolCard();
        _session.NoteSelection();
        if (Equals(tool, _hostedTool))
        {
            // A notice in place of the focused lines or rows collapses them: the keyboard goes back to the card.
            bool hadFocus = HasFocusInside(host);
            ShowToolState(host.Child);
            if (hadFocus && !HasShownFocusInside(host))
                FocusToolNext();
            return;
        }

        // A tool opened over a pull request or issue closes it (RepoSession.selectTool's closePanel2).
        _session.CloseHosted();
        _hostedTool = tool;
        ReleaseToolView();
        host.Child = ToolView(tool);
        if (IsFileOpen)
            return;
        SetShown(host, true);
        ApplyPlacement();
        FocusToolNext();
    }

    /// <summary>The view of <paramref name="tool"/>, made when it opens and showing the session's state; each later
    /// <see cref="RepoTabSession.ToolChanged"/> of the same tool is given to it (<see cref="ShowToolState"/>).</summary>
    private UIElement ToolView(RepoTool tool)
    {
        UIElement view;
        switch (tool)
        {
            case RepoTool.History history:
                var file = new FileHistoryView(history, _dates);
                file.EntryClicked += OnHistoryEntryClicked;
                file.FollowToggled += () => _session.SelectTool(history with { Follow = !history.Follow });
                file.CloseRequested += () => _session.CloseTool();
                view = file;
                break;
            case RepoTool.Blame blame:
                var lines = new BlameView(blame, _window.Manager, _dates);
                lines.CommitClicked += SelectKeepingTool;
                lines.CloseRequested += () => _session.CloseTool();
                view = lines;
                break;
            default:
                var reflog = new ReflogView(_dates);
                reflog.EntryClicked += entry => SelectKeepingTool(entry.Hash);
                reflog.RowMenu = (entry, actions) => GraphMenus.Reflog(entry.Hash, _graph.Data, this, actions);
                reflog.CloseRequested += () => _session.CloseTool();
                view = reflog;
                break;
        }

        ShowToolState(view);
        return view;
    }

    /// <summary>The session's state of the open tool in its <paramref name="view"/>.</summary>
    private void ShowToolState(UIElement? view)
    {
        switch (view)
        {
            case FileHistoryView file:
                file.Show(_session.ToolState);
                break;
            case ReflogView reflog:
                reflog.Show(_session.ToolState);
                break;
            case BlameView blame:
                blame.Show(_session.ToolState);
                break;
        }
    }

    /// <summary>The tool card's view is dropped (another tool, the close, the tab): its queued work stops.</summary>
    private void ReleaseToolView()
    {
        switch (_toolCard?.Child)
        {
            case FileHistoryView file:
                file.Release();
                break;
            case ReflogView reflog:
                reflog.Release();
                break;
            case BlameView blame:
                blame.Release();
                break;
        }
    }

    /// <summary>
    /// A file history's row (RepoSession.openHistoryEntry): its commit is selected in the graph as a click does (the
    /// detail follows; the history stays open), then the file's diff at that commit opens over the history, whose
    /// close shows the history again. A commit the graph has no row for opens its diff alone.
    /// </summary>
    private void OnHistoryEntryClicked(FileHistoryEntry entry)
    {
        if (_closed)
            return;
        string hash = entry.Commit.Hash;
        SelectKeepingTool(hash);
        _session.SelectFile(new FileTarget(hash, FileChange.FromLetter(entry.Status ?? 'M', entry.Path, entry.OldPath)));
    }

    /// <summary>Selects commit <paramref name="hash"/>'s row in the graph (when it has one) as a click does, but the
    /// open tool stays (RepoSession.selectKeepingTool): a reflog row's click, a history row's.</summary>
    private void SelectKeepingTool(string hash)
    {
        if (_closed)
            return;
        _keepsTool = true;
        try
        {
            _graph.Select(new GraphItem(GraphItemKind.Commit, hash), _search.IsOpen ? _search.ActualHeight : 0);
        }
        finally
        {
            _keepsTool = false;
        }
    }

    /// <summary>The tool's view takes the keyboard (so Esc reaches the layout) on the next turn, once laid out, unless
    /// it already has it: a blame's shown lines (so the arrow keys scroll them), else the card (a notice, a list's
    /// skeleton). Focus left on a collapsed element (a blame's lines or a list a notice replaced) counts as lost.</summary>
    private void FocusToolNext() =>
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_closed && IsToolOpen && !HasShownFocusInside(_toolCard!)
                && (_toolCard!.Child as BlameView)?.Lines.Focus(FocusState.Programmatic) is not true)
                _toolCard!.Focus(FocusState.Programmatic);
        });

    /// <summary>The keyboard focus is inside <paramref name="element"/> on an element that is shown (no collapsed
    /// element between them).</summary>
    private bool HasShownFocusInside(UIElement element)
    {
        if (XamlRoot is null)
            return false;
        for (var node = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject; node is not null;
             node = VisualTreeHelper.GetParent(node))
        {
            if (ReferenceEquals(node, element))
                return true;
            if (node is UIElement { Visibility: Visibility.Collapsed })
                return false;
        }

        return false;
    }

    private Border ToolCard()
    {
        if (_toolCard is { } made)
            return made;
        var card = new Border
        {
            Style = (Style)Resources["PanelCardStyle"],
            Visibility = Visibility.Collapsed,
            IsTabStop = true,
            UseSystemFocusVisuals = false,
        };
        AutomationProperties.SetName(card, "Tool");
        Grid.SetColumn(card, 2);
        Grid.SetRow(card, 1);
        card.SizeChanged += OnPaneSizeChanged;
        PanelsGrid.Children.Add(card);
        return _toolCard = card;
    }

    // Pull requests and issues

    /// <summary>An open pull request or issue shows in the graph's place.</summary>
    private bool IsHostedOpen => _hostedCard is { Card.Visibility: Visibility.Visible };

    /// <summary>
    /// Makes the view of an open pull request (task 8.3's PrDetailView), once per layout, with the first pull request
    /// opened. Its file implements this hook in this partial class, so plugging the view in never touches the layout:
    /// <code>
    /// public sealed partial class RepoLayoutView
    /// {
    ///     partial void CreatePullRequestView(ref IHostedDetailView? view) => view = new PrDetailView(_session, ...);
    /// }
    /// </code>
    /// Not implemented, it is compiled away and a pull request shows the hosted card's minimal card once loaded.
    /// </summary>
    partial void CreatePullRequestView(ref IHostedDetailView? view);

    /// <summary>
    /// Makes the view of an open issue (task 10.1's IssueDetailView), once per layout, with the first issue opened, the
    /// same way (its file implements this hook). Not implemented, an issue shows the hosted card's placeholder, then its
    /// minimal card.
    /// </summary>
    partial void CreateIssueView(ref IHostedDetailView? view);

    /// <summary>A row of the PRs tab was clicked (it is selected already): the session opens its item, which shows in
    /// this call (<see cref="OnHostedChanged"/>). An open that waits for the leave prompt gives the row's selection
    /// back to what panel 2 shows.</summary>
    private void OnHostedInvoked(HostedItem item)
    {
        if (_closed)
            return;
        _session.SelectHosted(item, _window.Manager.GraphLook.DateFormat);
        _sidebar.ShowHostedSelection(_session.OpenHosted);
    }

    /// <summary>
    /// The session opened a pull request or issue (null: closed it), in the click's call. Opened: in this frame the
    /// graph's card collapses (never released, as for the diff) and the hosted card shows the item's placeholder, or
    /// its kept detail; a pull request also hides the detail and its divider outside Stacked, the card and the
    /// operation banner spanning their columns (RepoLayoutView.hidesDetail, <see cref="ApplyPlacement"/>). Closed: the
    /// detail comes back and the graph shows again (unless a file or tool opened in its place), taking the focus when
    /// it was inside the card. The PRs tab's selection follows either way.
    /// </summary>
    private void OnHostedChanged(HostedItem? item)
    {
        if (_closed)
            return;
        _sidebar.ShowHostedSelection(item);
        if (item is null)
        {
            HideHosted();
            return;
        }

        HostedCard card = HostedPanel();
        bool isPull = item is HostedItem.PullRequest;
        if (isPull)
            MakePullView(card);
        else
            MakeIssueView(card);
        AutomationProperties.SetName(card.Card, isPull ? _session.Hosting.Kind.PullRequestNoun : "Issue");
        if (_toolCard is { } tool)
            SetShown(tool, false);
        SetShown(card.Card, true);
        // A pull request hides the detail and its divider outside Stacked, the card spanning their columns.
        ApplyPlacement();
        if (isPull)
        {
            _issueView?.Hide();
            _pullView?.Show(item.Number);
        }
        else
        {
            _pullView?.Hide();
            _issueView?.Show(item.Number);
        }

        ShowHostedState(card, item, opened: true);
    }

    /// <summary>The open pull request's page changed (a load's answer, an action): its view reads it again, and the
    /// card swaps the placeholder for it once the detail is in. UI thread.</summary>
    private void OnPullDetailChanged()
    {
        if (_closed || _hostedCard is not { } card || _session.OpenHosted is not HostedItem.PullRequest item)
            return;
        _pullView?.Refresh();
        ShowHostedState(card, item, opened: false);
    }

    /// <summary>The open issue's page changed (a load's answer, an action): its view reads it again. UI thread.</summary>
    private void OnIssueDetailChanged()
    {
        if (_closed || _hostedCard is not { } card || _session.OpenHosted is not HostedItem.Issue item)
            return;
        _issueView?.Refresh();
        ShowHostedState(card, item, opened: false);
    }

    /// <summary>
    /// What the hosted card shows for <paramref name="item"/>: a pull request's or an issue's view at once when one is
    /// plugged in (it draws its header and back button over its own content placeholder from the click's frame, as
    /// PRDetailView and IssueDetailView do, its cards on a bare card: no panel container); else the placeholder until
    /// its detail is in (a kept detail is in at once), then a minimal card (its title, a load's failure, Open on the
    /// host). <paramref name="opened"/>: a new open, whose spinner waits SpinnerDelay again.
    /// </summary>
    private void ShowHostedState(HostedCard card, HostedItem item, bool opened)
    {
        HostingStore store = _session.Hosting;
        HostingKind kind = store.Kind;
        IHostedDetailView? view = item is HostedItem.PullRequest ? _pullView : _issueView;
        bool bare = view is not null;
        if (bare)
        {
            card.Card.Background = null;
            card.Card.BorderThickness = new Thickness(0);
        }
        else
        {
            card.Card.ClearValue(Border.BackgroundProperty);
            card.Card.ClearValue(Border.BorderThicknessProperty);
        }

        if (view is not null)
        {
            card.ShowView(view.Element);
            return;
        }

        if (item is HostedItem.PullRequest)
        {
            Loadable<PullRequestDetail> state = _session.PullDetail.State;
            if (state.State is LoadableState.Idle or LoadableState.Loading)
            {
                card.ShowPlaceholder(opened);
                return;
            }

            string? title = state.Value?.Pull.Title ?? store.Row(item)?.Title;
            card.ShowMinimal(
                Heading(kind.PullRequestNoun, kind, item, title),
                state.State == LoadableState.Failed && state.Message is { } failure ? DisplayText.Sanitize(failure) : null,
                kind, store.WebUrl(new HostedWebTarget.PullRequest(item.Number)));
            return;
        }

        Loadable<IssueDetail> issueState = _session.IssueDetail.State;
        if (issueState.State is LoadableState.Idle or LoadableState.Loading)
        {
            card.ShowPlaceholder(opened);
            return;
        }

        card.ShowMinimal(
            Heading("Issue", kind, item, issueState.Value?.Issue.Title ?? store.Row(item)?.Title),
            issueState.State == LoadableState.Failed && issueState.Message is { } issueFailure
                ? DisplayText.Sanitize(issueFailure)
                : null,
            kind, store.WebUrl(new HostedWebTarget.Issue(item.Number)));
    }

    /// <summary>"Pull request #12 · Title" (the host's title sanitized; the noun and number alone without one).</summary>
    private static string Heading(string noun, HostingKind kind, HostedItem item, string? title)
    {
        string head = $"{noun} {kind.Reference(item)}";
        return string.IsNullOrWhiteSpace(title) ? head : $"{head} · {DisplayText.Sanitize(title)}";
    }

    /// <summary>The hosted card goes (the item closed): the detail and its divider come back (unless the preset or its
    /// toggle hides them), the banner spans panel 2 alone again, and the graph shows unless a file or tool took its
    /// place.</summary>
    private void HideHosted()
    {
        if (_hostedCard is not { } card)
            return;
        bool focusGraph = HasFocusInside(card.Card);
        _pullView?.Hide();
        _issueView?.Hide();
        card.Hide();
        bool hidden = SetShown(card.Card, false) is false;
        ApplyPlacement();
        if (!hidden || IsFileOpen || IsToolOpen)
            return;
        if (focusGraph)
            _graph.Canvas.Focus(FocusState.Programmatic);
    }

    /// <summary>Asks <see cref="CreatePullRequestView"/> for the pull request view once and puts it in the card.</summary>
    private void MakePullView(HostedCard card)
    {
        if (_pullViewAsked)
            return;
        _pullViewAsked = true;
        IHostedDetailView? view = null;
        CreatePullRequestView(ref view);
        if (view is null)
            return;
        _pullView = view;
        card.SetView(view.Element);
    }

    /// <summary>Asks <see cref="CreateIssueView"/> for the issue view once and puts it in the card.</summary>
    private void MakeIssueView(HostedCard card)
    {
        if (_issueViewAsked)
            return;
        _issueViewAsked = true;
        IHostedDetailView? view = null;
        CreateIssueView(ref view);
        if (view is null)
            return;
        _issueView = view;
        card.SetView(view.Element);
    }

    private HostedCard HostedPanel()
    {
        if (_hostedCard is { } made)
            return made;
        var card = new HostedCard(
            (Style)Resources["PanelCardStyle"], (Style)Resources["SkeletonBarStyle"],
            DispatcherQueue.GetForCurrentThread());
        Grid.SetColumn(card.Card, 2);
        Grid.SetRow(card.Card, 1);
        card.Card.SizeChanged += OnPaneSizeChanged;
        PanelsGrid.Children.Add(card.Card);
        return _hostedCard = card;
    }

    /// <summary>
    /// The card of an open pull request or issue in the graph's place (code-built, as the tool's card): the layout's
    /// placeholder (the detail's skeleton bars and a spinner that fades in only after SpinnerDelay, so a fast load never
    /// flashes it), the pull request and issue views plugged in (<see cref="IHostedDetailView"/>), and a minimal card (a
    /// heading, a line of text, Open on the host) where no view shows the item. One of them shows at a time.
    /// </summary>
    private sealed class HostedCard
    {
        private readonly Grid _root;
        private readonly Grid _placeholder;
        private readonly ProgressRing _spinner;
        private readonly DispatcherQueueTimer _spinnerTimer;
        private readonly StackPanel _minimal;
        private readonly TextBlock _heading;
        private readonly TextBlock _message;
        private readonly Button _open;
        private readonly List<FrameworkElement> _views = [];
        private Uri? _webUrl;
        private bool _released;

        public HostedCard(Style cardStyle, Style barStyle, DispatcherQueue dispatcher)
        {
            _root = new Grid();
            Card = new Border
            {
                Style = cardStyle,
                Visibility = Visibility.Collapsed,
                IsTabStop = true,
                UseSystemFocusVisuals = false,
                Child = _root,
            };

            var bars = new StackPanel { Padding = new Thickness(12, 14, 12, 0), Spacing = 12 };
            foreach (double width in new[] { 260.0, 180.0, 300.0, 240.0, 280.0, 200.0 })
                bars.Children.Add(new Border { Width = width, Style = barStyle });
            _spinner = new ProgressRing
            {
                Width = 24,
                Height = 24,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsActive = false,
                Opacity = 0,
                OpacityTransition = new ScalarTransition
                {
                    Duration = PaletteResources.TimeSpan("MotionStandardDuration"),
                },
            };
            _placeholder = new Grid { IsHitTestVisible = false };
            _placeholder.Children.Add(bars);
            _placeholder.Children.Add(_spinner);
            _root.Children.Add(_placeholder);

            _heading = new TextBlock
            {
                FontSize = 15,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
            };
            _message = new TextBlock
            {
                FontSize = 13,
                Opacity = 0.6,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
            };
            _open = new Button { HorizontalAlignment = HorizontalAlignment.Left };
            _open.Click += (_, _) => BrowserLaunch.Open(_webUrl?.AbsoluteUri);
            _minimal = new StackPanel
            {
                Padding = new Thickness(16, 14, 16, 14),
                Spacing = 10,
                Visibility = Visibility.Collapsed,
            };
            _minimal.Children.Add(_heading);
            _minimal.Children.Add(_message);
            _minimal.Children.Add(_open);
            _root.Children.Add(_minimal);

            _spinnerTimer = dispatcher.CreateTimer();
            _spinnerTimer.Interval = PaletteResources.TimeSpan("SpinnerDelay");
            _spinnerTimer.IsRepeating = false;
            _spinnerTimer.Tick += (_, _) => ShowSpinner();
        }

        /// <summary>The card, put in panel 2 by the layout.</summary>
        public Border Card { get; }

        /// <summary>What the card shows now (one at a time; for the QA probes too): the placeholder, a plugged-in view,
        /// or the minimal card.</summary>
        public bool ShowsPlaceholder => _placeholder.Visibility == Visibility.Visible;

        public bool ShowsView => _views.Exists(view => view.Visibility == Visibility.Visible);

        public bool ShowsMinimal => _minimal.Visibility == Visibility.Visible;

        /// <summary>Puts a pull request or issue view in the card (collapsed until <see cref="ShowView"/>).</summary>
        public void SetView(FrameworkElement view)
        {
            view.Visibility = Visibility.Collapsed;
            _root.Children.Add(view);
            _views.Add(view);
        }

        /// <summary>The placeholder shows; <paramref name="restart"/> (a new open) hides the spinner and waits
        /// SpinnerDelay again before it fades in.</summary>
        public void ShowPlaceholder(bool restart)
        {
            bool shown = SetShown(_placeholder, true) is true;
            SetShown(_minimal, false);
            HideViews(null);
            if (!restart && !shown)
                return;
            StopSpinner();
            _spinnerTimer.Start();
        }

        /// <summary><paramref name="view"/> shows (a view put in with <see cref="SetView"/>), the others not.</summary>
        public void ShowView(FrameworkElement view)
        {
            StopSpinner();
            SetShown(_placeholder, false);
            SetShown(_minimal, false);
            HideViews(view);
            SetShown(view, true);
        }

        /// <summary>Every view but <paramref name="kept"/> is collapsed.</summary>
        private void HideViews(FrameworkElement? kept)
        {
            foreach (FrameworkElement each in _views)
            {
                if (each != kept)
                    SetShown(each, false);
            }
        }

        /// <summary>The minimal card shows <paramref name="heading"/>, <paramref name="message"/> (none: no line) and
        /// "Open on" the host when <paramref name="webUrl"/> is known.</summary>
        public void ShowMinimal(string heading, string? message, HostingKind kind, Uri? webUrl)
        {
            StopSpinner();
            SetShown(_placeholder, false);
            HideViews(null);
            _heading.Text = heading;
            _message.Text = message ?? "";
            SetShown(_message, message is not null);
            _webUrl = webUrl;
            _open.Content = $"Open on {HostingStore.KindName(kind)}";
            SetShown(_open, webUrl is not null);
            SetShown(_minimal, true);
        }

        /// <summary>The card is being hidden: the spinner's wait stops.</summary>
        public void Hide() => StopSpinner();

        /// <summary>The layout closed: the spinner's timer stops for good.</summary>
        public void Release()
        {
            _released = true;
            StopSpinner();
        }

        private void StopSpinner()
        {
            _spinnerTimer.Stop();
            _spinner.IsActive = false;
            _spinner.Opacity = 0;
        }

        /// <summary>The load is still under way after SpinnerDelay: the spinner fades in.</summary>
        private void ShowSpinner()
        {
            if (_released || _placeholder.Visibility != Visibility.Visible || Card.Visibility != Visibility.Visible)
                return;
            _spinner.IsActive = true;
            _spinner.Opacity = 1;
        }
    }

    /// <summary>
    /// A row was selected (a click, a Ctrl or Shift click, the arrow keys, a search match, a parent link) or the selected
    /// one went away: the detail panel for it (one row, another worktree's row, several rows) shows its cards'
    /// placeholders in this frame, its texts and files once made and read; nothing selected shows the skeleton card. A
    /// compare on screen gives way.
    /// </summary>
    private void OnSelectionChanged(GraphItem? item)
    {
        if (_closed)
            return;
        _session.NoteSelection();
        CloseDiff();
        // Another row shows the graph again (RepoSession.select's closePanel2): the open pull request or issue closes
        // with the tool, and the PRs tab's row is no longer selected.
        if (!_keepsTool)
        {
            _session.CloseTool();
            _session.CloseHosted();
        }

        _pendingReveal = null;
        _defaultSelected = true;
        if (item is not null)
            _vanished = null;
        _sidebar.ShowGraphSelection(item);
        if (item is not { } selected || _graph.Data is not { } data)
        {
            ShowDetail(null);
            return;
        }

        IReadOnlyList<GraphItem> items = _graph.SelectedItems;
        if (items.Count > 1)
        {
            MultipleSelectionPanel multiple = MultipleDetail();
            multiple.Show(items, data, _dates);
            ShowDetail(multiple);
        }
        else if (selected.Kind == GraphItemKind.Worktree)
        {
            WorktreeChangesPanel worktree = WorktreeDetail();
            worktree.Show(selected.Id, data);
            ShowDetail(worktree);
        }
        else if (selected.Kind == GraphItemKind.Wip)
        {
            WipPanel wip = WipDetail();
            wip.Show(data);
            ShowDetail(wip);
        }
        else
        {
            _detail.Show(selected, data, _dates);
            ShowDetail(_detail);
        }
    }

    /// <summary>A compare (a menu item, the multiple selection's Compare button, the swap): the compare card in this
    /// frame, its files once read; the graph keeps its selected rows (RepoSession.selectCompare).</summary>
    private void SelectCompare(CompareTarget compare)
    {
        if (_closed || _graph.Data is null)
            return;
        _session.NoteSelection();
        _vanished = null;
        CloseDiff();
        _session.CloseTool();
        _session.CloseHosted();
        _sidebar.ClearSubmoduleSelection();
        CompareDetailPanel panel = CompareDetail();
        panel.Show(compare);
        ShowDetail(panel);
    }

    /// <summary>
    /// Shows <paramref name="shown"/> in the detail column (null: the skeleton card) and hides the others, a hidden
    /// panel's read cancelled. Only real visibility changes.
    /// </summary>
    private void ShowDetail(FrameworkElement? shown)
    {
        SetShown(_detailCard, shown is null);
        if (SetShown(_detail, ReferenceEquals(shown, _detail)) is false)
            _detail.Cancel();
        if (_compareDetail is { } compare && SetShown(compare, ReferenceEquals(shown, compare)) is false)
            compare.Cancel();
        if (_multipleDetail is { } multiple && SetShown(multiple, ReferenceEquals(shown, multiple)) is false)
            multiple.Cancel();
        if (_worktreeDetail is { } worktree && SetShown(worktree, ReferenceEquals(shown, worktree)) is false)
            worktree.Cancel();
        if (_submoduleDetail is { } submodule && SetShown(submodule, ReferenceEquals(shown, submodule)) is false)
            submodule.Cancel();
        if (_wipDetail is { } wip && SetShown(wip, ReferenceEquals(shown, wip)) is false)
            wip.Cancel();
    }

    /// <summary>Shows or hides <paramref name="element"/> on a real change; true when it was just shown, false when just
    /// hidden, null when nothing changed.</summary>
    private static bool? SetShown(FrameworkElement element, bool shown)
    {
        Visibility visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        if (element.Visibility == visibility)
            return null;
        element.Visibility = visibility;
        return shown;
    }

    private CompareDetailPanel CompareDetail()
    {
        if (_compareDetail is { } made)
            return made;
        var panel = new CompareDetailPanel(_session, _tree) { Visibility = Visibility.Collapsed };
        panel.CopyRequested += (text, what) => ((IRepoMenuHost)this).Copy(text, what);
        panel.RevealRequested += relative => ExplorerReveal.ShowInRepo(_window, _session.WorktreeRoot, relative);
        panel.TreeModeChanged += OnTreeModeChanged;
        panel.SwapRequested += SelectCompare;
        DetailPanel.Children.Add(panel);
        return _compareDetail = panel;
    }

    private MultipleSelectionPanel MultipleDetail()
    {
        if (_multipleDetail is { } made)
            return made;
        var panel = new MultipleSelectionPanel(_session, _tree, _window.Manager) { Visibility = Visibility.Collapsed };
        panel.CopyRequested += (text, what) => ((IRepoMenuHost)this).Copy(text, what);
        panel.RevealRequested += relative => ExplorerReveal.ShowInRepo(_window, _session.WorktreeRoot, relative);
        panel.TreeModeChanged += OnTreeModeChanged;
        panel.CompareRequested += SelectCompare;
        DetailPanel.Children.Add(panel);
        return _multipleDetail = panel;
    }

    private WorktreeChangesPanel WorktreeDetail()
    {
        if (_worktreeDetail is { } made)
            return made;
        var panel = new WorktreeChangesPanel(_session, _tree) { Visibility = Visibility.Collapsed };
        panel.CopyRequested += (text, what) => ((IRepoMenuHost)this).Copy(text, what);
        panel.RevealRequested += (root, relative) => ExplorerReveal.ShowInRepo(_window, root, relative);
        panel.TreeModeChanged += OnTreeModeChanged;
        panel.OpenRequested += root => _window.Manager.OpenRepo(_window, root);
        DetailPanel.Children.Add(panel);
        return _worktreeDetail = panel;
    }

    private SubmodulePanel SubmoduleDetail()
    {
        if (_submoduleDetail is { } made)
            return made;
        var panel = new SubmodulePanel(this) { Visibility = Visibility.Collapsed };
        DetailPanel.Children.Add(panel);
        return _submoduleDetail = panel;
    }

    private WipPanel WipDetail()
    {
        if (_wipDetail is { } made)
            return made;
        var panel = new WipPanel(_session, _tree, _window.Manager.Shortcuts, _window.Manager.Preferences)
        {
            Visibility = Visibility.Collapsed,
        };
        panel.CopyRequested += (text, what) => ((IRepoMenuHost)this).Copy(text, what);
        panel.RevealRequested += relative => ExplorerReveal.ShowInRepo(_window, _session.WorktreeRoot, relative);
        panel.TreeModeChanged += OnTreeModeChanged;
        DetailPanel.Children.Add(panel);
        return _wipDetail = panel;
    }

    /// <summary>A write failed or warned (<see cref="WriteProblem"/>: its kind, title, hint and git's whole message):
    /// one toast of that kind in this window, this layout's (it stays once the layout closed, without its action and
    /// Ask AI, <see cref="Close"/>), with its hint's action (a rejected push's Pull, a failed commit's Put Back
    /// Message); a fetch's unknown host key (<see cref="OnHostKeyUntrusted"/>, raised just before) gets its Trust Host…
    /// action, keyed by its host. An operation's failure gets Ask AI (<see cref="AskAIAction"/>).</summary>
    private void OnWriteFailed(WriteProblem problem)
    {
        (Func<CancellationToken, Task<HostKeyTrust.Host?>> Host, Func<Task> Retry, string Key)? untrusted =
            _untrustedHost;
        _untrustedHost = null;
        if (_closed)
            return;
        ToastAskAI? askAI = AskAIAction(problem);
        if (untrusted is { } offer)
        {
            _window.ShowHostKeyToast(problem.Title, problem.Detail, problem.Message, offer.Host,
                _session.ScanHostKeyAsync, offer.Retry, this, offer.Key, askAI);
        }
        else
        {
            _window.ShowToast(
                problem.Kind, problem.Title, problem.Detail, problem.Message, problem.Action, this, askAI);
        }
    }

    /// <summary>A failure toast's Ask AI (<see cref="WriteProblem.AskAI"/>; null without one): this tab is selected
    /// first when another one shows (WindowModel.showToast, WindowModel.swift 255-275 at ee39bcc), then its chat opens on
    /// the failure in the same call (<see cref="RepoTabSession.AskAIAboutFailure"/>); its tooltip says when a commit's
    /// message goes with it. Nothing once the tab closed. UI thread.</summary>
    private ToastAskAI? AskAIAction(WriteProblem problem)
    {
        if (problem.Kind != ToastKind.Failure || problem.AskAI is not { } failure)
            return null;
        return new ToastAskAI(() =>
        {
            if (_closed)
                return;
            if (ProfileTab() is { } tab && _window.Tabs.SelectedTabId != tab.Id)
                _window.Apply(model => model.SelectTab(tab.Id));
            _session.AskAIAboutFailure(failure);
        }, failure.CommitMessage is not null);
    }

    /// <summary>The session's <see cref="RepoTabSession.HostKeyUntrusted"/>: kept for the failure it comes with (the
    /// next <see cref="OnWriteFailed"/>, in the same call). UI thread.</summary>
    private void OnHostKeyUntrusted(
        Func<CancellationToken, Task<HostKeyTrust.Host?>> host, Func<Task> retry, string key) =>
        _untrustedHost = _closed ? null : (host, retry, key);

    /// <summary>An operation went through (Undo, Redo, Edit Message, a push or a pull with what it changed as
    /// <paramref name="detail"/>): its success toast in this window, this layout's (the window's Notifications level may
    /// hide it).</summary>
    private void OnOperationSucceeded(string title, string? detail)
    {
        if (!_closed)
            _window.ShowToast(ToastKind.Success, title, detail, null, owner: this);
    }

    /// <summary>
    /// The WIP row's status changed (<paramref name="before"/> to <paramref name="after"/>) while its panel shows: an
    /// open WIP file's diff follows only when that file's own status entry changed (its kind, its staged and unstaged
    /// sides, its original path): read again on the side whose card lists the file now (a file just staged opens its
    /// staged diff), or closed when its changes are gone, unless it is the edited file, which follows its path
    /// (followStatusForEditor at 52c12c9: saved back to HEAD, or deleted while untracked, its editor stays). Another
    /// file's stage, unstage or discard leaves the diff and its scroll as they are. The focus never moves (the user may
    /// be typing in the commit box).
    /// </summary>
    private void FollowOpenWipFile(WipPanel wip, WorkingStatus? before, WorkingStatus? after)
    {
        if (_session.OpenFile is not { Wip: not null } open || !IsFileOpen
            || SameEntry(EntryOf(before, open.File), EntryOf(after, open.File)))
        {
            return;
        }

        FileTarget? retarget = wip.Retarget(open);
        if (retarget is null && _session.IsEditedFile(open))
            retarget = _session.WipFileTarget(open.File.Path);
        if (retarget is not { } next)
        {
            if (open.IsConflict)
                _session.CloseResolvedConflict();
            else
                CloseDiff();
            return;
        }

        // Resolved (its Save, the merge tool, a git add in a terminal): the conflict editor closes without asking (the
        // Mac's status branch).
        if (open.IsConflict && !next.IsConflict)
        {
            _session.CloseResolvedConflict();
            return;
        }

        if (next == open)
        {
            // Still conflicted: the editor reads its stages again unless it has ticks or edits.
            if (open.IsConflict)
            {
                _session.ReloadConflict();
                return;
            }

            // The same side, its entry changed (a file with both staged and unstaged changes, a line just staged): read
            // again quietly, at the same scroll.
            _diff?.Reload();
            return;
        }

        _keepFocusOnOpen = true;
        try
        {
            _session.SelectFile(next);
        }
        finally
        {
            _keepFocusOnOpen = false;
        }
    }

    /// <summary>The status entry of <paramref name="file"/> (by its path, or a rename's old path); null for none.</summary>
    private static StatusEntry? EntryOf(WorkingStatus? status, FileChange file) =>
        status?.Entries.FirstOrDefault(entry => string.Equals(entry.Path, file.Path, StringComparison.Ordinal))
        ?? (file.OriginalPath is { } original
            ? status?.Entries.FirstOrDefault(entry => string.Equals(entry.Path, original, StringComparison.Ordinal))
            : null);

    /// <summary>Two status entries tell the same change: kind, staged and unstaged sides, original path, submodule.</summary>
    private static bool SameEntry(StatusEntry? a, StatusEntry? b) =>
        a is null || b is null
            ? a is null && b is null
            : a.Kind == b.Kind && a.Index == b.Index && a.Worktree == b.Worktree && a.IsSubmodule == b.IsSubmodule
              && string.Equals(a.OriginalPath, b.OriginalPath, StringComparison.Ordinal);

    /// <summary>The WIP row's Discard All Changes… (RepoMenus.wip at fa39b0c): asks, then discards every staged and
    /// unstaged change and deletes the untracked files, through the session.</summary>
    private async Task ConfirmDiscardAllChangesAsync()
    {
        try
        {
            if (_closed || XamlRoot is not { } root
                || !await ConfirmDialog.AskAsync(root,
                    new DialogText("Discard all changes in ").Code(PathFlavor.Host.LastComponent(_path)).Text("?"),
                    "Every staged and unstaged change is lost, and untracked files are deleted. This cannot be undone.",
                    "Discard All"))
            {
                return;
            }

            await _session.DiscardAllAsync();
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Discard All Changes (not run)", error);
        }
    }

    /// <summary>A files card's paths / tree switch: every detail panel of this layout follows, and the preference is
    /// saved.</summary>
    private void OnTreeModeChanged(bool tree)
    {
        _tree = tree;
        _detail.SetTree(tree);
        _compareDetail?.SetTree(tree);
        _multipleDetail?.SetTree(tree);
        _worktreeDetail?.SetTree(tree);
        _wipDetail?.SetTree(tree);
        _ = _window.Manager.SetPreference(PrefKey.FileListMode, tree ? "tree" : "path");
    }

    /// <summary>
    /// The first data's selection, as on the Mac (RepoSession.loadDetail): the WIP row when the worktree has changes,
    /// else HEAD's commit; once, and only while no row was selected and no sidebar row waits for its row. Waits for
    /// data with the status, and for HEAD's row while the log is not complete. The row is not scrolled into view.
    /// </summary>
    private void SelectDefault(GraphData data)
    {
        if (_defaultSelected || _pendingReveal is not null || _graph.SelectedItem is not null)
        {
            _defaultSelected = true;
            return;
        }

        if (data.Snapshot.Status is not { } status)
            return;
        GraphItem? target = status.Entries.Count > 0
            ? new GraphItem(GraphItemKind.Wip, "wip")
            : status.Branch.Commit is { } head ? new GraphItem(GraphItemKind.Commit, head) : null;
        // Selected as a click does, but never scrolled to: the first data can come before the canvas has a height, and
        // the graph opens at its top (the WIP row and HEAD are near it).
        if (target is { } item && _graph.RowOf(item) is >= 0 and var row)
            _graph.Canvas.SelectByUser(row);
        else if (target is not null && !data.Snapshot.IsComplete)
            return;
        _defaultSelected = true;
    }

    /// <summary>
    /// New data dropped the selected row (the graph's <see cref="GraphView.ReplaceVanished"/>; dropVanishedSelection,
    /// App/Repo/RepoSession.swift 2344-2390 at d4011a0): the selection moves on instead of leaving a skeleton detail. The
    /// WIP row once the tree is clean (a commit, a stash, a discard), a stash once dropped or popped, a commit not in the
    /// new complete log (an amend, a reset) go to HEAD's commit; another worktree's row once clean or gone goes to this
    /// worktree's WIP row when it has changes, else to HEAD. A commit is only checked once the new log is complete (the
    /// graph's first page may not have its row yet). When the target's row is not in this data yet (the status read
    /// ahead of the log with the new HEAD), it is selected once a later load has it (<see cref="SelectAfterVanished"/>),
    /// unless another row is selected first. An unborn HEAD leaves nothing selected (the Mac's overview cards are not
    /// ported). UI thread.
    /// </summary>
    private GraphItem? ReplaceVanished(GraphItem gone, GraphData data)
    {
        if (_closed || (gone.Kind == GraphItemKind.Commit && !data.Snapshot.IsComplete))
            return null;
        _vanished = gone;
        return VanishedTarget(data);
    }

    /// <summary>Where a vanished selection (<see cref="_vanished"/>) moves in <paramref name="data"/>: this worktree's
    /// WIP row for another worktree's row while this one has changes (movesToWIP), else HEAD's commit; null for an
    /// unborn HEAD (the pending move is dropped then).</summary>
    private GraphItem? VanishedTarget(GraphData data)
    {
        if (_vanished is not { } gone)
            return null;
        WorkingStatus? status = data.Snapshot.Status;
        if (gone.Kind == GraphItemKind.Worktree && status?.Entries.Count > 0)
            return new GraphItem(GraphItemKind.Wip, "wip");
        if ((status?.Branch.Commit ?? data.Refs?.Head.Commit) is { } head)
            return new GraphItem(GraphItemKind.Commit, head);
        _vanished = null;
        return null;
    }

    /// <summary>A vanished selection whose target had no row (<see cref="ReplaceVanished"/>): selected as a click does
    /// (never scrolled to) once this data has its row, while nothing else is selected.</summary>
    private void SelectAfterVanished(GraphData data)
    {
        if (_vanished is null)
            return;
        if (_graph.SelectedItem is not null)
        {
            _vanished = null;
            return;
        }

        if (VanishedTarget(data) is { } target && _graph.RowOf(target) is >= 0 and var row)
            _graph.Canvas.SelectByUser(row);
    }

    /// <summary>A parent's link: its commit's row is selected and revealed, as a click on it does.</summary>
    private void OnParentClicked(string hash) =>
        _graph.Select(new GraphItem(GraphItemKind.Commit, hash), _search.IsOpen ? _search.ActualHeight : 0);

    // Sidebar

    /// <summary>A sidebar row's click: its graph row is selected and scrolled into view now (the detail follows in the
    /// same call); while only the first page is in and it has no row yet, once the rows come.</summary>
    private void OnSidebarRowInvoked(SidebarRow row)
    {
        if (_closed)
            return;
        CloseDiff();
        _session.CloseTool();
        _session.CloseHosted();
        _pendingReveal = null;
        if (row.Kind == SidebarRowKind.Submodule)
        {
            ShowSubmodule(row.Key);
            return;
        }

        if (!Reveal(row.Targets) && _graph.Data?.Snapshot.IsComplete != true)
            _pendingReveal = row.Targets;
    }

    /// <summary>A submodule row's click (RepoSession.selectSubmodule at 888c259): no graph row stays selected, and its
    /// panel shows its skeletons in this frame, its detail once read off the UI thread. UI thread.</summary>
    private void ShowSubmodule(string path)
    {
        // Selected by the app, not the user: the graph's deselection keeps the tool closed above, and shows nothing.
        _defaultSelected = true;
        _vanished = null;
        _graph.Canvas.SelectByUser(-1);
        SubmodulePanel panel = SubmoduleDetail();
        panel.Show(path, _dates);
        ShowDetail(panel);
    }

    /// <summary>The submodules were read again: a shown submodule still listed is read again in place; one gone (removed)
    /// gives way to the default row (the WIP row with changes, else HEAD), as a vanished selection does. UI
    /// thread.</summary>
    private void OnSubmodulesChanged()
    {
        if (_closed || _submoduleDetail is not { Visibility: Visibility.Visible, ShownPath: { } path } panel)
            return;
        if (_session.Submodules is not { } list)
        {
            panel.Refresh();
            return;
        }

        if (list.Any(each => string.Equals(each.Path, path, StringComparison.Ordinal)))
        {
            panel.Refresh();
            return;
        }

        ShowDetail(null);
        _sidebar.ClearSubmoduleSelection();
        if (_graph.Data is { } data && _graph.SelectedItem is null)
        {
            _defaultSelected = false;
            SelectDefault(data);
        }
    }

    /// <summary>The first of <paramref name="targets"/> that has a row in the graph now; null for none.</summary>
    private GraphItem? Resolve(IReadOnlyList<GraphItem> targets)
    {
        foreach (GraphItem target in targets)
        {
            if (_graph.RowOf(target) >= 0)
                return target;
        }

        return null;
    }

    /// <summary>Selects and scrolls to the first of <paramref name="targets"/> the graph has a row for; false for none.</summary>
    private bool Reveal(IReadOnlyList<GraphItem> targets) =>
        Resolve(targets) is { } item && _graph.Select(item, _search.IsOpen ? _search.ActualHeight : 0);

    /// <summary>A first page, the complete log or a reload: the graph shows it (an empty log leaves the graph empty,
    /// as on the Mac). A reload that drops the selected row closes the open tool, as the Mac's dropVanishedSelection
    /// does; the selections made after it are the app's, not the user's: the default row, a sidebar row's or the
    /// edited HEAD's row found now keep the open tool.</summary>
    private void OnLoaded(GraphData data)
    {
        _graph.Show(data);
        bool keeps = _keepsTool;
        _keepsTool = true;
        try
        {
            ShowLoaded(data);
        }
        finally
        {
            _keepsTool = keeps;
        }
    }

    /// <summary>The body of <see cref="OnLoaded"/> after the graph shows the data.</summary>
    private void ShowLoaded(GraphData data)
    {
        if (data.Refs is { } refs)
            _refs = refs;
        UpdateVisibility();
        _sidebar.Show(data);
        if (_pendingReveal is { } pending && (Reveal(pending) || data.Snapshot.IsComplete))
            _pendingReveal = null;
        SelectDefault(data);
        SelectAfterVanished(data);
        // A WIP row's summary holds its counts: it follows the new data (other rows' do not change); another worktree's
        // changes are read again when its entry changed.
        if (_graph.SelectedItem is { Kind: GraphItemKind.Wip or GraphItemKind.Worktree } selected
            && _detail.Visibility == Visibility.Visible)
        {
            _detail.Refresh(selected, data, _dates);
        }

        // HEAD's message edited: the new HEAD selected; else the shown commit's Edit Message follows the new refs.
        if (!FollowEditedHead(data) && _graph.SelectedItem is { Kind: GraphItemKind.Commit } commit
            && _graph.SelectedItems.Count <= 1 && _detail.Visibility == Visibility.Visible)
        {
            _detail.UpdateEditable(commit, data);
        }

        if (_worktreeDetail is { Visibility: Visibility.Visible } worktree)
            worktree.Refresh(data);
        if (_wipDetail is { Visibility: Visibility.Visible } wip)
        {
            WorkingStatus? before = wip.Status;
            if (wip.Refresh(data))
                FollowOpenWipFile(wip, before, data.Snapshot.Status);
        }
        if (GraphPlaceholder.Visibility == Visibility.Visible)
            HidePlaceholder();
        if (GraphFailure.Visibility == Visibility.Visible)
        {
            GraphFailure.Visibility = Visibility.Collapsed;
            _graph.Visibility = Visibility.Visible;
        }
    }

    /// <summary>Once the data's HEAD is no longer the commit whose message was edited: its row selected as a click
    /// selects it when the edited commit, or nothing (its row gone), is still selected (CommitInfoCard.save at
    /// fa39b0c); while only a first page without that row is in, once the rows come. True when it was selected.</summary>
    private bool FollowEditedHead(GraphData data)
    {
        if (_editedHead is not { } old || data.Refs?.Head.Commit is not { } head
            || string.Equals(head, old, StringComparison.Ordinal))
        {
            return false;
        }

        if (_graph.SelectedItem is { } selected
            && !(selected.Kind == GraphItemKind.Commit && string.Equals(selected.Id, old, StringComparison.Ordinal)))
        {
            // Another row was picked meanwhile: the selection stays.
            _editedHead = null;
            return false;
        }

        bool shown = _graph.Select(new GraphItem(GraphItemKind.Commit, head), _search.IsOpen ? _search.ActualHeight : 0);
        if (shown || data.Snapshot.IsComplete)
            _editedHead = null;
        return shown;
    }

    // The graph's view

    /// <summary>The folder's own saved view, read before the first rows (not when a menu changed it first). A workspace
    /// window records it in its workspace, as on the Mac.</summary>
    private void OnViewLoaded(RepoViewState view)
    {
        if (_closed || _viewKnown)
            return;
        (_view, _viewKnown) = (view, true);
        _window.Manager.RecordWorkspaceView(_window, _path, view);
        UpdateVisibility();
    }

    /// <summary>What the graph leaves out for the view against the refs; the sidebar and the chip follow.</summary>
    private void UpdateVisibility()
    {
        _visibility = _view.Equals(RepoViewState.Empty) || _refs is not { } refs ? LogFilter.None : LogFilter.For(_view, refs);
        _graph.ShowVisibility(_visibility.Hidden.Count, _visibility.Solo.Count > 0);
        _sidebar.ViewChanged();
    }

    /// <summary>A menu changed the view (RepoSession.viewChanged): in this frame the sidebar and the chip follow, then
    /// the log is read again through it and it is saved.</summary>
    private void ChangeView(RepoViewState view)
    {
        // Before the saved view is known a change would start from an empty one and overwrite it (the menus disable
        // their view items meanwhile).
        if (_closed || !_viewKnown || view.Equals(_view))
            return;
        (_view, _viewKnown) = (view, true);
        UpdateVisibility();
        _session.SetView(view);
        _window.Manager.SaveRepoView(_window, _path, view);
    }

    RepoTabSession IRepoMenuHost.Session => _session;

    WindowManager IRepoMenuHost.Manager => _window.Manager;

    Refs? IRepoMenuHost.Refs => _refs;

    IReadOnlyList<WorktreeInfo> IRepoMenuHost.Worktrees => _graph.Data?.Worktrees ?? [];

    RepoViewState IRepoMenuHost.View => _view;

    bool IRepoMenuHost.ViewKnown => _viewKnown;

    LogFilter IRepoMenuHost.Visibility => _visibility;

    bool IRepoMenuHost.IsStale(string refName)
    {
        if (_refs is not { } refs)
            return false;
        DateTimeOffset? date = refs.LocalBranches.FirstOrDefault(branch => branch.RefName == refName)?.TipDate
            ?? refs.RemoteBranches.FirstOrDefault(branch => branch.RefName == refName)?.TipDate;
        return date < DateTimeOffset.Now - LogFilter.StaleAge;
    }

    /// <summary>Hides a branch or tag; never the current branch. Its sidebar row, if selected, no longer is.</summary>
    void IRepoMenuHost.Hide(string refName)
    {
        if (_refs?.Head is Head.Branch head && refName == "refs/heads/" + head.Name)
            return;
        if (_view.Hidden.Contains(refName))
            return;
        _sidebar.Deselect(refName);
        ChangeView(_view with { Hidden = [.. _view.Hidden, refName] });
    }

    /// <summary>Shows a ref again, and the hidden local branches it is the own upstream of.</summary>
    void IRepoMenuHost.Show(string refName)
    {
        HashSet<string> locals = (_refs?.LocalBranches ?? [])
            .Where(local => LogFilter.TracksOwnName(local) && "refs/remotes/" + local.Upstream == refName)
            .Select(local => local.RefName)
            .ToHashSet(StringComparer.Ordinal);
        List<string> hidden = [.. _view.Hidden.Where(name => name != refName && !locals.Contains(name))];
        if (hidden.Count != _view.Hidden.Count)
            ChangeView(_view with { Hidden = hidden });
    }

    void IRepoMenuHost.Solo(string refName)
    {
        if (!_view.Solo.Contains(refName))
            ChangeView(_view with { Solo = [.. _view.Solo, refName] });
    }

    void IRepoMenuHost.Unsolo(string refName)
    {
        if (_view.Solo.Contains(refName))
            ChangeView(_view with { Solo = [.. _view.Solo.Where(name => name != refName)] });
    }

    void IRepoMenuHost.Pin(string refName)
    {
        if (!_view.Pinned.Contains(refName))
            ChangeView(_view with { Pinned = [.. _view.Pinned, refName] });
    }

    void IRepoMenuHost.Unpin(string refName)
    {
        if (_view.Pinned.Contains(refName))
            ChangeView(_view with { Pinned = [.. _view.Pinned.Where(name => name != refName)] });
    }

    void IRepoMenuHost.SetHideStale(bool on)
    {
        if (_view.HideStale != on)
            ChangeView(_view with { HideStale = on });
    }

    /// <summary>Shows every branch: no hidden or soloed one, stale ones too. Pins stay.</summary>
    void IRepoMenuHost.ShowAll()
    {
        if (_view.Hidden.Count > 0 || _view.Solo.Count > 0 || _view.HideStale)
            ChangeView(_view with { Hidden = [], Solo = [], HideStale = false });
    }

    /// <summary>Puts <paramref name="text"/> on the clipboard (no I/O); a busy clipboard shows a toast.</summary>
    void IRepoMenuHost.Copy(string text, string what)
    {
        try
        {
            var data = new DataPackage();
            data.SetText(text);
            Clipboard.SetContent(data);
            Clipboard.Flush();
        }
        catch (Exception)
        {
            // Expected (another app holds the clipboard): a toast, not a crash.log entry.
            _window.ShowToast(ToastKind.Warning, "Copy " + what, "The clipboard is in use by another app. Try again.", null);
        }
    }

    string? IRepoMenuHost.AuthorEmoji(string email, string name)
    {
        string identity = AvatarRenderer.Identity(email, name);
        return AvatarRenderer.AllowsEmoji(identity)
            && _window.Manager.GraphLook.AuthorEmojis.TryGetValue(identity, out string? emoji) ? emoji : null;
    }

    void IRepoMenuHost.AskAuthorEmoji(string email, string name) => _ = AskAuthorEmojiAsync(email, name);

    void IRepoMenuHost.RemoveAuthorEmoji(string email, string name) =>
        _window.Manager.SetAuthorEmoji(AvatarRenderer.Identity(email, name), null);

    bool IRepoMenuHost.IsFilteredByAuthor(string email, string name) => _graph.Authors.IsFiltered(email, name);

    /// <summary>Filter by This Author: the graph's author filter shows the author at once (dims once marked), or every
    /// author again when it was this one.</summary>
    void IRepoMenuHost.FilterByAuthor(string email, string name)
    {
        if (!_closed)
            _graph.Authors.Toggle(email, name);
    }

    /// <summary>Set Author Emoji…: the dialog, then the emoji for every graph (authorEmojis).</summary>
    private async Task AskAuthorEmojiAsync(string email, string name)
    {
        try
        {
            string? current = ((IRepoMenuHost)this).AuthorEmoji(email, name);
            if (_closed || XamlRoot is null
                || await AuthorEmojiDialog.AskAsync(XamlRoot, email, name, current) is not { } choice)
            {
                return;
            }

            _window.Manager.SetAuthorEmoji(AvatarRenderer.Identity(email, name), choice.Emoji);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Set Author Emoji (not set)", error);
        }
    }

    /// <summary>What the palette's rows for the graph's menus (the working tree's, the selected commit's, the stashes')
    /// are built from: the graph's data and selected row, Compare and Discard All Changes… as the row menu runs them; null
    /// while the graph has no data. UI thread.</summary>
    internal (GraphData Data, GraphItem? Selected, Action<CompareTarget> Compare, Action DiscardAll)? PaletteMenuInputs =>
        _closed || _graph.Data is not { } data
            ? null
            : (data, _graph.SelectedItem, SelectCompare, () => _ = ConfirmDiscardAllChangesAsync());

    /// <summary>A graph row's menu (a right click, the menu key): at the pointer, else at the row. On a badge with a
    /// ref (a branch, a tag), that ref's menu (<see cref="RefMenus.Badge"/>) instead of the row's.</summary>
    private void OnGraphRowMenuRequested(GraphItem item, Windows.Foundation.Point? position, RefBadge? badge)
    {
        if (_closed || _graph.Data is not { } data)
            return;
        string? hash = item.Kind == GraphItemKind.Commit ? item.Id : null;
        MenuFlyout? menu = badge is not null && RefMenus.RefOf(badge) is { } target
            ? RefMenus.Build(actions =>
                RefMenus.Badge(target.Kind, target.Name, hash, this, actions, SelectCompare, _graph.SelectedItems))
            : GraphMenus.For(item, data, this, _graph.SelectedItems, SelectCompare,
                () => _ = ConfirmDiscardAllChangesAsync());
        if (menu is null)
            return;

        GraphCanvas canvas = _graph.Canvas;
        long row = _graph.RowOf(item);
        var at = position ?? new Windows.Foundation.Point(24, Math.Max(0, canvas.TopOfRow(row) + canvas.RowHeight));
        menu.ShowAt(canvas, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = at });
    }

    /// <summary>A double-click on a badge with a ref: its checkout through the checkout flow (a branch, a remote
    /// branch's local one, a tag as a detached HEAD, confirmed), as a sidebar row's double-click.</summary>
    private void OnGraphBadgeActivated(GraphItem item, RefBadge badge)
    {
        if (_closed || RefMenus.RefOf(badge) is not { } target)
            return;
        string prefix = target.Kind switch
        {
            SidebarRowKind.Local => "refs/heads/",
            SidebarRowKind.Remote => "refs/remotes/",
            _ => "refs/tags/",
        };
        _ = CheckoutFlow.RunAsync(_session, XamlRoot, _window.Manager, prefix + target.Name);
    }

    private void OnFailed(string message)
    {
        HidePlaceholder();
        _graph.Visibility = Visibility.Collapsed;
        GraphFailureText.Text = message;
        GraphFailure.Visibility = Visibility.Visible;
    }

    /// <summary>Shown again (another tab was shown meanwhile): the session reads the worktrees and the status again.</summary>
    private void OnVisibilityChanged(DependencyObject sender, DependencyProperty property)
    {
        bool shown = Visibility == Visibility.Visible;
        if (shown == _isShown)
            return;
        _isShown = shown;
        if (_closed)
            return;
        _session.SetShown(shown);
        if (shown)
        {
            _session.RefreshOnShow();
            // Another tab's drag may have changed the window's drawer height meanwhile, and a preset or widths chosen
            // while this layout was kept (Collapsed) were placed but not fitted to its width.
            ApplyPlacement();
            ApplyWidths();
            ApplyTerminalHeight();
        }
    }

    private void HidePlaceholder()
    {
        _spinnerTimer.Stop();
        GraphSpinner.IsActive = false;
        GraphPlaceholder.Visibility = Visibility.Collapsed;
    }

    /// <summary>The load is still under way after SpinnerDelay: the spinner fades in.</summary>
    private void ShowSpinner()
    {
        if (_closed || GraphPlaceholder.Visibility != Visibility.Visible)
            return;
        GraphSpinner.IsActive = true;
        GraphSpinner.Opacity = 1;
    }

    // Layout presets

    /// <summary>The preset, a side panel's toggle, Stacked's split or Columns' widths changed (in the click's call, for
    /// every layout, a kept one too): the panels are placed and fitted again.</summary>
    private void OnLayoutChanged(object? sender, EventArgs e)
    {
        if (_closed)
            return;
        ApplyPlacement();
        ApplyWidths();
    }

    /// <summary>
    /// Places the panels for the preset, the side panels' toggles and what panel 2 shows (RepoLayoutView.swift's panels
    /// at d4ecc67): the sidebar unless Focus or its toggle hides it; the detail unless Focus, its toggle, or an open
    /// pull request outside Stacked (hidesDetail) hides it; Columns' column 4 unless a pull request is open. Panel 2
    /// (the operation banner, the graph, what shows over or under it, the terminal drawer) starts after the sidebar and
    /// spans up to the detail, or over the columns of a hidden side panel; the AI bubble spans it as when no pull
    /// request is open. Columns puts the open diff in column 4 (its empty card while none shows), beside the graph and
    /// an open tool. The graph shows unless something covers it: never in Stacked, in Columns a conflict, a tool or a
    /// pull request, else anything panel 2 opens. Then Stacked's split (<see cref="ApplyStackedPane"/>). Only real
    /// changes are made, so Classic stays as it was laid out before the presets. UI thread, never from a layout pass.
    /// </summary>
    private void ApplyPlacement()
    {
        if (_closed)
            return;
        WindowManager manager = _window.Manager;
        LayoutPreset preset = manager.CurrentLayoutPreset;
        bool stacked = preset == LayoutPreset.Stacked;
        bool columns = preset == LayoutPreset.Columns;
        bool focus = preset == LayoutPreset.Focus;
        bool pull = IsHostedOpen && _session.OpenHosted is HostedItem.PullRequest;
        bool sidebar = !focus && manager.ShowSidebar;
        bool detailShown = !focus && manager.ShowDetail;
        bool detail = detailShown && !(pull && !stacked);
        bool column4 = columns && !pull;
        SetShown(SidebarPanel, sidebar);
        SetShown(SidebarDivider, sidebar);
        SetShown(DetailPanel, detail);
        SetShown(DetailDivider, detail);
        SetShown(DiffDivider, column4);

        // Columns 0-4: sidebar, gap, panel 2, gap, detail; 5-6 (Columns only): gap, column 4.
        int first = sidebar ? 2 : 0;
        int last = columns ? 6 : 4;
        int span = (detail ? 2 : column4 ? 4 : last) - first + 1;
        int bubbleSpan = (detailShown ? 2 : column4 ? 4 : last) - first + 1;
        Place(_banner, 0, 1, first, span);
        Place(_graphCard, 1, 1, first, span);
        Place(_aiBubble, 1, 1, first, bubbleSpan);
        Place(_terminalArea, 2, 1, first, span);
        foreach (FrameworkElement? pane in new FrameworkElement?[] { _conflictEditor, _toolCard, _hostedCard?.Card })
        {
            if (pane is not null)
                Place(pane, 1, 1, first, span);
        }

        if (_diff is { } diff)
        {
            if (column4)
                Place(diff, 0, 3, 6, 1);
            else
                Place(diff, 1, 1, first, span);
        }

        // An open tool shows beside the diff in Columns, under it in the other presets.
        if (_toolCard is { } tool && _hostedTool is not null && !IsConflictOpen && !IsHostedOpen)
            SetShown(tool, columns || !IsDiffOpen);
        bool emptyColumn = column4 && !IsDiffOpen;
        if (emptyColumn || _diffColumnCard is not null)
            SetShown(DiffColumnCard(), emptyColumn);
        bool covered = !stacked
            && (IsConflictOpen || IsToolOpen || IsHostedOpen || (IsDiffOpen && !columns));
        SetShown(_graphCard, !covered);
        // Stacked (unless opened from a tool, which it goes back to) and Columns: the diff's close hides its pane.
        _diff?.SetClosesPane(columns || (stacked && _hostedTool is null));
        // The drawer's room follows a Stacked pane opening or closing.
        bool paneWasShown = _stackedPaneShown;
        ApplyStackedPane();
        if (paneWasShown != _stackedPaneShown)
            ApplyTerminalHeight();
    }

    /// <summary>Puts <paramref name="element"/> in a cell of the panels' grid, changing only what differs.</summary>
    private static void Place(FrameworkElement element, int row, int rowSpan, int column, int columnSpan)
    {
        if (Grid.GetRow(element) != row)
            Grid.SetRow(element, row);
        if (Grid.GetRowSpan(element) != rowSpan)
            Grid.SetRowSpan(element, rowSpan);
        if (Grid.GetColumn(element) != column)
            Grid.SetColumn(element, column);
        if (Grid.GetColumnSpan(element) != columnSpan)
            Grid.SetColumnSpan(element, columnSpan);
    }

    /// <summary>Columns' column 4 while no diff shows there (RepoLayoutView.swift diffColumn's DiffNoticeCard): an
    /// empty card, so opening a file never shifts the layout. Made the first time it shows.</summary>
    private Border DiffColumnCard()
    {
        if (_diffColumnCard is { } made)
            return made;
        var text = new TextBlock
        {
            Text = "Select a file to see its changes",
            FontSize = 13,
            Opacity = 0.6,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(16),
        };
        var card = new Border
        {
            Style = (Style)Resources["PanelCardStyle"],
            Visibility = Visibility.Collapsed,
            Child = text,
        };
        AutomationProperties.SetName(card, "Diff");
        Place(card, 0, 3, 6, 1);
        PanelsGrid.Children.Add(card);
        return _diffColumnCard = card;
    }

    /// <summary>Stacked: a pane's size changed (the layout's height, the banner, the terminal drawer): the graph's
    /// height is shared again.</summary>
    private void OnPaneSizeChanged(object sender, SizeChangedEventArgs e) => ApplyStackedPane();

    /// <summary>
    /// Stacked with a pane open (RepoLayoutView.swift stackedPanel2 at d4ecc67): the graph keeps the top of panel 2's
    /// row at <see cref="RepoLayoutMetrics.StackedGraphHeight"/> (the split, or the split's drag), the split's handle
    /// under it, and the open diff, conflict, tool or pull request fill the rest; else each fills the row again (their
    /// height and margins cleared). Never from a layout pass.
    /// </summary>
    private void ApplyStackedPane()
    {
        if (_closed)
            return;
        bool open = _window.Manager.CurrentLayoutPreset == LayoutPreset.Stacked
            && (IsFileOpen || IsToolOpen || IsHostedOpen);
        FrameworkElement?[] panes = [_diff, _conflictEditor, _toolCard, _hostedCard?.Card];
        if (!open)
        {
            if (!_stackedPaneShown)
                return;
            _stackedPaneShown = false;
            _graphCard.ClearValue(HeightProperty);
            _graphCard.ClearValue(VerticalAlignmentProperty);
            foreach (FrameworkElement? pane in panes)
                pane?.ClearValue(MarginProperty);
            if (_splitHandle is { } shown)
                SetShown(shown, false);
            return;
        }

        _stackedPaneShown = true;
        double graph = RepoLayoutMetrics.StackedGraphHeight(
            PanelsGrid.RowDefinitions[1].ActualHeight, _window.Manager.StackedSplit, _splitDragHeight);
        _graphCard.VerticalAlignment = VerticalAlignment.Top;
        if (_graphCard.Height != graph)
            _graphCard.Height = graph;
        var margin = new Thickness(0, graph + RepoLayoutMetrics.Gap, 0, 0);
        foreach (FrameworkElement? pane in panes)
        {
            if (pane is not null && pane.Margin != margin)
                pane.Margin = margin;
        }

        DrawerHandle handle = SplitHandle();
        Place(handle, 1, 1, Grid.GetColumn(_graphCard), Grid.GetColumnSpan(_graphCard));
        var top = new Thickness(0, graph, 0, 0);
        if (handle.Margin != top)
            handle.Margin = top;
        SetShown(handle, true);
    }

    /// <summary>Stacked's split handle (RepoLayoutView.swift splitDivider): the gap between the graph and the pane,
    /// dragged down to make the graph taller. Made the first time a pane opens in Stacked.</summary>
    private DrawerHandle SplitHandle()
    {
        if (_splitHandle is { } made)
            return made;
        var handle = new DrawerHandle
        {
            Height = RepoLayoutMetrics.Gap,
            VerticalAlignment = VerticalAlignment.Top,
            Visibility = Visibility.Collapsed,
        };
        handle.PointerPressed += OnSplitPressed;
        handle.PointerMoved += OnSplitMoved;
        handle.PointerReleased += OnSplitReleased;
        handle.PointerCaptureLost += (_, _) =>
        {
            if (_splitDrag is not null)
                EndSplitDrag();
        };
        PanelsGrid.Children.Add(handle);
        return _splitHandle = handle;
    }

    private void OnSplitPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not DrawerHandle handle || _splitDrag is not null
            || !e.GetCurrentPoint(handle).Properties.IsLeftButtonPressed || !handle.CapturePointer(e.Pointer))
            return;
        _splitDrag = (e.GetCurrentPoint(this).Position.Y, _graphCard.ActualHeight);
        e.Handled = true;
    }

    /// <summary>Down makes the graph taller.</summary>
    private void OnSplitMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_splitDrag is not { } drag)
            return;
        double dy = e.GetCurrentPoint(this).Position.Y - drag.StartY;
        if (!double.IsFinite(dy))
            return;
        _splitDragHeight = drag.StartHeight + dy;
        ApplyStackedPane();
        e.Handled = true;
    }

    private void OnSplitReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_splitDrag is null)
            return;
        EndSplitDrag();
        ((UIElement)sender).ReleasePointerCapture(e.Pointer);
        e.Handled = true;
    }

    /// <summary>The split's drag ended: the graph's share of the room becomes the app's (saved, and every layout takes
    /// it).</summary>
    private void EndSplitDrag()
    {
        double? dragged = _splitDragHeight;
        _splitDrag = null;
        _splitDragHeight = null;
        double height = PanelsGrid.RowDefinitions[1].ActualHeight;
        double room = height - RepoLayoutMetrics.Gap;
        if (dragged is { } ended && room > 0 && !_closed)
        {
            _window.Manager.SetStackedSplit(
                RepoLayoutMetrics.StackedGraphHeight(height, _window.Manager.StackedSplit, ended) / room);
        }

        ApplyStackedPane();
    }

    // Panel widths

    private void OnPanelWidthsChanged(object? sender, EventArgs e) => ApplyWidths();

    /// <summary>The graphs' look changed (<see cref="WindowManager.GraphLookChanged"/>): a new date format is shown by
    /// the panels opened from then on; a new fading or lane coloring reads the log again
    /// (<see cref="RepoTabSession.SetGraphLook"/>). UI thread.</summary>
    private void OnGraphLookChanged(object? sender, EventArgs e)
    {
        GraphLook look = _window.Manager.GraphLook;
        GraphLook old = _look;
        _look = look;
        if (!string.Equals(look.DateFormat, old.DateFormat, StringComparison.Ordinal))
            _dates = new GraphDateFormatter(look.DateFormat);
        if (look.FadeOtherWorktrees != old.FadeOtherWorktrees || look.Gradient != old.Gradient)
        {
            _session.SetGraphLook(
                look.FadeOtherWorktrees, look.Gradient ? GraphLayout.Coloring.Column : GraphLayout.Coloring.Branch);
        }
    }

    /// <summary>The width the three panels share: the layout's less its two gaps.</summary>
    private double Available => ActualWidth - 2 * RepoLayoutMetrics.Gap;

    /// <summary>Columns: the width the four columns share: the layout's less its three gaps.</summary>
    private double ColumnsAvailable => ActualWidth - 3 * RepoLayoutMetrics.Gap;

    /// <summary>Sets the side columns (and Columns' column 4 and its gap) to the drag's or the app's widths fitted in
    /// this layout, when they changed. Columns uses its own widths (columnsWidths), the other presets
    /// panelWidths.</summary>
    private void ApplyWidths()
    {
        if (_closed || ActualWidth <= 0)
            return;
        if (_window.Manager.CurrentLayoutPreset == LayoutPreset.Columns)
        {
            ColumnsWidths columns = (_columnsDrag ?? _window.Manager.ColumnsWidths).Fitted(ColumnsAvailable);
            if (columns == _shownColumns)
                return;
            _shownColumns = columns;
            _shown = default;
            SetColumnWidths(columns.Sidebar, columns.Detail, RepoLayoutMetrics.Gap, columns.Diff);
            return;
        }

        PanelWidths widths = (_dragWidths ?? _window.Manager.PanelWidths).Fitted(Available);
        if (widths == _shown)
            return;
        _shown = widths;
        _shownColumns = null;
        SetColumnWidths(widths.Sidebar, widths.Detail, 0, 0);
    }

    /// <summary>Sets the grid's side columns, and column 4's gap and width (0 outside Columns) when they
    /// differ. A width that is not finite or is negative (never from Fitted) falls back to its minimum, as GridLength
    /// throws on it.</summary>
    private void SetColumnWidths(double sidebar, double detail, double diffGap, double diff)
    {
        static double Safe(double width, double minimum) => double.IsFinite(width) && width >= 0 ? width : minimum;
        sidebar = Safe(sidebar, RepoLayoutMetrics.SidebarMin);
        detail = Safe(detail, RepoLayoutMetrics.DetailMin);
        diff = Safe(diff, diffGap > 0 ? RepoLayoutMetrics.DiffColumnMin : 0);
        SidebarColumn.Width = new GridLength(sidebar);
        DetailColumn.Width = new GridLength(detail);
        if (DiffGapColumn.Width.Value != diffGap)
            DiffGapColumn.Width = new GridLength(diffGap);
        if (DiffColumn.Width.Value != diff)
            DiffColumn.Width = new GridLength(diff);
    }

    private void OnDividerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not PanelDivider divider || _drag is not null
            || !e.GetCurrentPoint(divider).Properties.IsLeftButtonPressed || !divider.CapturePointer(e.Pointer))
            return;
        _drag = (divider, e.GetCurrentPoint(this).Position.X, _shown, _shownColumns ?? _window.Manager.ColumnsWidths);
        e.Handled = true;
    }

    private void OnDividerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_drag is not { } drag || !ReferenceEquals(sender, drag.Divider))
            return;
        // Against the layout, which stays put while the divider moves with the panel's edge.
        double dx = e.GetCurrentPoint(this).Position.X - drag.StartX;
        if (!double.IsFinite(dx))
            return;
        if (_window.Manager.CurrentLayoutPreset == LayoutPreset.Columns)
        {
            double available = ColumnsAvailable;
            _columnsDrag = ReferenceEquals(drag.Divider, SidebarDivider)
                ? drag.ColumnsStart.DraggingSidebar(dx, available)
                : ReferenceEquals(drag.Divider, DetailDivider)
                    ? drag.ColumnsStart.DraggingDetail(dx, available)
                    : drag.ColumnsStart.DraggingDiff(dx, available);
        }
        else
        {
            _dragWidths = ReferenceEquals(drag.Divider, SidebarDivider)
                ? drag.Start.DraggingSidebar(dx, Available)
                : drag.Start.DraggingDetail(dx, Available);
        }

        ApplyWidths();
        e.Handled = true;
    }

    private void OnDividerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_drag is not { } drag || !ReferenceEquals(sender, drag.Divider))
            return;
        EndDrag();
        drag.Divider.ReleasePointerCapture(e.Pointer);
        e.Handled = true;
    }

    private void OnDividerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_drag is { } drag && ReferenceEquals(sender, drag.Divider))
            EndDrag();
    }

    /// <summary>The drag ended: its widths become the app's (saved, and every layout takes them); Columns' its
    /// own.</summary>
    private void EndDrag()
    {
        PanelWidths? widths = _dragWidths;
        ColumnsWidths? columns = _columnsDrag;
        _drag = null;
        _dragWidths = null;
        _columnsDrag = null;
        if (widths is { } ended && !_closed)
            _window.Manager.SetPanelWidths(ended);
        if (columns is { } endedColumns && !_closed)
            _window.Manager.SetColumnsWidths(endedColumns);
        ApplyWidths();
    }

    // Terminal drawer

    /// <summary>The tab's terminal drawer, for probes; null until it first shows.</summary>
    internal TerminalDrawer? Terminal => _terminal;

    // Spotlight

    /// <summary>The parts of the onboarding tour's <paramref name="target"/> in this layout (the Mac's
    /// .spotlightTarget sites at dc864cb): the graph's card, the detail panel, the terminal drawer, the sidebar's and the
    /// WIP panel's cards; empty for a target it does not hold. <see cref="SpotlightTargets"/> keeps the shown
    /// ones.</summary>
    internal IReadOnlyList<FrameworkElement> SpotlightParts(SpotlightTarget target)
    {
        switch (target)
        {
            case SpotlightTarget.Graph:
                return [_graphCard];
            case SpotlightTarget.Detail:
                return [DetailPanel];
            case SpotlightTarget.TerminalDrawer when _terminal is { } drawer:
                return [drawer];
            case SpotlightTarget.SidebarRefs or SpotlightTarget.SidebarStashesWorktrees or SpotlightTarget.SidebarPRs:
                return _sidebar.SpotlightParts(target);
            case SpotlightTarget.Staging or SpotlightTarget.CommitBox when _wipDetail is { } wip:
                return wip.SpotlightParts(target);
            default:
                return [];
        }
    }

    /// <summary>The graph's WIP row (wipRowFrame in GraphView.swift at dc864cb) in its canvas's coordinates, cut to the
    /// rows' viewport; null when the graph has no WIP row or it is scrolled out of view.</summary>
    internal (GraphCanvas Canvas, Windows.Foundation.Rect Row)? SpotlightWipRow =>
        _graph.Canvas.RowRect(_graph.RowOf(new GraphItem(GraphItemKind.Wip, "wip"))) is { } row
            ? (_graph.Canvas, row)
            : null;

    /// <summary>This layout's tab id (<see cref="ProfileTab"/>), kept once found.</summary>
    private Guid? TabId => _tabId ??= ProfileTab()?.Id;

    /// <summary>Row 2 of panel 2: the handle over the drawer's place. Constructor only.</summary>
    private Grid TerminalArea()
    {
        var area = new Grid { Visibility = Visibility.Collapsed };
        area.RowDefinitions.Add(new RowDefinition { Height = new GridLength(RepoLayoutMetrics.Gap) });
        area.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var handle = new DrawerHandle();
        handle.PointerPressed += OnTerminalHandlePressed;
        handle.PointerMoved += OnTerminalHandleMoved;
        handle.PointerReleased += OnTerminalHandleReleased;
        handle.PointerCaptureLost += (_, _) =>
        {
            if (_terminalDrag is not null)
                EndTerminalDrag();
        };
        area.Children.Add(handle);
        Grid.SetRow(area, 2);
        Grid.SetColumn(area, 2);
        PanelsGrid.Children.Add(area);
        return area;
    }

    private void OnTerminalStateChanged(Guid tabId)
    {
        if (!_closed && tabId == TabId)
            ShowTerminal();
    }

    /// <summary>The tab's drawer as <see cref="WindowTerminals"/> has it, in the call (the click's frame): made the
    /// first time it shows, then shown or collapsed with its row.</summary>
    private void ShowTerminal()
    {
        if (_closed || TabId is not { } tabId)
            return;
        TerminalDrawerState state = _window.Terminals.StateOf(tabId);
        // The drawer hides (or its shell ended) with the focus in it: what panel 2 shows takes it, the graph unless a
        // diff or tool is open above (TerminalPanel.swift returnFocusToGraph at ee39bcc); asked before the page closes
        // or collapses.
        if (!state.Shown && _isShown && _terminal is not null && _terminalArea.Visibility == Visibility.Visible
            && HasFocusInside(_terminal))
        {
            FocusPanel2();
        }

        if (state.Shown && _terminal is null)
        {
            _terminal = new TerminalDrawer(_window.Terminals, tabId, _path, _window.Manager.Preferences);
            Grid.SetRow(_terminal, 1);
            _terminalArea.Children.Add(_terminal);
        }

        _terminal?.Show(state);
        _terminalArea.Visibility = state.Shown ? Visibility.Visible : Visibility.Collapsed;
        ApplyTerminalHeight();
    }

    /// <summary>The height panel 2's cards, the handle and the drawer share (the layout's, less the banner). Stacked
    /// with a pane open: less what its graph and pane keep beyond the graph's minimum, so the drawer gives way to them
    /// (TerminalPanel.swift clamped's stackedPaneOpen at d4ecc67).</summary>
    private double TerminalAvailable => PanelsGrid.ActualHeight - PanelsGrid.RowDefinitions[0].ActualHeight
        - (_stackedPaneShown
            ? RepoLayoutMetrics.StackedGraphMin + RepoLayoutMetrics.Gap + RepoLayoutMetrics.BottomPaneMin
                - TerminalDrawer.GraphMinHeight
            : 0);

    /// <summary>Sets the drawer to the drag's or the window's height, clamped to the panel; never from a layout
    /// pass.</summary>
    private void ApplyTerminalHeight()
    {
        if (_closed || _terminal is null)
            return;
        double height = TerminalDrawer.Clamped(
            _terminalDragHeight ?? _window.Terminals.DrawerHeight, TerminalAvailable);
        if (_terminal.Height != height)
            _terminal.Height = height;
    }

    private void OnTerminalHandlePressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not DrawerHandle handle || _terminal is null || _terminalDrag is not null
            || !e.GetCurrentPoint(handle).Properties.IsLeftButtonPressed || !handle.CapturePointer(e.Pointer))
            return;
        double start = double.IsFinite(_terminal.Height) ? _terminal.Height : _terminal.ActualHeight;
        _terminalDrag = (e.GetCurrentPoint(this).Position.Y, start);
        e.Handled = true;
    }

    /// <summary>Up makes the drawer taller.</summary>
    private void OnTerminalHandleMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_terminalDrag is not { } drag)
            return;
        double dy = e.GetCurrentPoint(this).Position.Y - drag.StartY;
        if (!double.IsFinite(dy))
            return;
        _terminalDragHeight = TerminalDrawer.Clamped(drag.StartHeight - dy, TerminalAvailable);
        ApplyTerminalHeight();
        e.Handled = true;
    }

    private void OnTerminalHandleReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_terminalDrag is null)
            return;
        EndTerminalDrag();
        ((UIElement)sender).ReleasePointerCapture(e.Pointer);
        e.Handled = true;
    }

    /// <summary>The drag ended: its height becomes the window's (every drawer of this window takes it; no
    /// preference, as on the Mac).</summary>
    private void EndTerminalDrag()
    {
        double? height = _terminalDragHeight;
        _terminalDrag = null;
        _terminalDragHeight = null;
        if (height is { } ended && !_closed)
            _window.Terminals.DrawerHeight = ended;
        ApplyTerminalHeight();
    }
}

/// <summary>
/// A side panel of the repo layout: a Grid that UI Automation sees as a named group (a plain Grid has no automation
/// peer), so the sidebar and the detail can be found by name.
/// </summary>
public sealed partial class RepoPanel : Grid
{
    protected override AutomationPeer OnCreateAutomationPeer() => new RepoPanelAutomationPeer(this);

    private sealed partial class RepoPanelAutomationPeer(RepoPanel owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Group;

        protected override string GetClassNameCore() => nameof(RepoPanel);

        protected override bool IsControlElementCore() => true;
    }
}

/// <summary>A gap between two panels that drags their edge: hit-testable across its whole area, with the column-resize
/// pointer. Hidden from UI Automation, as on the Mac.</summary>
public sealed partial class PanelDivider : Grid
{
    public PanelDivider()
    {
        Background = new SolidColorBrush(Colors.Transparent);
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
    }
}

/// <summary>The gap above the terminal drawer that drags its height (TerminalPanel.swift's handle at ee39bcc,
/// 393-414): hit-testable across its whole area, with the row-resize pointer; hidden from UI Automation.</summary>
internal sealed partial class DrawerHandle : Grid
{
    public DrawerHandle()
    {
        Background = new SolidColorBrush(Colors.Transparent);
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeNorthSouth);
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
    }
}

/// <summary>
/// The view of an open pull request in panel 2 (task 8.3's PrDetailView), made by
/// <see cref="RepoLayoutView"/>'s <c>CreatePullRequestView</c> hook, once per layout, and kept across pull requests; an
/// open issue's (task 10.1's IssueDetailView, <c>CreateIssueView</c>) the same way, with
/// <see cref="RepoTabSession.IssueDetail"/> and <see cref="RepoTabSession.IssueDetailChanged"/> in place of the pull
/// request's.
/// It reads the tab session's <see cref="RepoTabSession.PullDetail"/> (with <see cref="RepoTabSession.PageHost"/> for
/// its actions) on the UI thread. Once plugged in, the layout shows it from the click's frame in every state, on a bare
/// card: it draws its own header and its content's placeholder while the state is Loading (a kept detail is Loaded in
/// the click's frame).
/// </summary>
internal interface IHostedDetailView
{
    /// <summary>The element put in the hosted card (collapsed while the placeholder or another item shows).</summary>
    FrameworkElement Element { get; }

    /// <summary>Pull request <paramref name="number"/> was opened (a row's click, its load already started): the view
    /// resets to it, in the click's call, before the layout picks the placeholder or the view.</summary>
    void Show(int number);

    /// <summary>The page's state changed (<see cref="RepoTabSession.PullDetailChanged"/>, on the UI thread, coalesced):
    /// read it again.</summary>
    void Refresh();

    /// <summary>The pull request closed (another selection, a file or tool, Esc): per-page work stops; the element is
    /// kept for the next one.</summary>
    void Hide();

    /// <summary>The layout closed (the tab, its window): everything stops.</summary>
    void Release();
}
