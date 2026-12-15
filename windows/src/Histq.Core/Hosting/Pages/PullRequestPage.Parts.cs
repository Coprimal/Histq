// The page model's reads: the fetch (every read of the Conversation started at once, then a serial tail: the member
// roles, the merged branch's existence), the parts beside it (commits, files, checks; then the head's checks,
// Bitbucket's reports, Azure's local diff and GitHub's mergeable re-poll), an action's scoped re-read, the hunk cut, and
// the one place a Conversation page is built (Paged).
//
// Ported from PRDetailView.swift at 76522de (PullRequestDetailModel.load 1000-1254, reread 1271-1379, pollMergeable 1420,
// cutHunks/recutIfNeeded/hunkPage/replacePage/page 1912-2036, rebuildActivity 2078, fetch 2115-2240, reread's reads
// 2259-2297, the parts 2299-2360, fetchPull/part 2401-2416). The Swift `async let` group is every Task started before the
// first await, in the Swift order; the task group of the parts is a list of running tasks drained with Task.WhenAny,
// whose tasks finished while the fetch ran wait there until it returned, as in the Swift group.
namespace Histq.Core;

public sealed partial class PullRequestPage
{
    /// <summary>The hosts whose diff threads come without their hunks: the page cuts them from the Files part's patches
    /// (<see cref="PrThreads.CuttingHunks"/>), so the Conversation never waits for the diff.</summary>
    private static readonly HashSet<HostingKind> HunkCutKinds =
        [HostingKind.GitLab, HostingKind.BitbucketCloud, HostingKind.BitbucketDataCenter];

    /// <summary>A part the Conversation does not need, read beside it.</summary>
    private abstract record Part
    {
        public sealed record Commits(Loadable<IReadOnlyList<HostedCommit>> Value) : Part;

        public sealed record Files(Loadable<IReadOnlyList<PrFile>> Value) : Part;

        /// <summary>The check runs of head <paramref name="Sha"/>.</summary>
        public sealed record Checks(string Sha, Loadable<IReadOnlyList<HostedCheckRun>> Value) : Part;

        /// <summary>The reports on head <paramref name="Sha"/> (Bitbucket's).</summary>
        public sealed record Reports(string Sha, Loadable<IReadOnlyList<HostedReport>> Value) : Part;

        /// <summary>Azure's files, diffed from <paramref name="Head"/> and <paramref name="Base"/>: the files only when
        /// the pull request has those.</summary>
        public sealed record LocalFiles(string Head, string Base, Loadable<IReadOnlyList<PrFile>> Value) : Part;
    }

    /// <summary>What an action's re-read read: idle for each part it did not read.</summary>
    private sealed record RereadResult(
        Loadable<HostedPullRequest> Pull, Loadable<IReadOnlyList<HostedComment>> Comments,
        Loadable<IReadOnlyList<HostedReviewComment>> Published, Loadable<IReadOnlyList<HostedReviewThreadState>> States,
        Loadable<IReadOnlyList<HostedReaction>> Reactions, Loadable<IReadOnlyList<HostedTask>> Tasks,
        Loadable<IReadOnlyList<HostedTimelineEvent>> Events, Loadable<IReadOnlyList<HostedMergeCheck>> MergeChecks);

    // The load

