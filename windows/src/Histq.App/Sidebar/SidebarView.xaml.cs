using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using Histq.App.Graph;
using Histq.App.Hosting;
using Histq.App.Onboarding;
using Histq.App.Repo;
using Histq.App.Shell;
using Histq.App.Shell.Dialogs;
using Histq.App.Settings;
using Histq.App.Shell.Tabs;
using Histq.App.Support;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using VirtualKey = Windows.System.VirtualKey;

namespace Histq.App.Sidebar;

/// <summary>What a sidebar row stands for.</summary>
internal enum SidebarRowKind
{
    Local,
    Remote,
    Tag,
    Worktree,
    Stash,

    /// <summary>A folder of slash-named refs in the Local, Remote or Tags card (<c>feature</c> of <c>feature/a</c>).</summary>
    Folder,

    /// <summary>A tag only some remotes have (no local ref): the Tags card lists it dimmed, never selected or hidden,
    /// with a Fetch button.</summary>
    RemoteTag,

    /// <summary>A submodule of the Submodules card (its key: its path from the top of the repository).</summary>
    Submodule,
}

/// <summary>
/// A sidebar row as its template shows it: every text sanitized (<see cref="DisplayText.Sanitize"/>), and the graph
/// items a click reveals, the first one the graph has a row for (<see cref="Targets"/>). UI Automation names the row's
/// list item from <see cref="ToString"/>. A folder row's collapsed state changes in place (its chevron follows), so a
/// toggle keeps its list item and the keyboard focus on it.
/// </summary>
public sealed partial class SidebarRow : INotifyPropertyChanged
{
    /// <summary>A row's name and icon, but the checked-out branch's and this tab's own worktree's (bright white).</summary>
    internal const double SecondaryOpacity = 0.72;

    private readonly string _spoken;
    private bool _collapsed;

    internal SidebarRow(
        SidebarRowKind kind, string key, string name, string spoken, IReadOnlyList<GraphItem> targets, string search)
    {
        Kind = kind;
        Key = key;
        Name = name;
        _spoken = spoken;
        Targets = targets;
        Folded = SidebarFilter.Fold(search);
        Tooltip = name;
    }

    public string Name { get; }

    /// <summary>The trailing text: ahead/behind, a worktree's branch, a stash's selector.</summary>
    public string Detail { get; internal init; } = "";

    public string Glyph { get; internal init; } = "";

    public double NameOpacity { get; internal init; } = SecondaryOpacity;

    /// <summary>The pencil of a worktree with uncommitted changes.</summary>
    public Visibility ChangesVisibility { get; internal init; } = Visibility.Collapsed;

    /// <summary>The content's inset in its capsule: one step further in per remote and per folder it sits in.</summary>
    public Thickness Indent { get; internal init; } = new(10, 0, 10, 0);

    public string Tooltip { get; internal init; }

    /// <summary>A branch's pin (pinned to the left lanes) and scope (soloed).</summary>
    public Visibility PinVisibility { get; internal init; } = Visibility.Collapsed;

    public Visibility SoloVisibility { get; internal init; } = Visibility.Collapsed;

    /// <summary>A hidden ref's eye, which shows it again; disabled for a branch hidden as stale.</summary>
    public Visibility ShowAgainVisibility { get; internal init; } = Visibility.Collapsed;

    public bool CanShowAgain { get; internal init; } = true;

    public string ShowAgainTooltip { get; internal init; } = "Show Again";

    /// <summary>A tag's remote status at the row's end (TagStatusMark at 24127bc): a cloud while the remotes that have
    /// it agree (and on a remote-only row), "Local only" when no remote has it, an orange triangle when one has it at
    /// another commit; each with <see cref="StatusTooltip"/>.</summary>
    public Visibility CloudVisibility { get; internal init; } = Visibility.Collapsed;

    public Visibility LocalOnlyVisibility { get; internal init; } = Visibility.Collapsed;

    public Visibility MismatchVisibility { get; internal init; } = Visibility.Collapsed;

    /// <summary>The status mark's tooltip and UI Automation name (sanitized).</summary>
    public string StatusTooltip { get; internal init; } = "";

    /// <summary>A remote-only tag's Fetch button (a menu of its remotes when several have it).</summary>
    public Visibility FetchVisibility { get; internal init; } = Visibility.Collapsed;

    /// <summary>The Fetch button's tooltip and UI Automation name (sanitized).</summary>
    public string FetchTooltip { get; internal init; } = "";

    /// <summary>The trailing marks (status, Fetch) show.</summary>
    public Visibility MarksVisibility =>
        CloudVisibility == Visibility.Visible || LocalOnlyVisibility == Visibility.Visible
        || MismatchVisibility == Visibility.Visible || FetchVisibility == Visibility.Visible
            ? Visibility.Visible
            : Visibility.Collapsed;

    /// <summary>The eyes' margin. Ported from SidebarView.swift at 24127bc (eyeTrailing): last in a row without a detail
    /// or a mark, an eye reaches 10 epx into the capsule's padding, so its hover circle meets the capsule's edge
    /// (a4e2f0f), and 4 more over the grid's spacing before the empty detail column after it; before a detail or a mark
    /// it keeps its place, so it never covers them.</summary>
    public Thickness EyeMargin =>
        Detail.Length == 0 && MarksVisibility == Visibility.Collapsed ? new Thickness(0, 0, -14, 0) : new Thickness(0);

    /// <summary>A folder row's chevron: down while expanded, right while collapsed.</summary>
    public string FolderGlyph => _collapsed ? SidebarView.CollapsedGlyph : SidebarView.ExpandedGlyph;

    /// <summary>A folder row's chevron shows, but not while its card searches (every folder is open then).</summary>
    public Visibility FolderVisibility => Kind == SidebarRowKind.Folder && Expandable ? Visibility.Visible : Visibility.Collapsed;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>A folder row lists none of its rows; a click on it changes that.</summary>
    internal bool Collapsed
    {
        get => _collapsed;
        set
        {
            if (_collapsed == value)
                return;
            _collapsed = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FolderGlyph)));
        }
    }

    /// <summary>A folder row can collapse (false while its card searches).</summary>
    internal bool Expandable { get; init; }

    /// <summary>The refs a folder row holds, in the shown list (its own folders' included).</summary>
    internal int FolderCount { get; init; }

    /// <summary>The name a ref row's card splits into folders: the short name, a remote's branch without its remote
    /// (raw); null for a row of no folder tree.</summary>
    internal string? TreeName { get; init; }

    /// <summary>A shown branch or tag that its row's hover eye can hide (not the checked-out branch).</summary>
    internal bool CanHide { get; init; }

    /// <summary>The graph leaves the ref out (listed only while its card lists the hidden rows, dimmed).</summary>
    internal bool IsHidden { get; init; }

    internal SidebarRowKind Kind { get; }

    /// <summary>Its identity across reloads: the full ref name, the worktree's path, the stash's hash.</summary>
    internal string Key { get; }

    /// <summary>A remote branch's or its folder's remote (raw); null otherwise.</summary>
    internal string? Group { get; init; }

    /// <summary>A remote-only tag's remotes, sorted by name (raw); null for any other row.</summary>
    internal IReadOnlyList<string>? RemoteOnly { get; init; }

    /// <summary>The graph rows a click reveals, in order of preference: the changes' row (this worktree's WIP, another
    /// worktree's row), then the commit.</summary>
    internal IReadOnlyList<GraphItem> Targets { get; }

    /// <summary>The text the card's filter searches, folded (<see cref="SidebarFilter.Fold"/>).</summary>
    internal string Folded { get; }

    public override string ToString() => Kind != SidebarRowKind.Folder ? _spoken
        : string.Create(CultureInfo.InvariantCulture,
            $"{Name}, folder, {FolderCount} {(FolderCount == 1 ? "item" : "items")}, {(_collapsed ? "collapsed" : "expanded")}");
}

/// <summary>A remote's branches and their folders in the Remote card, under the remote's row (its sanitized name);
/// a folder's toggle changes its rows in place.</summary>
public sealed partial class SidebarGroup : ObservableCollection<SidebarRow>
{
    internal SidebarGroup(string remote, IEnumerable<SidebarRow> rows)
        : base(rows)
    {
        Remote = remote;
        Name = DisplayText.Sanitize(remote);
    }

    public string Name { get; }

    /// <summary>The remote's name, raw.</summary>
    internal string Remote { get; }

    public override string ToString() => "Remote " + Name;
}

/// <summary>A sidebar section's card: a Group in UI Automation, named after its title.</summary>
public sealed partial class SidebarCard : Grid
{
    protected override AutomationPeer OnCreateAutomationPeer() => new SidebarCardAutomationPeer(this);

    private sealed partial class SidebarCardAutomationPeer(SidebarCard owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Group;

        protected override string GetClassNameCore() => nameof(SidebarCard);

        protected override bool IsControlElementCore() => true;
    }
}

/// <summary>
/// A repo tab's sidebar (ported from SidebarView, App/Sidebar/SidebarView.swift at 6fa6d40 and fa39b0c, its Branches and
/// Tags tabs, and at 76522de its PRs tab):
/// the tab picker, then the shown tab's cards. Branches: Local (the checked-out branch with a check, ahead/behind or
/// "gone"), Remote (branches under their remote's row), Worktrees (this tab's own with a check; a pencil for uncommitted
/// changes; the branch, short HEAD or "missing"), Submodules (only in a repo that has some, read after the first rows:
/// <see cref="RepoTabSession.Submodules"/>), in the order and visibility of <see cref="SidebarSections"/>, then
/// Stashes (collapsed at first); a repo without submodules has no Submodules card and no gap for it, and counts it as
/// hidden. Tags: the Tags card. Each card is collapsible, counts its rows in its header and has a
/// filter (its search button opens the field; Esc closes it); a card with no rows stays collapsed. The cards show
/// capsule skeleton rows until their data first comes (<see cref="Show"/>: the graph's own data, no read here).
/// <para>
/// A click on a row (<see cref="RowInvoked"/>) selects it at once; the repo layout reveals its commit in the graph in the
/// same call. The branch and tag rows share one selection, kept across reloads and graph clicks (as the Mac's
/// sidebarSelection); a stash row is selected while its graph row is (<see cref="ShowGraphSelection"/>); worktree rows
/// are not selectable. The lists are virtualized ListViews, each in its card's share of the height.
/// </para>
/// <para>
/// The graph's view (<see cref="IRepoMenuHost"/>, the repo layout): a ref the graph leaves out is not listed, its card's
/// header then has an eye that lists the hidden rows dimmed (with a Show Again eye each, disabled for a branch hidden as
/// stale) or leaves them out again; a pinned branch has a pin, a soloed one a filter glyph; the words "hidden", "pinned",
/// "soloed" end their UI Automation names. A ref row's right click opens its menu (<see cref="RefMenus.Ref"/>), a stash
/// row's the graph row's (<see cref="GraphMenus.StashRow"/>: Apply, Pop, Drop…, Copy SHA; StashRow at 52c12c9), the Local
/// and Remote headers' "…" Hide Stale Branches and Show All Branches. The Remote header's "…" starts with Add Remote… and
/// a submenu per remote, and a remote's row has that remote's menu (<see cref="RemoteMenu"/>: Fetch, Rename…, Set URL…,
/// Push Mirror…, Remove…, Copy URL; GraphMenus.swift 964-999 at 888c259). A shown branch or tag (not the checked-out branch)
/// has an eye while hovered, which hides it; both eyes sit before the row's ahead/behind (829565f), or at the capsule's
/// edge in a row without one (a4e2f0f).
/// </para>
/// <para>
/// Slash-named refs show as a tree (<see cref="RefTree"/>, 3cfeed3): a <c>feature</c> folder row with <c>feature/a</c>
/// nested under it as <c>a</c> (the full name in its tooltip and UI Automation name), each level one step in. A click on
/// a folder collapses or expands it (<see cref="_collapsedFolders"/>), in place. The filter matches full names and keeps
/// the folders of its matches, all open. A branch or tag row's double-click checks it out (<see cref="CheckoutFlow"/>),
/// and its menu has the checkout, rename and delete items (<see cref="RefMenus.Ref"/>). The Worktrees card's "…" adds a
/// worktree or prunes the missing ones, and a worktree row's menu opens it in a tab, removes it (confirmed; Force Remove
/// for one with changes), copies its name or path or reveals it (<see cref="WorktreeMenu"/>; GraphMenus.swift 1001-1054 at
/// 888c259). Not ported yet: a worktree row's double-click open, the other operation items of the menus,
/// remotes with no fetched branch, owner avatars, the "Show Sections" button to Settings.
/// </para>
/// <para>
/// The Submodules card (ported from SubmoduleSection and SubmoduleRow, App/Sidebar/SidebarView.swift 553-704 at 888c259,
/// and RepoMenus.submodule and submodules, App/Graph/GraphMenus.swift 1055-1139): each submodule's row has a box, its
/// name (a nested one's path, one step in per submodule it is nested in), its state ("Not initialized", "Not checked
/// out", "New commits", its changes, its branch; else the recorded commit's short hash) and its path, URL (userinfo
/// removed) and state in its tooltip. A click selects it at once (the repo layout shows its detail); a double-click opens
/// a checked-out one in a tab, or initializes a top-level one with no checkout; its menu opens, updates or initializes,
/// syncs its URL, stages its new pointer, sets its URL or branch (the forms), copies its path or URL, reveals it in File
/// Explorer or removes it (confirmed; Remove Anyway for one with local modifications). A nested one only opens, copies
/// and reveals. The card's "…" adds a submodule, updates or syncs them all. A failed read shows its message in the
/// card.
/// </para>
/// <para>
/// The Tags card shows where each tag lives (SidebarView.swift 799-989 at 24127bc, <see cref="TagRemoteStatus"/> of the
/// session's <see cref="RepoTabSession.RemoteTags"/>): a cloud, "Local only" or an orange triangle at a local tag's end,
/// and the tags only a remote has as dimmed rows with a Fetch button (never selected or hidden; their menu fetches them
/// or copies their name), as its "…" menu's filter keeps them (All Tags, Local Only, Remote Only); Check Remote Tags
/// there lists every remote, the card's count turning into a spinner while a listing runs (after the spinner delay) and
/// the filter's empty row saying it checks. A remote branch's menu fetches its remote.
/// </para>
/// <para>
/// The PRs tab ("Pull requests &amp; Issues", "PRs" on its capsule; "Merge requests &amp; Issues" and "MRs" on GitLab) shows
/// the session's code host lists (<see cref="PrListSection"/>, made again on <see cref="RepoTabSession.HostingChanged"/>),
/// or the Connect card without an account for the remote's host. The session hears whether it shows
/// (<see cref="RepoTabSession.SetPrsTabShown"/>), so the lists poll only then. A row's click selects it at once and
/// raises <see cref="HostedInvoked"/> in the same call (<see cref="ClickHosted"/>): the repo layout shows its item in
/// panel 2; <see cref="ShowHostedSelection"/> follows panel 2 from outside.
/// </para>
/// </summary>
public sealed partial class SidebarView : UserControl
{
    private const string CheckGlyph = "";
    private const string LocalGlyph = "";
    private const string RemoteGlyph = "";
    private const string TagGlyph = "";
    private const string WorktreeGlyph = "";
    /// <summary>The Submodules card and each submodule's row: a box (the Mac's shippingbox).</summary>
    private const string SubmoduleGlyph = "\uE7B8";
    private const string StashGlyph = "";
    private const string SearchGlyph = "";
    internal const string ExpandedGlyph = "";
    internal const string CollapsedGlyph = "";
    private const string RefFolderGlyph = "\uE8B7";

    private const string EyeGlyph = "\uE7B3";
    private const string EyeSlashGlyph = "\uED1A";
    private const string MoreGlyph = "\uE712";

    /// <summary>A hidden ref's name and icon, listed while its card lists the hidden rows.</summary>
    private const double HiddenOpacity = 0.4;

    /// <summary>A remote-only tag's name and icon (RemoteOnlyTagRow at 24127bc).</summary>
    private const double RemoteOnlyOpacity = 0.5;

    /// <summary>One nesting step: a remote's branches under its row, a folder's rows under the folder's.</summary>
    private const double NestedIndent = 16;

    /// <summary>A folder toggle that adds or removes more rows than this makes the list again (one change per row
    /// would be slow) and scrolls the folder into view; a smaller one changes the list in place, its scroll kept.</summary>
    private const int MaxInPlaceChanges = 400;

