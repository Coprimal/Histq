// The open pull request of a repo tab, without its views: its load (the Conversation's parts in one fetch group and a
// serial tail, commits, files and checks beside it, then the head's checks, Bitbucket's reports and GitHub's mergeable
// re-poll), the last 8 details kept for a revisit, the actions and the re-reads after them (PullRequestPage.Actions.cs),
// and the page's own state (the selected tab and file, the boxes' text, the threads the user expanded). The row click
// calls Load in its own frame (State is Loading, or a kept detail, when it returns); a newer Load or Close drops an older
// load's answer.
//
// Ported from PRDetailView.swift at 76522de (PullRequestDetail 221-316, PullRequestDetailModel 679-2525 and its
// extensions 2526-2617, the HostedPullRequest extension 2640, HostingKind.reportsMergeability 7130) and PRListSection.swift
// at 76522de (HostingKind.reference 207). The fetch and parts are in PullRequestPage.Parts.cs, the actions in
// PullRequestPage.Actions.cs, the threads in PrThreads.cs. How the Swift model maps:
// - Histq.Core has no UI thread: the model is not bound to one (the Mac's is main-actor). Its state is read and written
//   under one lock, every request runs off the caller's thread (Load and Perform return at once), and Changed is raised
//   on whatever thread made the change (a thread-pool thread for a read's answer), outside the lock, as HostingStore's:
//   the App marshals it to its UI thread and reads the properties there. A setter the views call raises nothing (the view
//   that set it shows it); the model's own changes do.
// - The tab's HostingStore is reached through IPrPageHost (HostingStorePageHost adapts the store): the client, the
//   repository and its remote, the list row's head commit, the All open list's pull request (Azure's early diff), a lists
//   refresh and the action notice. The clock, the re-poll's wait, the Activity's sort setting, the footer's running
//   operation and Azure's local diff are injected.
// - Load returns its Conversation (the fetch's answer is in State, or its failure) and Completed (every part and the
//   re-poll are in) tasks; Perform returns a task that ends once the write and its re-read or reload are in. None
//   faults.
// - The Conversation's page (PrTimelineHtml, `Timeline` and `TimelineCount`) is built in one place, PullRequestPage.Paged,
//   wherever the Mac builds it (the load, a re-read, an action's optimistic page and its rollback, a hunk cut, an
//   Activity change); the write order (pageWrites, the hunk cut's start) is kept. Its absolute dates take DateFormat, the
//   dateFormat preference the App sets (the Mac's PRPageDates reads it itself).
// - Left to the App: the DEBUG launch actions and gates, the timing log (`UITiming`), the web view warm-up, Files
//   changed's built diffs (PRFileSections), the "+" composer's own value (DiffInlineComposer is the diff table's: here
//   PrInlineComposer holds its lines), and every view.
using System.Collections.Immutable;

namespace Histq.Core;

/// <summary>Where a <see cref="Loadable{T}"/> stands.</summary>
public enum LoadableState
{
    Idle,
    Loading,
    Loaded,
    Failed,
}

/// <summary>A part that loads: nothing asked yet, on its way, its value, or its failure in the host's words (the Mac
/// App's <c>Loadable</c>).</summary>
public sealed class Loadable<T>
{
    private Loadable(LoadableState state, T? value, string? message)
    {
        State = state;
        Value = value;
        Message = message;
    }

    public static Loadable<T> Idle { get; } = new(LoadableState.Idle, default, null);

    public static Loadable<T> Loading { get; } = new(LoadableState.Loading, default, null);

    public LoadableState State { get; }

    /// <summary>The value while <see cref="LoadableState.Loaded"/>; default otherwise.</summary>
    public T? Value { get; }

    /// <summary>The failure's text while <see cref="LoadableState.Failed"/>.</summary>
    public string? Message { get; }

    public bool IsLoading => State == LoadableState.Loading;

    public static Loadable<T> Loaded(T value) => new(LoadableState.Loaded, value, null);

    public static Loadable<T> Failed(string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return new(LoadableState.Failed, default, message);
    }
}

/// <summary>
/// Everything the detail shows, read in one load. Commits, files, checks and threads may fail on their own (a token
/// without the checks permission still reads the pull request): their tab or part then says why. Commits, files and
/// checks are loading until they fill in, after the Conversation's parts.
/// </summary>
public sealed record PullRequestDetail
{
    /// <summary>The load it came from, or the action's re-read that replaced some parts.</summary>
    public required int LoadID { get; init; }

    /// <summary>The load's "now": every date of this load, its rebuilds and patches included, is relative to
    /// it.</summary>
    public required DateTimeOffset Now { get; init; }

    /// <summary>The account kind's page layout (<see cref="PrPageLayout.For"/>).</summary>
    public required PrPageLayout Layout { get; init; }

