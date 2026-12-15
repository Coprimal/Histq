// The page's actions: what each one is (PullRequestAction), what it reads again after it (PrRereads), a new inline
// comment (PrNewInline), the merge and review choices' titles, and the page model's Perform: the optimistic change shown
// before the host answers, the write, the rollback on a failure, then the scoped re-read or a reload.
//
// Ported from PRDetailView.swift at 76522de (PullRequestAction 317-535 with `rereads` and `changesList`, PRRereads
// 537-551, PRNewInline 553-613, PRInlineComposer 616, the HostedMergeMethod and HostedReviewEvent extensions 619-677,
// PullRequestDetailModel.perform 1471-1909 and run 2448-2508, the PRGeneralThreadModel conformance and the inline box
// 2526-2617) and PRTimelineView.swift at 76522de (PRGeneralThreadModel's edit helpers 802-830). How the Swift types map:
// - The Swift enums with payloads are abstract records with nested sealed records; `failureTitle(of:)` is
//   FailureTitleOf, `title(on:)` TitleOn.
// - The action covers every case of the Swift enum. Writes go through IHostingProvider, whose default members refuse
//   unsent (HostingError ValidationFailed) what a provider does not offer, so a host whose client is not ported yet
//   needs no case of its own here.
// - DiffInlineComposer and DiffInlineLine are the App's diff table's: PrInlineComposer and PrInlineLine hold what the
//   model reads of them (the file, the lines' kinds and numbers).
// - Perform returns a task that ends once the write and its re-read or reload are in (never faulting).
using System.Collections.Immutable;

namespace Histq.Core;

/// <summary>What an action's re-read reads again (<see cref="PullRequestAction.Rereads"/>).</summary>
[Flags]
public enum PrRereads
{
    Comments = 1 << 0,

    /// <summary>The review threads (comments and states), with the shown pending review joined in.</summary>
    Threads = 1 << 1,

    /// <summary>The pull request's own reactions (the award bar).</summary>
    Reactions = 1 << 2,

    /// <summary>Bitbucket's Tasks, and the Activity's entries with them where the page has an Activity.</summary>
    Tasks = 1 << 3,

    /// <summary>The pull request itself (its merge state), and the merge checks where the page shows them.</summary>
    Pull = 1 << 4,
}

/// <summary>An action of the pull request page.</summary>
public abstract record PullRequestAction
{
    private PullRequestAction()
    {
    }

    /// <summary><paramref name="Sha"/>: the head the user saw when confirming; GitHub refuses the merge once the head
    /// moved. <paramref name="Options"/>: the merge box's choices where the provider takes them (GitLab's
    /// delete-source-branch); none elsewhere.</summary>
    public sealed record Merge(HostedMergeMethod Method, string Sha, HostedMergeOptions? Options = null) : PullRequestAction;

    public sealed record Review(HostedReviewEvent Event, string Body) : PullRequestAction;

    public sealed record Comment(string Body) : PullRequestAction;

    /// <summary>A new resolvable general thread (GitLab's "Start thread" of the bottom composer).</summary>
    public sealed record StartThread(string Body) : PullRequestAction;

    public sealed record SetOpen(bool Open) : PullRequestAction;

    /// <summary><paramref name="RootID"/>: the thread's root comment, the only one GitHub takes a reply to.</summary>
    public sealed record Reply(long RootID, string Body) : PullRequestAction;

    /// <summary><paramref name="Thread"/>: the thread's state, whose GraphQL node id resolving takes.</summary>
    public sealed record Resolve(HostedReviewThreadState Thread, bool Resolved) : PullRequestAction;

    /// <summary>Revokes the token's user's approval (GitLab).</summary>
    public sealed record Unapprove : PullRequestAction;

    /// <summary>A reply to or a resolve of a general thread, an edit or delete of an own comment, a reaction, or a hide,
    /// shown before the host answers (optimistic).</summary>
    public sealed record General(PrGeneralAction Action) : PullRequestAction;

    /// <summary>A new inline comment from Files changed, shown under its line and in the Conversation before the host
    /// answers (optimistic).</summary>
    public sealed record NewInline(PrNewInline Inline) : PullRequestAction;

    /// <summary>The viewer's reaction <paramref name="Kind"/> added to or removed from the pull request itself, from the
    /// award bar, shown before the host answers.</summary>
    public sealed record ItemReaction(string Kind, bool Add) : PullRequestAction;

    /// <summary>Rebases the source branch onto the target on the host, while its head is still
    /// <paramref name="Sha"/> (GitLab's merge box).</summary>
    public sealed record Rebase(string Sha) : PullRequestAction;

    /// <summary>Asks <paramref name="Users"/> to review.</summary>
    public sealed record RequestReviewers(IReadOnlyList<HostedUser> Users) : PullRequestAction;

    /// <summary>Assigns <paramref name="Users"/>; adds only.</summary>
    public sealed record AddAssignees(IReadOnlyList<HostedUser> Users) : PullRequestAction;

    /// <summary>Adds the labels named; adds only.</summary>
    public sealed record AddLabels(IReadOnlyList<string> Names) : PullRequestAction;

    /// <summary>Merges the base into the out-of-date head on the host, while the head is still <paramref name="Sha"/>
    /// (GitHub's Update branch).</summary>
    public sealed record UpdateBranch(string Sha) : PullRequestAction;

    /// <summary>Deletes the merged pull request's head branch on the host, shown gone at once.</summary>
    public sealed record DeleteBranch(string Branch) : PullRequestAction;

    /// <summary>Makes the deleted head branch again at <paramref name="Sha"/> (Restore branch), shown back at
    /// once.</summary>
    public sealed record RestoreBranch(string Branch, string Sha) : PullRequestAction;

    /// <summary>Adds a task with this text (Bitbucket's Tasks card), shown at once.</summary>
    public sealed record CreateTask(string Body) : PullRequestAction;

    /// <summary>Marks task <paramref name="Id"/> done or not, shown at once.</summary>
    public sealed record SetTask(long Id, bool Resolved) : PullRequestAction;

    /// <summary>Deletes task <paramref name="Id"/>, shown gone at once.</summary>
    public sealed record DeleteTask(long Id) : PullRequestAction;

    /// <summary>A new inline comment into the viewer's pending review ("Start a review", "Add review comment"), shown
    /// under its line as Pending at once.</summary>
    public sealed record PendingInline(PrNewInline Inline) : PullRequestAction;

    /// <summary>A reply into the pending review on the thread whose root is <paramref name="RootID"/>.</summary>
    public sealed record PendingReply(long RootID, string Body) : PullRequestAction;

    /// <summary>Finish your review: every pending comment published as one review with <paramref name="Event"/> and the
    /// summary <paramref name="Body"/>.</summary>
    public sealed record SubmitPending(HostedReviewEvent Event, string Body) : PullRequestAction;

    /// <summary>Discard review: the pending review and its comments deleted, gone at once.</summary>
    public sealed record DiscardPending : PullRequestAction;

    /// <summary>Apply suggestion: the host's suggestion <paramref name="Id"/> of review comment
    /// <paramref name="CommentID"/> committed on the source branch, shown "Applied" at once.</summary>
    public sealed record ApplySuggestion(long CommentID, long Id) : PullRequestAction;

    /// <summary>Apply suggestions: the batch committed as one on the source branch, each suggestion
    /// <c>Ids[i]</c> of review comment <c>CommentIDs[i]</c> shown "Applied" at once.</summary>
    public sealed record ApplySuggestions(IReadOnlyList<long> Ids, IReadOnlyList<long> CommentIDs) : PullRequestAction;