    /// <summary>Refs (local and remote branches and tags) up to which the Local, Remote and Tags rows are made in the
    /// call; past it on a background task (<see cref="ShowRefRows"/>).</summary>
    private const int InlineRefs = 2_000;

    private SidebarSections _sections;
    private readonly List<Card> _branchCards = [];
    private readonly Card _local;
    private readonly Card _remote;
    private readonly Card _worktrees;
    private readonly Card _submodules;
    private readonly Card _stashes;
    private readonly Card _tags;

    /// <summary>The PRs tab's cards.</summary>
    private PrListSection _prs;

    // The data the cards were last made from.
    private Refs? _refs;
    private IReadOnlyList<WorktreeInfo> _worktreeList = [];
    private bool _worktreesRead;
    private WorktreeChanges? _ownChanges;
    private IReadOnlyList<Stash>? _stashList;

    /// <summary>The repo layout: the view and visibility the ref rows show, the menus' actions; null before it is set.</summary>
    private IRepoMenuHost? _host;

    /// <summary>The view and visibility the ref rows were last made with.</summary>
    private RepoViewState _view = RepoViewState.Empty;
    private LogFilter _visibility = LogFilter.None;

    /// <summary>The number of the newest Local / Remote / Tags rows build (<see cref="ShowRefRows"/>): a background
    /// build's rows are shown only while it is still the newest.</summary>
    private int _refRowsBuild;

    /// <summary>The cards a background build still owes (a newer build takes them over with its own).</summary>
    private RefCards _refRowsPending;

    /// <summary>The selected branch or tag row's full ref name; null for none.</summary>
    private string? _selectedRef;

    /// <summary>The graph's selected stash, by hash; null when the graph selects another row.</summary>
    private string? _graphStash;

    /// <summary>The selected submodule row's path; null for none (a graph row or a ref row selected since).</summary>
    private string? _selectedSubmodule;

    /// <summary>The Submodules card is in the Branches tab's stack (the repo has submodules, or their read failed), and
    /// the Branches tab says all its sections are hidden.</summary>
    private bool _submodulesStacked;
    private bool _allHiddenShown;

    /// <summary>The tab's session (from the host, once the first data comes): the Tags card's remote status and
    /// filter.</summary>
    private RepoTabSession? _session;

    /// <summary>The Tags card's spinner waits for the spinner delay, and the wait's number (a newer one or the end of the
    /// loading drops it).</summary>
    private bool _tagsSpinnerPending;
    private int _tagsSpinnerTurn;

    /// <summary>The Local, Remote and Tags cards' collapsed folders, by their row's key (<c>refs/tags/backup/</c>): as the
    /// Mac's RepoSession.collapsedRefFolders, kept for the layout's life (up to KeptLayouts recent tabs; the Mac keeps
    /// them until the tab closes), never saved. Folders start expanded.</summary>
    private readonly HashSet<string> _collapsedFolders = new(StringComparer.Ordinal);

    internal SidebarView(SidebarSections sections)
    {
        _sections = sections;
        InitializeComponent();
        _local = MakeCard(SidebarRowKind.Local, "Local", LocalGlyph, "No local branches", "branches", [0.45, 0.6, 0.35, 0.7, 0.5]);
        _remote = MakeCard(SidebarRowKind.Remote, "Remote", RemoteGlyph, "No remotes", "branches", [0.3, 0.55, 0.4]);
        _worktrees = MakeCard(SidebarRowKind.Worktree, "Worktrees", WorktreeGlyph, "No worktrees", "worktrees", [0.4, 0.55]);
        _submodules = MakeCard(SidebarRowKind.Submodule, "Submodules", SubmoduleGlyph, "No submodules", "submodules", [0.45, 0.3]);
        _stashes = MakeCard(SidebarRowKind.Stash, "Stashes", StashGlyph, "No stashes", "stashes", [0.5, 0.35]);
        _tags = MakeCard(SidebarRowKind.Tag, "Tags", TagGlyph, "No tags", "tags", [0.3, 0.45, 0.35, 0.5]);
        _stashes.Expanded = false;

        RestackBranches();
        Stack(TagsCards, [_tags]);
        _prs = MakePrs(sections);
        _prs.Refresh();
        PrsCards.Content = _prs.Root;
        LayOutTabs();
        Loaded += (_, _) =>
        {
            TextScale.Changed -= OnTextScaleChanged;
            TextScale.Changed += OnTextScaleChanged;
            OnTextScaleChanged();
            FollowSections();
        };
        Unloaded += (_, _) =>
        {
            TextScale.Changed -= OnTextScaleChanged;
            if (_followedManager is not null)
                _followedManager.SidebarSectionsChanged -= OnSectionsChanged;
            _followedManager = null;
        };
    }

    /// <summary>The manager whose <see cref="WindowManager.SidebarSectionsChanged"/> this sidebar follows while loaded.</summary>
    private WindowManager? _followedManager;

    private PrListSection MakePrs(SidebarSections sections)
    {
        var prs = new PrListSection(sections.PullRequestLists, () => _host?.Manager.OpenSettings("integrations"));
        prs.ItemInvoked += item => HostedInvoked?.Invoke(item);
        return prs;
    }

    /// <summary>Follows the manager's sections while loaded (Settings › Appearance › Sidebar); a change made while the
    /// sidebar was unloaded (a kept layout) is taken now.</summary>
    private void FollowSections()
    {
        if (_host?.Manager is not { } manager)
            return;
        if (!ReferenceEquals(_followedManager, manager))
        {
            if (_followedManager is not null)
                _followedManager.SidebarSectionsChanged -= OnSectionsChanged;
            _followedManager = manager;
            manager.SidebarSectionsChanged += OnSectionsChanged;
        }

        ApplySections(manager.SidebarSections);
    }

#if HISTQ_QA
    /// <summary>QA: the tabs whose capsule shows, and the Branches tab's stacked cards' titles in order.</summary>
    internal (IReadOnlyList<SidebarTab> Tabs, IReadOnlyList<string> BranchCards) QaLayout =>
        ([.. _sections.Tabs], [.. _branchCards.Select(card => card.Title)]);
#endif

    private void OnSectionsChanged(object? sender, EventArgs e) =>
        ApplySections(((WindowManager)sender!).SidebarSections);

    /// <summary>
    /// Takes new sections now (hidden or moved in Settings): the Branches cards are stacked again, the tab capsules laid
    /// out again and the shown tab kept, or Branches when it went away; the PRs tab's cards are made again only when its
    /// lists changed (their selection kept, their collapsed state not). UI thread.
    /// </summary>
    internal void ApplySections(SidebarSections sections)
    {
        if (ReferenceEquals(sections, _sections))
            return;
        bool listsChanged = !sections.PullRequestLists.SequenceEqual(_sections.PullRequestLists);
        _sections = sections;
        RestackBranches();
        LayOutTabs();
        if (listsChanged)
        {
            HostedItem? selected = _prs.Selected;
            _prs = MakePrs(sections);
            if (_session is { } session)
                _prs.Attach(session);
            else
                _prs.Refresh();
            PrsCards.Content = _prs.Root;
            _prs.ApplyTextScale();
            _prs.ShowSelection(selected);
            UpdatePrsTabTitle();
        }

        ShowTab(Tab);
    }

    /// <summary>The text size changed (or the sidebar loaded): the cards' shown rows, group rows and empty texts and the
    /// PRs tab's rows take it (SidebarView.swift at d4ecc67); a row shown later takes it as it is shown. The rows keep
    /// their 28 epx (SidebarMetrics.rowHeight: 28 at every size). UI thread.</summary>
    private void OnTextScaleChanged()
    {
        foreach (Card card in new[] { _local, _remote, _worktrees, _submodules, _stashes, _tags })
            TextScale.Apply(card.Body);
        _prs.ApplyTextScale();
    }

    /// <summary>A row was clicked (or invoked with the keyboard): reveal it. UI thread.</summary>
    internal event Action<SidebarRow>? RowInvoked;

    /// <summary>A pull request's or an issue's row in the PRs tab was clicked (or invoked with the keyboard): it is
    /// selected already, in this same call; show its item in panel 2 now. UI thread.</summary>
    internal event Action<HostedItem>? HostedInvoked;

    /// <summary>The PRs tab's selected row's item; null for none.</summary>
    internal HostedItem? SelectedHosted => _prs.Selected;

    /// <summary>The tab shown now.</summary>
    internal SidebarTab Tab { get; private set; } = SidebarTab.Branches;

    /// <summary>The parts of the onboarding tour's sidebar <paramref name="target"/> (SidebarView.swift at dc864cb): the
    /// tab picker goes with the shown tab's stop (Pull Requests and Issues on the PRs tab, else Branches and Tags), the
    /// Local, Remote and Tags cards make Branches and Tags, the Worktrees, Submodules and Stashes cards Stashes and
    /// Worktrees. A card of a hidden tab or out of its stack is not shown, so <see cref="SpotlightTargets"/>
    /// leaves it out.</summary>
    internal IReadOnlyList<FrameworkElement> SpotlightParts(SpotlightTarget target)
    {
        FrameworkElement picker = TabButtons.Parent as FrameworkElement ?? TabButtons;
        bool prs = Tab == SidebarTab.Prs;
        return target switch
        {
            SpotlightTarget.SidebarRefs when !prs => [picker, _local.Root, _remote.Root, _tags.Root],
            SpotlightTarget.SidebarStashesWorktrees => [_worktrees.Root, _submodules.Root, _stashes.Root],
            SpotlightTarget.SidebarPRs when prs => [picker, PrsCards],
            _ => [],
        };
    }

    /// <summary>
    /// The graph's data came (a first page, the complete log, a reload, a status or worktree change): each card whose
    /// own data changed is made again, its filter and selection kept; the others are left as they are. UI thread.
    /// </summary>
    internal void Show(GraphData data)
    {
        AttachSession();

        Refs? previous = _refs;
        bool viewChanged = _host is { } host && !(host.View.Equals(_view) && host.Visibility.Equals(_visibility));
        if (viewChanged)
        {
            _view = _host!.View;
            _visibility = _host.Visibility;
        }

        bool refsChanged = data.Refs is { } refs && (viewChanged || !refs.Equals(previous));
        if (refsChanged)
            _refs = data.Refs;
        bool worktreesChanged = data.WorktreesRead && (!_worktreesRead || !data.Worktrees.SequenceEqual(_worktreeList));
        if (worktreesChanged)
        {
            _worktreeList = data.Worktrees;
            _worktreesRead = true;
        }

        WorktreeChanges? own = data.Snapshot.Status is { } status ? WorktreeChanges.Of(status) : null;
        bool ownChanged = !Equals(own, _ownChanges);
        _ownChanges = own;

        // Only the lists that changed are made again, each at the scroll position it had (813dc7c: off the UI thread
        // for many refs).
        if (_refs is { } shown)
        {
            RefCards cards = RefCards.None;
            if (worktreesChanged || (refsChanged && (viewChanged || previous is null || !shown.LocalBranches.SequenceEqual(previous.LocalBranches))))
                cards |= RefCards.Local;
            if (refsChanged && (viewChanged || previous is null || !shown.RemoteBranches.SequenceEqual(previous.RemoteBranches)))
                cards |= RefCards.Remote;
            if (refsChanged && (viewChanged || previous is null || !shown.Tags.SequenceEqual(previous.Tags)))
                cards |= RefCards.Tags;
            if (cards != RefCards.None)
                ShowRefRows(cards);
        }

        if (_worktreesRead && (worktreesChanged || ownChanged))
            SetRows(_worktrees, WorktreeRows());
        if (_stashList is null || !data.Snapshot.Stashes.SequenceEqual(_stashList))
        {
            _stashList = data.Snapshot.Stashes;
            SetRows(_stashes, StashRows(_stashList));
        }
    }

    /// <summary>The repo layout, whose view and visibility the ref rows show and whose actions the menus run.</summary>
    internal void SetHost(IRepoMenuHost host) => _host = host;

    /// <summary>Takes the host's session once it has one (the first data, or a PRs tab shown before it): the Tags card's
    /// remote status, the Submodules card and the PRs tab's lists follow it from then on.</summary>
    private void AttachSession()
    {
        if (_session is not null || _host?.Session is not { } session)
            return;
        _session = session;
        session.RemoteTagsChanged += OnRemoteTagsChanged;
        session.SubmodulesChanged += OnSubmodulesChanged;
        session.HostingChanged += OnHostingChanged;
        if (session.Submodules is not null || session.SubmodulesFailure is not null)
            OnSubmodulesChanged();
        // The store may have resolved before this: its state shows now.
        _prs.Attach(session);
        UpdatePrsTabTitle();
        if (Tab == SidebarTab.Prs)
            session.SetPrsTabShown(true);
    }

    /// <summary>The code host's lists, connection or notice changed: the PRs tab's cards and its capsule's words
    /// follow.</summary>
    private void OnHostingChanged()
    {
        _prs.Refresh();
        UpdatePrsTabTitle();
    }

    /// <summary>The PRs capsule in the connected host's words: "PRs" ("MRs" on GitLab), its full name "Pull requests &amp;
    /// Issues" in its tooltip and UI Automation name.</summary>
    private void UpdatePrsTabTitle()
    {
        if (_session is not { } session)
            return;
        HostingKind kind = session.Hosting.Kind;
        PrsTabTitle.Text = kind.ShortNoun + "s";
        string title = kind.PullRequestsNoun + " & Issues";
        AutomationProperties.SetName(PrsTab, title);
        ToolTipService.SetToolTip(PrsTab, title);
    }

    /// <summary>A PRs tab row's click path (a pointer's, the keyboard's, a probe's): selects the row of
    /// <paramref name="item"/> at once and raises <see cref="HostedInvoked"/> in the same call. UI thread.</summary>
    internal void ClickHosted(HostedItem item) => _prs.Click(item);

    /// <summary>Panel 2 shows <paramref name="item"/> (null: no pull request or issue): the PRs tab's selection follows,
    /// raising nothing. UI thread.</summary>
    internal void ShowHostedSelection(HostedItem? item) => _prs.ShowSelection(item);

    /// <summary>The tab capsules for the tabs with a visible section (<see cref="SidebarSections.Tabs"/>), each an equal
    /// share of the picker's width.</summary>
    private void LayOutTabs()
    {
        List<SidebarTab> tabs = [.. _sections.Tabs];
        TabButtons.ColumnDefinitions.Clear();
        foreach (SidebarTab _ in tabs)
            TabButtons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        foreach ((SidebarTab tab, ToggleButton button) in new[]
        {
            (SidebarTab.Branches, BranchesTab), (SidebarTab.Tags, TagsTab), (SidebarTab.Prs, PrsTab),
        })
        {
            int column = tabs.IndexOf(tab);
            button.Visibility = column >= 0 ? Visibility.Visible : Visibility.Collapsed;
            Grid.SetColumn(button, Math.Max(column, 0));
        }
    }

    /// <summary>
    /// The graph's view or what it leaves out changed (a Hide, Solo, Pin, Show All, Hide Stale Branches; new refs): the
    /// Local, Remote and Tags rows are made again with their dimming, pins, scopes and eyes. UI thread.
    /// </summary>
    internal void ViewChanged()
    {
        if (_host is not { } host || (host.View.Equals(_view) && host.Visibility.Equals(_visibility)))
            return;
        _view = host.View;
        _visibility = host.Visibility;
        if (_refs is not null)
            ShowRefRows(RefCards.Local | RefCards.Remote | RefCards.Tags);
    }

    /// <summary>The ref cards a build makes again.</summary>
    [Flags]
    private enum RefCards
    {
        None = 0,
        Local = 1,
        Remote = 2,
        Tags = 4,

        /// <summary>The Tags rows replace the shown ones only when a row or a mark changed (the remote tags' listings
        /// came: <see cref="OnRemoteTagsChanged"/>); else only its empty row follows.</summary>
        TagsIfMarksChanged = 8,
    }

    /// <summary>
    /// What the Local, Remote and Tags rows are made from, read on the UI thread (<see cref="RefInput"/>): the refs and
    /// the worktrees the cards were last given, the graph's view and what it leaves out (with the hidden refs that are
    /// hidden as stale), and the Tags card's filter and the remotes' tag listings. The rows are then made from it alone,
    /// on any thread.
    /// </summary>
    private sealed record RefRowsInput(
        Refs Refs,
        IReadOnlyList<WorktreeInfo> Worktrees,
        RepoViewState View,
        LogFilter Visibility,
        IReadOnlySet<string> HiddenAsStale,
        TagsFilter Filter,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Listed,
        IReadOnlyList<string> Remotes,
        IReadOnlyList<string> Listable);