    /// <summary>Replaced alone by the re-poll while GitHub still computes whether the branch merges.</summary>
    public required HostedPullRequest Pull { get; init; }

    /// <summary>The Conversation's page: the description, then comments and reviews by date, each review with its
    /// threads (<see cref="PrTimeline.Page"/>). Rebuilt with <see cref="Comments"/> by a general thread action, before
    /// its write (optimistic).</summary>
    public PrTimelineHtml Timeline { get; init; } = PrTimelineHtml.Empty;

    /// <summary>The comments and reviews the Conversation shows (its tab's count).</summary>
    public int TimelineCount => Timeline.Count;

    /// <summary>The page's general comments, as loaded (or as an optimistic action patched them).</summary>
    public required IReadOnlyList<HostedComment> Comments { get; init; }

    public required IReadOnlyList<HostedReview> Reviews { get; init; }

    /// <summary>The token's user, where the host has general replies or revokes approvals or the page has a Comments
    /// card (the author of an optimistic reply); null when unknown.</summary>
    public HostedUser? Viewer { get; init; }

    public required IReadOnlyList<PrReviewer> Reviewers { get; init; }

    public required Loadable<IReadOnlyList<HostedCommit>> Commits { get; init; }

    /// <summary>Each with its threads, joined again whenever <see cref="Threads"/> changes.</summary>
    public required Loadable<IReadOnlyList<PrFile>> Files { get; init; }

    public required Loadable<IReadOnlyList<HostedCheckRun>> Checks { get; init; }

    /// <summary>As loaded, or as an optimistic edit or delete of a review comment patched them.</summary>
    public required Loadable<PrThreads> Threads { get; init; }

    /// <summary>The token's user's latest review is an approval, on a provider that can revoke it
    /// (<c>Unapprove</c>).</summary>
    public bool ViewerApproved { get; init; }

    /// <summary>The award bar's kinds, in the host's picker order, with <c>Pull.Reactions</c> the pull request's own
    /// reactions; empty (no bar) when the layout has no bar, the provider no item reactions, or their read
    /// failed.</summary>
    public IReadOnlyList<string> ReactionKinds { get; init; } = [];

    /// <summary>The approval box's data, the project's merge rules and who may be asked to review, read only where the
    /// layout has the approval and merge boxes; null (or empty) otherwise or when their read failed.</summary>
    public HostedApprovals? Approvals { get; init; }

    public HostedRepositoryInfo? RepositoryInfo { get; init; }

    public IReadOnlyList<HostedUser> ReviewerCandidates { get; init; } = [];

    /// <summary>The project's labels, the sidebar's Labels Edit menu; empty otherwise or when their read
    /// failed.</summary>
    public IReadOnlyList<HostedLabel> LabelChoices { get; init; } = [];

    /// <summary>The Activity's history entries: null without an Activity, or when their read failed.</summary>
    public IReadOnlyList<HostedTimelineEvent>? Events { get; init; }

    /// <summary>The commenters' member roles by user id: null without badges; empty when their read failed.</summary>
    public IReadOnlyDictionary<long, string>? MemberRoles { get; init; }

    /// <summary>Whether a merged pull request's head branch still exists (Delete branch / Restore branch); null when it
    /// was not read or the read failed.</summary>
    public bool? HeadBranchExists { get; init; }

    /// <summary>The sidebar's Projects and Development; null otherwise or when their read failed.</summary>
    public HostedPullRequestExtras? Extras { get; init; }

    /// <summary>Bitbucket's Tasks and Merge checks cards; null otherwise or when their read failed.</summary>
    public IReadOnlyList<HostedTask>? Tasks { get; init; }

    public IReadOnlyList<HostedMergeCheck>? MergeChecks { get; init; }

    /// <summary>Bitbucket's Reports card: loading until read, idle where the layout or host has none.</summary>
    public Loadable<IReadOnlyList<HostedReport>> Reports { get; init; } = Loadable<IReadOnlyList<HostedReport>>.Idle;

    /// <summary>The viewer's pending review, empty when there is none; null hides Start a review and Finish your
    /// review. Its comments are in <see cref="Threads"/> too.</summary>
    public HostedPendingReview? Pending { get; init; }

    /// <summary>The threads' diff hunks wait for the Files part (GitLab, Bitbucket Cloud and Data Center send none: the
    /// page cuts them from the files): the Conversation shows skeleton rows in their place.</summary>
    public bool ExcerptsPending { get; init; }

    public const string AddReviewComment = "Add review comment";

    /// <summary>Whether the viewer has a pending review.</summary>
    public bool HasPending => Pending is { IsEmpty: false };

