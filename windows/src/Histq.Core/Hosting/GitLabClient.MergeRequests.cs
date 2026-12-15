// The GitLab client's merge request reads and writes: the lists (the project's and the token's user's), the single
// merge request with the merge box's extras (read once per detail load), its reviews and approvals, commits, diffs and
// checks, opening one, reviewers, labels and assignees, closing and reopening, the description, approving, requesting
// changes, merging, rebasing and applying suggestions.
// Ported from GitLabClient.swift at 76522de (see GitLabClient.cs for the differences).
using System.Globalization;
using System.Text.Json.Serialization;

namespace Histq.Core;

public sealed partial class GitLabClient
{
    /// <summary><see cref="HostedListState.Closed"/> lists closed and merged merge requests (GitLab tells them apart,
    /// GitHub's <c>closed</c> does not).</summary>
    public async Task<IReadOnlyList<HostedPullRequest>> PullRequestsAsync(
        HostedRepository repo, HostedListState state, CancellationToken cancellationToken = default)
    {
        string[] path = [.. ProjectPath(repo), "merge_requests"];
        string[] states = state switch
        {
            HostedListState.Open => ["opened"],
            HostedListState.Closed => ["closed", "merged"],
            _ => ["all"],
        };
        var result = new List<HostedPullRequest>();
        foreach (var value in states)
        {
            var page = await ListAsync<GitLabMergeRequest>(
                Url(path, new Dictionary<string, string> { ["state"] = value, ["with_labels_details"] = "true" }),
                cancellationToken).ConfigureAwait(false);
            result.AddRange(page.Select(mr => PullRequest(mr, repo)));
        }

        return result;
    }