    /// <summary>The rows' inputs as they are now (<see cref="RefRowsInput"/>). UI thread.</summary>
    private RefRowsInput RefInput(Refs refs)
    {
        RepoTabSession? session = _session;
        IReadOnlyList<string> remotes = session?.RemoteNames ?? [];
        IReadOnlyCollection<string> unlistable = session?.RemoteTagsUnlistable ?? [];
        var stale = new HashSet<string>(StringComparer.Ordinal);
        if (_host is { } host)
        {
            foreach (string refName in _visibility.Hidden)
            {
                if (RefMenus.IsHiddenAsStale(refName, host))
                    stale.Add(refName);
            }
        }

        // A copy of the listings: the session changes its own map in place on the UI thread.
        var listed = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        foreach ((string remote, IReadOnlyDictionary<string, string> tags) in
                 session?.RemoteTags ?? new Dictionary<string, IReadOnlyDictionary<string, string>>())
            listed[remote] = tags;
        return new RefRowsInput(
            refs, _worktreeList, _view, _visibility, stale, session?.TagsFilter ?? TagsFilter.All, listed, remotes,
            [.. remotes.Where(remote => !unlistable.Contains(remote, StringComparer.Ordinal))]);
    }

    /// <summary>
    /// Makes the rows of <paramref name="cards"/> again from the inputs as they are now (<see cref="RefInput"/>) and
    /// puts them in place, each card at the scroll position it had (ported from 813dc7c, SidebarView.swift and
    /// RepoSession.swift at d4ecc67: the sidebar never stalls a reload of thousands of refs). Up to
    /// <see cref="InlineRefs"/> refs in the call, as before; past it on a background task, numbered so only the newest
    /// build's rows are shown (it takes over the cards an older one still owed); the cards keep their rows until then.
    /// UI thread.
    /// </summary>
    private void ShowRefRows(RefCards cards)
    {
        if (_refs is not { } refs)
            return;
        // With the cards an older build still owes; a full Tags build covers a marks-only one.
        cards |= _refRowsPending;
        if ((cards & RefCards.Tags) != 0)
            cards &= ~RefCards.TagsIfMarksChanged;
        int build = ++_refRowsBuild;
        RefRowsInput input = RefInput(refs);
        if (refs.LocalBranches.Count + refs.RemoteBranches.Count + refs.Tags.Count <= InlineRefs)
        {
            _refRowsPending = RefCards.None;
            TakeRefRows(input, cards, MakeRefRows(input, cards));
            return;
        }

        _refRowsPending = cards;
        DispatcherQueue dispatcher = DispatcherQueue;
        _ = Task.Run(() =>
        {
            (List<SidebarRow>?, List<SidebarRow>?, List<SidebarRow>?) made;
            try
            {
                made = MakeRefRows(input, cards);
            }
            catch (Exception error)
            {
                CrashLog.Recovered("SidebarView (ref rows not made)", error);
                return;
            }

            dispatcher.TryEnqueue(() =>
            {
                if (build != _refRowsBuild)
                    return;
                _refRowsPending = RefCards.None;
                TakeRefRows(input, cards, made);
            });
        }, CancellationToken.None);
    }

    /// <summary>The rows of <paramref name="cards"/> made from <paramref name="input"/> alone (null for a card not
    /// asked). Any thread.</summary>
    private static (List<SidebarRow>? Local, List<SidebarRow>? Remote, List<SidebarRow>? Tags) MakeRefRows(
        RefRowsInput input, RefCards cards) =>
        ((cards & RefCards.Local) != 0 ? LocalRows(input) : null,
            (cards & RefCards.Remote) != 0 ? RemoteRows(input) : null,
            (cards & (RefCards.Tags | RefCards.TagsIfMarksChanged)) != 0 ? TagRows(input) : null);

    /// <summary>Puts made rows in place, each card at its scroll position; the Tags card's empty row follows its
    /// filter. UI thread.</summary>
    private void TakeRefRows(
        RefRowsInput input, RefCards cards,
        (List<SidebarRow>? Local, List<SidebarRow>? Remote, List<SidebarRow>? Tags) made)
    {
        if (made.Local is { } local)
            SetRows(_local, local, keepOffset: true);
        if (made.Remote is { } remote)
            SetRows(_remote, remote, [.. input.Refs.RemoteBranches.Select(branch => branch.Remote).Distinct()], keepOffset: true);
        if (made.Tags is not { } tags)
            return;
        ShowTagsEmpty(input, tags.Count);
        if ((cards & RefCards.TagsIfMarksChanged) != 0 && _tags.Rows is { } old && SameMarks(old, tags))
        {
            ShowEmptyText(_tags, _tags.Rows, _tags.Shown.Count == 0);
            UpdateCard(_tags);
            return;
        }

        SetRows(_tags, tags, keepOffset: true);
    }

    /// <summary><paramref name="refName"/> was hidden: its row is no longer selected (as on the Mac).</summary>
    internal void Deselect(string refName)
    {
        if (!string.Equals(_selectedRef, refName, StringComparison.Ordinal))
            return;
        _selectedRef = null;
        foreach (Card card in new[] { _local, _remote, _tags })
            RestoreSelection(card);
    }

    /// <summary>A ref row's look for the graph's view: hidden (dimmed, with its Show Again eye), pinned, soloed, and the
    /// same in words for UI Automation.</summary>
    private readonly record struct RefLook(bool Hidden, bool Pinned, bool Soloed, bool CanShowAgain)
    {
        public string Spoken => (Hidden ? ", hidden" : "") + (Pinned ? ", pinned" : "") + (Soloed ? ", soloed" : "");
    }

    private static RefLook LookOf(RefRowsInput input, string refName)
    {
        bool hidden = input.Visibility.Hidden.Contains(refName);
        return new RefLook(
            hidden, input.View.Pinned.Contains(refName), input.View.Solo.Contains(refName),
            !(hidden && input.HiddenAsStale.Contains(refName)));
    }

    private static Visibility Shown(bool on) => on ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>The detail column no longer shows the selected submodule (a compare took its place): its row is
    /// deselected. UI thread.</summary>
    internal void ClearSubmoduleSelection()
    {
        if (_selectedSubmodule is null)
            return;
        _selectedSubmodule = null;
        RestoreSelection(_submodules);
    }

    /// <summary>The graph's selection changed: a stash row is selected while its graph row is. UI thread.</summary>
    internal void ShowGraphSelection(GraphItem? item)
    {
        _graphStash = item is { Kind: GraphItemKind.Stash } stash ? stash.Id : null;
        RestoreSelection(_stashes);
        // A graph row selected: the submodule's detail gave way (none selected: a submodule row's own click cleared it).
        if (item is not null && _selectedSubmodule is not null)
        {
            _selectedSubmodule = null;
            RestoreSelection(_submodules);
        }
    }

    // Clicks

    /// <summary>A row's click (a pointer's, the keyboard's, a probe's): selects it at once, then asks for it to be
    /// revealed.</summary>
    internal void Click(SidebarRow row)
    {
        // A remote-only tag has no local commit to reveal and is never selected.
        if (row.Kind == SidebarRowKind.RemoteTag)
            return;
        if (row.Kind is SidebarRowKind.Local or SidebarRowKind.Remote or SidebarRowKind.Tag)
        {
            _selectedRef = row.Key;
            _selectedSubmodule = null;
            foreach (Card card in new[] { _local, _remote, _tags, _submodules })
                RestoreSelection(card);
        }
        else if (row.Kind == SidebarRowKind.Submodule)
        {
            // No branch row stands for it (the Mac's sidebarSelection = nil).
            _selectedSubmodule = row.Key;
            _selectedRef = null;
            foreach (Card card in new[] { _local, _remote, _tags, _submodules })
                RestoreSelection(card);
        }

        RowInvoked?.Invoke(row);
    }

    private void OnTabClick(object sender, RoutedEventArgs e) =>
        ShowTab(ReferenceEquals(sender, TagsTab) ? SidebarTab.Tags
            : ReferenceEquals(sender, PrsTab) ? SidebarTab.Prs
            : SidebarTab.Branches);

    /// <summary>Shows <paramref name="tab"/>'s cards (Branches when it is hidden); the capsules follow, and the session
    /// hears whether the PRs tab shows (its lists poll only then).</summary>
    internal void ShowTab(SidebarTab tab)
    {
        Tab = _sections.ShownTab(tab);
        BranchesTab.IsChecked = Tab == SidebarTab.Branches;
        TagsTab.IsChecked = Tab == SidebarTab.Tags;
        PrsTab.IsChecked = Tab == SidebarTab.Prs;
        BranchesCards.Visibility = Tab == SidebarTab.Branches ? Visibility.Visible : Visibility.Collapsed;
        TagsCards.Visibility = Tab == SidebarTab.Tags ? Visibility.Visible : Visibility.Collapsed;
        PrsCards.Visibility = Tab == SidebarTab.Prs ? Visibility.Visible : Visibility.Collapsed;
        AttachSession();
        _session?.SetPrsTabShown(Tab == SidebarTab.Prs);
    }

    // Rows

    private static List<SidebarRow> LocalRows(RefRowsInput input)
    {
        Refs refs = input.Refs;
        // A branch checked out in another worktree with changes: a click shows that worktree's row.
        var dirty = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (WorktreeInfo info in input.Worktrees)
        {
            if (!info.IsCurrent && info.IsDirty && info.Worktree.Branch is { } branch)
                dirty.TryAdd(branch, info.Path);
        }

        var rows = new List<SidebarRow>(refs.LocalBranches.Count);
        foreach (LocalBranch branch in refs.LocalBranches)
        {
            string name = DisplayText.Sanitize(branch.Name);
            (string leafName, Thickness inset) = TreePlace(branch.Name, 0);
            GraphItem commit = new(GraphItemKind.Commit, branch.Commit);
            IReadOnlyList<GraphItem> targets = branch.IsHead ? [new GraphItem(GraphItemKind.Wip, "wip"), commit]
                : dirty.TryGetValue(branch.RefName, out string? path) ? [new GraphItem(GraphItemKind.Worktree, path), commit]
                : [commit];
            (string detail, string spoken) = AheadBehind(branch);
            RefLook look = LookOf(input, branch.RefName);
            string description = string.Join(", ", new[] { name, branch.IsHead ? "checked out" : "", spoken }
                .Where(part => part.Length > 0)) + look.Spoken;
            rows.Add(new SidebarRow(SidebarRowKind.Local, branch.RefName, leafName, description, targets, branch.Name)
            {
                Indent = inset,
                Tooltip = name,
                TreeName = branch.Name,
                CanHide = !look.Hidden && !branch.IsHead,
                Detail = detail,
                Glyph = branch.IsHead ? CheckGlyph : "",
                NameOpacity = look.Hidden ? HiddenOpacity : branch.IsHead ? 1 : SidebarRow.SecondaryOpacity,
                IsHidden = look.Hidden,
                PinVisibility = Shown(look.Pinned),
                SoloVisibility = Shown(look.Soloed),
                ShowAgainVisibility = Shown(look.Hidden),
                CanShowAgain = look.CanShowAgain,
                ShowAgainTooltip = look.CanShowAgain ? "Show Again" : RefMenus.StaleReason,
            });
        }

        return rows;
    }

    /// <summary>"↑2 ↓1" against the upstream, "gone" when it was deleted, and the same in words.</summary>
    private static (string Text, string Spoken) AheadBehind(LocalBranch branch)
    {
        if (branch.UpstreamGone)
            return ("gone", "upstream gone");
        var text = new List<string>(2);
        var spoken = new List<string>(2);
        if (branch.Ahead > 0)
        {
            text.Add(string.Create(CultureInfo.InvariantCulture, $"↑{branch.Ahead}"));
            spoken.Add(string.Create(CultureInfo.InvariantCulture, $"{branch.Ahead} ahead"));
        }

        if (branch.Behind > 0)
        {
            text.Add(string.Create(CultureInfo.InvariantCulture, $"↓{branch.Behind}"));
            spoken.Add(string.Create(CultureInfo.InvariantCulture, $"{branch.Behind} behind"));
        }

        return (string.Join(" ", text), string.Join(", ", spoken));
    }

    private static List<SidebarRow> RemoteRows(RefRowsInput input)
    {
        Refs refs = input.Refs;
        var rows = new List<SidebarRow>(refs.RemoteBranches.Count);
        foreach (RemoteBranch branch in refs.RemoteBranches)
        {
            // Its name under the remote's row: without "<remote>/".
            string shortName = branch.Name.Length > branch.Remote.Length + 1 && branch.Name.StartsWith(branch.Remote + "/", StringComparison.Ordinal)
                ? branch.Name[(branch.Remote.Length + 1)..]
                : branch.Name;
            RefLook look = LookOf(input, branch.RefName);
            (string leafName, Thickness inset) = TreePlace(shortName, NestedIndent);
            rows.Add(new SidebarRow(
                SidebarRowKind.Remote, branch.RefName, leafName, DisplayText.Sanitize(branch.Name) + look.Spoken,
                [new GraphItem(GraphItemKind.Commit, branch.Commit)], branch.Name)
            {
                TreeName = shortName,
                CanHide = !look.Hidden,
                NameOpacity = look.Hidden ? HiddenOpacity : SidebarRow.SecondaryOpacity,
                IsHidden = look.Hidden,
                PinVisibility = Shown(look.Pinned),
                SoloVisibility = Shown(look.Soloed),
                ShowAgainVisibility = Shown(look.Hidden),
                CanShowAgain = look.CanShowAgain,
                ShowAgainTooltip = look.CanShowAgain ? "Show Again" : RefMenus.StaleReason,
                Group = branch.Remote,
                Indent = inset,
                Tooltip = DisplayText.Sanitize(branch.Name),
            });
        }

        return rows;
    }

    /// <summary>
    /// The Tags card's rows (TagList at 24127bc): the local tags with their remote status and the tags only a remote has
    /// (<see cref="TagRemoteStatus.Classify"/> over the session's remotes but those that push elsewhere than they fetch),
    /// those <see cref="RepoTabSession.TagsFilter"/> keeps: All lists both, by name; Local Only the local tags no remote
    /// has; Remote Only the remote-only ones. Any thread (<see cref="ShowTagsEmpty"/> sets the card's empty row).
    /// </summary>
    private static List<SidebarRow> TagRows(RefRowsInput input)
    {
        Refs refs = input.Refs;
        TagsFilter filter = input.Filter;
        (IReadOnlyDictionary<string, TagRemoteStatus> statuses, IReadOnlyList<TagRemoteStatus.RemoteOnlyTag> remoteOnly) =
            TagRemoteStatus.Classify(refs.Tags, input.Listable, input.Listed);
        TagRemoteStatus StatusOf(TagRef tag) => statuses.GetValueOrDefault(tag.Name) ?? new TagRemoteStatus.Unknown();

        return filter switch
        {
            TagsFilter.LocalOnly => [.. refs.Tags.Where(tag => StatusOf(tag) is TagRemoteStatus.LocalOnly)
                .Select(tag => LocalTagRow(input, tag, StatusOf(tag)))],
            TagsFilter.RemoteOnly => [.. remoteOnly.Select(RemoteOnlyTagRow)],
            _ when remoteOnly.Count == 0 => [.. refs.Tags.Select(tag => LocalTagRow(input, tag, StatusOf(tag)))],
            _ => [.. refs.Tags.Select(tag => LocalTagRow(input, tag, StatusOf(tag)))
                .Concat(remoteOnly.Select(RemoteOnlyTagRow))
                .OrderBy(row => row.TreeName, StringComparer.Ordinal)],
        };
    }

    /// <summary>The Tags card's empty row for its filter and <paramref name="count"/> rows (TagRows.emptyText, and while
    /// some remote is unknown the filter's "not checked" row with its tooltip); it stays open while empty under a
    /// filter. UI thread.</summary>
    private void ShowTagsEmpty(RefRowsInput input, int count)
    {
        TagsFilter filter = input.Filter;
        IReadOnlyList<string> listable = input.Listable;
        bool isChecked = listable.Count > 0 && listable.All(input.Listed.ContainsKey);
        (string Text, string? Help) empty = filter != TagsFilter.All && !isChecked && count == 0
            ? UncheckedText(_session, input.Remotes, listable)
            : filter switch
            {
                TagsFilter.LocalOnly => ("No local-only tags", null),
                TagsFilter.RemoteOnly => ("No remote-only tags", null),
                _ => ("No tags", null),
            };
        (_tags.NoneText, _tags.EmptyTooltip) = empty;
        _tags.KeepsOpenWhenEmpty = filter != TagsFilter.All;
    }