    public bool IsMerged => Pull.MergedAt is not null || Pull.Merged == true;

    public bool IsOpen => Pull.State == "open";

    /// <summary>Whether <paramref name="client"/> sends a new comment or reply into the pending review now (GitHub,
    /// while one exists): its Comment and Reply read "Add review comment".</summary>
    public bool RoutesIntoPending(IHostingProvider client)
    {
        ArgumentNullException.ThrowIfNull(client);
        return client.RoutesThroughPendingReview && HasPending;
    }

    /// <summary>The second button of a comment or reply box that adds to the pending review: "Start a review" while
    /// there is none, "Add review comment" once there is one (on a host whose Comment then still posts at once:
    /// GitLab); null without pending reviews, or when Comment itself goes into it.</summary>
    public string? PendingButton(IHostingProvider client)
    {
        if (Pending is null)
            return null;
        if (!HasPending)
            return "Start a review";
        return RoutesIntoPending(client) ? null : AddReviewComment;
    }
}

/// <summary>The connected client, the hosted repository and the remote whose URL names it.</summary>
public sealed record PrPageApi(IHostingProvider Client, HostedRepository Repository, string Remote);

/// <summary>What the page asks of the tab's code host side (the Mac's <c>HostingStore</c> argument):
/// <see cref="HostingStorePageHost"/> is the App's; a test gives its own.</summary>
public interface IPrPageHost
{
    /// <summary>The client, repository and remote while connected; null otherwise.</summary>
    PrPageApi? Api { get; }

    /// <summary>The PRs tab row's head commit of pull request <paramref name="number"/> (the checks start with it);
    /// null without one.</summary>
    string? RowHeadSha(int number);

    /// <summary>The All open list's pull request <paramref name="number"/> (Azure DevOps diffs its head and base before
    /// its own read answers); null without one.</summary>
    HostedPullRequest? OpenPull(int number);

    /// <summary>Reads the PRs tab's lists again (after an action that may change them).</summary>
    void RefreshLists();

    /// <summary>A failed action of a pull request that no longer shows, above the PRs tab's lists.</summary>
    void ShowActionNotice(string notice);
}

/// <summary>A tab's <see cref="HostingStore"/> as the page's host.</summary>
public sealed class HostingStorePageHost(HostingStore store) : IPrPageHost
{
    private readonly HostingStore _store = store ?? throw new ArgumentNullException(nameof(store));

    public PrPageApi? Api => _store.Api is { } api ? new(api.Client, api.Repository, api.Remote) : null;

    public string? RowHeadSha(int number) => _store.Row(new HostedItem.PullRequest(number))?.HeadSHA;

    public HostedPullRequest? OpenPull(int number) => _store.OpenPulls.GetValueOrDefault(number);

    public void RefreshLists() => _ = _store.RefreshNow();

    public void ShowActionNotice(string notice) => _store.ActionNotice = notice;
}

/// <summary>A load's two ends: <see cref="Conversation"/> once the fetch's answer (or its failure) is in the state,
/// before the later parts; <see cref="Completed"/> once every part and the re-poll are in (or the load was dropped).
/// Neither faults.</summary>
public sealed record PrLoadRun(Task Conversation, Task Completed)
{
    public static PrLoadRun Done { get; } = new(Task.CompletedTask, Task.CompletedTask);
}

/// <summary>The Conversation's comment box: a plain comment or a review.</summary>
public enum PrComposer
{
    Comment,
    Review,
}

/// <summary>The open new inline comment box of Files changed: its file (<see cref="PrFile.Id"/>) and its lines (the
/// last one, and the first of a range).</summary>
public sealed record PrInlineComposer(string Path, PrInlineLine End, PrInlineLine? Start = null);

/// <summary>
/// The open pull request of a repo tab: its load, the selected tab and file, the comment boxes, the running actions.
/// </summary>
public sealed partial class PullRequestPage
{
    /// <summary>How many loaded details are kept for a revisit.</summary>
    public const int KeptDetails = 8;

    private readonly object _lock = new();
    private readonly Func<DateTimeOffset> _now;
    private readonly Func<TimeSpan, CancellationToken, Task> _sleep;
    private readonly Func<bool> _readNewestFirst;
    private readonly Action<bool> _saveNewestFirst;
    private readonly Func<string, Action> _beginOperation;
    private readonly Func<HostedPullRequest, string, CancellationToken, Task<Loadable<IReadOnlyList<HostedPullRequestFile>>>> _localFiles;