    public string ProgressTitle => this switch
    {
        Merge => "Merging…",
        Review => "Submitting the review…",
        Comment => "Commenting…",
        StartThread => "Starting the thread…",
        SetOpen open => open.Open ? "Reopening…" : "Closing…",
        Reply => "Replying…",
        Resolve resolve => resolve.Resolved ? "Resolving…" : "Unresolving…",
        Unapprove => "Revoking the approval…",
        General general => general.Action.ProgressTitle,
        NewInline => "Commenting…",
        ItemReaction reaction => reaction.Add ? "Adding the reaction…" : "Removing the reaction…",
        Rebase => "Rebasing the source branch…",
        RequestReviewers => "Assigning the reviewer…",
        AddAssignees => "Assigning…",
        AddLabels => "Adding the label…",
        UpdateBranch => "Updating the branch…",
        DeleteBranch => "Deleting the branch…",
        RestoreBranch => "Restoring the branch…",
        CreateTask => "Adding the task…",
        SetTask task => task.Resolved ? "Resolving the task…" : "Reopening the task…",
        DeleteTask => "Deleting the task…",
        PendingInline or PendingReply => "Adding the review comment…",
        SubmitPending => "Submitting the review…",
        DiscardPending => "Discarding the review…",
        ApplySuggestion => "Applying the suggestion…",
        _ => "Applying the suggestions…",
    };

    public string FailureTitle => this switch
    {
        Merge => "Merge failed",
        Review => "The review was not submitted",
        Comment => "The comment was not posted",
        StartThread => "The thread was not started",
        SetOpen open => open.Open ? "Reopen failed" : "Close failed",
        Reply => "The reply was not posted",
        Resolve resolve => resolve.Resolved ? "Resolve failed" : "Unresolve failed",
        Unapprove => "The approval was not revoked",
        General general => general.Action.FailureTitle,
        NewInline => "The comment was not posted",
        ItemReaction reaction => reaction.Add ? "The reaction was not added" : "The reaction was not removed",
        Rebase => "Rebase failed",
        RequestReviewers => "The reviewer was not assigned",
        AddAssignees => "The assignee was not added",
        AddLabels => "The label was not added",
        UpdateBranch => "The branch was not updated",
        DeleteBranch => "The branch was not deleted",
        RestoreBranch => "The branch was not restored",
        CreateTask => "The task was not added",
        SetTask task => task.Resolved ? "The task was not resolved" : "The task was not reopened",
        DeleteTask => "The task was not deleted",
        PendingInline or PendingReply => "The review comment was not added",
        SubmitPending => "The review was not submitted",
        DiscardPending => "The review was not discarded",
        ApplySuggestion => "The suggestion was not applied",
        _ => "The suggestions were not applied",
    };

    /// <summary>The failure's title when another pull request shows by the time it returns: it names
    /// <paramref name="number"/> (<c>#12</c>, <c>!12</c>).</summary>
    public string FailureTitleOf(string number) => this switch
    {
        Merge => $"Merge of {number} failed",
        Review => $"The review of {number} was not submitted",
        Comment => $"The comment on {number} was not posted",
        StartThread => $"The thread on {number} was not started",
        SetOpen open => open.Open ? $"Reopen of {number} failed" : $"Close of {number} failed",
        Reply => $"The reply on {number} was not posted",
        Resolve resolve => resolve.Resolved ? $"Resolve on {number} failed" : $"Unresolve on {number} failed",
        Unapprove => $"The approval of {number} was not revoked",
        General general => general.Action.FailureTitleOf(number),
        NewInline => $"The comment on {number} was not posted",
        ItemReaction reaction => reaction.Add
            ? $"The reaction on {number} was not added"
            : $"The reaction on {number} was not removed",
        Rebase => $"Rebase of {number} failed",
        RequestReviewers => $"The reviewer of {number} was not assigned",
        AddAssignees => $"The assignee of {number} was not added",
        AddLabels => $"The label of {number} was not added",
        UpdateBranch => $"The branch of {number} was not updated",
        DeleteBranch => $"The branch of {number} was not deleted",
        RestoreBranch => $"The branch of {number} was not restored",
        CreateTask => $"The task on {number} was not added",
        SetTask task => task.Resolved ? $"The task on {number} was not resolved" : $"The task on {number} was not reopened",
        DeleteTask => $"The task on {number} was not deleted",
        PendingInline or PendingReply => $"The review comment on {number} was not added",
        SubmitPending => $"The review of {number} was not submitted",
        DiscardPending => $"The review of {number} was not discarded",
        ApplySuggestion => $"The suggestion on {number} was not applied",
        _ => $"The suggestions on {number} were not applied",
    };

    /// <summary>The timing log's word (<c>content pr 1 action merge ok</c>).</summary>
    public string TimingName => this switch
    {
        Merge merge => $"merge-{merge.Method.RawValue}",
        Review review => $"review-{review.Event.RawValue.ToLowerInvariant()}",
        Comment => "comment",
        StartThread => "start-thread",
        SetOpen open => open.Open ? "reopen" : "close",
        Reply => "reply",
        Resolve resolve => resolve.Resolved ? "resolve" : "unresolve",
        Unapprove => "unapprove",
        General general => general.Action.TimingName,
        NewInline => "new-inline-post",
        ItemReaction => "mr-react",
        Rebase => "rebase",
        RequestReviewers => "assign-reviewer",
        AddAssignees => "assign",
        AddLabels => "add-label",
        UpdateBranch => "update-branch",
        DeleteBranch => "delete-branch",
        RestoreBranch => "restore-branch",
        CreateTask => "task",
        SetTask task => task.Resolved ? "task-resolve" : "task-reopen",
        DeleteTask => "task-delete",
        PendingInline or PendingReply => "pending-comment",
        SubmitPending => "submit-review",
        DiscardPending => "discard-review",
        ApplySuggestion => "apply-suggestion",
        _ => "apply-suggestions",
    };

    /// <summary>
    /// The parts of the page the action changed, read again alone after it; null when it may change more (the pull
    /// request, its head, reviews, sidebar or pending review; GitHub makes a review for a new inline comment): the page
    /// loads again.
    /// </summary>
    public PrRereads? Rereads => this switch
    {
        Comment or StartThread => PrRereads.Comments,
        Reply => PrRereads.Threads,
        // Resolving may unblock the merge (the pull request's merge state, Azure's policies).
        Resolve => PrRereads.Threads | PrRereads.Pull,
        General general => general.Action switch
        {
            PrGeneralAction.Reply => PrRereads.Comments,
            PrGeneralAction.Resolve => PrRereads.Comments | PrRereads.Pull,
            PrGeneralAction.Edit edit when edit.Target.IsDescription => null,
            PrGeneralAction.Edit edit => Scoped(edit.Target.IsPending, edit.Target.Kind),
            PrGeneralAction.Delete delete => Scoped(delete.Target.IsPending, delete.Target.Kind),
            PrGeneralAction.Hide hide => Scoped(hide.Target.IsPending, hide.Target.Kind),
            PrGeneralAction.Unhide unhide => Scoped(unhide.Target.IsPending, unhide.Target.Kind),
            PrGeneralAction.React react => Scoped(react.Target.IsPending, react.Target.Kind),
            _ => null,
        },
        ItemReaction => PrRereads.Reactions,
        CreateTask or SetTask or DeleteTask => PrRereads.Tasks | PrRereads.Pull,
        _ => null,
    };

    /// <summary>The action may change what the PRs tab lists (its state, head, review requests): the lists are read
    /// again after it. Only the scoped re-reads leave them as they are.</summary>
    public bool ChangesList => Rereads is null;

    /// <summary>A comment's re-read: none for a pending one (the page loads again), else its id space's part.</summary>
    private static PrRereads? Scoped(bool isPending, HostedCommentKind kind) =>
        isPending ? null : kind == HostedCommentKind.General ? PrRereads.Comments : PrRereads.Threads;
}

/// <summary>A line of Files changed's diff table, as a new inline comment reads it: its kind and its old and new
/// numbers (an added line has only the new one, a removed line only the old one).</summary>
public sealed record PrInlineLine(HostedLineKind Kind, int? OldLine, int? NewLine);

