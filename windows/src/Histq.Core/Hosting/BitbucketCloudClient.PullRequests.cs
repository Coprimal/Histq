// Bitbucket Cloud pull requests: lists, the detail and its parts (comments, inline threads, reviews, commits, diff,
// statuses), writes (create, reviewers, description, comments, threads, reviews, merge, decline), history entries,
// tasks, reports and merge checks. Ported from BitbucketCloudClient.swift at 76522de (see BitbucketCloudClient.cs for
// the differences from the Swift struct).
using System.Globalization;
using System.Text.Json.Serialization;

namespace Histq.Core;

public sealed partial class BitbucketCloudClient
{
    /// <summary>The body a deleted comment kept for its replies shows.</summary>
    internal const string DeletedText = "This comment was deleted";

    /// <summary>Bitbucket Cloud's strategy ids and the methods they are, in the merge dialog's order.</summary>
    private static readonly (string Id, HostedMergeMethod Method)[] Strategies =
    [
        ("merge_commit", HostedMergeMethod.Merge), ("squash", HostedMergeMethod.Squash),
        ("fast_forward", HostedMergeMethod.FastForward), ("squash_fast_forward", HostedMergeMethod.SquashFastForward),
        ("rebase_fast_forward", HostedMergeMethod.RebaseFastForward), ("rebase_merge", HostedMergeMethod.Rebase),
    ];

    /// <summary>The destination branch's strategies and default, which a pull request's response leaves out unless
    /// asked for (the rest of the response stays as it is).</summary>
    private static readonly (string Name, string Value)[] StrategyFields =
        [("fields", "+destination.branch.merge_strategies,+destination.branch.default_merge_strategy")];

    /// <summary>The merge checks' types in words, for a check Bitbucket gives no name.</summary>
    private static readonly Dictionary<string, string> CheckNames = new(StringComparer.Ordinal)
    {
        ["pullrequest_state_check"] = "Pull request is open", ["current_user_permission_check"] = "You can merge",
        ["git_mergeability_check"] = "No conflicts", ["standard_merge_check"] = "Merge check",
        ["custom_pre_merge_check"] = "Custom merge check", ["custom_on_merge_check"] = "Runs on merge",
        ["merge_queue_check"] = "Merge queue",
    };

    // Lists and the detail

    /// <summary><see cref="HostedListState.Closed"/> lists merged, declined and superseded pull requests (GitHub's
    /// <c>closed</c> does not tell them apart).</summary>
    public async Task<IReadOnlyList<HostedPullRequest>> PullRequestsAsync(
        HostedRepository repo, HostedListState state, CancellationToken cancellationToken = default)
    {
        string[] states = state switch
        {
            HostedListState.Open => ["OPEN"],
            HostedListState.Closed => ["MERGED", "DECLINED", "SUPERSEDED"],
            _ => ["OPEN", "MERGED", "DECLINED", "SUPERSEDED"],
        };
        var query = states.Select(value => ("state", value)).ToArray();
        var prs = await ListAsync<BitbucketPullRequest>(Url([.. RepoPath(repo), "pullrequests"], query), cancellationToken)
            .ConfigureAwait(false);
        return [.. prs.Select(pr => PullRequest(pr, repo))];
    }

    /// <summary>With <c>participants</c>, and <c>BodyHTML</c> from Bitbucket's rendered description. On an open pull
    /// request, the token's user may edit its description with write or admin permission on the repository, not only
    /// as its author (bitbucket.org lets them; a read-only user may not): <c>ViewerCanEditDescription</c> true then. A
    /// permission that could not be read leaves it to the app's author rule.</summary>
    public async Task<HostedPullRequest> PullRequestAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        var path = PullRequestPath(number, repo);
        var pr = await GetAsync<BitbucketPullRequest>(Url(path, StrategyFields), cancellationToken).ConfigureAwait(false);
        var pull = PullRequest(pr, repo);
        if (pr.State == "OPEN"
            && await MyPermissionAsync(repo, cancellationToken).ConfigureAwait(false) is "write" or "admin")
        {
            pull = pull with { ViewerCanEditDescription = true };
        }