    private bool _dirty;
    private int? _number;
    private Loadable<PullRequestDetail> _state = Loadable<PullRequestDetail>.Idle;
    private PrTab _tab = PrTab.Conversation;
    private string? _selectedFile;
    private PrComposer _composer = PrComposer.Comment;
    private string _draft = "";
    private bool _startsThread;
    private PrActivityView _activityView = new();
    private bool _reloading;
    private HostedReviewEvent _reviewEvent = HostedReviewEvent.Approve;
    private HostedMergeMethod? _mergeMethod;
    private HostedMergeMethod? _ownMergeMethod;
    private bool? _closeSourceBranchChoice;
    private string _taskDraft = "";
    private bool _mergeDetailsExpanded = true;
    private bool? _squashChoice;
    private bool? _deleteSourceBranchChoice;
    private ImmutableDictionary<long, string> _replyDrafts = ImmutableDictionary<long, string>.Empty;
    private ImmutableDictionary<long, bool> _threadExpanded = ImmutableDictionary<long, bool>.Empty;
    private ImmutableDictionary<long, string> _generalReplyDrafts = ImmutableDictionary<long, string>.Empty;
    private ImmutableDictionary<long, bool> _generalExpanded = ImmutableDictionary<long, bool>.Empty;
    private ImmutableHashSet<string> _editingComments = ImmutableHashSet<string>.Empty;
    private ImmutableDictionary<string, string> _commentEditDrafts = ImmutableDictionary<string, string>.Empty;
    private ImmutableHashSet<string> _revealedComments = ImmutableHashSet<string>.Empty;
    private string? _quoteFocus;
    private bool _scrollsToComposer;
    private ImmutableDictionary<long, long> _suggestionBatch = ImmutableDictionary<long, long>.Empty;
    private PrInlineComposer? _inlineComposer;
    private string _inlineDraft = "";
    private ImmutableDictionary<int, PullRequestAction> _busy = ImmutableDictionary<int, PullRequestAction>.Empty;
    private string? _actionError;
    private string? _dateFormat;

    private CancellationTokenSource? _loadCts;
    private int _generation;
    private int _loadCount;
    private CancellationTokenSource? _rereadCts;
    private (PrRereads Parts, IReadOnlyList<string> Settles)? _rereading;
    private HostedRepository? _repository;
    private readonly List<(HostedRepository Repository, PullRequestDetail Detail)> _cache = [];
    private long _optimisticID = PrPlaceholderID.Base;
    private int _pageWrites;
    private (int LoadID, int Writes)? _cutStart;

    /// <summary>
    /// A page model. <paramref name="now"/> is a load's "now" (<see cref="PrPageDates.LoadNow"/> by default) and an
    /// optimistic comment's date; <paramref name="sleep"/> the re-poll's wait (<see cref="Task.Delay(TimeSpan,
    /// CancellationToken)"/>); <paramref name="readNewestFirst"/> and <paramref name="saveNewestFirst"/> the app's
    /// Activity sort (<see cref="PrActivityView.NewestFirstKey"/>); <paramref name="beginOperation"/> shows an action in
    /// the tab's footer until the returned action is called; <paramref name="localFiles"/> Azure DevOps's files with
    /// their patches, from a local diff of the pull request's branches fetched from the remote named (idle by
    /// default).
    /// </summary>
    public PullRequestPage(
        Func<DateTimeOffset>? now = null, Func<TimeSpan, CancellationToken, Task>? sleep = null,
        Func<bool>? readNewestFirst = null, Action<bool>? saveNewestFirst = null,
        Func<string, Action>? beginOperation = null,
        Func<HostedPullRequest, string, CancellationToken, Task<Loadable<IReadOnlyList<HostedPullRequestFile>>>>? localFiles = null)
    {
        _now = now ?? PrPageDates.LoadNow;
        _sleep = sleep ?? ((delay, token) => Task.Delay(delay, token));
        _readNewestFirst = readNewestFirst ?? (() => false);
        _saveNewestFirst = saveNewestFirst ?? (_ => { });
        _beginOperation = beginOperation ?? (_ => () => { });
        _localFiles = localFiles ?? ((_, _, _) => Task.FromResult(Loadable<IReadOnlyList<HostedPullRequestFile>>.Idle));
    }

    /// <summary>Raised after the model changed its state, on the thread that changed it (often a thread-pool thread):
    /// read the properties again (on the UI thread).</summary>
    public event Action? Changed;

    // State

    /// <summary>The pull request shown (loading or loaded); null before the first load.</summary>
    public int? Number => Read(ref _number);

    public Loadable<PullRequestDetail> State => Read(ref _state);

    public PrTab Tab { get => Read(ref _tab); set => Write(ref _tab, value); }

    /// <summary>The Files changed tab's file (its <c>Filename</c>).</summary>
    public string? SelectedFile { get => Read(ref _selectedFile); set => Write(ref _selectedFile, value); }

    public PrComposer Composer { get => Read(ref _composer); set => Write(ref _composer, value); }