    /// <summary>The load's run: the parts beside the fetch, the fetch, then each part as it arrives into the detail as
    /// it is now (the re-poll may have replaced its pull).</summary>
    private async Task RunLoadAsync(LoadContext c, TaskCompletionSource conversation)
    {
        var (client, repository) = (c.Api.Client, c.Api.Repository);
        var running = new List<Task<Part?>>();
        // Commits, files and checks load beside the Conversation's parts and fill in as each arrives; the checks start
        // with the row's head, asked again below only when the pull request's is another one.
        if (!c.HeadFirst)
        {
            running.Add(FetchCommitsAsync(client, repository, c.Number, c.Token));
            if (!c.DiffsLocally)
                running.Add(FetchFilesAsync(client, repository, c.Number, c.Token));
            if (c.RowSHA is { } rowSHA)
                running.Add(FetchChecksAsync(client, repository, rowSHA, c.Token));
            if (c.Early is { } early)
                running.Add(FetchLocalFilesAsync(early, c.Api.Remote, c.Token));
        }

        var (fetched, error) = await FetchAsync(
            client, repository, c.Number, c.LoadID, c.Now, c.Known, c.PageInputs, c.Token).ConfigureAwait(false);
        var cancelsParts = false;
        var added = new List<Func<Task<Part?>>>();
        lock (_lock)
        {
            if (c.Generation != _generation || c.Token.IsCancellationRequested)
                return;
            _reloading = false;
            if (fetched is null)
            {
                var kind = client.Kind;
                var message = Message(error!, kind);
                if (c.Quiet && _state.Value is not null)
                    _actionError = $"Could not reload the {kind.PullRequestNoun.ToLowerInvariant()}: " + message;
                else
                    SetState(Loadable<PullRequestDetail>.Failed(message));
                _dirty = true;
                cancelsParts = true;
            }
            else
            {
                var detail = fetched;
                var sha = detail.Pull.Head.Sha;
                // The shown parts of the same head, which an action's reload keeps.
                var sameHead = c.HeadFirst && _state.Value is { } current && current.Pull.Number == c.Number
                    && current.Pull.Head.Sha == sha
                    ? current
                    : null;
                if (c.HeadFirst)
                {
                    if (sameHead?.Commits.Value is null)
                        added.Add(() => FetchCommitsAsync(client, repository, c.Number, c.Token));
                    if (!c.DiffsLocally && sameHead?.Files.Value is null)
                        added.Add(() => FetchFilesAsync(client, repository, c.Number, c.Token));
                    if (sameHead?.Checks.Value is null)
                        added.Add(() => FetchChecksAsync(client, repository, sha, c.Token));
                }
                else if (sha != c.RowSHA)
                {
                    added.Add(() => FetchChecksAsync(client, repository, sha, c.Token));
                }

                if (detail.Layout.BitbucketSidebar && Has(client, HostingCapabilities.Reports)
                    && sameHead?.Reports.Value is null)
                {
                    detail = detail with { Reports = Loadable<IReadOnlyList<HostedReport>>.Loading };
                    added.Add(() => FetchReportsAsync(client, repository, sha, c.Token));
                }

                if (c.DiffsLocally)
                {
                    var pull = detail.Pull;
                    if (pull.Head.Sha.Length == 0 || pull.Base.Sha.Length == 0)
                    {
                        // Azure has not computed the merge yet: its file list, without patches.
                        added.Add(() => FetchFilesAsync(client, repository, c.Number, c.Token));
                    }
                    else if (c.Early is { } early && early.Head.Sha == sha && early.Base.Sha == pull.Base.Sha)
                    {
                        // Diffed above, from the list's same head and base.
                    }
                    else if (c.Rediffs || !ShowsFiles(pull))
                    {
                        added.Add(() => FetchLocalFilesAsync(pull, c.Api.Remote, c.Token));
                    }
                    else if (_selectedFile is null)
                    {
                        // No files part comes to pick the first file, as it does for a new diff.
                        _selectedFile = _state.Value?.Files.Value?.FirstOrDefault()?.Id;
                    }
                }

                // The parts shown for the same head stay until this load's arrive (a revisit, a reload after an
                // action), so their tabs do not go back to loading.
                if (_state.Value is { } shown && shown.Pull.Number == c.Number && shown.Pull.Head.Sha == sha)
                {
                    detail = detail with
                    {
                        Commits = shown.Commits,
                        // Hunks that wait for the files (the shown ones failed): theirs are read again, loading.
                        Files = detail.ExcerptsPending ? detail.Files : Joined(shown.Files, detail.Threads),
                        Checks = shown.Checks,
                        Reports = detail.Reports.Value is null && shown.Reports.Value is not null
                            ? shown.Reports
                            : detail.Reports,
                    };
                }

                SetState(Loadable<PullRequestDetail>.Loaded(detail));
            }
        }

        RaiseIfChanged();
        conversation.TrySetResult();
        if (cancelsParts)
        {
            // The parts beside it are not needed any more (the Swift group's cancelAll); this load is still the latest,
            // so its source is cancelled for its own reads only.
            await CancelLoadAsync(c.Token).ConfigureAwait(false);
            return;
        }

        if (fetched is null)
            return;
        running.AddRange(added.Select(start => start()));
        // A host that never says whether a branch merges (Bitbucket) is not asked again.
        if (client.Kind.ReportsMergeability)
            running.Add(PollMergeableAsync(client, repository, c.Number, c.Generation, c.Token));
        while (running.Count > 0)
        {
            var done = await Task.WhenAny(running).ConfigureAwait(false);
            running.Remove(done);
            var part = await done.ConfigureAwait(false);
            var filesIn = false;
            lock (_lock)
            {
                if (c.Generation != _generation || c.Token.IsCancellationRequested)
                    return;
                if (part is null || _state.State != LoadableState.Loaded)
                    continue;
                var shown = _state.Value!;
                if (part is Part.LocalFiles local)
                {
                    // A diff of a head or base the read did not confirm (an older list's): left out.
                    if (local.Head != fetched.Pull.Head.Sha || local.Base != fetched.Pull.Base.Sha)
                        continue;
                    part = new Part.Files(local.Value);
                }

                switch (part)
                {
                    case Part.Commits commits:
                        shown = shown with { Commits = commits.Value };
                        break;
                    case Part.Files files:
                        shown = shown with { Files = Joined(files.Value, shown.Threads) };
                        var names = files.Value.Value?.Select(file => file.Id).ToList() ?? [];
                        if (_selectedFile is null || !names.Contains(_selectedFile))
                            _selectedFile = names.FirstOrDefault();
                        filesIn = true;
                        break;
                    case Part.Checks checks:
                        // The row's head, when the pull request has moved on since the list was read.
                        if (checks.Sha != shown.Pull.Head.Sha)
                            continue;
                        shown = shown with { Checks = checks.Value };
                        break;
                    case Part.Reports reports:
                        if (reports.Sha != shown.Pull.Head.Sha)
                            continue;
                        shown = shown with { Reports = reports.Value };
                        break;
                }

                if (filesIn)
                    _pageWrites++;
                SetState(Loadable<PullRequestDetail>.Loaded(shown));
            }

            RaiseIfChanged();
            if (filesIn)
                RecutIfNeeded(c.Number, client);
        }
    }