/// <summary>
/// A new inline comment: the file (its <see cref="PrFile.Id"/>) and the box it was written in (put back with its text
/// when the write fails), the position the host gets, and the text.
/// </summary>
public sealed record PrNewInline(string Path, PrInlineComposer Composer, HostedInlinePosition Position, string Body)
{
    /// <summary>The comment written in <paramref name="composer"/> on <paramref name="file"/> of a patch loaded at
    /// <paramref name="headSHA"/>: the last line's numbers by its kind (an added line its new number, a removed line its
    /// old one, a context line both), the first line's the same way for a range, and the old path of a renamed
    /// file.</summary>
    public static PrNewInline From(PrInlineComposer composer, HostedPullRequestFile file, string headSHA, string body)
    {
        ArgumentNullException.ThrowIfNull(composer);
        ArgumentNullException.ThrowIfNull(file);
        static (int? Old, int? New) Numbers(PrInlineLine line) => line.Kind switch
        {
            HostedLineKind.Added => (null, line.NewLine),
            HostedLineKind.Removed => (line.OldLine, null),
            _ => (line.OldLine, line.NewLine),
        };
        var end = Numbers(composer.End);
        var start = composer.Start is { } first ? Numbers(first) : ((int? Old, int? New)?)null;
        return new(
            file.Filename, composer,
            new HostedInlinePosition(
                file.Filename, end.Old, end.New, composer.End.Kind, headSHA, file.PreviousFilename, start?.Old,
                start?.New),
            body);
    }

    /// <summary>Why <paramref name="kind"/>'s client refuses a range from <paramref name="start"/> to
    /// <paramref name="end"/> unsent (the same rule): Bitbucket takes a range on one side only (its first line needs a
    /// number on the last line's side); GitHub and GitLab take any. Null when the host takes it.</summary>
    public static string? RangeRefusal(HostingKind kind, PrInlineLine start, PrInlineLine end)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(end);
        if (kind != HostingKind.BitbucketCloud)
            return null;
        var newSide = end.Kind != HostedLineKind.Removed;
        if ((newSide ? start.NewLine : start.OldLine) is not null)
            return null;
        var lines = newSide ? "an added or unchanged" : "a removed or unchanged";
        return $"Bitbucket ranges stay on one side: start on {lines} line.";
    }

    /// <summary>The thread the comment makes, for the optimistic page: by <paramref name="viewer"/> (else "you"),
    /// dated <paramref name="now"/>, under its last line on its side, id <paramref name="id"/>.</summary>
    public HostedReviewThread? Thread(long id, HostedUser? viewer, DateTimeOffset now)
    {
        var removed = Position.LineKind == HostedLineKind.Removed;
        var line = removed ? Position.OldLine : Position.NewLine;
        // The first line's number on the last line's side, else (a removed line before an added one) its other side.
        var startLine = removed ? Position.StartOldLine ?? Position.StartNewLine : Position.StartNewLine ?? Position.StartOldLine;
        var comment = new HostedReviewComment
        {
            Id = id,
            Path = Position.Path,
            Line = line,
            OriginalLine = line,
            StartLine = startLine,
            OriginalStartLine = startLine,
            Side = removed ? "LEFT" : "RIGHT",
            Body = Body,
            User = viewer ?? new HostedUser(0, "you"),
            CreatedAt = now,
        };
        return HostedReviewThread.Group([comment], []).Unattached.FirstOrDefault();
    }
}

/// <summary>The merge methods' titles.</summary>
public static class PrMergeMethodTitles
{
    extension(HostedMergeMethod method)
    {
        /// <summary>Every method, the hosts' common three first; a client lists only its own, and a pull request may
        /// list Bitbucket's (<see cref="HostedPullRequest.AllowedMergeMethods"/>).</summary>
        public static IReadOnlyList<HostedMergeMethod> All =>
        [
            HostedMergeMethod.Merge, HostedMergeMethod.Squash, HostedMergeMethod.Rebase, HostedMergeMethod.FastForward,
            HostedMergeMethod.SquashFastForward, HostedMergeMethod.RebaseFastForward,
            HostedMergeMethod.FastForwardIfPossible,
        ];

        public string Title => method switch
        {
            HostedMergeMethod.Merge => "Merge commit",
            HostedMergeMethod.Squash => "Squash",
            HostedMergeMethod.Rebase => "Rebase",
            HostedMergeMethod.FastForward => "Fast forward",
            HostedMergeMethod.SquashFastForward => "Squash, fast-forward only",
            HostedMergeMethod.RebaseFastForward => "Rebase, fast-forward",
            _ => "Fast-forward if possible",
        };

        /// <summary>The title on <paramref name="kind"/>'s merge area: Bitbucket's rebase is "Rebase, merge"; Data
        /// Center's own names for its <c>ff-only</c>, <c>rebase-no-ff</c> and <c>rebase-ff-only</c>; Azure DevOps's for
        /// its <c>noFastForward</c>, <c>squash</c> and <c>rebase</c>.</summary>
        public string TitleOn(HostingKind kind) => (kind, method) switch
        {
            (HostingKind.AzureDevOps, HostedMergeMethod.Merge) => "Merge (no fast forward)",
            (HostingKind.AzureDevOps, HostedMergeMethod.Squash) => "Squash commit",
            (HostingKind.AzureDevOps, HostedMergeMethod.Rebase) => "Rebase and fast-forward",
            (HostingKind.BitbucketCloud, HostedMergeMethod.Rebase) => "Rebase, merge",
            (HostingKind.BitbucketDataCenter, HostedMergeMethod.FastForward) => "Fast-forward only",
            (HostingKind.BitbucketDataCenter, HostedMergeMethod.Rebase) => "Rebase and merge",
            (HostingKind.BitbucketDataCenter, HostedMergeMethod.RebaseFastForward) => "Rebase and fast-forward",
            _ => method.Title,
        };

        public string ButtonTitle => method switch
        {
            HostedMergeMethod.Squash => "Squash and Merge",
            HostedMergeMethod.Rebase => "Rebase and Merge",
            _ => "Merge",
        };
    }

}

/// <summary>The review events' titles.</summary>
public static class PrReviewEventTitles
{
    extension(HostedReviewEvent reviewEvent)
    {
        public static IReadOnlyList<HostedReviewEvent> All =>
            [HostedReviewEvent.Approve, HostedReviewEvent.RequestChanges, HostedReviewEvent.Comment];

        public string Title => reviewEvent switch
        {
            HostedReviewEvent.Approve => "Approve",
            HostedReviewEvent.RequestChanges => "Request changes",
            _ => "Comment",
        };
    }
}

public sealed partial class PullRequestPage
{
    /// <summary>The optimistic page of an action: the detail it was built from, and its comments and threads.</summary>
    private sealed record Optimistic(PullRequestDetail Shown, IReadOnlyList<HostedComment> Comments, Loadable<PrThreads> Threads);

