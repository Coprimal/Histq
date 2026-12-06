// The open issue of a repo tab, without its views: its load (the issue, its comments and the parts the layout reads
// beside them, in one go), the last 8 details kept for a revisit, the actions (a comment, close or reopen, a general
// thread's reply or resolve, an edit or delete of an own comment, a reaction, a hide, the issue's own reaction, the
// sidebar's add-only edits) and the page's own state (the comment box, the general threads the user expanded, the open
// editors). The row click calls Load in its own frame (State is Loading, or a kept detail, when it returns); a newer
// Load or Close drops an older load's answer.
//
// Ported from IssueDetailView.swift at 76522de (IssueDetail 14-48, IssueAction 50-111, IssueDetailModel 116-607 and its
// PRGeneralThreadModel conformance 609-636) and PRTimelineView.swift at 76522de (PRGeneralThreadModel 768-830). How the
// Swift model maps:
// - As PullRequestPage: no UI thread here. The state is read and written under one lock, every request runs off the
//   caller's thread (Load and Perform return at once, with a task that ends once the answer, or the write and its
//   reload, are in; neither faults), and Changed is raised on whatever thread made the change, outside the lock. A
//   setter the views call raises nothing (the view that set it shows it); the model's own changes do.
// - The tab's HostingStore is reached through IPrPageHost (the client and repository, a lists refresh, the action
//   notice), as for the pull request. The clock, the Activity's sort setting and the footer's running operation are
//   injected.
// - IPrGeneralThreadModel is the Swift PRGeneralThreadModel: what the Conversation page's native views (the App's
//   PrTimelineSlots) read and call on either page. PullRequestPage takes it on below without a change of its own.
// - The Mac's fast page patch for a reaction (`PRTimeline.patched(timeline, general)`) is not in Core (phase 7.4): an
//   optimistic page is always built off the caller's thread, before the write, as the Mac does when that patch has
//   nothing.
// - Left to the App: the DEBUG launch actions (`-HistqIssueAction`), the timing log (`UITiming`) and every view.
using System.Collections.Immutable;

namespace Histq.Core;

/// <summary>
/// What the Conversation page's native views read and call on the page model that shows it, a pull request's or an
/// issue's (the Swift <c>PRGeneralThreadModel</c>): the general threads' reply boxes and folds, the open editors, the
/// hidden comments shown, the box a quote filled, and the comment actions. Read and set on the UI thread; a setter
/// raises nothing.
/// </summary>
public interface IPrGeneralThreadModel
{
    /// <summary>Each general thread's reply box, by its root comment id.</summary>
    ImmutableDictionary<long, string> GeneralReplyDrafts { get; set; }

    /// <summary>The general threads the user expanded (true) or collapsed (false) against their default, by root
    /// comment id.</summary>
    ImmutableDictionary<long, bool> GeneralExpanded { get; set; }

    /// <summary>The comments shown with their in-place editor, by <see cref="PrCommentTarget.Key"/>.</summary>
    ImmutableHashSet<string> EditingComments { get; set; }

    /// <summary>Each open editor's text, by <see cref="PrCommentTarget.Key"/>.</summary>
    ImmutableDictionary<string, string> CommentEditDrafts { get; set; }

    /// <summary>The comments hidden on the host whose text the user showed here, by
    /// <see cref="PrCommentTarget.Key"/>.</summary>
    ImmutableHashSet<string> RevealedComments { get; set; }

    /// <summary>The box a Quote reply filled (<see cref="PrQuoteTarget.FocusKey"/>), until it takes the focus.</summary>
    string? QuoteFocus { get; set; }

    /// <summary>Whether an action (any) runs on item <paramref name="number"/>.</summary>
    bool IsBusy(int number);

    /// <summary>The general thread action running on item <paramref name="number"/>, if the running one is
    /// one.</summary>
    PrGeneralAction? RunningGeneral(int number);

    /// <summary>Runs <paramref name="action"/> on item <paramref name="number"/>, shown at once; the task ends once the
    /// write and its reload are in (never faulting).</summary>
    Task Perform(PrGeneralAction action, int number, IPrPageHost host);

    /// <summary>Quote reply on <paramref name="target"/>: its text quoted into its box, which opens and takes the
    /// focus; the box's new text, or null when it has none here.</summary>
    string? Quote(PrCommentTarget target);

    /// <summary>Edit in a comment's menu: its editor opens in place of its body, holding its raw markdown.</summary>
    void BeginEdit(PrCommentTarget target);

    /// <summary>Cancel in the editor: it closes, its text goes.</summary>
    void EndEdit(string key);

    /// <summary>Apply suggestion in a review comment's menu: the pull request's; nothing on an issue.</summary>
    Task ApplySuggestion(PrCommentTarget target, int number, IPrPageHost host);
}

/// <summary>The pull request page is the Conversation views' model too (its members are in its own files).</summary>
public sealed partial class PullRequestPage : IPrGeneralThreadModel;

/// <summary>Everything the issue detail shows, read in one load.</summary>
public sealed record IssueDetail
{
    /// <summary>The load it came from: a new one measures the page again, even when its HTML did not change.</summary>
    public required int LoadID { get; init; }

    /// <summary>The load's "now": every date of this load and its rebuilds is relative to it.</summary>
    public required DateTimeOffset Now { get; init; }

    /// <summary>The account kind's page layout (<see cref="PrPageLayout.For"/>).</summary>
    public required PrPageLayout Layout { get; init; }

    /// <summary>As loaded, or with the award bar's optimistic reaction (<c>Issue.Reactions</c>).</summary>
    public required HostedIssue Issue { get; init; }

    public int CommentCount { get; init; }

    /// <summary>The body, then the comments by date (<see cref="PrTimeline.Page"/>). Rebuilt with
    /// <see cref="Comments"/> by a general thread action or a comment, before its write (optimistic).</summary>
    public PrTimelineHtml Timeline { get; init; } = PrTimelineHtml.Empty;