    /// <summary>
    /// The Conversation's reads, all started at once, then the serial tail (the member roles once the commenters are
    /// known, the merged branch's existence): the pull request, comments and reviews must load; every other read may
    /// fail on its own, which only leaves out what it says. <paramref name="known"/>: the files the page already shows
    /// for this pull request and the head they are of, whose patches give the threads their hunks at once when the head
    /// is the same. Never faults: a failure is the error.
    /// </summary>
    private static async Task<(PullRequestDetail? Detail, Exception? Error)> FetchAsync(
        IHostingProvider client, HostedRepository repository, int number, int loadID, DateTimeOffset now,
        (string Sha, IReadOnlyList<PrFile> Files)? known, PageInputs inputs, CancellationToken cancellationToken)
    {
        var kind = client.Kind;
        var layout = PrPageLayout.For(kind);
        HostedItem item = new HostedItem.PullRequest(number);
        // Cancelled when a required read fails, as the Swift `async let`s left behind are.
        var group = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = group.Token;
        var pullRequest = Start(() => client.PullRequestAsync(number, repository, token));
        var comments = Start(() => client.CommentsAsync(item, repository, token));
        // The Activity's history entries, only where the layout has an Activity (or GitHub's timeline events) and the
        // provider reads them; started with the comments, so a host that reads both in one request shares it.
        var readsEvents = (layout.Activity is not null || layout.TimelineEvents) && Has(client, HostingCapabilities.TimelineEvents);
        var events = readsEvents
            ? PartAsync(kind, () => client.TimelineEventsAsync(item, repository, token))
            : Idle<IReadOnlyList<HostedTimelineEvent>>();
        var reviews = Start(() => client.ReviewsAsync(number, repository, token));
        var reviewComments = PartAsync(kind, () => client.ReviewCommentsAsync(number, repository, token));
        var threadStates = PartAsync(kind, () => client.ReviewThreadStatesAsync(number, repository, token));
        // Only a provider that can revoke an approval or reply to general comments asks who the token's user is (and
        // the Comments card's Mine filter); a failure only hides the button (or draws an optimistic reply as "you").
        var asksViewer = HasAny(client, HostingCapabilities.Unapprove | HostingCapabilities.GeneralReplies)
            || layout.CommentsCard;
        var viewer = asksViewer ? ViewerAsync(client, token) : Task.FromResult<HostedUser?>(null);
        // The award bar's reactions, only where the layout has the bar and the provider reads them.
        var showsReactions = layout.ReactionBar || layout.DescriptionReactions;
        IReadOnlyList<string> barKinds = showsReactions && Has(client, HostingCapabilities.ItemReactions)
            ? client.ReactionKinds
            : [];
        var itemReactions = barKinds.Count == 0
            ? Idle<IReadOnlyList<HostedReaction>>()
            : PartAsync(kind, () => client.ItemReactionsAsync(item, repository, token));
        // The approval and merge boxes' reads, only where the layout has them.
        var boxes = layout.MergeBoxes;
        var approvals = !boxes ? Idle<HostedApprovals>() : PartAsync(kind, () => client.ApprovalsAsync(number, repository, token));
        var repositoryInfo = !boxes
            ? Idle<HostedRepositoryInfo>()
            : PartAsync(kind, () => client.RepositoryInfoAsync(repository, token));
        // The sidebar's Edit menus: who may be assigned or asked to review and the project's labels.
        var sidebar = layout.Sidebar;
        var asksCandidates = (boxes && Has(client, HostingCapabilities.ReviewRequests))
            || (sidebar && HasAny(client, HostingCapabilities.ReviewRequests | HostingCapabilities.Assignees));
        var candidates = !asksCandidates
            ? Idle<IReadOnlyList<HostedUser>>()
            : PartAsync(kind, () => client.AssignableUsersAsync(repository, token));
        var asksLabels = sidebar && Has(client, HostingCapabilities.Labels);
        var labelChoices = !asksLabels
            ? Idle<IReadOnlyList<HostedLabel>>()
            : PartAsync(kind, () => client.LabelsAsync(repository, token));
        // Bitbucket's sidebar Tasks and Merge checks; Azure DevOps's policies, in its merge area.
        var bitbucketSide = layout.BitbucketSidebar;
        var tasks = !(bitbucketSide && Has(client, HostingCapabilities.Tasks))
            ? Idle<IReadOnlyList<HostedTask>>()
            : PartAsync(kind, () => client.TasksAsync(number, repository, token));
        var mergeChecks = !((bitbucketSide || layout.MergeChecksInMergeArea) && Has(client, HostingCapabilities.MergeChecks))
            ? Idle<IReadOnlyList<HostedMergeCheck>>()
            : PartAsync(kind, () => client.MergeChecksAsync(number, repository, token));
        // GitHub's sidebar Projects and Development.
        var asksExtras = layout.GitHubSidebar && Has(client, HostingCapabilities.PullRequestExtras);
        var extras = !asksExtras
            ? Idle<HostedPullRequestExtras>()
            : PartAsync(kind, () => client.PullRequestExtrasAsync(number, repository, token));
        // The viewer's pending review, only where the layout is a host's and the provider has them.
        var readsPending = layout.Name != PrPageLayout.Default.Name && Has(client, HostingCapabilities.PendingReviews);
        var pending = !readsPending
            ? Idle<HostedPendingReview>()
            : PartAsync(kind, () => client.PendingReviewAsync(number, repository, token));
        try
        {
            var pull = await pullRequest.ConfigureAwait(false);
            var commentList = await comments.ConfigureAwait(false);
            var reviewList = await reviews.ConfigureAwait(false);
            var pendingReview = (await pending.ConfigureAwait(false)).Value;
            var threads = PrThreads.From(
                await reviewComments.ConfigureAwait(false), await threadStates.ConfigureAwait(false), reviewList,
                pendingReview, HostingStore.KindName(kind));
            var cutsHunks = HunkCutKinds.Contains(kind);
            var knownFiles = cutsHunks && known is { } shown && shown.Sha == pull.Head.Sha ? shown.Files : null;
            if (knownFiles is not null && threads.Value?.CuttingHunks(knownFiles) is { } cut)
                threads = Loadable<PrThreads>.Loaded(cut);
            var excerptsPending = cutsHunks && knownFiles is null;
            var viewerUser = await viewer.ConfigureAwait(false);
            // The badges' roles: read once the commenters are known (the author, the viewer for an optimistic reply,
            // every general and diff comment's author). A failure only leaves the roles out.
            var threadComments = (threads.Value?.All ?? []).SelectMany(thread => thread.Comments).ToList();
            IReadOnlyDictionary<long, string>? roles = null;
            if (layout.RoleBadges)
            {
                IReadOnlyList<long> ids =
                [
                    .. new[] { pull.User, viewerUser }.Concat(commentList.Select(comment => comment.User))
                        .Concat(threadComments.Select(comment => comment.User)).OfType<HostedUser>().Select(user => user.Id),
                ];
                var members = (await PartAsync(kind, () => client.MemberRolesAsync(ids, repository, token))
                    .ConfigureAwait(false)).Value;
                // A host that says each author's relation on the comment itself (GitHub's `author_association`).
                var said = commentList.Select(comment => (comment.User, comment.AuthorAssociation))
                    .Concat(reviewList.Select(review => (review.User, review.AuthorAssociation)))
                    .Concat(threadComments.Select(comment => (comment.User, comment.AuthorAssociation)));
                var merged = PrTimeline.AssociationRoles(said);
                foreach (var (id, role) in members ?? new Dictionary<long, string>())
                    merged[id] = role;
                roles = merged;
            }

            var eventList = (await events.ConfigureAwait(false)).Value;
            var reviewers = PrReviewer.Of(pull, reviewList);
            // The merged box's Delete branch / Restore branch: only a merged pull request's own branch (not a fork's)
            // of a repository the token's user may push to.
            var isMerged = pull.MergedAt is not null || pull.Merged == true;
            var readsBranch = layout.GitHubMergeBox && Has(client, HostingCapabilities.DeleteHeadBranch) && isMerged
                && pull.IsFromSameRepository && pull.ViewerCanPush == true && pull.Head.Ref != pull.Base.Ref;
            bool? headBranchExists = null;
            if (readsBranch)
            {
                var exists = await PartAsync(kind, () => client.HeadBranchExistsAsync(pull.Head.Ref, repository, token))
                    .ConfigureAwait(false);
                headBranchExists = exists.State == LoadableState.Loaded ? exists.Value : null;
            }

            var viewerApproved = viewerUser is { } me && Has(client, HostingCapabilities.Unapprove)
                && reviewers.Any(reviewer => reviewer.UserID == me.Id && reviewer.State == "APPROVED");
            var reactions = (await itemReactions.ConfigureAwait(false)).Value;
            var detail = new PullRequestDetail
            {
                LoadID = loadID,
                Now = now,
                Layout = layout,
                Pull = pull with { Reactions = reactions ?? [] },
                Comments = commentList,
                Reviews = reviewList,
                Viewer = viewerUser,
                Reviewers = reviewers,
                Commits = Loadable<IReadOnlyList<HostedCommit>>.Loading,
                Files = Loadable<IReadOnlyList<PrFile>>.Loading,
                Checks = Loadable<IReadOnlyList<HostedCheckRun>>.Loading,
                Threads = threads,
                ViewerApproved = viewerApproved,
                ReactionKinds = reactions is null ? [] : barKinds,
                Approvals = (await approvals.ConfigureAwait(false)).Value,
                RepositoryInfo = (await repositoryInfo.ConfigureAwait(false)).Value,
                ReviewerCandidates = (await candidates.ConfigureAwait(false)).Value ?? [],
                LabelChoices = (await labelChoices.ConfigureAwait(false)).Value ?? [],
                Events = eventList,
                MemberRoles = roles,
                HeadBranchExists = headBranchExists,
                Extras = (await extras.ConfigureAwait(false)).Value,
                Tasks = (await tasks.ConfigureAwait(false)).Value,
                MergeChecks = (await mergeChecks.ConfigureAwait(false)).Value,
                Pending = pendingReview,
                ExcerptsPending = excerptsPending,
            };
            return (Paged(detail, detail.Comments, detail.Threads, inputs), null);
        }
        catch (Exception error)
        {
            await group.CancelAsync().ConfigureAwait(false);
            Observe(pullRequest, comments, reviews);
            return (null, error);
        }
        finally
        {
            // Every read is in, or cancelled: the source is no longer watched.
            group.Dispose();
        }
    }

