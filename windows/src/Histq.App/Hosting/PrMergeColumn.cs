// The merge part of an open pull request's Conversation and Bitbucket's header review buttons. Ported from
// PRDetailView.swift at 76522de: PRMergeColumn 3132, PRMergeThreadRow 3192, PRMergeReviewerRow 3232,
// PRHeaderReviewButtons 3264, and PRActionsCard's merge parts (actionsCard 4917, status 4963, hasConflicts,
// mergesCleanly, mergedBox 5020, statusBox 5051, gitHubMergeCard 5217, gitHubColumns 5265, mergeColumnDetails 5293,
// mergeDetailNote, checksColumn, commentsColumn, approvalsColumn, checksStatus, updateBranchButton 5410,
// gitHubMergedBox 5431, confirmDeleteBranch, mergeControls 5832, mergeMethods, shownMergeMethod, confirmMerge 5931);
// the post-merge prune is RepoActionBar.swift pruneMergedBranch 177-196 (RepoTabSession.PruneMergedBranch). The
// GitHub store's merge methods are GitHubStore.swift mergeMethods 388-390. Differences from the Mac:
// - GitHub's layout gets GitHub's merge box (a card without a title: the merge state, the Checks / Comments /
//   Approvals columns with their details, the merge row; the merged box with the Delete branch menu, on the host or on
//   the host and locally, / Restore branch and Revert: PRDetailView.swift 5430-5605 at ee39bcc, 0b17218); every other
//   layout gets the Actions card's merge part. GitLab's layout (PrPageLayout.MergeBoxes) gets GitLab's merge box
//   (mergeBoxCard 5509, gitLabStatus, gitLabDetails, rebaseButton, isSquashing, deletesSourceBranch, gitLabOptions,
//   gitLabMergeButton): a card without a title, the headline in the tinted status box with its chevron and details
//   (behind with Rebase source branch, the last merge error, what the merge adds, whether the source branch goes), the
//   Delete source branch and Squash commits options, then Merge before the other buttons; its approval box above it is
//   PrApprovalBox (PRApprovalBoxCard 3788). GitLab offers no "merge when the pipeline succeeds" on the Mac, so neither
//   does this box. Bitbucket's layout (PrPageLayout.BitbucketMergeArea, Cloud and Data Center) gets Bitbucket's merge
//   area (bitbucketMergeCard 5099, closeSourceBranchToggle 5160, bitbucketMergedBox 5178, mergeOptions 5921): a card
//   without a title first on the Overview, the state (the Actions card's status for an open pull request, "Declined"
//   for a declined one, "Merged pull request" with "Merged in <source> (pull request #N)" and its facts for a merged
//   one), the merge checks under the state where the layout lists them there (MergeChecksInMergeArea, Azure DevOps's),
//   then the pull request's own strategies (AllowedMergeMethods from its destination branch, its DefaultMergeMethod
//   shown first, the host's names), Merge, the Close source branch checkbox (Data Center's "Delete source branch after
//   merging") for a branch of this repository, and the other buttons. In a narrow row the checkbox goes under the merge
//   controls and the other buttons under it.
// - The merge row's other buttons (Checkout Locally, Close or Reopen) are PrActionsCard's, in PrMergeBox.Trailing (with
//   its RowNote for an unavailable checkout). The red conflicts box of every layout (the Actions card's, GitHub's,
//   GitLab's and Bitbucket's merge area) holds PrActionsCard's Resolve with AI and Resolve manually under its text
//   (PrMergeBox.ResolveControls; statusBox's `if hasConflicts { resolveControls }`, PRDetailView.swift 5073 at
//   d4ecc67). The DEBUG -HistqMergeColumn launch flag is not ported.
// - The check rows of the Checks column's details are a small copy of PrChecksTab's rows.
// - Every host string shown natively (logins, branches, paths, check names, excerpts) goes through
//   DisplayText.Sanitize; dialogs take them through DialogText. A click shows at once; writes go through
//   PullRequestPage.Perform, off the UI thread. UI thread.
using System.Globalization;
using Histq.App.Graph;
using Histq.App.Repo;
using Histq.App.Settings;
using Histq.App.Shell;
using Histq.App.Shell.Dialogs;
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
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Histq.App.Hosting;

/// <summary>Which column of GitHub's merge box it is (PRMergeColumn.Kind), for the one whose details show.</summary>
internal enum PrMergeColumnKind
{
    Checks,
    Comments,
    Approvals,
}

/// <summary>
/// The merge box of the tab's open pull request (PRActionsCard's merge parts): GitHub's merge box on GitHub's layout,
/// GitLab's on GitLab's, Bitbucket's merge area on Bitbucket's, the Actions card elsewhere. <see cref="Show"/> with the
/// detail at every refresh of the Conversation updates it in place (the open column stays open). Merge asks first
/// (<see cref="ConfirmDialog.ChooseAsync"/>), then merges the shown head through
/// <see cref="PullRequestPage.Perform(PullRequestAction, int, IPrPageHost, Action?)"/>; once merged, a branch of this
/// repository has its remote-tracking branch pruned when the host deleted it
/// (<see cref="RepoTabSession.PruneMergedBranch"/>). UI thread.
/// </summary>
internal sealed class PrMergeBox
{
    private const string ActionsGlyph = "";
    private const string WarningGlyph = "";
    private const string DraftGlyph = "";
    private const string LockGlyph = "";
    private const string BehindGlyph = "";
    private const string SuccessGlyph = "";
    private const string InfoGlyph = "";
    private const string ClockGlyph = "";
    private const string FailureGlyph = "";
    private const string MergedGlyph = "";
    private const string ThreadGlyph = "";
    private const string OpenGlyph = "";
    private const string NeutralGlyph = "";
    private const string ChevronDownGlyph = "\uE70D";
    private const string ChevronUpGlyph = "\uE70E";

    /// <summary>A column's least width side by side (frame(minWidth: 150)); narrower, they go under each other.</summary>
    private const double ColumnMinWidth = 150;

    /// <summary>The height of a details row (SidebarItemStyle.height).</summary>
    private const double RowHeight = 28;

    /// <summary>The conclusions that count as failed, as the Checks tab counts them.</summary>
    private static readonly HashSet<string> s_failed =
        new(["failure", "timed_out", "cancelled", "action_required", "startup_failure"], StringComparer.Ordinal);

    private readonly RepoTabSession _session;
    private readonly Action<PrTab> _selectTab;
    private readonly Border _host;
    private readonly Border _actionsCard;
    private readonly Border _actionsBody;
    private readonly Border _plainCard;
    private readonly StackPanel _body;
    private readonly Border _stateHost;
    private readonly StackPanel _columnsArea;
    private readonly Grid _columnsGrid;
    private readonly ColumnView[] _columns;
    private readonly Border _detailsHost;
    private readonly Grid _controlsRow;
    private readonly StackPanel _mergeControls;
    private readonly DropDownButton _method;
    private readonly Button _merge;
    private readonly StackPanel _gitLabOptions;
    private readonly CheckBox _deleteSource;
    private readonly CheckBox _squash;
    private readonly CheckBox _closeSource;
    private readonly StackPanel _areaChecks;
    private readonly StackPanel _running;
    private readonly ProgressRing _runningSpinner;
    private readonly TextBlock _runningText;
    private readonly Brush _clear = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    private readonly Brush _hover = PaletteResources.Brush("HoverFillBrush");

    private PullRequestDetail? _detail;
    private int _number;
    private PrMergeColumnKind? _openColumn;
    private (PullRequestDetail Detail, PullRequestAction? Busy, (bool Expanded, bool? Squash, bool? Delete) GitLab)? _stateOf;
    private (PullRequestDetail Detail, PrMergeColumnKind? Open)? _detailsOf;
    private bool _wide = true;
    private int _controlsForm = -1;
    private bool _mergeFirst;
    private bool _released;

    /// <summary>The merged pull request whose Revert waits for the host's new one; null while none does.</summary>
    private int? _reverting;

    /// <param name="selectTab">Shows a tab of the page at once (a conversation row's click goes to Files
    /// changed).</param>
    public PrMergeBox(RepoTabSession session, Action<PrTab> selectTab)
    {
        _session = session;
        _selectTab = selectTab;

        _stateHost = new Border();

        _columns =
        [
            new ColumnView(this, PrMergeColumnKind.Checks),
            new ColumnView(this, PrMergeColumnKind.Comments),
            new ColumnView(this, PrMergeColumnKind.Approvals),
        ];
        _columnsGrid = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        foreach (ColumnView column in _columns)
            _columnsGrid.Children.Add(column.Element);
        _detailsHost = new Border
        {
            Padding = new Thickness(6),
            CornerRadius = new CornerRadius(8),
            Background = PaletteResources.Brush("TabFillBrush"),
            BorderBrush = PaletteResources.Brush("SurfaceBorderBrush"),
            BorderThickness = new Thickness(1),
            Visibility = Visibility.Collapsed,
        };
        _columnsArea = new StackPanel { Spacing = 8 };
        _columnsArea.Children.Add(_columnsGrid);
        _columnsArea.Children.Add(_detailsHost);
        Arrange(wide: true);

        _method = new DropDownButton { CornerRadius = new CornerRadius(14), MinHeight = 28 };
        AutomationProperties.SetName(_method, "Merge method");
        _merge = PrUi.TextButton("Merge");
        _merge.Click += (_, _) => ConfirmMerge();
        _mergeControls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        _mergeControls.Children.Add(_method);
        _mergeControls.Children.Add(_merge);
        Trailing = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        _controlsRow = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        _controlsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _controlsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _controlsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _controlsRow.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _controlsRow.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _controlsRow.Children.Add(_mergeControls);
        Grid.SetColumn(Trailing, 2);
        _controlsRow.Children.Add(Trailing);
        RowNote = new TextBlock
        {
            FontSize = 12,
            Opacity = 0.6,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            Visibility = Visibility.Collapsed,
        };

        _runningSpinner = PrUi.Spinner();
        _runningText = new TextBlock { FontSize = 12, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center };
        _running = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Visibility = Visibility.Collapsed };
        _running.Children.Add(_runningSpinner);
        _running.Children.Add(_runningText);