    public string Draft { get => Read(ref _draft); set => Write(ref _draft, value ?? ""); }

    /// <summary>The Comment box posts a new thread instead of a plain comment (GitLab's "Start thread").</summary>
    public bool StartsThread { get => Read(ref _startsThread); set => Write(ref _startsThread, value); }

    /// <summary>The Activity's filter and sort: the filter is the detail's, the sort the app's (read again by each
    /// load). Changed through <see cref="SetActivity"/>.</summary>
    public PrActivityView ActivityView => Read(ref _activityView);

    /// <summary>A reload asked from the header's button (<see cref="Reload"/>) is running.</summary>
    public bool Reloading => Read(ref _reloading);

    public HostedReviewEvent ReviewEvent { get => Read(ref _reviewEvent); set => Write(ref _reviewEvent, value); }

    /// <summary>The merge method the user picked last, kept across pull requests; null: a merge commit.</summary>
    public HostedMergeMethod? MergeMethod { get => Read(ref _mergeMethod); set => Write(ref _mergeMethod, value); }

    /// <summary>The method picked for this pull request where it has its own list (Bitbucket's); null: its
    /// default.</summary>
    public HostedMergeMethod? OwnMergeMethod { get => Read(ref _ownMergeMethod); set => Write(ref _ownMergeMethod, value); }

    /// <summary>Bitbucket's Close source branch as the user set it for this pull request; null: the pull request's
    /// own.</summary>
    public bool? CloseSourceBranchChoice
    {
        get => Read(ref _closeSourceBranchChoice);
        set => Write(ref _closeSourceBranchChoice, value);
    }

    /// <summary>The Tasks card's new task as typed: cleared when it is sent, put back when the write fails.</summary>
    public string TaskDraft { get => Read(ref _taskDraft); set => Write(ref _taskDraft, value ?? ""); }

    /// <summary>GitLab's merge box: its details shown, and the user's squash and delete-source-branch choices (null
    /// until they click one).</summary>
    public bool MergeDetailsExpanded
    {
        get => Read(ref _mergeDetailsExpanded);
        set => Write(ref _mergeDetailsExpanded, value);
    }

    public bool? SquashChoice { get => Read(ref _squashChoice); set => Write(ref _squashChoice, value); }

    public bool? DeleteSourceBranchChoice
    {
        get => Read(ref _deleteSourceBranchChoice);
        set => Write(ref _deleteSourceBranchChoice, value);
    }

    /// <summary>Each review thread's reply box, by the thread's root comment id; kept across a reload.</summary>
    public ImmutableDictionary<long, string> ReplyDrafts { get => Read(ref _replyDrafts); set => Write(ref _replyDrafts, value); }

    /// <summary>The threads the user expanded (true) or collapsed (false) against their default, by root comment
    /// id.</summary>
    public ImmutableDictionary<long, bool> ThreadExpanded
    {
        get => Read(ref _threadExpanded);
        set => Write(ref _threadExpanded, value);
    }

    /// <summary>The same for general threads, by root comment id.</summary>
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

    /// <summary>The comments being edited in place and their editors' text, by <see cref="PrCommentTarget.Key"/>.</summary>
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

    /// <summary>The hidden comments whose text the user showed, by <see cref="PrCommentTarget.Key"/>.</summary>
    public ImmutableHashSet<string> RevealedComments
    {
        get => Read(ref _revealedComments);
        set => Write(ref _revealedComments, value);
    }

    /// <summary>The box a Quote reply filled, until it takes the focus.</summary>
    public string? QuoteFocus { get => Read(ref _quoteFocus); set => Write(ref _quoteFocus, value); }

    /// <summary>The Conversation scrolls its comment box into view, then clears this.</summary>
    public bool ScrollsToComposer { get => Read(ref _scrollsToComposer); set => Write(ref _scrollsToComposer, value); }

    /// <summary>The suggestions added to the batch (GitLab's "Add suggestion to batch"): suggestion id to its review
    /// comment's id.</summary>
    public ImmutableDictionary<long, long> SuggestionBatch
    {
        get => Read(ref _suggestionBatch);
        set => Write(ref _suggestionBatch, value);
    }

    /// <summary>The open new inline comment box (one at a time) and its text.</summary>
    public PrInlineComposer? InlineComposer { get => Read(ref _inlineComposer); set => Write(ref _inlineComposer, value); }

    public string InlineDraft { get => Read(ref _inlineDraft); set => Write(ref _inlineDraft, value ?? ""); }

    /// <summary>The actions running, by pull request: one at a time for each.</summary>
    public ImmutableDictionary<int, PullRequestAction> Busy => Read(ref _busy);