    /// <summary>Local Only's or Remote Only's empty row while some remote is unknown, and its tooltip: it checks now, a
    /// check failed, none ran yet, or no remote can be checked (TagList.uncheckedText at 24127bc).</summary>
    private static (string Text, string? Help) UncheckedText(
        RepoTabSession? session, IReadOnlyList<string> remotes, IReadOnlyList<string> listable)
    {
        if (session is null)
            return ("Remote tags not checked yet", null);
        if (session.RemoteTagsLoading)
            return ("Checking remote tags…", null);
        if (session.RemoteNames is null)
            return ("Remote tags not checked yet", "Check Remote Tags in the card's menu");
        if (listable.Count > 0)
        {
            return listable.Any(remote => session.RemoteTagsStateOf(remote) == RemoteTagsState.Failed)
                ? ("Remote tags could not be checked", "Check Remote Tags in the card's menu to try again")
                : ("Remote tags not checked yet", "Check Remote Tags in the card's menu");
        }

        return remotes.Count == 0
            ? ("No remotes", "This repository has no remote")
            : ("No remote can be checked", "Each remote pushes elsewhere than it fetches");
    }

    /// <summary>A local tag's row, with its remote status mark (TagStatusMark at 24127bc) and the same in words for UI
    /// Automation.</summary>
    private static SidebarRow LocalTagRow(RefRowsInput input, TagRef tag, TagRemoteStatus status)
    {
        RefLook look = LookOf(input, tag.RefName);
        string name = DisplayText.Sanitize(tag.Name);
        (string leafName, Thickness inset) = TreePlace(tag.Name, 0);
        (string tooltip, string spoken) = status switch
        {
            TagRemoteStatus.Synced synced => ("On " + RemoteList(synced.Remotes), ", on " + RemoteList(synced.Remotes)),
            TagRemoteStatus.LocalOnly local =>
                ($"Not on {RemoteList(local.Checked)} (not pushed, or deleted there)", ", local only"),
            TagRemoteStatus.Mismatch mismatch => MismatchText(mismatch),
            _ => ("", ""),
        };
        return new SidebarRow(
            SidebarRowKind.Tag, tag.RefName, leafName, name + spoken + look.Spoken,
            [new GraphItem(GraphItemKind.Commit, tag.Commit ?? tag.Target)], tag.Name)
        {
            Glyph = TagGlyph,
            Indent = inset,
            TreeName = tag.Name,
            CanHide = !look.Hidden,
            NameOpacity = look.Hidden ? HiddenOpacity : SidebarRow.SecondaryOpacity,
            IsHidden = look.Hidden,
            ShowAgainVisibility = Shown(look.Hidden),
            CloudVisibility = Shown(status is TagRemoteStatus.Synced),
            LocalOnlyVisibility = Shown(status is TagRemoteStatus.LocalOnly),
            MismatchVisibility = Shown(status is TagRemoteStatus.Mismatch),
            StatusTooltip = tooltip,
            // The full name (the row shows its last part), then the tag's kind.
            Tooltip = name + "\n" + (tag.IsAnnotated
                ? "Annotated tag: its own object, with a message, author and date"
                : "Lightweight tag: only a name pointing at a commit, no message"),
        };
    }

    /// <summary>A mismatch's tooltip, one line per remote ("origin has it at abc1234, this repo at def5678"), and the
    /// same for UI Automation.</summary>
    private static (string Tooltip, string Spoken) MismatchText(TagRemoteStatus.Mismatch mismatch)
    {
        List<string> lines = [.. mismatch.Entries.Select(entry =>
            $"{DisplayText.Sanitize(entry.Remote)} has it at {ShortId(entry.RemoteObject)}, this repo at {ShortId(entry.LocalObject)}")];
        return (string.Join("\n", lines), ", " + string.Join("; ", lines));
    }

    /// <summary>An object id's first 7 characters, sanitized (a remote's listing is not trusted).</summary>
    private static string ShortId(string id) => DisplayText.Sanitize(id.Length > 7 ? id[..7] : id);

    /// <summary>Remote names, sanitized, comma-separated.</summary>
    private static string RemoteList(IReadOnlyList<string> remotes) =>
        string.Join(", ", remotes.Select(remote => DisplayText.Sanitize(remote)));

    /// <summary>A tag only <paramref name="tag"/>'s remotes have (RemoteOnlyTagRow at 24127bc): dimmed, with a cloud and
    /// a Fetch button; its key is the tag's would-be ref name.</summary>
    private static SidebarRow RemoteOnlyTagRow(TagRemoteStatus.RemoteOnlyTag tag)
    {
        string name = DisplayText.Sanitize(tag.Name);
        (string leafName, Thickness inset) = TreePlace(tag.Name, 0);
        string onRemotes = $"On {RemoteList(tag.Remotes)}, not in this repo";
        return new SidebarRow(SidebarRowKind.RemoteTag, "refs/tags/" + tag.Name, leafName, $"Tag {name}, {onRemotes}", [], tag.Name)
        {
            Glyph = TagGlyph,
            Indent = inset,
            TreeName = tag.Name,
            NameOpacity = RemoteOnlyOpacity,
            Tooltip = name,
            CloudVisibility = Visibility.Visible,
            StatusTooltip = onRemotes,
            FetchVisibility = Visibility.Visible,
            FetchTooltip = tag.Remotes.Count == 1
                ? $"Fetch {name} from {DisplayText.Sanitize(tag.Remotes[0])}"
                : $"Fetch {name} from a remote",
            RemoteOnly = tag.Remotes,
        };
    }

    /// <summary>The session's remote tags, their listings or the filter changed: the Tags card's rows are made again
    /// when a mark or a row changed, at the scroll position the list had (the M5 carry-over: a listing that changes
    /// every mark at once no longer scrolls it to the top), else only its empty row; its spinner follows the listings.
    /// UI thread.</summary>
    private void OnRemoteTagsChanged()
    {
        UpdateTagsSpinner();
        if (_refs is not null)
            ShowRefRows(RefCards.TagsIfMarksChanged);
    }

    /// <summary>The same rows with the same marks, in the same order.</summary>
    private static bool SameMarks(IReadOnlyList<SidebarRow> old, IReadOnlyList<SidebarRow> rows) =>
        old.Count == rows.Count && old.Zip(rows).All(pair =>
            pair.First.Kind == pair.Second.Kind
            && string.Equals(pair.First.Key, pair.Second.Key, StringComparison.Ordinal)
            && pair.First.CloudVisibility == pair.Second.CloudVisibility
            && pair.First.LocalOnlyVisibility == pair.Second.LocalOnlyVisibility
            && pair.First.MismatchVisibility == pair.Second.MismatchVisibility
            && string.Equals(pair.First.StatusTooltip, pair.Second.StatusTooltip, StringComparison.Ordinal)
            && string.Equals(pair.First.FetchTooltip, pair.Second.FetchTooltip, StringComparison.Ordinal));

    /// <summary>The Tags card's count turns into a spinner while a listing of remote tags runs, after the spinner delay
    /// (a quick listing never flashes it), and back when none runs. UI thread.</summary>
    private void UpdateTagsSpinner()
    {
        if (_tags.Spinner is not { } spinner)
            return;
        if (_session?.RemoteTagsLoading != true)
        {
            _tagsSpinnerTurn++;
            _tagsSpinnerPending = false;
            spinner.IsActive = false;
            spinner.Visibility = Visibility.Collapsed;
            _tags.CountText.Visibility = Visibility.Visible;
            return;
        }

        if (_tagsSpinnerPending || spinner.Visibility == Visibility.Visible)
            return;
        _tagsSpinnerPending = true;
        _ = ShowTagsSpinnerAsync(++_tagsSpinnerTurn, spinner);
    }

    private async Task ShowTagsSpinnerAsync(int turn, ProgressRing spinner)
    {
        await Task.Delay(PaletteResources.TimeSpan("SpinnerDelay"));
        if (turn != _tagsSpinnerTurn || _session?.RemoteTagsLoading != true)
            return;
        _tagsSpinnerPending = false;
        _tags.CountText.Visibility = Visibility.Collapsed;
        spinner.Visibility = Visibility.Visible;
        spinner.IsActive = true;
    }

    /// <summary>The Tags card's "…": the filter (All Tags, Local Only, Remote Only), then Check Remote Tags.</summary>
    private void ShowTagsViewMenu(Button button)
    {
        if (_session is { } session && RefMenus.Build(actions => RefMenus.TagsView(session, SetTagsFilter, actions)) is { } menu)
            menu.ShowAt(button);
    }

    /// <summary>A filter of the Tags card's menu: its rows change at once.</summary>
    private void SetTagsFilter(TagsFilter filter)
    {
        if (_session is not { } session || session.TagsFilter == filter)
            return;
        session.TagsFilter = filter;
        if (_refs is not { } refs)
            return;
        // At once and from the top (another list), even for many tags. A background build in flight is dropped (its Tags
        // rows have the old filter); the other cards it owed are made again.
        RefRowsInput input = RefInput(refs);
        List<SidebarRow> rows = TagRows(input);
        RefCards owed = _refRowsPending & ~(RefCards.Tags | RefCards.TagsIfMarksChanged);
        _refRowsPending = RefCards.None;
        _refRowsBuild++;
        ShowTagsEmpty(input, rows.Count);
        SetRows(_tags, rows);
        if (owed != RefCards.None)
            ShowRefRows(owed);
    }