    /// <summary>The page's comments, as loaded (or as an optimistic action patched them).</summary>
    public required IReadOnlyList<HostedComment> Comments { get; init; }

    /// <summary>The token's user, where the host has general replies or the description's Edit (the author of an
    /// optimistic reply or comment); null when unknown.</summary>
    public HostedUser? Viewer { get; init; }

    /// <summary>The award bar's kinds (<see cref="PrPageLayout.ReactionBar"/>, or the description's row), with
    /// <c>Issue.Reactions</c> the issue's own reactions; empty (no bar) otherwise or when their read failed.</summary>
    public IReadOnlyList<string> ReactionKinds { get; init; } = [];

    /// <summary>The Activity's history entries (<see cref="PrPageLayout.IssueActivity"/>, or GitHub's timeline events):
    /// null without them, or when their read failed (the page then shows the comments alone).</summary>
    public IReadOnlyList<HostedTimelineEvent>? Events { get; init; }

    /// <summary>The sidebar's Edit menus (<see cref="PrPageLayout.Sidebar"/>): who may be assigned and the project's
    /// labels; empty otherwise or when their read failed (no menu).</summary>
    public IReadOnlyList<HostedUser> Candidates { get; init; } = [];

    public IReadOnlyList<HostedLabel> LabelChoices { get; init; } = [];

    /// <summary>The commenters' member roles by user id: null without badges.</summary>
    public IReadOnlyDictionary<long, string>? MemberRoles { get; init; }

    /// <summary>The pinned comment, type, fields, projects and relationships (<see cref="PrPageLayout.GitHubSidebar"/>,
    /// the provider's <c>IssueExtrasAsync</c>); null otherwise or when their read failed.</summary>
    public HostedIssueExtras? Extras { get; init; }

    public bool IsOpen => Issue.State == "open";
}

/// <summary>An action of the issue detail.</summary>
public abstract record IssueAction
{
    private IssueAction()
    {
    }

    public sealed record Comment(string Body) : IssueAction;

    public sealed record SetOpen(bool Open) : IssueAction;

    /// <summary>A reply to or a resolve of a general thread, an edit or delete of an own comment, a reaction or a hide,
    /// shown before the host answers (optimistic).</summary>
    public sealed record General(PrGeneralAction Action) : IssueAction;

    /// <summary>The viewer's reaction <paramref name="Kind"/> added to (<paramref name="Add"/>) or removed from the
    /// issue itself, from the award bar, shown before the host answers.</summary>
    public sealed record ItemReaction(string Kind, bool Add) : IssueAction;

    /// <summary>Assigns <paramref name="Users"/> (the sidebar's Edit menus, "assign yourself"); adds only.</summary>
    public sealed record AddAssignees(IReadOnlyList<HostedUser> Users) : IssueAction;

    /// <summary>Adds the labels named; adds only.</summary>
    public sealed record AddLabels(IReadOnlyList<string> Names) : IssueAction;

    public string ProgressTitle => this switch
    {
        Comment => "Commenting…",
        SetOpen open => open.Open ? "Reopening…" : "Closing…",
        General general => general.Action.ProgressTitle,
        ItemReaction reaction => reaction.Add ? "Adding the reaction…" : "Removing the reaction…",
        AddAssignees => "Assigning…",
        _ => "Adding the label…",
    };

    public string FailureTitle => this switch
    {
        Comment => "The comment was not posted",
        SetOpen open => open.Open ? "Reopen failed" : "Close failed",
        General general => general.Action.FailureTitle,
        ItemReaction reaction => reaction.Add ? "The reaction was not added" : "The reaction was not removed",
        AddAssignees => "The assignee was not added",
        _ => "The label was not added",
    };

    /// <summary>The failure's title when another issue shows by the time it returns: it names
    /// <paramref name="number"/>.</summary>
    public string FailureTitleOf(int number)
    {
        var reference = "#" + number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return this switch
        {
            Comment => $"The comment on {reference} was not posted",
            SetOpen open => open.Open ? $"Reopen of {reference} failed" : $"Close of {reference} failed",
            General general => general.Action.FailureTitleOf(reference),
            ItemReaction reaction => reaction.Add
                ? $"The reaction on {reference} was not added"
                : $"The reaction on {reference} was not removed",
            AddAssignees => $"The assignee of {reference} was not added",
            _ => $"The label of {reference} was not added",
        };
    }

    /// <summary>The timing log's word (<c>content issue 2 action comment ok</c>).</summary>
    public string TimingName => this switch
    {
        Comment => "comment",
        SetOpen open => open.Open ? "reopen" : "close",
        General general => general.Action.TimingName,
        ItemReaction => "issue-react",
        AddAssignees => "assign",
        _ => "add-label",
    };
}

/// <summary>
/// The open issue of a repo tab: its load, the comment box, the general threads' state and the running actions.
/// </summary>
public sealed class IssuePage : IPrGeneralThreadModel
{
    /// <summary>How many loaded details are kept for a revisit.</summary>
    public const int KeptDetails = 8;

    private readonly object _lock = new();
    private readonly Func<DateTimeOffset> _now;
    private readonly Func<bool> _readNewestFirst;
    private readonly Action<bool> _saveNewestFirst;
    private readonly Func<string, Action> _beginOperation;