    /// <summary>The last action's failure (or a failed reload after it), above the tabs until dismissed or the next
    /// action.</summary>
    public string? ActionError { get => Read(ref _actionError); set => Write(ref _actionError, value); }

    /// <summary>The dateFormat preference (a Unicode pattern; null: its 24 h default) of the page's absolute dates,
    /// read by each page build.</summary>
    public string? DateFormat { get => Read(ref _dateFormat); set => Write(ref _dateFormat, value); }

    /// <summary>The shown pull request's running action.</summary>
    public PullRequestAction? Running
    {
        get
        {
            lock (_lock)
                return _number is { } number ? _busy.GetValueOrDefault(number) : null;
        }
    }

    // Loading

    /// <summary>The header's reload: the shown detail loaded again from the host, kept on screen until the new one is
    /// in; a failure shows above the cards. Azure's files are diffed again.</summary>
    public PrLoadRun Reload(IPrPageHost host)
    {
        int number;
        lock (_lock)
        {
            if (_number is not { } shown || _state.Value is null)
                return PrLoadRun.Done;
            number = shown;
        }

        return Start(number, host, quiet: true, rediffs: true, settles: null, reloads: true);
    }

    /// <summary>
    /// Loads pull request <paramref name="number"/>; <paramref name="quiet"/> keeps the shown detail until the new one
    /// is in (after an action). Azure's files are diffed again only for another head or base, or with
    /// <paramref name="rediffs"/>. <paramref name="settles"/>: the action (<c>TimingName</c>) whose re-fetch this is.
    /// </summary>
    public PrLoadRun Load(int number, IPrPageHost host, bool quiet = false, bool rediffs = false, string? settles = null) =>
        Start(number, host, quiet, rediffs, settles, reloads: false);

    /// <summary><see cref="Load"/>; <paramref name="reloads"/>: the header's reload, whose icon spins until the detail
    /// is in (set with the load's start, so a fast answer cannot clear it first).</summary>
    private PrLoadRun Start(int number, IPrPageHost host, bool quiet, bool rediffs, string? settles, bool reloads)
    {
        ArgumentNullException.ThrowIfNull(host);
        // Read before the lock: the host has its own.
        var api = host.Api;
        var rowSHA = host.RowHeadSha(number);
        var openPull = host.OpenPull(number);
        var newestFirst = _readNewestFirst();
        LoadContext context;
        CancellationTokenSource? dropped;
        lock (_lock)
        {
            dropped = _loadCts;
            _loadCts = null;
            _generation++;
            // The header's icon spins from the click (a quiet load changes nothing else it shows), raised below.
            var reloading = reloads && api is not null;
            _dirty |= reloading != _reloading;
            _reloading = reloading;
            if (number != _number)
                ResetForAnother();
            _number = number;
            _repository = api?.Repository;
            if (!quiet || _state.Value is null)
            {
                // A detail loaded before in this session shows at once, until this load replaces it.
                var kept = _cache.LastOrDefault(entry => entry.Repository == _repository && entry.Detail.Pull.Number == number);
                SetState(kept.Detail is { } detail
                    ? Loadable<PullRequestDetail>.Loaded(detail)
                    : Loadable<PullRequestDetail>.Loading);
            }

            if (api is null)
            {
                SetState(Loadable<PullRequestDetail>.Failed(
                    "No account is connected for this tab: connect one in Settings › Integrations."));
                context = null!;
            }
            else
            {
                _loadCount++;
                // The sort is the app's: another tab may have changed it since.
                _activityView = _activityView with { NewestFirst = newestFirst };
                var shown = _state.Value;
                var diffsLocally = api.Client.Kind == HostingKind.AzureDevOps;
                // An action's reload reads commits, files, checks and reports again only once the pull request shows a
                // new head (or the shown ones never came in).
                var headFirst = settles is not null && shown?.Pull.Number == number;
                // Azure: the files are diffed at once from the All open list's head and base, unless the shown ones
                // are of them; checked against the read below.
                var early = !diffsLocally || headFirst || openPull is null || openPull.Head.Sha.Length == 0
                    || openPull.Base.Sha.Length == 0 || (!rediffs && ShowsFiles(openPull))
                    ? null
                    : openPull;
                _loadCts = new CancellationTokenSource();
                context = new LoadContext(
                    number, host, api, _generation, _loadCount, _loadCts.Token, _now(), rowSHA, quiet, rediffs, settles,
                    diffsLocally, headFirst, early,
                    // The files shown for this pull request (a revisit's, an action's reload): their patches cut the
                    // threads' hunks at once, before this load's files come in.
                    shown is not null && shown.Pull.Number == number && shown.Files.Value is { } files
                        ? (shown.Pull.Head.Sha, files)
                        : null,
                    // The page is built with the threads the user expanded or collapsed by now.
                    Inputs(api.Client));
            }
        }

        // Outside the lock: a cancellation runs the HTTP layer's callbacks.
        dropped?.Cancel();
        RaiseIfChanged();
        if (context is null)
            return PrLoadRun.Done;
        var conversation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = Task.Run(async () =>
        {
            try
            {
                await RunLoadAsync(context, conversation).ConfigureAwait(false);
            }
            finally
            {
                conversation.TrySetResult();
            }
        });
        return new(conversation.Task, completed);
    }