    /// <summary>Cancels the load whose token is <paramref name="token"/> while it is still the latest (outside the
    /// lock: a cancellation runs the HTTP layer's callbacks).</summary>
    private async Task CancelLoadAsync(CancellationToken token)
    {
        CancellationTokenSource? source;
        lock (_lock)
            source = _loadCts is { } cts && cts.Token == token ? cts : null;
        if (source is not null)
            await source.CancelAsync().ConfigureAwait(false);
    }

    // The parts

    private static async Task<Part?> FetchCommitsAsync(
        IHostingProvider client, HostedRepository repository, int number, CancellationToken token) =>
        new Part.Commits(await PartAsync(client.Kind, () => client.PullRequestCommitsAsync(number, repository, token))
            .ConfigureAwait(false));

    private static async Task<Part?> FetchFilesAsync(
        IHostingProvider client, HostedRepository repository, int number, CancellationToken token) =>
        new Part.Files(PrFiles(await PartAsync(client.Kind, () => client.PullRequestFilesAsync(number, repository, token))
            .ConfigureAwait(false)));

    private static async Task<Part?> FetchChecksAsync(
        IHostingProvider client, HostedRepository repository, string sha, CancellationToken token) =>
        new Part.Checks(sha, await PartAsync(client.Kind, () => client.CheckRunsAsync(sha, repository, token))
            .ConfigureAwait(false));