    private bool _dirty;
    private int? _number;
    private Loadable<IssueDetail> _state = Loadable<IssueDetail>.Idle;
    private string _draft = "";
    private ImmutableDictionary<int, IssueAction> _busy = ImmutableDictionary<int, IssueAction>.Empty;
    private string? _actionError;
    private ImmutableDictionary<long, string> _generalReplyDrafts = ImmutableDictionary<long, string>.Empty;
    private ImmutableDictionary<long, bool> _generalExpanded = ImmutableDictionary<long, bool>.Empty;
    private ImmutableHashSet<string> _editingComments = ImmutableHashSet<string>.Empty;
    private ImmutableDictionary<string, string> _commentEditDrafts = ImmutableDictionary<string, string>.Empty;
    private ImmutableHashSet<string> _revealedComments = ImmutableHashSet<string>.Empty;
    private string? _quoteFocus;
    private PrActivityView _activityView = new();
    private bool _reloading;
    private string? _dateFormat;

    private CancellationTokenSource? _loadCts;
    private int _generation;
    private HostedRepository? _repository;
    private readonly List<(HostedRepository Repository, IssueDetail Detail)> _cache = [];
    private long _optimisticID = PrPlaceholderID.Base;

    /// <summary>
    /// A page model. <paramref name="now"/> is a load's "now" (<see cref="PrPageDates.LoadNow"/> by default) and an
    /// optimistic comment's date; <paramref name="readNewestFirst"/> and <paramref name="saveNewestFirst"/> the app's
    /// Activity sort (<see cref="PrActivityView.NewestFirstKey"/>); <paramref name="beginOperation"/> shows an action in
    /// the tab's footer until the returned action is called.
    /// </summary>
    public IssuePage(
        Func<DateTimeOffset>? now = null, Func<bool>? readNewestFirst = null, Action<bool>? saveNewestFirst = null,
        Func<string, Action>? beginOperation = null)
    {
        _now = now ?? PrPageDates.LoadNow;
        _readNewestFirst = readNewestFirst ?? (() => false);
        _saveNewestFirst = saveNewestFirst ?? (_ => { });
        _beginOperation = beginOperation ?? (_ => () => { });
    }

    /// <summary>Raised after the model changed its state, on the thread that changed it (often a thread-pool thread):
    /// read the properties again (on the UI thread).</summary>
    public event Action? Changed;

    // State

    /// <summary>The issue shown (loading or loaded); null before the first load.</summary>
    public int? Number => Read(ref _number);

    public Loadable<IssueDetail> State => Read(ref _state);

    /// <summary>The comment box's text: cleared when a comment is sent, put back when its write fails.</summary>
    public string Draft { get => Read(ref _draft); set => Write(ref _draft, value ?? ""); }

    /// <summary>The actions running, by issue: one at a time for each. An action belongs to the issue it started on,
    /// not to the detail, which may show another one by the time it returns.</summary>
    public ImmutableDictionary<int, IssueAction> Busy => Read(ref _busy);

    /// <summary>The last action's failure (or a failed reload after it), above the cards until dismissed or the next
    /// action.</summary>
    public string? ActionError { get => Read(ref _actionError); set => Write(ref _actionError, value); }

    public ImmutableDictionary<long, string> GeneralReplyDrafts
    {
        get => Read(ref _generalReplyDrafts);
        set => Write(ref _generalReplyDrafts, value);
    }

    public ImmutableDictionary<long, bool> GeneralExpanded
    {
        get => Read(ref _generalExpanded);
        set => Write(ref _generalExpanded, value);
    }

    public ImmutableHashSet<string> EditingComments
    {
        get => Read(ref _editingComments);
        set => Write(ref _editingComments, value);
    }

    public ImmutableDictionary<string, string> CommentEditDrafts
    {
        get => Read(ref _commentEditDrafts);
        set => Write(ref _commentEditDrafts, value);
    }

    public ImmutableHashSet<string> RevealedComments
    {
        get => Read(ref _revealedComments);
        set => Write(ref _revealedComments, value);
    }

    public string? QuoteFocus { get => Read(ref _quoteFocus); set => Write(ref _quoteFocus, value); }

    /// <summary>The Activity's filter and sort (<see cref="PrPageLayout.IssueActivity"/>): the filter is the issue's,
    /// the sort the app's. Changed through <see cref="SetActivity"/>.</summary>
    public PrActivityView ActivityView => Read(ref _activityView);

    /// <summary>A reload asked from the header's button (<see cref="Reload"/>) is running: its icon spins until the
    /// detail is in.</summary>
    public bool Reloading => Read(ref _reloading);

    /// <summary>The dateFormat preference (a Unicode pattern; null: its 24 h default) of the page's absolute dates,
    /// read by each page build.</summary>
    public string? DateFormat { get => Read(ref _dateFormat); set => Write(ref _dateFormat, value); }

    /// <summary>The shown issue's running action.</summary>
    public IssueAction? Running
    {
        get
        {
            lock (_lock)
                return _number is { } number ? _busy.GetValueOrDefault(number) : null;
        }
    }

    // Loading

    /// <summary>The header's reload: the shown detail loaded again from the host, kept on screen (with its drafts and
    /// open editors) until the new one is in; a failure shows above the cards.</summary>
    public Task Reload(IPrPageHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        int number;
        lock (_lock)
        {
            if (_number is not { } shown || _state.Value is null)
                return Task.CompletedTask;
            number = shown;
            // The kept detail is what the user asked to replace: the new one is kept once in.
            _cache.RemoveAll(entry => entry.Detail.Issue.Number == number);
        }

        return StartLoad(number, host, quiet: true, reloads: true);
    }

    /// <summary>Loads issue <paramref name="number"/>; <paramref name="quiet"/> keeps the shown detail until the new one
    /// is in (after an action). The task ends once its answer (or failure) is in the state, or it was dropped; it never
    /// faults.</summary>
    public Task Load(int number, IPrPageHost host, bool quiet = false) => StartLoad(number, host, quiet, reloads: false);

    /// <summary>The detail closed (Esc, another selection): an answer still on its way is dropped.</summary>
    public void Close()
    {
        CancellationTokenSource? dropped;
        lock (_lock)
        {
            dropped = _loadCts;
            _loadCts = null;
            _generation++;
            SetState(Loadable<IssueDetail>.Idle);
        }

        dropped?.Cancel();
        RaiseIfChanged();
    }