    /// <summary>The detail closed (Esc, another selection): an answer still on its way is dropped.</summary>
    public void Close()
    {
        CancellationTokenSource? dropped;
        lock (_lock)
        {
            dropped = _loadCts;
            _loadCts = null;
            _generation++;
            SetState(Loadable<PullRequestDetail>.Idle);
        }

        dropped?.Cancel();
        RaiseIfChanged();
    }

    /// <summary>The Activity's filter or sort changed (<paramref name="view"/>): it shows at once in its controls, the
    /// page is rebuilt off the caller's thread, and a hunk cut on its way is cut again with it. The sort is kept for the
    /// app.</summary>
    public void SetActivity(PrActivityView view, IPrPageHost host)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(host);
        bool sorted;
        lock (_lock)
        {
            if (view == _activityView)
                return;
            sorted = view.NewestFirst != _activityView.NewestFirst;
            _activityView = view;
            _pageWrites++;
            _dirty = true;
        }

        if (sorted)
            _saveNewestFirst(view.NewestFirst);
        RaiseIfChanged();
        if (Number is { } number && host.Api is { } api)
            RebuildActivity(view, number, api.Client);
    }

    /// <summary>The error's text in the words of the host <paramref name="kind"/> ("GitLab", "merge request"); a token
    /// never shows in it.</summary>
    public static string Message(Exception error, HostingKind kind)
    {
        ArgumentNullException.ThrowIfNull(error);
        var name = HostingStore.KindName(kind);
        return error switch
        {
            HostingError { Kind: HostingErrorKind.Unauthorized } =>
                $"{name} refused the token (revoked or expired). Reconnect in Settings › Integrations.",
            HostingError hosting => hosting.Description(name, kind.PullRequestNoun.ToLowerInvariant()),
            _ => DisplayText.RedactSecrets(error.Message),
        };
    }

    /// <summary><paramref name="files"/>, each with the threads on its path (<see cref="PrFile.Threads"/>), oldest
    /// first. A load, an optimistic thread change and files that arrive after the threads all join through
    /// here.</summary>
    public static Loadable<IReadOnlyList<PrFile>> Joined(Loadable<IReadOnlyList<PrFile>> files, Loadable<PrThreads> threads)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(threads);
        if (files.State != LoadableState.Loaded)
            return files;
        var byPath = (threads.Value?.All ?? []).GroupBy(thread => thread.Path, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);
        return Loadable<IReadOnlyList<PrFile>>.Loaded(
        [
            .. files.Value!.Select(file => file with
            {
                Threads = byPath.TryGetValue(file.Id, out var list)
                    ? [.. list.OrderBy(thread => thread.Comments.FirstOrDefault()?.CreatedAt ?? DateTimeOffset.MinValue)
                        .ThenBy(thread => thread.Id)]
                    : [],
            }),
        ]);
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
    private void SetState(Loadable<PullRequestDetail> value)
    {
        _state = value;
        _dirty = true;
        if (value.Value is { } detail && _repository is { } repository)
            Remember(detail, repository);
    }

    /// <summary>Keeps <paramref name="detail"/> as the newest of the cache, one per pull request, at most
    /// <see cref="KeptDetails"/>. Memory only: third-party content, never written to disk.</summary>
    private void Remember(PullRequestDetail detail, HostedRepository repository)
    {
        _cache.RemoveAll(entry => entry.Repository == repository && entry.Detail.Pull.Number == detail.Pull.Number);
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

    /// <summary>Another pull request: its own tab, file and boxes. The same one opened again keeps them (and the
    /// draft). Under the lock.</summary>
    private void ResetForAnother()
    {
        _tab = PrTab.Conversation;
        _selectedFile = null;
        _composer = PrComposer.Comment;
        _draft = "";
        _startsThread = false;
        _activityView = _activityView with { Filter = PrActivity.All };
        _reviewEvent = HostedReviewEvent.Approve;
        _mergeDetailsExpanded = true;
        _squashChoice = null;
        _deleteSourceBranchChoice = null;
        _ownMergeMethod = null;
        _closeSourceBranchChoice = null;
        _taskDraft = "";
        _replyDrafts = _replyDrafts.Clear();
        _threadExpanded = _threadExpanded.Clear();
        _generalReplyDrafts = _generalReplyDrafts.Clear();
        _generalExpanded = _generalExpanded.Clear();
        _editingComments = _editingComments.Clear();
        _commentEditDrafts = _commentEditDrafts.Clear();
        _quoteFocus = null;
        _suggestionBatch = _suggestionBatch.Clear();
        _inlineComposer = null;
        _inlineDraft = "";
        _actionError = null;
    }

    /// <summary>The shown files are of <paramref name="pull"/>'s head and base: a revisit or an action's reload keeps
    /// them (Azure's local diff). Under the lock.</summary>
    private bool ShowsFiles(HostedPullRequest pull) =>
        _state.Value is { } shown && shown.Pull.Number == pull.Number && shown.Pull.Head.Sha == pull.Head.Sha
        && shown.Pull.Base.Sha == pull.Base.Sha && shown.Files.Value is not null;

    /// <summary>Whether the detail shows pull request <paramref name="number"/> (loading or loaded), not another one or
    /// nothing (closed). Under the lock.</summary>
    private bool IsShowing(int number) => _number == number && _state.State != LoadableState.Idle;

    /// <summary>What a page build reads of the model now (the threads the user expanded or collapsed, the general
    /// options, the Activity view, the date format). Under the lock.</summary>
    private PageInputs Inputs(IHostingProvider client) =>
        new(client.Kind.PullRequestNoun, _threadExpanded, PrGeneralOptions.For(client, _generalExpanded), _activityView,
            _dateFormat);

    /// <summary>One load's values, taken under the lock when it starts.</summary>
    private sealed record LoadContext(
        int Number, IPrPageHost Host, PrPageApi Api, int Generation, int LoadID, CancellationToken Token,
        DateTimeOffset Now, string? RowSHA, bool Quiet, bool Rediffs, string? Settles, bool DiffsLocally, bool HeadFirst,
        HostedPullRequest? Early, (string Sha, IReadOnlyList<PrFile> Files)? Known, PageInputs PageInputs);

    /// <summary>What a Conversation page is built with besides the detail (<see cref="Paged"/>).</summary>
    private sealed record PageInputs(
        string Noun, IReadOnlyDictionary<long, bool> Expanded, PrGeneralOptions General, PrActivityView Activity,
        string? DateFormat);
}