        // GitLab's options under its status box: kept across refreshes (a click keeps its focus).
        _deleteSource = new CheckBox { Content = "Delete source branch", MinWidth = 0 };
        _deleteSource.Click += (_, _) => ChooseGitLabOption(delete: _deleteSource.IsChecked == true, squash: null);
        _squash = new CheckBox { Content = "Squash commits", MinWidth = 0 };
        _squash.Click += (_, _) => ChooseGitLabOption(delete: null, squash: _squash.IsChecked == true);
        _gitLabOptions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14, Visibility = Visibility.Collapsed };
        _gitLabOptions.Children.Add(_deleteSource);
        _gitLabOptions.Children.Add(_squash);

        // Bitbucket's Close source branch, in the merge row: kept across refreshes (a click keeps its focus).
        _closeSource = new CheckBox
        {
            Content = "Close source branch",
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
        };
        _closeSource.Click += (_, _) => ChooseCloseSource(_closeSource.IsChecked == true);
        Grid.SetColumn(_closeSource, 1);
        _controlsRow.Children.Add(_closeSource);
        // The merge checks under the state where the merge area lists them (Azure DevOps's policies).
        _areaChecks = new StackPanel { Spacing = 6, Margin = new Thickness(4, 0, 0, 0), Visibility = Visibility.Collapsed };

        _body = new StackPanel { Spacing = 10 };
        _body.Children.Add(_stateHost);
        _body.Children.Add(_areaChecks);
        _body.Children.Add(_gitLabOptions);
        _body.Children.Add(_columnsArea);
        _body.Children.Add(_controlsRow);
        _body.Children.Add(RowNote);
        _body.Children.Add(_running);
        _body.SizeChanged += (_, e) =>
        {
            // The three columns side by side while each keeps its least width (ViewThatFits).
            bool wide = e.NewSize.Width >= 3 * ColumnMinWidth + 2 * _columnsGrid.ColumnSpacing;
            if (wide != _wide)
                Arrange(wide);
            ArrangeControls(e.NewSize.Width);
        };

        _actionsBody = new Border();
        _actionsCard = PrUi.SectionCard(PrUi.HeaderTitle("Actions"), ActionsGlyph, null, _actionsBody);
        _plainCard = PrUi.Card(new Border(), new Thickness(12));
        _host = new Border { Visibility = Visibility.Collapsed };
    }

    /// <summary>The card, placed by the Conversation (PrConversationTab: GitHub's first, the Actions card after the
    /// conversation).</summary>
    public FrameworkElement Element => _host;

    /// <summary>The merge row's other buttons, at its trailing end (Checkout Locally, Close or Reopen, Copy link:
    /// PrActionsCard); under the merge controls when the row is too narrow for both, under each other when narrower still
    /// (ViewThatFits). The card shows for a closed pull request only while this holds a button.</summary>
    public StackPanel Trailing { get; }

    /// <summary>A line under the merge row (why Checkout Locally is off: PrActionsCard), collapsed while empty.</summary>
    public TextBlock RowNote { get; }

    /// <summary>Resolve with AI and Resolve manually (PrActionsCard, which keeps their state): shown under the text of
    /// the red conflicts box (statusBox), moved into each new one; null until set.</summary>
    public FrameworkElement? ResolveControls { get; set; }

    /// <summary>Another pull request opens: the open column closes.</summary>
    public void Reset()
    {
        _openColumn = null;
        _detail = null;
        _stateOf = null;
        _detailsOf = null;
    }

    /// <summary>The view leaves for good.</summary>
    public void Release() => _released = true;

    /// <summary>Shows <paramref name="detail"/> of pull request <paramref name="number"/>: the card of its layout, its
    /// state, columns, merge row and running action.</summary>
    public void Show(PullRequestDetail detail, int number)
    {
        if (_released)
            return;
        _detail = detail;
        _number = number;
        PrPageLayout layout = detail.Layout;
        bool gitHub = layout.GitHubMergeBox;
        bool gitLab = layout.MergeBoxes && !gitHub;
        bool bitbucket = IsBitbucketArea(detail);
        PullRequestPage page = _session.PullDetail;
        PullRequestAction? busy = page.Busy.GetValueOrDefault(number);

        // The card of the layout, the body moved into it (GitHub's, GitLab's and Bitbucket's without a title).
        bool plain = gitHub || gitLab || bitbucket;
        Border card = plain ? _plainCard : _actionsCard;
        Border bodyHost = plain ? (Border)_plainCard.Child : _actionsBody;
        Border otherHost = plain ? _actionsBody : (Border)_plainCard.Child;
        if (otherHost.Child == _body)
            otherHost.Child = null;
        if (bodyHost.Child != _body)
            bodyHost.Child = _body;
        if (_host.Child != card)
            _host.Child = card;
        bool shows = detail.IsMerged || detail.IsOpen || Trailing.Children.Count > 0;
        _host.Visibility = shows ? Visibility.Visible : Visibility.Collapsed;

        // GitLab's box also follows its details' chevron and the user's options, which the page raises nothing for.
        (bool, bool?, bool?) gitLabState = gitLab
            ? (page.MergeDetailsExpanded, page.SquashChoice, page.DeleteSourceBranchChoice) : default;
        if (_stateOf is not { } state || !ReferenceEquals(state.Detail, detail) || !Equals(state.Busy, busy)
            || state.GitLab != gitLabState)
        {
            _stateOf = (detail, busy, gitLabState);
            _stateHost.Child = detail.IsMerged
                ? gitHub ? GitHubMergedBox(detail, busy) : bitbucket ? BitbucketMergedBox(detail) : MergedBox(detail)
                : !detail.IsOpen ? bitbucket ? DeclinedBox(detail) : null
                : gitLab ? GitLabStatusBox(detail, busy, page.MergeDetailsExpanded)
                : StatusBox(Status(detail),
                    gitHub && detail.Pull.MergeableState == "behind" && _session.Hosting.Offers(HostingCapabilities.UpdateBranch)
                        ? UpdateBranchButton(detail, busy) : null,
                    resolve: Resolve(detail));
            UpdateAreaChecks(detail, bitbucket);
        }

        bool options = gitLab && detail.IsOpen && !detail.IsMerged;
        _gitLabOptions.Visibility = options ? Visibility.Visible : Visibility.Collapsed;
        if (options)
            UpdateGitLabOptions(detail, busy);

        _stateHost.Visibility = _stateHost.Child is null ? Visibility.Collapsed : Visibility.Visible;
#if HISTQ_QA
        if ((gitHub || gitLab || bitbucket) && detail.IsMerged && shows)
            QaMergedBoxShown = true;
#endif

        bool columns = gitHub && detail.IsOpen && !detail.IsMerged;
        _columnsArea.Visibility = columns ? Visibility.Visible : Visibility.Collapsed;
        if (columns)
            UpdateColumns(detail);

        bool open = detail.IsOpen && !detail.IsMerged;
        // GitLab's Merge only for members who may merge (can_merge), before the other buttons, without a method picker.
        bool merges = open && (!gitLab || detail.Pull.MergeDetails?.ViewerCanMerge != false);
        _mergeFirst = gitLab;
        _method.Visibility = gitLab ? Visibility.Collapsed : Visibility.Visible;
        _mergeControls.Visibility = merges ? Visibility.Visible : Visibility.Collapsed;
        if (merges)
            UpdateMergeControls(detail, busy);
        UpdateCloseSource(detail, bitbucket && open);
        _controlsRow.Visibility = open || Trailing.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _controlsForm = -1;
        ArrangeControls(_body.ActualWidth);

        _running.Visibility = busy is null ? Visibility.Collapsed : Visibility.Visible;
        _runningText.Text = busy?.ProgressTitle ?? "";
        PrUi.SetSpinner(_runningSpinner, busy is not null);
    }

    /// <summary>
    /// The merge row in <paramref name="width"/> (ViewThatFits of actionsCard, gitHubMergeCard and bitbucketMergeCard):
    /// the merge controls (and Bitbucket's Close source branch after them) and <see cref="Trailing"/> on one row when all
    /// fit at their own widths; else the merge controls above the checkbox, above Trailing's buttons side by side; else
    /// above them under each other. Without merge controls Trailing starts the row. Nothing before the first layout
    /// (width 0).
    /// </summary>
    private void ArrangeControls(double width)
    {
        if (width <= 0 || _released)
            return;
        bool merge = _mergeControls.Visibility == Visibility.Visible;
        bool close = merge && _closeSource.Visibility == Visibility.Visible;
        double mergeWidth = merge ? Natural(_mergeControls) : 0;
        double closeWidth = close ? OwnWidth(_closeSource) + _controlsRow.ColumnSpacing : 0;
        double trailingWidth = Natural(Trailing);
        int form = (merge ? mergeWidth + closeWidth + _controlsRow.ColumnSpacing + trailingWidth : trailingWidth) <= width ? 0
            : trailingWidth <= width ? 1 : 2;
        // The form also differs by layout (GitLab's Merge first, Bitbucket's checkbox): Show resets it.
        if (form == _controlsForm)
            return;
        _controlsForm = form;
        // Bitbucket's checkbox beside the merge controls on one row, on its own row under them otherwise.
        bool below = close && form != 0;
        int rows = below ? 3 : 2;
        while (_controlsRow.RowDefinitions.Count < rows)
            _controlsRow.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        while (_controlsRow.RowDefinitions.Count > rows)
            _controlsRow.RowDefinitions.RemoveAt(_controlsRow.RowDefinitions.Count - 1);
        Grid.SetRow(_closeSource, below ? 1 : 0);
        Grid.SetColumn(_closeSource, below ? 0 : 1);
        Grid.SetColumnSpan(_closeSource, below ? 3 : 1);
        Grid.SetRow(Trailing, form == 0 ? 0 : below ? 2 : 1);
        // GitLab's row: Merge first, the other buttons right after it.
        Grid.SetColumn(Trailing, form == 0 && merge ? _mergeFirst ? 1 : 2 : 0);
        Grid.SetColumnSpan(Trailing, form == 0 && merge ? _mergeFirst ? 2 : 1 : 3);
        Trailing.Orientation = form == 2 ? Orientation.Vertical : Orientation.Horizontal;
        Trailing.HorizontalAlignment = form == 0 && merge && !_mergeFirst ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        // Without merge controls the first row is Trailing's own.
        if (!merge && form != 0)
            Grid.SetRow(Trailing, 0);
    }

    /// <summary>An element's own width.</summary>
    private static double OwnWidth(UIElement element)
    {
        element.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        return element.DesiredSize.Width;
    }

    /// <summary>A horizontal panel's width at its children's own widths (the visible ones, with its spacing).</summary>
    private static double Natural(StackPanel panel)
    {
        double total = 0;
        int count = 0;
        foreach (UIElement child in panel.Children)
        {
            if (child.Visibility != Visibility.Visible)
                continue;
            child.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            total += child.DesiredSize.Width;
            count++;
        }

        return total + Math.Max(0, count - 1) * panel.Spacing;
    }

    // The merge state

    /// <summary>A status box's tone (null: neutral), icon, title and note.</summary>
    private sealed record StatusLine(Brush? Tone, string Glyph, string Title, string? Note);

    /// <summary>The host's answer for an open pull request, from <c>mergeable</c> and <c>mergeable_state</c>:
    /// conflicts first, then a draft, a blocked or out-of-date branch, then a clean merge; nil is the host still
    /// computing it (status).</summary>
    private StatusLine Status(PullRequestDetail detail)
    {
        HostedPullRequest pull = detail.Pull;
        string @base = DisplayText.Sanitize(pull.Base.Ref);
        HostingKind kind = _session.Hosting.Kind;
        string host = HostingStore.KindName(kind);
        if (HasConflicts(pull))
        {
            return new(PaletteResources.Brush("DiffRemovedSignBrush"), WarningGlyph,
                detail.Layout.Words.Conflicts ?? "This branch has conflicts that must be resolved",
                $"Resolve the conflicts with {@base} to merge it.");
        }

        if (pull.Draft == true)
        {
            return new(null, DraftGlyph, $"This {kind.PullRequestNoun.ToLowerInvariant()} is still a draft",
                $"Mark it ready for review on {host} to merge it.");
        }

        switch (pull.MergeableState)
        {
            case "blocked":
                return new(new SolidColorBrush(PaletteResources.Color("ConflictToneColor")), LockGlyph,
                    "Merging is blocked", "Required reviews or checks have not passed yet.");
            case "behind":
                return new(null, BehindGlyph, $"This branch is out-of-date with {@base}",
                    $"Merge the latest changes from {@base} into it.");
        }

        if (MergesCleanly(pull))
        {
            return new(PaletteResources.Brush("DiffAddedSignBrush"), SuccessGlyph,
                detail.Layout.Words.NoConflicts ?? $"No conflicts with {@base}", "This branch can be merged.");
        }

        if (!kind.ReportsMergeability)
        {
            return new(null, InfoGlyph, $"{host} checks for conflicts when you merge",
                $"It refuses the merge if this branch conflicts with {@base}.");
        }

        return new(null, ClockGlyph, "Checking whether this branch can be merged…", null);
    }

    /// <summary>The host says the branch conflicts with its base: the red box and Merge off.</summary>
    private static bool HasConflicts(HostedPullRequest pull) => pull.Mergeable == false || pull.MergeableState == "dirty";

    /// <summary>The host says the branch merges as it is: the status box is green, and only then Merge too. Blocked,
    /// out of date or still checking keeps Merge neutral but on, since the host itself refuses a merge it cannot
    /// do.</summary>
    private static bool MergesCleanly(HostedPullRequest pull) =>
        pull.Mergeable == true && pull.Draft != true && pull.MergeableState is not ("dirty" or "blocked" or "behind");

    /// <summary>The Resolve buttons for <paramref name="detail"/>'s conflicts box (only with conflicts), out of the box
    /// they were in.</summary>
    private FrameworkElement? Resolve(PullRequestDetail detail)
    {
        if (!HasConflicts(detail.Pull) || ResolveControls is not { } controls)
            return null;
        if (controls.Parent is Panel parent)
            parent.Children.Remove(controls);
        return controls;
    }

    /// <summary>The status in a box tinted with its tone (neutral without one), the Resolve buttons
    /// (<paramref name="resolve"/>) then its details under its text; <paramref name="trailing"/> (GitLab's chevron) at
    /// its end.</summary>
    private static Border StatusBox(
        StatusLine status, FrameworkElement? details, FrameworkElement? trailing = null, FrameworkElement? resolve = null)
    {
        var text = new StackPanel { Spacing = 2 };
        text.Children.Add(new TextBlock
        {
            Text = status.Title,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        });
        if (status.Note is { } note)
            text.Children.Add(Caption(note));
        AutomationProperties.SetName(text, status.Note is null ? status.Title : $"{status.Title}. {status.Note}");
        var column = new StackPanel { Spacing = 8 };
        column.Children.Add(text);
        // The text reads as one element; the buttons under it stay buttons.
        if (resolve is not null)
            column.Children.Add(resolve);
        if (details is not null)
            column.Children.Add(details);
        return TintedBox(status.Tone, status.Glyph, column, trailing);
    }

    /// <summary>A box of the merge state: its icon in the tone, the content, the fill and edge tinted with the tone
    /// (the tab fill and the surface border without one).</summary>
    private static Border TintedBox(Brush? tone, string glyph, FrameworkElement content, FrameworkElement? trailing = null)
    {
        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        if (trailing is not null)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            trailing.VerticalAlignment = VerticalAlignment.Top;
            Grid.SetColumn(trailing, 2);
            grid.Children.Add(trailing);
        }

        var icon = new FontIcon { Glyph = glyph, FontSize = 16, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 0, 0) };
        if (tone is null)
            icon.Opacity = 0.6;
        else
            icon.Foreground = tone;
        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
        grid.Children.Add(icon);
        Grid.SetColumn(content, 1);
        grid.Children.Add(content);
        Windows.UI.Color? color = tone is SolidColorBrush solid ? solid.Color : null;
        return new Border
        {
            Child = grid,
            Padding = new Thickness(10),
            CornerRadius = new CornerRadius(8),
            Background = color is { } fill
                ? new SolidColorBrush(PrUi.WithAlpha(fill, 0.14))
                : PaletteResources.Brush("TabFillBrush"),
            BorderBrush = color is { } edge
                ? new SolidColorBrush(PrUi.WithAlpha(edge, 0.35))
                : PaletteResources.Brush("SurfaceBorderBrush"),
            BorderThickness = new Thickness(1),
        };
    }

    /// <summary>A merged pull request on the Actions card: "Merged into &lt;base&gt;" and when, in the merged purple
    /// (mergedBox).</summary>
    private Border MergedBox(PullRequestDetail detail)
    {
        HostedPullRequest pull = detail.Pull;
        var text = new StackPanel { Spacing = 2 };
        text.Children.Add(new TextBlock
        {
            Text = $"Merged into {DisplayText.Sanitize(pull.Base.Ref)}",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        });
        if (pull.MergedAt is { } date)
        {
            var dates = new PrPageDates(detail.Now, _session.PullDetail.DateFormat);
            TextBlock when = Caption(dates.Relative(date));
            ToolTipService.SetToolTip(when, dates.Absolute(date));
            text.Children.Add(when);
        }

        return TintedBox(new SolidColorBrush(PaletteResources.Color("MergedToneColor")), MergedGlyph, text);
    }

    // Bitbucket's merge area

    /// <summary>The layout has Bitbucket's merge area (not GitHub's or GitLab's box).</summary>
    private static bool IsBitbucketArea(PullRequestDetail detail) =>
        detail.Layout.BitbucketMergeArea && !detail.Layout.GitHubMergeBox && !detail.Layout.MergeBoxes;

    /// <summary>Bitbucket's "Merged pull request" (bitbucketMergedBox): "Merged in &lt;source&gt; (pull request #N)",
    /// then the merge commit's short hash, the builds, the author, who closed it and when, in the merged purple; the
    /// absolute date in the facts' tooltip.</summary>
    private Border BitbucketMergedBox(PullRequestDetail detail)
    {
        HostedPullRequest pull = detail.Pull;
        var dates = new PrPageDates(detail.Now, _session.PullDetail.DateFormat);
        var facts = new List<string>();
        if (pull.MergeCommitSHA is { Length: > 0 } sha)
            facts.Add(DisplayText.Sanitize(sha.Length > 7 ? sha[..7] : sha));
        if (detail.Checks.Value is { Count: > 0 } runs)
            facts.Add($"{runs.Count.ToString(CultureInfo.InvariantCulture)} {(runs.Count == 1 ? "build" : "builds")}");
        if (pull.User is { } author)
            facts.Add($"Author: {DisplayText.Sanitize(author.Name ?? author.Login)}");
        if (pull.MergedBy is { } closer)
            facts.Add($"Closed by: {DisplayText.Sanitize(closer.Name ?? closer.Login)}");
        if (pull.MergedAt is { } date)
            facts.Add(dates.Relative(date));

        string title = detail.Layout.Words.Completed ?? "Merged pull request";
        string mergedIn = $"Merged in {DisplayText.Sanitize(pull.Head.Ref)} (pull request #{pull.Number.ToString(CultureInfo.InvariantCulture)})";
        string factLine = string.Join(" · ", facts);
        var text = new StackPanel { Spacing = 2 };
        text.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        });
        text.Children.Add(new TextBlock { Text = mergedIn, FontSize = 13, TextWrapping = TextWrapping.Wrap });
        TextBlock factText = Caption(factLine);
        if (pull.MergedAt is { } when)
            ToolTipService.SetToolTip(factText, dates.Absolute(when));
        text.Children.Add(factText);
        AutomationProperties.SetName(text, $"{title}. {mergedIn}. {factLine}");
        return TintedBox(new SolidColorBrush(PaletteResources.Color("MergedToneColor")), MergedGlyph, text);
    }

    /// <summary>A declined pull request's state in Bitbucket's merge area: "Declined" (the layout's own word for it),
    /// "This pull request was declined.", in red.</summary>
    private static Border DeclinedBox(PullRequestDetail detail)
    {
        string? abandoned = detail.Layout.Words.Abandoned;
        return StatusBox(new StatusLine(PaletteResources.Brush("DiffRemovedSignBrush"), FailureGlyph, abandoned ?? "Declined",
            $"This pull request was {abandoned?.ToLowerInvariant() ?? "declined"}."), null);
    }

    /// <summary>The merge checks under the state of an open pull request where the merge area lists them
    /// (<see cref="PrPageLayout.MergeChecksInMergeArea"/>: Azure DevOps's policies); hidden otherwise or without
    /// any.</summary>
    private void UpdateAreaChecks(PullRequestDetail detail, bool bitbucket)
    {
        _areaChecks.Children.Clear();
        bool shows = bitbucket && detail.IsOpen && !detail.IsMerged && detail.Layout.MergeChecksInMergeArea
            && detail.MergeChecks is { Count: > 0 };
        _areaChecks.Visibility = shows ? Visibility.Visible : Visibility.Collapsed;
        if (!shows || detail.MergeChecks is not { } checks)
            return;
        foreach (HostedMergeCheck check in checks)
            _areaChecks.Children.Add(PrSideCards.MergeCheckRow(check));
    }

    /// <summary>
    /// Bitbucket's Close source branch (closeSourceBranchToggle), beside Merge of an open pull request
    /// (<paramref name="shows"/>), only for a branch of this repository: Cloud's where the pull request says its choice,
    /// checked as it was created until the user changes it; Data Center's (<see cref="PrPageLayout.DeleteSourceBranchTitle"/>)
    /// where the client deletes the branch with a merge, unchecked until the user checks it.
    /// </summary>
    private void UpdateCloseSource(PullRequestDetail detail, bool shows)
    {
        HostedPullRequest pull = detail.Pull;
        string? title = detail.Layout.DeleteSourceBranchTitle;
        bool offered = title is null ? pull.ClosesSourceBranch is not null : SupportsDeleteSourceBranch;
        bool visible = shows && pull.IsFromSameRepository && offered;
        _closeSource.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible)
            return;
        string text = title ?? "Close source branch";
        if (_closeSource.Content as string != text)
            _closeSource.Content = text;
        AutomationProperties.SetName(_closeSource, text);
        _closeSource.IsChecked = ClosesSourceBranch(detail);
        ToolTipService.SetToolTip(_closeSource,
            $"Delete {DisplayText.Sanitize(pull.Head.Ref)} on {HostingStore.KindName(_session.Hosting.Kind)} once merged");
    }

    /// <summary>Whether the merge closes the source branch: the user's choice for this pull request, else its own.</summary>
    private bool ClosesSourceBranch(PullRequestDetail detail) =>
        _session.PullDetail.CloseSourceBranchChoice ?? detail.Pull.ClosesSourceBranch ?? false;

    /// <summary>The checkbox's click: kept as the user's choice for the open pull request, shown at once.</summary>
    private void ChooseCloseSource(bool closes)
    {
        _session.PullDetail.CloseSourceBranchChoice = closes;
        if (_detail is { } detail && !_released)
            Show(detail, _number);
    }

    /// <summary>The merge's options from Bitbucket's merge area (mergeOptions): Close source branch where the client
    /// deletes the branch with a merge, for a branch of this repository; none elsewhere.</summary>
    private HostedMergeOptions BitbucketMergeOptions(PullRequestDetail detail) =>
        IsBitbucketArea(detail) && SupportsDeleteSourceBranch && detail.Pull.IsFromSameRepository
            ? new HostedMergeOptions(ClosesSourceBranch(detail))
            : new();

    /// <summary>GitHub's merged box: "Merged", "&lt;who&gt; merged commit &lt;short sha&gt; into &lt;base&gt;
    /// &lt;time&gt;", then the Delete branch menu while the head branch exists or Restore branch once it is gone, only
    /// where the head branch was read, and Revert where it is offered (gitHubMergedBox at ee39bcc).</summary>
    private Border GitHubMergedBox(PullRequestDetail detail, PullRequestAction? busy)
    {
        HostedPullRequest pull = detail.Pull;
        var dates = new PrPageDates(detail.Now, _session.PullDetail.DateFormat);
        string who = pull.MergedBy?.Login is { } login ? DisplayText.Sanitize(login) : "Someone";
        string commit = pull.MergeCommitSHA is { } sha ? $" commit {DisplayText.Sanitize(sha[..Math.Min(7, sha.Length)])}" : "";
        string head = DisplayText.Sanitize(pull.Head.Ref);

        var text = new StackPanel { Spacing = 2 };
        text.Children.Add(new TextBlock { Text = "Merged", FontSize = 13, FontWeight = FontWeights.SemiBold });
        TextBlock line = Caption($"{who} merged{commit} into {DisplayText.Sanitize(pull.Base.Ref)}"
            + (pull.MergedAt is { } at ? " " + dates.Relative(at) : ""));
        if (pull.MergedAt is { } absolute)
            ToolTipService.SetToolTip(line, dates.Absolute(absolute));
        text.Children.Add(line);
        var column = new StackPanel { Spacing = 8 };
        column.Children.Add(text);

        bool? exists = detail.HeadBranchExists;
        bool revert = CanRevert(pull);
        if (exists is not null || revert)
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            if (exists is { } known)
            {
                row.Children.Add(new TextBlock
                {
                    Text = known ? $"Delete the {head} branch to tidy up." : $"The {head} branch was deleted.",
                    TextWrapping = TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            int number = pull.Number;
            string branch = pull.Head.Ref;
            string headSha = pull.Head.Sha;
            if (exists == true)
            {
                buttons.Children.Add(DeleteBranchMenu(pull, busy));
            }
            else if (exists == false)
            {
                Button restore = PrUi.TextButton("Restore branch");
                restore.IsEnabled = busy is null;
                restore.Click += (_, _) =>
                    _ = _session.PullDetail.Perform(new PullRequestAction.RestoreBranch(branch, headSha), number, _session.PageHost);
                buttons.Children.Add(restore);
            }

            if (revert)
                buttons.Children.Add(RevertButton(pull, busy));
            Grid.SetColumn(buttons, 1);
            row.Children.Add(buttons);
            column.Children.Add(row);
        }

        return TintedBox(new SolidColorBrush(PaletteResources.Color("MergedToneColor")), MergedGlyph, column);
    }

    /// <summary>Delete branch, as a menu (deleteBranchMenu, 0b17218): "Delete on &lt;host&gt;…" alone, or "Delete on
    /// &lt;host&gt; and Locally…" (the local branch of the same name first), which is off, with why, while no local
    /// branch has that name or it is checked out. The local branch is looked up in the refs shown each time the menu
    /// opens.</summary>
    private DropDownButton DeleteBranchMenu(HostedPullRequest pull, PullRequestAction? busy)
    {
        string host = HostingStore.KindName(_session.Hosting.Kind);
        int number = pull.Number;
        string branch = pull.Head.Ref;
        bool sameRepository = pull.IsFromSameRepository;
        var onHost = new MenuFlyoutItem { Text = $"Delete on {host}…" };
        onHost.Click += (_, _) => ConfirmDeleteBranch(number, branch, locally: false, sameRepository);
        var both = new MenuFlyoutItem();
        both.Click += (_, _) => ConfirmDeleteBranch(number, branch, locally: true, sameRepository);
        void UpdateBoth()
        {
            (both.Text, both.IsEnabled) = DeleteBothEntry(host, branch);
        }

        UpdateBoth();
        var menu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
        menu.Items.Add(onHost);
        menu.Items.Add(both);
        menu.Opening += (_, _) => UpdateBoth();
        var button = new DropDownButton
        {
            Content = "Delete branch",
            Flyout = menu,
            CornerRadius = new CornerRadius(14),
            MinHeight = 28,
            IsEnabled = busy is null,
        };
        AutomationProperties.SetName(button, "Delete branch");
        string shown = DisplayText.Sanitize(branch);
        ToolTipService.SetToolTip(button, $"Delete {shown} on {host}, or on {host} and in this repository");
        return button;
    }

    /// <summary>"Delete on &lt;host&gt; and Locally…" and whether it can run: only while a local branch named
    /// <paramref name="branch"/> exists and is not the checked-out one ("(checked out)", "(no local branch)"
    /// otherwise).</summary>
    private (string Text, bool Enabled) DeleteBothEntry(string host, string branch)
    {
        Refs? refs = _session.ShownRefs;
        bool hasLocal = refs?.LocalBranches.Any(
            local => string.Equals(local.Name, branch, StringComparison.Ordinal)) == true;
        bool isCurrent = refs?.Head is Head.Branch head && string.Equals(head.Name, branch, StringComparison.Ordinal);
        string both = $"Delete on {host} and Locally…";
        string text = isCurrent ? $"{both} (checked out)" : hasLocal ? both : $"{both} (no local branch)";
        return (text, hasLocal && !isCurrent);
    }

    /// <summary>Whether the merged box offers Revert (canRevert, 0b17218): the host opens a revert pull request
    /// (<see cref="HostingCapabilities.RevertPullRequest"/>), and the viewer may push.</summary>
    private bool CanRevert(HostedPullRequest pull) =>
        _session.Hosting.Offers(HostingCapabilities.RevertPullRequest) && pull.ViewerCanPush == true;

    /// <summary>Revert (revertButton): off while an action runs, and waiting (its spinner, off) from the confirmation
    /// until the host's new pull request is in; off too while another pull request's Revert waits (the box runs one at a
    /// time), its holder then carrying the reason (a disabled button shows no tooltip).</summary>
    private FrameworkElement RevertButton(HostedPullRequest pull, PullRequestAction? busy)
    {
        HostingKind kind = _session.Hosting.Kind;
        ProgressRing spinner = PrUi.Spinner();
        Button button = PrUi.TextButton("Revert", spinner: spinner);
        bool waiting = _reverting == pull.Number;
        bool other = _reverting is not null && !waiting;
        button.IsEnabled = busy is null && _reverting is null;
        PrUi.SetSpinner(spinner, waiting);
        if (waiting)
            AutomationProperties.SetName(button, $"Revert, waiting for {HostingStore.KindName(kind)}");
        const string OtherTip = "Another revert is running";
        string tip = other ? OtherTip : $"Open a {kind.PullRequestNoun.ToLowerInvariant()} that reverts this one";
        ToolTipService.SetToolTip(button, tip);
        if (other)
            AutomationProperties.SetHelpText(button, OtherTip);
        int number = pull.Number;
        string @base = pull.Base.Ref;
        button.Click += (_, _) => ConfirmRevert(number, @base);
        var holder = new Grid { Background = _clear, Children = { button } };
        ToolTipService.SetToolTip(holder, other ? OtherTip : null);
        return holder;
    }

    private async void ConfirmRevert(int number, string @base)
    {
        try
        {
            await RevertAsync(number, @base);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("PrMergeBox.ConfirmRevert", error);
        }
    }

    /// <summary>
    /// Revert's click (confirmRevert and revert, 0b17218): asks first (not destructive: Revert is Enter's), then the
    /// box waits while the host opens the pull request that reverts <paramref name="number"/>
    /// (<see cref="RepoTabSession.RevertPullRequestAsync"/>, off the UI thread), which then opens; a failure is a
    /// toast. The new pull request's number, null when none was opened.
    /// </summary>
    private async Task<int?> RevertAsync(int number, string @base)
    {
        if (_host.XamlRoot is not { } root || _reverting is not null)
            return null;
        HostingKind kind = _session.Hosting.Kind;
        string host = HostingStore.KindName(kind);
        string reference = kind.Reference(new HostedItem.PullRequest(number));
        string noun = kind.PullRequestNoun.ToLowerInvariant();
        var title = new DialogText($"Revert {reference}?");
        DialogText message = new DialogText(
                $"{host} makes a branch that reverts the changes of {reference} and opens a {noun} of it into ")
            .Code(@base).Text(". Nothing changes on ").Code(@base).Text(" until that one is merged.");
#if HISTQ_QA
        (ConfirmChoice? choice, _) = _qaAcceptsConfirm
            ? ((ConfirmChoice?)ConfirmChoice.Primary, false)
            : await ConfirmDialog.ChooseAsync(
                root, title, message, "Revert", secondary: null, cancel: "Cancel", isDestructive: false,
                asksAlways: false);
#else
        (ConfirmChoice? choice, _) = await ConfirmDialog.ChooseAsync(
            root, title, message, "Revert", secondary: null, cancel: "Cancel", isDestructive: false, asksAlways: false);
#endif
        if (choice != ConfirmChoice.Primary || _released || _number != number || _reverting is not null)
            return null;
        _reverting = number;
        Redraw();
#if HISTQ_QA
        QaRevertStarted = number;
#endif
        int? created;
        try
        {
            created = await _session.RevertPullRequestAsync(number);
        }
        finally
        {
            _reverting = null;
            Redraw();
        }

#if HISTQ_QA
        QaRevertCreated = created;
#endif
        return created;
    }

    /// <summary>The state shown again with the detail in place (Revert's wait began or ended).</summary>
    private void Redraw()
    {
        if (_released || _detail is not { } detail)
            return;
        _stateOf = null;
        Show(detail, _number);
    }

    /// <summary>Update branch: the host merges the base into the head, pinned to the shown one; busy from the click
    /// until the host accepted it.</summary>
    private Button UpdateBranchButton(PullRequestDetail detail, PullRequestAction? busy)
    {
        HostedPullRequest pull = detail.Pull;
        ProgressRing spinner = PrUi.Spinner();
        Button button = PrUi.TextButton("Update branch", spinner: spinner);
        button.HorizontalAlignment = HorizontalAlignment.Left;
        button.IsEnabled = busy is null;
        PrUi.SetSpinner(spinner, busy is PullRequestAction.UpdateBranch);
        ToolTipService.SetToolTip(button, $"Merge {DisplayText.Sanitize(pull.Base.Ref)} into {DisplayText.Sanitize(pull.Head.Ref)} "
            + $"on {HostingStore.KindName(_session.Hosting.Kind)}");
        int number = pull.Number;
        string sha = pull.Head.Sha;
        button.Click += (_, _) =>
            _ = _session.PullDetail.Perform(new PullRequestAction.UpdateBranch(sha), number, _session.PageHost);
        return button;
    }

    private async void ConfirmDeleteBranch(int number, string branch, bool locally, bool sameRepository)
    {
        try
        {
            await DeleteBranchAsync(number, branch, locally, sameRepository);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("PrMergeBox.ConfirmDeleteBranch", error);
        }
    }

    /// <summary>
    /// Delete branch's entries (confirmDeleteBranch, 0b17218): ask first (destructive: Cancel is Enter's), then delete
    /// the head branch on the host (shown gone at once) and, for a branch of this repository, prune its
    /// remote-tracking branch (<see cref="RepoTabSession.PruneMergedBranch"/>). <paramref name="locally"/>: the local
    /// branch of the same name goes first, through the local delete (<c>branch -d</c>, which refuses commits no other
    /// branch has; never <c>-D</c>, and no Delete Anyway here); the host's branch is deleted only once it went.
    /// </summary>
    private async Task DeleteBranchAsync(int number, string branch, bool locally, bool sameRepository)
    {
        if (_host.XamlRoot is not { } root)
            return;
        string host = HostingStore.KindName(_session.Hosting.Kind);
        DialogText title = locally
            ? new DialogText("Delete branch ").Code(branch).Text($" on {host} and locally?")
            : new DialogText("Delete branch ").Code(branch).Text("?");
        string message = locally
            ? "The local branch is deleted first (git refuses if it has commits no other branch has), then the "
                + $"branch on {host}. Restore branch brings back only the one on {host}."
            : $"The branch is deleted on {host}. Restore branch brings it back at its last commit.";
#if HISTQ_QA
        bool confirmed = _qaAcceptsConfirm || await ConfirmDialog.AskAsync(root, title, message, "Delete Branch");
#else
        bool confirmed = await ConfirmDialog.AskAsync(root, title, message, "Delete Branch");
#endif
        if (!confirmed || _released || _number != number)
            return;
#if HISTQ_QA
        QaDeleteChoice = locally ? "hostAndLocal" : "host";
#endif
        RepoTabSession session = _session;
        if (locally)
        {
            RepoTabSession.DeleteBranchOutcome outcome = await session.DeleteBranchAsync(branch, force: false);
#if HISTQ_QA
            QaLocalDelete = outcome.ToString();
#endif
            // Refused or failed (its toast says why): the host's branch stays.
            if (outcome != RepoTabSession.DeleteBranchOutcome.Deleted)
                return;
        }

        DispatcherQueue dispatcher = _host.DispatcherQueue;
        await session.PullDetail.Perform(new PullRequestAction.DeleteBranch(branch), number, session.PageHost, () =>
        {
            // Off the UI thread. A fork's branch is not on this remote.
            if (sameRepository)
                dispatcher.TryEnqueue(() => session.PruneMergedBranch(branch));
#if HISTQ_QA
            Volatile.Write(ref _qaHostDeleted, 1);
#endif
        });
    }

    // GitHub's columns

    /// <summary>A column's word, what stands, its tone (null: gray) and how far it got (null: no bar).</summary>
    private sealed record ColumnValue(string Title, string Note, Brush? Tone, double? Fraction);

    private void UpdateColumns(PullRequestDetail detail)
    {
        _columns[0].Update(ChecksColumn(detail), _openColumn == PrMergeColumnKind.Checks);
        _columns[1].Update(CommentsColumn(detail), _openColumn == PrMergeColumnKind.Comments);
        _columns[2].Update(ApprovalsColumn(detail), _openColumn == PrMergeColumnKind.Approvals);
        if (_detailsOf is { } shown && ReferenceEquals(shown.Detail, detail) && shown.Open == _openColumn)
            return;
        _detailsOf = (detail, _openColumn);
        if (_openColumn is not { } open)
        {
            _detailsHost.Child = null;
            _detailsHost.Visibility = Visibility.Collapsed;
            return;
        }

        _detailsHost.Child = Details(detail, open);
        _detailsHost.Visibility = Visibility.Visible;
    }

    /// <summary>A column's click: its details show under the columns, a second click hides them; at once.</summary>
    private void Toggle(PrMergeColumnKind kind)
    {
        _openColumn = _openColumn == kind ? null : kind;
        if (_detail is { } detail && !_released)
            UpdateColumns(detail);
    }

    /// <summary>The columns side by side (each at least <see cref="ColumnMinWidth"/>), or under each other.</summary>
    private void Arrange(bool wide)
    {
        _wide = wide;
        _columnsGrid.ColumnDefinitions.Clear();
        _columnsGrid.RowDefinitions.Clear();
        for (int index = 0; index < _columns.Length; index++)
        {
            if (wide)
                _columnsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            else
                _columnsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            FrameworkElement element = _columns[index].Element;
            Grid.SetColumn(element, wide ? index : 0);
            Grid.SetRow(element, wide ? 0 : index);
        }
    }

    /// <summary>The checks of the head: how many are done (passed, skipped or neutral) of those that ran; "No checks"
    /// without runs, "Loading…" while they load, "Could not be read" when their read failed.</summary>
    private static ColumnValue ChecksColumn(PullRequestDetail detail)
    {
        const string title = "Checks";
        Loadable<IReadOnlyList<HostedCheckRun>> checks = detail.Checks;
        switch (checks.State)
        {
            case LoadableState.Loaded when checks.Value is { Count: > 0 }:
                break;
            case LoadableState.Loaded:
                return new(title, "No checks", null, null);
            case LoadableState.Failed:
                return new(title, "Could not be read", null, null);
            default:
                return new(title, "Loading…", null, null);
        }

        IReadOnlyList<HostedCheckRun> runs = checks.Value!;
        StatusLine? status = ChecksStatus(runs);
        int done = runs.Count(run => run.Status == "completed" && run.Conclusion is "success" or "skipped" or "neutral");
        return new(title, status?.Note ?? "", status?.Tone, (double)done / runs.Count);
    }

    /// <summary>The review conversations: how many are left to resolve; "No conversations" without threads.</summary>
    private static ColumnValue CommentsColumn(PullRequestDetail detail)
    {
        IReadOnlyList<HostedReviewThread> threads = detail.Threads.Value?.All ?? [];
        if (threads.Count == 0)
            return new("Comments", "No conversations", null, null);
        string count = threads.Count.ToString(CultureInfo.InvariantCulture);
        if (detail.Threads.Value?.StatesFailed == true)
        {
            return new("Comments",
                $"{count} {(threads.Count == 1 ? "conversation" : "conversations")}, resolution unknown", null, null);
        }

        int resolved = threads.Count(thread => thread.State?.IsResolved == true);
        int open = threads.Count - resolved;
        Brush tone = open == 0
            ? PaletteResources.Brush("DiffAddedSignBrush")
            : new SolidColorBrush(PaletteResources.Color("ConflictToneColor"));
        return new("Comments",
            open == 0 ? "All conversations resolved" : $"{open.ToString(CultureInfo.InvariantCulture)} unresolved", tone,
            (double)resolved / threads.Count);
    }

    /// <summary>The reviewers: how many approved and how many are pending (requested, no review yet), changes
    /// requested first.</summary>
    private static ColumnValue ApprovalsColumn(PullRequestDetail detail)
    {
        IReadOnlyList<PrReviewer> reviewers = detail.Reviewers;
        if (reviewers.Count == 0)
            return new("Approvals", "No reviewers", null, null);
        int approved = reviewers.Count(reviewer => reviewer.State == "APPROVED");
        int changes = reviewers.Count(reviewer => reviewer.State == "CHANGES_REQUESTED");
        int pending = reviewers.Count(reviewer => reviewer.State is null);
        List<string> parts = [];
        if (changes > 0)
            parts.Add($"{changes.ToString(CultureInfo.InvariantCulture)} requested changes");
        if (approved > 0)
            parts.Add($"{approved.ToString(CultureInfo.InvariantCulture)} approved");
        if (pending > 0)
            parts.Add($"{pending.ToString(CultureInfo.InvariantCulture)} pending");
        Brush? tone = changes > 0 ? PaletteResources.Brush("DiffRemovedSignBrush")
            : approved > 0 ? PaletteResources.Brush("DiffAddedSignBrush") : null;
        return new("Approvals", parts.Count == 0 ? "Reviewed" : string.Join(", ", parts), tone,
            (double)approved / reviewers.Count);
    }

    /// <summary>The checks line from the head's check runs: failures first, then runs not finished, then all passed;
    /// null without runs.</summary>
    private static StatusLine? ChecksStatus(IReadOnlyList<HostedCheckRun> runs)
    {
        if (runs.Count == 0)
            return null;
        int failed = runs.Count(run => run.Status == "completed" && s_failed.Contains(run.Conclusion ?? ""));
        int pending = runs.Count(run => run.Status != "completed");
        int passed = runs.Count(run => run.Status == "completed" && run.Conclusion == "success");
        int skipped = runs.Count(run => run.Status == "completed" && run.Conclusion is "skipped" or "neutral");
        static string Plural(int count, string word) =>
            $"{count.ToString(CultureInfo.InvariantCulture)} {word} {(count == 1 ? "check" : "checks")}";
        if (failed > 0)
        {
            return new(PaletteResources.Brush("DiffRemovedSignBrush"), FailureGlyph, "Some checks were not successful",
                $"{Plural(failed, "failing")}, {Plural(passed, "successful")}");
        }

        if (pending > 0)
        {
            return new(new SolidColorBrush(PaletteResources.Color("ConflictToneColor")), ClockGlyph,
                "Some checks haven't completed yet", $"{Plural(pending, "pending")}, {Plural(passed, "successful")}");
        }

        return new(PaletteResources.Brush("DiffAddedSignBrush"), SuccessGlyph, "All checks have passed",
            Plural(passed, "successful") + (skipped > 0 ? $", {skipped.ToString(CultureInfo.InvariantCulture)} skipped" : ""));
    }

    /// <summary>The open column's details: each check run (its page on the host), each conversation left to resolve
    /// (a click goes to Files changed), each reviewer with their review (mergeColumnDetails).</summary>
    private FrameworkElement Details(PullRequestDetail detail, PrMergeColumnKind kind)
    {
        var rows = new StackPanel { Spacing = 2 };
        string host = HostingStore.KindName(_session.Hosting.Kind);
        switch (kind)
        {
            case PrMergeColumnKind.Checks:
                if (detail.Checks.Value is { Count: > 0 } runs)
                {
                    foreach (HostedCheckRun run in runs)
                        rows.Children.Add(CheckRow(run, host));
                }
                else
                {
                    rows.Children.Add(Note(detail.Checks.Value is null ? "The checks are not loaded." : "No checks ran."));
                }

                break;
            case PrMergeColumnKind.Comments:
                List<HostedReviewThread> open =
                    [.. (detail.Threads.Value?.All ?? []).Where(thread => thread.State?.IsResolved != true)];
                if (open.Count == 0)
                    rows.Children.Add(Note("No conversation is left to resolve."));
                foreach (HostedReviewThread thread in open)
                    rows.Children.Add(ThreadRow(thread));
                break;
            default:
                if (detail.Reviewers.Count == 0)
                    rows.Children.Add(Note("No reviewers."));
                HostAvatars avatars = HostAvatars.Of(_session.Hosting);
                foreach (PrReviewer reviewer in detail.Reviewers)
                    rows.Children.Add(ReviewerRow(reviewer, avatars));
                break;
        }

        return rows;
    }

    private static TextBlock Note(string text) => new()
    {
        Text = text,
        FontSize = 12,
        Opacity = 0.6,
        MinHeight = RowHeight,
        Padding = new Thickness(8, 6, 8, 0),
    };

    /// <summary>A conversation left to resolve (PRMergeThreadRow): its file and line, who started it and the start of
    /// what they wrote; a click goes to Files changed, where it sits under its line.</summary>
    private Button ThreadRow(HostedReviewThread thread)
    {
        HostedReviewComment? first = thread.Comments.Count > 0 ? thread.Comments[0] : null;
        string line = thread.Line is { } number ? $" · line {number.ToString(CultureInfo.InvariantCulture)}" : "";
        string excerpt = (first?.Body ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries) is [var head, ..]
            ? head.TrimEnd('\r') : "";
        string place = DisplayText.Sanitize(thread.Path) + line;
        string who = $"{DisplayText.Sanitize(first?.User?.Login ?? "ghost")}: {DisplayText.Sanitize(excerpt)}";

        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var icon = new FontIcon { Glyph = ThreadGlyph, FontSize = 13, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
        grid.Children.Add(icon);
        var path = new TextBlock
        {
            Text = place,
            FontFamily = new FontFamily(SettingsRows.MonoFont),
            FontSize = 12,
            MaxWidth = 320,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(path, 1);
        grid.Children.Add(path);
        TextBlock text = Caption(who);
        text.TextTrimming = TextTrimming.CharacterEllipsis;
        text.TextWrapping = TextWrapping.NoWrap;
        Grid.SetColumn(text, 2);
        grid.Children.Add(text);

        Button row = RowButton(grid);
        ToolTipService.SetToolTip(row, "Show it in Files changed");
        AutomationProperties.SetName(row, $"{place}, {who}");
        row.Click += (_, _) => _selectTab(PrTab.Files);
        return row;
    }

    /// <summary>A reviewer (PRMergeReviewerRow): their avatar and login, and their review ("Approved", "Changes
    /// requested", "Commented", "Pending" while only requested). The avatar loads as <paramref name="avatars"/> says,
    /// from the reviewer's login, id and avatar URL.</summary>
    private static Grid ReviewerRow(PrReviewer reviewer, HostAvatars avatars)
    {
        (string Word, Brush? Tone) look = reviewer.State switch
        {
            "APPROVED" => ("Approved", PaletteResources.Brush("DiffAddedSignBrush")),
            "CHANGES_REQUESTED" => ("Changes requested", PaletteResources.Brush("DiffRemovedSignBrush")),
            "COMMENTED" => ("Commented", null),
            "DISMISSED" => ("Dismissed", null),
            null => ("Pending", new SolidColorBrush(PaletteResources.Color("ConflictToneColor"))),
            { } other => (Capitalized(DisplayText.Sanitize(other)), null),
        };
        (string word, Brush? tone) = look;
        string login = DisplayText.Sanitize(reviewer.Login);
        var row = new Grid { ColumnSpacing = 8, MinHeight = RowHeight, Padding = new Thickness(8, 0, 8, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        FrameworkElement avatar = PrUi.Avatar(login, 18, avatars, PrSideCards.Account(reviewer));
        row.Children.Add(avatar);
        var name = new TextBlock
        {
            Text = login,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        };
        Grid.SetColumn(name, 1);
        row.Children.Add(name);
        TextBlock state = Caption(word);
        if (tone is not null)
        {
            state.Opacity = 1;
            state.Foreground = tone;
        }

        Grid.SetColumn(state, 2);
        row.Children.Add(state);
        AutomationProperties.SetName(row, $"{login}, {word}");
        return row;
    }

    /// <summary>"CHANGES_REQUESTED" → "Changes requested" (Swift's capitalized with underscores as spaces).</summary>
    private static string Capitalized(string raw) => CultureInfo.InvariantCulture.TextInfo
        .ToTitleCase(raw.ToLowerInvariant()).Replace('_', ' ');

    /// <summary>A check run in the Checks column's details (PRCheckRow, as the Checks tab draws it): its state icon,
    /// name, "success · 4m 0s", and the button that opens its page (an absolute https URL without userinfo).</summary>
    private Grid CheckRow(HostedCheckRun run, string host)
    {
        string name = DisplayText.Sanitize(run.Name);
        string detail = DisplayText.Sanitize(CheckDetail(run));
        string glyph = NeutralGlyph;
        Brush? tone = null;
        if (!string.Equals(run.Status, "completed", StringComparison.Ordinal))
            (glyph, tone) = (ClockGlyph, new SolidColorBrush(PaletteResources.Color("ConflictToneColor")));
        else if (s_failed.Contains(run.Conclusion ?? ""))
            (glyph, tone) = (FailureGlyph, PaletteResources.Brush("DiffRemovedSignBrush"));
        else if (string.Equals(run.Conclusion, "success", StringComparison.Ordinal))
            (glyph, tone) = (SuccessGlyph, PaletteResources.Brush("DiffAddedSignBrush"));
        var row = new Grid
        {
            ColumnSpacing = 8,
            MinHeight = RowHeight,
            Padding = new Thickness(8, 0, 4, 0),
            CornerRadius = new CornerRadius(RowHeight / 2),
            Background = _clear,
        };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var icon = new FontIcon { Glyph = glyph, FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
        if (tone is null)
            icon.Opacity = 0.6;
        else
            icon.Foreground = tone;
        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
        row.Children.Add(icon);
        var nameText = new TextBlock
        {
            Text = name,
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        };
        ToolTipService.SetToolTip(nameText, name);
        Grid.SetColumn(nameText, 1);
        row.Children.Add(nameText);
        TextBlock detailText = Caption(detail);
        detailText.FontSize = 11;
        Grid.SetColumn(detailText, 2);
        row.Children.Add(detailText);
        Button open = PrUi.IconButton(OpenGlyph, $"Open this check on {host}", $"Open {name} on {host}", size: 13);
        string? url = WebLink.WebUri(run.HtmlURL) is { } uri
            && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal) ? uri.AbsoluteUri : null;
        open.IsEnabled = url is not null;
        open.Click += (_, _) => BrowserLaunch.Open(url);
        Grid.SetColumn(open, 3);
        row.Children.Add(open);
        row.PointerEntered += (_, _) => row.Background = _hover;
        PointerEventHandler leave = (_, _) => row.Background = _clear;
        row.PointerExited += leave;
        row.PointerCanceled += leave;
        row.PointerCaptureLost += leave;
        return row;
    }

    /// <summary>"success · 4m 0s", "in progress", "queued" (the Checks tab's detail).</summary>
    private static string CheckDetail(HostedCheckRun run)
    {
        if (!string.Equals(run.Status, "completed", StringComparison.Ordinal))
            return run.Status.Replace('_', ' ');
        string conclusion = (run.Conclusion ?? "completed").Replace('_', ' ');
        if (run.StartedAt is not { } start || run.CompletedAt is not { } end || end < start)
            return conclusion;
        long seconds = (long)(end - start).TotalSeconds;
        string duration = seconds >= 60
            ? string.Create(CultureInfo.InvariantCulture, $"{seconds / 60}m {seconds % 60}s")
            : string.Create(CultureInfo.InvariantCulture, $"{seconds}s");
        return $"{conclusion} · {duration}";
    }

    /// <summary>A borderless full-width button holding a row, with a capsule hover fill.</summary>
    private Button RowButton(UIElement content)
    {
        var button = new Button
        {
            Content = content,
            MinHeight = RowHeight,
            Padding = new Thickness(8, 0, 8, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            CornerRadius = new CornerRadius(RowHeight / 2),
            Background = _clear,
            BorderThickness = new Thickness(0),
        };
        button.Resources["ButtonBackgroundPointerOver"] = _hover;
        button.Resources["ButtonBackgroundPressed"] = PaletteResources.Brush("PressedFillBrush");
        button.Resources["ButtonBorderBrushPointerOver"] = _clear;
        button.Resources["ButtonBorderBrushPressed"] = _clear;
        return button;
    }

    private static TextBlock Caption(string text) => new()
    {
        Text = text,
        FontSize = 12,
        Opacity = 0.6,
        TextWrapping = TextWrapping.Wrap,
        VerticalAlignment = VerticalAlignment.Center,
    };

    // GitLab's merge box

    /// <summary>GitLab's status box for an open merge request: its headline, the chevron that shows or hides the
    /// details, and the details inside it while shown (open at first, as on GitLab).</summary>
    private Border GitLabStatusBox(PullRequestDetail detail, PullRequestAction? busy, bool expanded)
    {
        string title = expanded ? "Hide the details" : "Show the details";
        Button chevron = PrUi.IconButton(expanded ? ChevronUpGlyph : ChevronDownGlyph, title, title);
        chevron.Click += (_, _) =>
        {
            PullRequestPage page = _session.PullDetail;
            page.MergeDetailsExpanded = !page.MergeDetailsExpanded;
            if (_detail is { } shown && !_released)
                Show(shown, _number);
        };
        return StatusBox(GitLabStatus(detail, busy), expanded ? GitLabDetails(detail, busy) : null, chevron, Resolve(detail));
    }

    /// <summary>GitLab's headline for an open merge request, from detailed_merge_status (HostedMergeDetails.Status) in
    /// GitLab's words: conflicts first, then a draft, a rebase running, then ready (to the token's user, or to the
    /// members who can write to the target branch when GitLab says they cannot merge), still checking, or the reason it
    /// is blocked (any value Histq does not know as a generic block) (gitLabStatus).</summary>
    private StatusLine GitLabStatus(PullRequestDetail detail, PullRequestAction? busy)
    {
        HostedPullRequest pull = detail.Pull;
        HostedMergeDetails? details = pull.MergeDetails;
        string @base = DisplayText.Sanitize(pull.Base.Ref);
        string host = HostingStore.KindName(_session.Hosting.Kind);
        if (HasConflicts(pull))
        {
            return new(PaletteResources.Brush("DiffRemovedSignBrush"), WarningGlyph,
                "Merge blocked: merge conflicts must be resolved.", $"Resolve the conflicts with {@base} to merge it.");
        }

        if (pull.Draft == true || details?.Status == "draft_status")
        {
            return new(null, DraftGlyph, "Merge blocked: this merge request is still a draft.",
                $"Mark it as ready on {host} to merge it.");
        }

        if (details?.RebaseInProgress == true || busy is PullRequestAction.Rebase)
            return new(null, ClockGlyph, $"Rebasing the source branch onto {@base}…", null);
        Brush green = PaletteResources.Brush("DiffAddedSignBrush");
        Brush blocked = new SolidColorBrush(PaletteResources.Color("ConflictToneColor"));
        StatusLine Blocked(string title) => new(blocked, LockGlyph, title, null);
        return (details?.Status ?? (pull.Mergeable == true ? "mergeable" : null)) switch
        {
            "mergeable" => details?.ViewerCanMerge == false
                ? new(green, SuccessGlyph, "Ready to merge by members who can write to the target branch.", null)
                : new(green, SuccessGlyph, "Ready to merge!", null),
            null or "checking" or "unchecked" or "preparing" or "approvals_syncing" =>
                new(null, ClockGlyph, "Checking whether this merge request can be merged…", null),
            "not_approved" => Blocked("Merge blocked: all required approvals must be given."),
            "discussions_not_resolved" => Blocked("Merge blocked: all threads must be resolved."),
            "ci_must_pass" => Blocked("Merge blocked: the pipeline must succeed."),
            "ci_still_running" => Blocked("Merge blocked: the pipeline is still running."),
            "need_rebase" => Blocked("Merge blocked: the source branch must be rebased onto the target branch."),
            "requested_changes" => Blocked("Merge blocked: the requested changes must be approved by their reviewer."),
            "merge_request_blocked" => Blocked("Merge blocked: another merge request must be merged first."),
            "status_checks_must_pass" => Blocked("Merge blocked: all status checks must pass."),
            "not_open" => Blocked("Merge blocked: the merge request must be open."),
            _ => new(blocked, LockGlyph, "Merge blocked: this merge request cannot be merged yet.", $"Open it on {host} to see why."),
        };
    }

    /// <summary>The merge box's details, one bulleted line each: how far the source branch is behind the target with
    /// Rebase source branch, GitLab's last merge or rebase error, the commits the merge adds to the target, and whether
    /// the source branch goes (gitLabDetails).</summary>
    private StackPanel GitLabDetails(PullRequestDetail detail, PullRequestAction? busy)
    {
        HostedPullRequest pull = detail.Pull;
        HostedMergeDetails? details = pull.MergeDetails;
        var lines = new StackPanel { Spacing = 6, Padding = new Thickness(4, 0, 0, 0) };
        if (details?.CommitsBehind is > 0 and var behind)
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(DetailText(
                $"The source branch is {behind.ToString(CultureInfo.InvariantCulture)} {(behind == 1 ? "commit" : "commits")} behind the target branch."));
            if (_session.Hosting.Offers(HostingCapabilities.RebaseSourceBranch))
            {
                Button rebase = RebaseButton(detail, busy);
                rebase.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(rebase, 1);
                row.Children.Add(rebase);
            }
            lines.Children.Add(DetailLine(row));
        }

        if (details?.MergeError is { Length: > 0 } error)
        {
            TextBlock text = DetailText(DisplayText.Sanitize(error));
            text.Foreground = PaletteResources.Brush("DiffRemovedSignBrush");
            lines.Children.Add(DetailLine(text));
        }

        // "N commits and 1 merge commit will be added to <target>.": the commits (one when squashed), with the merge
        // commit where the project's merge method makes one; none while the commits are unknown.
        if ((IsSquashing(detail) ? 1 : pull.Commits ?? detail.Commits.Value?.Count) is { } count)
        {
            string merge = detail.RepositoryInfo?.MergeCommit == true ? " and 1 merge commit" : "";
            TextBlock added = DetailText("");
            added.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
            {
                Text = $"{count.ToString(CultureInfo.InvariantCulture)} {(count == 1 ? "commit" : "commits")}{merge} will be added to ",
            });
            added.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
            {
                Text = DisplayText.Sanitize(pull.Base.Ref),
                FontFamily = new FontFamily(SettingsRows.MonoFont),
            });
            added.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = "." });
            lines.Children.Add(DetailLine(added));
        }

        lines.Children.Add(DetailLine(DetailText(DeletesSourceBranch(detail)
            ? "Source branch will be deleted." : "Source branch will not be deleted.")));
        return lines;
    }

    /// <summary>A bulleted line of the merge box's details.</summary>
    private static Grid DetailLine(FrameworkElement content)
    {
        var grid = new Grid { ColumnSpacing = 6 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var bullet = new TextBlock { Text = "•", FontSize = 12, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAccessibilityView(bullet, AccessibilityView.Raw);
        grid.Children.Add(bullet);
        content.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(content, 1);
        grid.Children.Add(content);
        return grid;
    }

    private static TextBlock DetailText(string text) => new()
    {
        Text = text,
        FontSize = 12,
        TextWrapping = TextWrapping.Wrap,
        VerticalAlignment = VerticalAlignment.Center,
    };

    /// <summary>Rebase source branch: GitLab rebases the source branch onto the target, the head pinned to the shown
    /// one; busy from the click until GitLab has finished (rebaseButton).</summary>
    private Button RebaseButton(PullRequestDetail detail, PullRequestAction? busy)
    {
        HostedPullRequest pull = detail.Pull;
        ProgressRing spinner = PrUi.Spinner();
        Button button = PrUi.TextButton("Rebase source branch", spinner: spinner);
        PrUi.SetSpinner(spinner, busy is PullRequestAction.Rebase);
        button.IsEnabled = busy is null && pull.MergeDetails?.RebaseInProgress != true;
        ToolTipService.SetToolTip(button, $"Rebase {DisplayText.Sanitize(pull.Head.Ref)} onto {DisplayText.Sanitize(pull.Base.Ref)} "
            + $"on {HostingStore.KindName(_session.Hosting.Kind)}");
        int number = pull.Number;
        string sha = pull.Head.Sha;
        button.Click += (_, _) =>
        {
            if (_session.PullDetail.Running is null)
                _ = _session.PullDetail.Perform(new PullRequestAction.Rebase(sha), number, _session.PageHost);
        };
        return button;
    }

    /// <summary>The connected provider's merge methods include squash (merge, squash and rebase while none is
    /// connected: GitHubStore.mergeMethods).</summary>
    private bool OffersSquash => _session.Hosting.Api?.Client.MergeMethods.Contains(HostedMergeMethod.Squash) ?? true;

    /// <summary>Whether the merge squashes: the user's choice, else the project's rule (squash_option: always, never, or
    /// the merge request's own squash_on_merge, else the rule's default) (isSquashing).</summary>
    private bool IsSquashing(PullRequestDetail detail)
    {
        if (!OffersSquash)
            return false;
        HostedSquashOption? option = detail.RepositoryInfo?.SquashOption;
        return option switch
        {
            HostedSquashOption.Always => true,
            HostedSquashOption.Never => false,
            _ => _session.PullDetail.SquashChoice ?? detail.Pull.MergeDetails?.SquashOnMerge ?? option == HostedSquashOption.DefaultOn,
        };
    }

    /// <summary>Whether the merge deletes the source branch: the user's choice, else the merge request's own setting
    /// (deletesSourceBranch).</summary>
    private bool DeletesSourceBranch(PullRequestDetail detail) =>
        _session.PullDetail.DeleteSourceBranchChoice ?? detail.Pull.MergeDetails?.DeletesSourceBranch ?? false;

    /// <summary>Whether the provider takes the delete-source-branch option with a merge (GitLab's, Bitbucket's).</summary>
    private bool SupportsDeleteSourceBranch =>
        _session.Hosting.Api?.Client.SupportedMergeOptions.Contains(HostedMergeOption.DeleteSourceBranch) ?? false;

    /// <summary>The merge options (gitLabOptions): Delete source branch (where the provider takes it) and Squash
    /// commits (unless the project never squashes; locked on when it always does); off while an action runs.</summary>
    private void UpdateGitLabOptions(PullRequestDetail detail, PullRequestAction? busy)
    {
        HostedSquashOption? option = detail.RepositoryInfo?.SquashOption;
        _deleteSource.Visibility = SupportsDeleteSourceBranch ? Visibility.Visible : Visibility.Collapsed;
        _deleteSource.IsChecked = DeletesSourceBranch(detail);
        _deleteSource.IsEnabled = busy is null;
        bool squashes = OffersSquash && option != HostedSquashOption.Never;
        _squash.Visibility = squashes ? Visibility.Visible : Visibility.Collapsed;
        _squash.IsChecked = IsSquashing(detail);
        _squash.IsEnabled = busy is null && option != HostedSquashOption.Always;
        ToolTipService.SetToolTip(_squash, option == HostedSquashOption.Always ? "The project always squashes" : null);
        _gitLabOptions.Visibility = _deleteSource.Visibility == Visibility.Visible || squashes
            ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>An option's click: kept as the user's choice for the open merge request, shown at once (the details'
    /// lines follow it).</summary>
    private void ChooseGitLabOption(bool? delete, bool? squash)
    {
        PullRequestPage page = _session.PullDetail;
        if (delete is { } deletes)
            page.DeleteSourceBranchChoice = deletes;
        if (squash is { } squashes)
            page.SquashChoice = squashes;
        if (_detail is { } detail && !_released)
            Show(detail, _number);
    }

    // The merge row

    /// <summary>The methods the picker offers: the pull request's own (Bitbucket's destination branch) where the host
    /// gives them, on every layout but the default, else the client's in the common order (merge, squash and rebase
    /// while none is connected).</summary>
    private List<HostedMergeMethod> MergeMethods(PullRequestDetail detail)
    {
        if (!detail.Layout.Equals(PrPageLayout.Default) && detail.Pull.AllowedMergeMethods is { Count: > 0 } own)
            return [.. own];
        IReadOnlySet<HostedMergeMethod>? offered = _session.Hosting.Api?.Client.MergeMethods;
        return
        [
            .. HostedMergeMethod.All.Where(method => offered?.Contains(method)
                ?? method is HostedMergeMethod.Merge or HostedMergeMethod.Squash or HostedMergeMethod.Rebase),
        ];
    }

    /// <summary>Whether the picker writes the pull request's own choice (a layout with its own list).</summary>
    private static bool OwnList(PullRequestDetail detail) =>
        !detail.Layout.Equals(PrPageLayout.Default) && detail.Pull.AllowedMergeMethods is { Count: > 0 };

    /// <summary>The method the picker shows. A pull request with its own list: the user's choice for it, else its
    /// default, else a merge commit, else the first offered. Otherwise: the user's last choice (kept across pull
    /// requests), else a merge commit (shownMergeMethod).</summary>
    private HostedMergeMethod ShownMergeMethod(PullRequestDetail detail, List<HostedMergeMethod> methods)
    {
        PullRequestPage page = _session.PullDetail;
        if (OwnList(detail))
        {
            if (page.OwnMergeMethod is { } chosen && methods.Contains(chosen))
                return chosen;
            if (detail.Pull.DefaultMergeMethod is { } preferred && methods.Contains(preferred))
                return preferred;
        }
        else if (page.MergeMethod is { } chosen && methods.Contains(chosen))
        {
            return chosen;
        }

        return methods.Contains(HostedMergeMethod.Merge) ? HostedMergeMethod.Merge
            : methods.Count > 0 ? methods[0] : HostedMergeMethod.Merge;
    }

    /// <summary>The method's title in the picker: the host's own name off the default layout.</summary>
    private string MethodTitle(PullRequestDetail detail, HostedMergeMethod method) =>
        detail.Layout.Equals(PrPageLayout.Default) ? method.Title : method.TitleOn(_session.Hosting.Kind);

    /// <summary>The method picker and Merge: green with the green status box, neutral while blocked, out of date or
    /// checking, off with conflicts, for a draft or while an action runs (mergeControls).</summary>
    private void UpdateMergeControls(PullRequestDetail detail, PullRequestAction? busy)
    {
        HostedPullRequest pull = detail.Pull;
        if (detail.Layout.MergeBoxes && !detail.Layout.GitHubMergeBox)
        {
            // GitLab's Merge (gitLabMergeButton): squash or not by the option, no picker.
            PrUi.SetTitle(_merge, "Merge");
            SetMergeEnabled(pull, busy);
            return;
        }

        List<HostedMergeMethod> methods = MergeMethods(detail);
        HostedMergeMethod shown = ShownMergeMethod(detail, methods);
        string title = MethodTitle(detail, shown);
        if (_method.Content as string != title)
            _method.Content = title;
        AutomationProperties.SetName(_method, $"Merge method: {title}");
        var menu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        bool own = OwnList(detail);
        foreach (HostedMergeMethod method in methods)
        {
            var item = new ToggleMenuFlyoutItem { Text = MethodTitle(detail, method), IsChecked = method == shown };
            HostedMergeMethod picked = method;
            item.Click += (_, _) => PickMethod(picked, own);
            menu.Items.Add(item);
        }

        _method.Flyout = menu;

        PrUi.SetTitle(_merge, detail.Layout.Words.Complete ?? "Merge");
        SetMergeEnabled(pull, busy);
    }

    /// <summary>Merge: off with conflicts, for a draft or while an action runs; green with the green status box.</summary>
    private void SetMergeEnabled(HostedPullRequest pull, PullRequestAction? busy)
    {
        _merge.IsEnabled = busy is null && pull.Draft != true && !HasConflicts(pull);
        if (MergesCleanly(pull))
        {
            _merge.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x23, 0x86, 0x36));
            _merge.Foreground = new SolidColorBrush(PaletteResources.Color("OnAccentColor"));
        }
        else
        {
            _merge.ClearValue(Control.BackgroundProperty);
            _merge.ClearValue(Control.ForegroundProperty);
        }
    }

    /// <summary>A method picked: kept as the pull request's own choice or the user's last one, shown at once.</summary>
    private void PickMethod(HostedMergeMethod method, bool own)
    {
        PullRequestPage page = _session.PullDetail;
        if (own)
            page.OwnMergeMethod = method;
        else
            page.MergeMethod = method;
        if (_detail is { } detail && !_released)
            UpdateMergeControls(detail, page.Busy.GetValueOrDefault(_number));
    }

    /// <summary>
    /// Merge's click: asks first (not destructive: Merge is Enter's), naming the commits, the branches and how; then
    /// merges the head this detail shows (its sha goes with the merge, so a push after this confirmation fails it).
    /// Once merged, a branch of this repository (not a fork's) has its remote-tracking branch pruned when the host
    /// deleted it (confirmMerge's afterSuccess, RepoActionBar.swift pruneMergedBranch).
    /// </summary>
    private async void ConfirmMerge()
    {
        try
        {
            if (_detail is not { } detail || _host.XamlRoot is not { } root)
                return;
            HostedPullRequest pull = detail.Pull;
            bool gitLab = detail.Layout.MergeBoxes && !detail.Layout.GitHubMergeBox;
            HostedMergeMethod method = gitLab
                ? IsSquashing(detail) ? HostedMergeMethod.Squash : HostedMergeMethod.Merge
                : ShownMergeMethod(detail, MergeMethods(detail));
            int number = pull.Number;
            string sha = pull.Head.Sha;
            string head = pull.Head.Ref;
            string @base = pull.Base.Ref;
            bool sameRepository = pull.IsFromSameRepository;
            int count = pull.Commits ?? detail.Commits.Value?.Count ?? 0;
            // GitLab's merge box choices, Bitbucket's Close source branch; none from the Actions card or GitHub's box.
            HostedMergeOptions options = gitLab
                ? new HostedMergeOptions(SupportsDeleteSourceBranch ? DeletesSourceBranch(detail) : null)
                : BitbucketMergeOptions(detail);
            HostingKind kind = _session.Hosting.Kind;
            string host = HostingStore.KindName(kind);
            string how = method switch
            {
                HostedMergeMethod.Merge => "with a merge commit",
                HostedMergeMethod.Squash => "squashed into one commit",
                HostedMergeMethod.Rebase => $"rebased onto {@base}",
                HostedMergeMethod.FastForward => "fast-forwarded",
                HostedMergeMethod.SquashFastForward => "squashed into one commit, fast-forward only",
                HostedMergeMethod.RebaseFastForward => $"rebased onto {@base} and fast-forwarded",
                _ => "fast-forwarded if it can be, else with a merge commit",
            };
            var title = new DialogText(
                $"{detail.Layout.Words.Complete ?? method.ButtonTitle} {kind.Reference(new HostedItem.PullRequest(number))}?");
            DialogText message = new DialogText(
                    $"{host} merges {count.ToString(CultureInfo.InvariantCulture)} {(count == 1 ? "commit" : "commits")} of ")
                .Code(head).Text(" into ").Code(@base).Text($", {how}.");
            if (options.DeleteSourceBranch == true)
                message.Text(" It then deletes ").Code(head).Text($" on {host}.");
            message.Text($" Histq cannot undo a merge on {host}.");
#if HISTQ_QA
            // QA (-HistqPrRun stub only, QaMerge): the dialog answered Merge without showing it.
            Action? qaAfterSuccess = _qaAfterSuccess;
            (ConfirmChoice? choice, _) = _qaAcceptsMerge
                ? ((ConfirmChoice?)ConfirmChoice.Primary, false)
                : await ConfirmDialog.ChooseAsync(
                    root, title, message, method.ButtonTitle, secondary: null, cancel: "Cancel", isDestructive: false,
                    asksAlways: false);
#else
            (ConfirmChoice? choice, _) = await ConfirmDialog.ChooseAsync(
                root, title, message, method.ButtonTitle, secondary: null, cancel: "Cancel", isDestructive: false,
                asksAlways: false);
#endif
            if (choice != ConfirmChoice.Primary || _released || _number != number)
                return;
            DispatcherQueue dispatcher = _host.DispatcherQueue;
            RepoTabSession session = _session;
#if HISTQ_QA
            _qaMergeRun =
#else
            _ =
#endif
                _session.PullDetail.Perform(new PullRequestAction.Merge(method, sha, options), number, _session.PageHost,
                () =>
                {
                    // Off the UI thread. A fork's branch is not on this remote.
                    if (sameRepository)
                        dispatcher.TryEnqueue(() => session.PruneMergedBranch(head));
#if HISTQ_QA
                    qaAfterSuccess?.Invoke();
#endif
                });
        }
        catch (Exception error)
        {
            CrashLog.Recovered("PrMergeBox.ConfirmMerge", error);
        }
    }

#if HISTQ_QA
    private bool _qaAcceptsMerge;
    private Action? _qaAfterSuccess;
    private Task? _qaMergeRun;

    /// <summary>QA (<c>-HistqPrRun</c>): latched once GitHub's, GitLab's or Bitbucket's merged box was put in a shown
    /// merge box; the probe resets it before its merge.</summary>
    internal bool QaMergedBoxShown { get; set; }

    /// <summary>QA: the method the merge would use now (its raw value), null before a detail: the merge row's on GitHub's
    /// box, squash or a merge commit by the Squash commits option on GitLab's (as <see cref="ConfirmMerge"/> picks
    /// it).</summary>
    internal string? QaShownMethod => _detail is not { } detail ? null
        : IsGitLabBox(detail) ? (IsSquashing(detail) ? HostedMergeMethod.Squash : HostedMergeMethod.Merge).RawValue
        : ShownMergeMethod(detail, MergeMethods(detail)).RawValue;

    private static bool IsGitLabBox(PullRequestDetail detail) => detail.Layout.MergeBoxes && !detail.Layout.GitHubMergeBox;

    /// <summary>QA (<c>-HistqPrRun stub</c> on a Bitbucket stub, task 14.3): Bitbucket's Close source branch checkbox
    /// set to <paramref name="closes"/> through what its click calls, only while it shows; then whether it shows so. Null
    /// when it does not show (a fork's branch, a closed pull request, no merge area). UI thread.</summary>
    internal bool? QaChooseCloseSource(bool closes)
    {
        if (!GitHubStub.IsBitbucket || _released || _closeSource.Visibility != Visibility.Visible)
            return null;
        _closeSource.IsChecked = closes;
        ChooseCloseSource(closes);
        return _closeSource.Visibility == Visibility.Visible && _closeSource.IsChecked == closes;
    }

    /// <summary>
    /// QA (<c>-HistqPrRun stub</c> only): <paramref name="method"/> picked as the method menu picks it (on GitLab's box,
    /// the Squash commits option ticked for squash and cleared otherwise, as its click sets it), then Merge's click
    /// (<see cref="ConfirmMerge"/>) with its confirmation answered Merge without the dialog; <paramref name="afterSuccess"/>
    /// runs after the merge's own success callback (the prune), off the UI thread. The Perform task the click started,
    /// null when it started none (no detail, not in a window, another action running, or no stub of the box's host:
    /// the GitHub stub flag off, GitLab's box without <c>-HistqHostingStubKind gitlab</c>, or Bitbucket's merge area
    /// without a Bitbucket or Azure DevOps stub kind: nothing confirms a merge on a real host). Bitbucket's Close source
    /// branch goes with the merge as the checkbox shows it. UI thread.
    /// </summary>
    internal Task? QaMerge(HostedMergeMethod method, Action afterSuccess)
    {
        if (!GitHubStub.IsEnabled || _released || _detail is not { } detail)
            return null;
        if (IsGitLabBox(detail))
        {
            if (!GitHubStub.IsGitLab)
                return null;
            ChooseGitLabOption(delete: null, squash: method == HostedMergeMethod.Squash);
        }
        else
        {
            // Bitbucket's merge area (Azure DevOps's too) only on a stub of its host (-HistqHostingStubKind, tasks 14.3
            // and 16.3).
            if (IsBitbucketArea(detail)
                && GitHubStub.Kind is not (HostingKind.BitbucketCloud or HostingKind.BitbucketDataCenter
                    or HostingKind.AzureDevOps))
                return null;
            PickMethod(method, OwnList(detail));
        }

        _qaMergeRun = null;
        _qaAcceptsMerge = true;
        _qaAfterSuccess = afterSuccess;
        try
        {
            // The answer is not awaited: everything up to the Perform runs in this call.
            ConfirmMerge();
        }
        finally
        {
            _qaAcceptsMerge = false;
            _qaAfterSuccess = null;
        }

        return _qaMergeRun;
    }

    private bool _qaAcceptsConfirm;
    private int _qaHostDeleted;

    /// <summary>QA (task 13.5): the merged box's last Delete branch choice that was confirmed ("host" or
    /// "hostAndLocal"); null before one. UI thread.</summary>
    internal string? QaDeleteChoice { get; private set; }

    /// <summary>QA: what the last "and Locally" delete's <c>branch -d</c> did (a
    /// <see cref="RepoTabSession.DeleteBranchOutcome"/> name); null before one. UI thread.</summary>
    internal string? QaLocalDelete { get; private set; }

    /// <summary>QA: the host's delete of the head branch went through (its success callback ran) since the last
    /// <see cref="QaDeleteBranch"/>. Any thread.</summary>
    internal bool QaHostDeleteDone => Volatile.Read(ref _qaHostDeleted) == 1;

    /// <summary>QA: the pull request whose Revert last started waiting; null before one. UI thread.</summary>
    internal int? QaRevertStarted { get; private set; }

    /// <summary>QA: the number of the pull request the last Revert opened; null before one or when it failed. UI
    /// thread.</summary>
    internal int? QaRevertCreated { get; private set; }

    /// <summary>
    /// QA (<c>-HistqPrRun stub</c> on the GitHub stub only, task 13.5): Delete branch's entry ("Delete on GitHub…", or
    /// "… and Locally…" with <paramref name="locally"/>) on the shown merged pull request as its click runs it, its
    /// confirmation answered Delete Branch without the dialog. The flow's task (it ends once the host's delete and its
    /// re-read are in, or the local delete refused it); null when it started none (no merged detail shown on GitHub's
    /// box or not in a window, its head branch not read as there, "and Locally" off as its menu shows it, another
    /// action running, or no GitHub stub: nothing confirms a delete on a real host). It clears the records first. The
    /// prune after it runs <c>git ls-remote</c> against the remote, as the merge's does. UI thread.
    /// </summary>
    internal Task? QaDeleteBranch(bool locally)
    {
        QaDeleteChoice = null;
        QaLocalDelete = null;
        Volatile.Write(ref _qaHostDeleted, 0);
        if (!GitHubStub.IsEnabled || GitHubStub.Kind != HostingKind.GitHub || _released || _host.XamlRoot is null
            || _detail is not { IsMerged: true, HeadBranchExists: true } detail || !detail.Layout.GitHubMergeBox
            || _session.PullDetail.Busy.ContainsKey(_number))
        {
            return null;
        }

        HostedPullRequest pull = detail.Pull;
        if (locally && !DeleteBothEntry(HostingStore.KindName(_session.Hosting.Kind), pull.Head.Ref).Enabled)
            return null;
        _qaAcceptsConfirm = true;
        try
        {
            // Everything up to the first await (the local delete or the host's) runs in this call.
            return DeleteBranchAsync(pull.Number, pull.Head.Ref, locally, pull.IsFromSameRepository);
        }
        finally
        {
            _qaAcceptsConfirm = false;
        }
    }

    /// <summary>
    /// QA (<c>-HistqPrRun stub</c> on the GitHub stub only, task 13.5): Revert's click on the shown merged pull
    /// request, its confirmation answered Revert without the dialog. The flow's task, which ends with the new pull
    /// request's number (opened in panel 2 by then) or null when it failed; null when it started none (no merged detail
    /// shown on GitHub's box or not in a window, Revert not offered, one already waiting, or no GitHub stub). It clears
    /// the records first. UI thread.
    /// </summary>
    internal Task<int?>? QaRevert()
    {
        QaRevertStarted = null;
        QaRevertCreated = null;
        if (!GitHubStub.IsEnabled || GitHubStub.Kind != HostingKind.GitHub || _released || _host.XamlRoot is null
            || _detail is not { IsMerged: true } detail || !detail.Layout.GitHubMergeBox || !CanRevert(detail.Pull)
            || _reverting is not null)
        {
            return null;
        }

        _qaAcceptsConfirm = true;
        try
        {
            return RevertAsync(detail.Pull.Number, detail.Pull.Base.Ref);
        }
        finally
        {
            _qaAcceptsConfirm = false;
        }
    }

#endif
    /// <summary>
    /// One column of GitHub's merge box (PRMergeColumn): its word and chevron, what stands and a thin bar of how far it
    /// got, in its tone (gray without one, no bar without a measure); a click anywhere on it shows or hides its
    /// details, its edge taking the accent color while they show.
    /// </summary>
    private sealed class ColumnView
    {
        private const string ChevronGlyph = "";

        private readonly Border _box;
        private readonly TextBlock _title;
        private readonly FontIcon _chevron;
        private readonly TextBlock _note;
        private readonly Border _fill;
        private readonly ColumnDefinition _done;
        private readonly ColumnDefinition _rest;
        private readonly Button _button;
        private readonly Brush _restFill = PaletteResources.Brush("TabFillBrush");
        private readonly Brush _hoverFill = PaletteResources.Brush("HoverFillBrush");
        private readonly Brush _edge = PaletteResources.Brush("SurfaceBorderBrush");
        private readonly Brush _openEdge = new SolidColorBrush(PrUi.WithAlpha(PaletteResources.Color("BrandAccentColor"), 0.7));
        private readonly Brush _neutral = new SolidColorBrush(PrUi.WithAlpha(Microsoft.UI.Colors.White, 0.6));

        public ColumnView(PrMergeBox owner, PrMergeColumnKind kind)
        {
            _title = new TextBlock { FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            _chevron = new FontIcon
            {
                Glyph = ChevronGlyph,
                FontSize = 10,
                Opacity = 0.6,
                VerticalAlignment = VerticalAlignment.Center,
                RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5),
                RenderTransform = new RotateTransform(),
            };
            AutomationProperties.SetAccessibilityView(_chevron, AccessibilityView.Raw);
            var top = new Grid { ColumnSpacing = 6 };
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            top.Children.Add(_title);
            Grid.SetColumn(_chevron, 1);
            top.Children.Add(_chevron);
            _note = new TextBlock { FontSize = 12, Opacity = 0.6, TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis };

            _done = new ColumnDefinition { Width = new GridLength(0, GridUnitType.Star) };
            _rest = new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) };
            _fill = new Border { CornerRadius = new CornerRadius(2) };
            var bar = new Grid
            {
                Height = 4,
                CornerRadius = new CornerRadius(2),
                Background = PaletteResources.Brush("SurfaceBorderBrush"),
            };
            bar.ColumnDefinitions.Add(_done);
            bar.ColumnDefinitions.Add(_rest);
            bar.Children.Add(_fill);
            AutomationProperties.SetAccessibilityView(bar, AccessibilityView.Raw);

            var stack = new StackPanel { Spacing = 4 };
            stack.Children.Add(top);
            stack.Children.Add(_note);
            stack.Children.Add(bar);
            _box = new Border
            {
                Child = stack,
                Padding = new Thickness(10),
                CornerRadius = new CornerRadius(8),
                Background = _restFill,
                BorderBrush = _edge,
                BorderThickness = new Thickness(1),
            };
            _box.PointerEntered += (_, _) => _box.Background = _hoverFill;
            PointerEventHandler leave = (_, _) => _box.Background = _restFill;
            _box.PointerExited += leave;
            _box.PointerCanceled += leave;
            _box.PointerCaptureLost += leave;

            _button = new Button
            {
                Content = _box,
                Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch,
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
            };
            Brush clear = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            _button.Resources["ButtonBackgroundPointerOver"] = clear;
            _button.Resources["ButtonBackgroundPressed"] = clear;
            _button.Resources["ButtonBorderBrushPointerOver"] = clear;
            _button.Resources["ButtonBorderBrushPressed"] = clear;
            _button.Click += (_, _) => owner.Toggle(kind);
        }

        public FrameworkElement Element => _button;

        public void Update(ColumnValue value, bool isOpen)
        {
            _title.Text = value.Title;
            _note.Text = value.Note;
            ((RotateTransform)_chevron.RenderTransform).Angle = isOpen ? 90 : 0;
            _box.BorderBrush = isOpen ? _openEdge : _edge;
            double fraction = Math.Clamp(value.Fraction ?? 0, 0, 1);
            _fill.Visibility = value.Fraction is null ? Visibility.Collapsed : Visibility.Visible;
            _fill.Background = value.Tone ?? _neutral;
            _done.Width = new GridLength(fraction, GridUnitType.Star);
            _rest.Width = new GridLength(1 - fraction, GridUnitType.Star);
            ToolTipService.SetToolTip(_button, isOpen ? "Hide the details" : "Show the details");
            AutomationProperties.SetName(_button, $"{value.Title}, {value.Note}");
            AutomationProperties.SetItemStatus(_button, isOpen ? "expanded" : "collapsed");
        }
    }
}

/// <summary>
/// Bitbucket's Approve and Request changes in the header (PRHeaderReviewButtons, shown where
/// <see cref="PrPageLayout.ReviewButtonsInHeader"/> and the pull request is open): Approve, or "Approved" (a click
/// revokes it) once the viewer approved; Request changes, or "Changes requested" once they did (Data Center's
/// "Requested changes"). A click acts at once; both are off while an action runs on the pull request. UI thread.
/// </summary>
internal sealed class PrHeaderReviewButtons
{
    private const string ApproveGlyph = "";
    private const string ApprovedGlyph = "";
    private const string RequestGlyph = "";

    private readonly RepoTabSession _session;
    private readonly StackPanel _panel;
    private readonly Button _approve;
    private readonly FontIcon _approveIcon;
    private readonly ProgressRing _approveSpinner;
    private readonly TextBlock _approveText;
    private readonly Button _request;
    private readonly FontIcon _requestIcon;
    private readonly ProgressRing _requestSpinner;
    private readonly TextBlock _requestText;

    private int _number;
    private bool _approved;

    public PrHeaderReviewButtons(RepoTabSession session)
    {
        _session = session;
        (_approve, _approveIcon, _approveSpinner, _approveText) = MakeButton(ApproveGlyph);
        _approve.Click += (_, _) => Act(_approved ? new PullRequestAction.Unapprove()
            : new PullRequestAction.Review(HostedReviewEvent.Approve, ""));
        (_request, _requestIcon, _requestSpinner, _requestText) = MakeButton(RequestGlyph);
        _request.Click += (_, _) => Act(new PullRequestAction.Review(HostedReviewEvent.RequestChanges, ""));
        _panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
        };
        _panel.Children.Add(_approve);
        _panel.Children.Add(_request);
    }

    public FrameworkElement Element => _panel;

    /// <summary>Shows the buttons for <paramref name="detail"/> when <paramref name="shown"/>, hides them
    /// otherwise.</summary>
    public void Update(PullRequestDetail detail, bool shown)
    {
        _panel.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        if (!shown)
            return;
        _number = detail.Pull.Number;
        PullRequestAction? busy = _session.PullDetail.Busy.GetValueOrDefault(_number);
        string? viewerState = detail.Viewer is { } viewer
            ? detail.Reviewers.FirstOrDefault(reviewer => reviewer.UserID == viewer.Id)?.State
            : null;
        _approved = detail.ViewerApproved || viewerState == "APPROVED";
        bool requested = viewerState == "CHANGES_REQUESTED";

        bool approving = busy is PullRequestAction.Unapprove
            or PullRequestAction.Review { Event: HostedReviewEvent.Approve, Body: "" };
        Show(_approveIcon, _approveSpinner, approving);
        _approveIcon.Glyph = _approved ? ApprovedGlyph : ApproveGlyph;
        SetTone(_approveIcon, _approved ? PaletteResources.Brush("DiffAddedSignBrush") : null);
        _approveText.Text = _approved ? "Approved" : "Approve";
        _approve.IsEnabled = busy is null;
        ToolTipService.SetToolTip(_approve, _approved ? "Revoke your approval" : "Approve this pull request");
        AutomationProperties.SetName(_approve, _approveText.Text);

        bool requesting = busy is PullRequestAction.Review { Event: HostedReviewEvent.RequestChanges, Body: "" };
        Show(_requestIcon, _requestSpinner, requesting);
        SetTone(_requestIcon, requested ? new SolidColorBrush(PaletteResources.Color("ConflictToneColor")) : null);
        PrPageWords words = detail.Layout.Words;
        _requestText.Text = !requested ? words.RequestChanges ?? "Request changes"
            : words.ChangesRequested
              ?? (_session.Hosting.Kind == HostingKind.BitbucketDataCenter ? "Requested changes" : "Changes requested");
        _request.IsEnabled = busy is null && !requested;
        ToolTipService.SetToolTip(_request, requested ? "You requested changes" : "Ask for changes before this is merged");
        AutomationProperties.SetName(_request, _requestText.Text);
    }

    /// <summary>A click: the action runs at once (its spinner, both buttons off), the write off the UI thread.</summary>
    private void Act(PullRequestAction action)
    {
        if (_number == 0)
            return;
        _ = _session.PullDetail.Perform(action, _number, _session.PageHost);
    }

    private static (Button Button, FontIcon Icon, ProgressRing Spinner, TextBlock Text) MakeButton(string glyph)
    {
        var icon = new FontIcon { Glyph = glyph, FontSize = 12, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
        ProgressRing spinner = PrUi.Spinner();
        var leading = new Grid();
        leading.Children.Add(icon);
        leading.Children.Add(spinner);
        var text = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        content.Children.Add(leading);
        content.Children.Add(text);
        Button button = PrUi.TextButton("");
        button.Content = content;
        return (button, icon, spinner, text);
    }

    /// <summary>The spinner in the icon's place while its action runs.</summary>
    private static void Show(FontIcon icon, ProgressRing spinner, bool running)
    {
        icon.Visibility = running ? Visibility.Collapsed : Visibility.Visible;
        PrUi.SetSpinner(spinner, running);
    }

    private static void SetTone(FontIcon icon, Brush? tone)
    {
        if (tone is null)
        {
            icon.ClearValue(IconElement.ForegroundProperty);
            icon.Opacity = 0.6;
        }
        else
        {
            icon.Foreground = tone;
            icon.Opacity = 1;
        }
    }
}

/// <summary>
/// GitLab's approval box (PRApprovalBoxCard, <see cref="PrPageLayout.MergeBoxes"/>), under the award bar: Approve or
/// Revoke approval (the review and unapprove actions), whether approval is optional or how many approvals are required,
/// who approved, and Assign reviewers (a menu of the users the merge request may be assigned to, RequestReviewers). One
/// row when it fits, the menu under the rest otherwise (ViewThatFits). Each click shows its action running at once and
/// writes off the UI thread (<see cref="PullRequestPage.Perform(PullRequestAction, int, IPrPageHost, Action?)"/>);
/// rebuilt only when the detail or the running action changed. Every host string (logins, names) is sanitized. UI
/// thread.
/// </summary>
internal sealed class PrApprovalBox
{
    private const string ApprovalGlyph = "\uEA18";

    private readonly RepoTabSession _session;
    private readonly Border _card;
    private readonly Grid _grid;
    private FrameworkElement? _leading;
    private FrameworkElement? _menu;
    private (PullRequestDetail Detail, PullRequestAction? Busy)? _shownOf;
    private bool _stacked;

    public PrApprovalBox(RepoTabSession session)
    {
        _session = session;
        _grid = new Grid { ColumnSpacing = 10, RowSpacing = 8, Padding = new Thickness(4, 0, 0, 0) };
        _grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _grid.SizeChanged += (_, e) => Arrange(e.NewSize.Width);
        _card = PrUi.Card(_grid, new Thickness(8));
        _card.Visibility = Visibility.Collapsed;
        AutomationProperties.SetName(_card, "Approvals");
    }

    public FrameworkElement Element => _card;

    /// <summary>Shows the box of <paramref name="detail"/> (merge request <paramref name="number"/>) on GitLab's layout;
    /// hidden on every other.</summary>
    public void Show(PullRequestDetail detail, int number)
    {
        _card.Visibility = detail.Layout.MergeBoxes ? Visibility.Visible : Visibility.Collapsed;
        if (!detail.Layout.MergeBoxes)
            return;
        PullRequestAction? busy = _session.PullDetail.Busy.GetValueOrDefault(number);
        if (_shownOf is { } shown && ReferenceEquals(shown.Detail, detail) && Equals(shown.Busy, busy))
            return;
        _shownOf = (detail, busy);
        _grid.Children.Clear();
        _leading = Leading(detail, number, busy);
        _grid.Children.Add(_leading);
        _menu = AssignMenu(detail, number, busy);
        if (_menu is not null)
            _grid.Children.Add(_menu);
        Arrange(_grid.ActualWidth, force: true);
    }

    /// <summary>The menu at the row's end while both fit at their own widths, else under the rest.</summary>
    private void Arrange(double width, bool force = false)
    {
        if (_leading is null)
            return;
        double needed = 0;
        if (_menu is not null)
        {
            _leading.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            _menu.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            needed = _leading.DesiredSize.Width + _grid.ColumnSpacing + _menu.DesiredSize.Width + _grid.Padding.Left;
        }

        bool stacked = _menu is not null && width > 0 && needed > width;
        if (stacked == _stacked && !force)
            return;
        _stacked = stacked;
        Grid.SetColumnSpan(_leading, stacked || _menu is null ? 2 : 1);
        if (_menu is null)
            return;
        Grid.SetRow(_menu, stacked ? 1 : 0);
        Grid.SetColumn(_menu, stacked ? 0 : 1);
        _menu.HorizontalAlignment = stacked ? HorizontalAlignment.Left : HorizontalAlignment.Right;
    }

    /// <summary>The icon, Approve or Revoke approval, the requirement and "Approved by" with the approvers.</summary>
    private FrameworkElement Leading(PullRequestDetail detail, int number, PullRequestAction? busy)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        var icon = new FontIcon { Glyph = ApprovalGlyph, FontSize = 14, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
        row.Children.Add(icon);
        if (ApproveButton(detail, number, busy) is { } approve)
            row.Children.Add(approve);
        if (Requirement(detail) is { } requirement)
        {
            row.Children.Add(new TextBlock
            {
                Text = requirement.Title,
                Opacity = 0.6,
                VerticalAlignment = VerticalAlignment.Center,
            });
            if (requirement.Count is { } count)
                row.Children.Add(new TextBlock { Text = count, FontSize = 12, Opacity = 0.45, VerticalAlignment = VerticalAlignment.Center });
        }

        if (ApprovedBy(detail, HostAvatars.Of(_session.Hosting)) is { } approvedBy)
            row.Children.Add(approvedBy);
        return row;
    }

    /// <summary>Revoke approval once the token's user approved (where the provider can revoke), else Approve where
    /// GitLab says the user may approve; on an open merge request only.</summary>
    private Button? ApproveButton(PullRequestDetail detail, int number, PullRequestAction? busy)
    {
        HostingStore store = _session.Hosting;
        bool approved = detail.Approvals?.ViewerHasApproved ?? detail.ViewerApproved;
        if (detail.IsOpen && approved && store.Offers(HostingCapabilities.Unapprove))
        {
            ProgressRing spinner = PrUi.Spinner();
            Button revoke = PrUi.TextButton("Revoke approval", spinner: spinner);
            PrUi.SetSpinner(spinner, busy is PullRequestAction.Unapprove);
            revoke.IsEnabled = busy is null;
            ToolTipService.SetToolTip(revoke, "Revoke your approval");
            revoke.Click += (_, _) => Act(new PullRequestAction.Unapprove(), number);
            return revoke;
        }

        if (detail.IsOpen && !approved && detail.Approvals?.ViewerCanApprove != false)
        {
            ProgressRing spinner = PrUi.Spinner();
            Button approve = PrUi.TextButton("Approve", prominent: true, spinner: spinner);
            PrUi.SetSpinner(spinner, busy is PullRequestAction.Review { Event: var chosen } && chosen == HostedReviewEvent.Approve);
            approve.IsEnabled = busy is null;
            ToolTipService.SetToolTip(approve, "Approve this merge request");
            approve.Click += (_, _) => Act(new PullRequestAction.Review(HostedReviewEvent.Approve, ""), number);
            return approve;
        }

        return null;
    }

    /// <summary>"Approval is optional", or "Requires N approvals from eligible users." with "k of M approvals"
    /// ("Approved" once none is left); null when the approvals did not load.</summary>
    private static (string Title, string? Count)? Requirement(PullRequestDetail detail)
    {
        if (detail.Approvals is not { } approvals)
            return null;
        if (approvals.IsOptional)
            return ("Approval is optional", null);
        int required = approvals.Required ?? 0;
        int left = Math.Min(Math.Max(approvals.Left ?? required, 0), required);
        string count = $"{(required - left).ToString(CultureInfo.InvariantCulture)} of {required.ToString(CultureInfo.InvariantCulture)} approvals";
        return left > 0
            ? ($"Requires {left.ToString(CultureInfo.InvariantCulture)} {(left == 1 ? "approval" : "approvals")} from eligible users.", count)
            : ("Approved", count);
    }

    /// <summary>"Approved by" and the approvers' avatars (GitLab's approved_by, else the reviewers who approved), each
    /// loaded as <paramref name="avatars"/> says; null without any.</summary>
    private static FrameworkElement? ApprovedBy(PullRequestDetail detail, HostAvatars avatars)
    {
        List<HostedUser> users = detail.Approvals is { } approvals
            ? [.. approvals.ApprovedBy]
            : [.. detail.Reviewers.Where(reviewer => reviewer.State == "APPROVED").Select(PrSideCards.Account)];
        if (users.Count == 0)
            return null;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(new TextBlock { Text = "Approved by", Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center });
        foreach (HostedUser user in users.DistinctBy(user => user.Login, StringComparer.Ordinal))
            row.Children.Add(PrUi.Avatar(user.Login, 18, avatars, user));
        AutomationProperties.SetName(row, "Approved by " + string.Join(", ", users.Select(user => DisplayText.Sanitize(user.Login))));
        return row;
    }

    /// <summary>Assign reviewers: the users the merge request may be assigned to who are not asked yet, each asked with
    /// one click; on an open merge request where the provider takes review requests and the users loaded.</summary>
    private FrameworkElement? AssignMenu(PullRequestDetail detail, int number, PullRequestAction? busy)
    {
        if (!detail.IsOpen || !_session.Hosting.Offers(HostingCapabilities.ReviewRequests) || detail.ReviewerCandidates.Count == 0)
            return null;
        var asked = new HashSet<string>((detail.Pull.RequestedReviewers ?? []).Select(user => user.Login), StringComparer.Ordinal);
        List<HostedUser> candidates = [.. detail.ReviewerCandidates.Where(user => !asked.Contains(user.Login))];
        var menu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
        foreach (HostedUser user in candidates)
        {
            string login = DisplayText.Sanitize(user.Login);
            var item = new MenuFlyoutItem { Text = user.Name is { } name ? $"{DisplayText.Sanitize(name)} (@{login})" : login };
            HostedUser chosen = user;
            item.Click += (_, _) => Act(new PullRequestAction.RequestReviewers([chosen]), number);
            menu.Items.Add(item);
        }

        ProgressRing spinner = PrUi.Spinner();
        PrUi.SetSpinner(spinner, busy is PullRequestAction.RequestReviewers);
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        content.Children.Add(spinner);
        content.Children.Add(new TextBlock { Text = "Assign reviewers", FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
        var button = new DropDownButton
        {
            Content = content,
            Flyout = menu,
            Height = 24,
            MinHeight = 0,
            Padding = new Thickness(12, 0, 8, 0),
            CornerRadius = new CornerRadius(12),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            IsEnabled = busy is null && candidates.Count > 0,
        };
        AutomationProperties.SetName(button, "Assign reviewers");
        ToolTipService.SetToolTip(button, candidates.Count == 0 ? "Everyone who can review is asked already" : "Ask someone to review");
        return button;
    }

    private void Act(PullRequestAction action, int number)
    {
        if (_session.PullDetail.Running is null)
            _ = _session.PullDetail.Perform(action, number, _session.PageHost);
    }
}