    /// <summary>A remote-only tag's Fetch button: fetches it from its one remote, or opens a menu of its remotes.</summary>
    private void OnTagFetchClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: SidebarRow { RemoteOnly: { Count: > 0 } remotes } row } button
            || _session is not { } session)
        {
            return;
        }

        string tag = ShortName(row.Key);
        if (remotes.Count == 1)
        {
            _ = session.FetchTagAsync(remotes[0], tag);
            return;
        }

        RefMenus.Build(actions => remotes.Select(remote =>
            (MenuFlyoutItemBase)actions.Item(DisplayText.Sanitize(remote), () => _ = session.FetchTagAsync(remote, tag))))
            ?.ShowAt(button);
    }

    /// <summary>
    /// A ref's place in its card's folder tree (<see cref="RefTree"/> of <paramref name="treeName"/>, raw): its row's name,
    /// the last name component (sanitized), and its content inset, one <see cref="NestedIndent"/> per folder past
    /// <paramref name="indent"/>. A ref's place depends on its own name only, so its row is made with it once.
    /// </summary>
    private static (string Name, Thickness Inset) TreePlace(string treeName, double indent)
    {
        IReadOnlyList<RefTreeRow<string>> rows = RefTree.Rows([treeName], name => name);
        RefTreeRow<string> leaf = rows[rows.Count - 1];
        return (DisplayText.Sanitize(leaf.Name), Inset(indent + (leaf.Depth * NestedIndent)));
    }

    /// <summary>The widest indent a row gets (ten nesting steps), however deep a crafted ref name nests.</summary>
    private const double MaxIndent = 10 * NestedIndent;

    /// <summary>A row's content inset in its capsule, <paramref name="indent"/> (0 to <see cref="MaxIndent"/>) in from
    /// the capsule's own padding.</summary>
    private static Thickness Inset(double indent) => new(10 + Math.Clamp(indent, 0, MaxIndent), 0, 10, 0);

    /// <summary>
    /// <paramref name="leaves"/> (ref rows of one card or remote, in order) as their folder tree: a folder row before its
    /// rows, the rows of a collapsed folder left out (none while <paramref name="searching"/>, which opens every folder,
    /// as on the Mac). <paramref name="prefix"/> (<c>refs/heads/</c>, <c>refs/remotes/origin/</c>) makes each folder's
    /// key; <paramref name="reuse"/> hands back the folder rows a list already holds, so a toggle keeps them.
    /// </summary>
    private List<SidebarRow> TreeRows(
        IReadOnlyList<SidebarRow> leaves, string prefix, double indent, bool searching, string? group,
        IReadOnlyDictionary<string, SidebarRow>? reuse = null)
    {
        IReadOnlyList<RefTreeRow<SidebarRow>> tree = RefTree.Rows(
            leaves, row => row.TreeName ?? "", path => !searching && _collapsedFolders.Contains(prefix + path + "/"));
        var rows = new List<SidebarRow>(tree.Count);
        foreach (RefTreeRow<SidebarRow> node in tree)
        {
            if (node is RefTreeRow<SidebarRow>.Leaf leaf)
            {
                rows.Add(leaf.Ref);
                continue;
            }

            string key = prefix + node.Id;
            bool collapsed = !searching && _collapsedFolders.Contains(key);
            if (reuse is not null && reuse.TryGetValue(key, out SidebarRow? kept))
            {
                rows.Add(kept);
            }
            else
            {
                var folder = (RefTreeRow<SidebarRow>.Folder)node;
                string path = DisplayText.Sanitize(ShortName(prefix + folder.Path));
                rows.Add(new SidebarRow(SidebarRowKind.Folder, key, DisplayText.Sanitize(node.Name), "", [], "")
                {
                    Glyph = RefFolderGlyph,
                    Indent = Inset(indent + (node.Depth * NestedIndent)),
                    Tooltip = path,
                    Group = group,
                    Expandable = !searching,
                    Collapsed = collapsed,
                    FolderCount = folder.Count,
                });
            }
        }

        return rows;
    }

    private List<SidebarRow> WorktreeRows()
    {
        var rows = new List<SidebarRow>(_worktreeList.Count);
        foreach (WorktreeInfo info in _worktreeList)
        {
            Worktree worktree = info.Worktree;
            // Its branch, else its short HEAD when detached ("bare" for a bare one), as the Mac's headLabel.
            string head = worktree.Branch is { } branch
                ? (branch.StartsWith("refs/heads/", StringComparison.Ordinal) ? branch["refs/heads/".Length..] : branch)
                : worktree.Head is { } sha ? sha[..Math.Min(7, sha.Length)] : worktree.IsBare ? "bare" : "";
            string name = DisplayText.Sanitize(info.Name);
            string label = DisplayText.Sanitize(head);
            // This tab's own changes come from its status, another worktree's from its own read.
            WorktreeChanges? changes = info.IsCurrent ? _ownChanges : info.Changes;
            bool dirty = changes is { IsEmpty: false };
            var targets = new List<GraphItem>(2);
            if (info.IsCurrent)
                targets.Add(new GraphItem(GraphItemKind.Wip, "wip"));
            else if (info.IsDirty)
                targets.Add(new GraphItem(GraphItemKind.Worktree, info.Path));
            if (worktree.Head is { } headCommit)
                targets.Add(new GraphItem(GraphItemKind.Commit, headCommit));
            string spoken = $"Worktree {name}, {label}{(dirty ? ", uncommitted changes" : "")}";
            rows.Add(new SidebarRow(SidebarRowKind.Worktree, info.Path, name, spoken, targets, $"{info.Name} {head}")
            {
                Detail = worktree.IsPrunable ? "missing" : label,
                Glyph = info.IsCurrent ? CheckGlyph : WorktreeGlyph,
                NameOpacity = info.IsCurrent ? 1 : SidebarRow.SecondaryOpacity,
                ChangesVisibility = dirty ? Visibility.Visible : Visibility.Collapsed,
                Tooltip = DisplayText.Sanitize(info.Path)
                    + (dirty ? string.Create(CultureInfo.InvariantCulture, $"\nUncommitted changes: {changes!.Unstaged} unstaged · {changes.Staged} staged") : ""),
            });
        }

        return rows;
    }

    /// <summary>The session's submodules changed (a read came or failed): the Submodules card's rows, or the read's
    /// message as its empty row (kept open); the Branches tab restacked when the card comes or goes. UI thread.</summary>
    private void OnSubmodulesChanged()
    {
        if (_session is not { } session)
            return;
        if (session.Submodules is { } list)
        {
            _submodules.NoneText = "No submodules";
            _submodules.KeepsOpenWhenEmpty = false;
            SetRows(_submodules, SubmoduleRows(list));
        }
        else if (session.SubmodulesFailure is { } failure)
        {
            // Already redacted by the session; one line, capped.
            _submodules.NoneText = DisplayText.Sanitize(failure.Split('\n')[0], NameMaxLength);
            _submodules.KeepsOpenWhenEmpty = true;
            SetRows(_submodules, []);
        }

        (bool stacked, bool allHidden) = BranchesLayout();
        if (stacked != _submodulesStacked || allHidden != _allHiddenShown)
            RestackBranches();
    }

    /// <summary>The Submodules card's longest failure text and submodule name.</summary>
    private const int NameMaxLength = 200;

    /// <summary>
    /// The Submodules card's rows (SubmoduleRow at 888c259), in the list's order: a box, the name (a nested one's path,
    /// one <see cref="NestedIndent"/> in per submodule it is nested in), its state chips as the detail (else the
    /// recorded commit's short hash), and its path, URL (userinfo removed) and chips in the tooltip. No graph target: a
    /// click shows its panel.
    /// </summary>
    private static List<SidebarRow> SubmoduleRows(IReadOnlyList<Submodule> list)
    {
        var rows = new List<SidebarRow>(list.Count);
        foreach (Submodule submodule in list)
        {
            int depth = list.Count(parent => submodule.Path.StartsWith(parent.Path + "/", StringComparison.Ordinal));
            string name = DisplayText.Sanitize(depth == 0 ? submodule.Name : submodule.Path);
            string path = DisplayText.Sanitize(submodule.Path);
            List<string> chips = SubmoduleChips(submodule);
            var tooltip = new List<string> { path };
            if (submodule.Url is { } url)
                tooltip.Add(DisplayText.Sanitize(DisplayText.RedactUrlCredentials(url)));
            if (chips.Count > 0)
                tooltip.Add(string.Join(" · ", chips));
            string branch = submodule.State is SubmoduleState.CheckedOut { Branch: { } checkedOutBranch } ? checkedOutBranch : "";
            string recorded = submodule.RecordedCommit[..Math.Min(7, submodule.RecordedCommit.Length)];
            rows.Add(new SidebarRow(
                SidebarRowKind.Submodule, submodule.Path, name, string.Join(", ", ["Submodule " + path, .. chips]), [],
                $"{submodule.Name} {submodule.Path} {branch}")
            {
                Detail = chips.Count > 0 ? string.Join(" · ", chips) : DisplayText.Sanitize(recorded),
                Glyph = SubmoduleGlyph,
                Indent = Inset(depth * NestedIndent),
                Tooltip = string.Join("\n", tooltip),
            });
        }

        return rows;
    }

    /// <summary>A submodule's state chips (SubmoduleRow.chips at 888c259), sanitized: not initialized or not checked out,
    /// new commits when its checkout is off the recorded commit, its uncommitted changes, its branch.</summary>
    private static List<string> SubmoduleChips(Submodule submodule)
    {
        var chips = new List<string>(4);
        if (submodule.State is SubmoduleState.NotInitialized)
            chips.Add("Not initialized");
        else if (submodule.State is SubmoduleState.NotCheckedOut)
            chips.Add("Not checked out");
        if (submodule.IsMoved)
            chips.Add("New commits");
        if (submodule.ChangeCount > 0)
        {
            chips.Add(submodule.ChangeCount == 1
                ? "1 change"
                : submodule.ChangeCount.ToString(CultureInfo.InvariantCulture) + " changes");
        }

        if (submodule.State is SubmoduleState.CheckedOut { Branch: { } branch })
            chips.Add(DisplayText.Sanitize(branch));
        return chips;
    }

    private static List<SidebarRow> StashRows(IReadOnlyList<Stash> stashes) =>
        [.. stashes.Select(stash =>
        {
            string message = DisplayText.Sanitize(stash.Message);
            return new SidebarRow(
                SidebarRowKind.Stash, stash.Hash, message, $"Stash {stash.Selector}, {message}",
                [new GraphItem(GraphItemKind.Stash, stash.Hash)], $"{stash.Selector} {stash.Message}")
            {
                Detail = stash.Selector,
                Glyph = StashGlyph,
                Tooltip = $"{stash.Selector}: {message}",
            };
        })];

    // Cards

    /// <summary>A card's parts and state.</summary>
    private sealed class Card
    {
        public required SidebarRowKind Kind { get; init; }
        public required string Title { get; init; }
        /// <summary>The empty row when it has no rows, and that row's tooltip (the Tags card's change with its
        /// filter).</summary>
        public required string NoneText { get; set; }
        public string? EmptyTooltip { get; set; }

        /// <summary>It stays open with no rows, its empty row showing (the Tags card under a filter: keepsOpenWhenEmpty
        /// at 24127bc).</summary>
        public bool KeepsOpenWhenEmpty { get; set; }

        /// <summary>The Tags card's spinner in place of its count while remote tags are listed; null for the others.</summary>
        public ProgressRing? Spinner { get; init; }
        public required string Noun { get; init; }
        public required SidebarCard Root { get; init; }
        public required FontIcon Chevron { get; init; }
        public required TextBlock CountText { get; init; }
        public required Button SearchButton { get; init; }

        /// <summary>The header's eye while some rows are hidden (HiddenRowsToggle): lists them or leaves them out.</summary>
        public required Button EyeButton { get; init; }

        /// <summary>The Local and Remote cards' "…" menu (Hide Stale Branches, Show All Branches), the Tags card's
        /// (its filter, Check Remote Tags); null for the others.</summary>
        public Button? MenuButton { get; init; }
        public required TextBox Filter { get; init; }
        public required Grid Body { get; init; }
        public required ListView List { get; init; }
        public required TextBlock EmptyText { get; init; }
        public required StackPanel Skeleton { get; init; }

        public bool Expanded { get; set; } = true;
        public bool Searching { get; set; }

        /// <summary>The hidden rows are listed (dimmed), as the header's eye says.</summary>
        public bool ShowsHidden { get; set; }

        /// <summary>Its rows the graph leaves out.</summary>
        public int HiddenCount { get; set; }

        /// <summary>Its rows; null until its data first comes (skeleton rows meanwhile).</summary>
        public IReadOnlyList<SidebarRow>? Rows { get; set; }

        /// <summary>The rows its list holds now (through its filter).</summary>
        public IReadOnlyList<SidebarRow> Shown { get; set; } = [];

        /// <summary>The Remote card's remotes, in order (raw names); null for the other cards.</summary>
        public IReadOnlyList<string>? Groups { get; set; }

        /// <summary>The Remote card's listed remotes, as its list holds them; null for the other cards.</summary>
        public List<SidebarGroup>? ShownGroups { get; set; }

        /// <summary>The full ref prefix of the Local and Tags cards' folder trees (<c>refs/heads/</c>,
        /// <c>refs/tags/</c>); null for a card with no tree (the Remote card's comes from each remote).</summary>
        public string? FolderPrefix { get; init; }

        /// <summary>The grid the card is stacked in, and its row there.</summary>
        public Grid? Stack { get; set; }

        /// <summary>The rows it lists (the hidden ones only while it lists them): the header's count.</summary>
        public int Count => (Rows?.Count ?? 0) - (ShowsHidden ? 0 : HiddenCount);

        /// <summary>Its rows show (a card with none listed stays collapsed).</summary>
        public bool IsOpen => Expanded && (Rows is null || Count > 0 || KeepsOpenWhenEmpty);
    }

    private Card MakeCard(SidebarRowKind kind, string title, string glyph, string noneText, string noun, double[] skeleton)
    {
        var root = new SidebarCard
        {
            Background = PaletteResources.Brush("SheetCardBrush"),
            BorderBrush = PaletteResources.Brush("SheetCardBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = (CornerRadius)Application.Current.Resources["CardCornerRadius"],
        };
        AutomationProperties.SetName(root, title);
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        Brush clear = (Brush)Resources["SidebarClearBrush"];
        Brush hover = PaletteResources.Brush("HoverFillBrush");
        Brush pressed = PaletteResources.Brush("PressedFillBrush");

        // The header: the toggle (chevron, icon, title), the count, the search button.
        var header = new Grid { Height = PaletteResources.Double("CardHeaderHeight"), Padding = new Thickness(4, 0, 6, 0), ColumnSpacing = 4 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int column = 0; column < 4; column++)
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var chevron = new FontIcon { Glyph = ExpandedGlyph, FontSize = 9, Width = 12 };
        var titleText = new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        label.Children.Add(chevron);
        label.Children.Add(new FontIcon { Glyph = glyph, FontSize = 13 });
        label.Children.Add(titleText);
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
        TabStrip.StyleButton(toggle, clear, hover, pressed);
        AutomationProperties.SetName(toggle, title);
        header.Children.Add(toggle);

        var count = new TextBlock { FontSize = 12, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(count, 1);
        header.Children.Add(count);
        ProgressRing? spinner = null;
        if (kind == SidebarRowKind.Tag)
        {
            // In the count's place while remote tags are listed.
            spinner = new ProgressRing
            {
                Width = 12,
                Height = 12,
                IsActive = false,
                Visibility = Visibility.Collapsed,
                VerticalAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetName(spinner, "Checking remote tags");
            Grid.SetColumn(spinner, 1);
            header.Children.Add(spinner);
        }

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
        TabStrip.StyleButton(search, clear, hover, pressed);
        AutomationProperties.SetName(search, "Search " + title);
        ToolTipService.SetToolTip(search, "Search " + title);
        Grid.SetColumn(search, 2);
        header.Children.Add(search);

        Button HeaderButton(string glyph, int column)
        {
            var button = new Button
            {
                Content = new FontIcon { Glyph = glyph, FontSize = 12 },
                Width = 24,
                Height = 24,
                Padding = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center,
                CornerRadius = new CornerRadius(12),
            };
            TabStrip.StyleButton(button, clear, hover, pressed);
            Grid.SetColumn(button, column);
            header.Children.Add(button);
            return button;
        }

        Button eye = HeaderButton(EyeSlashGlyph, 3);
        eye.Visibility = Visibility.Collapsed;
        Button? more = null;
        if (kind is SidebarRowKind.Local or SidebarRowKind.Remote or SidebarRowKind.Tag or SidebarRowKind.Worktree
            or SidebarRowKind.Submodule)
        {
            more = HeaderButton(MoreGlyph, 4);
            AutomationProperties.SetName(more, kind switch
            {
                SidebarRowKind.Local => "Local branch actions",
                SidebarRowKind.Remote => "Remote actions",
                SidebarRowKind.Worktree => "Worktree actions",
                SidebarRowKind.Submodule => "Submodule actions",
                _ => "Tag actions",
            });
            ToolTipService.SetToolTip(more, kind switch
            {
                SidebarRowKind.Local => "Local branches",
                SidebarRowKind.Remote => "Remotes",
                SidebarRowKind.Worktree => "Worktrees",
                SidebarRowKind.Submodule => "Submodules",
                _ => "Tags",
            });
        }

        root.Children.Add(header);

        var filter = new TextBox
        {
            PlaceholderText = "Filter by name",
            Margin = new Thickness(8, 0, 8, 6),
            Visibility = Visibility.Collapsed,
        };
        AutomationProperties.SetName(filter, "Filter " + title);
        Grid.SetRow(filter, 1);
        root.Children.Add(filter);

        // The rows: the list, the empty text over it, the skeleton until the data comes.
        var body = new Grid { Padding = new Thickness(6, 0, 6, 6) };
        Grid.SetRow(body, 2);
        var list = new ListView
        {
            SelectionMode = kind == SidebarRowKind.Worktree ? ListViewSelectionMode.None : ListViewSelectionMode.Single,
            IsItemClickEnabled = true,
            // Arrow keys move the focus only; Enter or Space clicks (ItemClick), as a pointer does.
            SingleSelectionFollowsFocus = false,
            ItemTemplate = (DataTemplate)Resources["SidebarRowTemplate"],
            ItemContainerStyle = (Style)Resources["SidebarRowStyle"],
            Visibility = Visibility.Collapsed,
        };
        AutomationProperties.SetName(list, title);
        if (kind == SidebarRowKind.Remote)
        {
            var headerStyle = (Style)Resources["SidebarGroupHeaderStyle"];
            list.GroupStyle.Add(new GroupStyle
            {
                HeaderTemplate = (DataTemplate)Resources["SidebarGroupTemplate"],
                HeaderContainerStyle = headerStyle,
                HidesIfEmpty = false,
            });
            // A remote's row takes the text size as it is shown: a reused one at once, a new one once loaded (the
            // list's own container at Regular, as before the setting).
            list.ChoosingGroupHeaderContainer += (_, args) =>
            {
                if (args.GroupHeaderContainer is { } reused)
                {
                    TextScale.Apply(reused);
                    return;
                }

                if (TextScale.Size == TextSize.Regular)
                    return;
                var header = new ListViewHeaderItem { Style = headerStyle };
                header.Loaded += (_, _) => TextScale.Apply(header);
                args.GroupHeaderContainer = header;
            };
        }

        var empty = new TextBlock
        {
            FontSize = 13,
            Opacity = 0.6,
            Margin = new Thickness(10, 4, 10, 4),
            Visibility = Visibility.Collapsed,
        };
        var bars = new StackPanel { IsHitTestVisible = false };
        AutomationProperties.SetAccessibilityView(bars, AccessibilityView.Raw);
        Brush skeletonBrush = (Brush)Resources["SidebarSkeletonBrush"];
        foreach (double fraction in skeleton)
        {
            var row = new Grid { Height = 28, Padding = new Thickness(10, 0, 10, 0), ColumnSpacing = 4 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(new Border { Width = 14, Height = 14, CornerRadius = new CornerRadius(7), Background = skeletonBrush, HorizontalAlignment = HorizontalAlignment.Left });
            var bar = new Border { Width = 180 * fraction, Height = 11, CornerRadius = new CornerRadius(5.5), Background = skeletonBrush, HorizontalAlignment = HorizontalAlignment.Left };
            Grid.SetColumn(bar, 1);
            row.Children.Add(bar);
            bars.Children.Add(row);
        }

        body.Children.Add(list);
        body.Children.Add(empty);
        body.Children.Add(bars);
        root.Children.Add(body);

        var card = new Card
        {
            Kind = kind,
            Title = title,
            NoneText = noneText,
            Noun = noun,
            Root = root,
            Chevron = chevron,
            CountText = count,
            SearchButton = search,
            EyeButton = eye,
            MenuButton = more,
            Spinner = spinner,
            Filter = filter,
            Body = body,
            List = list,
            EmptyText = empty,
            Skeleton = bars,
            FolderPrefix = kind switch
            {
                SidebarRowKind.Local => "refs/heads/",
                SidebarRowKind.Tag => "refs/tags/",
                _ => null,
            },
        };
        toggle.Click += (_, _) => ToggleExpanded(card);
        eye.Click += (_, _) => ToggleShowsHidden(card);
        if (more is not null && kind == SidebarRowKind.Tag)
            more.Click += (_, _) => ShowTagsViewMenu(more);
        else if (more is not null && kind == SidebarRowKind.Remote)
            more.Click += (_, _) => ShowRemotesMenu(more);
        else if (more is not null && kind == SidebarRowKind.Worktree)
            more.Click += (_, _) => ShowWorktreesMenu(more);
        else if (more is not null && kind == SidebarRowKind.Submodule)
            more.Click += (_, _) => ShowSubmodulesMenu(more);
        else if (more is not null)
            more.Click += (_, _) => ShowBranchViewMenu(more);
        list.ContextRequested += (_, e) => OnRowContextRequested(card, e);
        list.DoubleTapped += (_, e) => OnRowDoubleTapped(card, e);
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
        list.ItemClick += (_, e) =>
        {
            if (e.ClickedItem is SidebarRow { Kind: SidebarRowKind.Folder } folder)
                ToggleFolder(card, folder);
            else if (e.ClickedItem is SidebarRow { Kind: SidebarRowKind.RemoteTag })
                RestoreSelection(card);
            else if (e.ClickedItem is SidebarRow row)
                Click(row);
        };
        // A folder row and a remote-only tag's are never selected: a click on one gives the selection back to the
        // selected ref's row.
        list.SelectionChanged += (_, _) =>
        {
            if (list.SelectedItem is SidebarRow { Kind: SidebarRowKind.Folder or SidebarRowKind.RemoteTag })
                RestoreSelection(card);
        };
        return card;
    }

    /// <summary>The Branches tab with Local, Remote and Worktrees all hidden: says so.</summary>
    private static Border HiddenSectionsCard()
    {
        var text = new StackPanel { Spacing = 8, Padding = (Thickness)Application.Current.Resources["CardPadding"] };
        text.Children.Add(new TextBlock { Text = "All sections are hidden", FontSize = 13, FontWeight = FontWeights.SemiBold });
        text.Children.Add(new TextBlock
        {
            Text = "Local, Remote, Worktrees and Submodules are hidden in Settings › Appearance.",
            FontSize = 12,
            Opacity = 0.6,
            TextWrapping = TextWrapping.Wrap,
        });
        var card = new Border
        {
            Child = text,
            Background = PaletteResources.Brush("SheetCardBrush"),
            BorderBrush = PaletteResources.Brush("SheetCardBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = (CornerRadius)Application.Current.Resources["CardCornerRadius"],
        };
        AutomationProperties.SetName(card, "Branches");
        return card;
    }

    /// <summary>
    /// Stacks the Branches tab's cards in the order of <see cref="SidebarSections"/>, then Stashes; the Submodules card
    /// only while the repo has submodules (or their read failed), so a repo without any has no row and no extra gap for
    /// it (90e3ace at 888c259: a collapsed card's row would still take the grid's spacing). With no card left (every
    /// section hidden, or only Submodules visible in a repo without any) the tab says all its sections are hidden;
    /// while the submodules of such a tab are not read yet it shows Stashes alone, as the Mac does. Constructor and
    /// <see cref="OnSubmodulesChanged"/>. UI thread.
    /// </summary>
    private void RestackBranches()
    {
        IReadOnlyList<SidebarSectionId> ids = _sections.Ids(SidebarTab.Branches);
        (_submodulesStacked, bool allHidden) = BranchesLayout();
        _allHiddenShown = allHidden;
        foreach (Card card in _branchCards)
            card.Stack = null;
        _branchCards.Clear();
        BranchesCards.Children.Clear();
        BranchesCards.RowDefinitions.Clear();
        if (allHidden)
        {
            BranchesCards.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            BranchesCards.Children.Add(HiddenSectionsCard());
            return;
        }

        foreach (SidebarSectionId id in ids)
        {
            switch (id)
            {
                case SidebarSectionId.Local: _branchCards.Add(_local); break;
                case SidebarSectionId.Remote: _branchCards.Add(_remote); break;
                case SidebarSectionId.Worktrees: _branchCards.Add(_worktrees); break;
                case SidebarSectionId.Submodules when _submodulesStacked: _branchCards.Add(_submodules); break;
            }
        }

        _branchCards.Add(_stashes);
        Stack(BranchesCards, _branchCards);
    }

    /// <summary>The Branches tab's layout now: the Submodules card is stacked (shown in Settings, and the repo has
    /// submodules or their read failed), and no card is left (all hidden).</summary>
    private (bool SubmodulesStacked, bool AllHidden) BranchesLayout()
    {
        IReadOnlyList<SidebarSectionId> ids = _sections.Ids(SidebarTab.Branches);
        IReadOnlyList<Submodule>? submodules = _session?.Submodules;
        bool submodulesShown = submodules is { Count: > 0 }
            || (submodules is null && _session?.SubmodulesFailure is not null);
        bool allHidden = ids.All(id => id == SidebarSectionId.Submodules)
            && (ids.Count == 0 || submodules is { Count: 0 });
        return (submodulesShown && ids.Contains(SidebarSectionId.Submodules), allHidden);
    }

    /// <summary>Puts <paramref name="cards"/> in <paramref name="stack"/>'s rows, in order.</summary>
    private void Stack(Grid stack, IReadOnlyList<Card> cards)
    {
        for (int i = 0; i < cards.Count; i++)
        {
            cards[i].Stack = stack;
            stack.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(cards[i].Root, i);
            stack.Children.Add(cards[i].Root);
            UpdateCard(cards[i]);
        }
    }

    /// <summary>The card's new rows (<paramref name="groups"/>: the Remote card's remotes): shown through its filter,
    /// its selection kept; with <paramref name="keepOffset"/> (new data for the same list) at the scroll position the
    /// list had, else from the top.</summary>
    private void SetRows(
        Card card, IReadOnlyList<SidebarRow> rows, IReadOnlyList<string>? groups = null, bool keepOffset = false)
    {
        double offset = keepOffset && FindScrollViewer(card.List) is { } before ? before.VerticalOffset : 0;
        card.Rows = rows;
        card.Groups = groups;
        card.HiddenCount = rows.Count(row => row.IsHidden);
        ApplyFilter(card);
        UpdateCard(card);
        if (offset <= 0 || FindScrollViewer(card.List) is not { } scroll)
            return;
        card.List.UpdateLayout();
        scroll.ChangeView(null, offset, null, disableAnimation: true);
    }

    /// <summary>A list's own scroll viewer (its template's first one).</summary>
    private static ScrollViewer? FindScrollViewer(DependencyObject element)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(element, i);
            if ((child as ScrollViewer ?? FindScrollViewer(child)) is { } found)
                return found;
        }

        return null;
    }

    /// <summary>The card's rows its filter lets through (all while it is closed; the hidden ones only while it lists
    /// them), and the filter's words.</summary>
    private static (List<SidebarRow> Rows, string[] Words) Matching(Card card, IReadOnlyList<SidebarRow> rows)
    {
        string[] words = card.Searching ? SidebarFilter.Words(card.Filter.Text) : [];
        return ([.. rows.Where(row => (card.ShowsHidden || !row.IsHidden) && (words.Length == 0 || SidebarFilter.Matches(row.Folded, words)))], words);
    }

    /// <summary>A remote's branches as the Remote card lists them: under its row, as their folder tree.</summary>
    private List<SidebarRow> RemoteTree(
        IEnumerable<SidebarRow> matching, string remote, bool searching, IReadOnlyDictionary<string, SidebarRow>? reuse = null) =>
        TreeRows(
            [.. matching.Where(row => string.Equals(row.Group, remote, StringComparison.Ordinal))],
            "refs/remotes/" + remote + "/", NestedIndent, searching, remote, reuse);

    /// <summary>Lists the rows that match the card's filter (all while it is closed), the refs as their folder tree,
    /// grouped by remote in the Remote card (a remote whose name matches stays, with its matching branches only); the
    /// empty text says why none.</summary>
    private void ApplyFilter(Card card)
    {
        if (card.Rows is not { } rows)
            return;
        (List<SidebarRow> matching, string[] words) = Matching(card, rows);
        bool none;
        if (card.Groups is { } groups)
        {
            var listed = new List<SidebarGroup>(groups.Count);
            foreach (string remote in groups)
            {
                List<SidebarRow> branches = RemoteTree(matching, remote, words.Length > 0);
                if (branches.Count > 0 || words.Length == 0 || SidebarFilter.Matches(SidebarFilter.Fold(remote), words))
                    listed.Add(new SidebarGroup(remote, branches));
            }

            card.ShownGroups = listed;
            card.Shown = [.. listed.SelectMany(group => group)];
            card.List.ItemsSource = new CollectionViewSource { IsSourceGrouped = true, Source = listed }.View;
            none = listed.Count == 0;
        }
        else
        {
            var shown = new ObservableCollection<SidebarRow>(
                card.FolderPrefix is { } prefix ? TreeRows(matching, prefix, 0, words.Length > 0, null) : matching);
            card.Shown = shown;
            card.List.ItemsSource = shown;
            none = shown.Count == 0;
        }

        ShowEmptyText(card, rows, none);
        RestoreSelection(card);
    }

    /// <summary>The card's empty row when its list holds none (<paramref name="none"/>): why, its tooltip when it has
    /// one.</summary>
    private static void ShowEmptyText(Card card, IReadOnlyList<SidebarRow> rows, bool none)
    {
        card.EmptyText.Text = rows.Count == 0 ? card.NoneText
            : card.Count == 0 ? $"All {card.Noun} are hidden"
            : "No matching " + card.Noun;
        ToolTipService.SetToolTip(card.EmptyText, rows.Count == 0 ? card.EmptyTooltip : null);
        card.EmptyText.Visibility = none ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// A folder row's click: collapses or expands it at once (not while its card searches, which opens every folder).
    /// The list changes in place, its scroll and the folder's item kept; a large change makes it again with the folder
    /// scrolled into view.
    /// </summary>
    private void ToggleFolder(Card card, SidebarRow folder)
    {
        if (!folder.Expandable || card.Rows is not { } rows)
        {
            RestoreSelection(card);
            return;
        }

        folder.Collapsed = !folder.Collapsed;
        if (folder.Collapsed)
            _collapsedFolders.Add(folder.Key);
        else
            _collapsedFolders.Remove(folder.Key);

        List<SidebarRow> matching = Matching(card, rows).Rows;
        Dictionary<string, SidebarRow> reuse = card.Shown
            .Where(row => row.Kind == SidebarRowKind.Folder)
            .ToDictionary(row => row.Key, StringComparer.Ordinal);
        bool changed = false;
        if (card.ShownGroups is { } groups)
        {
            if (groups.Find(group => string.Equals(group.Remote, folder.Group, StringComparison.Ordinal)) is { } group
                && Sync(group, RemoteTree(matching, group.Remote, false, reuse)))
            {
                card.Shown = [.. groups.SelectMany(listed => listed)];
                changed = true;
            }
        }
        else if (card.List.ItemsSource is ObservableCollection<SidebarRow> shown && card.FolderPrefix is { } prefix
            && Sync(shown, TreeRows(matching, prefix, 0, false, null, reuse)))
        {
            changed = true;
        }

        if (!changed)
        {
            ApplyFilter(card);
            if (card.Shown.FirstOrDefault(row => string.Equals(row.Key, folder.Key, StringComparison.Ordinal)) is { } made)
                card.List.ScrollIntoView(made);
        }

        RestoreSelection(card);
    }

    /// <summary>Makes <paramref name="list"/> hold <paramref name="wanted"/> by replacing the run between their common
    /// start and end (rows compared by reference); false, with nothing changed, when that run is over
    /// <see cref="MaxInPlaceChanges"/>.</summary>
    private static bool Sync(ObservableCollection<SidebarRow> list, IReadOnlyList<SidebarRow> wanted)
    {
        int start = 0;
        while (start < list.Count && start < wanted.Count && ReferenceEquals(list[start], wanted[start]))
            start++;
        int end = 0;
        while (end < list.Count - start && end < wanted.Count - start
            && ReferenceEquals(list[list.Count - 1 - end], wanted[wanted.Count - 1 - end]))
            end++;
        int removed = list.Count - start - end;
        int added = wanted.Count - start - end;
        if (removed + added > MaxInPlaceChanges)
            return false;
        for (int index = start + removed - 1; index >= start; index--)
            list.RemoveAt(index);
        for (int index = 0; index < added; index++)
            list.Insert(start + index, wanted[start + index]);
        return true;
    }

    /// <summary>Selects the card's row that stands for the selected ref (or the graph's stash); none otherwise.</summary>
    private void RestoreSelection(Card card)
    {
        if (card.List.SelectionMode == ListViewSelectionMode.None || card.Rows is null)
            return;
        string? key = card.Kind switch
        {
            SidebarRowKind.Stash => _graphStash,
            SidebarRowKind.Submodule => _selectedSubmodule,
            _ => _selectedRef,
        };
        // A remote-only tag's row shares the key a deleted local tag had, but is never selected.
        SidebarRow? row = key is null ? null : card.Shown.FirstOrDefault(
            row => row.Kind != SidebarRowKind.RemoteTag && string.Equals(row.Key, key, StringComparison.Ordinal));
        if (!ReferenceEquals(card.List.SelectedItem, row))
            card.List.SelectedItem = row;
    }

    private void ToggleExpanded(Card card)
    {
        // A card with no rows stays collapsed (the Tags card under a filter can open on its empty row).
        if (card.Rows is { Count: 0 } && !card.KeepsOpenWhenEmpty)
            return;
        card.Expanded = !card.Expanded;
        UpdateCard(card);
    }

    /// <summary>The header's eye: lists the hidden rows (dimmed) or leaves them out again. The graph keeps them hidden
    /// either way.</summary>
    private void ToggleShowsHidden(Card card)
    {
        card.ShowsHidden = !card.ShowsHidden;
        if (card.ShowsHidden)
            card.Expanded = true;
        ApplyFilter(card);
        UpdateCard(card);
    }

    /// <summary>The Local card's "…": Hide Stale Branches, Show All Branches (the Remote card's adds its remotes first:
    /// <see cref="ShowRemotesMenu"/>).</summary>
    private void ShowBranchViewMenu(Button button)
    {
        if (_host is { } host && RefMenus.Build(actions => RefMenus.BranchView(host, actions)) is { } menu)
            menu.ShowAt(button);
    }

    /// <summary>
    /// The Remote card's "…" (the Mac's remote card accessory: remotes, then branchView): Add Remote…, a submenu per
    /// remote (<see cref="RemoteMenu"/>), then Hide Stale Branches and Show All Branches. The remotes are the session's
    /// (<c>git remote</c>), so a remote with no fetched branch, and no row, is reached here.
    /// </summary>
    private void ShowRemotesMenu(Button button)
    {
        if (_host is not { } host)
            return;
        MenuFlyout? menu = RefMenus.Build(actions =>
        {
            List<MenuFlyoutItemBase> items = Remotes(host, actions);
            items.Add(new MenuFlyoutSeparator());
            items.AddRange(RefMenus.BranchView(host, actions));
            return items;
        });
        menu?.ShowAt(button);
    }

    /// <summary>The Remote card's menu without its branch view (RepoMenus.remotes, GraphMenus.swift 983-990 at 888c259):
    /// Add Remote…, then a submenu per remote (<see cref="RemoteMenu"/>). Also the palette's Remotes rows.</summary>
    internal static List<MenuFlyoutItemBase> Remotes(IRepoMenuHost host, TabContextMenu.MenuActions actions)
    {
        var items = new List<MenuFlyoutItemBase> { actions.Item("Add Remote…", () => _ = AddRemoteAsync(host)) };
        IReadOnlyList<string> remotes = host.Session.Remotes;
        if (remotes.Count > 0)
        {
            items.Add(new MenuFlyoutSeparator());
            foreach (string remote in remotes)
            {
                var submenu = new MenuFlyoutSubItem { Text = DisplayText.Sanitize(remote) };
                foreach (MenuFlyoutItemBase item in RemoteMenu(remote, host, actions))
                    submenu.Items.Add(item);
                items.Add(submenu);
            }
        }

        return items;
    }

    /// <summary>
    /// One remote's menu (remote(named:), GraphMenus.swift 975-999 at 888c259; <paramref name="name"/> raw): Fetch
    /// &lt;name&gt;; Rename &lt;name&gt;… and Set URL… (its URL filled in); Push Mirror to &lt;name&gt;… and Remove
    /// &lt;name&gt;…, both confirmed; Copy URL (off while its URL is unknown).
    /// </summary>
    private static List<MenuFlyoutItemBase> RemoteMenu(string name, IRepoMenuHost host, TabContextMenu.MenuActions actions)
    {
        string shown = DisplayText.Sanitize(name);
        string? url = host.Session.RemoteUrlOf(name);
        return
        [
            actions.Item($"Fetch {shown}", () => _ = host.Session.FetchRemoteAsync(name)),
            new MenuFlyoutSeparator(),
            actions.Item($"Rename {shown}…", () => _ = RenameRemoteAsync(host, name)),
            actions.Item("Set URL…", () => _ = SetRemoteUrlAsync(host, name, url)),
            new MenuFlyoutSeparator(),
            actions.Item($"Push Mirror to {shown}…", () => _ = PushMirrorAsync(host, name, url), destructive: true),
            actions.Item($"Remove {shown}…", () => _ = RemoveRemoteAsync(host, name, url), destructive: true),
            new MenuFlyoutSeparator(),
            actions.Item("Copy URL", () => host.Copy(url ?? "", "URL"), enabled: url is not null),
        ];
    }

    /// <summary>Add Remote…: the form, then the write.</summary>
    private static async Task AddRemoteAsync(IRepoMenuHost host)
    {
        try
        {
            if (host.XamlRoot is { } root
                && await OperationDialogs.AddRemoteAsync(root, host.Session.RemoteNameProblemAsync) is { } answer)
            {
                await host.Session.AddRemoteAsync(answer.Name, answer.Url);
            }
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Add Remote (not run)", error);
        }
    }

    /// <summary>Rename &lt;name&gt;…: the form, then the rename (nothing when the name is unchanged, or is only the
    /// sanitized form of a name with hidden or special characters).</summary>
    private static async Task RenameRemoteAsync(IRepoMenuHost host, string name)
    {
        try
        {
            if (host.XamlRoot is not { } root
                || await OperationDialogs.RenameRemoteAsync(root, name, host.Session.RemoteNameProblemAsync) is not { } newName
                || string.Equals(newName, name, StringComparison.Ordinal))
            {
                return;
            }

            // Belt and braces (the form leaves such a name empty): never rename to the altered name it shows.
            string shown = DisplayText.Sanitize(name, OperationDialogs.NameMaxLength);
            if (!string.Equals(shown, name, StringComparison.Ordinal)
                && (string.Equals(newName, shown, StringComparison.Ordinal)
                    || string.Equals(newName, shown.Trim(), StringComparison.Ordinal)))
            {
                return;
            }

            await host.Session.RenameRemoteAsync(name, newName);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Rename Remote (not run)", error);
        }
    }

    /// <summary>Set URL…: the form (prefilled with <paramref name="url"/>, raw), then the write.</summary>
    private static async Task SetRemoteUrlAsync(IRepoMenuHost host, string name, string? url)
    {
        try
        {
            if (host.XamlRoot is { } root && await OperationDialogs.SetRemoteUrlAsync(root, name, url) is { } newUrl)
                await host.Session.SetRemoteUrlAsync(name, newUrl);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Set Remote URL (not run)", error);
        }
    }

    /// <summary>Push Mirror to &lt;name&gt;…: "Push a mirror to &lt;name&gt;?" (destructive), then the push. Of the URL
    /// only its scheme and host show (<see cref="RemoteDisplay.Shown"/>), none when it gives no host.</summary>
    private static async Task PushMirrorAsync(IRepoMenuHost host, string name, string? url)
    {
        try
        {
            DialogText message = new DialogText("Every branch and tag of ").Code(name);
            if (RemoteDisplay.Shown(url) is { } shown)
                message.Text(" (").Code(shown).Text(")");
            message.Text(" is replaced by this repository's: refs that do not exist here are deleted on ").Code(name).Text(".");
            if (host.XamlRoot is { } root
                && await ConfirmDialog.AskAsync(root, new DialogText("Push a mirror to ").Code(name).Text("?"), message,
                    "Push Mirror"))
            {
                await host.Session.PushMirrorAsync(name);
            }
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Push Mirror (not run)", error);
        }
    }

    /// <summary>Remove &lt;name&gt;…: "Remove the remote &lt;name&gt;?" (destructive), then the removal. Of the URL
    /// only its scheme and host show (<see cref="RemoteDisplay.Shown"/>), "its URL" when it gives no
    /// host.</summary>
    private static async Task RemoveRemoteAsync(IRepoMenuHost host, string name, string? url)
    {
        try
        {
            DialogText message = new DialogText("Its remote-tracking branches are deleted here; the repository at ");
            if (RemoteDisplay.Shown(url) is { } shown)
                message.Code(shown);
            else
                message.Text("its URL");
            message.Text(" is not touched.");
            if (host.XamlRoot is { } root
                && await ConfirmDialog.AskAsync(root, new DialogText("Remove the remote ").Code(name).Text("?"), message,
                    "Remove Remote"))
            {
                await host.Session.RemoveRemoteAsync(name);
            }
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Remove Remote (not run)", error);
        }
    }

    // Submodules (ported from GraphMenus.swift at 888c259: submodule 1050-1105, submodules 1107-1121,
    // confirmRemoveSubmodule 1123-1130; the Mac's hint action forceRemoveSubmodule, RepoActionBar.swift 461-466;
    // SubmoduleRow.open and update, SidebarView.swift 706-718).

    /// <summary>The Submodules card's "…": Add Submodule…, Update All, Sync All (<see cref="SubmodulesMenu"/>).</summary>
    private void ShowSubmodulesMenu(Button button)
    {
        if (_host is { } host && RefMenus.Build(actions => SubmodulesMenu(host, actions)) is { } menu)
            menu.ShowAt(button);
    }

    /// <summary>The Submodules card's menu: Add Submodule… (the form), then Update All and Sync All, off with the Mac's
    /// reason in a repo without submodules.</summary>
    internal static List<MenuFlyoutItemBase> SubmodulesMenu(IRepoMenuHost host, TabContextMenu.MenuActions actions)
    {
        RepoTabSession session = host.Session;
        bool hasSubmodules = session.Submodules is { Count: > 0 };
        string? none = hasSubmodules ? null : "This repository has no submodules.";
        return
        [
            actions.Item("Add Submodule…", () => _ = AddSubmoduleAsync(host)),
            new MenuFlyoutSeparator(),
            actions.Item("Update All", () => _ = session.UpdateSubmodulesAsync([], initialize: false),
                enabled: hasSubmodules, toolTip: none),
            actions.Item("Sync All", () => _ = session.SyncSubmodulesAsync([]), enabled: hasSubmodules, toolTip: none),
        ];
    }

    /// <summary>
    /// A submodule row's menu (<paramref name="path"/> as the list has it): Open in New Tab (once checked out),
    /// Initialize or Update, Sync URL (once initialized), Stage New Pointer (once its checkout moved), Set URL…,
    /// Set Branch…, Copy › Path and URL, Reveal in File Explorer and Remove… (confirmed). A nested one's pointer and URL
    /// live in its parent submodule, so it only opens, copies and reveals, the others off with the Mac's tooltip. A path
    /// the list does not have gets its items disabled.
    /// </summary>
    private static List<MenuFlyoutItemBase> SubmoduleMenu(string path, IRepoMenuHost host, TabContextMenu.MenuActions actions)
    {
        RepoTabSession session = host.Session;
        IReadOnlyList<Submodule> list = session.Submodules ?? [];
        Submodule? submodule = list.FirstOrDefault(each => string.Equals(each.Path, path, StringComparison.Ordinal));
        bool isNested = SubmoduleDetail.IsNestedIn(path, list);
        bool isCheckedOut = submodule?.State is SubmoduleState.CheckedOut;
        bool isInitialized = submodule is not null && submodule.State is not SubmoduleState.NotInitialized;
        bool canWrite = submodule is not null && !isNested;
        string? nested = isNested ? "A nested submodule: act on it from its parent submodule's tab." : null;
        string verb = isCheckedOut ? "Update" : "Initialize";
        bool isMoved = submodule?.IsMoved ?? false;
        string? url = submodule?.Url;
        var copy = new MenuFlyoutSubItem { Text = "Copy" };
        copy.Items.Add(actions.Item("Path", () => host.Copy(path, "Path")));
        copy.Items.Add(actions.Item("URL", () => host.Copy(url ?? "", "URL"), enabled: url is not null,
            toolTip: url is null ? "No URL in .gitmodules." : null));
        return
        [
            actions.Item("Open in New Tab", () => OpenSubmodule(host, path), enabled: isCheckedOut,
                toolTip: submodule is not null && !isCheckedOut ? "It has no checkout: initialize it first." : null),
            new MenuFlyoutSeparator(),
            actions.Item(verb, () => _ = session.UpdateSubmodulesAsync([path], initialize: !isCheckedOut),
                enabled: canWrite, toolTip: nested),
            actions.Item("Sync URL", () => _ = session.SyncSubmodulesAsync([path]), enabled: canWrite && isInitialized,
                toolTip: nested ?? (canWrite && !isInitialized ? "Not initialized: nothing to sync." : null)),
            actions.Item("Stage New Pointer", () => _ = session.StageSubmodulePointerAsync(path),
                enabled: canWrite && isMoved,
                toolTip: nested ?? (canWrite && isCheckedOut && !isMoved ? "Its checkout is on the recorded commit." : null)),
            new MenuFlyoutSeparator(),
            actions.Item("Set URL…", () => _ = SetSubmoduleUrlAsync(host, path), enabled: canWrite, toolTip: nested),
            actions.Item("Set Branch…", () => _ = SetSubmoduleBranchAsync(host, path), enabled: canWrite, toolTip: nested),
            new MenuFlyoutSeparator(),
            copy,
            actions.Item("Reveal in File Explorer", () => RevealSubmodule(host, path), enabled: submodule is not null),
            new MenuFlyoutSeparator(),
            actions.Item("Remove…", () => _ = RemoveSubmoduleAsync(host, path), enabled: canWrite, toolTip: nested,
                destructive: true),
        ];
    }

    /// <summary>A submodule row's double-click: opens a checked-out one in a tab, or initializes (and checks out) a
    /// top-level one with no checkout; a nested one with no checkout is left alone.</summary>
    private static void OpenOrInitializeSubmodule(IRepoMenuHost host, string path)
    {
        IReadOnlyList<Submodule> list = host.Session.Submodules ?? [];
        if (list.FirstOrDefault(each => string.Equals(each.Path, path, StringComparison.Ordinal)) is not { } submodule)
            return;
        if (submodule.State is SubmoduleState.CheckedOut)
            OpenSubmodule(host, path);
        else if (!SubmoduleDetail.IsNestedIn(path, list))
            _ = host.Session.UpdateSubmodulesAsync([path], initialize: true);
    }

    /// <summary>Open in New Tab: the submodule's folder as a repo of its own, in a new tab of this tab's window (no
    /// group: it is another repository).</summary>
    internal static async void OpenSubmodule(IRepoMenuHost host, string path)
    {
        try
        {
            // The disk check runs off the UI thread; the click already reacted.
            if (await host.Session.SubmoduleFolderCheckedAsync(path) is { } folder
                && host.Manager.TabOf(host.Session) is { } tab)
            {
                host.Manager.OpenRepo(tab.Window, folder);
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            CrashLog.Recovered("SidebarView open submodule", error);
        }
    }

    /// <summary>Reveal in File Explorer (the Mac's Reveal in Finder): the submodule's folder selected in Explorer.</summary>
    internal static void RevealSubmodule(IRepoMenuHost host, string path)
    {
        if (host.Manager.TabOf(host.Session) is { } tab)
            ExplorerReveal.ShowInRepo(tab.Window, host.Session.WorktreeRoot, path);
    }

    /// <summary>Add Submodule… (the card's menu): the form, then the write. Never throws.</summary>
    internal static async Task AddSubmoduleAsync(IRepoMenuHost host)
    {
        try
        {
            RepoTabSession session = host.Session;
            if (host.XamlRoot is { } root
                && await OperationDialogs.AddSubmoduleAsync(root, session.BranchNameProblemAsync) is { } add)
            {
                await session.AddSubmoduleAsync(add.Url, add.Path, add.Branch, add.Recursive);
            }
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Add Submodule (not run)", error);
        }
    }

    /// <summary>Set URL…: the form prefilled with the submodule's URL, then the write. Never throws.</summary>
    private static async Task SetSubmoduleUrlAsync(IRepoMenuHost host, string path)
    {
        try
        {
            RepoTabSession session = host.Session;
            string? url = session.Submodules?.FirstOrDefault(each => string.Equals(each.Path, path, StringComparison.Ordinal))?.Url;
            if (host.XamlRoot is { } root && await OperationDialogs.SetSubmoduleUrlAsync(root, path, url) is { } newUrl)
                await session.SetSubmoduleUrlAsync(path, newUrl);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Set Submodule URL (not run)", error);
        }
    }

    /// <summary>Set Branch…: the form prefilled with the branch <c>.gitmodules</c> sets (empty: the remote's default),
    /// then the write. Never throws.</summary>
    private static async Task SetSubmoduleBranchAsync(IRepoMenuHost host, string path)
    {
        try
        {
            RepoTabSession session = host.Session;
            string? branch = session.Submodules
                ?.FirstOrDefault(each => string.Equals(each.Path, path, StringComparison.Ordinal))?.Branch;
            if (host.XamlRoot is { } root
                && await OperationDialogs.SetSubmoduleBranchAsync(root, path, branch, session.BranchNameProblemAsync)
                    is { } newBranch)
            {
                await session.SetSubmoduleBranchAsync(path, newBranch);
            }
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Set Submodule Branch (not run)", error);
        }
    }

    /// <summary>Remove… (confirmRemoveSubmodule): "Remove the submodule &lt;path&gt;?" naming what is lost, then the
    /// removal; one git refuses for local modifications offers the forced removal, confirmed again, as the Mac's toast
    /// action does. Never throws.</summary>
    internal static async Task RemoveSubmoduleAsync(IRepoMenuHost host, string path)
    {
        try
        {
            DialogText message = new DialogText("Its folder, its clone in ").Code(".git/modules")
                .Text(" and any commits not pushed from it are deleted, and the removal is staged. This cannot be undone.");
            if (host.XamlRoot is not { } root
                || !await ConfirmDialog.AskAsync(root, new DialogText("Remove the submodule ").Code(path).Text("?"),
                    message, "Remove Submodule"))
            {
                return;
            }

            if (await host.Session.RemoveSubmoduleAsync(path, force: false) == RepoTabSession.RemoveSubmoduleOutcome.HasChanges)
                await ForceRemoveSubmoduleAsync(host, path);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Remove Submodule (not run)", error);
        }
    }

    /// <summary>The forced removal (forceRemoveSubmodule): "Remove the submodule &lt;path&gt; anyway?", then the
    /// removal with force.</summary>
    private static async Task ForceRemoveSubmoduleAsync(IRepoMenuHost host, string path)
    {
        DialogText message = new DialogText("Its folder with its uncommitted changes and untracked files, its clone in ")
            .Code(".git/modules")
            .Text(" and any commits not pushed from it are deleted. This cannot be undone.");
        if (host.XamlRoot is { } root
            && await ConfirmDialog.AskAsync(root, new DialogText("Remove the submodule ").Code(path).Text(" anyway?"),
                message, "Remove Submodule"))
        {
            await host.Session.RemoveSubmoduleAsync(path, force: true);
        }
    }

    // Worktrees (ported from GraphMenus.swift at 888c259: worktree 1001-1035, worktrees 1037-1047,
    // removeUnavailableReason 1181-1188, confirmForceRemove 1199-1207; the Mac's hint action forceRemoveWorktree,
    // RepoActionBar.swift 332-335 and 457-460).

    /// <summary>The Worktrees card's "…": Add Worktree…, Prune Worktrees (<see cref="WorktreesMenu"/>).</summary>
    private void ShowWorktreesMenu(Button button)
    {
        if (_host is { } host && RefMenus.Build(actions => WorktreesMenu(host, actions)) is { } menu)
            menu.ShowAt(button);
    }

    /// <summary>The Worktrees card's menu: Add Worktree… (the form, <see cref="AddWorktreeAsync"/>) and Prune Worktrees,
    /// off with the Mac's reason while no worktree's folder is missing.</summary>
    private static List<MenuFlyoutItemBase> WorktreesMenu(IRepoMenuHost host, TabContextMenu.MenuActions actions)
    {
        bool prunable = host.Worktrees.Any(info => info.Worktree.IsPrunable);
        return
        [
            actions.Item("Add Worktree…", () => _ = AddWorktreeAsync(host, null, null)),
            actions.Item("Prune Worktrees", () => _ = host.Session.PruneWorktreesAsync(), enabled: prunable,
                toolTip: prunable ? null : "No worktree's folder is missing: nothing to prune."),
        ];
    }

    /// <summary>
    /// A worktree row's menu (<paramref name="path"/> as the worktree list has it): Open in New Tab (off for this tab's
    /// own and a missing one), Remove &lt;name&gt;… (confirmed; off with the Mac's reason for the main worktree, this
    /// tab's own, a missing or a locked one), Force Remove &lt;name&gt;… for one with changes (confirmed), the card's
    /// Prune Worktrees, Copy Worktree Name, Copy Path and Reveal in File Explorer (off for a missing folder). A path the
    /// list does not have keeps only the copy items enabled.
    /// </summary>
    private static List<MenuFlyoutItemBase> WorktreeMenu(string path, IRepoMenuHost host, TabContextMenu.MenuActions actions)
    {
        WorktreeInfo? info = host.Worktrees.FirstOrDefault(each => string.Equals(each.Path, path, StringComparison.Ordinal));
        string rawName = info?.Name ?? PathFlavor.Host.LastComponent(path);
        string name = DisplayText.Sanitize(rawName);
        bool canOpen = info is { IsCurrent: false, Worktree.IsPrunable: false };
        string? reason = info is null ? null : RemoveUnavailableReason(info);
        bool missing = info?.Worktree.IsPrunable ?? false;
        var items = new List<MenuFlyoutItemBase>
        {
            actions.Item("Open in New Tab", () => _ = OpenWorktreeAsync(host, path), enabled: canOpen),
            new MenuFlyoutSeparator(),
            actions.Item($"Remove {name}…", () => _ = RemoveWorktreeAsync(host, path),
                enabled: info is not null && reason is null, toolTip: reason, destructive: true),
        };
        if (info is { IsDirty: true } && reason is null)
            items.Add(actions.Item($"Force Remove {name}…", () => _ = ForceRemoveWorktreeAsync(host, path),
                destructive: true));
        items.Add(new MenuFlyoutSeparator());
        // The card's menu without Add Worktree… (the Mac's dropFirst).
        items.AddRange(WorktreesMenu(host, actions).Skip(1));
        items.Add(new MenuFlyoutSeparator());
        items.Add(actions.Item("Copy Worktree Name", () => host.Copy(rawName, "Worktree Name")));
        items.Add(actions.Item("Copy Path", () => host.Copy(path, "Path")));
        items.Add(actions.Item("Reveal in File Explorer", () => RevealWorktree(host, path), enabled: !missing,
            toolTip: missing ? "Its folder is missing." : null));
        return items;
    }

    /// <summary>Why a worktree cannot be removed from this tab, in the Mac's words; null when it can.</summary>
    private static string? RemoveUnavailableReason(WorktreeInfo info)
    {
        if (info.Worktree.IsMain)
            return "The main worktree cannot be removed.";
        if (info.IsCurrent)
            return "This tab's own worktree: remove it from another worktree's tab.";
        if (info.Worktree.IsPrunable)
            return "Its folder is gone: Prune Worktrees removes its record.";
        if (info.Worktree.IsLocked)
            return "It is locked: unlock it with git worktree unlock first.";
        return null;
    }

    /// <summary>
    /// Add Worktree… (the Worktrees card's, and a branch's "Add Worktree for &lt;name&gt;…" with
    /// <paramref name="source"/> and its <paramref name="label"/>): the form (<see cref="WorktreeDialog"/>, its folder
    /// picker owned by the tab's window), then the write. Never throws.
    /// </summary>
    internal static async Task AddWorktreeAsync(IRepoMenuHost host, GitOperations.WorktreeSource? source, string? label)
    {
        try
        {
            if (host.XamlRoot is not { } root)
                return;
            RepoTabSession session = host.Session;
            WindowManager manager = host.Manager;
            var request = new WorktreeDialogRequest(
                source, label, [.. (host.Refs?.LocalBranches ?? []).Select(branch => branch.Name)], host.Worktrees,
                session.WorktreeRoot,
                () => manager.TabOf(session) is { } tab ? manager.PickFolderAsync(tab.Window) : Task.FromResult<string?>(null),
                session.PrepareAddWorktreeAsync);
            if (await WorktreeDialog.AskAsync(root, request) is { } add)
                await session.AddWorktreeAsync(add);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Add Worktree (not run)", error);
        }
    }

    /// <summary>Remove &lt;name&gt;…: "Remove the worktree &lt;name&gt;?", then the removal
    /// (<see cref="WindowManager.RemoveWorktreeAsync"/>); one git refuses for its changes offers the forced removal
    /// (<see cref="ForceRemoveWorktreeAsync"/>), as the Mac's toast action does.</summary>
    private static async Task RemoveWorktreeAsync(IRepoMenuHost host, string path)
    {
        try
        {
            string name = PathFlavor.Host.LastComponent(path);
            WorktreeInfo? info = host.Worktrees.FirstOrDefault(each => string.Equals(each.Path, path, StringComparison.Ordinal));
            DialogText message = new DialogText("Its folder ").Code(KeyPaths.Abbreviated(path)).Text(" is deleted.");
            if (info?.Worktree.Branch is { } branch)
            {
                string shortName = branch.StartsWith("refs/heads/", StringComparison.Ordinal) ? branch["refs/heads/".Length..] : branch;
                message.Text(" The branch ").Code(shortName).Text(" is kept.");
            }

            message.Text(" Git refuses when it has uncommitted changes or untracked files.");
            if (host.XamlRoot is not { } root
                || !await ConfirmDialog.AskAsync(root, new DialogText("Remove the worktree ").Code(name).Text("?"), message,
                    "Remove Worktree"))
            {
                return;
            }

            if (await host.Manager.RemoveWorktreeAsync(host.Session, path, force: false)
                == RepoTabSession.RemoveWorktreeOutcome.HasChanges)
            {
                await ForceRemoveWorktreeAsync(host, path);
            }
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Remove Worktree (not run)", error);
        }
    }

    /// <summary>Force Remove &lt;name&gt;… (confirmForceRemove): "Force remove the worktree &lt;name&gt;?" with its
    /// changes counted when the list read them, then the removal with force.</summary>
    private static async Task ForceRemoveWorktreeAsync(IRepoMenuHost host, string path)
    {
        try
        {
            string name = PathFlavor.Host.LastComponent(path);
            WorktreeChanges? changes = host.Worktrees
                .FirstOrDefault(each => string.Equals(each.Path, path, StringComparison.Ordinal))?.Changes;
            string? detail = changes is null ? null : ChangesDetail(changes);
            string what = detail is { Length: > 0 }
                ? $"Its uncommitted changes ({detail}), its untracked files"
                : "Its uncommitted changes";
            DialogText message = new DialogText(what + " and its folder ").Code(KeyPaths.Abbreviated(path))
                .Text(" are deleted. This cannot be undone.");
            if (host.XamlRoot is { } root
                && await ConfirmDialog.AskAsync(root, new DialogText("Force remove the worktree ").Code(name).Text("?"),
                    message, "Force Remove"))
            {
                await host.Manager.RemoveWorktreeAsync(host.Session, path, force: true);
            }
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Force Remove Worktree (not run)", error);
        }
    }

    /// <summary>"2 unstaged · 1 staged" (WorktreeChanges.detail at 888c259).</summary>
    private static string ChangesDetail(WorktreeChanges changes)
    {
        var parts = new List<string>(2);
        if (changes.Unstaged > 0)
            parts.Add(changes.Unstaged.ToString(CultureInfo.InvariantCulture) + " unstaged");
        if (changes.Staged > 0)
            parts.Add(changes.Staged.ToString(CultureInfo.InvariantCulture) + " staged");
        return string.Join(" · ", parts);
    }

    /// <summary>Reveal in File Explorer (the Mac's Reveal in Finder): the worktree's folder selected in Explorer, from
    /// the tab's window; a toast when it is gone.</summary>
    private static async void RevealWorktree(IRepoMenuHost host, string path)
    {
        try
        {
            // The gate reads the disk off the UI thread; the click already reacted.
            if (await host.Session.WorktreeMayBeOpenedAsync(path) && host.Manager.TabOf(host.Session) is { } tab)
                ExplorerReveal.Show(tab.Window, "Reveal in File Explorer", path, "Its folder is missing.");
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            CrashLog.Recovered("SidebarView reveal worktree", error);
        }
    }

    /// <summary>Open in New Tab: the worktree's tab once its folder passed the local-folder gate (off the UI thread).</summary>
    private static async Task OpenWorktreeAsync(IRepoMenuHost host, string path)
    {
        try
        {
            if (await host.Session.WorktreeMayBeOpenedAsync(path))
                host.Manager.OpenWorktree(host.Session, path);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            CrashLog.Recovered("SidebarView open worktree", error);
        }
    }

    /// <summary>A ref row's menu (a right click, the menu key): its operations, visibility and Copy; a stash row's: the graph stash
    /// row's, on that row's stash (its hash); a remote's row (a group header of the Remote card): <see cref="RemoteMenu"/>.</summary>
    private void OnRowContextRequested(Card card, ContextRequestedEventArgs e)
    {
        SidebarGroup? group = e.OriginalSource switch
        {
            ListViewHeaderItem { Content: SidebarGroup header } => header,
            FrameworkElement { DataContext: SidebarGroup context } => context,
            _ => null,
        };
        if (group is not null && card.Kind == SidebarRowKind.Remote && _host is { } remoteHost)
        {
            e.Handled = true;
            if (RefMenus.Build(actions => RemoteMenu(group.Remote, remoteHost, actions)) is not { } remoteMenu)
                return;
            if (e.TryGetPosition(card.List, out Windows.Foundation.Point at))
                remoteMenu.ShowAt(card.List, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = at });
            else
                remoteMenu.ShowAt(e.OriginalSource as FrameworkElement ?? card.List);
            return;
        }

        SidebarRow? row = e.OriginalSource is ListViewItem container
            ? card.List.ItemFromContainer(container) as SidebarRow
            : (e.OriginalSource as FrameworkElement)?.DataContext as SidebarRow;
        if (row is null || _host is not { } host
            || row.Kind is not (SidebarRowKind.Local or SidebarRowKind.Remote or SidebarRowKind.Tag or SidebarRowKind.Stash
                or SidebarRowKind.RemoteTag or SidebarRowKind.Worktree or SidebarRowKind.Submodule))
        {
            return;
        }

        e.Handled = true;
        MenuFlyout? built = row.Kind switch
        {
            SidebarRowKind.Stash => RefMenus.Build(actions => GraphMenus.StashRow(row.Key, _stashList ?? [], host, actions)),
            SidebarRowKind.Worktree => RefMenus.Build(actions => WorktreeMenu(row.Key, host, actions)),
            SidebarRowKind.Submodule => RefMenus.Build(actions => SubmoduleMenu(row.Key, host, actions)),
            SidebarRowKind.RemoteTag => RefMenus.Build(
                actions => RefMenus.RemoteOnlyTag(ShortName(row.Key), row.RemoteOnly ?? [], host, actions)),
            _ => RefMenus.Build(actions => RefMenus.Ref(row.Kind, ShortName(row.Key), host, actions)),
        };
        if (built is not { } menu)
            return;
        if (e.TryGetPosition(card.List, out Windows.Foundation.Point point))
            menu.ShowAt(card.List, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = point });
        else
            menu.ShowAt(e.OriginalSource as FrameworkElement ?? card.List);
    }

    /// <summary>A branch or tag row's double-click (the sidebar's ref rows at 52c12c9): the click already selected it,
    /// this checks its ref out (<see cref="CheckoutFlow"/>: a tag as a detached HEAD, confirmed). A submodule row's
    /// (SubmoduleRow.open at 888c259): opens a checked-out one in a tab, or initializes a top-level one with no checkout.
    /// Not on a row's eye button.</summary>
    private void OnRowDoubleTapped(Card card, DoubleTappedRoutedEventArgs e)
    {
        ListViewItem? container = null;
        for (var node = e.OriginalSource as DependencyObject; node is not null && !ReferenceEquals(node, card.List);
             node = VisualTreeHelper.GetParent(node))
        {
            if (node is Microsoft.UI.Xaml.Controls.Primitives.ButtonBase)
                return;
            container ??= node as ListViewItem;
        }

        object? item = container is not null
            ? card.List.ItemFromContainer(container)
            : (e.OriginalSource as FrameworkElement)?.DataContext;
        if (item is SidebarRow { Kind: SidebarRowKind.Submodule } submoduleRow && _host is { } submoduleHost)
        {
            e.Handled = true;
            OpenOrInitializeSubmodule(submoduleHost, submoduleRow.Key);
            return;
        }

        if (item is not SidebarRow { Kind: SidebarRowKind.Local or SidebarRowKind.Remote or SidebarRowKind.Tag } row
            || _host is not { } host)
        {
            return;
        }

        e.Handled = true;
        CheckoutFlow.Start(host, row.Key);
    }

    /// <summary>A ref's short name: <c>main</c>, <c>origin/main</c>, <c>v1.0</c>.</summary>
    private static string ShortName(string refName)
    {
        foreach (string prefix in new[] { "refs/heads/", "refs/remotes/", "refs/tags/" })
        {
            if (refName.StartsWith(prefix, StringComparison.Ordinal))
                return refName[prefix.Length..];
        }

        return refName;
    }

    /// <summary>A shown ref row's eye, while hovered (a4e2f0f): hides its ref, as the menu's Hide does (only once the
    /// graph's saved view is known).</summary>
    private void OnHideClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: SidebarRow { CanHide: true } row } && _host is { ViewKnown: true } host)
            host.Hide(row.Key);
    }

    private void OnRowPointerEntered(object sender, PointerRoutedEventArgs e) => SetHoverEye(sender, true);

    private void OnRowPointerExited(object sender, PointerRoutedEventArgs e) => SetHoverEye(sender, false);

    /// <summary>A recycled row's template gets another row: its hover eye goes until the pointer enters again; its texts
    /// take the text size (a row made or reused after a change).</summary>
    private void OnRowDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        SetHoverEye(sender, false);
        TextScale.Apply(sender);
    }

    /// <summary>Shows a row template's hover eye (the button tagged <c>HideEye</c>) while the pointer is over a row whose
    /// ref it can hide, the graph's saved view known; hides it otherwise.</summary>
    private void SetHoverEye(object sender, bool hovered)
    {
        if (sender is not Panel panel
            || panel.Children.OfType<Button>().FirstOrDefault(button => button.Tag is "HideEye") is not { } eye)
            return;
        bool show = hovered && panel.DataContext is SidebarRow { CanHide: true } && _host is { ViewKnown: true };
        Visibility visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (eye.Visibility != visibility)
            eye.Visibility = visibility;
    }

    /// <summary>A hidden row's eye: shows its ref again.</summary>
    private void OnShowAgainClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: SidebarRow row } && row.IsHidden)
            _host?.Show(row.Key);
    }

    private void ToggleSearch(Card card)
    {
        if (card.Searching)
        {
            CloseSearch(card);
            return;
        }

        card.Searching = true;
        card.Expanded = true;
        UpdateCard(card);
        ApplyFilter(card);
        // Next turn, once the field is in the tree.
        DispatcherQueue.GetForCurrentThread().TryEnqueue(() => card.Filter.Focus(FocusState.Programmatic));
    }

    private void CloseSearch(Card card)
    {
        if (!card.Searching)
            return;
        card.Searching = false;
        card.Filter.Text = "";
        UpdateCard(card);
        ApplyFilter(card);
    }

    /// <summary>The card's header and parts for its state, and its share of the height: an open card with rows takes
    /// an equal share (its list scrolls inside), a collapsed or loading one only what it needs.</summary>
    private static void UpdateCard(Card card)
    {
        bool open = card.IsOpen;
        bool loaded = card.Rows is not null;
        card.Chevron.Glyph = open ? ExpandedGlyph : CollapsedGlyph;
        card.CountText.Text = loaded ? card.Count.ToString(CultureInfo.InvariantCulture) : "";
        card.SearchButton.Visibility = card.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        card.EyeButton.Visibility = card.HiddenCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (card.HiddenCount > 0)
        {
            ((FontIcon)card.EyeButton.Content).Glyph = card.ShowsHidden ? EyeGlyph : EyeSlashGlyph;
            string eyeName = card.ShowsHidden
                ? $"Leave out hidden {card.Title} items"
                : $"List {card.HiddenCount} hidden {card.Title} items";
            AutomationProperties.SetName(card.EyeButton, eyeName);
            ToolTipService.SetToolTip(card.EyeButton, eyeName);
            if (card.ShowsHidden)
                card.EyeButton.Foreground = PaletteResources.Brush("BrandAccentBrush");
            else
                card.EyeButton.ClearValue(Control.ForegroundProperty);
        }

        ToolTipService.SetToolTip(card.SearchButton, card.Searching ? "Close Search" : "Search " + card.Title);
        if (card.Searching)
            card.SearchButton.Foreground = PaletteResources.Brush("BrandAccentBrush");
        else
            card.SearchButton.ClearValue(Control.ForegroundProperty);
        card.Filter.Visibility = open && loaded && card.Searching ? Visibility.Visible : Visibility.Collapsed;
        card.Body.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        card.Skeleton.Visibility = loaded ? Visibility.Collapsed : Visibility.Visible;
        card.List.Visibility = loaded ? Visibility.Visible : Visibility.Collapsed;
        if (card.Stack is { } stack)
        {
            GridLength height = open && loaded ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
            RowDefinition definition = stack.RowDefinitions[Grid.GetRow(card.Root)];
            if (definition.Height != height)
                definition.Height = height;
        }
    }
}