    /// <summary>
    /// Runs <paramref name="action"/> on pull request <paramref name="number"/> (the one whose detail the user acted
    /// on), then reads again what it changed (<see cref="PullRequestAction.Rereads"/>, else the whole pull request)
    /// and, after an action without a scoped re-read, the PRs tab's lists. A failure shows above the tabs while that
    /// pull request shows; otherwise it names the number in the PRs tab (the host's action notice). The task ends once
    /// the write and its re-read or reload are in; it never faults.
    /// </summary>
    public Task Perform(PullRequestAction action, int number, IPrPageHost host, Action? afterSuccess = null)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(host);
        var api = host.Api;
        var kind = api?.Client.Kind ?? HostingKind.GitHub;
        var now = _now();
        Optimistic? optimistic = null;
        (string? Body, string? Html)? savedDescription = null, shownDescription = null;
        var needsRecut = false;
        HostedPendingReview? pending;
        string? hostKey = null;
        (int LoadID, HostedPendingReview? Pending)? pendingShown = null;
        (int LoadID, IReadOnlyList<HostedReaction> Reactions)? reactionsShown = null;
        (int LoadID, bool? Exists)? branchShown = null;
        (int LoadID, IReadOnlyList<HostedTask>? Tasks)? tasksShown = null;
        (long RootID, string Body, bool Pending)? replyTarget = null;
        (string Body, bool Thread)? composed = null;
        (PrNewInline New, bool Pending)? inline = null;
        bool clearedReply = false, clearedDraft = false;
        bool refused = false;
        string? notice = null;
        PageInputs inputs;
        lock (_lock)
        {
            if (_busy.ContainsKey(number))
                return Task.CompletedTask;
            if (api is null)
            {
                _actionError = "No account is connected for this tab.";
                _dirty = true;
                inputs = null!;
                pending = null;
            }
            else if (SuggestionRefusal(action, number, kind) is { } refusal)
            {
                // Windows: a suggestion the shown page does not show as the host will commit it is never sent; the
                // refusal shows as a failure does.
                refused = true;
                if (IsShowing(number))
                    _actionError = $"{action.FailureTitle}: {refusal}";
                else
                    notice = $"{action.FailureTitleOf(kind.Reference(new HostedItem.PullRequest(number)))}: {refusal}";
                _dirty = true;
                inputs = null!;
                pending = null;
            }
            else
            {
                var client = api.Client;
                _busy = _busy.SetItem(number, action);
                var showsIt = _number == number;
                if (showsIt)
                    _actionError = null;
                _dirty = true;
                // The viewer's pending review as shown, before an optimistic change: the write goes into it (or acts on
                // it).
                pending = showsIt ? _state.Value?.Pending : null;
                // A reply also names its thread's host key (the thread state's id): GitLab posts it to that discussion,
                // and a pending reply goes into that thread.
                long? replyRoot = action switch
                {
                    PullRequestAction.Reply reply => reply.RootID,
                    PullRequestAction.PendingReply reply => reply.RootID,
                    _ => null,
                };
                if (replyRoot is { } rootID && showsIt)
                {
                    hostKey = _state.Value?.Threads.Value?.All.FirstOrDefault(thread => thread.Id == rootID)?.State?.Id;
                    if (_state.Value?.Layout.CollapsesReplies == true)
                        _threadExpanded = _threadExpanded.SetItem(rootID, true);
                }

                // A general thread or own comment action shows at once: the shown detail's comments (and threads)
                // patched, its page rebuilt before the write; a failure puts them and the page back.
                if (action is PullRequestAction.General { Action: var general } && showsIt && _state.Value is { } shownDetail)
                {
                    // A thread just resolved takes its default (collapsed); one being unresolved stays as the user
                    // expanded it.
                    if (general is PrGeneralAction.Resolve { Resolved: true } resolved)
                        _generalExpanded = _generalExpanded.Remove(resolved.Root.Id);
                    // Where replies fold (the Activity), a thread just replied to opens, so the reply shows.
                    if (general is PrGeneralAction.Reply generalReply && shownDetail.Layout.CollapsesReplies)
                        _generalExpanded = _generalExpanded.SetItem(generalReply.Root.Id, true);
                    // A saved edit closes its editor at once; its text stays until the write is in, and a failure opens
                    // the editor again with it.
                    if (general is PrGeneralAction.Edit edited)
                        _editingComments = _editingComments.Remove(edited.Target.Key);
                    // A saved description: the page is built with it (as the host's raw text, no HTML yet).
                    var shown = shownDetail;
                    if (general is PrGeneralAction.Edit { Target.IsDescription: true } description)
                    {
                        savedDescription = (description.Body, null);
                        shownDescription = (shown.Pull.Body, shown.Pull.BodyHTML);
                        shown = shown with { Pull = shown.Pull with { Body = description.Body, BodyHTML = null } };
                    }

                    _optimisticID++;
                    // Bitbucket keeps a deleted comment that has replies, as "This comment was deleted".
                    var keepsDeleted = client.Kind == HostingKind.BitbucketCloud;
                    var reactionKinds = PrGeneralOptions.For(client, _generalExpanded).Reactions;
                    optimistic = new(
                        shown,
                        PrTimeline.Patched(shown.Comments, general, shown.Viewer, _optimisticID, now, keepsDeleted, reactionKinds),
                        PrTimeline.Patched(shown.Threads, general, keepsDeleted, reactionKinds));
                }

                // A pending comment's edit or delete changes the pending review too (its banner's count, what Finish
                // sends), at once; a failure puts it back, the reload brings the host's.
                if (action is PullRequestAction.General { Action: var pendingAction } && showsIt
                    && _state.State == LoadableState.Loaded && _state.Value!.Pending is { } review)
                {
                    var changed = pendingAction switch
                    {
                        PrGeneralAction.Edit { Target.IsPending: true } edit => review with
                        {
                            Comments =
                            [
                                .. review.Comments.Select(comment => comment.Id != edit.Target.Id ? comment
                                    : comment with { Body = edit.Body, BodyHTML = null }),
                            ],
                        },
                        PrGeneralAction.Delete { Target.IsPending: true } delete => review with
                        {
                            Comments = [.. review.Comments.Where(comment => comment.Id != delete.Target.Id)],
                        },
                        _ => review,
                    };
                    if (!changed.Equals(review))
                    {
                        pendingShown = (_state.Value.LoadID, review);
                        SetState(Loadable<PullRequestDetail>.Loaded(_state.Value with { Pending = changed }));
                    }
                }

                // A new inline comment closes its box and shows its thread under the line at once (the shown page until
                // its rebuild with the thread); its text stays with the action, and a failure opens the box again with
                // it. A pending comment, and a new inline comment GitHub routes into the pending review, shows as
                // Pending.
                inline = action switch
                {
                    PullRequestAction.NewInline newInline =>
                        (newInline.Inline, client.RoutesThroughPendingReview && pending is { IsEmpty: false }),
                    PullRequestAction.PendingInline pendingInline => (pendingInline.Inline, true),
                    _ => null,
                };
                if (inline is { } inlineAction && showsIt && _state.Value is { } inlineShown)
                {
                    var (added, isPending) = inlineAction;
                    if (_inlineComposer?.Path == added.Path)
                        _inlineComposer = null;
                    _inlineDraft = "";
                    _optimisticID++;
                    var threads = inlineShown.Threads;
                    if (threads.Value is { } loaded && added.Thread(_optimisticID, inlineShown.Viewer, now) is { } thread)
                    {
                        if (isPending)
                            thread = thread with { Comments = [.. thread.Comments.Select(comment => comment with { IsPending = true })] };
                        threads = Loadable<PrThreads>.Loaded(loaded with { Unattached = [.. loaded.Unattached, thread] });
                        if (isPending && _state.State == LoadableState.Loaded)
                        {
                            var detail = _state.Value!;
                            pendingShown = (detail.LoadID, detail.Pending);
                            if (detail.Pending is { } current)
                            {
                                SetState(Loadable<PullRequestDetail>.Loaded(detail with
                                {
                                    Pending = current with { Comments = [.. current.Comments, .. thread.Comments] },
                                }));
                            }
                        }
                    }

                    optimistic = new(inlineShown, inlineShown.Comments, threads);
                    ReplacePageLocked(
                        inlineShown.LoadID, number, inlineShown with { Threads = threads }, null,
                        inlineShown.ExcerptsPending, ref needsRecut);
                }

                // Finish and Discard take the pending comments and the banner off at once; the reload brings the
                // submitted review's.
                if (action is PullRequestAction.SubmitPending or PullRequestAction.DiscardPending && showsIt
                    && _state.State == LoadableState.Loaded && _state.Value!.HasPending)
                {
                    var shown = _state.Value;
                    var threads = shown.Threads.Value is { } loaded
                        ? Loadable<PrThreads>.Loaded(loaded.WithoutPending)
                        : shown.Threads;
                    optimistic = new(shown, shown.Comments, threads);
                    pendingShown = (shown.LoadID, shown.Pending);
                    SetState(Loadable<PullRequestDetail>.Loaded(shown with
                    {
                        Pending = new HostedPendingReview { PullRequestKey = shown.Pending?.PullRequestKey },
                    }));
                }

                // An applied suggestion shows "Applied" at once (its menu item gone); a failure puts the shown page
                // back.
                if (action is PullRequestAction.ApplySuggestion apply && showsIt && _state.Value is { } applyShown
                    && applyShown.Threads.Value is { } applyThreads)
                {
                    optimistic = new(
                        applyShown, applyShown.Comments,
                        Loadable<PrThreads>.Loaded(applyThreads.ApplyingSuggestion(apply.Id, apply.CommentID)));
                }

                // The batch likewise, and it empties at once (a failure leaves it empty: the suggestions show
                // appliable again, to batch anew).
                if (action is PullRequestAction.ApplySuggestions batch && showsIt && _state.Value is { } batchShown
                    && batchShown.Threads.Value is { } batchThreads)
                {
                    var applied = batch.Ids.Zip(batch.CommentIDs)
                        .Aggregate(batchThreads, (threads, pair) => threads.ApplyingSuggestion(pair.First, pair.Second));
                    _suggestionBatch = _suggestionBatch.Clear();
                    optimistic = new(batchShown, batchShown.Comments, Loadable<PrThreads>.Loaded(applied));
                }

                // A reply on a review thread shows at once at the end of its thread (Pending where it goes into the
                // pending review), its box cleared; and so does a comment from the comment box at the end of the page.
                // Placeholder ids, so nothing acts on them until the reload brings the host's. A failure puts the page
                // and the text back.
                replyTarget = action switch
                {
                    PullRequestAction.Reply reply =>
                        (reply.RootID, reply.Body, client.RoutesThroughPendingReview && pending is { IsEmpty: false }),
                    PullRequestAction.PendingReply reply => (reply.RootID, reply.Body, true),
                    _ => null,
                };
                if (replyTarget is { } target && optimistic is null && showsIt && _state.Value is { } replyShown
                    && replyShown.Threads.Value is { } replyThreads
                    && replyThreads.All.FirstOrDefault(thread => thread.Id == target.RootID)?.Comments.LastOrDefault() is { } last)
                {
                    _optimisticID++;
                    var reply = last with
                    {
                        Id = _optimisticID,
                        InReplyToID = target.RootID,
                        User = replyShown.Viewer ?? new HostedUser(0, "you"),
                        Body = target.Body,
                        BodyHTML = null,
                        HtmlURL = null,
                        CreatedAt = now,
                        HostKey = null,
                        AuthorAssociation = null,
                        ViewerCanEdit = false,
                        ViewerCanDelete = false,
                        ViewerCanReact = null,
                        Reactions = [],
                        Suggestions = [],
                        IsMinimized = false,
                        MinimizedReason = null,
                        IsPending = target.Pending,
                    };
                    _replyDrafts = _replyDrafts.Remove(target.RootID);
                    clearedReply = true;
                    if (target.Pending && _state.State == LoadableState.Loaded)
                    {
                        var detail = _state.Value!;
                        pendingShown = (detail.LoadID, detail.Pending);
                        if (detail.Pending is { } current)
                        {
                            SetState(Loadable<PullRequestDetail>.Loaded(detail with
                            {
                                Pending = current with { Comments = [.. current.Comments, reply] },
                            }));
                        }
                    }

                    optimistic = new(
                        replyShown, replyShown.Comments,
                        Loadable<PrThreads>.Loaded(replyThreads.Replying(reply, target.RootID)));
                }

                composed = action switch
                {
                    PullRequestAction.Comment comment => (comment.Body, false),
                    PullRequestAction.StartThread thread => (thread.Body, true),
                    _ => null,
                };
                if (composed is { } box && optimistic is null && showsIt && _state.Value is { } composedShown)
                {
                    _optimisticID++;
                    var comment = new HostedComment
                    {
                        Id = _optimisticID,
                        User = composedShown.Viewer ?? new HostedUser(0, "you"),
                        Body = box.Body,
                        CreatedAt = now,
                        Resolvable = box.Thread ? true : null,
                        Resolved = box.Thread ? false : null,
                    };
                    _draft = "";
                    clearedDraft = true;
                    optimistic = new(composedShown, [.. composedShown.Comments, comment], composedShown.Threads);
                }

                // An award bar click changes the bar at once (no HTML changes); a failure puts the reactions back as
                // they were, on the same load only.
                if (action is PullRequestAction.ItemReaction itemReaction && showsIt
                    && _state.State == LoadableState.Loaded)
                {
                    var shown = _state.Value!;
                    reactionsShown = (shown.LoadID, shown.Pull.Reactions);
                    SetState(Loadable<PullRequestDetail>.Loaded(shown with
                    {
                        Pull = shown.Pull with
                        {
                            Reactions = PrTimeline.Toggled(
                                shown.Pull.Reactions, itemReaction.Kind, itemReaction.Add, shown.ReactionKinds),
                        },
                    }));
                }

                // Delete branch and Restore branch change the merged box at once; a failure puts it back, on the same
                // load only.
                bool? branchTarget = action switch
                {
                    PullRequestAction.DeleteBranch => false,
                    PullRequestAction.RestoreBranch => true,
                    _ => null,
                };
                if (branchTarget is { } exists && showsIt && _state.State == LoadableState.Loaded)
                {
                    var shown = _state.Value!;
                    branchShown = (shown.LoadID, shown.HeadBranchExists);
                    SetState(Loadable<PullRequestDetail>.Loaded(shown with { HeadBranchExists = exists }));
                }

                // A task written shows at once in the Tasks card; a failure puts the tasks back, on the same load only.
                if (showsIt && _state.State == LoadableState.Loaded && _state.Value!.Tasks is { } taskList)
                {
                    var shown = _state.Value;
                    IReadOnlyList<HostedTask>? changed = null;
                    switch (action)
                    {
                        case PullRequestAction.CreateTask create:
                            _optimisticID++;
                            changed = [.. taskList, new HostedTask(_optimisticID, create.Body, false, shown.Viewer, now)];
                            break;
                        case PullRequestAction.SetTask set:
                            changed = [.. taskList.Select(task => task.Id == set.Id ? task with { IsResolved = set.Resolved } : task)];
                            break;
                        case PullRequestAction.DeleteTask delete:
                            changed = [.. taskList.Where(task => task.Id != delete.Id)];
                            break;
                    }

                    if (changed is not null)
                    {
                        tasksShown = (shown.LoadID, taskList);
                        SetState(Loadable<PullRequestDetail>.Loaded(shown with { Tasks = changed }));
                    }
                }

                inputs = Inputs(client);
            }
        }