        return pull;
    }

    /// <summary>
    /// The token's user's effective permission on <paramref name="repo"/> (<c>admin</c>, <c>write</c> or <c>read</c>),
    /// asked once per repository:
    /// <c>GET /user/workspaces/{workspace}/permissions/repositories?q=repository.full_name="&lt;ws&gt;/&lt;repo&gt;"</c>
    /// (scope <c>read:repository:bitbucket</c>). Null when the read fails or lists nothing (a public repository the user
    /// has no explicit permission on).
    /// </summary>
    private async Task<string?> MyPermissionAsync(HostedRepository repo, CancellationToken cancellationToken)
    {
        if (TryRepoPath(repo) is not { } path)
            return null;
        var fullName = string.Join("/", repo.Path);
        lock (_memo.Lock)
        {
            if (_memo.PermissionByRepo.TryGetValue(fullName, out var known))
                return known;
        }

        // The workspace is `path[1]` (`repositories/<ws>/<repo>`); the name goes in quotes: one with a quote or a
        // backslash is not asked about.
        if (fullName.Contains('"', StringComparison.Ordinal) || fullName.Contains('\\', StringComparison.Ordinal))
            return null;
        (string, string)[] query = [("q", $"repository.full_name=\"{fullName}\"")];
        var page = await TryAsync(() => GetAsync<PermissionJson.Page>(
            Url(["user", "workspaces", path[1], "permissions", "repositories"], query), cancellationToken))
            .ConfigureAwait(false);
        if (page?.Values?.Select(value => value.Value).OfType<string>().FirstOrDefault() is not { } permission)
            return null;
        lock (_memo.Lock)
            _memo.PermissionByRepo[fullName] = permission;
        return permission;
    }

    /// <summary>The repository's open pull requests by the token's user (BBQL <c>author.uuid</c>).</summary>
    public Task<IReadOnlyList<HostedIssue>> MyOpenPullRequestsAsync(
        HostedRepository repo, CancellationToken cancellationToken = default) =>
        OpenPullRequestsAsync("author.uuid", repo, cancellationToken);

    /// <summary>The repository's open pull requests with the token's user as a reviewer (BBQL
    /// <c>reviewers.uuid</c>).</summary>
    public Task<IReadOnlyList<HostedIssue>> ReviewRequestedPullRequestsAsync(
        HostedRepository repo, CancellationToken cancellationToken = default) =>
        OpenPullRequestsAsync("reviewers.uuid", repo, cancellationToken);

    /// <summary>The open pull requests whose BBQL <paramref name="field"/> is the token's user's uuid, as issue-shaped
    /// rows (<c>PullRequest</c> and <c>Draft</c> set).</summary>
    private async Task<IReadOnlyList<HostedIssue>> OpenPullRequestsAsync(
        string field, HostedRepository repo, CancellationToken cancellationToken)
    {
        var uuid = await MyUUIDAsync(cancellationToken).ConfigureAwait(false);
        (string, string)[] query = [("state", "OPEN"), ("q", field + "=" + BbqlString(uuid))];
        var prs = await ListAsync<BitbucketPullRequest>(Url([.. RepoPath(repo), "pullrequests"], query), cancellationToken)
            .ConfigureAwait(false);
        return [.. prs.Select(pr =>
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
                Comments = pr.CommentCount,
                CreatedAt = pull.CreatedAt,
                UpdatedAt = pull.UpdatedAt,
                PullRequest = new HostedIssue.PullRequestLink { Url = pull.HtmlURL },
                Draft = pull.Draft,
            };
        })];
    }

    // Comments, reviews and inline threads

    /// <summary>
    /// The comments of a pull request outside its inline threads, oldest first, replies included, each with its direct
    /// <c>ParentID</c> (Bitbucket nests to any depth): not pending (a draft only its author sees), and not deleted unless
    /// a comment below it is not, then shown as <see cref="DeletedText"/> with no rights. A top-level comment is
    /// <c>Resolvable</c>, resolved when it has a <c>resolution</c>. Rights: the author is the token's user (Bitbucket has
    /// no flag; none when the user cannot be read). <c>BodyHTML</c> is Bitbucket's rendered HTML.
    /// </summary>
    public async Task<IReadOnlyList<HostedComment>> CommentsAsync(
        HostedItem item, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item is not HostedItem.PullRequest)
            throw NoIssues();
        var comments = await PullRequestCommentsAsync(item.Number, repo, cancellationToken).ConfigureAwait(false);
        var roots = Roots(comments);
        var general = comments.Where(comment => roots[comment.Id].Inline is null && comment.Pending != true).ToList();
        var kept = KeptDeleted(general);
        var shown = general.Where(comment => comment.Deleted != true || kept.Contains(comment.Id)).ToList();
        if (shown.Count == 0)
            return [];
        var me = await TryAsync(() => MyUUIDAsync(cancellationToken)).ConfigureAwait(false);
        return [.. shown.Select(comment => Comment(comment, me))];
    }

    /// <summary>One review per participant who approved (<c>APPROVED</c>) or asked for changes
    /// (<c>CHANGES_REQUESTED</c>), sorted by uuid; the others have not reviewed (the pull request lists its reviewers in
    /// <c>RequestedReviewers</c>). Ids are synthetic, keyed by the user's uuid.</summary>
    public async Task<IReadOnlyList<HostedReview>> ReviewsAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        var pr = await GetAsync<BitbucketPullRequest>(Url(PullRequestPath(number, repo)), cancellationToken)
            .ConfigureAwait(false);
        var rows = new List<(string Uuid, HostedReview Review)>();
        foreach (var participant in pr.Participants ?? [])
        {
            if (participant.User?.Uuid is not { } uuid)
                continue;
            var state = participant.State == "changes_requested" ? "CHANGES_REQUESTED"
                : participant.State == "approved" || participant.Approved == true ? "APPROVED"
                : "";
            if (state.Length == 0)
                continue;
            rows.Add((uuid, new HostedReview
            {
                Id = StableID("review", uuid),
                User = participant.User?.Hosted,
                State = state,
                SubmittedAt = GitLabDate.Parse(participant.ParticipatedOn),
            }));
        }

        return [.. rows.OrderBy(row => row.Uuid, StringComparer.Ordinal).Select(row => row.Review)];
    }

    /// <summary>
    /// The comments of every inline thread (a top-level comment with <c>inline</c>), roots and replies, each reply
    /// pointing at its thread's top-level comment; not pending, and deleted only for a root that still has replies. The
    /// side and line come from the root's <c>inline</c>: <c>to</c> (the new line) is <c>RIGHT</c>, else <c>from</c> (the
    /// old line) <c>LEFT</c>; a multi-line comment starts at <c>start_to</c> or <c>start_from</c>. No diff hunk (no diff
    /// is read here): the caller cuts it from the file's current patch once it has the files.
    /// </summary>
    public async Task<IReadOnlyList<HostedReviewComment>> ReviewCommentsAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        var comments = await PullRequestCommentsAsync(number, repo, cancellationToken).ConfigureAwait(false);
        var roots = Roots(comments);
        var withReplies = comments.Select(comment => comment.Parent?.Id).OfType<long>().ToHashSet();
        var threaded = comments.Where(comment =>
            roots[comment.Id].Inline is not null && comment.Pending != true
            && (comment.Deleted != true || (comment.Parent is null && withReplies.Contains(comment.Id)))).ToList();
        if (threaded.Count == 0)
            return [];
        var me = await TryAsync(() => MyUUIDAsync(cancellationToken)).ConfigureAwait(false);
        var result = new List<HostedReviewComment>();
        foreach (var comment in threaded)
        {
            var root = roots[comment.Id];
            if (root.Inline is not { } inline)
                continue;
            var place = Place(inline);
            var deleted = comment.Deleted == true;
            var own = IsOwn(comment, me);
            result.Add(new HostedReviewComment
            {
                Id = comment.Id,
                InReplyToID = comment.Id == root.Id ? null : root.Id,
                Path = place.Path,
                Line = place.Line,
                OriginalLine = place.Line,
                StartLine = place.StartLine,
                OriginalStartLine = place.StartLine,
                Side = place.Side,
                Body = deleted ? null : comment.Content?.Raw,
                BodyHTML = deleted ? null : Html(comment.Content),
                User = comment.User?.Hosted,
                CreatedAt = GitLabDate.Parse(comment.CreatedOn),
                HtmlURL = comment.Links?.Html?.Href,
                ViewerCanEdit = own,
                ViewerCanDelete = own,
            });
        }

        return result;
    }

    /// <summary>A state for each inline thread: the root comment's id is its key (resolving takes it), resolved when the
    /// root has a <c>resolution</c>. Bitbucket says neither whether a thread is outdated (false) nor whether the token's
    /// user may resolve it (both flags true; Bitbucket refuses the others).</summary>
    public async Task<IReadOnlyList<HostedReviewThreadState>> ReviewThreadStatesAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        var comments = await PullRequestCommentsAsync(number, repo, cancellationToken).ConfigureAwait(false);
        var roots = comments
            .Where(comment => comment.Parent is null && comment.Inline is not null && comment.Pending != true).ToList();
        var path = RepoPath(repo);
        lock (_memo.Lock)
        {
            foreach (var root in roots)
                _memo.PullRequestByThread[root.Id] = (path, number);
        }

        return [.. roots.Select(root => new HostedReviewThreadState(
            Text(root.Id), root.Resolution is not null, false, true, true, root.Id))];
    }

    /// <summary>Read once for the reads of one detail load (<c>CommentLoads</c>, keyed by the pull request's
    /// path).</summary>
    private Task<IReadOnlyList<BitbucketComment>> PullRequestCommentsAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken)
    {
        var path = PullRequestPath(number, repo);
        var target = Url([.. path, "comments"]);
        return _memo.CommentLoads
            .SharedAsync(Url(path).AbsolutePath, () => ListAsync<BitbucketComment>(target, CancellationToken.None))
            .WaitAsync(cancellationToken);
    }

    // Commits, diff and statuses

    /// <summary>Oldest first: Bitbucket's list is reversed when its first commit's parent is the second (newest
    /// first).</summary>
    public async Task<IReadOnlyList<HostedCommit>> PullRequestCommitsAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        var commits = await ListAsync<BitbucketCommit>(Url([.. PullRequestPath(number, repo), "commits"]), cancellationToken)
            .ConfigureAwait(false);
        var newestFirst = commits.Count > 1
            && commits[0].Parents?.Any(parent => parent.Hash == commits[1].Hash) == true;
        return [.. (newestFirst ? commits.Reverse() : commits).Select(commit =>
        {
            var signature = Signature(commit.Author?.Raw);
            return new HostedCommit
            {
                Sha = commit.Hash,
                HtmlURL = commit.Links?.Html?.Href,
                Commit = new HostedCommit.Details
                {
                    Message = commit.Message ?? "",
                    Author = new HostedCommit.Signature
                    {
                        Name = signature.Name, Email = signature.Email, Date = GitLabDate.Parse(commit.Date),
                    },
                },
                Author = commit.Author?.User?.Hosted,
            };
        })];
    }

    /// <summary><c>GET .../diff</c>, which Bitbucket redirects (same origin, under <c>/2.0</c>) to the repository diff
    /// of the pull request: one git diff, split into its files.</summary>
    public async Task<IReadOnlyList<HostedPullRequestFile>> PullRequestFilesAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        var answer = await PerformAsync(
            HttpMethod.Get, Url([.. PullRequestPath(number, repo), "diff"]), null, cancellationToken, "text/plain")
            .ConfigureAwait(false);
        return HostedPullRequestFile.FromDiff(answer.Body);
    }

    /// <summary>The statuses of commit <paramref name="reference"/> (a sha, or a branch name), as check runs:
    /// <c>INPROGRESS</c> is <c>in_progress</c>, and <c>SUCCESSFUL</c>, <c>FAILED</c> and <c>STOPPED</c> are
    /// <c>completed</c> with <c>success</c>, <c>failure</c> and <c>cancelled</c>. Ids are synthetic, keyed by the
    /// status's key.</summary>
    public async Task<IReadOnlyList<HostedCheckRun>> CheckRunsAsync(
        string reference, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reference);
        var statuses = await ListAsync<BitbucketCommitStatus>(
            Url([.. RepoPath(repo), "commit", reference, "statuses"]), cancellationToken).ConfigureAwait(false);
        var ids = new SyntheticIds();
        return [.. statuses.Select(status =>
        {
            (string State, string? Conclusion) mapped = status.State switch
            {
                "SUCCESSFUL" => ("completed", "success"),
                "FAILED" => ("completed", "failure"),
                "STOPPED" => ("completed", "cancelled"),
                "INPROGRESS" => ("in_progress", null),
                _ => (status.State, null),
            };
            var (state, conclusion) = mapped;
            return new HostedCheckRun
            {
                Id = ids.Id("status", status.Key ?? status.Name ?? ""),
                Name = status.Name ?? status.Key ?? "",
                Status = state,
                Conclusion = conclusion,
                HtmlURL = status.Url,
                StartedAt = GitLabDate.Parse(status.CreatedOn),
                CompletedAt = state == "completed" ? GitLabDate.Parse(status.UpdatedOn) : null,
            };
        })];
    }

    // Writes

    /// <summary><c>POST .../pullrequests</c> with Bitbucket's <c>draft</c> field. Only a branch of the same repository:
    /// a fork's <c>owner:branch</c> head is refused.</summary>
    public async Task<HostedPullRequest> CreatePullRequestAsync(
        NewPullRequest pullRequest, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pullRequest);
        if (pullRequest.Head.Contains(':', StringComparison.Ordinal))
            throw HostingError.ValidationFailed("a pull request from a fork is not supported yet");
        var body = new CreateJson.Body(
            pullRequest.Title, new CreateJson.End(new CreateJson.Branch(pullRequest.Head)),
            new CreateJson.End(new CreateJson.Branch(pullRequest.Base)), pullRequest.Body, pullRequest.Draft);
        var pr = await SendAsync<BitbucketPullRequest>(
            HttpMethod.Post, Url([.. RepoPath(repo), "pullrequests"]), body, cancellationToken).ConfigureAwait(false);
        return PullRequest(pr, repo);
    }

    /// <summary>Adds <paramref name="users"/> (each by its <c>ReviewerID</c>, the uuid) to the reviewers, as GitHub
    /// does: Bitbucket's <c>reviewers</c> replaces the list, so the pull request's current reviewers are read first and
    /// kept, and its title is sent with them. A user without a uuid is refused before any request.</summary>
    public async Task RequestReviewersAsync(
        IReadOnlyList<HostedUser> users, int number, HostedRepository repo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(users);
        if (users.Count == 0)
            return;
        var added = users.Select(user => user.ReviewerID).OfType<string>().ToList();
        if (added.Count != users.Count)
            throw HostingError.ValidationFailed("a reviewer without a Bitbucket account id");
        var path = PullRequestPath(number, repo);
        var current = await GetAsync<BitbucketPullRequest>(Url(path), cancellationToken).ConfigureAwait(false);
        var uuids = (current.Reviewers ?? []).Select(reviewer => reviewer.Uuid).OfType<string>().ToList();
        foreach (var uuid in added)
        {
            if (!uuids.Contains(uuid, StringComparer.Ordinal))
                uuids.Add(uuid);
        }

        await SendAsync<BitbucketPullRequest>(
            HttpMethod.Put, Url(path),
            new ReviewersJson.Body(current.Title, [.. uuids.Select(uuid => new ReviewersJson.Reviewer(uuid))]),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary><c>PUT</c> the pull request with the new <c>description</c>: it is read first (its own URL, the one with
    /// the reviewers) and its title and reviewers are sent back, since a <c>PUT</c> without <c>reviewers</c> drops them.
    /// Only an open pull request can be changed: another one is refused unsent.</summary>
    public async Task EditDescriptionAsync(
        HostedItem item, HostedRepository repo, string body, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(body);
        if (item is not HostedItem.PullRequest)
            throw NoIssues();
        var path = PullRequestPath(item.Number, repo);
        var current = await GetAsync<BitbucketPullRequest>(Url(path), cancellationToken).ConfigureAwait(false);
        if (current.State != "OPEN")
            throw HostingError.ValidationFailed("only an open pull request's description can be edited");
        var reviewers = (current.Reviewers ?? []).Select(reviewer => reviewer.Uuid).OfType<string>()
            .Select(uuid => new ReviewersJson.Reviewer(uuid)).ToList();
        await SendAsync<BitbucketPullRequest>(
            HttpMethod.Put, Url(path), new DescriptionJson.Body(current.Title, body, reviewers), cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<HostedComment> CommentAsync(
        HostedItem item, HostedRepository repo, string body, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item is not HostedItem.PullRequest)
            throw NoIssues();
        return Created(await PostCommentAsync(body, null, item.Number, repo, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>A comment whose <c>parent</c> is the thread's root comment.</summary>
    public async Task<HostedReviewComment> ReplyAsync(
        HostedThreadRef thread, int number, HostedRepository repo, string body,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(thread);
        var comment = await PostCommentAsync(body, thread.RootCommentID, number, repo, cancellationToken)
            .ConfigureAwait(false);
        return Created(comment, thread.RootCommentID, "");
    }

    /// <summary><c>POST</c> (resolve) or <c>DELETE</c> (reopen) <c>.../comments/&lt;root&gt;/resolve</c>, for a thread
    /// this client mapped in <see cref="ReviewThreadStatesAsync"/> (the state has no repository or pull request).
    /// Bitbucket's 409 on resolving says it already is.</summary>
    public async Task<bool> SetReviewThreadAsync(
        HostedReviewThreadState state, bool resolved, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        (IReadOnlyList<string> Path, int Number)? target = null;
        if (long.TryParse(state.Id, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var root))
        {
            lock (_memo.Lock)
            {
                if (_memo.PullRequestByThread.TryGetValue(root, out var found))
                    target = found;
            }
        }

        if (target is not { } thread)
            throw HostingError.ValidationFailed("an unknown Bitbucket thread: reload the pull request");
        string[] path = [.. thread.Path, "pullrequests", Text(thread.Number), "comments", Text(root), "resolve"];
        return await SetResolutionAsync(path, resolved, cancellationToken).ConfigureAwait(false);
    }

    /// <summary><c>APPROVE</c> (<c>POST .../approve</c>) and <c>REQUEST_CHANGES</c> (<c>POST .../request-changes</c>)
    /// post a non-empty body as a comment only once Bitbucket accepted them; <c>COMMENT</c> posts the body as a comment.
    /// The review's id follows <see cref="ReviewsAsync"/>.</summary>
    public async Task<HostedReview> ReviewAsync(
        int number, HostedRepository repo, HostedReviewEvent reviewEvent, string? body,
        CancellationToken cancellationToken = default)
    {
        var path = PullRequestPath(number, repo);
        var text = string.IsNullOrEmpty(body) ? null : body;
        if (reviewEvent == HostedReviewEvent.Comment)
        {
            if (text is null)
                throw HostingError.ValidationFailed("a comment needs a body");
            var id = StableID("review", await MyUUIDAsync(cancellationToken).ConfigureAwait(false));
            var comment = Comment(await PostCommentAsync(text, null, number, repo, cancellationToken).ConfigureAwait(false));
            return new HostedReview
            {
                Id = id,
                User = comment.User,
                State = "COMMENTED",
                Body = comment.Body,
                BodyHTML = comment.BodyHTML,
                HtmlURL = comment.HtmlURL,
                SubmittedAt = comment.CreatedAt,
            };
        }

        var approve = reviewEvent == HostedReviewEvent.Approve;
        var answer = await PerformAsync(
            HttpMethod.Post, Url([.. path, approve ? "approve" : "request-changes"]), null, cancellationToken)
            .ConfigureAwait(false);
        var participant = HostingHttp.Decode<BitbucketPullRequest.Participant>(answer.Body);
        if (text is not null)
            await PostCommentAsync(text, null, number, repo, cancellationToken).ConfigureAwait(false);
        var uuid = participant.User?.Uuid ?? await MyUUIDAsync(cancellationToken).ConfigureAwait(false);
        return new HostedReview
        {
            Id = StableID("review", uuid),
            User = participant.User?.Hosted,
            State = approve ? "APPROVED" : "CHANGES_REQUESTED",
            Body = text,
            BodyHTML = text is null ? null : MarkdownHtml.Html(text),
            SubmittedAt = GitLabDate.Parse(participant.ParticipatedOn) ?? DateTimeOffset.Now,
        };
    }

    /// <summary><c>DELETE .../approve</c>: withdraws the token's user's approval.</summary>
    public async Task UnapproveAsync(int number, HostedRepository repo, CancellationToken cancellationToken = default) =>
        await PerformAsync(HttpMethod.Delete, Url([.. PullRequestPath(number, repo), "approve"]), null, cancellationToken)
            .ConfigureAwait(false);

    /// <summary>
    /// Bitbucket's merge takes no head to pin, so the pull request is read again first: its source commit (<c>hash</c>,
    /// usually abbreviated) and <paramref name="sha"/> must name the same commit (one a prefix of the other,
    /// <paramref name="sha"/> hex and at least 7 digits), else <see cref="HostingErrorKind.HeadChanged"/>, as for
    /// Bitbucket's own 409 ("one of the refs changed"). The method is refused unsent when the destination branch does
    /// not allow it, and a 400 (cannot merge) is <see cref="HostingErrorKind.ValidationFailed"/>. A 202 (a merge queue,
    /// or a slow merge) is polled through its task status, built from the task id at the end of <c>Location</c> (never
    /// requested as given), until <c>SUCCESS</c>.
    /// </summary>
    public Task MergeAsync(
        int number, HostedRepository repo, HostedMergeMethod method, string sha,
        CancellationToken cancellationToken = default) =>
        MergeAsync(number, repo, method, sha, new HostedMergeOptions(), cancellationToken);

    /// <summary>The plain <c>MergeAsync</c> with <c>close_source_branch</c> when
    /// <see cref="HostedMergeOptions.DeleteSourceBranch"/> is set.</summary>
    public async Task MergeAsync(
        int number, HostedRepository repo, HostedMergeMethod method, string sha, HostedMergeOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sha);
        ArgumentNullException.ThrowIfNull(options);
        if (sha.Length < 7 || !sha.All(char.IsAsciiHexDigit))
            throw HostingError.HeadChanged();
        var path = PullRequestPath(number, repo);
        var current = await GetAsync<BitbucketPullRequest>(Url(path, StrategyFields), cancellationToken)
            .ConfigureAwait(false);
        var head = (current.Source?.Commit?.Hash ?? "").ToLowerInvariant();
        var expected = sha.ToLowerInvariant();
        if (head.Length < 7
            || !(head.StartsWith(expected, StringComparison.Ordinal) || expected.StartsWith(head, StringComparison.Ordinal)))
        {
            throw HostingError.HeadChanged();
        }

        var strategy = Strategy(method)
            ?? throw HostingError.ValidationFailed("Bitbucket Cloud has no such merge strategy");
        if (current.Destination?.Branch?.MergeStrategies is { } allowed && !allowed.Contains(strategy, StringComparer.Ordinal))
            throw HostingError.ValidationFailed($"this repository does not allow the {strategy} strategy");
        HostingResponse answer;
        try
        {
            answer = await PerformAsync(
                HttpMethod.Post, Url([.. path, "merge"]), Json(new MergeJson.Body(strategy, options.DeleteSourceBranch)),
                cancellationToken).ConfigureAwait(false);
        }
        catch (HostingError error) when (IsHttp(error, 409))
        {
            throw HostingError.HeadChanged();
        }
        catch (HostingError error) when (IsHttp(error, 400))
        {
            throw HostingError.ValidationFailed(string.IsNullOrEmpty(error.Text) ? "Bitbucket did not merge it" : error.Text);
        }

        if (answer.StatusCode != 202)
            return;
        string[] statusPath = [.. path, "merge", "task-status"];
        // Bitbucket took the merge: a status link this client does not follow is no failure of it.
        var taskID = TaskID(answer.Header("Location"), statusPath)
            ?? throw HostingError.ValidationFailed("Bitbucket queued the merge: reload to see when it is done");
        await WaitForMergeAsync(Url([.. statusPath, taskID]), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Polls a merge task up to <see cref="MergePolls"/> times: <c>PENDING</c> waits, <c>SUCCESS</c> is done, a
    /// 400 (the merge failed, or the pull request left the merge queue) is
    /// <see cref="HostingErrorKind.ValidationFailed"/> with Bitbucket's message, a 409
    /// <see cref="HostingErrorKind.HeadChanged"/>.</summary>
    private async Task WaitForMergeAsync(Uri status, CancellationToken cancellationToken)
    {
        for (var poll = 0; poll < MergePolls; poll++)
        {
            await Task.Delay(MergePollDelay, cancellationToken).ConfigureAwait(false);
            HostingResponse answer;
            try
            {
                answer = await PerformAsync(HttpMethod.Get, status, null, cancellationToken).ConfigureAwait(false);
            }
            catch (HostingError error) when (IsHttp(error, 400))
            {
                throw HostingError.ValidationFailed(
                    string.IsNullOrEmpty(error.Text) ? "Bitbucket did not merge it" : error.Text);
            }
            catch (HostingError error) when (IsHttp(error, 409))
            {
                throw HostingError.HeadChanged();
            }

            if (HostingHttp.Decode<BitbucketMergeTask>(answer.Body).TaskStatus == "SUCCESS")
                return;
        }

        throw HostingError.ValidationFailed(
            "Bitbucket is still merging this pull request (it may wait in a merge queue): reload it later.");
    }

    private static bool IsHttp(HostingError error, int status) =>
        error.Kind == HostingErrorKind.Http && error.Status == status;

    /// <summary>The task id of a 202's <c>Location</c>: resolved against <see cref="ApiBase"/>, it must be on its origin
    /// with a path of exactly <paramref name="segments"/> (compared without case, percent-encoded as <see cref="Url"/>
    /// does) plus one plain segment, the id; null otherwise.</summary>
    private string? TaskID(string? location, IReadOnlyList<string> segments)
    {
        if (location is null || !Uri.TryCreate(ApiBase, location, out var target)
            || !HostingHttp.IsSameOrigin(target, ApiBase))
        {
            return null;
        }

        var prefix = Url(segments).AbsolutePath.ToLowerInvariant() + "/";
        var path = target.AbsolutePath;
        if (!path.ToLowerInvariant().StartsWith(prefix, StringComparison.Ordinal))
            return null;
        path = path[prefix.Length..];
        if (path.EndsWith('/'))
            path = path[..^1];
        if (path.Contains('/', StringComparison.Ordinal))
            return null;
        var id = Uri.UnescapeDataString(path);
        return id is "" or "." or ".." || id.Contains('/', StringComparison.Ordinal) ? null : id;
    }

    /// <summary>Declines (<paramref name="open"/> false) a pull request; Bitbucket cannot reopen one, and has no issues
    /// here.</summary>
    public async Task SetOpenAsync(
        bool open, HostedItem item, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item is not HostedItem.PullRequest)
            throw NoIssues();
        if (open)
            throw HostingError.ValidationFailed("Bitbucket cannot reopen a declined pull request");
        await PerformAsync(HttpMethod.Post, Url([.. PullRequestPath(item.Number, repo), "decline"]), null, cancellationToken)
            .ConfigureAwait(false);
    }

    // Comment interactions

    /// <summary><c>POST .../comments</c> with <c>parent</c> the general comment answered (any comment: Bitbucket nests to
    /// any depth). A review comment's ref is refused unsent (the thread <c>ReplyAsync</c> answers inline
    /// threads).</summary>
    public async Task<HostedComment> ReplyAsync(
        HostedCommentRef comment, HostedItem item, HostedRepository repo, string body,
        CancellationToken cancellationToken = default)
    {
        var number = GeneralTarget(comment, item);
        var reply = Created(await PostCommentAsync(body, comment.Id, number, repo, cancellationToken).ConfigureAwait(false));
        return reply with { ParentID = reply.ParentID ?? comment.Id };
    }

    /// <summary><c>POST</c> (resolve) or <c>DELETE</c> (reopen) <c>.../comments/&lt;root&gt;/resolve</c> on a top-level
    /// general comment (Bitbucket answers 403 for a reply); its 409 on resolving says it already is.</summary>
    public async Task<bool> SetGeneralThreadAsync(
        HostedCommentRef root, HostedItem item, HostedRepository repo, bool resolved,
        CancellationToken cancellationToken = default)
    {
        var number = GeneralTarget(root, item);
        string[] path = [.. PullRequestPath(number, repo), "comments", Text(root.Id), "resolve"];
        return await SetResolutionAsync(path, resolved, cancellationToken).ConfigureAwait(false);
    }

    /// <summary><c>PUT .../comments/&lt;id&gt;</c> with only the new <c>content.raw</c>, a general or an inline comment
    /// alike.</summary>
    public async Task EditCommentAsync(
        HostedCommentRef comment, HostedItem item, HostedRepository repo, string body,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(comment);
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(body);
        if (item is not HostedItem.PullRequest)
            throw NoIssues();
        await SendAsync<BitbucketComment>(
            HttpMethod.Put, Url([.. PullRequestPath(item.Number, repo), "comments", Text(comment.Id)]),
            new CommentJson.Body(new CommentJson.Content(body)), cancellationToken).ConfigureAwait(false);
    }

    /// <summary><c>DELETE .../comments/&lt;id&gt;</c>, answered 204 without a body.</summary>
    public async Task DeleteCommentAsync(
        HostedCommentRef comment, HostedItem item, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(comment);
        ArgumentNullException.ThrowIfNull(item);
        if (item is not HostedItem.PullRequest)
            throw NoIssues();
        await PerformAsync(
            HttpMethod.Delete, Url([.. PullRequestPath(item.Number, repo), "comments", Text(comment.Id)]), null,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary><c>POST .../comments</c> with <c>inline</c>: <c>path</c> (the new path; Bitbucket has no old path),
    /// <c>to</c> the new line for an added or context line, <c>from</c> the old line for a removed one, and for a range
    /// <c>start_to</c> or <c>start_from</c> on the same side. Refused unsent when the line, or a range's first line, is
    /// missing on its side (a range across sides is not documented). Bitbucket takes no commit, so <c>HeadSHA</c> is not
    /// sent.</summary>
    public async Task<HostedReviewComment> CreateInlineCommentAsync(
        HostedInlinePosition position, int number, HostedRepository repo, string body,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(position);
        ArgumentNullException.ThrowIfNull(body);
        var newSide = position.LineKind != HostedLineKind.Removed;
        var (line, start) = newSide
            ? (position.NewLine, position.StartNewLine)
            : (position.OldLine, position.StartOldLine);
        if (line is not { } end)
            throw HostingError.ValidationFailed($"no line on the {(newSide ? "new" : "old")} side");
        if (start is null && (position.StartOldLine is not null || position.StartNewLine is not null))
            throw HostingError.ValidationFailed("a range must start on the same side it ends");
        var inline = newSide
            ? new InlineJson.Inline(position.Path, To: end, StartTo: start)
            : new InlineJson.Inline(position.Path, From: end, StartFrom: start);
        var comment = await SendAsync<BitbucketComment>(
            HttpMethod.Post, Url([.. PullRequestPath(number, repo), "comments"]),
            new InlineJson.Body(new CommentJson.Content(body), inline), cancellationToken).ConfigureAwait(false);
        return Created(comment, null, position.Path);
    }

    /// <summary>The pull request number of a general comment write; an issue or a review comment's ref is refused
    /// unsent.</summary>
    private static int GeneralTarget(HostedCommentRef comment, HostedItem item)
    {
        ArgumentNullException.ThrowIfNull(comment);
        ArgumentNullException.ThrowIfNull(item);
        if (item is not HostedItem.PullRequest)
            throw NoIssues();
        if (comment.Kind != HostedCommentKind.General)
            throw HostingError.ValidationFailed("not a general Bitbucket comment");
        return item.Number;
    }

    /// <summary><c>POST</c> (resolve) or <c>DELETE</c> (reopen) the resolve path of a top-level comment: a 409 on
    /// resolving says it already is.</summary>
    private async Task<bool> SetResolutionAsync(string[] path, bool resolved, CancellationToken cancellationToken)
    {
        try
        {
            await PerformAsync(resolved ? HttpMethod.Post : HttpMethod.Delete, Url(path), null, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (HostingError error) when (resolved && IsHttp(error, 409))
        {
            return true;
        }

        return resolved;
    }

    private Task<BitbucketComment> PostCommentAsync(
        string body, long? parent, int number, HostedRepository repo, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return SendAsync<BitbucketComment>(
            HttpMethod.Post, Url([.. PullRequestPath(number, repo), "comments"]),
            new CommentJson.Body(new CommentJson.Content(body), parent is { } id ? new CommentJson.Parent(id) : null),
            cancellationToken);
    }

    // History entries, tasks, reports and merge checks

    /// <summary>
    /// The history entries of <c>/activity</c> in Bitbucket's words, oldest first, from its <c>update</c> snapshots
    /// taken in date order (the first "Opened the pull request"; then each change of the source commit "Updated the pull
    /// request with N commits: &lt;links&gt;", the commits between the two from the pull request's commits; of the state
    /// "Merged" / "Declined the pull request"; of the title or description "edited the title" / "edited the
    /// description"; of the reviewers "added" / "removed N reviewer(s)" with their names), and its <c>approval</c> and
    /// <c>changes_requested</c> entries; then the tasks' "created a task" and "resolved a task" with their text (the
    /// v2.0 activity has no task entries: they come from <c>/tasks</c>, the last resolution only). Comments are left out
    /// (read on their own). Histq's words are escaped in <c>TextHTML</c> and <c>DetailHTML</c>.
    /// </summary>
    public async Task<IReadOnlyList<HostedTimelineEvent>> TimelineEventsAsync(
        HostedItem item, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item is not HostedItem.PullRequest)
            throw NoIssues();
        var number = item.Number;
        var path = PullRequestPath(number, repo);
        using var sideCancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var commits = TryAsync(() => PullRequestCommitsAsync(number, repo, sideCancel.Token));
        var tasks = TryAsync(() => TasksAsync(number, repo, sideCancel.Token));
        try
        {
            var activity = await ListAsync<BitbucketActivity>(Url([.. path, "activity"]), cancellationToken)
                .ConfigureAwait(false);
            return Events(
                activity, await commits.ConfigureAwait(false) ?? [], await tasks.ConfigureAwait(false) ?? [],
                sha => WebURL(new HostedWebTarget.Commit(sha), repo)?.AbsoluteUri);
        }
        finally
        {
            await EndSideReadAsync(commits, sideCancel).ConfigureAwait(false);
            await EndSideReadAsync(tasks, sideCancel).ConfigureAwait(false);
        }
    }

    /// <summary><see cref="TimelineEventsAsync"/>' entries from <paramref name="activity"/>, with
    /// <paramref name="commits"/> (oldest first) naming each update's commits, and <paramref name="tasks"/>' creations
    /// and resolutions.</summary>
    internal static IReadOnlyList<HostedTimelineEvent> Events(
        IReadOnlyList<BitbucketActivity> activity, IReadOnlyList<HostedCommit> commits, IReadOnlyList<HostedTask> tasks,
        Func<string, string?> commitURL)
    {
        var events = new List<HostedTimelineEvent>();

        void AddHosted(
            string id, HostedUser? actor, DateTimeOffset? date, string text, string action, string? html = null,
            string? detail = null) =>
            events.Add(new HostedTimelineEvent(
                id, actor, date, text, html ?? $"<p>{MarkdownHtml.Escape(text)}</p>", action, DetailHTML: detail));

        void Add(
            string id, BitbucketAccount? actor, string? date, string text, string action, string? html = null,
            string? detail = null) =>
            AddHosted(id, actor?.Hosted, GitLabDate.Parse(date), text, action, html, detail);

        // "+ Ann, Bob": the names of the reviewers an update added or removed.
        static string? Names(string sign, IReadOnlyList<BitbucketAccount> accounts)
        {
            var list = accounts.Select(account => account.Hosted.Name ?? account.Hosted.Login).ToList();
            if (list.Count == 0)
                return null;
            return $"<p>{sign} " + string.Join(", ", list.Select(name => $"<b>{MarkdownHtml.Escape(name)}</b>")) + "</p>";
        }

        static string Reviewers(int count) => $"{Text(count)} {(count == 1 ? "reviewer" : "reviewers")}";

        var updates = activity.Select(entry => entry.Update).OfType<BitbucketActivity.UpdateInfo>()
            .Select((update, offset) => (Update: update, Offset: offset))
            .OrderBy(entry => GitLabDate.Parse(entry.Update.Date) ?? DateTimeOffset.MinValue)
            .ThenBy(entry => entry.Offset)
            .Select(entry => entry.Update)
            .ToList();
        BitbucketActivity.UpdateInfo? previous = null;
        for (var index = 0; index < updates.Count; index++)
        {
            var update = updates[index];
            var id = $"update-{Text(index)}";
            if (previous is not { } before)
            {
                Add(id, update.Author, update.Date, "Opened the pull request", "opened");
                previous = update;
                continue;
            }

            var old = before.Source?.Commit?.Hash ?? "";
            var now = update.Source?.Commit?.Hash ?? "";
            if (now.Length > 0 && old.Length > 0 && !old.StartsWith(now, StringComparison.Ordinal)
                && !now.StartsWith(old, StringComparison.Ordinal))
            {
                var between = CommitsBetween(commits, old, now);
                var noun = between.Count == 1 ? "commit" : "commits";
                var links = between.Select(commit =>
                {
                    var hash = MarkdownHtml.Escape(Prefix(commit.Sha, 7));
                    return commitURL(commit.Sha) is { } url ? $"<a href=\"{MarkdownHtml.Escape(url)}\">{hash}</a>" : hash;
                }).ToList();
                // Commits not found (a force push dropped the old head from the list): no count rather than a wrong one.
                var text = between.Count == 0
                    ? "Updated the pull request"
                    : $"Updated the pull request with {Text(between.Count)} {noun}";
                Add(id + "-commits", update.Author, update.Date, text, "commit",
                    html: $"<p>{text}" + (links.Count == 0 ? "" : ": " + string.Join(", ", links)) + "</p>");
            }

            if (update.State != before.State)
            {
                switch (update.State)
                {
                    case "MERGED":
                        Add(id + "-state", update.Author, update.Date, "Merged the pull request", "merged");
                        break;
                    case "DECLINED":
                        Add(id + "-state", update.Author, update.Date, "Declined the pull request", "declined");
                        break;
                }
            }

            if (update.Title is { } title && before.Title is { } wasTitle && title != wasTitle)
                Add(id + "-title", update.Author, update.Date, "edited the title", "title");
            if (update.Description is { } description && before.Description is { } wasDescription
                && description != wasDescription)
            {
                Add(id + "-description", update.Author, update.Date, "edited the description", "description");
            }

            // The update's own list of what changed, else the two snapshots' difference.
            IReadOnlyList<BitbucketAccount> added = [], removed = [];
            if (update.Changes?.Reviewers is { } change)
            {
                added = change.Added ?? [];
                removed = change.Removed ?? [];
            }
            else if (update.Reviewers is { } nowReviewers && before.Reviewers is { } wasReviewers)
            {
                var nowIDs = nowReviewers.Select(account => account.Uuid).OfType<string>().ToHashSet(StringComparer.Ordinal);
                var wasIDs = wasReviewers.Select(account => account.Uuid).OfType<string>().ToHashSet(StringComparer.Ordinal);
                added = [.. nowReviewers.Where(account => account.Uuid is { } uuid && !wasIDs.Contains(uuid))];
                removed = [.. wasReviewers.Where(account => account.Uuid is { } uuid && !nowIDs.Contains(uuid))];
            }

            if (added.Count > 0)
            {
                Add(id + "-added", update.Author, update.Date, $"added {Reviewers(added.Count)}", "reviewer",
                    detail: Names("+", added));
            }

            if (removed.Count > 0)
            {
                Add(id + "-removed", update.Author, update.Date, $"removed {Reviewers(removed.Count)}", "reviewer",
                    detail: Names("−", removed));
            }

            previous = update;
        }

        for (var index = 0; index < activity.Count; index++)
        {
            var entry = activity[index];
            if (entry.Approval is { } approval)
            {
                Add($"approval-{Text(index)}", approval.User, approval.Date, "Approved the pull request", "approved");
            }

            if (entry.ChangesRequested is { } request)
            {
                Add($"changes-{Text(index)}", request.User, request.Date, "Requested changes", "changes_requested");
            }
        }

        foreach (var task in tasks)
        {
            var text = MarkdownHtml.Escape(task.Body);
            AddHosted($"task-{Text(task.Id)}-created", task.Creator, task.CreatedAt, "created a task", "task",
                detail: $"<p class=\"task\">☐ {text}</p>");
            if (task.IsResolved && task.ResolvedAt is { } date)
            {
                AddHosted($"task-{Text(task.Id)}-resolved", task.ResolvedBy, date, "resolved a task", "task",
                    detail: $"<p class=\"task done\">☑ {text}</p>");
            }
        }

        return events;
    }

    /// <summary>The commits after <paramref name="old"/> up to and with <paramref name="now"/> in
    /// <paramref name="commits"/> (oldest first), matched by prefix (Bitbucket's snapshots abbreviate hashes); none when
    /// either is not there.</summary>
    private static IReadOnlyList<HostedCommit> CommitsBetween(IReadOnlyList<HostedCommit> commits, string old, string now)
    {
        int? IndexOf(string hash)
        {
            for (var index = 0; index < commits.Count; index++)
            {
                var sha = commits[index].Sha;
                if (sha.StartsWith(hash, StringComparison.Ordinal) || hash.StartsWith(sha, StringComparison.Ordinal))
                    return index;
            }

            return null;
        }

        if (IndexOf(now) is not { } end)
            return [];
        var start = IndexOf(old) is { } found ? found + 1 : 0;
        return start <= end ? [.. commits.Skip(start).Take(end - start + 1)] : [];
    }

    /// <summary>The pull request's tasks, oldest first.</summary>
    public async Task<IReadOnlyList<HostedTask>> TasksAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        var tasks = await ListAsync<BitbucketTask>(Url([.. PullRequestPath(number, repo), "tasks"]), cancellationToken)
            .ConfigureAwait(false);
        return [.. tasks.Select(MappedTask)];
    }

    /// <summary><c>POST .../tasks</c> with the raw text.</summary>
    public async Task<HostedTask> CreateTaskAsync(
        int number, HostedRepository repo, string body, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(body);
        var task = await SendAsync<BitbucketTask>(
            HttpMethod.Post, Url([.. PullRequestPath(number, repo), "tasks"]),
            new TaskJson.Body(new Dictionary<string, string> { ["raw"] = body }), cancellationToken).ConfigureAwait(false);
        return MappedTask(task);
    }

    /// <summary><c>PUT .../tasks/{id}</c> with the state only.</summary>
    public async Task SetTaskAsync(
        long id, bool resolved, int number, HostedRepository repo, CancellationToken cancellationToken = default) =>
        await PerformAsync(
            HttpMethod.Put, Url([.. PullRequestPath(number, repo), "tasks", Text(id)]),
            Json(new Dictionary<string, string> { ["state"] = resolved ? "RESOLVED" : "UNRESOLVED" }), cancellationToken)
            .ConfigureAwait(false);

    /// <summary><c>DELETE .../tasks/{id}</c>.</summary>
    public async Task DeleteTaskAsync(
        long id, int number, HostedRepository repo, CancellationToken cancellationToken = default) =>
        await PerformAsync(
            HttpMethod.Delete, Url([.. PullRequestPath(number, repo), "tasks", Text(id)]), null, cancellationToken)
            .ConfigureAwait(false);

    private static HostedTask MappedTask(BitbucketTask task) =>
        new(task.Id, task.Content?.Raw ?? "", task.State == "RESOLVED", task.Creator?.Hosted,
            GitLabDate.Parse(task.CreatedOn), task.Comment?.Id, GitLabDate.Parse(task.ResolvedOn), task.ResolvedBy?.Hosted);

    /// <summary><c>GET .../commit/{sha}/reports</c>: the Code Insights reports, named by their title (else their
    /// reporter), their page only when it is https.</summary>
    public async Task<IReadOnlyList<HostedReport>> ReportsAsync(
        string sha, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sha);
        if (sha.Length < 7 || !sha.All(char.IsAsciiHexDigit))
            return [];
        var reports = await ListAsync<BitbucketReport>(Url([.. RepoPath(repo), "commit", sha, "reports"]), cancellationToken)
            .ConfigureAwait(false);
        return [.. reports.Select((report, index) =>
        {
            Uri? link = report.Link is { } text && Uri.TryCreate(text, UriKind.Absolute, out var url)
                && url.Scheme == Uri.UriSchemeHttps ? url : null;
            return new HostedReport(
                report.Uuid ?? report.ExternalId ?? $"report-{Text(index)}", report.Title ?? report.Reporter ?? "Report",
                report.Result, report.ReportType, report.Reporter, link);
        })];
    }

    /// <summary><c>GET .../mergeability/checks</c>, each named by Bitbucket where it gives a name, else by its
    /// type.</summary>
    public async Task<IReadOnlyList<HostedMergeCheck>> MergeChecksAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        var checks = await ListAsync<BitbucketMergeCheck>(
            Url([.. PullRequestPath(number, repo), "mergeability", "checks"]), cancellationToken).ConfigureAwait(false);
        return [.. checks.Select(check => new HostedMergeCheck(
            check.Name ?? CheckNames.GetValueOrDefault(check.Type ?? "") ?? "Merge check", check.Status ?? "UNKNOWN",
            check.Required ?? false, check.Blocking ?? false))];
    }

    // Mapping

    /// <summary>The head's <c>owner:branch</c> label is set only for a branch of the same repository (null for a fork's,
    /// or when Bitbucket leaves out the repositories). A merged pull request's <c>MergedAt</c> is its last
    /// update.</summary>
    private HostedPullRequest PullRequest(BitbucketPullRequest pr, HostedRepository repo)
    {
        var source = pr.Source?.Branch?.Name ?? "";
        var target = pr.Destination?.Branch?.Name ?? "";
        var merged = pr.State == "MERGED";
        var (allowed, preferred) = MergeMethodsOf(pr.Destination?.Branch);
        return new HostedPullRequest
        {
            Id = pr.Id,
            Number = pr.Id,
            Title = pr.Title,
            State = pr.State == "OPEN" ? "open" : "closed",
            Draft = pr.Draft,
            User = pr.Author?.Hosted,
            Body = pr.Summary?.Raw,
            BodyHTML = pr.Rendered?.Description?.Html ?? pr.Summary?.Html,
            HtmlURL = pr.Links?.Html?.Href ?? WebURL(new HostedWebTarget.PullRequest(pr.Id), repo)?.AbsoluteUri ?? "",
            Head = new HostedBranchRef
            {
                Label = IsSameRepository(pr) ? repo.Owner + ":" + source : null,
                Ref = source,
                Sha = pr.Source?.Commit?.Hash ?? "",
            },
            Base = new HostedBranchRef
            {
                Label = repo.Owner + ":" + target, Ref = target, Sha = pr.Destination?.Commit?.Hash ?? "",
            },
            RequestedReviewers = pr.Reviewers?.Select(reviewer => reviewer.Hosted).ToList(),
            CreatedAt = GitLabDate.Parse(pr.CreatedOn),
            UpdatedAt = GitLabDate.Parse(pr.UpdatedOn),
            MergedAt = merged ? GitLabDate.Parse(pr.UpdatedOn) : null,
            Merged = merged,
            AllowedMergeMethods = allowed,
            DefaultMergeMethod = preferred,
            ClosesSourceBranch = pr.CloseSourceBranch,
            OpenTaskCount = pr.TaskCount,
            MergedBy = merged ? pr.ClosedBy?.Hosted : null,
            MergeCommitSHA = merged ? pr.MergeCommit?.Hash : null,
            // Only an open pull request's description changes; on one, its author's (left to the app).
            ViewerCanEditDescription = pr.State != "OPEN" ? false : null,
        };
    }

    /// <summary>The strategy id of <paramref name="method"/>; null for Data Center's
    /// <see cref="HostedMergeMethod.FastForwardIfPossible"/>.</summary>
    internal static string? Strategy(HostedMergeMethod method)
    {
        foreach (var (id, known) in Strategies)
        {
            if (known == method)
                return id;
        }

        return null;
    }

    /// <summary>The pull request's allowed methods from its destination branch, in the dialog's order (unknown ids left
    /// out; none left reads as null), and its default when that is one of them (Swift's
    /// <c>mergeMethods(_:)</c>).</summary>
    internal static (IReadOnlyList<HostedMergeMethod>? Allowed, HostedMergeMethod? Default) MergeMethodsOf(
        BitbucketPullRequest.Endpoint.BranchInfo? branch)
    {
        if (branch?.MergeStrategies is not { } ids)
            return (null, null);
        var allowed = Strategies.Where(strategy => ids.Contains(strategy.Id, StringComparer.Ordinal))
            .Select(strategy => strategy.Method).ToList();
        if (allowed.Count == 0)
            return (null, null);
        HostedMergeMethod? preferred = null;
        foreach (var (id, method) in Strategies)
        {
            if (id == branch.DefaultMergeStrategy)
            {
                preferred = method;
                break;
            }
        }

        return (allowed, preferred is { } chosen && allowed.Contains(chosen) ? chosen : null);
    }

    /// <summary>Whether the source branch is in the destination repository (by uuid, else by full name).</summary>
    private static bool IsSameRepository(BitbucketPullRequest pr)
    {
        if (pr.Source?.Repository is not { } source || pr.Destination?.Repository is not { } destination)
            return false;
        if (source.Uuid is { } a && destination.Uuid is { } b)
            return a == b;
        if (source.FullName is not { } sourceName || destination.FullName is not { } destinationName)
            return false;
        return sourceName.ToLowerInvariant() == destinationName.ToLowerInvariant();
    }

    /// <summary>Each comment's thread root, the top-level comment up its <c>parent</c> chain (as far as the list has
    /// it).</summary>
    private static Dictionary<long, BitbucketComment> Roots(IReadOnlyList<BitbucketComment> comments)
    {
        var byID = new Dictionary<long, BitbucketComment>();
        foreach (var comment in comments)
            byID.TryAdd(comment.Id, comment);
        var roots = new Dictionary<long, BitbucketComment>();
        foreach (var comment in comments)
        {
            var root = comment;
            var steps = 0;
            while (root.Parent is { } parent && byID.TryGetValue(parent.Id, out var above) && steps < comments.Count)
            {
                root = above;
                steps++;
            }

            roots[comment.Id] = root;
        }

        return roots;
    }

    /// <summary>The path, side, line and first line of an inline comment: <c>to</c> is the new line (<c>RIGHT</c>), else
    /// <c>from</c> the old one (<c>LEFT</c>); the first line of a multi-line comment is <c>start_to</c> or
    /// <c>start_from</c> on the same side.</summary>
    private static (string Path, string Side, int? Line, int? StartLine) Place(BitbucketComment.InlinePlace inline)
    {
        var (side, line, start) = inline.To is { } to
            ? ("RIGHT", (int?)to, inline.StartTo)
            : ("LEFT", inline.From, inline.StartFrom);
        int? startLine = start is { } first && line is { } last && first < last ? first : null;
        return (inline.Path ?? "", side, line, startLine);
    }

    /// <summary>The deleted comments to keep: those with a comment below them (any depth) that is not
    /// deleted.</summary>
    private static HashSet<long> KeptDeleted(IReadOnlyList<BitbucketComment> comments)
    {
        var parents = new Dictionary<long, long?>();
        foreach (var comment in comments)
            parents.TryAdd(comment.Id, comment.Parent?.Id);
        var kept = new HashSet<long>();
        foreach (var comment in comments)
        {
            if (comment.Deleted == true)
                continue;
            var next = comment.Parent?.Id;
            var steps = 0;
            while (next is { } id && steps < comments.Count && kept.Add(id))
            {
                next = parents.TryGetValue(id, out var above) ? above : null;
                steps++;
            }
        }

        return kept;
    }

    /// <summary>Whether the token's user (<paramref name="viewer"/>, its uuid) wrote <paramref name="comment"/>, and it
    /// is not deleted.</summary>
    private static bool IsOwn(BitbucketComment comment, string? viewer) =>
        viewer is not null && comment.User?.Uuid is { } author && comment.Deleted != true && author == viewer;

    /// <summary>A general comment: <c>ParentID</c> its direct parent, a top-level one <c>Resolvable</c>, rights when
    /// <paramref name="viewer"/> wrote it, and <see cref="DeletedText"/> (no rights) for a deleted one.</summary>
    private static HostedComment Comment(BitbucketComment comment, string? viewer = null)
    {
        var deleted = comment.Deleted == true;
        var own = IsOwn(comment, viewer);
        var topLevel = comment.Parent is null;
        return new HostedComment
        {
            Id = comment.Id,
            User = comment.User?.Hosted,
            Body = deleted ? DeletedText : comment.Content?.Raw,
            BodyHTML = deleted ? MarkdownHtml.Html(DeletedText) : Html(comment.Content),
            HtmlURL = comment.Links?.Html?.Href,
            CreatedAt = GitLabDate.Parse(comment.CreatedOn),
            UpdatedAt = GitLabDate.Parse(comment.UpdatedOn),
            ParentID = comment.Parent?.Id,
            Resolvable = topLevel ? !deleted : null,
            Resolved = topLevel ? comment.Resolution is not null : null,
            ViewerCanEdit = own,
            ViewerCanDelete = own,
        };
    }

    /// <summary>A general comment the token's user just wrote: theirs to edit and delete.</summary>
    private static HostedComment Created(BitbucketComment comment) =>
        Comment(comment) with { ViewerCanEdit = true, ViewerCanDelete = true };

    /// <summary>An inline comment the token's user just wrote, placed by its <c>inline</c> (else on
    /// <paramref name="fallbackPath"/>).</summary>
    private static HostedReviewComment Created(BitbucketComment comment, long? root, string fallbackPath)
    {
        (string Path, string Side, int? Line, int? StartLine)? place = comment.Inline is { } inline ? Place(inline) : null;
        return new HostedReviewComment
        {
            Id = comment.Id,
            InReplyToID = root,
            Path = place?.Path ?? fallbackPath,
            Line = place?.Line,
            OriginalLine = place?.Line,
            StartLine = place?.StartLine,
            OriginalStartLine = place?.StartLine,
            Side = place?.Side,
            Body = comment.Content?.Raw,
            BodyHTML = Html(comment.Content),
            User = comment.User?.Hosted,
            CreatedAt = GitLabDate.Parse(comment.CreatedOn),
            HtmlURL = comment.Links?.Html?.Href,
            ViewerCanEdit = true,
            ViewerCanDelete = true,
        };
    }

    /// <summary>The name and email of a commit author's <c>Name &lt;email&gt;</c>.</summary>
    private static (string? Name, string? Email) Signature(string? raw)
    {
        if (raw is null)
            return (null, null);
        var open = raw.LastIndexOf('<');
        if (open < 0 || !raw.EndsWith('>'))
            return (raw, null);
        var name = TrimmingSpaces(raw[..open]);
        return (name.Length == 0 ? null : name, raw[(open + 1)..^1]);
    }

    /// <summary>Swift's <c>trimmingCharacters(in: .whitespaces)</c>: spaces (Unicode <c>Zs</c>) and tabs, not line
    /// breaks.</summary>
    private static string TrimmingSpaces(string text)
    {
        static bool IsSpace(char c) => c == '\t' || char.GetUnicodeCategory(c) == UnicodeCategory.SpaceSeparator;
        var start = 0;
        var end = text.Length;
        while (start < end && IsSpace(text[start]))
            start++;
        while (end > start && IsSpace(text[end - 1]))
            end--;
        return text[start..end];
    }

    /// <summary>Swift's <c>String(text.prefix(count))</c>: the first <paramref name="count"/> text elements.</summary>
    private static string Prefix(string text, int count)
    {
        var info = new StringInfo(text);
        return info.LengthInTextElements <= count ? text : info.SubstringByTextElements(0, count);
    }

    // Request bodies (the Swift methods' local Encodable structs)

    private static class CreateJson
    {
        internal sealed record Branch([property: JsonPropertyName("name")] string Name);

        internal sealed record End([property: JsonPropertyName("branch")] Branch Branch);

        internal sealed record Body(
            [property: JsonPropertyName("title")] string Title,
            [property: JsonPropertyName("source")] End Source,
            [property: JsonPropertyName("destination")] End Destination,
            [property: JsonPropertyName("description")] string? Description,
            [property: JsonPropertyName("draft")] bool Draft);
    }

    private static class ReviewersJson
    {
        internal sealed record Reviewer([property: JsonPropertyName("uuid")] string Uuid);

        internal sealed record Body(
            [property: JsonPropertyName("title")] string Title,
            [property: JsonPropertyName("reviewers")] IReadOnlyList<Reviewer> Reviewers);
    }

    private static class DescriptionJson
    {
        internal sealed record Body(
            [property: JsonPropertyName("title")] string Title,
            [property: JsonPropertyName("description")] string Description,
            [property: JsonPropertyName("reviewers")] IReadOnlyList<ReviewersJson.Reviewer> Reviewers);
    }

    private static class CommentJson
    {
        internal sealed record Content([property: JsonPropertyName("raw")] string Raw);

        internal sealed record Parent([property: JsonPropertyName("id")] long Id);

        internal sealed record Body(
            [property: JsonPropertyName("content")] Content Content,
            [property: JsonPropertyName("parent")] Parent? Parent = null);
    }

    private static class InlineJson
    {
        internal sealed record Inline(
            [property: JsonPropertyName("path")] string Path,
            [property: JsonPropertyName("from")] int? From = null,
            [property: JsonPropertyName("to")] int? To = null,
            [property: JsonPropertyName("start_from")] int? StartFrom = null,
            [property: JsonPropertyName("start_to")] int? StartTo = null);

        internal sealed record Body(
            [property: JsonPropertyName("content")] CommentJson.Content Content,
            [property: JsonPropertyName("inline")] Inline Inline);
    }

    private static class MergeJson
    {
        /// <summary><c>close_source_branch</c> is left out when null: the pull request's own setting
        /// applies.</summary>
        internal sealed record Body(
            [property: JsonPropertyName("merge_strategy")] string Strategy,
            [property: JsonPropertyName("close_source_branch")] bool? CloseSourceBranch = null);
    }

    private static class TaskJson
    {
        internal sealed record Body([property: JsonPropertyName("content")] IReadOnlyDictionary<string, string> Content);
    }
}