/// <summary>The hosting kinds' rules the page uses.</summary>
public static class PrHostingKindRules
{
    extension(HostingKind kind)
    {
        /// <summary>Whether the host says if a pull request's branch merges cleanly (GitHub's <c>mergeable</c>,
        /// GitLab's merge status). Bitbucket Cloud's API has no such field; Data Center and Azure DevOps not until their
        /// clients read it.</summary>
        public bool ReportsMergeability => kind is HostingKind.GitHub or HostingKind.GitLab;

        /// <summary><c>#12</c> for an issue, the kind's <c>NumberPrefix</c> for a pull request (<c>!12</c> on
        /// GitLab).</summary>
        public string Reference(HostedItem item) => item switch
        {
            HostedItem.PullRequest pull => kind.NumberPrefix + pull.Number.ToString(System.Globalization.CultureInfo.InvariantCulture),
            _ => "#" + item.Number.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
    }
}

/// <summary>The pull request's rules the page uses.</summary>
public static class PrPullRequestRules
{
    extension(HostedPullRequest pull)
    {
        /// <summary>The head is a branch of the base's repository, not of a fork: its label's owner is the
        /// base's.</summary>
        public bool IsFromSameRepository =>
            pull.Head.Label is { } head && Owner(head) == (pull.Base.Label is { } @base ? Owner(@base) : null);

        /// <summary>Whether the local commit <paramref name="sha"/> (a full hash) is the head. Bitbucket gives an
        /// abbreviated head (12 hex digits), which matches as a prefix of at least 7 hex digits; a full head (GitHub,
        /// GitLab) only matches itself.</summary>
        public bool HeadIs(string sha)
        {
            ArgumentNullException.ThrowIfNull(sha);
            var head = pull.Head.Sha.ToLowerInvariant();
            if (head == sha.ToLowerInvariant())
                return head.Length > 0;
            return head.Length >= 7 && head.Length < sha.Length && head.All(char.IsAsciiHexDigit)
                && sha.ToLowerInvariant().StartsWith(head, StringComparison.Ordinal);
        }
    }

    /// <summary>A label's owner (<c>owner:branch</c>), as Swift's <c>split(separator: ":").first</c>: the text before
    /// the first <c>:</c>, skipping empty pieces; null for a label of only colons.</summary>
    private static string? Owner(string label) =>
        label.Split(':', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
}