        RaiseIfChanged();
        if (notice is not null)
            host.ShowActionNotice(notice);
        if (api is null || refused)
            return Task.CompletedTask;
        if (needsRecut)
            RecutIfNeeded(number, api.Client);
        // "#12 Merging" in the footer.
        var reference = kind.Reference(new HostedItem.PullRequest(number));
        var endOperation = _beginOperation($"{reference} {action.ProgressTitle[..^1]}");
        var context = new ActionContext(
            action, number, host, api, pending, hostKey, optimistic, savedDescription, shownDescription, pendingShown,
            reactionsShown, branchShown, tasksShown, replyTarget, composed, inline, clearedReply, clearedDraft, inputs,
            endOperation, afterSuccess);
        return Task.Run(() => RunActionAsync(context));
    }

    /// <summary>One <see cref="Perform"/>'s values, taken under the lock when it starts.</summary>
    private sealed record ActionContext(
        PullRequestAction Action, int Number, IPrPageHost Host, PrPageApi Api, HostedPendingReview? Pending,
        string? HostKey, Optimistic? Optimistic, (string? Body, string? Html)? SavedDescription,
        (string? Body, string? Html)? ShownDescription, (int LoadID, HostedPendingReview? Pending)? PendingShown,
        (int LoadID, IReadOnlyList<HostedReaction> Reactions)? ReactionsShown, (int LoadID, bool? Exists)? BranchShown,
        (int LoadID, IReadOnlyList<HostedTask>? Tasks)? TasksShown, (long RootID, string Body, bool Pending)? ReplyTarget,
        (string Body, bool Thread)? Composed, (PrNewInline New, bool Pending)? Inline, bool ClearedReply, bool ClearedDraft,
        PageInputs Inputs, Action EndOperation, Action? AfterSuccess);

    /// <summary>Perform's run off the caller's thread: the optimistic page, the write, then the rollback or the re-read
    /// or reload.</summary>
    private async Task RunActionAsync(ActionContext c)
    {
        var (action, number, client) = (c.Action, c.Number, c.Api.Client);
        var kind = client.Kind;
        if (c.Optimistic is { } optimistic)
        {
            // A page that cannot be built shows no optimistic change: the write and its cleanup still run.
            try
            {
                var page = Paged(optimistic.Shown, optimistic.Comments, optimistic.Threads, c.Inputs);
                ReplacePage(optimistic.Shown.LoadID, number, page, c.SavedDescription, optimistic.Shown.ExcerptsPending, client);
            }
            catch (Exception unbuilt)
            {
                System.Diagnostics.Trace.WriteLine($"Histq: the pull request's optimistic page was not built: {unbuilt.GetType().Name}");
            }
        }

        var error = await RunAsync(action, c.HostKey, client, c.Api.Repository, number, c.Pending).ConfigureAwait(false);
        c.EndOperation();
        bool showing;
        lock (_lock)
        {
            _busy = _busy.Remove(number);
            showing = IsShowing(number);
            _dirty = true;
        }

        if (error is not null)
        {
            if (c.Optimistic is { } shown)
            {
                ReplacePage(
                    shown.Shown.LoadID, number, shown.Shown, c.ShownDescription, shown.Shown.ExcerptsPending, client);
            }

            var message = Message(error, kind);
            if (action is PullRequestAction.General { Action: var general })
                message = PrGeneralAction.WithPermissionHint(message, general, error, kind);
            lock (_lock)
            {
                RollBack(c);
                if (showing)
                {
                    _actionError = $"{action.FailureTitle}: {message}";
                }
                else
                {
                    // Its kept detail may hold the optimistic change the failure could not put back.
                    _cache.RemoveAll(entry => entry.Detail.Pull.Number == number);
                }

                _dirty = true;
            }

            RaiseIfChanged();
            if (!showing)
                c.Host.ShowActionNotice($"{action.FailureTitleOf(kind.Reference(new HostedItem.PullRequest(number)))}: {message}");
            // The head moved since the user reviewed it: show the new one, so they review it before merging.
            if (error is HostingError { Kind: HostingErrorKind.HeadChanged })
            {
                c.Host.RefreshLists();
                if (showing)
                    await Load(number, c.Host, quiet: true, settles: action.TimingName).Completed.ConfigureAwait(false);
            }

            // A submit may fail after its comments were published (GitLab's approve or summary after `bulk_publish`):
            // the host's state shows, not the rolled-back Pending.
            if (action is PullRequestAction.SubmitPending && showing)
                await Load(number, c.Host, quiet: true, settles: action.TimingName).Completed.ConfigureAwait(false);
            return;
        }

        lock (_lock)
            Settle(c, showing);
        RaiseIfChanged();
        c.AfterSuccess?.Invoke();
        if (action.ChangesList)
            c.Host.RefreshLists();
        if (showing)
        {
            // A reply that went into the pending review changed it too: the page loads again. Only the parts the action
            // changed are read again, unless a load is still on its way (its reads may predate the write).
            var pends = c.ReplyTarget?.Pending == true;
            bool scoped;
            lock (_lock)
            {
                scoped = action.Rereads is not null && !pends && _state.State == LoadableState.Loaded
                    && _state.Value!.Pull.Number == number && _state.Value.LoadID == _loadCount;
            }

            if (scoped)
                await Reread(action.Rereads!.Value, number, c.Host, action.TimingName).ConfigureAwait(false);
            else
                await Load(number, c.Host, quiet: true, settles: action.TimingName).Completed.ConfigureAwait(false);
        }
        else
        {
            // Its kept detail is from before the action.
            lock (_lock)
                _cache.RemoveAll(entry => entry.Detail.Pull.Number == number);
        }
    }

    /// <summary>A failed action's optimistic changes put back where the detail is still the load they changed, and
    /// the boxes' text back unless another was typed meanwhile. Under the lock.</summary>
    private void RollBack(ActionContext c)
    {
        var number = c.Number;
        var showsIt = _number == number;
        PullRequestDetail? Same(int loadID) =>
            showsIt && _state.State == LoadableState.Loaded && _state.Value!.LoadID == loadID ? _state.Value : null;
        if (c.ReactionsShown is { } reactions && Same(reactions.LoadID) is { } a)
            SetState(Loadable<PullRequestDetail>.Loaded(a with { Pull = a.Pull with { Reactions = reactions.Reactions } }));
        if (c.BranchShown is { } branch && Same(branch.LoadID) is { } b)
            SetState(Loadable<PullRequestDetail>.Loaded(b with { HeadBranchExists = branch.Exists }));
        if (c.TasksShown is { } tasks && Same(tasks.LoadID) is { } t)
            SetState(Loadable<PullRequestDetail>.Loaded(t with { Tasks = tasks.Tasks }));
        // The new task's text comes back, unless another one was typed meanwhile; so do an optimistic reply's and
        // comment's.
        if (c.Action is PullRequestAction.CreateTask create && showsIt && _taskDraft.Length == 0)
            _taskDraft = create.Body;
        if (c.ReplyTarget is { } reply && c.ClearedReply && showsIt
            && _replyDrafts.GetValueOrDefault(reply.RootID, "").Length == 0)
        {
            _replyDrafts = _replyDrafts.SetItem(reply.RootID, reply.Body);
        }

        if (c.Composed is { } composed && c.ClearedDraft && showsIt && _draft.Length == 0)
            _draft = composed.Body;
        if (c.Action is PullRequestAction.General { Action: PrGeneralAction.Edit edit } && showsIt)
            ReopenEditLocked(edit.Target.Key, edit.Body);
        // The box comes back with the text, unless another one was opened meanwhile.
        if (c.Inline is { } inline && showsIt && _inlineComposer is null)
        {
            _inlineComposer = inline.New.Composer;
            _inlineDraft = inline.New.Body;
        }

        if (c.PendingShown is { } pending && Same(pending.LoadID) is { } p)
            SetState(Loadable<PullRequestDetail>.Loaded(p with { Pending = pending.Pending }));
    }

    /// <summary>A written action's boxes cleared and its result shown at once. Under the lock.</summary>
    private void Settle(ActionContext c, bool showing)
    {
        var number = c.Number;
        var showsIt = _number == number;
        switch (c.Action)
        {
            case PullRequestAction.Comment or PullRequestAction.StartThread:
                if (showsIt && !c.ClearedDraft)
                    _draft = "";
                break;
            // The header's Approve and Request changes send no text: the box keeps what is typed in it.
            case PullRequestAction.Review review:
                if (showsIt && review.Body.Length > 0)
                    _draft = "";
                break;
            case PullRequestAction.Reply reply:
                if (showsIt && !c.ClearedReply)
                    _replyDrafts = _replyDrafts.Remove(reply.RootID);
                break;
            case PullRequestAction.PendingReply reply:
                if (showsIt && !c.ClearedReply)
                    _replyDrafts = _replyDrafts.Remove(reply.RootID);
                break;
            case PullRequestAction.SubmitPending:
                if (showsIt)
                {
                    _draft = "";
                    _composer = PrComposer.Comment;
                }

                break;
            case PullRequestAction.Resolve resolve:
                // A thread just resolved collapses at once, and the reload builds it collapsed; one just unresolved
                // stays as the user expanded it.
                if (resolve.Resolved && showsIt
                    && _state.Value?.Threads.Value?.All.FirstOrDefault(thread => thread.State?.Id == resolve.Thread.Id) is { } root)
                {
                    _threadExpanded = _threadExpanded.SetItem(root.Id, false);
                }

                break;
            case PullRequestAction.General general:
                if (general.Action is PrGeneralAction.Reply generalReply && showsIt)
                    _generalReplyDrafts = _generalReplyDrafts.Remove(generalReply.Root.Id);
                if (general.Action is PrGeneralAction.Edit edit && showsIt)
                    SavedEditLocked(edit.Target.Key);
                break;
            case PullRequestAction.Merge or PullRequestAction.SetOpen:
                // The result shows at once (pill, Actions box); the reload below confirms it and, since it bumps the
                // generation, drops an older load's answer that would bring the old state back.
                if (showing && _state.State == LoadableState.Loaded && _state.Value!.Pull.Number == number)
                {
                    var shown = _state.Value;
                    var pull = c.Action is PullRequestAction.SetOpen open
                        ? shown.Pull with { State = open.Open ? "open" : "closed" }
                        : shown.Pull with { State = "closed", Merged = true, MergedAt = _now() };
                    SetState(Loadable<PullRequestDetail>.Loaded(shown with { Pull = pull }));
                }

                break;
        }
    }

    /// <summary>The write itself; <paramref name="pending"/>: the viewer's pending review as shown, which a new inline
    /// comment, a reply and a review go into on a host that routes through it (GitHub). The error, or null.</summary>
    private static async Task<Exception?> RunAsync(
        PullRequestAction action, string? hostKey, IHostingProvider client, HostedRepository repository, int number,
        HostedPendingReview? pending)
    {
        HostedItem item = new HostedItem.PullRequest(number);
        try
        {
            switch (action)
            {
                case PullRequestAction.Merge merge:
                    await client.MergeAsync(number, repository, merge.Method, merge.Sha, merge.Options ?? new HostedMergeOptions())
                        .ConfigureAwait(false);
                    break;
                case PullRequestAction.Review review:
                    await client.ReviewAsync(
                        number, repository, review.Event, review.Body.Length == 0 ? null : review.Body, pending)
                        .ConfigureAwait(false);
                    break;
                case PullRequestAction.Comment comment:
                    await client.CommentAsync(item, repository, comment.Body).ConfigureAwait(false);
                    break;
                case PullRequestAction.StartThread thread:
                    await client.StartThreadAsync(item, repository, thread.Body).ConfigureAwait(false);
                    break;
                case PullRequestAction.SetOpen open:
                    await client.SetOpenAsync(open.Open, item, repository).ConfigureAwait(false);
                    break;
                case PullRequestAction.Reply reply:
                    await client.ReplyAsync(new HostedThreadRef(reply.RootID, hostKey), number, repository, reply.Body, pending)
                        .ConfigureAwait(false);
                    break;
                case PullRequestAction.Resolve resolve:
                    await client.SetReviewThreadAsync(resolve.Thread, resolve.Resolved).ConfigureAwait(false);
                    break;
                case PullRequestAction.Unapprove:
                    await client.UnapproveAsync(number, repository).ConfigureAwait(false);
                    break;
                case PullRequestAction.General general:
                    await general.Action.RunAsync(client, item, repository).ConfigureAwait(false);
                    break;
                case PullRequestAction.NewInline newInline:
                    await client.CreateInlineCommentAsync(
                        newInline.Inline.Position, number, repository, newInline.Inline.Body, pending).ConfigureAwait(false);
                    break;
                case PullRequestAction.ItemReaction { Add: true } reaction:
                    await client.AddItemReactionAsync(reaction.Kind, item, repository).ConfigureAwait(false);
                    break;
                case PullRequestAction.ItemReaction reaction:
                    await client.RemoveItemReactionAsync(reaction.Kind, item, repository).ConfigureAwait(false);
                    break;
                case PullRequestAction.Rebase rebase:
                    await client.RebaseSourceBranchAsync(number, repository, rebase.Sha).ConfigureAwait(false);
                    break;
                case PullRequestAction.RequestReviewers request:
                    await client.RequestReviewersAsync(request.Users, number, repository).ConfigureAwait(false);
                    break;
                case PullRequestAction.AddAssignees assign:
                    await client.AddAssigneesAsync(assign.Users, item, repository).ConfigureAwait(false);
                    break;
                case PullRequestAction.AddLabels labels:
                    await client.AddLabelsAsync(labels.Names, item, repository).ConfigureAwait(false);
                    break;
                case PullRequestAction.UpdateBranch update:
                    await client.UpdateBranchAsync(number, repository, update.Sha).ConfigureAwait(false);
                    break;
                case PullRequestAction.DeleteBranch delete:
                    await client.DeleteHeadBranchAsync(delete.Branch, repository).ConfigureAwait(false);
                    break;
                case PullRequestAction.RestoreBranch restore:
                    await client.RestoreHeadBranchAsync(restore.Branch, restore.Sha, repository).ConfigureAwait(false);
                    break;
                case PullRequestAction.CreateTask create:
                    await client.CreateTaskAsync(number, repository, create.Body).ConfigureAwait(false);
                    break;
                case PullRequestAction.SetTask set:
                    await client.SetTaskAsync(set.Id, set.Resolved, number, repository).ConfigureAwait(false);
                    break;
                case PullRequestAction.DeleteTask delete:
                    await client.DeleteTaskAsync(delete.Id, number, repository).ConfigureAwait(false);
                    break;
                case PullRequestAction.PendingInline pendingInline:
                    await client.AddPendingCommentAsync(
                        new HostedPendingTarget.Line(pendingInline.Inline.Position), pending ?? new HostedPendingReview(),
                        number, repository, pendingInline.Inline.Body).ConfigureAwait(false);
                    break;
                case PullRequestAction.PendingReply pendingReply:
                    await client.AddPendingCommentAsync(
                        new HostedPendingTarget.Reply(new HostedThreadRef(pendingReply.RootID, hostKey)),
                        pending ?? new HostedPendingReview(), number, repository, pendingReply.Body).ConfigureAwait(false);
                    break;
                case PullRequestAction.SubmitPending submit:
                    await client.SubmitPendingReviewAsync(
                        pending ?? new HostedPendingReview(), number, repository, submit.Event,
                        submit.Body.Length == 0 ? null : submit.Body).ConfigureAwait(false);
                    break;
                case PullRequestAction.DiscardPending:
                    await client.DiscardPendingReviewAsync(pending ?? new HostedPendingReview(), number, repository)
                        .ConfigureAwait(false);
                    break;
                case PullRequestAction.ApplySuggestion apply:
                    await client.ApplySuggestionAsync(apply.Id, repository).ConfigureAwait(false);
                    break;
                case PullRequestAction.ApplySuggestions batch:
                    await client.ApplySuggestionsAsync(batch.Ids, repository).ConfigureAwait(false);
                    break;
            }

            return null;
        }
        catch (Exception error)
        {
            return error;
        }
    }

    /// <summary><see cref="ReplacePage"/> under the lock: false when the detail is no longer load
    /// <paramref name="loadID"/> of <paramref name="number"/>; <paramref name="needsRecut"/> set when it went in (the
    /// caller recuts once out of the lock).</summary>
    private bool ReplacePageLocked(
        int loadID, int number, PullRequestDetail paged, (string? Body, string? Html)? description, bool excerptsPending,
        ref bool needsRecut)
    {
        if (_number != number || _state.State != LoadableState.Loaded || _state.Value!.LoadID != loadID)
            return false;
        var detail = Repaged(_state.Value, paged);
        if (description is { } text)
            detail = detail with { Pull = detail.Pull with { Body = text.Body, BodyHTML = text.Html } };
        if (excerptsPending)
            detail = detail with { ExcerptsPending = true };
        _pageWrites++;
        SetState(Loadable<PullRequestDetail>.Loaded(detail));
        needsRecut = true;
        return true;
    }

    // The general threads (the Swift PRGeneralThreadModel) and the inline box

    /// <summary>Whether an action runs on pull request <paramref name="number"/>.</summary>
    public bool IsBusy(int number)
    {
        lock (_lock)
            return _busy.ContainsKey(number);
    }

    /// <summary>The general thread action running on pull request <paramref name="number"/>, if one is.</summary>
    public PrGeneralAction? RunningGeneral(int number)
    {
        lock (_lock)
            return _busy.GetValueOrDefault(number) is PullRequestAction.General general ? general.Action : null;
    }

    public Task Perform(PrGeneralAction action, int number, IPrPageHost host) =>
        Perform(new PullRequestAction.General(action), number, host);

    /// <summary>Apply suggestion on <paramref name="target"/>'s suggestion.</summary>
    public Task ApplySuggestion(PrCommentTarget target, int number, IPrPageHost host)
    {
        ArgumentNullException.ThrowIfNull(target);
        return target.Suggestion is PrCommentSuggestion.Apply apply
            ? Perform(new PullRequestAction.ApplySuggestion(target.Id, apply.Id), number, host)
            : Task.CompletedTask;
    }

    /// <summary>"Add suggestion to batch" / "Remove from batch" on <paramref name="target"/>'s suggestion (no
    /// network).</summary>
    public void ToggleBatch(PrCommentTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.Suggestion is not PrCommentSuggestion.Apply apply)
            return;
        lock (_lock)
        {
            var batched = _suggestionBatch.ContainsKey(apply.Id);
            // Windows: only one the shown page shows as the host will commit it goes in; any comes out.
            if (!batched && (_number is not { } number || !ShowsAsCommitted(number, target.Id, apply.Id)))
                return;
            _suggestionBatch = batched
                ? _suggestionBatch.Remove(apply.Id)
                : _suggestionBatch.SetItem(apply.Id, target.Id);
            _dirty = true;
        }

        RaiseIfChanged();
    }

    /// <summary>Windows: why <paramref name="action"/> (Apply suggestion, Apply suggestions) on pull request
    /// <paramref name="number"/> is refused before any request: one of its suggestions is not on the shown page as
    /// appliable, unapplied and showing as the host will commit it (<see cref="ShowsAsCommitted"/>); those leave the
    /// batch. Null for any other action, or when every one is. Under the lock.</summary>
    private string? SuggestionRefusal(PullRequestAction action, int number, HostingKind kind)
    {
        (IReadOnlyList<long> Ids, IReadOnlyList<long> CommentIDs)? pairs = action switch
        {
            PullRequestAction.ApplySuggestion apply => ([apply.Id], [apply.CommentID]),
            PullRequestAction.ApplySuggestions batch => (batch.Ids, batch.CommentIDs),
            _ => null,
        };
        if (pairs is not var (ids, commentIDs))
            return null;
        var failing = ids.Count != commentIDs.Count
            ? ids
            : [.. ids.Zip(commentIDs).Where(pair => !ShowsAsCommitted(number, pair.Second, pair.First)).Select(pair => pair.First)];
        if (failing.Count == 0)
            return null;
        _suggestionBatch = _suggestionBatch.RemoveRange(failing);
        var host = HostingStore.KindName(kind);
        return $"a suggestion does not show here as {host} would commit it. Apply it on {host} instead.";
    }

    /// <summary>Windows: whether the shown page (pull request <paramref name="number"/>) has review comment
    /// <paramref name="commentID"/> with host suggestion <paramref name="id"/>, appliable, not applied, and showing as
    /// the host will commit it (SuggestionGate.MayApply). Under the lock.</summary>
    private bool ShowsAsCommitted(int number, long commentID, long id)
    {
        if (_number != number || _state.Value?.Threads.Value is not { } threads)
            return false;
        var comment = threads.All.SelectMany(thread => thread.Comments).FirstOrDefault(each => each.Id == commentID);
        if (comment is null)
            return false;
        for (var index = 0; index < comment.Suggestions.Count; index++)
        {
            if (comment.Suggestions[index] is { } suggestion && suggestion.Id == id)
                return suggestion is { Appliable: true, Applied: false } && SuggestionGate.MayApply(comment, index);
        }

        return false;
    }

    /// <summary>"Apply suggestions (N)": the batch, as one commit.</summary>
    public Task ApplyBatch(int number, IPrPageHost host)
    {
        var batch = SuggestionBatch.OrderBy(entry => entry.Key).ToList();
        return batch.Count == 0
            ? Task.CompletedTask
            : Perform(
                new PullRequestAction.ApplySuggestions([.. batch.Select(entry => entry.Key)], [.. batch.Select(entry => entry.Value)]),
                number, host);
    }

    /// <summary>Quote reply: <paramref name="target"/>'s raw text quoted into its box (the thread's reply box, the
    /// general thread's, or the comment box), which opens and takes the focus; the box's new text, or null without a
    /// Quote reply.</summary>
    public string? Quote(PrCommentTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.Quote is not { } quote)
            return null;
        string text;
        lock (_lock)
        {
            switch (quote)
            {
                case PrQuoteTarget.Thread thread:
                    _threadExpanded = _threadExpanded.SetItem(thread.Id, true);
                    text = PrQuoteTarget.Appending(target.Body, _replyDrafts.GetValueOrDefault(thread.Id, ""));
                    _replyDrafts = _replyDrafts.SetItem(thread.Id, text);
                    break;
                case PrQuoteTarget.General general:
                    _generalExpanded = _generalExpanded.SetItem(general.Root, true);
                    text = PrQuoteTarget.Appending(target.Body, _generalReplyDrafts.GetValueOrDefault(general.Root, ""));
                    _generalReplyDrafts = _generalReplyDrafts.SetItem(general.Root, text);
                    break;
                default:
                    // A quote is a comment: the box leaves Review.
                    _composer = PrComposer.Comment;
                    text = PrQuoteTarget.Appending(target.Body, _draft);
                    _draft = text;
                    _scrollsToComposer = true;
                    break;
            }

            _quoteFocus = quote.FocusKey;
            _dirty = true;
        }

        RaiseIfChanged();
        return text;
    }

    /// <summary>Edit in a comment's menu: its editor opens in place of its body, holding its raw markdown.</summary>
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

    /// <summary>Cancel in the editor: it closes, its text goes.</summary>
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

    /// <summary>A saved edit is in: its text goes, unless the user opened the editor again meanwhile. Under the
    /// lock.</summary>
    private void SavedEditLocked(string key)
    {
        if (!_editingComments.Contains(key))
            _commentEditDrafts = _commentEditDrafts.Remove(key);
    }

    /// <summary>A saved edit failed: its editor opens again with <paramref name="body"/>, the text the user saved (one
    /// the user opened again meanwhile keeps its text). Under the lock.</summary>
    private void ReopenEditLocked(string key, string body)
    {
        if (_editingComments.Contains(key))
            return;
        _editingComments = _editingComments.Add(key);
        _commentEditDrafts = _commentEditDrafts.SetItem(key, body);
    }

    /// <summary>A "+" click in Files changed (its table already shows the box): the box is kept here, so a reload keeps
    /// it; its text moves with it.</summary>
    public void OpenInline(PrInlineComposer composer)
    {
        ArgumentNullException.ThrowIfNull(composer);
        lock (_lock)
        {
            _inlineComposer = composer;
            _dirty = true;
        }

        RaiseIfChanged();
    }

    /// <summary>Cancel: the box and its text go.</summary>
    public void CancelInline()
    {
        lock (_lock)
        {
            _inlineComposer = null;
            _inlineDraft = "";
            _dirty = true;
        }

        RaiseIfChanged();
    }

    /// <summary>Comment: <paramref name="body"/> posted at the box's line(s) of <paramref name="file"/>, on the head the
    /// shown patch was loaded at (shown at once); with <paramref name="pending"/>, into the pending review (Start a
    /// review, Add review comment).</summary>
    public Task PostInline(string body, PrFile file, PullRequestDetail detail, IPrPageHost host, bool pending = false)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(detail);
        PrInlineComposer? open;
        int? number;
        lock (_lock)
            (open, number) = (_inlineComposer, _number);
        if (open is null || open.Path != file.Id || number is not { } shown || body.Length == 0)
            return Task.CompletedTask;
        var added = PrNewInline.From(open, file.File, detail.Pull.Head.Sha, body);
        return Perform(
            pending ? new PullRequestAction.PendingInline(added) : new PullRequestAction.NewInline(added), shown, host);
    }

    /// <summary>Finish your review: the Conversation's comment box in Review mode, focused; its Submit Review publishes
    /// the pending review.</summary>
    public void FinishReview()
    {
        lock (_lock)
        {
            _tab = PrTab.Conversation;
            _composer = PrComposer.Review;
            _quoteFocus = new PrQuoteTarget.Composer().FocusKey;
            _scrollsToComposer = true;
            _dirty = true;
        }

        RaiseIfChanged();
    }
}