    /// <summary>With <c>render_html=true</c>, so <c>BodyHTML</c> is GitLab's rendered description.</summary>
    public async Task<HostedPullRequest> PullRequestAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default) =>
        PullRequest(await MergeRequestAsync(number, repo, cancellationToken).ConfigureAwait(false), repo);

    /// <summary>The project's open merge requests by the token's user (<c>author_id</c>).</summary>
    public Task<IReadOnlyList<HostedIssue>> MyOpenPullRequestsAsync(
        HostedRepository repo, CancellationToken cancellationToken = default) =>
        OpenMergeRequestsAsync("author_id", repo, cancellationToken);

    /// <summary>The project's open merge requests with the token's user as a reviewer (<c>reviewer_id</c>).</summary>
    public Task<IReadOnlyList<HostedIssue>> ReviewRequestedPullRequestsAsync(
        HostedRepository repo, CancellationToken cancellationToken = default) =>
        OpenMergeRequestsAsync("reviewer_id", repo, cancellationToken);

    /// <summary>
    /// One review per user: <c>APPROVED</c> for each user in the approvals' <c>approved_by</c>, else the reviewer's
    /// state (<c>requested_changes</c> as <c>CHANGES_REQUESTED</c>, <c>reviewed</c> as <c>COMMENTED</c>,
    /// <c>unapproved</c> as <c>DISMISSED</c>). A reviewer who has not reviewed yet is no review: the merge request lists
    /// them in <c>RequestedReviewers</c>. Ids are synthetic, keyed by the user's id.
    /// </summary>
    public async Task<IReadOnlyList<HostedReview>> ReviewsAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        string[] path = [.. ProjectPath(repo), "merge_requests", Text(number)];
        var approvalsAnswer = SharedApprovalsAsync(number, repo, cancellationToken);
        using var reviewersCancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var reviewersAnswer = ListAsync<GitLabReviewer>(Url([.. path, "reviewers"]), reviewersCancel.Token);
        try
        {
            var approvers = (await approvalsAnswer.ConfigureAwait(false)).ApprovedBy ?? [];
            var reviewers = await reviewersAnswer.ConfigureAwait(false);
            var rows = new Dictionary<long, (GitLabUser User, string State, string? Date)>();
            foreach (var approver in approvers)
                rows[approver.User.Id] = (approver.User, "APPROVED", approver.ApprovedAt);
            foreach (var reviewer in reviewers)
            {
                if (rows.ContainsKey(reviewer.User.Id) || ReviewState(reviewer.State) is not { } state)
                    continue;
                rows[reviewer.User.Id] = (reviewer.User, state, reviewer.CreatedAt);
            }

            var ids = new SyntheticIds();
            return
            [
                .. rows.Keys.Order().Select(userID =>
                {
                    var row = rows[userID];
                    return new HostedReview
                    {
                        Id = ids.Id("review", Text(userID)),
                        User = row.User.Hosted,
                        State = row.State,
                        SubmittedAt = GitLabDate.Parse(row.Date),
                    };
                }),
            ];
        }
        finally
        {
            await EndSideReadAsync(reviewersAnswer, reviewersCancel).ConfigureAwait(false);
        }
    }

    /// <summary>GitLab lists them newest first; reversed.</summary>
    public async Task<IReadOnlyList<HostedCommit>> PullRequestCommitsAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        var commits = await ListAsync<GitLabCommit>(
            Url([.. ProjectPath(repo), "merge_requests", Text(number), "commits"]), cancellationToken)
            .ConfigureAwait(false);
        return
        [
            .. commits.Reverse().Select(commit => new HostedCommit
            {
                Sha = commit.Id,
                HtmlURL = commit.WebUrl,
                Commit = new HostedCommit.Details
                {
                    Message = commit.Message ?? commit.Title ?? "",
                    Author = new HostedCommit.Signature
                    {
                        Name = commit.AuthorName,
                        Email = commit.AuthorEmail,
                        Date = GitLabDate.Parse(commit.AuthoredDate),
                    },
                },
                Author = null,
            }),
        ];
    }

    /// <summary><c>GET .../diffs</c>: GitLab's <c>diff</c> is already header-less hunks. A binary, collapsed or too
    /// large file has no patch; the line counts are read from the patch.</summary>
    public async Task<IReadOnlyList<HostedPullRequestFile>> PullRequestFilesAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        var diffs = await ListAsync<GitLabDiff>(
            Url([.. ProjectPath(repo), "merge_requests", Text(number), "diffs"]), cancellationToken)
            .ConfigureAwait(false);
        return
        [
            .. diffs.Select(diff =>
            {
                var patch = diff.Diff is { Length: > 0 } text && diff.TooLarge != true && diff.Collapsed != true
                    ? text
                    : null;
                var lines = patch?.Split('\n') ?? [];
                var status = diff.NewFile == true ? "added"
                    : diff.DeletedFile == true ? "removed"
                    : diff.RenamedFile == true ? "renamed"
                    : "modified";
                return new HostedPullRequestFile(
                    diff.NewPath, status, lines.Count(line => line.StartsWith('+')),
                    lines.Count(line => line.StartsWith('-')), patch,
                    diff.RenamedFile == true ? diff.OldPath : null);
            }),
        ];
    }

    /// <summary>
    /// The checks of the open merge request whose head is <paramref name="reference"/> (a commit sha; anything else, or
    /// a sha no open merge request has, gives none): the commit's statuses on the source branch (its CI jobs and
    /// outside statuses), and the merge request's head pipeline as one more run when that list misses it (a merge
    /// request pipeline, which runs on <c>refs/merge-requests/&lt;iid&gt;/head</c>, a merged-results one on
    /// <c>refs/merge-requests/&lt;iid&gt;/merge</c> whose sha is the temporary merge commit, or no status at all) and the
    /// merge request's head is still <paramref name="reference"/>. Status ids are GitLab's; the pipeline's is synthetic,
    /// probed against them.
    /// </summary>
    public async Task<IReadOnlyList<HostedCheckRun>> CheckRunsAsync(
        string reference, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reference);
        var key = ProjectID(repo) + "\0" + reference;
        int? iid = HeadIid(key);
        if (iid is null)
        {
            _ = await PullRequestsAsync(repo, HostedListState.Open, cancellationToken).ConfigureAwait(false);
            iid = HeadIid(key);
        }

        if (iid is not { } number)
            return [];
        var detail = await MergeRequestAsync(number, repo, cancellationToken).ConfigureAwait(false);
        var statuses = await ListAsync<GitLabCommitStatus>(
            Url([.. ProjectPath(repo), "repository", "commits", reference, "statuses"],
                new Dictionary<string, string> { ["ref"] = detail.SourceBranch }),
            cancellationToken).ConfigureAwait(false);
        var ids = new SyntheticIds();
        foreach (var status in statuses)
            ids.Reserve(status.Id);
        var runs = statuses.Select(status =>
        {
            var (state, conclusion) = CheckState(status.Status, status.AllowFailure ?? false);
            return new HostedCheckRun
            {
                Id = status.Id,
                Name = status.Name,
                Status = state,
                Conclusion = conclusion,
                HtmlURL = status.TargetUrl,
                StartedAt = GitLabDate.Parse(status.StartedAt),
                CompletedAt = GitLabDate.Parse(status.FinishedAt),
            };
        }).ToList();
        if (detail.HeadPipeline is { } pipeline && detail.Sha == reference
            && (pipeline.Ref != detail.SourceBranch || statuses.Count == 0))
        {
            var (state, conclusion) = CheckState(pipeline.Status, false);
            runs.Insert(0, new HostedCheckRun
            {
                Id = ids.Id("pipeline", Text(pipeline.Id)),
                Name = $"Pipeline #{Text(pipeline.Id)}",
                Status = state,
                Conclusion = conclusion,
                HtmlURL = pipeline.WebUrl,
                StartedAt = GitLabDate.Parse(pipeline.StartedAt),
                CompletedAt = GitLabDate.Parse(pipeline.FinishedAt),
            });
        }

        return runs;
    }

    /// <summary>The merge request this client last mapped with head <paramref name="key"/> (project id, NUL,
    /// sha).</summary>
    private int? HeadIid(string key)
    {
        lock (_memo.Lock)
            return _memo.MergeRequestByHead.TryGetValue(key, out var iid) ? iid : null;
    }

    // Writes

    /// <summary><c>POST /projects/:id/merge_requests</c>. A draft is a <c>Draft: </c> title prefix (GitLab has no draft
    /// field), not added to a title that already has one of GitLab's draft prefixes (<c>Draft:</c>, <c>[Draft]</c>,
    /// <c>(Draft)</c>). Only a branch of the same project: a fork's <c>owner:branch</c> head is refused.</summary>
    public async Task<HostedPullRequest> CreatePullRequestAsync(
        NewPullRequest pullRequest, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pullRequest);
        if (pullRequest.Head.Contains(':', StringComparison.Ordinal))
            throw HostingError.ValidationFailed("a merge request from a fork is not supported yet");
        var lowered = pullRequest.Title.ToLowerInvariant();
        var isDraftTitle = new[] { "draft:", "[draft]", "(draft)" }
            .Any(prefix => lowered.StartsWith(prefix, StringComparison.Ordinal));
        var title = pullRequest.Draft && !isDraftTitle ? "Draft: " + pullRequest.Title : pullRequest.Title;
        var mr = await SendAsync<GitLabMergeRequest>(
            HttpMethod.Post, Url([.. ProjectPath(repo), "merge_requests"]),
            new CreateJson.Body(pullRequest.Head, pullRequest.Base, title, pullRequest.Body), cancellationToken)
            .ConfigureAwait(false);
        return PullRequest(mr, repo);
    }

    /// <summary>Adds <paramref name="users"/> to the reviewers, as GitHub does: GitLab's <c>reviewer_ids</c> replaces
    /// the list, so the merge request's current reviewers are read first and kept.</summary>
    public async Task RequestReviewersAsync(
        IReadOnlyList<HostedUser> users, int number, HostedRepository repo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(users);
        if (users.Count == 0)
            return;
        var path = ItemPath(new HostedItem.PullRequest(number), repo);
        var current = await GetAsync<GitLabMergeRequest>(Url(path), cancellationToken).ConfigureAwait(false);
        await SendAsync<Updated>(
            HttpMethod.Put, Url(path),
            new Dictionary<string, IReadOnlyList<long>> { ["reviewer_ids"] = Ids(current.Reviewers ?? [], users) },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary><c>add_labels</c>, which keeps the item's other labels (an unknown label is created).</summary>
    public async Task AddLabelsAsync(
        IReadOnlyList<string> names, HostedItem item, HostedRepository repo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(names);
        ArgumentNullException.ThrowIfNull(item);
        if (names.Count == 0)
            return;
        try
        {
            await SendAsync<Updated>(
                HttpMethod.Put, Url(ItemPath(item, repo)),
                new Dictionary<string, string> { ["add_labels"] = string.Join(",", names) }, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            HostingCache.Shared.Forget(["labels"], _cacheKey, repo);
        }
    }

    /// <summary>Adds <paramref name="users"/> to the assignees, as GitHub does: the item's current assignees are read
    /// first and kept.</summary>
    public async Task AddAssigneesAsync(
        IReadOnlyList<HostedUser> users, HostedItem item, HostedRepository repo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(users);
        ArgumentNullException.ThrowIfNull(item);
        if (users.Count == 0)
            return;
        try
        {
            var path = ItemPath(item, repo);
            var current = await GetAsync<AssigneesJson.Assigned>(Url(path), cancellationToken).ConfigureAwait(false);
            await SendAsync<Updated>(
                HttpMethod.Put, Url(path),
                new Dictionary<string, IReadOnlyList<long>> { ["assignee_ids"] = Ids(current.Assignees ?? [], users) },
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            HostingCache.Shared.Forget(["assignableUsers"], _cacheKey, repo);
        }
    }

    /// <summary><c>state_event=close|reopen</c>.</summary>
    public async Task SetOpenAsync(
        bool open, HostedItem item, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        await SendAsync<Updated>(
            HttpMethod.Put, Url(ItemPath(item, repo)),
            new Dictionary<string, string> { ["state_event"] = open ? "reopen" : "close" }, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary><c>PUT</c> the merge request or issue with the new <c>description</c>. Its author and Developers may;
    /// the client reads no access level of the token's user, so the action is offered
    /// (<c>ViewerCanEditDescription</c>) and GitLab's 403 tells anyone else.</summary>
    public async Task EditDescriptionAsync(
        HostedItem item, HostedRepository repo, string body, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(body);
        await SendAsync<Updated>(
            HttpMethod.Put, Url(ItemPath(item, repo)), new Dictionary<string, string> { ["description"] = body },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// <c>APPROVE</c> approves (pinned to the head this client last mapped, so a push since then is a 409, thrown as
    /// <see cref="HostingErrorKind.HeadChanged"/>) and posts a non-empty body as a note; <c>COMMENT</c> posts the body
    /// as a note. GitLab answers 401 when it refuses the approval (already approved, not allowed): a 401 that the
    /// forced token refresh does not clear is ValidationFailed, not Unauthorized. <c>REQUEST_CHANGES</c> runs GraphQL's
    /// <c>mergeRequestRequestChanges</c> (REST has it only through draft notes), then posts a non-empty body as a note
    /// once it succeeded; a GraphQL error, top-level or the mutation's, is thrown as
    /// <see cref="HostingErrorKind.GraphQL"/> and posts nothing. The review's id follows <see cref="ReviewsAsync"/>.
    /// </summary>
    public async Task<HostedReview> ReviewAsync(
        int number, HostedRepository repo, HostedReviewEvent reviewEvent, string? body,
        CancellationToken cancellationToken = default)
    {
        var path = ItemPath(new HostedItem.PullRequest(number), repo);
        var text = string.IsNullOrEmpty(body) ? null : body;
        if (reviewEvent == HostedReviewEvent.RequestChanges)
            return await RequestChangesAsync(number, repo, text, cancellationToken).ConfigureAwait(false);
        var me = await MyIDAsync(cancellationToken).ConfigureAwait(false);
        var id = new SyntheticIds().Id("review", Text(me));
        if (reviewEvent == HostedReviewEvent.Comment)
        {
            if (text is null)
                throw HostingError.ValidationFailed("a comment needs a body");
            var note = await CommentAsync(new HostedItem.PullRequest(number), repo, text, cancellationToken)
                .ConfigureAwait(false);
            return new HostedReview
            {
                Id = id,
                User = note.User,
                State = "COMMENTED",
                Body = note.Body,
                BodyHTML = note.BodyHTML,
                HtmlURL = note.HtmlURL,
                SubmittedAt = note.CreatedAt,
            };
        }

        var key = ProjectID(repo) + "\0" + Text(number);
        string? head;
        lock (_memo.Lock)
            head = _memo.HeadByMergeRequest.TryGetValue(key, out var sha) ? sha : null;
        GitLabApprovals approvals;
        try
        {
            approvals = await SendAsync<GitLabApprovals>(
                HttpMethod.Post, Url([.. path, "approve"]),
                head is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["sha"] = head },
                cancellationToken).ConfigureAwait(false);
        }
        catch (HostingError error) when (error is { Kind: HostingErrorKind.Http, Status: 409 })
        {
            throw HostingError.HeadChanged();
        }
        catch (HostingError error) when (error.Kind == HostingErrorKind.Unauthorized)
        {
            throw HostingError.ValidationFailed(
                "GitLab refused the approval: you may already have approved, or you may not be allowed to "
                + "approve this merge request.");
        }

        if (text is not null)
            _ = await CommentAsync(new HostedItem.PullRequest(number), repo, text, cancellationToken).ConfigureAwait(false);
        var approver = approvals.ApprovedBy?.FirstOrDefault(entry => entry.User.Id == me);
        return new HostedReview
        {
            Id = id,
            User = approver?.User.Hosted,
            State = "APPROVED",
            Body = text,
            BodyHTML = text is null ? null : MarkdownHTML(text),
            SubmittedAt = GitLabDate.Parse(approver?.ApprovedAt) ?? DateTimeOffset.UtcNow,
        };
    }

    /// <summary>The <c>REQUEST_CHANGES</c> review: the mutation, with the project's full path and the merge request's
    /// iid as variables, then the body as a note only once it succeeded (a refused mutation leaves no note).</summary>
    private async Task<HostedReview> RequestChangesAsync(
        int number, HostedRepository repo, string? text, CancellationToken cancellationToken)
    {
        var projectPath = ProjectID(repo);
        var me = await CurrentUserAsync(cancellationToken).ConfigureAwait(false);
        var mergeRequestUrl = Url(ItemPath(new HostedItem.PullRequest(number), repo));
        try
        {
            var answer = await GraphQLAsync<RequestChangesJson.Answer>(
                "mutation($projectPath: ID!, $iid: String!) { mergeRequestRequestChanges(input: "
                + "{projectPath: $projectPath, iid: $iid}) { errors mergeRequest { iid } } }",
                new RequestChangesJson.Variables(projectPath, Text(number)), cancellationToken).ConfigureAwait(false);
            if (answer.MergeRequestRequestChanges is not { } payload)
                throw HostingError.InvalidResponse("a change request without its result");
            if (payload.Errors is { Count: > 0 } errors)
                throw HostingError.GraphQL(HostWords(string.Join("; ", errors)));
            if (text is not null)
            {
                _ = await CommentAsync(new HostedItem.PullRequest(number), repo, text, cancellationToken)
                    .ConfigureAwait(false);
            }

            return new HostedReview
            {
                Id = new SyntheticIds().Id("review", Text(me.Id)),
                User = me,
                State = "CHANGES_REQUESTED",
                Body = text,
                BodyHTML = text is null ? null : MarkdownHTML(text),
                SubmittedAt = DateTimeOffset.UtcNow,
            };
        }
        finally
        {
            _memo.MergeRequestLoads.Forget(mergeRequestUrl);
        }
    }

    /// <summary><c>POST .../unapprove</c>: revokes the token's user's approval. GitLab answers 404 when there is none
    /// to revoke (or it cannot see the merge request), and 401 when it refuses: a 401 that the forced token refresh does
    /// not clear is ValidationFailed, not Unauthorized, as for approving.</summary>
    public async Task UnapproveAsync(int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        var target = Url([.. ItemPath(new HostedItem.PullRequest(number), repo), "unapprove"]);
        try
        {
            _ = await PerformAsync(HttpMethod.Post, target, null, cancellationToken).ConfigureAwait(false);
        }
        catch (HostingError error) when (error.Kind == HostingErrorKind.NotFound)
        {
            throw HostingError.ValidationFailed(
                "GitLab found no approval of yours to revoke on this merge request (or cannot see it).");
        }
        catch (HostingError error) when (error.Kind == HostingErrorKind.Unauthorized)
        {
            throw HostingError.ValidationFailed(
                "GitLab refused to revoke the approval: you may not be allowed to on this merge request.");
        }
    }

    /// <summary><c>PUT .../merge</c>, always with <c>sha</c>: a push since the user reviewed makes GitLab answer 409,
    /// thrown as <see cref="HostingErrorKind.HeadChanged"/>. <c>squash</c> is sent either way, so the method chosen is
    /// the one done.</summary>
    public Task MergeAsync(
        int number, HostedRepository repo, HostedMergeMethod method, string sha,
        CancellationToken cancellationToken = default) =>
        MergeAsync(number, repo, method, sha, new HostedMergeOptions(), cancellationToken);

    /// <summary>As the plain <c>MergeAsync</c>, with <c>should_remove_source_branch</c> when
    /// <paramref name="options"/> sets it (true or false; left out, GitLab follows the merge request's own
    /// <c>force_remove_source_branch</c>).</summary>
    public async Task MergeAsync(
        int number, HostedRepository repo, HostedMergeMethod method, string sha, HostedMergeOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sha);
        ArgumentNullException.ThrowIfNull(options);
        if (!MergeMethods.Contains(method))
            throw HostingError.ValidationFailed("GitLab merges with a merge commit or a squash only");
        if (sha.Length == 0)
            throw HostingError.ValidationFailed("a merge needs the head's sha");
        try
        {
            await SendAsync<Updated>(
                HttpMethod.Put, Url([.. ItemPath(new HostedItem.PullRequest(number), repo), "merge"]),
                new MergeJson.Body(sha, method == HostedMergeMethod.Squash, options.DeleteSourceBranch),
                cancellationToken).ConfigureAwait(false);
        }
        catch (HostingError error) when (error is { Kind: HostingErrorKind.Http, Status: 409 })
        {
            // Mapped here only: a 409 of another endpoint means something else.
            throw HostingError.HeadChanged();
        }
    }

    /// <summary><c>GET .../approvals</c> (shared with <see cref="ReviewsAsync"/> in one detail load):
    /// <c>approvals_required</c> and <c>approvals_left</c> only where GitLab sends them (Community Edition does not:
    /// approval is optional there).</summary>
    public async Task<HostedApprovals> ApprovalsAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        var answer = await SharedApprovalsAsync(number, repo, cancellationToken).ConfigureAwait(false);
        return new HostedApprovals
        {
            Required = answer.ApprovalsRequired,
            Left = answer.ApprovalsLeft,
            ApprovedBy = [.. (answer.ApprovedBy ?? []).Select(approver => approver.User.Hosted)],
            ViewerCanApprove = answer.UserCanApprove,
            ViewerHasApproved = answer.UserHasApproved,
        };
    }

    /// <summary>
    /// <c>PUT .../rebase</c>, then the merge request read again (<c>include_rebase_in_progress=true</c>) after each of
    /// <see cref="RebasePollDelays"/> until <c>rebase_in_progress</c> is false: done when <c>merge_error</c> is null,
    /// else that error is the failure. GitLab's rebase takes no sha, so the head is checked right before the
    /// <c>PUT</c> instead: not atomic, a push between the two is rebased too. GitLab's own refusals (403 protected or
    /// missing branch, 409 the rebase could not be queued) are thrown as they come (a 409 here is not HeadChanged).
    /// </summary>
    public async Task RebaseSourceBranchAsync(
        int number, HostedRepository repo, string sha, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sha);
        var path = ItemPath(new HostedItem.PullRequest(number), repo);
        if ((await MergeRequestAsync(number, repo, cancellationToken).ConfigureAwait(false)).Sha != sha)
            throw HostingError.HeadChanged();
        _ = await PerformAsync(HttpMethod.Put, Url([.. path, "rebase"]), null, cancellationToken).ConfigureAwait(false);
        foreach (var delay in RebasePollDelays)
        {
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            var mr = await MergeRequestAsync(number, repo, cancellationToken).ConfigureAwait(false);
            if (mr.RebaseInProgress == true)
                continue;
            if (mr.MergeError is { Length: > 0 } error)
                throw HostingError.ValidationFailed(HostWords(error));
            return;
        }

        throw HostingError.ValidationFailed(
            "GitLab is still rebasing the source branch: reload the merge request in a moment.");
    }

    /// <summary><c>PUT /suggestions/:id/apply</c> (no <c>commit_message</c>: GitLab's default one), a path under the API
    /// root, not the project's. GitLab allows it to Developers and up and to the merge request's author, and refuses one
    /// that is not appliable (403, 400). A project on another host is refused unsent, as every other call.</summary>
    public async Task ApplySuggestionAsync(long id, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        _ = ProjectID(repo);
        try
        {
            _ = await PerformAsync(HttpMethod.Put, Url(["suggestions", Text(id), "apply"]), null, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _memo.MergeRequestLoads.ForgetAll();
        }
    }

    /// <summary><c>PUT /suggestions/batch_apply</c> with <c>ids</c> (no <c>commit_message</c>: GitLab's default one), the
    /// merge request page's "Add suggestion to batch" then "Apply suggestions": one commit for all of them. An empty
    /// batch is refused unsent, and so is a project on another host.</summary>
    public async Task ApplySuggestionsAsync(
        IReadOnlyList<long> ids, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        _ = ProjectID(repo);
        if (ids.Count == 0)
            throw HostingError.ValidationFailed("no suggestion to apply");
        try
        {
            _ = await SendAsync<IReadOnlyList<SuggestionsJson.Suggestion>>(
                HttpMethod.Put, Url(["suggestions", "batch_apply"]), new SuggestionsJson.Body(ids), cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _memo.MergeRequestLoads.ForgetAll();
        }
    }

    // Mapping

    /// <summary>With the merge box's extras: how far the source branch is behind, and whether a rebase runs. Read once
    /// for the reads of one detail load (<c>MergeRequestLoads</c>): a read still running for the merge request is
    /// joined.</summary>
    private Task<GitLabMergeRequest> MergeRequestAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken)
    {
        var target = Url(
            [.. ProjectPath(repo), "merge_requests", Text(number)],
            new Dictionary<string, string>
            {
                ["render_html"] = "true",
                ["include_diverged_commits_count"] = "true",
                ["include_rebase_in_progress"] = "true",
            });
        return _memo.MergeRequestLoads
            .SharedAsync(target.AbsolutePath, () => GetAsync<GitLabMergeRequest>(target, CancellationToken.None))
            .WaitAsync(cancellationToken);
    }

    /// <summary>The merge request's approvals, read once for the reads of one detail load (<c>ApprovalLoads</c>, as the
    /// threads).</summary>
    private Task<GitLabApprovals> SharedApprovalsAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken)
    {
        var item = new HostedItem.PullRequest(number);
        var key = ItemKey(item, repo);
        var target = Url([.. ItemPath(item, repo), "approvals"]);
        return _memo.ApprovalLoads
            .SharedAsync(key, () => GetAsync<GitLabApprovals>(target, CancellationToken.None))
            .WaitAsync(cancellationToken);
    }

    /// <summary>Also remembers which merge request has the head, for <see cref="CheckRunsAsync"/>, and the head, for
    /// approving. The head's <c>owner:branch</c> label is set only for a branch of the same project (null for a fork's
    /// branch, or when GitLab leaves out the project ids).</summary>
    private HostedPullRequest PullRequest(GitLabMergeRequest mr, HostedRepository repo)
    {
        if (mr.Sha is { } sha && TryProjectID(repo) is { } projectID)
        {
            lock (_memo.Lock)
            {
                _memo.MergeRequestByHead[projectID + "\0" + sha] = mr.Iid;
                _memo.HeadByMergeRequest[projectID + "\0" + Text(mr.Iid)] = sha;
            }
        }

        var sameProject = mr.SourceProjectId is not null && mr.SourceProjectId == mr.TargetProjectId;
        return new HostedPullRequest
        {
            Id = mr.Id,
            Number = mr.Iid,
            Title = mr.Title,
            State = IsOpen(mr.State) ? "open" : "closed",
            Draft = mr.Draft,
            User = mr.Author?.Hosted,
            Body = mr.Description,
            BodyHTML = mr.DescriptionHtml,
            HtmlURL = mr.WebUrl,
            Head = new HostedBranchRef
            {
                Label = sameProject ? repo.Owner + ":" + mr.SourceBranch : null,
                Ref = mr.SourceBranch,
                Sha = mr.Sha ?? mr.DiffRefsValue?.HeadSha ?? "",
            },
            Base = new HostedBranchRef
            {
                Label = repo.Owner + ":" + mr.TargetBranch,
                Ref = mr.TargetBranch,
                Sha = mr.DiffRefsValue?.StartSha ?? "",
            },
            Labels = mr.Labels?.Select(label => label.Hosted).ToList(),
            Assignees = mr.Assignees?.Select(user => user.Hosted).ToList(),
            RequestedReviewers = mr.Reviewers?.Select(user => user.Hosted).ToList(),
            CreatedAt = GitLabDate.Parse(mr.CreatedAt),
            UpdatedAt = GitLabDate.Parse(mr.UpdatedAt),
            MergedAt = GitLabDate.Parse(mr.MergedAt),
            Merged = mr.State == "merged",
            Mergeable = Mergeable(mr.DetailedMergeStatus),
            MergeableState = MergeableState(mr.DetailedMergeStatus),
            ChangedFiles = int.TryParse(mr.ChangesCount, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var changed)
                ? changed
                : null,
            MergeDetails = new HostedMergeDetails(
                mr.DetailedMergeStatus, mr.DivergedCommitsCount, mr.User?.CanMerge,
                mr.ShouldRemoveSourceBranch ?? mr.ForceRemoveSourceBranch, mr.SquashOnMerge, mr.MergeError,
                mr.RebaseInProgress ?? false),
            Milestone = mr.Milestone?.Hosted,
            TimeStats = mr.TimeStats?.Hosted,
            ViewerCanEditDescription = true,
        };
    }

    /// <summary>The project's open merge requests whose <paramref name="filter"/> (<c>author_id</c>,
    /// <c>reviewer_id</c>) is the token's user, as issue-shaped rows (<c>PullRequest</c> and <c>Draft</c> set).</summary>
    private async Task<IReadOnlyList<HostedIssue>> OpenMergeRequestsAsync(
        string filter, HostedRepository repo, CancellationToken cancellationToken)
    {
        var query = new Dictionary<string, string>
        {
            [filter] = Text(await MyIDAsync(cancellationToken).ConfigureAwait(false)),
            ["state"] = "opened",
            ["with_labels_details"] = "true",
        };
        var mrs = await ListAsync<GitLabMergeRequest>(Url([.. ProjectPath(repo), "merge_requests"], query), cancellationToken)
            .ConfigureAwait(false);
        return
        [
            .. mrs.Select(mr =>
            {
                _ = PullRequest(mr, repo);
                return new HostedIssue
                {
                    Id = mr.Id,
                    Number = mr.Iid,
                    Title = mr.Title,
                    State = IsOpen(mr.State) ? "open" : "closed",
                    User = mr.Author?.Hosted,
                    Body = mr.Description,
                    HtmlURL = mr.WebUrl,
                    Labels = mr.Labels?.Select(label => label.Hosted).ToList(),
                    Assignees = mr.Assignees?.Select(user => user.Hosted).ToList(),
                    Comments = mr.UserNotesCount,
                    CreatedAt = GitLabDate.Parse(mr.CreatedAt),
                    UpdatedAt = GitLabDate.Parse(mr.UpdatedAt),
                    PullRequest = new HostedIssue.PullRequestLink { Url = mr.WebUrl },
                    Draft = mr.Draft,
                };
            }),
        ];
    }

    /// <summary>The ids of <paramref name="current"/> and then of each of <paramref name="users"/> not already in it (a
    /// user's <c>ReviewerID</c>, else its <c>Id</c>).</summary>
    private static List<long> Ids(IReadOnlyList<GitLabUser> current, IReadOnlyList<HostedUser> users)
    {
        var ids = current.Select(user => user.Id).ToList();
        foreach (var user in users)
        {
            var id = long.TryParse(user.ReviewerID, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : user.Id;
            if (!ids.Contains(id))
                ids.Add(id);
        }

        return ids;
    }

    /// <summary><c>detailed_merge_status</c> as GitHub's conflict-free <c>mergeable</c>: false only for
    /// <c>conflict</c>, null while GitLab still checks, else true (a pipeline, approval or rebase still pending shows in
    /// <see cref="MergeableState"/>).</summary>
    internal static bool? Mergeable(string? status) => status switch
    {
        "conflict" => false,
        null or "checking" or "unchecked" or "preparing" or "approvals_syncing" => null,
        _ => true,
    };

    /// <summary><c>detailed_merge_status</c> in GitHub's <c>mergeable_state</c> words: <c>conflict</c> is <c>dirty</c>,
    /// <c>need_rebase</c> is <c>behind</c>, <c>mergeable</c> is <c>clean</c>, <c>draft_status</c> is <c>draft</c>, the
    /// checking states are <c>unknown</c>, and every other value (a pipeline, approval, thread or policy that must pass
    /// first, and any newer value) is <c>blocked</c>.</summary>
    internal static string? MergeableState(string? status) => status switch
    {
        null => null,
        "mergeable" => "clean",
        "conflict" => "dirty",
        "need_rebase" => "behind",
        "draft_status" => "draft",
        "checking" or "unchecked" or "preparing" or "approvals_syncing" => "unknown",
        _ => "blocked",
    };

    /// <summary>A reviewer's state as a review state; null for one who has not reviewed (<c>unreviewed</c>,
    /// <c>review_started</c>).</summary>
    private static string? ReviewState(string? state) => state switch
    {
        "approved" => "APPROVED",
        "requested_changes" => "CHANGES_REQUESTED",
        "reviewed" => "COMMENTED",
        "unapproved" => "DISMISSED",
        _ => null,
    };

    /// <summary>A job's or pipeline's status as a check run's: waiting states are <c>queued</c>, <c>running</c> and
    /// <c>canceling</c> <c>in_progress</c>, and the rest <c>completed</c> with <c>success</c>, <c>failure</c>
    /// (<c>neutral</c> for a job allowed to fail), <c>cancelled</c>, <c>skipped</c>, or <c>manual</c> (a job waiting for
    /// a click, shown as neutral). Any other value is kept.</summary>
    internal static (string Status, string? Conclusion) CheckState(string status, bool allowFailure) => status switch
    {
        "created" or "waiting_for_resource" or "waiting_for_callback" or "preparing" or "pending" or "scheduled" =>
            ("queued", null),
        "running" or "canceling" => ("in_progress", null),
        "success" => ("completed", "success"),
        "failed" => ("completed", allowFailure ? "neutral" : "failure"),
        "canceled" => ("completed", "cancelled"),
        "skipped" => ("completed", "skipped"),
        "manual" => ("completed", "manual"),
        _ => (status, null),
    };

    /// <summary>The body of <c>POST /projects/:id/merge_requests</c> (the Swift method's local <c>Body</c>).</summary>
    private static class CreateJson
    {
        internal sealed record Body(
            [property: JsonPropertyName("source_branch")] string SourceBranch,
            [property: JsonPropertyName("target_branch")] string TargetBranch,
            [property: JsonPropertyName("title")] string Title,
            [property: JsonPropertyName("description")] string? Description);
    }

    /// <summary>The item's current assignees (the Swift method's local <c>Assigned</c>).</summary>
    private static class AssigneesJson
    {
        internal sealed record Assigned(
            [property: JsonPropertyName("assignees")] IReadOnlyList<GitLabUser>? Assignees = null);
    }

    /// <summary>The body of <c>PUT .../merge</c> (the Swift method's local <c>Body</c>).</summary>
    private static class MergeJson
    {
        internal sealed record Body(
            [property: JsonPropertyName("sha")] string Sha,
            [property: JsonPropertyName("squash")] bool Squash,
            [property: JsonPropertyName("should_remove_source_branch")] bool? ShouldRemoveSourceBranch);
    }

    /// <summary>The <c>mergeRequestRequestChanges</c> mutation's variables and answer (the Swift method's local
    /// types).</summary>
    private static class RequestChangesJson
    {
        internal sealed record Variables(
            [property: JsonPropertyName("projectPath")] string ProjectPath,
            [property: JsonPropertyName("iid")] string Iid);

        internal sealed record Payload([property: JsonPropertyName("errors")] IReadOnlyList<string>? Errors = null);

        internal sealed record Answer(
            [property: JsonPropertyName("mergeRequestRequestChanges")] Payload? MergeRequestRequestChanges = null);
    }

    /// <summary><c>PUT /suggestions/batch_apply</c>'s body, and an applied suggestion as it answers (read only to check
    /// the answer is GitLab's list).</summary>
    private static class SuggestionsJson
    {
        internal sealed record Body([property: JsonPropertyName("ids")] IReadOnlyList<long> Ids);

        internal sealed record Suggestion([property: JsonPropertyName("id")] long Id);
    }
}