    private static async Task<Part?> FetchReportsAsync(
        IHostingProvider client, HostedRepository repository, string sha, CancellationToken token) =>
        new Part.Reports(sha, await PartAsync(client.Kind, () => client.ReportsAsync(sha, repository, token))
            .ConfigureAwait(false));

    /// <summary>Azure DevOps's files with their patches, diffed by the injected local diff (git's words never show:
    /// they may hold a remote's URL).</summary>
    private async Task<Part?> FetchLocalFilesAsync(HostedPullRequest pull, string remote, CancellationToken token)
    {
        Loadable<IReadOnlyList<HostedPullRequestFile>> read;
        try
        {
            read = await _localFiles(pull, remote, token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            read = Loadable<IReadOnlyList<HostedPullRequestFile>>.Failed("The files could not be diffed.");
        }

        return new Part.LocalFiles(pull.Head.Sha, pull.Base.Sha, PrFiles(read));
    }

    private static Loadable<IReadOnlyList<PrFile>> PrFiles(Loadable<IReadOnlyList<HostedPullRequestFile>> read) =>
        read.State switch
        {
            LoadableState.Loaded => Loadable<IReadOnlyList<PrFile>>.Loaded([.. read.Value!.Select(PrFile.From)]),
            LoadableState.Failed => Loadable<IReadOnlyList<PrFile>>.Failed(read.Message!),
            _ => Loadable<IReadOnlyList<PrFile>>.Idle,
        };

    /// <summary>
    /// GitHub answers <c>mergeable</c> null while it still computes whether the branch merges (right after an open or a
    /// push): asks again for the pull request alone, 1, 2 then 3 s apart, so "Checking…" clears without a reload. It
    /// runs in the load, so a newer load or Close stops it. An answer with another head than the shown one is dropped
    /// and ends it: Merge pins the head the user reviewed, and GitHub refuses it once it moved.
    /// </summary>
    private async Task<Part?> PollMergeableAsync(
        IHostingProvider client, HostedRepository repository, int number, int generation, CancellationToken token)
    {
        foreach (var seconds in new[] { 1, 2, 3 })
        {
            lock (_lock)
            {
                if (_state.State != LoadableState.Loaded || !_state.Value!.IsOpen || _state.Value.Pull.Mergeable is not null)
                    return null;
            }

            try
            {
                await _sleep(TimeSpan.FromSeconds(seconds), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return null;
            }

            lock (_lock)
            {
                if (generation != _generation || token.IsCancellationRequested)
                    return null;
            }

            // A failed read only uses up a try: the box keeps saying it checks.
            HostedPullRequest pull;
            try
            {
                pull = await client.PullRequestAsync(number, repository, token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                continue;
            }

            lock (_lock)
            {
                if (generation != _generation || token.IsCancellationRequested || _state.State != LoadableState.Loaded
                    || pull.Head.Sha != _state.Value!.Pull.Head.Sha)
                {
                    return null;
                }

                // The award bar's reactions come from their own read: the re-poll keeps them.
                var detail = _state.Value;
                _pageWrites++;
                SetState(Loadable<PullRequestDetail>.Loaded(detail with { Pull = pull with { Reactions = detail.Pull.Reactions } }));
            }

            RaiseIfChanged();
        }

        return null;
    }

    // The re-read after an action

    /// <summary>
    /// After an action that changed only <paramref name="parts"/> of the shown pull request <paramref name="number"/>:
    /// those alone are read again and put in the shown detail under a new load id, nothing else (no commits, files,
    /// checks or lists). A re-read started meanwhile reads this one's parts too; a load started meanwhile wins. A failed
    /// read keeps the shown part and says so above the tabs. A pull request read with a new head, or with a merge state
    /// still computed, loads the page again instead. The task ends once it is in (or a reload it started is).
    /// </summary>
    private Task Reread(PrRereads parts, int number, IPrPageHost host, string settles)
    {
        if (host.Api is not { } api)
            return Task.CompletedTask;
        int generation;
        PrRereads reads;
        bool mergeChecks, events;
        IReadOnlyList<string> settled;
        CancellationToken token;
        CancellationTokenSource? dropped;
        lock (_lock)
        {
            parts |= _rereading?.Parts ?? 0;
            settled = [.. _rereading?.Settles ?? [], settles];
            dropped = _rereadCts;
            _rereadCts = new CancellationTokenSource();
            token = _rereadCts.Token;
            _rereading = (parts, settled);
            generation = _generation;
            // Only what the shown page has: no award bar, no Tasks card, nothing to read for them.
            reads = parts;
            if (_state.Value is not { ReactionKinds.Count: > 0 })
                reads &= ~PrRereads.Reactions;
            if (_state.Value?.Tasks is null)
                reads &= ~PrRereads.Tasks;
            mergeChecks = _state.Value?.MergeChecks is not null;
            events = _state.Value?.Events is not null;
        }

        dropped?.Cancel();
        return Task.Run(() => RereadRunAsync(reads, number, host, api, generation, mergeChecks, events, settled, token));
    }

    private async Task RereadRunAsync(
        PrRereads reads, int number, IPrPageHost host, PrPageApi api, int generation, bool mergeChecks, bool events,
        IReadOnlyList<string> settled, CancellationToken token)
    {
        var client = api.Client;
        var read = await RereadReadsAsync(reads, client, api.Repository, number, mergeChecks, events, token)
            .ConfigureAwait(false);
        if (token.IsCancellationRequested)
            return;
        PullRequestDetail detail;
        PageInputs inputs;
        lock (_lock)
        {
            if (generation != _generation || _number != number || _state.State != LoadableState.Loaded)
            {
                _rereading = null;
                return;
            }

            detail = _state.Value!;
            inputs = Inputs(client);
        }

        if (read.Pull.Value is { } pull)
        {
            // A new head (a push meanwhile), or an open pull request's merge state GitHub still computes (its re-poll is
            // the load's): the page loads again.
            var computing = client.Kind.ReportsMergeability && pull.State == "open" && pull.Mergeable is null;
            if (pull.Head.Sha != detail.Pull.Head.Sha || computing)
            {
                lock (_lock)
                    _rereading = null;
                await Load(number, host, quiet: true, settles: settled[^1]).Completed.ConfigureAwait(false);
                return;
            }

            // The award bar's reactions come from their own read.
            detail = detail with { Pull = pull with { Reactions = detail.Pull.Reactions } };
        }

        var noun = client.Kind.PullRequestNoun;
        string? failure = null;
        if (read.Comments.State == LoadableState.Loaded)
            detail = detail with { Comments = read.Comments.Value! };
        else if (read.Comments.State == LoadableState.Failed)
            failure = read.Comments.Message;
        if (read.Published.State == LoadableState.Failed)
        {
            failure = read.Published.Message;
        }
        else if (read.Published.Value is not null)
        {
            var threads = PrThreads.From(
                read.Published, read.States, detail.Reviews, detail.Pending, HostingStore.KindName(client.Kind));
            var cutsHunks = HunkCutKinds.Contains(client.Kind);
            if (cutsHunks && detail.Files.Value is { } files && threads.Value?.CuttingHunks(files) is { } cut)
                threads = Loadable<PrThreads>.Loaded(cut);
            // Only while the files are on their way: failed ones never come to cut the hunks.
            detail = detail with { Threads = threads, ExcerptsPending = detail.Files.IsLoading && cutsHunks };
        }

        if (read.Reactions.Value is { } reactions)
            detail = detail with { Pull = detail.Pull with { Reactions = reactions } };
        if (read.Tasks.Value is { } taskList)
            detail = detail with { Tasks = taskList };
        if (read.Events.Value is { } entries)
            detail = detail with { Events = entries };
        if (read.MergeChecks.Value is { } checks)
            detail = detail with { MergeChecks = checks };
        if (detail.Layout.RoleBadges && (read.Comments.Value is not null || read.Published.Value is not null))
        {
            // New commenters' relations, as the comments say them (GitHub's `author_association`).
            var said = detail.Comments.Select(comment => (comment.User, comment.AuthorAssociation))
                .Concat((detail.Threads.Value?.All ?? []).SelectMany(thread => thread.Comments)
                    .Select(comment => (comment.User, comment.AuthorAssociation)));
            var roles = PrTimeline.AssociationRoles(said);
            foreach (var (id, role) in detail.MemberRoles ?? new Dictionary<long, string>())
                roles[id] = role;
            detail = detail with { MemberRoles = roles };
        }

        if (read.Comments.Value is not null || read.Published.Value is not null || read.Events.Value is not null)
        {
            detail = Paged(detail, detail.Comments, detail.Threads, inputs);
            if (token.IsCancellationRequested)
                return;
        }

        lock (_lock)
        {
            // Put in only over the same detail (the re-poll may have replaced its pull, its files may have come in).
            if (generation != _generation || _number != number || _state.State != LoadableState.Loaded
                || _state.Value!.LoadID != detail.LoadID)
            {
                _rereading = null;
                return;
            }

            var current = Repaged(_state.Value, detail) with
            {
                ExcerptsPending = detail.ExcerptsPending,
                MemberRoles = detail.MemberRoles,
                Pull = (read.Pull.Value is not null ? detail.Pull : _state.Value.Pull) with
                {
                    Reactions = detail.Pull.Reactions,
                },
                Tasks = detail.Tasks,
                Events = detail.Events,
                MergeChecks = detail.MergeChecks,
            };
            _loadCount++;
            _pageWrites++;
            SetState(Loadable<PullRequestDetail>.Loaded(current with { LoadID = _loadCount }));
            if (failure is not null)
                _actionError = $"Could not reload the {noun.ToLowerInvariant()}: " + failure;
        }

        RaiseIfChanged();
        // Files that came in (or failed) while the threads were read: their hunks are cut now, or their skeleton rows
        // taken away.
        RecutIfNeeded(number, client);
        lock (_lock)
            _rereading = null;
    }

    /// <summary>Reads <paramref name="parts"/> of pull request <paramref name="number"/> again, together; with the pull
    /// request, the merge checks where the page shows them; with the tasks, the Activity's entries where it shows
    /// them.</summary>
    private static async Task<RereadResult> RereadReadsAsync(
        PrRereads parts, IHostingProvider client, HostedRepository repository, int number, bool mergeChecks,
        bool events, CancellationToken token)
    {
        var kind = client.Kind;
        HostedItem item = new HostedItem.PullRequest(number);
        bool Reads(PrRereads part) => (parts & part) != 0;
        var pull = !Reads(PrRereads.Pull)
            ? Idle<HostedPullRequest>()
            : PartAsync(kind, () => client.PullRequestAsync(number, repository, token));
        var comments = !Reads(PrRereads.Comments)
            ? Idle<IReadOnlyList<HostedComment>>()
            : PartAsync(kind, () => client.CommentsAsync(item, repository, token));
        var published = !Reads(PrRereads.Threads)
            ? Idle<IReadOnlyList<HostedReviewComment>>()
            : PartAsync(kind, () => client.ReviewCommentsAsync(number, repository, token));
        var states = !Reads(PrRereads.Threads)
            ? Idle<IReadOnlyList<HostedReviewThreadState>>()
            : PartAsync(kind, () => client.ReviewThreadStatesAsync(number, repository, token));
        var reactions = !Reads(PrRereads.Reactions)
            ? Idle<IReadOnlyList<HostedReaction>>()
            : PartAsync(kind, () => client.ItemReactionsAsync(item, repository, token));
        var tasks = !Reads(PrRereads.Tasks)
            ? Idle<IReadOnlyList<HostedTask>>()
            : PartAsync(kind, () => client.TasksAsync(number, repository, token));
        var entries = !(Reads(PrRereads.Tasks) && events)
            ? Idle<IReadOnlyList<HostedTimelineEvent>>()
            : PartAsync(kind, () => client.TimelineEventsAsync(item, repository, token));
        var checks = !(Reads(PrRereads.Pull) && mergeChecks)
            ? Idle<IReadOnlyList<HostedMergeCheck>>()
            : PartAsync(kind, () => client.MergeChecksAsync(number, repository, token));
        return new(
            await pull.ConfigureAwait(false), await comments.ConfigureAwait(false), await published.ConfigureAwait(false),
            await states.ConfigureAwait(false), await reactions.ConfigureAwait(false), await tasks.ConfigureAwait(false),
            await entries.ConfigureAwait(false), await checks.ConfigureAwait(false));
    }

    // The hunk cut and the page

    /// <summary>
    /// The shown detail's Files part is in while its threads' hunks wait for it (<c>ExcerptsPending</c>): they are cut
    /// from its patches and the Conversation's page is rebuilt with them off the caller's thread. The page goes in only
    /// while the detail is still the same load and no write changed what it was built from since (<c>_pageWrites</c>);
    /// after one, the hunks are cut again from the detail as it is then. A cut starts once per load and write. Files
    /// that failed only take the skeleton rows away; with no thread waiting, nothing is rebuilt.
    /// </summary>
    private void CutHunks(int number, IHostingProvider client)
    {
        PullRequestDetail shown;
        (int LoadID, int Writes) start;
        PageInputs inputs;
        lock (_lock)
        {
            if (_state.State != LoadableState.Loaded)
                return;
            shown = _state.Value!;
            var waits = shown.Threads.Value?.All.Any(thread => thread.AwaitsHunk) ?? false;
            if (!waits)
            {
                SetState(Loadable<PullRequestDetail>.Loaded(shown with { ExcerptsPending = false }));
                start = default;
                inputs = null!;
            }
            else
            {
                start = (shown.LoadID, _pageWrites);
                if (_cutStart == start)
                    return;
                _cutStart = start;
                inputs = Inputs(client);
            }
        }

        if (inputs is null)
        {
            RaiseIfChanged();
            return;
        }

        _ = Task.Run(() =>
        {
            var cut = HunkPage(shown, inputs);
            var again = false;
            lock (_lock)
            {
                if (_number != number || _state.State != LoadableState.Loaded || _state.Value!.LoadID != start.LoadID
                    || !_state.Value.ExcerptsPending)
                {
                    return;
                }

                if (_pageWrites != start.Writes)
                {
                    again = true;
                }
                else
                {
                    var detail = Repaged(_state.Value, cut) with { ExcerptsPending = false };
                    SetState(Loadable<PullRequestDetail>.Loaded(detail));
                }
            }

            if (again)
                RecutIfNeeded(number, client);
            else
                RaiseIfChanged();
        });
    }

    /// <summary>The shown detail's threads still wait for their hunks while its files no longer load: they are cut now
    /// (<see cref="CutHunks"/>), or their skeleton rows taken away.</summary>
    private void RecutIfNeeded(int number, IHostingProvider client)
    {
        lock (_lock)
        {
            if (_number != number || _state.Value is not { ExcerptsPending: true } current || current.Files.IsLoading)
                return;
        }

        CutHunks(number, client);
    }

    /// <summary><see cref="CutHunks"/>' threads, their hunks cut from <paramref name="shown"/>'s files, and the
    /// Conversation's page with them.</summary>
    private static PullRequestDetail HunkPage(PullRequestDetail shown, PageInputs inputs)
    {
        var next = shown with { ExcerptsPending = false };
        if (shown.Files.Value is { } files && shown.Threads.Value?.CuttingHunks(files) is { } cut)
            next = next with { Threads = Loadable<PrThreads>.Loaded(cut) };
        return Paged(next, next.Comments, next.Threads, inputs);
    }

    /// <summary>
    /// Puts <paramref name="paged"/>'s comments, threads and their page in the shown detail (in one change), only while
    /// it is still load <paramref name="loadID"/> of pull request <paramref name="number"/> (a reload in between already
    /// has the host's answer), with the page's <paramref name="description"/> when it has its own (an optimistic
    /// description edit, or the one its failure puts back). The rest of the detail stays as it is now. A page built
    /// while the hunks waited waits again, and is cut again once the files no longer load.
    /// </summary>
    private bool ReplacePage(
        int loadID, int number, PullRequestDetail paged, (string? Body, string? Html)? description, bool excerptsPending,
        IHostingProvider client)
    {
        lock (_lock)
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
        }

        RaiseIfChanged();
        RecutIfNeeded(number, client);
        return true;
    }

    /// <summary>
    /// <paramref name="detail"/> with <paramref name="comments"/> and <paramref name="threads"/> instead of its own (an
    /// optimistic action's) and the Conversation's page built with them and <paramref name="inputs"/>: the one place
    /// every page is built (the load, a re-read, an action's page and its rollback, a hunk cut, an Activity change).
    /// </summary>
    private static PullRequestDetail Paged(
        PullRequestDetail detail, IReadOnlyList<HostedComment> comments, Loadable<PrThreads> threads, PageInputs inputs)
    {
        var layout = detail.Layout;
        var viewerID = detail.Viewer?.Id;
        var view = inputs.Activity;
        // The Activity of a page whose layout has one, its entries, view and commenters' roles.
        var activity = layout.Activity is { } activityLayout
            ? new PrActivityPage(activityLayout, view, detail.Events, layout.CollapsesReplies)
            {
                HeaderEdit = layout.HeaderEdit,
                HeaderDelete = layout.HeaderDelete,
                Roles = layout.RoleBadges ? detail.MemberRoles ?? new Dictionary<long, string>() : null,
                ViewerID = viewerID,
            }
            : null;
        var pull = detail.Pull;
        var page = PrTimeline.Page(
            pull.User, layout.DescriptionVerb ?? $"opened this {inputs.Noun.ToLowerInvariant()}", pull.CreatedAt,
            pull.BodyHTML, pull.Body, comments, detail.Now, detail.Reviews, threads, inputs.Expanded, inputs.General,
            activity, layout.RoleBadges ? detail.MemberRoles ?? new Dictionary<long, string>() : null,
            layout.AuthorBadgeOnly, layout.DescriptionReactions, layout.TimelineEvents ? detail.Events : null,
            layout.CommentsCard && layout.Activity is null ? PrCommentFilters.Parse(view.Filter) : null, viewerID,
            splitsDescription: layout.CommentsCard && layout.Activity is not null,
            descriptionEditable: inputs.General.EditDescription
                && PrTimeline.MayEditDescription(pull.ViewerCanEditDescription, pull.User, viewerID),
            excerptsPending: detail.ExcerptsPending, dateFormat: inputs.DateFormat);
        return detail with { Comments = comments, Threads = threads, Timeline = page };
    }

    /// <summary><paramref name="current"/> with <paramref name="paged"/>'s page parts (its comments and threads, the
    /// files joined with them, and their page).</summary>
    private static PullRequestDetail Repaged(PullRequestDetail current, PullRequestDetail paged) => current with
    {
        Comments = paged.Comments,
        Threads = paged.Threads,
        Files = Joined(current.Files, paged.Threads),
        Timeline = paged.Timeline,
    };

    /// <summary>
    /// <see cref="SetActivity"/>'s page, built from the shown detail off the caller's thread and put in while it is
    /// still the same load with no write since and the same threads and waiting hunks. Another load, an action's page
    /// or rollback, or a hunk cut landed meanwhile: built again from the detail as it is then.
    /// </summary>
    private void RebuildActivity(PrActivityView view, int number, IHostingProvider client)
    {
        PullRequestDetail shown;
        PageInputs inputs;
        int writes;
        lock (_lock)
        {
            if (_number != number || _state.State != LoadableState.Loaded
                || (_state.Value!.Layout.Activity is null && !_state.Value.Layout.CommentsCard))
            {
                return;
            }

            shown = _state.Value;
            inputs = Inputs(client) with { Activity = view };
            writes = _pageWrites;
        }

        _ = Task.Run(() =>
        {
            PullRequestDetail page;
            try
            {
                page = Paged(shown, shown.Comments, shown.Threads, inputs);
            }
            catch (Exception error)
            {
                // The shown page stays; the controls already show the new filter or sort.
                System.Diagnostics.Trace.WriteLine($"Histq: the pull request's Activity page was not built: {error.GetType().Name}");
                return;
            }

            var again = false;
            lock (_lock)
            {
                if (_activityView != view || _number != number || _state.State != LoadableState.Loaded)
                    return;
                var detail = _state.Value!;
                if (detail.LoadID != shown.LoadID || _pageWrites != writes
                    || !(detail.Threads.Value?.All ?? []).SequenceEqual(shown.Threads.Value?.All ?? [])
                    || detail.ExcerptsPending != shown.ExcerptsPending)
                {
                    again = true;
                }
                else
                {
                    SetState(Loadable<PullRequestDetail>.Loaded(Repaged(detail, page)));
                }
            }

            if (again)
                RebuildActivity(view, number, client);
            else
                RaiseIfChanged();
        });
    }

    // Helpers

    /// <summary>A read that may fail on its own: its value, or its failure in the host's words.</summary>
    internal static async Task<Loadable<T>> PartAsync<T>(HostingKind kind, Func<Task<T>> read)
    {
        try
        {
            return Loadable<T>.Loaded(await read().ConfigureAwait(false));
        }
        catch (Exception error)
        {
            return Loadable<T>.Failed(Message(error, kind));
        }
    }

    internal static Task<Loadable<T>> Idle<T>() => Task.FromResult(Loadable<T>.Idle);

    /// <summary>Starts <paramref name="call"/>, a call that throws before its first await faulting the task
    /// instead.</summary>
    internal static Task<T> Start<T>(Func<Task<T>> call)
    {
        try
        {
            return call();
        }
        catch (Exception error)
        {
            return Task.FromException<T>(error);
        }
    }

    /// <summary>The token's user, null when the read fails.</summary>
    internal static async Task<HostedUser?> ViewerAsync(IHostingProvider client, CancellationToken token)
    {
        try
        {
            return await client.CurrentUserAsync(token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Observes the failures of reads a failed fetch leaves behind.</summary>
    internal static void Observe(params Task[] tasks)
    {
        foreach (var task in tasks)
            _ = task.ContinueWith(static done => _ = done.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    internal static bool Has(IHostingProvider client, HostingCapabilities capability) =>
        (client.Capabilities & capability) == capability;

    private static bool HasAny(IHostingProvider client, HostingCapabilities capabilities) =>
        (client.Capabilities & capabilities) != 0;
}
