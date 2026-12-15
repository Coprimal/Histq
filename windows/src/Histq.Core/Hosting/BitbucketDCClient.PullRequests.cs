// BitbucketDCClient's pull request reads and writes: lists, detail and its parts (activities as comments, threads and
// history entries; commits, diff, builds, tasks, merge checks), reviews, comments, threads, merges, tasks, and the
// mapping of Data Center's JSON into the hosted models. Ported from BitbucketDCClient.swift at 76522de (see
// BitbucketDCClient.cs for the differences).
using System.Text.Json.Serialization;

namespace Histq.Core;

public sealed partial class BitbucketDCClient
{
    // Lists and detail

    /// <summary><c>GET {R}/pull-requests?state=…</c>: <c>OPEN</c>, else <c>ALL</c> (the list takes one state), with
    /// <see cref="HostedListState.Closed"/> keeping the merged and declined ones.</summary>
    public async Task<IReadOnlyList<HostedPullRequest>> PullRequestsAsync(
        HostedRepository repo, HostedListState state, CancellationToken cancellationToken = default)
    {
        var prs = await ListAsync<BitbucketDCPullRequest>(
            Url([.. RepoPath(repo), "pull-requests"], [("state", state == HostedListState.Open ? "OPEN" : "ALL")]),
            cancellationToken).ConfigureAwait(false);
        return [.. prs.Where(pr => state != HostedListState.Closed || pr.State != "OPEN").Select(pr => PullRequest(pr, repo))];
    }