    /// <summary>The Activity's filter or sort changed (<paramref name="view"/>): it shows at once in its controls, the
    /// page is rebuilt off the caller's thread and put in while the detail is still the same load with the same
    /// comments. The sort is kept for the app.</summary>
    public void SetActivity(PrActivityView view, IPrPageHost host)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(host);
        bool sorted;
        IssueDetail? shown;
        int? number;
        string? dateFormat;
        lock (_lock)
        {
            if (view == _activityView)
                return;
            sorted = view.NewestFirst != _activityView.NewestFirst;
            _activityView = view;
            _dirty = true;
            number = _number;
            shown = _state.State == LoadableState.Loaded ? _state.Value : null;
            dateFormat = _dateFormat;
        }

        if (sorted)
            _saveNewestFirst(view.NewestFirst);
        RaiseIfChanged();
        if (number is not { } shownNumber || shown is null || shown.Layout.IssueActivity is null
            || host.Api is not { } api)
        {
            return;
        }

        var general = PrGeneralOptions.For(api.Client, GeneralExpanded);
        _ = Task.Run(() =>
        {
            PrTimelineHtml page;
            try
            {
                page = Page(shown, shown.Issue, shown.Comments, general, view, dateFormat);
            }
            catch (Exception error)
            {
                // The shown page stays; the controls already show the new filter or sort.
                System.Diagnostics.Trace.WriteLine($"Histq: the issue's Activity page was not built: {error.GetType().Name}");
                return;
            }

            lock (_lock)
            {
                if (_activityView != view || _number != shownNumber || _state.State != LoadableState.Loaded
                    || _state.Value!.LoadID != shown.LoadID || !ReferenceEquals(_state.Value.Comments, shown.Comments))
                {
                    return;
                }

                SetState(Loadable<IssueDetail>.Loaded(_state.Value with { Timeline = page }));
            }

            RaiseIfChanged();
        });
    }

    private Task StartLoad(int number, IPrPageHost host, bool quiet, bool reloads)
    {
        ArgumentNullException.ThrowIfNull(host);
        // Read before the lock: the host has its own.
        var api = host.Api;
        var newestFirst = _readNewestFirst();
        LoadContext? context = null;
        CancellationTokenSource? dropped;
        lock (_lock)
        {
            dropped = _loadCts;
            _loadCts = null;
            _generation++;
            // The header's icon spins from the click (a quiet load changes nothing else it shows).
            var reloading = reloads && api is not null;
            _dirty |= reloading != _reloading;
            _reloading = reloading;
            if (number != _number)
                ResetForAnother();
            _number = number;
            _repository = api?.Repository;
            if (!quiet || _state.Value is null)
            {
                // An issue loaded before in this session shows at once, until this load replaces it.
                var kept = _cache.LastOrDefault(entry => entry.Repository == _repository && entry.Detail.Issue.Number == number);
                SetState(kept.Detail is { } detail ? Loadable<IssueDetail>.Loaded(detail) : Loadable<IssueDetail>.Loading);
            }

            if (api is null)
            {
                SetState(Loadable<IssueDetail>.Failed(
                    "No account is connected for this tab: connect one in Settings › Integrations."));
            }
            else
            {
                // The sort is the app's: another tab may have changed it since.
                _activityView = _activityView with { NewestFirst = newestFirst };
                _loadCts = new CancellationTokenSource();
                context = new LoadContext(
                    number, api, _generation, _loadCts.Token, _now(), quiet,
                    PrGeneralOptions.For(api.Client, _generalExpanded), _activityView, _dateFormat);
            }
        }

        // Outside the lock: a cancellation runs the HTTP layer's callbacks.
        dropped?.Cancel();
        RaiseIfChanged();
        return context is null ? Task.CompletedTask : Task.Run(() => RunLoadAsync(context));
    }

    private async Task RunLoadAsync(LoadContext c)
    {
        var kind = c.Api.Client.Kind;
        IssueDetail? detail;
        Exception? error;
        try
        {
            (detail, error) = await FetchAsync(
                c.Api.Client, c.Api.Repository, c.Number, c.Generation, c.General, c.Now, c.Activity, c.DateFormat,
                c.Token).ConfigureAwait(false);
        }
        catch (Exception unexpected)
        {
            (detail, error) = (null, unexpected);
        }

        lock (_lock)
        {
            if (c.Generation != _generation || c.Token.IsCancellationRequested)
                return;
            _reloading = false;
            _dirty = true;
            if (detail is not null)
            {
                SetState(Loadable<IssueDetail>.Loaded(detail));
            }
            else
            {
                var message = PullRequestPage.Message(error!, kind);
                if (c.Quiet && _state.Value is not null)
                    _actionError = $"Could not reload the issue: {message}";
                else
                    SetState(Loadable<IssueDetail>.Failed(message));
            }
        }

        RaiseIfChanged();
    }

    /// <summary>
    /// The issue's reads, all started at once: the issue and its comments must load; the token's user (where the host
    /// has general replies or the description's Edit), the Activity's history entries, the award bar's reactions, the
    /// sidebar's Edit lists and GitHub's extras are read beside them, each only where the layout and the provider have
    /// it, and a failure only leaves out what it says. Then the member roles, once the commenters are known. Never
    /// faults: a failure is the error.
    /// </summary>
    private static async Task<(IssueDetail? Detail, Exception? Error)> FetchAsync(
        IHostingProvider client, HostedRepository repository, int number, int loadID, PrGeneralOptions general,
        DateTimeOffset now, PrActivityView activityView, string? dateFormat, CancellationToken cancellationToken)
    {
        var kind = client.Kind;
        var layout = PrPageLayout.For(kind);
        HostedItem item = new HostedItem.Issue(number);
        // Cancelled when a required read fails, as the Swift `async let`s left behind are.
        var group = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = group.Token;
        var issueRead = PullRequestPage.Start(() => client.IssueAsync(number, repository, token));
        var commentsRead = PullRequestPage.Start(() => client.CommentsAsync(item, repository, token));
        // The description's Edit falls back to its author (PrTimeline.MayEditDescription): it needs the viewer too.
        var viewerRead = general.Replies || general.EditDescription
            ? PullRequestPage.ViewerAsync(client, token)
            : Task.FromResult<HostedUser?>(null);
        var readsEvents = (layout.IssueActivity is not null || layout.TimelineEvents)
            && PullRequestPage.Has(client, HostingCapabilities.TimelineEvents);
        var events = readsEvents
            ? PullRequestPage.PartAsync(kind, () => client.TimelineEventsAsync(item, repository, token))
            : PullRequestPage.Idle<IReadOnlyList<HostedTimelineEvent>>();
        var showsReactions = layout.ReactionBar || layout.DescriptionReactions;
        IReadOnlyList<string> barKinds = showsReactions && PullRequestPage.Has(client, HostingCapabilities.ItemReactions)
            ? client.ReactionKinds
            : [];
        var itemReactions = barKinds.Count == 0
            ? PullRequestPage.Idle<IReadOnlyList<HostedReaction>>()
            : PullRequestPage.PartAsync(kind, () => client.ItemReactionsAsync(item, repository, token));
        var candidates = layout.Sidebar && PullRequestPage.Has(client, HostingCapabilities.Assignees)
            ? PullRequestPage.PartAsync(kind, () => client.AssignableUsersAsync(repository, token))
            : PullRequestPage.Idle<IReadOnlyList<HostedUser>>();
        var labelChoices = layout.Sidebar && PullRequestPage.Has(client, HostingCapabilities.Labels)
            ? PullRequestPage.PartAsync(kind, () => client.LabelsAsync(repository, token))
            : PullRequestPage.Idle<IReadOnlyList<HostedLabel>>();
        // The pinned comment and the side cards' type, fields, projects and relationships.
        var extrasRead = layout.GitHubSidebar && PullRequestPage.Has(client, HostingCapabilities.IssueExtras)
            ? PullRequestPage.PartAsync(kind, () => client.IssueExtrasAsync(number, repository, token))
            : PullRequestPage.Idle<HostedIssueExtras>();
        try
        {
            var issue = await issueRead.ConfigureAwait(false);
            var comments = await commentsRead.ConfigureAwait(false);
            var viewer = await viewerRead.ConfigureAwait(false);
            IReadOnlyDictionary<long, string>? roles = null;
            if (layout.RoleBadges)
            {
                // The badges' roles, once the commenters are known; GitHub's `author_association` on each comment, a
                // member role the host gave winning over it.
                IReadOnlyList<long> ids =
                [
                    .. new[] { issue.User, viewer }.Concat(comments.Select(comment => comment.User))
                        .OfType<HostedUser>().Select(user => user.Id),
                ];
                var members = (await PullRequestPage.PartAsync(kind, () => client.MemberRolesAsync(ids, repository, token))
                    .ConfigureAwait(false)).Value;
                var merged = PrTimeline.AssociationRoles(comments.Select(comment => (comment.User, comment.AuthorAssociation)));
                foreach (var (id, role) in members ?? new Dictionary<long, string>())
                    merged[id] = role;
                roles = merged;
            }

            var eventList = (await events.ConfigureAwait(false)).Value;
            var extras = (await extrasRead.ConfigureAwait(false)).Value;
            // GitHub says whether the viewer may edit the issue in its extras (`viewerCanUpdate`).
            if (issue.ViewerCanEditDescription is null)
                issue = issue with { ViewerCanEditDescription = extras?.ViewerCanUpdate };
            var reactions = (await itemReactions.ConfigureAwait(false)).Value;
            var detail = new IssueDetail
            {
                LoadID = loadID,
                Now = now,
                Layout = layout,
                Issue = reactions is null ? issue : issue with { Reactions = reactions },
                CommentCount = comments.Count,
                Comments = comments,
                Viewer = viewer,
                ReactionKinds = reactions is null ? [] : barKinds,
                Events = eventList,
                Candidates = (await candidates.ConfigureAwait(false)).Value ?? [],
                LabelChoices = (await labelChoices.ConfigureAwait(false)).Value ?? [],
                MemberRoles = roles,
                Extras = extras,
            };
            // The page is built with the issue as loaded (its own reactions are the description's row, not the page's).
            return (detail with { Timeline = Page(detail, issue, comments, general, activityView, dateFormat) }, null);
        }
        catch (Exception error)
        {
            await group.CancelAsync().ConfigureAwait(false);
            PullRequestPage.Observe(issueRead, commentsRead);
            return (null, error);
        }
        finally
        {
            // Every read is in, or cancelled: the source is no longer watched.
            group.Dispose();
        }
    }

    /// <summary>The page of <paramref name="issue"/> (the detail's, or its optimistic one): its body, then
    /// <paramref name="comments"/>, dated against the detail's load, with the layout's Activity as
    /// <paramref name="view"/> shows it, the pinned comment, and the description's Edit where the viewer may.</summary>
    private static PrTimelineHtml Page(
        IssueDetail detail, HostedIssue issue, IReadOnlyList<HostedComment> comments, PrGeneralOptions general,
        PrActivityView view, string? dateFormat)
    {
        var layout = detail.Layout;
        var roles = layout.RoleBadges ? detail.MemberRoles ?? new Dictionary<long, string>() : null;
        var activity = layout.IssueActivity is { } activityLayout
            ? new PrActivityPage(activityLayout, view, detail.Events, layout.CollapsesReplies)
            {
                HeaderEdit = layout.HeaderEdit,
                HeaderDelete = layout.HeaderDelete,
                Roles = roles,
            }
            : null;
        return PrTimeline.Page(
            issue.User, layout.DescriptionVerb ?? "opened this issue", issue.CreatedAt, issue.BodyHTML, issue.Body, comments,
            detail.Now, general: general, activity: activity, roles: roles, authorOnly: layout.AuthorBadgeOnly,
            descriptionReactions: layout.DescriptionReactions, events: layout.TimelineEvents ? detail.Events : null,
            pin: detail.Extras?.Pin,
            descriptionEditable: general.EditDescription
                && PrTimeline.MayEditDescription(issue.ViewerCanEditDescription, issue.User, detail.Viewer?.Id),
            dateFormat: dateFormat);
    }

    // Actions

    /// <summary>The optimistic page of an action: the detail it was built from (with a saved description's body), its
    /// comments and the general options it is built with.</summary>
    private sealed record Optimistic(IssueDetail Shown, HostedIssue Issue, IReadOnlyList<HostedComment> Comments, PrGeneralOptions General);

    /// <summary>
    /// Runs <paramref name="action"/> on issue <paramref name="number"/> (the one whose detail the user acted on), then
    /// reads the PRs tab's lists again and loads the issue again while it shows. A general thread action and a comment
    /// show at once (their page built off the caller's thread, before the write), an award bar click in this call; a
    /// failure puts them back and shows above the cards while that issue shows, otherwise it names the number in the
    /// PRs tab (the host's action notice). The task ends once the write and its reload are in; it never faults.
    /// </summary>
    public Task Perform(IssueAction action, int number, IPrPageHost host)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(host);
        var api = host.Api;
        var now = _now();
        Optimistic? optimistic = null;
        (int LoadID, IReadOnlyList<HostedReaction> Reactions)? reactionsShown = null;
        var clearedDraft = false;
        PrActivityView activity;
        string? dateFormat;
        lock (_lock)
        {
            if (_busy.ContainsKey(number))
                return Task.CompletedTask;
            activity = _activityView;
            dateFormat = _dateFormat;
            if (api is null)
            {
                _actionError = "No account is connected for this tab.";
                _dirty = true;
            }
            else
            {
                var client = api.Client;
                _busy = _busy.SetItem(number, action);
                var showsIt = _number == number;
                if (showsIt)
                    _actionError = null;
                _dirty = true;
                // A general thread action shows at once: the shown detail's comments patched, its page rebuilt before
                // the write; a failure puts them and the page back.
                if (action is IssueAction.General { Action: var general } && showsIt && _state.Value is { } shown)
                {
                    // A thread just resolved takes its default (collapsed); one being unresolved stays as the user
                    // expanded it.
                    if (general is PrGeneralAction.Resolve { Resolved: true } resolved)
                        _generalExpanded = _generalExpanded.Remove(resolved.Root.Id);
                    // Where replies fold (the Activity), a thread just replied to opens, so the reply shows.
                    if (general is PrGeneralAction.Reply reply && shown.Layout.CollapsesReplies)
                        _generalExpanded = _generalExpanded.SetItem(reply.Root.Id, true);
                    // A saved edit closes its editor at once; its text stays until the write is in, and a failure opens
                    // the editor again with it.
                    if (general is PrGeneralAction.Edit edited)
                        _editingComments = _editingComments.Remove(edited.Target.Key);
                    // A saved description: the page is built with it (as the host's raw text, no HTML yet).
                    var issue = general is PrGeneralAction.Edit { Target.IsDescription: true } description
                        ? shown.Issue with { Body = description.Body, BodyHTML = null }
                        : shown.Issue;
                    _optimisticID++;
                    var options = PrGeneralOptions.For(client, _generalExpanded);
                    optimistic = new(
                        shown, issue,
                        PrTimeline.Patched(shown.Comments, general, shown.Viewer, _optimisticID, now, kinds: options.Reactions),
                        options);
                }

                // A comment from the comment box shows at once at the end of the page, the box cleared (a placeholder
                // id: nothing acts on it until the reload brings the host's); a failure puts the page and the text
                // back.
                if (action is IssueAction.Comment comment && showsIt && _state.Value is { } commented)
                {
                    _optimisticID++;
                    var added = new HostedComment
                    {
                        Id = _optimisticID,
                        User = commented.Viewer ?? new HostedUser(0, "you"),
                        Body = comment.Body,
                        CreatedAt = now,
                    };
                    _draft = "";
                    clearedDraft = true;
                    optimistic = new(
                        commented, commented.Issue, [.. commented.Comments, added],
                        PrGeneralOptions.For(client, _generalExpanded));
                }

                // An award bar click changes the bar at once (no HTML changes); a failure puts the reactions back as
                // they were, on the same load only.
                if (action is IssueAction.ItemReaction itemReaction && showsIt && _state.State == LoadableState.Loaded)
                {
                    var loaded = _state.Value!;
                    reactionsShown = (loaded.LoadID, loaded.Issue.Reactions);
                    SetState(Loadable<IssueDetail>.Loaded(loaded with
                    {
                        Issue = loaded.Issue with
                        {
                            Reactions = PrTimeline.Toggled(
                                loaded.Issue.Reactions, itemReaction.Kind, itemReaction.Add, loaded.ReactionKinds),
                        },
                    }));
                }
            }
        }

        RaiseIfChanged();
        if (api is null)
            return Task.CompletedTask;
        // "#5 Closing" in the footer.
        var endOperation = _beginOperation(
            $"#{number.ToString(System.Globalization.CultureInfo.InvariantCulture)} {action.ProgressTitle[..^1]}");
        var context = new ActionContext(
            action, number, host, api, optimistic, reactionsShown, clearedDraft, activity, dateFormat, endOperation);
        return Task.Run(() => RunActionAsync(context));
    }

    /// <summary>One <see cref="Perform"/>'s values, taken under the lock when it starts.</summary>
    private sealed record ActionContext(
        IssueAction Action, int Number, IPrPageHost Host, PrPageApi Api, Optimistic? Optimistic,
        (int LoadID, IReadOnlyList<HostedReaction> Reactions)? ReactionsShown, bool ClearedDraft, PrActivityView Activity,
        string? DateFormat, Action EndOperation);

    /// <summary>Perform's run off the caller's thread: the optimistic page, the write, then the rollback or the lists'
    /// refresh and the reload.</summary>
    private async Task RunActionAsync(ActionContext c)
    {
        var (action, number, client) = (c.Action, c.Number, c.Api.Client);
        if (c.Optimistic is { } optimistic)
        {
            // A page that cannot be built shows no optimistic change: the write and its cleanup still run.
            try
            {
                var page = Page(optimistic.Shown, optimistic.Issue, optimistic.Comments, optimistic.General, c.Activity, c.DateFormat);
                ReplacePage(optimistic.Shown.LoadID, number, optimistic.Comments, page);
            }
            catch (Exception unbuilt)
            {
                System.Diagnostics.Trace.WriteLine($"Histq: the issue's optimistic page was not built: {unbuilt.GetType().Name}");
            }
        }

        var error = await RunAsync(action, client, c.Api.Repository, number).ConfigureAwait(false);
        c.EndOperation();
        bool showing;
        lock (_lock)
        {
            _busy = _busy.Remove(number);
            // Its kept detail is from before the action (or holds its optimistic change): a put-back below or the
            // reload keeps the shown one again.
            _cache.RemoveAll(entry => entry.Detail.Issue.Number == number);
            showing = IsShowing(number);
            _dirty = true;
        }

        if (error is not null)
        {
            if (c.Optimistic is { } shown)
                ReplacePage(shown.Shown.LoadID, number, shown.Shown.Comments, shown.Shown.Timeline);
            var message = PullRequestPage.Message(error, client.Kind);
            if (action is IssueAction.General { Action: var general })
                message = PrGeneralAction.WithPermissionHint(message, general, error, client.Kind);
            lock (_lock)
            {
                RollBack(c);
                if (showing)
                    _actionError = $"{action.FailureTitle}: {message}";
                _dirty = true;
            }

            RaiseIfChanged();
            if (!showing)
                c.Host.ShowActionNotice($"{action.FailureTitleOf(number)}: {message}");
            return;
        }

        lock (_lock)
        {
            if (_number == number)
            {
                if (action is IssueAction.Comment && !c.ClearedDraft)
                    _draft = "";
                if (action is IssueAction.General { Action: PrGeneralAction.Reply reply })
                    _generalReplyDrafts = _generalReplyDrafts.Remove(reply.Root.Id);
                if (action is IssueAction.General { Action: PrGeneralAction.Edit edit })
                    SavedEditLocked(edit.Target.Key);
            }

            _dirty = true;
        }

        RaiseIfChanged();
        c.Host.RefreshLists();
        if (showing)
            await Load(number, c.Host, quiet: true).ConfigureAwait(false);
    }

    /// <summary>A failed action's boxes and reactions put back: the comment's text unless another one was typed
    /// meanwhile, the reactions on the same load only, an edit's editor with the text the user saved. Under the
    /// lock.</summary>
    private void RollBack(ActionContext c)
    {
        var showsIt = _number == c.Number;
        if (!showsIt)
            return;
        if (c.Action is IssueAction.Comment comment && c.ClearedDraft && _draft.Length == 0)
            _draft = comment.Body;
        if (c.ReactionsShown is { } reactions && _state.State == LoadableState.Loaded
            && _state.Value!.LoadID == reactions.LoadID)
        {
            var detail = _state.Value;
            SetState(Loadable<IssueDetail>.Loaded(detail with { Issue = detail.Issue with { Reactions = reactions.Reactions } }));
        }

        if (c.Action is IssueAction.General { Action: PrGeneralAction.Edit edit })
            ReopenEditLocked(edit.Target.Key, edit.Body);
    }

    /// <summary>The write itself. The error, or null.</summary>
    private static async Task<Exception?> RunAsync(
        IssueAction action, IHostingProvider client, HostedRepository repository, int number)
    {
        HostedItem item = new HostedItem.Issue(number);
        try
        {
            switch (action)
            {
                case IssueAction.Comment comment:
                    await client.CommentAsync(item, repository, comment.Body).ConfigureAwait(false);
                    break;
                case IssueAction.SetOpen open:
                    await client.SetOpenAsync(open.Open, item, repository).ConfigureAwait(false);
                    break;
                case IssueAction.General general:
                    await general.Action.RunAsync(client, item, repository).ConfigureAwait(false);
                    break;
                case IssueAction.ItemReaction { Add: true } reaction:
                    await client.AddItemReactionAsync(reaction.Kind, item, repository).ConfigureAwait(false);
                    break;
                case IssueAction.ItemReaction reaction:
                    await client.RemoveItemReactionAsync(reaction.Kind, item, repository).ConfigureAwait(false);
                    break;
                case IssueAction.AddAssignees assign:
                    await client.AddAssigneesAsync(assign.Users, item, repository).ConfigureAwait(false);
                    break;
                case IssueAction.AddLabels labels:
                    await client.AddLabelsAsync(labels.Names, item, repository).ConfigureAwait(false);
                    break;
            }

            return null;
        }
        catch (Exception error)
        {
            return error;
        }
    }

    /// <summary>Puts <paramref name="comments"/> and their page in the shown detail, only while it is still load
    /// <paramref name="loadID"/> of issue <paramref name="number"/>; raises the change.</summary>
    private void ReplacePage(int loadID, int number, IReadOnlyList<HostedComment> comments, PrTimelineHtml timeline)
    {
        lock (_lock)
        {
            if (_number != number || _state.State != LoadableState.Loaded || _state.Value!.LoadID != loadID)
                return;
            SetState(Loadable<IssueDetail>.Loaded(_state.Value with
            {
                Comments = comments,
                CommentCount = comments.Count,
                Timeline = timeline,
            }));
        }

        RaiseIfChanged();
    }

    // The general threads (the Swift PRGeneralThreadModel)

    public bool IsBusy(int number)
    {
        lock (_lock)
            return _busy.ContainsKey(number);
    }

    public PrGeneralAction? RunningGeneral(int number)
    {
        lock (_lock)
            return _busy.GetValueOrDefault(number) is IssueAction.General general ? general.Action : null;
    }

    public Task Perform(PrGeneralAction action, int number, IPrPageHost host) =>
        Perform(new IssueAction.General(action), number, host);

    /// <summary>Quote reply: <paramref name="target"/>'s raw text quoted into its general thread's reply box (which
    /// opens) or the comment box, which takes the focus; the box's new text, or null (an issue has no review
    /// threads).</summary>
    public string? Quote(PrCommentTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        // An issue has no review threads.
        if (target.Quote is not { } quote || quote is PrQuoteTarget.Thread)
            return null;
        string text;
        lock (_lock)
        {
            if (quote is PrQuoteTarget.General general)
            {
                _generalExpanded = _generalExpanded.SetItem(general.Root, true);
                text = PrQuoteTarget.Appending(target.Body, _generalReplyDrafts.GetValueOrDefault(general.Root, ""));
                _generalReplyDrafts = _generalReplyDrafts.SetItem(general.Root, text);
            }
            else
            {
                text = PrQuoteTarget.Appending(target.Body, _draft);
                _draft = text;
            }

            _quoteFocus = quote.FocusKey;
            _dirty = true;
        }

        RaiseIfChanged();
        return text;
    }

    public void BeginEdit(PrCommentTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        lock (_lock)
        {
            _commentEditDrafts = _commentEditDrafts.SetItem(target.Key, target.Body);
            _editingComments = _editingComments.Add(target.Key);
            _dirty = true;
        }

        RaiseIfChanged();
    }

    public void EndEdit(string key)
    {
        lock (_lock)
        {
            _editingComments = _editingComments.Remove(key);
            _commentEditDrafts = _commentEditDrafts.Remove(key);
            _dirty = true;
        }

        RaiseIfChanged();
    }

    /// <summary>An issue has no suggested changes.</summary>
    public Task ApplySuggestion(PrCommentTarget target, int number, IPrPageHost host) => Task.CompletedTask;

    /// <summary>A saved edit is in: its text goes, unless the user opened the editor again meanwhile. Under the
    /// lock.</summary>
    private void SavedEditLocked(string key)
    {
        if (!_editingComments.Contains(key))
            _commentEditDrafts = _commentEditDrafts.Remove(key);
    }

    /// <summary>A saved edit failed: its editor opens again with <paramref name="body"/> (one the user opened again
    /// meanwhile keeps its text). Under the lock.</summary>
    private void ReopenEditLocked(string key, string body)
    {
        if (_editingComments.Contains(key))
            return;
        _editingComments = _editingComments.Add(key);
        _commentEditDrafts = _commentEditDrafts.SetItem(key, body);
    }

    // State plumbing

    private T Read<T>(ref T field)
    {
        lock (_lock)
            return field;
    }

    /// <summary>A view's write: raises nothing (the view that set it shows it).</summary>
    private void Write<T>(ref T field, T value)
    {
        lock (_lock)
            field = value;
    }

    /// <summary>Sets the state (under the lock) and keeps a loaded detail as the newest of the cache.</summary>
    private void SetState(Loadable<IssueDetail> value)
    {
        _state = value;
        _dirty = true;
        if (value.Value is { } detail && _repository is { } repository)
            Remember(detail, repository);
    }

    /// <summary>Keeps <paramref name="detail"/> as the newest of the cache, one per issue, at most
    /// <see cref="KeptDetails"/>. Memory only: third-party content, never written to disk.</summary>
    private void Remember(IssueDetail detail, HostedRepository repository)
    {
        _cache.RemoveAll(entry => entry.Repository == repository && entry.Detail.Issue.Number == detail.Issue.Number);
        _cache.Add((repository, detail));
        if (_cache.Count > KeptDetails)
            _cache.RemoveAt(0);
    }

    private void RaiseIfChanged()
    {
        bool raise;
        lock (_lock)
        {
            raise = _dirty;
            _dirty = false;
        }

        if (raise)
            Changed?.Invoke();
    }

    /// <summary>Another issue: its own boxes. The same one opened again keeps them (and the draft). Under the
    /// lock.</summary>
    private void ResetForAnother()
    {
        _draft = "";
        _generalReplyDrafts = _generalReplyDrafts.Clear();
        _generalExpanded = _generalExpanded.Clear();
        _editingComments = _editingComments.Clear();
        _commentEditDrafts = _commentEditDrafts.Clear();
        _quoteFocus = null;
        _activityView = _activityView with { Filter = PrActivity.All };
        _actionError = null;
    }

    /// <summary>Whether the detail shows issue <paramref name="number"/> (loading or loaded), not another one or nothing
    /// (closed). Under the lock.</summary>
    private bool IsShowing(int number) => _number == number && _state.State != LoadableState.Idle;

    /// <summary>One load's values, taken under the lock when it starts.</summary>
    private sealed record LoadContext(
        int Number, PrPageApi Api, int Generation, CancellationToken Token, DateTimeOffset Now, bool Quiet,
        PrGeneralOptions General, PrActivityView Activity, string? DateFormat);
}