    /// <summary><c>GET {PR}</c>, then the repository's strategies (<c>GET {R}/settings/pull-requests</c>) as its
    /// <c>AllowedMergeMethods</c> and <c>DefaultMergeMethod</c>, both null when they cannot be read.</summary>
    public async Task<HostedPullRequest> PullRequestAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        var pr = await SharedPullRequestAsync(number, repo, cancellationToken).ConfigureAwait(false);
        var pull = PullRequest(pr, repo);
        var (allowed, preferred) = MergeMethodsOf(await StrategiesAsync(repo, cancellationToken).ConfigureAwait(false));
        return pull with { AllowedMergeMethods = allowed, DefaultMergeMethod = preferred };
    }

    /// <summary>The token's user's open pull requests (<c>GET /dashboard/pull-requests?role=AUTHOR</c>) into this
    /// repository.</summary>
    public Task<IReadOnlyList<HostedIssue>> MyOpenPullRequestsAsync(
        HostedRepository repo, CancellationToken cancellationToken = default) =>
        DashboardPullRequestsAsync("AUTHOR", repo, cancellationToken);

    /// <summary>The open pull requests into this repository with the token's user as a reviewer
    /// (<c>GET /dashboard/pull-requests?role=REVIEWER</c>).</summary>
    public Task<IReadOnlyList<HostedIssue>> ReviewRequestedPullRequestsAsync(
        HostedRepository repo, CancellationToken cancellationToken = default) =>
        DashboardPullRequestsAsync("REVIEWER", repo, cancellationToken);

    /// <summary>The open pull requests of the token's user in <paramref name="role"/>
    /// (<c>GET /dashboard/pull-requests</c>), those into <paramref name="repo"/> only, as issue-shaped rows
    /// (<c>PullRequest</c> and <c>Draft</c> set).</summary>
    private async Task<IReadOnlyList<HostedIssue>> DashboardPullRequestsAsync(
        string role, HostedRepository repo, CancellationToken cancellationToken)
    {
        _ = RepoPath(repo);
        var prs = await ListAsync<BitbucketDCPullRequest>(
            Url(["dashboard", "pull-requests"], [("role", role), ("state", "OPEN")]), cancellationToken)
            .ConfigureAwait(false);
        return
        [
            .. prs.Where(pr => IsRepository(pr.ToRef?.Repository, repo)).Select(pr =>
            {
                var pull = PullRequest(pr, repo);
                return new HostedIssue
                {
                    Id = pull.Id,
                    Number = pull.Number,
                    Title = pull.Title,
                    State = pull.State,
                    User = pull.User,
                    Body = pull.Body,
                    HtmlURL = pull.HtmlURL,
                    Comments = pr.Properties?.CommentCount,
                    CreatedAt = pull.CreatedAt,
                    UpdatedAt = pull.UpdatedAt,
                    PullRequest = new HostedIssue.PullRequestLink { Url = pull.HtmlURL },
                    Draft = pull.Draft,
                };
            }),
        ];
    }

    /// <summary><c>GET {PR}</c>, read once for the reads of one detail load (<c>PullRequestLoads</c>).</summary>
    private Task<BitbucketDCPullRequest> SharedPullRequestAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken)
    {
        var target = Url(PullRequestPath(number, repo));
        return _memo.PullRequestLoads
            .SharedAsync(target.AbsolutePath, () => GetAsync<BitbucketDCPullRequest>(target, CancellationToken.None))
            .WaitAsync(cancellationToken);
    }

    /// <summary>The comments of a pull request outside its inline threads, thread by thread (oldest first), each root
    /// then its replies (oldest first) with their direct <c>ParentID</c>. A root is <c>Resolvable</c> where Data Center
    /// says whether its thread is resolved. Rights from the comment's <c>permittedOperations</c>; <c>HostKey</c> is its
    /// version.</summary>
    public async Task<IReadOnlyList<HostedComment>> CommentsAsync(
        HostedItem item, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item is not HostedItem.PullRequest pull)
            throw NoIssues();
        var threads = await ThreadsAsync(pull.Number, repo, cancellationToken).ConfigureAwait(false);
        return [.. threads.Where(thread => !thread.IsInline).SelectMany(thread => thread.Comments.Select(Comment))];
    }

    /// <summary>One review per reviewer or participant who approved (<c>APPROVED</c>) or asked for changes
    /// (<c>NEEDS_WORK</c>), sorted by slug; the others have not reviewed (the pull request lists them in
    /// <c>RequestedReviewers</c>). Ids are synthetic, keyed by the slug. Data Center gives no date.</summary>
    public async Task<IReadOnlyList<HostedReview>> ReviewsAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default) =>
        Reviews(await SharedPullRequestAsync(number, repo, cancellationToken).ConfigureAwait(false));

    /// <summary>
    /// The comments of every inline thread (a root with an anchor path), roots and replies, each reply pointing at its
    /// thread's root. The side comes from the anchor: <c>fileType</c> <c>FROM</c> or <c>lineType</c> <c>REMOVED</c> is
    /// <c>LEFT</c>, else <c>RIGHT</c>; an orphaned anchor (the line left the diff) has no current <c>Line</c>. No diff
    /// hunk (no diff is read here): the caller cuts it from the file's current patch once it has the files.
    /// </summary>
    public async Task<IReadOnlyList<HostedReviewComment>> ReviewCommentsAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        var threads = (await ThreadsAsync(number, repo, cancellationToken).ConfigureAwait(false))
            .Where(thread => thread.IsInline).ToList();
        var result = new List<HostedReviewComment>();
        foreach (var thread in threads)
        {
            var anchor = thread.Anchor;
            var path = anchor?.Path ?? "";
            var side = anchor?.FileType == "FROM" || anchor?.LineType == "REMOVED" ? "LEFT" : "RIGHT";
            int? line = anchor?.Line is { } value && value > 0 ? value : null;
            var current = anchor?.Orphaned != true;
            foreach (var entry in thread.Comments)
            {
                var comment = entry.Comment;
                var isRoot = entry.Id == thread.RootID;
                var resolved = isRoot && comment.ThreadResolved == true;
                result.Add(new HostedReviewComment
                {
                    Id = entry.Id,
                    InReplyToID = isRoot ? null : thread.RootID,
                    Path = path,
                    Line = current ? line : null,
                    OriginalLine = line,
                    Side = side,
                    Body = comment.Text,
                    BodyHTML = comment.Text is { } text ? MarkdownHTML(text) : null,
                    User = comment.Author?.Hosted,
                    CreatedAt = Date(comment.CreatedDate),
                    HostKey = comment.Version is { } version ? Text(version) : null,
                    ViewerCanEdit = comment.PermittedOperations?.Editable ?? false,
                    ViewerCanDelete = comment.PermittedOperations?.Deletable ?? false,
                    ResolvedBy = resolved ? comment.ThreadResolver?.Hosted : null,
                    ResolvedAt = resolved ? Date(comment.ThreadResolvedDate) : null,
                });
            }
        }

        return result;
    }

    /// <summary>A state for each inline thread: the root comment's id is its key, resolved from the root's
    /// <c>threadResolved</c>, outdated when its anchor is orphaned. Whether the token's user may resolve it is not said
    /// (both flags true; Data Center refuses the others).</summary>
    public async Task<IReadOnlyList<HostedReviewThreadState>> ReviewThreadStatesAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        var threads = (await ThreadsAsync(number, repo, cancellationToken).ConfigureAwait(false))
            .Where(thread => thread.IsInline).ToList();
        var path = RepoPath(repo);
        lock (_memo.Lock)
        {
            foreach (var thread in threads)
                _memo.PullRequestByThread[thread.RootID] = (path, number);
        }

        return
        [
            .. threads.Select(thread => new HostedReviewThreadState(
                Text(thread.RootID), thread.Comments[0].Comment.ThreadResolved == true,
                thread.Anchor?.Orphaned == true, ViewerCanResolve: true, ViewerCanUnresolve: true,
                RootCommentID: thread.RootID)),
        ];
    }

    /// <summary>Oldest first: Data Center lists a pull request's commits newest first.</summary>
    public async Task<IReadOnlyList<HostedCommit>> PullRequestCommitsAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        var commits = await ListAsync<BitbucketDCCommit>(
            Url([.. PullRequestPath(number, repo), "commits"]), cancellationToken).ConfigureAwait(false);
        return
        [
            .. commits.Reverse().Select(commit => new HostedCommit
            {
                Sha = commit.Id,
                HtmlURL = WebURL(new HostedWebTarget.Commit(commit.Id), repo)?.AbsoluteUri,
                Commit = new HostedCommit.Details
                {
                    Message = commit.Message ?? "",
                    Author = new HostedCommit.Signature
                    {
                        Name = commit.Author?.DisplayName ?? commit.Author?.Name,
                        Email = commit.Author?.EmailAddress,
                        Date = Date(commit.AuthorTimestamp),
                    },
                },
                Author = commit.Author?.Id is null ? null : commit.Author.Hosted,
            }),
        ];
    }

    /// <summary><c>GET {PR}.diff</c>, the raw diff of the pull request: one git diff (its <c>src://</c>/<c>dst://</c>
    /// path prefixes read as git's <c>a/</c>/<c>b/</c>), split into its files.</summary>
    public async Task<IReadOnlyList<HostedPullRequestFile>> PullRequestFilesAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        var answer = await PerformAsync(
            HttpMethod.Get, Url([.. RepoPath(repo), "pull-requests", $"{Text(number)}.diff"]), null, cancellationToken,
            accept: "text/plain").ConfigureAwait(false);
        return HostedPullRequestFile.FromDiff(GitPrefixes(answer.Body));
    }

    /// <summary><c>GET /rest/build-status/latest/commits/stats/{commitId}</c>: one summary entry per build state with
    /// builds ("2 successful builds", "1 failed build"), without a link (no build list is read). A
    /// <paramref name="reference"/> that is not a hex commit id (a branch name) has none.</summary>
    public async Task<IReadOnlyList<HostedCheckRun>> CheckRunsAsync(
        string reference, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reference);
        _ = RepoPath(repo);
        if (reference.Length < 7 || !reference.All(char.IsAsciiHexDigit))
            return [];
        var stats = await GetAsync<BitbucketDCBuildStats>(
            Url(["commits", "stats", reference], under: Base.BuildStatus), cancellationToken).ConfigureAwait(false);
        return CheckRuns(stats);
    }

    /// <summary><see cref="CheckRunsAsync"/>'s entries: successful (<c>success</c>), failed (<c>failure</c>), in
    /// progress, cancelled (<c>cancelled</c>) and unknown (<c>neutral</c>), in that order.</summary>
    internal static IReadOnlyList<HostedCheckRun> CheckRuns(BitbucketDCBuildStats stats)
    {
        ArgumentNullException.ThrowIfNull(stats);
        (string Key, int? Count, string Status, string? Conclusion)[] rows =
        [
            ("successful", stats.Successful, "completed", "success"),
            ("failed", stats.Failed, "completed", "failure"),
            ("in progress", stats.InProgress, "in_progress", null),
            ("cancelled", stats.Cancelled, "completed", "cancelled"),
            ("unknown", stats.Unknown, "completed", "neutral"),
        ];
        var ids = new SyntheticIds();
        var result = new List<HostedCheckRun>();
        foreach (var row in rows)
        {
            if (row.Count is not { } count || count <= 0)
                continue;
            var noun = count == 1 ? "build" : "builds";
            var name = row.Key == "in progress" ? $"{Text(count)} {noun} in progress" : $"{Text(count)} {row.Key} {noun}";
            result.Add(new HostedCheckRun
            {
                Id = ids.Id("builds", row.Key), Name = name, Status = row.Status, Conclusion = row.Conclusion,
            });
        }

        return result;
    }

    // Writes

    /// <summary><c>POST {R}/pull-requests</c> from a branch of the same repository to another (a fork's
    /// <c>owner:branch</c> head is refused). <c>draft</c> is sent only when asked for, and refused unsent on an instance
    /// without drafts (the capability).</summary>
    public async Task<HostedPullRequest> CreatePullRequestAsync(
        NewPullRequest pullRequest, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pullRequest);
        if (pullRequest.Head.Contains(':', StringComparison.Ordinal))
            throw HostingError.ValidationFailed("a pull request from a fork is not supported yet");
        if (pullRequest.Draft && !Capabilities.HasFlag(HostingCapabilities.Draft))
            throw HostingError.ValidationFailed("this Bitbucket Data Center has no draft pull requests");
        var path = RepoPath(repo);
        var repository = new CreateJson.Repository(path[3], new CreateJson.Project(path[1]));
        var pr = await SendAsync<BitbucketDCPullRequest>(
            HttpMethod.Post, Url([.. path, "pull-requests"]),
            new CreateJson.Body(
                pullRequest.Title, pullRequest.Body, new CreateJson.Ref("refs/heads/" + pullRequest.Head, repository),
                new CreateJson.Ref("refs/heads/" + pullRequest.Base, repository), pullRequest.Draft ? true : null),
            cancellationToken).ConfigureAwait(false);
        return PullRequest(pr, repo);
    }

    /// <summary>Adds <paramref name="users"/> (each by its login, the username Data Center's <c>user.name</c> takes) to
    /// the reviewers: <c>PUT {PR}</c> replaces the list, so the pull request is read first and its reviewers, title,
    /// description and draft state are sent back with its <c>version</c>.</summary>
    public async Task RequestReviewersAsync(
        IReadOnlyList<HostedUser> users, int number, HostedRepository repo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(users);
        if (users.Count == 0)
            return;
        var path = PullRequestPath(number, repo);
        var (current, version) = await VersionedAsync(path, cancellationToken).ConfigureAwait(false);
        var names = (current.Reviewers ?? []).Select(reviewer => reviewer.User?.Name).OfType<string>().ToList();
        foreach (var user in users)
        {
            if (!names.Any(name => name.ToLowerInvariant() == user.Login.ToLowerInvariant()))
                names.Add(user.Login);
        }

        _ = await SendAsync<BitbucketDCPullRequest>(
            HttpMethod.Put, Url(path),
            new ReviewersJson.Body(
                version, current.Title, current.Description, Reviewers(names), current.Draft),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary><c>PUT {PR}</c> with the new <c>description</c>: the pull request is read first and its
    /// <c>version</c>, title, reviewers and draft state are sent back (the <c>PUT</c> replaces them). A 409 (it changed
    /// since) is <see cref="HostingErrorKind.ValidationFailed"/> with Data Center's message and a reload hint.</summary>
    public async Task EditDescriptionAsync(
        HostedItem item, HostedRepository repo, string body, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(body);
        if (item is not HostedItem.PullRequest pull)
            throw NoIssues();
        var path = PullRequestPath(pull.Number, repo);
        var (current, version) = await VersionedAsync(path, cancellationToken).ConfigureAwait(false);
        var names = (current.Reviewers ?? []).Select(reviewer => reviewer.User?.Name).OfType<string>();
        try
        {
            _ = await SendAsync<BitbucketDCPullRequest>(
                HttpMethod.Put, Url(path),
                new DescriptionJson.Body(version, current.Title, body, Reviewers(names), current.Draft),
                cancellationToken).ConfigureAwait(false);
        }
        catch (HostingError error) when (error is { Kind: HostingErrorKind.Http, Status: 409 })
        {
            throw HostingError.ValidationFailed(WithReloadHint(error.Text, "the pull request changed: reload it"));
        }
    }

    /// <summary><c>POST {PR}/comments</c>.</summary>
    public async Task<HostedComment> CommentAsync(
        HostedItem item, HostedRepository repo, string body, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item is not HostedItem.PullRequest pull)
            throw NoIssues();
        var comment = await PostCommentAsync(body, null, pull.Number, repo, cancellationToken).ConfigureAwait(false);
        if (comment.Id is not { } id)
            throw HostingError.InvalidResponse("a comment without an id");
        return Comment(new ThreadComment(comment, id, null)) with { ViewerCanEdit = true, ViewerCanDelete = true };
    }

    /// <summary><c>POST {PR}/comments</c> with <c>parent</c> the thread's root comment.</summary>
    public async Task<HostedReviewComment> ReplyAsync(
        HostedThreadRef thread, int number, HostedRepository repo, string body,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(thread);
        var comment = await PostCommentAsync(body, thread.RootCommentID, number, repo, cancellationToken)
            .ConfigureAwait(false);
        if (comment.Id is not { } id)
            throw HostingError.InvalidResponse("a comment without an id");
        return new HostedReviewComment
        {
            Id = id,
            InReplyToID = thread.RootCommentID,
            Path = comment.Anchor?.Path ?? "",
            Body = comment.Text,
            BodyHTML = comment.Text is { } text ? MarkdownHTML(text) : null,
            User = comment.Author?.Hosted,
            CreatedAt = Date(comment.CreatedDate),
            HostKey = comment.Version is { } version ? Text(version) : null,
            ViewerCanEdit = true,
            ViewerCanDelete = true,
        };
    }

    /// <summary><c>PUT {PR}/comments/&lt;root&gt;</c> with <c>threadResolved</c> and the root's current version
    /// (<c>GET {PR}/comments/&lt;root&gt;</c> just before), for a thread this client mapped in
    /// <see cref="ReviewThreadStatesAsync"/> (the state has no repository or pull request). A 409 (the comment changed
    /// in between) is <see cref="HostingErrorKind.ValidationFailed"/> with Data Center's message.</summary>
    public async Task<bool> SetReviewThreadAsync(
        HostedReviewThreadState state, bool resolved, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        (string[] Path, int Number)? mapped = null;
        if (long.TryParse(state.Id, System.Globalization.NumberStyles.AllowLeadingSign,
            System.Globalization.CultureInfo.InvariantCulture, out var root))
        {
            lock (_memo.Lock)
            {
                if (_memo.PullRequestByThread.TryGetValue(root, out var found))
                    mapped = found;
            }
        }

        if (mapped is not { } target)
            throw HostingError.ValidationFailed("an unknown Bitbucket thread: reload the pull request");
        return await SetThreadAsync(
            [.. target.Path, "pull-requests", Text(target.Number), "comments", Text(root)], resolved, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary><c>PUT</c> the root comment at <paramref name="path"/> with <c>threadResolved</c> and its current
    /// version (<c>GET</c> just before); a 409 (the comment changed in between) is
    /// <see cref="HostingErrorKind.ValidationFailed"/> with Data Center's message.</summary>
    private async Task<bool> SetThreadAsync(string[] path, bool resolved, CancellationToken cancellationToken)
    {
        var current = await GetAsync<BitbucketDCComment>(Url(path), cancellationToken).ConfigureAwait(false);
        if (current.Version is not { } version)
            throw HostingError.InvalidResponse("a comment without a version");
        try
        {
            var comment = await SendAsync<BitbucketDCComment>(
                HttpMethod.Put, Url(path), new ThreadJson.Body(version, resolved), cancellationToken)
                .ConfigureAwait(false);
            return comment.ThreadResolved ?? resolved;
        }
        catch (HostingError error) when (error is { Kind: HostingErrorKind.Http, Status: 409 })
        {
            throw HostingError.ValidationFailed(
                error.Text is { Length: > 0 } message ? message : "the comment changed: reload the pull request");
        }
    }

    /// <summary>
    /// <c>APPROVE</c> and <c>REQUEST_CHANGES</c> set the token's user's status first
    /// (<c>PUT {PR}/participants/&lt;slug&gt;</c>, <c>APPROVED</c> or <c>NEEDS_WORK</c>, with the head just read as
    /// <c>lastReviewedCommit</c>), then post a non-empty body as a comment, only once the status was accepted; a 400
    /// (the author cannot review their own) is <see cref="HostingErrorKind.ValidationFailed"/> with Data Center's message
    /// and posts nothing. <c>COMMENT</c> posts the body as a comment only. The review's id follows
    /// <see cref="ReviewsAsync"/>.
    /// </summary>
    public async Task<HostedReview> ReviewAsync(
        int number, HostedRepository repo, HostedReviewEvent reviewEvent, string? body,
        CancellationToken cancellationToken = default)
    {
        var path = PullRequestPath(number, repo);
        var text = string.IsNullOrEmpty(body) ? null : body;
        var slug = await MySlugAsync(cancellationToken).ConfigureAwait(false);
        if (reviewEvent == HostedReviewEvent.Comment)
        {
            if (text is null)
                throw HostingError.ValidationFailed("a comment needs a body");
            var comment = await PostCommentAsync(text, null, number, repo, cancellationToken).ConfigureAwait(false);
            return new HostedReview
            {
                Id = StableID("review", slug),
                User = comment.Author?.Hosted,
                State = "COMMENTED",
                Body = comment.Text,
                BodyHTML = comment.Text is { } posted ? MarkdownHTML(posted) : null,
                SubmittedAt = Date(comment.CreatedDate),
            };
        }

        var current = await GetAsync<BitbucketDCPullRequest>(Url(path), cancellationToken).ConfigureAwait(false);
        var approve = reviewEvent == HostedReviewEvent.Approve;
        BitbucketDCParticipant participant;
        try
        {
            participant = await SendAsync<BitbucketDCParticipant>(
                HttpMethod.Put, Url([.. path, "participants", slug]),
                new ParticipantJson.Body(approve ? "APPROVED" : "NEEDS_WORK", current.FromRef?.LatestCommit),
                cancellationToken).ConfigureAwait(false);
        }
        catch (HostingError error) when (error is { Kind: HostingErrorKind.Http, Status: 400 })
        {
            throw HostingError.ValidationFailed(
                error.Text is { Length: > 0 } message ? message : "Bitbucket refused the review");
        }

        if (text is not null)
            _ = await PostCommentAsync(text, null, number, repo, cancellationToken).ConfigureAwait(false);
        return new HostedReview
        {
            Id = StableID("review", slug),
            User = participant.User?.Hosted,
            State = approve ? "APPROVED" : "CHANGES_REQUESTED",
            Body = text,
            BodyHTML = text is null ? null : MarkdownHTML(text),
            SubmittedAt = DateTimeOffset.Now,
        };
    }

    /// <summary>
    /// Data Center's merge pins no head, so the pull request is read again first: its source's <c>latestCommit</c> must
    /// start with <paramref name="sha"/> (hex, at least 7 digits, without case), else
    /// <see cref="HostingErrorKind.HeadChanged"/>. The method must be one of the repository's enabled strategies
    /// (<c>GET {R}/settings/pull-requests</c>), else, when they cannot be read, one of <see cref="MergeMethods"/>:
    /// refused unsent otherwise. Then <c>POST {PR}/merge?version=N</c> with the version just read and the method's
    /// strategy id. A 409 (a stale version, conflicts, a veto, not open) reads the pull request again: a new version or
    /// head is <see cref="HostingErrorKind.HeadChanged"/>, anything else <see cref="HostingErrorKind.ValidationFailed"/>
    /// with Data Center's message.
    /// </summary>
    public Task MergeAsync(
        int number, HostedRepository repo, HostedMergeMethod method, string sha,
        CancellationToken cancellationToken = default) =>
        MergeAsync(number, repo, method, sha, new HostedMergeOptions(), cancellationToken);

    /// <summary>
    /// <see cref="MergeAsync(int, HostedRepository, HostedMergeMethod, string, CancellationToken)"/>, then, with
    /// <c>DeleteSourceBranch</c> true, <c>DELETE /rest/branch-utils/latest/projects/&lt;P&gt;/repos/&lt;r&gt;/branches</c>
    /// in the source's own repository, with the head read before the merge as <c>endPoint</c> (so a branch that moved
    /// since is kept). Refused unsent for a pull request from a fork. The merge is done once Data Center took it: a
    /// delete it then refuses, or one <paramref name="cancellationToken"/> cancels, is not a failure of the merge
    /// (it returns without throwing).
    /// </summary>
    public async Task MergeAsync(
        int number, HostedRepository repo, HostedMergeMethod method, string sha, HostedMergeOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sha);
        ArgumentNullException.ThrowIfNull(options);
        if (sha.Length < 7 || !sha.All(char.IsAsciiHexDigit))
            throw HostingError.HeadChanged();
        var path = PullRequestPath(number, repo);
        var (current, version) = await VersionedAsync(path, cancellationToken).ConfigureAwait(false);
        var latest = current.FromRef?.LatestCommit ?? "";
        var head = latest.ToLowerInvariant();
        if (head.Length < 7 || !head.StartsWith(sha.ToLowerInvariant(), StringComparison.Ordinal))
            throw HostingError.HeadChanged();
        (string Key, string Slug, string Branch)? deletion = null;
        if (options.DeleteSourceBranch == true)
        {
            var source = current.FromRef?.Repository;
            if (!IsSameRepository(current) || source?.Project?.Key is not { } key || source.Slug is not { } slug
                || current.FromRef?.Id is not { } branch || !branch.StartsWith("refs/heads/", StringComparison.Ordinal))
            {
                throw HostingError.ValidationFailed("the source branch of a fork can't be deleted here");
            }

            deletion = (key, slug, branch);
        }

        if (StrategyID(method) is not { } strategy
            || !((await StrategiesAsync(repo, cancellationToken).ConfigureAwait(false))?.Enabled.Contains(strategy)
                ?? MergeMethods.Contains(method)))
        {
            throw HostingError.ValidationFailed("this repository does not allow this merge strategy");
        }

        try
        {
            _ = await PerformAsync(
                HttpMethod.Post, Url([.. path, "merge"], [("version", Text(version))]),
                Json(new MergeJson.Body(version, strategy)), cancellationToken).ConfigureAwait(false);
        }
        catch (HostingError error) when (error is { Kind: HostingErrorKind.Http, Status: 409 })
        {
            var now = await TryAsync(() => GetAsync<BitbucketDCPullRequest>(Url(path), cancellationToken))
                .ConfigureAwait(false);
            if (now is not null
                && (now.Version != version || (now.FromRef?.LatestCommit ?? "").ToLowerInvariant() != head))
            {
                throw HostingError.HeadChanged();
            }

            throw HostingError.ValidationFailed(
                error.Text is { Length: > 0 } message ? message : "Bitbucket did not merge it");
        }

        if (deletion is not { } branchToDelete)
            return;

        // Merged: a branch Data Center keeps (it moved, or the user may not delete it) stays, without an error. The URL
        // is built in here too, so a project key or slug the server gave that is refused never fails the merge; a
        // cancel now only drops the delete, as the merge already went through.
        try
        {
            _ = await PerformAsync(
                HttpMethod.Delete,
                Url(["projects", branchToDelete.Key, "repos", branchToDelete.Slug, "branches"], under: Base.BranchUtils),
                Json(new MergeJson.Delete(branchToDelete.Branch, latest)), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is HostingError or OperationCanceledException)
        {
        }
    }

    /// <summary>Declines (<c>POST {PR}/decline</c>) or reopens (<c>POST {PR}/reopen</c>) a pull request, each with the
    /// version just read (as <c>?version=N</c> and in the body); Data Center has no issues.</summary>
    public async Task SetOpenAsync(
        bool open, HostedItem item, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item is not HostedItem.PullRequest pull)
            throw NoIssues();
        var path = PullRequestPath(pull.Number, repo);
        var (_, version) = await VersionedAsync(path, cancellationToken).ConfigureAwait(false);
        _ = await PerformAsync(
            HttpMethod.Post, Url([.. path, open ? "reopen" : "decline"], [("version", Text(version))]),
            Json(new VersionJson.Body(version)), cancellationToken).ConfigureAwait(false);
    }

    // Comment interactions

    /// <summary><c>POST {PR}/comments</c> with <c>parent</c> the general comment answered (any comment: Data Center
    /// nests to any depth). A review comment's ref is refused unsent (the thread reply answers inline threads).</summary>
    public async Task<HostedComment> ReplyAsync(
        HostedCommentRef comment, HostedItem item, HostedRepository repo, string body,
        CancellationToken cancellationToken = default)
    {
        var number = GeneralTarget(comment, item);
        var reply = await PostCommentAsync(body, comment.Id, number, repo, cancellationToken).ConfigureAwait(false);
        if (reply.Id is not { } id)
            throw HostingError.InvalidResponse("a comment without an id");
        return Comment(new ThreadComment(reply, id, comment.Id)) with { ViewerCanEdit = true, ViewerCanDelete = true };
    }

    /// <summary><c>PUT {PR}/comments/&lt;root&gt;</c> with <c>threadResolved</c> and the root's current version, as
    /// <see cref="SetReviewThreadAsync"/>.</summary>
    public async Task<bool> SetGeneralThreadAsync(
        HostedCommentRef root, HostedItem item, HostedRepository repo, bool resolved,
        CancellationToken cancellationToken = default)
    {
        var number = GeneralTarget(root, item);
        return await SetThreadAsync(
            [.. PullRequestPath(number, repo), "comments", Text(root.Id)], resolved, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary><c>PUT {PR}/comments/&lt;id&gt;</c> with the new <c>text</c> and the version the comment was loaded at
    /// (its <c>HostKey</c>), a general or an inline comment alike. A 409 (it changed since) is
    /// <see cref="HostingErrorKind.ValidationFailed"/> with Data Center's message and a reload hint.</summary>
    public async Task EditCommentAsync(
        HostedCommentRef comment, HostedItem item, HostedRepository repo, string body,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(comment);
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(body);
        if (item is not HostedItem.PullRequest pull)
            throw NoIssues();
        var version = VersionOf(comment);
        try
        {
            _ = await SendAsync<BitbucketDCComment>(
                HttpMethod.Put, Url([.. PullRequestPath(pull.Number, repo), "comments", Text(comment.Id)]),
                new EditJson.Body(version, body), cancellationToken).ConfigureAwait(false);
        }
        catch (HostingError error) when (error is { Kind: HostingErrorKind.Http, Status: 409 })
        {
            throw HostingError.ValidationFailed(
                WithReloadHint(error.Text, "the comment changed: reload the pull request"));
        }
    }

    /// <summary><c>DELETE {PR}/comments/&lt;id&gt;?version=N</c> with the version the comment was loaded at (its
    /// <c>HostKey</c>), answered 204 without a body. A 409 (it has replies, or it changed since) is
    /// <see cref="HostingErrorKind.ValidationFailed"/> with Data Center's message.</summary>
    public async Task DeleteCommentAsync(
        HostedCommentRef comment, HostedItem item, HostedRepository repo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(comment);
        ArgumentNullException.ThrowIfNull(item);
        if (item is not HostedItem.PullRequest pull)
            throw NoIssues();
        var version = VersionOf(comment);
        try
        {
            _ = await PerformAsync(
                HttpMethod.Delete,
                Url([.. PullRequestPath(pull.Number, repo), "comments", Text(comment.Id)], [("version", Text(version))]),
                null, cancellationToken).ConfigureAwait(false);
        }
        catch (HostingError error) when (error is { Kind: HostingErrorKind.Http, Status: 409 })
        {
            throw HostingError.ValidationFailed(
                error.Text is { Length: > 0 } message
                    ? message
                    : "Bitbucket did not delete the comment: reload the pull request");
        }
    }

    /// <summary>
    /// <c>POST {PR}/comments</c> with an <c>anchor</c> on one line of the effective diff (<c>diffType</c>
    /// <c>EFFECTIVE</c>, no commit hashes): an added line is <c>fileType</c> <c>TO</c>, <c>lineType</c> <c>ADDED</c> at
    /// its new line; a context line <c>TO</c>, <c>CONTEXT</c> at its new line; a removed line <c>FROM</c>,
    /// <c>REMOVED</c> at its old line. <c>srcPath</c> is the old path of a renamed file only. Refused unsent when the
    /// line is missing on its side, or for a range (Data Center anchors one line).
    /// </summary>
    public async Task<HostedReviewComment> CreateInlineCommentAsync(
        HostedInlinePosition position, int number, HostedRepository repo, string body,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(position);
        ArgumentNullException.ThrowIfNull(body);
        if (position.StartOldLine is not null || position.StartNewLine is not null)
            throw HostingError.ValidationFailed("Bitbucket Data Center comments on one line only");
        var newSide = position.LineKind != HostedLineKind.Removed;
        if ((newSide ? position.NewLine : position.OldLine) is not { } line)
            throw HostingError.ValidationFailed($"no line on the {(newSide ? "new" : "old")} side");
        var lineType = position.LineKind switch
        {
            HostedLineKind.Added => "ADDED",
            HostedLineKind.Removed => "REMOVED",
            _ => "CONTEXT",
        };
        var anchor = new InlineJson.Anchor(
            position.Path, position.OldPath == position.Path ? null : position.OldPath, line, lineType,
            newSide ? "TO" : "FROM");
        var comment = await SendAsync<BitbucketDCComment>(
            HttpMethod.Post, Url([.. PullRequestPath(number, repo), "comments"]), new InlineJson.Body(body, anchor),
            cancellationToken).ConfigureAwait(false);
        if (comment.Id is not { } id)
            throw HostingError.InvalidResponse("a comment without an id");
        return new HostedReviewComment
        {
            Id = id,
            InReplyToID = null,
            Path = comment.Anchor?.Path ?? position.Path,
            Line = line,
            OriginalLine = line,
            Side = newSide ? "RIGHT" : "LEFT",
            Body = comment.Text,
            BodyHTML = comment.Text is { } text ? MarkdownHTML(text) : null,
            User = comment.Author?.Hosted,
            CreatedAt = Date(comment.CreatedDate),
            HostKey = comment.Version is { } version ? Text(version) : null,
            ViewerCanEdit = true,
            ViewerCanDelete = true,
        };
    }

    /// <summary>The pull request number of a general comment write; an issue or a review comment's ref is refused
    /// unsent.</summary>
    private static int GeneralTarget(HostedCommentRef comment, HostedItem item)
    {
        ArgumentNullException.ThrowIfNull(comment);
        ArgumentNullException.ThrowIfNull(item);
        if (item is not HostedItem.PullRequest pull)
            throw NoIssues();
        if (comment.Kind != HostedCommentKind.General)
            throw HostingError.ValidationFailed("not a general Bitbucket comment");
        return pull.Number;
    }

    /// <summary>The version a comment was loaded at, its <c>HostKey</c>; a ref without one is refused unsent.</summary>
    private static int VersionOf(HostedCommentRef comment) =>
        int.TryParse(comment.HostKey, System.Globalization.NumberStyles.AllowLeadingSign,
            System.Globalization.CultureInfo.InvariantCulture, out var version)
            ? version
            : throw HostingError.ValidationFailed("a Bitbucket comment without its version: reload the pull request");

    /// <summary>A 409's message with a reload hint (<paramref name="fallback"/> when the host gave none).</summary>
    private static string WithReloadHint(string? message, string fallback) =>
        string.IsNullOrEmpty(message)
            ? fallback
            : message + (message.EndsWith('.') ? " " : ". ") + "Reload the pull request.";

    // Merge strategies

    /// <summary>Data Center's strategy ids and the methods they are, one to one.</summary>
    private static readonly (string Id, HostedMergeMethod Method)[] Strategies =
    [
        ("no-ff", HostedMergeMethod.Merge), ("ff-only", HostedMergeMethod.FastForward),
        ("rebase-no-ff", HostedMergeMethod.Rebase), ("rebase-ff-only", HostedMergeMethod.RebaseFastForward),
        ("squash", HostedMergeMethod.Squash), ("squash-ff-only", HostedMergeMethod.SquashFastForward),
        ("ff", HostedMergeMethod.FastForwardIfPossible),
    ];

    /// <summary>The strategy id <c>POST {PR}/merge</c> takes for <paramref name="method"/>.</summary>
    internal static string? StrategyID(HostedMergeMethod method) =>
        Strategies.FirstOrDefault(strategy => strategy.Method == method).Id;

    /// <summary>The method of strategy <paramref name="id"/>; null for an id Histq does not know.</summary>
    internal static HostedMergeMethod? MethodOfStrategy(string? id) =>
        Strategies.Any(strategy => strategy.Id == id) ? Strategies.First(strategy => strategy.Id == id).Method : null;

    /// <summary>The ids of the repository's enabled strategies in Data Center's order, and its default; null when they
    /// cannot be read (no right, an error, an answer without them) or none is enabled.</summary>
    private async Task<(IReadOnlyList<string> Enabled, string? Default)?> StrategiesAsync(
        HostedRepository repo, CancellationToken cancellationToken)
    {
        if (TryRepoPath(repo) is not { } path)
            return null;
        var settings = await TryAsync(() => GetAsync<BitbucketDCPullRequestSettings>(
            Url([.. path, "settings", "pull-requests"]), cancellationToken)).ConfigureAwait(false);
        if (settings is null)
            return null;
        var enabled = (settings.MergeConfig?.Strategies ?? [])
            .Where(strategy => strategy.Enabled != false).Select(strategy => strategy.Id).OfType<string>().ToList();
        return enabled.Count == 0 ? null : (enabled, settings.MergeConfig?.DefaultStrategy?.Id);
    }

    /// <summary>A pull request's allowed methods from the repository's enabled strategies (unknown ids left out; none
    /// left reads as null), and its default when that is one of them (the Swift static <c>mergeMethods(_:)</c>).</summary>
    internal static (IReadOnlyList<HostedMergeMethod>? Allowed, HostedMergeMethod? Default) MergeMethodsOf(
        (IReadOnlyList<string> Enabled, string? Default)? strategies)
    {
        var allowed = (strategies?.Enabled ?? []).Select(MethodOfStrategy).OfType<HostedMergeMethod>().ToList();
        if (allowed.Count == 0)
            return (null, null);
        var preferred = MethodOfStrategy(strategies?.Default);
        return (allowed, preferred is { } method && allowed.Contains(method) ? method : null);
    }

    /// <summary>The pull request at <paramref name="path"/> read again, with its <c>version</c> (which a write on it
    /// sends).</summary>
    private async Task<(BitbucketDCPullRequest PullRequest, int Version)> VersionedAsync(
        string[] path, CancellationToken cancellationToken)
    {
        var pr = await GetAsync<BitbucketDCPullRequest>(Url(path), cancellationToken).ConfigureAwait(false);
        return pr.Version is { } version
            ? (pr, version)
            : throw HostingError.InvalidResponse("a pull request without a version");
    }

    /// <summary>The token's user's slug, asked once (<see cref="CurrentUserAsync"/>).</summary>
    private async Task<string> MySlugAsync(CancellationToken cancellationToken)
    {
        lock (_memo.Lock)
        {
            if (_memo.UserSlug is { } known)
                return known;
        }

        var user = await CurrentUserAsync(cancellationToken).ConfigureAwait(false);
        return user.ReviewerID is { Length: > 0 } slug
            ? slug
            : throw HostingError.InvalidResponse("a user without a slug");
    }

    /// <summary><c>POST {PR}/comments</c> with <paramref name="text"/>, and <c>parent</c> the comment
    /// answered.</summary>
    private Task<BitbucketDCComment> PostCommentAsync(
        string text, long? parent, int number, HostedRepository repo, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(text);
        return SendAsync<BitbucketDCComment>(
            HttpMethod.Post, Url([.. PullRequestPath(number, repo), "comments"]),
            new CommentJson.Body(text, parent is { } id ? new CommentJson.Parent(id) : null), cancellationToken);
    }

    private static IReadOnlyList<ReviewersJson.Reviewer> Reviewers(IEnumerable<string> names) =>
        [.. names.Select(name => new ReviewersJson.Reviewer(new ReviewersJson.Name(name)))];

    // Activity, tasks and merge checks

    /// <summary>
    /// The entries of <c>GET {PR}/activities</c> that are not comments (read on their own), in Data Center's order
    /// (newest first): "approved", "removed their approval", "requested changes" (<c>REVIEWED</c>, Data Center's Needs
    /// work), "added N commits" and "removed N commits" (<c>RESCOPED</c>, one entry each, its commits listed under it),
    /// "merged", "declined", "reopened", "opened" and "updated the pull request"; any other action in its own words
    /// (<c>AUTO_MERGE_REQUESTED</c> "auto merge requested"). Histq's words and the commit messages are escaped in
    /// <c>TextHTML</c> and <c>DetailHTML</c>.
    /// </summary>
    public async Task<IReadOnlyList<HostedTimelineEvent>> TimelineEventsAsync(
        HostedItem item, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item is not HostedItem.PullRequest pull)
            throw NoIssues();
        var entries = await ActivitiesAsync(pull.Number, repo, cancellationToken).ConfigureAwait(false);
        return Events(entries, sha => WebURL(new HostedWebTarget.Commit(sha), repo)?.AbsoluteUri);
    }

    /// <summary><see cref="TimelineEventsAsync"/>' entries from <paramref name="activities"/>, each id from the entry's
    /// own (its index when it has none).</summary>
    internal static IReadOnlyList<HostedTimelineEvent> Events(
        IReadOnlyList<BitbucketDCActivity> activities, Func<string, string?> commitURL)
    {
        ArgumentNullException.ThrowIfNull(activities);
        ArgumentNullException.ThrowIfNull(commitURL);
        var events = new List<HostedTimelineEvent>();
        for (var index = 0; index < activities.Count; index++)
        {
            var activity = activities[index];
            if (activity.Action is not { Length: > 0 } action || action == "COMMENTED")
                continue;
            var id = "activity-" + (activity.Id is { } own ? Text(own) : $"at-{Text(index)}");

            void Add(string suffix, string text, string kind, string? detail = null) =>
                events.Add(new HostedTimelineEvent(
                    id + suffix, activity.User?.Hosted, Date(activity.CreatedDate), text,
                    TextHTML: $"<p>{MarkdownHtml.Escape(text)}</p>", Action: kind, DetailHTML: detail));

            switch (action)
            {
                case "APPROVED":
                    Add("", "approved", "approved");
                    break;
                case "UNAPPROVED":
                    Add("", "removed their approval", "unapproved");
                    break;
                case "REVIEWED":
                    Add("", "requested changes", "changes_requested");
                    break;
                case "RESCOPED":
                    foreach (var (verb, commits) in new[] { ("added", activity.Added), ("removed", activity.Removed) })
                    {
                        var count = commits?.Total ?? commits?.List?.Count ?? 0;
                        if (count <= 0)
                            continue;
                        // A removed commit may be gone from the server: only the added ones link to their page.
                        var listed = commits?.List ?? [];
                        Add(
                            "-" + verb, $"{verb} {Text(count)} {(count == 1 ? "commit" : "commits")}", "commit",
                            listed.Count == 0 ? null : CommitList(listed, sha => verb == "added" ? commitURL(sha) : null));
                    }

                    break;
                case "MERGED":
                    Add("", "merged", "merged");
                    break;
                case "DECLINED":
                    Add("", "declined", "declined");
                    break;
                case "REOPENED":
                    Add("", "reopened", "reopened");
                    break;
                case "OPENED":
                    Add("", "opened", "opened");
                    break;
                case "UPDATED":
                    Add("", "updated the pull request", "updated");
                    break;
                default:
                    Add("", action.ToLowerInvariant().Replace('_', ' '), action.ToLowerInvariant());
                    break;
            }
        }

        return events;
    }

    /// <summary>A rescope's commits, one line each: the short id (linked through <paramref name="link"/> when it gives
    /// a page) and the message's first line, escaped.</summary>
    private static string CommitList(IReadOnlyList<BitbucketDCActivity.Commit> commits, Func<string, string?> link) =>
        string.Concat(commits.Select(commit =>
        {
            var id = commit.Id ?? "";
            var shortID = MarkdownHtml.Escape(commit.DisplayId ?? id[..Math.Min(id.Length, 7)]);
            var linked = link(id) is { } url ? $"<a href=\"{MarkdownHtml.Escape(url)}\">{shortID}</a>" : shortID;
            return $"<p>{linked} {MarkdownHtml.Escape(Subject(commit.Message) ?? "")}</p>";
        }));

    /// <summary>Swift's <c>message.split(separator: "\n", maxSplits: 1).first</c>: the first non-empty line (a CRLF is
    /// one Swift character, never a separator); null when there is none.</summary>
    private static string? Subject(string? message)
    {
        if (message is null)
            return null;
        var start = 0;
        for (var index = 0; index < message.Length; index++)
        {
            if (message[index] != '\n' || (index > 0 && message[index - 1] == '\r'))
                continue;
            if (index > start)
                return message[start..index];
            start = index + 1;
        }

        return start < message.Length ? message[start..] : null;
    }

    /// <summary><c>GET {PR}/blocker-comments</c> (Data Center's tasks, open and resolved), oldest first; a task made on
    /// a comment has its <c>CommentID</c>.</summary>
    public async Task<IReadOnlyList<HostedTask>> TasksAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        var comments = await ListAsync<BitbucketDCComment>(
            Url([.. PullRequestPath(number, repo), "blocker-comments"]), cancellationToken).ConfigureAwait(false);
        return
        [
            .. comments.OrderBy(comment => comment.CreatedDate ?? 0).ThenBy(comment => comment.Id ?? 0)
                .Select(TaskOf).OfType<HostedTask>(),
        ];
    }

    /// <summary><c>POST {PR}/blocker-comments</c> with the text.</summary>
    public async Task<HostedTask> CreateTaskAsync(
        int number, HostedRepository repo, string body, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(body);
        var comment = await RefusingConflictAsync(() => SendAsync<BitbucketDCComment>(
            HttpMethod.Post, Url([.. PullRequestPath(number, repo), "blocker-comments"]), new TaskJson.Body(body),
            cancellationToken)).ConfigureAwait(false);
        return TaskOf(comment) ?? throw HostingError.InvalidResponse("a task without an id");
    }

    /// <summary><c>PUT {PR}/blocker-comments/{id}</c> with <c>state</c> <c>RESOLVED</c> or <c>OPEN</c> and the task's
    /// current version (<c>GET</c> just before); a 409 is <see cref="HostingErrorKind.ValidationFailed"/> with Data
    /// Center's message.</summary>
    public async Task SetTaskAsync(
        long id, bool resolved, int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        string[] path = [.. PullRequestPath(number, repo), "blocker-comments", Text(id)];
        var version = await CommentVersionAsync(path, cancellationToken).ConfigureAwait(false);
        _ = await RefusingConflictAsync(() => SendAsync<BitbucketDCComment>(
            HttpMethod.Put, Url(path), new TaskJson.State(version, resolved ? "RESOLVED" : "OPEN"), cancellationToken))
            .ConfigureAwait(false);
    }

    /// <summary><c>DELETE {PR}/blocker-comments/{id}?version=N</c> with the task's current version (<c>GET</c> just
    /// before); a 409 is <see cref="HostingErrorKind.ValidationFailed"/> with Data Center's message.</summary>
    public async Task DeleteTaskAsync(
        long id, int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        string[] path = [.. PullRequestPath(number, repo), "blocker-comments", Text(id)];
        var version = await CommentVersionAsync(path, cancellationToken).ConfigureAwait(false);
        _ = await RefusingConflictAsync(() => PerformAsync(
            HttpMethod.Delete, Url(path, [("version", Text(version))]), null, cancellationToken)).ConfigureAwait(false);
    }

    /// <summary>The current version of the comment at <paramref name="path"/>.</summary>
    private async Task<int> CommentVersionAsync(string[] path, CancellationToken cancellationToken)
    {
        var current = await GetAsync<BitbucketDCComment>(Url(path), cancellationToken).ConfigureAwait(false);
        return current.Version ?? throw HostingError.InvalidResponse("a comment without a version");
    }

    /// <summary><paramref name="work"/>, with Data Center's 409 (the task changed since, or it has replies) as
    /// <see cref="HostingErrorKind.ValidationFailed"/> with its message.</summary>
    private static async Task<T> RefusingConflictAsync<T>(Func<Task<T>> work)
    {
        try
        {
            return await work().ConfigureAwait(false);
        }
        catch (HostingError error) when (error is { Kind: HostingErrorKind.Http, Status: 409 })
        {
            throw HostingError.ValidationFailed(
                error.Text is { Length: > 0 } message ? message : "the task changed: reload the pull request");
        }
    }

    /// <summary>A blocker comment as a task: resolved when its <c>state</c> is <c>RESOLVED</c>, on its <c>parent</c>
    /// comment if any.</summary>
    private static HostedTask? TaskOf(BitbucketDCComment comment) =>
        comment.Id is { } id
            ? new HostedTask(
                id, comment.Text ?? "", comment.State == "RESOLVED", comment.Author?.Hosted, Date(comment.CreatedDate),
                comment.Parent?.Id, Date(comment.ResolvedDate), comment.Resolver?.Hosted)
            : null;

    /// <summary><c>GET {PR}/merge</c>: one failing, blocking check per veto, named by its summary (redacted and cut to
    /// 500 text elements, as an error's host message), and "Conflicts" when the pull request has conflicts; none for a
    /// pull request that is not open (409).</summary>
    public async Task<IReadOnlyList<HostedMergeCheck>> MergeChecksAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        BitbucketDCMergeStatus status;
        try
        {
            status = await GetAsync<BitbucketDCMergeStatus>(
                Url([.. PullRequestPath(number, repo), "merge"]), cancellationToken).ConfigureAwait(false);
        }
        catch (HostingError error) when (error is { Kind: HostingErrorKind.Http, Status: 409 })
        {
            return [];
        }

        var checks = (status.Vetoes ?? []).Select(veto => new HostedMergeCheck(
            HostWords(veto.SummaryMessage ?? veto.DetailedMessage ?? "Merge check"), "FAILED", Required: true,
            Blocking: true))
            .ToList();
        if (status.Conflicted == true)
            checks.Add(new HostedMergeCheck("Conflicts", "FAILED", Required: true, Blocking: true));
        return checks;
    }

    /// <summary>A host's text shown as is: redacted, then cut to 500 text elements (<see cref="HostingHttp.Error"/>'s
    /// host message).</summary>
    private static string HostWords(string text) => DisplayText.Capped(DisplayText.RedactSecrets(text), 500);

    // Mapping

    /// <summary>The head's <c>owner:branch</c> label is set only for a branch of the same repository (null for a fork's,
    /// or when Data Center leaves out the repositories). The requested reviewers are those who have not reviewed yet
    /// (<c>UNAPPROVED</c>). A merged pull request's <c>MergedAt</c> is its <c>closedDate</c>. <c>Mergeable</c> is left
    /// unknown (the merge state is a call of its own). The pull request's <c>version</c> is not kept: a write reads it
    /// again.</summary>
    private HostedPullRequest PullRequest(BitbucketDCPullRequest pr, HostedRepository repo)
    {
        var source = BranchName(pr.FromRef?.Id, pr.FromRef?.DisplayId) ?? "";
        var target = BranchName(pr.ToRef?.Id, pr.ToRef?.DisplayId) ?? "";
        var merged = pr.State == "MERGED";
        var waiting = (pr.Reviewers ?? []).Where(reviewer => reviewer.Status is not ("APPROVED" or "NEEDS_WORK"));
        return new HostedPullRequest
        {
            Id = pr.Id,
            Number = pr.Id,
            Title = pr.Title ?? "",
            State = pr.State == "OPEN" ? "open" : "closed",
            Draft = pr.Draft,
            User = pr.Author?.User?.Hosted,
            Body = pr.Description,
            BodyHTML = pr.Description is { } description ? MarkdownHTML(description) : null,
            HtmlURL = WebURL(new HostedWebTarget.PullRequest(pr.Id), repo)?.AbsoluteUri ?? "",
            Head = new HostedBranchRef
            {
                Label = IsSameRepository(pr) ? repo.Owner + ":" + source : null,
                Ref = source,
                Sha = pr.FromRef?.LatestCommit ?? "",
            },
            Base = new HostedBranchRef { Label = repo.Owner + ":" + target, Ref = target, Sha = pr.ToRef?.LatestCommit ?? "" },
            RequestedReviewers = [.. waiting.Select(reviewer => reviewer.User?.Hosted).OfType<HostedUser>()],
            CreatedAt = Date(pr.CreatedDate),
            UpdatedAt = Date(pr.UpdatedDate),
            MergedAt = merged ? Date(pr.ClosedDate) : null,
            Merged = merged,
        };
    }

    /// <summary>Whether <paramref name="repository"/> is <paramref name="repo"/> (the project key and the slug, without
    /// case).</summary>
    private static bool IsRepository(BitbucketDCRepository? repository, HostedRepository repo) =>
        repository is { Project.Key: { } key, Slug: { } slug } && repo.Path.Count == 2
        && key.ToLowerInvariant() == repo.Path[0].ToLowerInvariant()
        && slug.ToLowerInvariant() == repo.Path[1].ToLowerInvariant();

    /// <summary>Whether the source branch is in the destination repository (project key and slug, without
    /// case).</summary>
    private static bool IsSameRepository(BitbucketDCPullRequest pr) =>
        pr.FromRef?.Repository is { Project.Key: { } key, Slug: { } slug }
        && IsRepository(pr.ToRef?.Repository, new HostedRepository("", [key, slug]));

    /// <summary><see cref="ReviewsAsync"/>' reviews from a pull request's reviewers and participants (each user
    /// once).</summary>
    internal static IReadOnlyList<HostedReview> Reviews(BitbucketDCPullRequest pr)
    {
        ArgumentNullException.ThrowIfNull(pr);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var rows = new List<(string Key, HostedReview Review)>();
        foreach (var participant in (pr.Reviewers ?? []).Concat(pr.Participants ?? []))
        {
            if (participant.User is not { } user || (user.Slug ?? user.Name) is not { } key || !seen.Add(key))
                continue;
            var state = participant.Status switch
            {
                "APPROVED" => "APPROVED",
                "NEEDS_WORK" => "CHANGES_REQUESTED",
                _ => participant.Approved == true ? "APPROVED" : "",
            };
            if (state.Length == 0)
                continue;
            rows.Add((key, new HostedReview { Id = StableID("review", key), User = user.Hosted, State = state }));
        }

        return [.. rows.OrderBy(row => row.Key, StringComparer.Ordinal).Select(row => row.Review)];
    }

    // Threads

    /// <summary>A comment of a thread, with the comment it answers directly (null for the root).</summary>
    internal sealed record ThreadComment(BitbucketDCComment Comment, long Id, long? ParentID);

    /// <summary>A comment thread: its root's anchor (null for a general comment) and its comments, the root first, then
    /// its replies (any depth) oldest first.</summary>
    internal sealed record CommentThread(long RootID, BitbucketDCAnchor? Anchor, IReadOnlyList<ThreadComment> Comments)
    {
        /// <summary>An inline thread: its anchor names a file.</summary>
        public bool IsInline => !string.IsNullOrEmpty(Anchor?.Path);
    }

    private async Task<IReadOnlyList<CommentThread>> ThreadsAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken) =>
        Threads(await ActivitiesAsync(number, repo, cancellationToken).ConfigureAwait(false));

    /// <summary><c>GET {PR}/activities</c>, its pages read once for the reads of one detail load
    /// (<c>ActivityLoads</c>, keyed by the pull request's own path, so a write under it drops the read).</summary>
    private Task<IReadOnlyList<BitbucketDCActivity>> ActivitiesAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken)
    {
        var path = PullRequestPath(number, repo);
        var key = Url(path).AbsolutePath;
        var target = Url([.. path, "activities"]);
        return _memo.ActivityLoads
            .SharedAsync(key, () => ListAsync<BitbucketDCActivity>(target, CancellationToken.None))
            .WaitAsync(cancellationToken);
    }

    /// <summary>
    /// The comment threads of a pull request's activities, oldest root first. Only <c>COMMENTED</c> entries count;
    /// several can carry the same comment (added, replied to, edited), so a root is kept once, at its highest
    /// <c>version</c>, and a comment some entry nests as a reply is never a root. The anchor is the entry's
    /// <c>commentAnchor</c>, else the comment's own. Left out: deleted comments (a <c>DELETED</c> entry), pending ones (a
    /// draft only its author sees) and tasks (<c>BLOCKER</c>), each with the replies under it.
    /// </summary>
    internal static IReadOnlyList<CommentThread> Threads(IReadOnlyList<BitbucketDCActivity> activities)
    {
        ArgumentNullException.ThrowIfNull(activities);
        var commented = activities.Where(activity => activity.Action == "COMMENTED").ToList();
        var deleted = commented.Where(activity => activity.CommentAction == "DELETED")
            .Select(activity => activity.Comment?.Id).OfType<long>().ToHashSet();
        var nested = new HashSet<long>();
        foreach (var activity in commented)
        {
            var stack = new List<BitbucketDCComment>(activity.Comment?.Comments ?? []);
            while (stack.Count > 0)
            {
                var next = stack[^1];
                stack.RemoveAt(stack.Count - 1);
                if (next.Id is { } id)
                    nested.Add(id);
                stack.AddRange(next.Comments ?? []);
            }
        }

        var roots = new Dictionary<long, (BitbucketDCComment Comment, BitbucketDCAnchor? Anchor)>();
        foreach (var activity in commented)
        {
            if (activity.CommentAction == "DELETED" || activity.Comment is not { } comment || comment.Id is not { } id
                || nested.Contains(id) || deleted.Contains(id))
            {
                continue;
            }

            var hasKept = roots.TryGetValue(id, out var kept);
            var anchor = activity.CommentAnchor ?? comment.Anchor ?? (hasKept ? kept.Anchor : null);
            if (hasKept && (kept.Comment.Version ?? 0) >= (comment.Version ?? 0))
            {
                roots[id] = (kept.Comment, anchor);
                continue;
            }

            roots[id] = (comment, anchor);
        }

        bool IsShown(BitbucketDCComment comment) =>
            comment.State != "PENDING" && comment.Severity != "BLOCKER" && comment.Id is { } id && !deleted.Contains(id);

        var threads = new List<CommentThread>();
        foreach (var (id, root) in roots)
        {
            if (!IsShown(root.Comment))
                continue;
            var seen = new HashSet<long> { id };
            var replies = new List<ThreadComment>();
            var stack = (root.Comment.Comments ?? []).Select(comment => (Comment: comment, Parent: id)).ToList();
            while (stack.Count > 0)
            {
                var (comment, parent) = stack[^1];
                stack.RemoveAt(stack.Count - 1);
                if (!IsShown(comment) || comment.Id is not { } replyID || !seen.Add(replyID))
                    continue;
                replies.Add(new ThreadComment(comment, replyID, parent));
                stack.AddRange((comment.Comments ?? []).Select(child => (Comment: child, Parent: replyID)));
            }

            replies.Sort(Older);
            threads.Add(new CommentThread(id, root.Anchor, [new ThreadComment(root.Comment, id, null), .. replies]));
        }

        threads.Sort((a, b) => Older(a.Comments[0], b.Comments[0]));
        return threads;
    }

    /// <summary>Oldest first: by creation date (none as 0), then by id.</summary>
    private static int Older(ThreadComment a, ThreadComment b)
    {
        var byDate = (a.Comment.CreatedDate ?? 0).CompareTo(b.Comment.CreatedDate ?? 0);
        return byDate != 0 ? byDate : a.Id.CompareTo(b.Id);
    }

    /// <summary>A general comment: <c>ParentID</c> its direct parent, a root <c>Resolvable</c> where Data Center says
    /// whether its thread is resolved, rights from <c>permittedOperations</c>, and its version as
    /// <c>HostKey</c>.</summary>
    private static HostedComment Comment(ThreadComment entry)
    {
        var comment = entry.Comment;
        var isRoot = entry.ParentID is null;
        var resolved = isRoot && comment.ThreadResolved == true;
        return new HostedComment
        {
            Id = entry.Id,
            User = comment.Author?.Hosted,
            Body = comment.Text,
            BodyHTML = comment.Text is { } text ? MarkdownHTML(text) : null,
            CreatedAt = Date(comment.CreatedDate),
            UpdatedAt = Date(comment.UpdatedDate),
            ParentID = entry.ParentID,
            Resolvable = isRoot ? comment.ThreadResolved is not null : null,
            Resolved = isRoot ? comment.ThreadResolved : null,
            HostKey = comment.Version is { } version ? Text(version) : null,
            ViewerCanEdit = comment.PermittedOperations?.Editable ?? false,
            ViewerCanDelete = comment.PermittedOperations?.Deletable ?? false,
            ResolvedBy = resolved ? comment.ThreadResolver?.Hosted : null,
            ResolvedAt = resolved ? Date(comment.ThreadResolvedDate) : null,
        };
    }

    // Request bodies (Swift's local Encodable structs; a null member is left out, as Swift's encodeIfPresent)

    private static class CreateJson
    {
        internal sealed record Project([property: JsonPropertyName("key")] string Key);

        internal sealed record Repository(
            [property: JsonPropertyName("slug")] string Slug,
            [property: JsonPropertyName("project")] Project Project);

        internal sealed record Ref(
            [property: JsonPropertyName("id")] string Id,
            [property: JsonPropertyName("repository")] Repository Repository);

        internal sealed record Body(
            [property: JsonPropertyName("title")] string Title,
            [property: JsonPropertyName("description")] string? Description,
            [property: JsonPropertyName("fromRef")] Ref FromRef,
            [property: JsonPropertyName("toRef")] Ref ToRef,
            [property: JsonPropertyName("draft")] bool? Draft);
    }

    private static class ReviewersJson
    {
        internal sealed record Name([property: JsonPropertyName("name")] string Value);

        internal sealed record Reviewer([property: JsonPropertyName("user")] Name User);

        internal sealed record Body(
            [property: JsonPropertyName("version")] int Version,
            [property: JsonPropertyName("title")] string? Title,
            [property: JsonPropertyName("description")] string? Description,
            [property: JsonPropertyName("reviewers")] IReadOnlyList<Reviewer> Reviewers,
            [property: JsonPropertyName("draft")] bool? Draft);
    }

    private static class DescriptionJson
    {
        internal sealed record Body(
            [property: JsonPropertyName("version")] int Version,
            [property: JsonPropertyName("title")] string? Title,
            [property: JsonPropertyName("description")] string Description,
            [property: JsonPropertyName("reviewers")] IReadOnlyList<ReviewersJson.Reviewer> Reviewers,
            [property: JsonPropertyName("draft")] bool? Draft);
    }

    private static class ThreadJson
    {
        internal sealed record Body(
            [property: JsonPropertyName("version")] int Version,
            [property: JsonPropertyName("threadResolved")] bool ThreadResolved);
    }

    private static class ParticipantJson
    {
        internal sealed record Body(
            [property: JsonPropertyName("status")] string Status,
            [property: JsonPropertyName("lastReviewedCommit")] string? LastReviewedCommit);
    }

    private static class MergeJson
    {
        internal sealed record Body(
            [property: JsonPropertyName("version")] int Version,
            [property: JsonPropertyName("strategyId")] string StrategyId);

        internal sealed record Delete(
            [property: JsonPropertyName("name")] string Name,
            [property: JsonPropertyName("endPoint")] string EndPoint,
            [property: JsonPropertyName("dryRun")] bool DryRun = false);
    }

    private static class VersionJson
    {
        internal sealed record Body([property: JsonPropertyName("version")] int Version);
    }

    private static class CommentJson
    {
        internal sealed record Parent([property: JsonPropertyName("id")] long Id);

        internal sealed record Body(
            [property: JsonPropertyName("text")] string Text,
            [property: JsonPropertyName("parent")] Parent? Parent);
    }

    private static class EditJson
    {
        internal sealed record Body(
            [property: JsonPropertyName("version")] int Version,
            [property: JsonPropertyName("text")] string Text);
    }

    private static class InlineJson
    {
        internal sealed record Anchor(
            [property: JsonPropertyName("path")] string Path,
            [property: JsonPropertyName("srcPath")] string? SrcPath,
            [property: JsonPropertyName("line")] int Line,
            [property: JsonPropertyName("lineType")] string LineType,
            [property: JsonPropertyName("fileType")] string FileType,
            [property: JsonPropertyName("diffType")] string DiffType = "EFFECTIVE");

        internal sealed record Body(
            [property: JsonPropertyName("text")] string Text,
            [property: JsonPropertyName("anchor")] Anchor Anchor);
    }

    private static class TaskJson
    {
        internal sealed record Body([property: JsonPropertyName("text")] string Text);

        internal sealed record State(
            [property: JsonPropertyName("version")] int Version,
            [property: JsonPropertyName("state")] string Value);
    }
}
