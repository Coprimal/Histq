// AzureDevOpsClient's pull request reads and writes: the lists, a pull request (read once per detail load) with the
// merge strategies its target branch allows, its reviews (votes), commits, files (the last iteration's changes, without
// patches: the page diffs Azure DevOps pull requests locally), statuses and policy evaluations as check runs, merge
// checks, and the writes (create, reviewers, labels, votes, completion, abandon and reactivate, description).
//
// Ported from AzureDevOpsClient.swift at 76522de; the differences are listed in AzureDevOpsClient.cs.
using System.Text.Json.Serialization;

namespace Histq.Core;

public sealed partial class AzureDevOpsClient
{
    /// <summary><c>GET {R}/pullrequests?searchCriteria.status=…</c>: <c>active</c>, else <c>all</c> (with
    /// <see cref="HostedListState.Closed"/> keeping the completed and abandoned ones).</summary>
    public async Task<IReadOnlyList<HostedPullRequest>> PullRequestsAsync(
        HostedRepository repo, HostedListState state, CancellationToken cancellationToken = default)
    {
        var prs = await PagedListAsync<AzureDevOpsPullRequest>(
            [.. RepoPath(repo), "pullrequests"],
            [("searchCriteria.status", state == HostedListState.Open ? "active" : "all")], cancellationToken)
            .ConfigureAwait(false);
        return [.. prs.Where(pr => state != HostedListState.Closed || pr.Status != "active").Select(pr => PullRequest(pr, repo))];
    }

    /// <summary><c>GET {R}/pullrequests/&lt;n&gt;</c>, then the merge strategy policies on its target branch as its
    /// <see cref="HostedPullRequest.AllowedMergeMethods"/> (null when none applies or they cannot be read; Azure has no
    /// default strategy).</summary>
    public async Task<HostedPullRequest> PullRequestAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        var pr = await SharedPullRequestAsync(number, repo, cancellationToken).ConfigureAwait(false);
        var pull = PullRequest(pr, repo);
        var strategies = await AllowedStrategiesAsync(pr, repo, cancellationToken).ConfigureAwait(false);
        return pull with { AllowedMergeMethods = MergeMethodsOf(strategies) };
    }

    public Task<IReadOnlyList<HostedIssue>> IssuesAsync(
        HostedRepository repo, HostedListState state, CancellationToken cancellationToken = default) =>
        Task.FromException<IReadOnlyList<HostedIssue>>(NoIssues());

    public Task<HostedIssue> IssueAsync(int number, HostedRepository repo, CancellationToken cancellationToken = default) =>
        Task.FromException<HostedIssue>(NoIssues());

    /// <summary>The active pull requests the token's user created (<c>searchCriteria.creatorId</c>).</summary>
    public Task<IReadOnlyList<HostedIssue>> MyOpenPullRequestsAsync(
        HostedRepository repo, CancellationToken cancellationToken = default) =>
        ActivePullRequestsAsync(repo, "searchCriteria.creatorId", cancellationToken);

    /// <summary>The active pull requests with the token's user as a reviewer (<c>searchCriteria.reviewerId</c>).</summary>
    public Task<IReadOnlyList<HostedIssue>> ReviewRequestedPullRequestsAsync(
        HostedRepository repo, CancellationToken cancellationToken = default) =>
        ActivePullRequestsAsync(repo, "searchCriteria.reviewerId", cancellationToken);

    public Task<IReadOnlyList<HostedIssue>> AssignedOpenIssuesAsync(
        HostedRepository repo, CancellationToken cancellationToken = default) =>
        Task.FromException<IReadOnlyList<HostedIssue>>(NoIssues());

    /// <summary>
    /// One review per reviewer, sorted by GUID: 10 (approved) and 5 (approved with suggestions) are <c>APPROVED</c>, -5
    /// (waiting for the author) and -10 (rejected) <c>CHANGES_REQUESTED</c>; a reviewer at 0 who has not declined has
    /// not reviewed: <c>PENDING</c> (the pull request also lists them in <c>RequestedReviewers</c>), a declined one is
    /// left out. Each keeps its raw <c>Vote</c> and <c>IsRequired</c>. Ids are synthetic, keyed by the GUID. Azure
    /// gives no date.
    /// </summary>
    public async Task<IReadOnlyList<HostedReview>> ReviewsAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default) =>
        Reviews(await SharedPullRequestAsync(number, repo, cancellationToken).ConfigureAwait(false));

    /// <summary><c>GET {PR}</c>, read once for the reads of one detail load (<c>PullRequestLoads</c>), without the
    /// caller's cancellation (a caller that gives up stops waiting).</summary>
    private async Task<AzureDevOpsPullRequest> SharedPullRequestAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken)
    {
        var target = Url(PullRequestPath(number, repo));
        return await _memo.PullRequestLoads
            .SharedAsync(target.AbsolutePath, () => GetAsync<AzureDevOpsPullRequest>(target, CancellationToken.None))
            .WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary><c>GET {PR}/commits</c> (<c>$top</c>, then the <c>x-ms-continuationtoken</c> answer header as
    /// <c>continuationToken</c>), oldest first: Azure lists them newest first.</summary>
    public async Task<IReadOnlyList<HostedCommit>> PullRequestCommitsAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        string[] path = [.. PullRequestPath(number, repo), "commits"];
        var commits = new List<AzureDevOpsCommit>();
        string? continuation = null;
        for (var page = 0; page < MaxPages; page++)
        {
            List<(string, string)> query = [("$top", "100")];
            if (continuation is not null)
                query.Add(("continuationToken", continuation));
            var answer = await PerformAsync(HttpMethod.Get, Url(path, query), null, cancellationToken).ConfigureAwait(false);
            commits.AddRange(HostingHttp.Decode<AzureDevOpsList<AzureDevOpsCommit>>(answer.Body).Value ?? []);
            if (answer.Header("x-ms-continuationtoken") is not { Length: > 0 } next || next == continuation)
                break;
            continuation = next;
        }

        var result = new List<HostedCommit>();
        foreach (var commit in Enumerable.Reverse(commits))
        {
            if (commit.CommitId is not { Length: > 0 } sha)
                continue;
            result.Add(new HostedCommit
            {
                Sha = sha,
                HtmlURL = WebURL(new HostedWebTarget.Commit(sha), repo)?.AbsoluteUri,
                Commit = new HostedCommit.Details
                {
                    Message = commit.Comment ?? "",
                    Author = new HostedCommit.Signature
                    {
                        Name = commit.Author?.Name,
                        Email = commit.Author?.Email,
                        Date = GitLabDate.Parse(commit.Author?.Date),
                    },
                },
            });
        }

        return result;
    }

    /// <summary>The files of the last iteration's changes (<c>GET {PR}/iterations</c>, then
    /// <c>GET {PR}/iterations/&lt;n&gt;/changes</c>, 2000 at a time, the next page at <c>nextSkip</c>), without patches
    /// (Azure serves none: the page makes them with a local diff of the pull request's branches) and without line
    /// counts.</summary>
    public async Task<IReadOnlyList<HostedPullRequestFile>> PullRequestFilesAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default) =>
        Files((await LastIterationChangesAsync(number, repo, cancellationToken).ConfigureAwait(false))?.Entries ?? []);

    /// <summary>The last iteration's id and its change entries (<c>GET {PR}/iterations</c>, then
    /// <c>GET {PR}/iterations/&lt;n&gt;/changes</c>, 2000 at a time, the next page at <c>nextSkip</c>, at most
    /// <see cref="MaxPages"/> pages); null without an iteration.</summary>
    private async Task<(long Iteration, IReadOnlyList<AzureDevOpsIterationChanges.Entry> Entries)?> LastIterationChangesAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken)
    {
        string[] path = [.. PullRequestPath(number, repo), "iterations"];
        var iterations = await GetAsync<AzureDevOpsList<AzureDevOpsIteration>>(Url(path), cancellationToken)
            .ConfigureAwait(false);
        var ids = (iterations.Value ?? []).Select(iteration => iteration.Id).OfType<long>().ToList();
        if (ids.Count == 0)
            return null;
        var last = ids.Max();
        var entries = new List<AzureDevOpsIterationChanges.Entry>();
        long skip = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            List<(string, string)> query = [("$top", "2000")];
            if (skip > 0)
                query.Add(("$skip", Text(skip)));
            var changes = await GetAsync<AzureDevOpsIterationChanges>(
                Url([.. path, Text(last), "changes"], query), cancellationToken).ConfigureAwait(false);
            entries.AddRange(changes.ChangeEntries ?? []);
            if (changes.NextSkip is not { } next || next <= skip)
                break;
            skip = next;
        }

        return (last, entries);
    }

    /// <summary><see cref="PullRequestFilesAsync"/>' files from the change entries: folders left out, each path once
    /// (the first entry), without its leading <c>/</c> (<see cref="EntryPath"/>). A change type with <c>rename</c> is
    /// <c>renamed</c> (with the old path), else <c>add</c> is <c>added</c>, <c>delete</c> <c>removed</c>, anything else
    /// <c>modified</c>.</summary>
    internal static IReadOnlyList<HostedPullRequestFile> Files(IReadOnlyList<AzureDevOpsIterationChanges.Entry> entries)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var files = new List<HostedPullRequestFile>();
        foreach (var entry in entries)
        {
            if (entry.Item?.IsFolder == true || EntryPath(entry) is not { } path || !seen.Add(path))
                continue;
            var types = (entry.ChangeType ?? "").Split(',').Select(type => type.Trim(' ', '\t')).ToList();
            var status = types.Contains("rename") ? "renamed"
                : types.Contains("add") ? "added"
                : types.Contains("delete") ? "removed"
                : "modified";
            files.Add(new HostedPullRequestFile(
                path, status, 0, 0, null, status == "renamed" ? FilePath(entry.OriginalPath) : null));
        }

        return files;
    }

    /// <summary>A change entry's file path without its leading <c>/</c>: the item's path, else the original path (the
    /// docs show no deleted file's entry).</summary>
    internal static string? EntryPath(AzureDevOpsIterationChanges.Entry entry) =>
        FilePath(entry.Item?.Path) ?? FilePath(entry.OriginalPath);

    /// <summary>
    /// The latest status of each context on commit <paramref name="reference"/>
    /// (<c>GET {R}/commits/&lt;sha&gt;/statuses?latestOnly=true</c>), then, for a pull request this client read with
    /// <paramref name="reference"/> as its head, the latest of each context on the pull request
    /// (<c>GET {PR}/statuses</c>) and its policies' evaluations (best-effort: a failure leaves them out). A reference
    /// that is not a full hex commit id (a branch name) has none.
    /// </summary>
    public async Task<IReadOnlyList<HostedCheckRun>> CheckRunsAsync(
        string reference, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reference);
        var path = RepoPath(repo);
        if (reference.Length is not (40 or 64) || !reference.All(char.IsAsciiHexDigit))
            return [];
        var commit = await GetAsync<AzureDevOpsList<AzureDevOpsStatus>>(
            Url([.. path, "commits", reference, "statuses"], [("latestOnly", "true")]), cancellationToken)
            .ConfigureAwait(false);
        var ids = new SyntheticIds();
        var runs = CheckRuns(commit.Value ?? [], "commit", ids).ToList();
        (int Number, string? ProjectID) pull;
        lock (_memo.Lock)
        {
            if (!_memo.PullRequestByHead.TryGetValue(HeadKey(repo, reference), out pull))
                return runs;
        }

        var statuses = await GetAsync<AzureDevOpsList<AzureDevOpsStatus>>(
            Url([.. PullRequestPath(pull.Number, repo), "statuses"]), cancellationToken).ConfigureAwait(false);
        runs.AddRange(CheckRuns(Latest(statuses.Value ?? []), "pr", ids));
        var evaluations = await PolicyEvaluationsAsync(pull.Number, pull.ProjectID, repo, cancellationToken)
            .ConfigureAwait(false);
        runs.AddRange(CheckRuns(evaluations, ids));
        return runs;
    }

    /// <summary>The latest status (highest id) of each context, in the order the first of each came.</summary>
    internal static IReadOnlyList<AzureDevOpsStatus> Latest(IReadOnlyList<AzureDevOpsStatus> statuses)
    {
        var order = new List<string>();
        var latest = new Dictionary<string, AzureDevOpsStatus>(StringComparer.Ordinal);
        foreach (var status in statuses)
        {
            var key = (status.Context?.Genre ?? "") + "\n" + (status.Context?.Name ?? "");
            if (latest.TryGetValue(key, out var kept))
            {
                if ((status.Id ?? 0) > (kept.Id ?? 0))
                    latest[key] = status;
            }
            else
            {
                order.Add(key);
                latest[key] = status;
            }
        }

        return [.. order.Select(key => latest[key])];
    }

    /// <summary>Statuses as check runs, named <c>genre/name</c> (the name alone without a genre): <c>pending</c> is
    /// <c>in_progress</c>, <c>notSet</c> <c>queued</c>, <c>succeeded</c> a <c>success</c>, <c>failed</c> and
    /// <c>error</c> a <c>failure</c>, <c>notApplicable</c> <c>skipped</c>. The link only when it is https. Ids are
    /// synthetic, keyed by <paramref name="source"/> and the status id (else its name).</summary>
    internal static IReadOnlyList<HostedCheckRun> CheckRuns(
        IReadOnlyList<AzureDevOpsStatus> statuses, string source, SyntheticIds ids)
    {
        var runs = new List<HostedCheckRun>();
        foreach (var status in statuses)
        {
            var name = string.Join("/", new[] { status.Context?.Genre, status.Context?.Name }
                .OfType<string>().Where(part => part.Length > 0));
            var (state, conclusion) = status.State switch
            {
                "pending" => ("in_progress", (string?)null),
                "succeeded" => ("completed", "success"),
                "failed" or "error" => ("completed", "failure"),
                "notApplicable" => ("completed", "skipped"),
                _ => ("queued", null),
            };
            var shown = name.Length == 0 ? status.Description ?? "Status" : name;
            runs.Add(new HostedCheckRun
            {
                Id = ids.Id("status-" + source, status.Id is { } id ? Text(id) : shown),
                Name = shown,
                Status = state,
                Conclusion = conclusion,
                HtmlURL = HttpsLink(status.TargetUrl),
                StartedAt = GitLabDate.Parse(status.CreationDate),
                CompletedAt = state == "completed" ? GitLabDate.Parse(status.UpdatedDate) : null,
            });
        }

        return runs;
    }

    /// <summary>Policy evaluations as check runs, named by the policy type (" (optional)" after a policy that does not
    /// block): <c>queued</c> is <c>queued</c>, <c>running</c> <c>in_progress</c>, <c>approved</c> a <c>success</c>,
    /// <c>rejected</c> and <c>broken</c> a <c>failure</c>, <c>notApplicable</c> <c>skipped</c>. A disabled policy is
    /// left out.</summary>
    internal static IReadOnlyList<HostedCheckRun> CheckRuns(
        IReadOnlyList<AzureDevOpsPolicyEvaluation> evaluations, SyntheticIds ids)
    {
        var runs = new List<HostedCheckRun>();
        foreach (var evaluation in evaluations)
        {
            if (evaluation.PolicyConfiguration?.IsEnabled == false)
                continue;
            var type = evaluation.PolicyConfiguration?.Type?.DisplayName is { Length: > 0 } displayName
                ? displayName
                : "Policy";
            var name = evaluation.PolicyConfiguration?.IsBlocking == false ? type + " (optional)" : type;
            var (state, conclusion) = evaluation.Status switch
            {
                "running" => ("in_progress", (string?)null),
                "approved" => ("completed", "success"),
                "rejected" or "broken" => ("completed", "failure"),
                "notApplicable" => ("completed", "skipped"),
                _ => ("queued", null),
            };
            runs.Add(new HostedCheckRun
            {
                Id = ids.Id("policy", evaluation.EvaluationId ?? name),
                Name = name,
                Status = state,
                Conclusion = conclusion,
                StartedAt = GitLabDate.Parse(evaluation.StartedDate),
                CompletedAt = GitLabDate.Parse(evaluation.CompletedDate),
            });
        }

        return runs;
    }

    /// <summary><c>GET /&lt;org&gt;/&lt;project&gt;/_apis/policy/evaluations?artifactId=vstfs:///CodeReview/CodeReviewId/&lt;projectId&gt;/&lt;n&gt;</c>,
    /// a preview API (<c>7.1-preview.1</c>): any HostingError, or no project id, is no evaluation.</summary>
    private async Task<IReadOnlyList<AzureDevOpsPolicyEvaluation>> PolicyEvaluationsAsync(
        int number, string? projectID, HostedRepository repo, CancellationToken cancellationToken)
    {
        if (projectID is not { Length: > 0 } || !projectID.All(c => char.IsAsciiHexDigit(c) || c == '-')
            || TryRepoPath(repo) is not { } path)
        {
            return [];
        }

        var evaluations = await TryAsync(() => GetAsync<AzureDevOpsList<AzureDevOpsPolicyEvaluation>>(
            Url([path[0], path[1], "_apis", "policy", "evaluations"],
                [("artifactId", $"vstfs:///CodeReview/CodeReviewId/{projectID}/{Text(number)}")],
                apiVersion: "7.1-preview.1"),
            cancellationToken)).ConfigureAwait(false);
        return evaluations?.Value ?? [];
    }

    /// <summary>The enabled, blocking policies' evaluations (best-effort: a failure is none), each required:
    /// <c>approved</c> <c>PASSED</c>, <c>rejected</c> and <c>broken</c> <c>FAILED</c> (blocking), <c>queued</c> and
    /// <c>running</c> <c>PENDING</c> (blocking), <c>notApplicable</c> <c>SKIPPED</c>; then "Conflicts" (failed,
    /// blocking) when the pull request's <c>mergeStatus</c> is <c>conflicts</c>.</summary>
    public async Task<IReadOnlyList<HostedMergeCheck>> MergeChecksAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        var pr = await SharedPullRequestAsync(number, repo, cancellationToken).ConfigureAwait(false);
        var evaluations = await PolicyEvaluationsAsync(number, pr.Repository?.Project?.Id, repo, cancellationToken)
            .ConfigureAwait(false);
        var checks = new List<HostedMergeCheck>();
        foreach (var evaluation in evaluations)
        {
            if (evaluation.PolicyConfiguration is not { } configuration || configuration.IsEnabled == false
                || configuration.IsBlocking == false)
            {
                continue;
            }

            var status = evaluation.Status switch
            {
                "approved" => "PASSED",
                "rejected" or "broken" => "FAILED",
                "queued" or "running" => "PENDING",
                "notApplicable" => "SKIPPED",
                _ => "UNKNOWN",
            };
            checks.Add(new HostedMergeCheck(
                configuration.Type?.DisplayName is { Length: > 0 } name ? name : "Policy", status, true,
                status is "FAILED" or "PENDING"));
        }

        if (pr.MergeStatus == "conflicts")
            checks.Add(new HostedMergeCheck("Conflicts", "FAILED", true, true));
        return checks;
    }

    // Writes

    /// <summary><c>POST {R}/pullrequests?supportsIterations=true</c> from a branch of the same repository to another (a
    /// fork's <c>owner:branch</c> head is refused), with <c>isDraft</c>. A description longer than
    /// <see cref="MaxDescriptionLength"/> is refused unsent. Reviewers and labels follow in their own calls.</summary>
    public async Task<HostedPullRequest> CreatePullRequestAsync(
        NewPullRequest pullRequest, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pullRequest);
        if (pullRequest.Head.Contains(':', StringComparison.Ordinal))
            throw HostingError.ValidationFailed("a pull request from a fork is not supported yet");
        if ((pullRequest.Body ?? "").Length > MaxDescriptionLength)
            throw DescriptionTooLong();
        var pr = await SendAsync<AzureDevOpsPullRequest>(
            HttpMethod.Post, Url([.. RepoPath(repo), "pullrequests"], [("supportsIterations", "true")]),
            new CreateBodies.Body(
                "refs/heads/" + pullRequest.Head, "refs/heads/" + pullRequest.Base, pullRequest.Title, pullRequest.Body,
                pullRequest.Draft),
            cancellationToken).ConfigureAwait(false);
        return PullRequest(pr, repo);
    }

    /// <summary><c>PUT {PR}/reviewers/&lt;guid&gt;</c> with a vote of 0 for each of <paramref name="users"/> (by its
    /// <c>ReviewerID</c>, a GUID: refused unsent when one has none) not yet a reviewer of the pull request (read first),
    /// so no vote already cast is reset.</summary>
    public async Task RequestReviewersAsync(
        IReadOnlyList<HostedUser> users, int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(users);
        if (users.Count == 0)
            return;
        var ids = users.Select(user => user.ReviewerID is { } id && System.Guid.TryParseExact(id, "D", out _)
                ? id
                : throw HostingError.ValidationFailed($"{user.Login} has no Azure DevOps id"))
            .ToList();
        var path = PullRequestPath(number, repo);
        var current = await GetAsync<AzureDevOpsPullRequest>(Url(path), cancellationToken).ConfigureAwait(false);
        var present = (current.Reviewers ?? []).Select(reviewer => reviewer.Id?.ToLowerInvariant()).OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            if (!present.Add(id.ToLowerInvariant()))
                continue;
            _ = await SendAsync<AzureDevOpsReviewer>(
                HttpMethod.Put, Url([.. path, "reviewers", id]), new VoteBodies.Body(0, id), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary><c>POST {PR}/labels</c> with each name (Azure DevOps labels are free tags); issues are not
    /// supported.</summary>
    public async Task AddLabelsAsync(
        IReadOnlyList<string> names, HostedItem item, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(names);
        ArgumentNullException.ThrowIfNull(item);
        if (names.Count == 0)
            return;
        if (item is not HostedItem.PullRequest)
            throw NoIssues();
        var url = Url([.. PullRequestPath(item.Number, repo), "labels"]);
        foreach (var name in names)
            _ = await PerformAsync(HttpMethod.Post, url, Json(new LabelBodies.Body(name)), cancellationToken).ConfigureAwait(false);
    }

    public Task AddAssigneesAsync(
        IReadOnlyList<HostedUser> users, HostedItem item, HostedRepository repo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(users);
        return users.Count == 0
            ? Task.CompletedTask
            : Task.FromException(HostingError.ValidationFailed("Azure DevOps pull requests have no assignees"));
    }

    /// <summary><c>APPROVE</c> (10) and <c>REQUEST_CHANGES</c> (-5) set the token's user's vote first, then post a
    /// non-empty body as a new thread, only once the vote was accepted. <c>COMMENT</c> posts the body as a thread only.
    /// The review's id follows <see cref="ReviewsAsync"/>.</summary>
    public async Task<HostedReview> ReviewAsync(
        int number, HostedRepository repo, HostedReviewEvent reviewEvent, string? body,
        CancellationToken cancellationToken = default)
    {
        var text = string.IsNullOrEmpty(body) ? null : body;
        var me = await MyIDAsync(cancellationToken).ConfigureAwait(false);
        if (reviewEvent == HostedReviewEvent.Comment)
        {
            if (text is null)
                throw HostingError.ValidationFailed("a comment needs a body");
            var comment = await CommentAsync(new HostedItem.PullRequest(number), repo, text, cancellationToken)
                .ConfigureAwait(false);
            return new HostedReview
            {
                Id = StableID("review", me.ToLowerInvariant()),
                User = comment.User,
                State = "COMMENTED",
                Body = comment.Body,
                BodyHTML = comment.BodyHTML,
                SubmittedAt = comment.CreatedAt,
            };
        }

        var approve = reviewEvent == HostedReviewEvent.Approve;
        var reviewer = await VoteAsync(approve ? 10 : -5, number, repo, cancellationToken).ConfigureAwait(false);
        if (text is not null)
            _ = await CommentAsync(new HostedItem.PullRequest(number), repo, text, cancellationToken).ConfigureAwait(false);
        return new HostedReview
        {
            Id = StableID("review", me.ToLowerInvariant()),
            User = reviewer.Identity.Hosted,
            State = approve ? "APPROVED" : "CHANGES_REQUESTED",
            Body = text,
            BodyHTML = text is null ? null : MarkdownHtml.Html(text),
            SubmittedAt = DateTimeOffset.UtcNow,
        };
    }

    /// <summary>Takes the token's user's vote back: a vote of 0.</summary>
    public async Task UnapproveAsync(int number, HostedRepository repo, CancellationToken cancellationToken = default) =>
        _ = await VoteAsync(0, number, repo, cancellationToken).ConfigureAwait(false);

    /// <summary><c>PUT {PR}/reviewers/&lt;guid&gt;</c> with <paramref name="vote"/> for the token's user; a 400 (the
    /// vote refused) is <see cref="HostingErrorKind.ValidationFailed"/> with Azure's message.</summary>
    private async Task<AzureDevOpsReviewer> VoteAsync(
        int vote, int number, HostedRepository repo, CancellationToken cancellationToken)
    {
        var path = PullRequestPath(number, repo);
        var me = await MyIDAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await SendAsync<AzureDevOpsReviewer>(
                HttpMethod.Put, Url([.. path, "reviewers", me]), new VoteBodies.Body(vote, me), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (HostingError error) when (error.Kind == HostingErrorKind.Http && error.Status == 400)
        {
            throw HostingError.ValidationFailed(
                string.IsNullOrEmpty(error.Text) ? "Azure DevOps refused the vote" : error.Text);
        }
    }

    /// <summary>
    /// Azure's completion pins the head, but the pull request is read again first: its <c>lastMergeSourceCommit</c> must
    /// start with <paramref name="sha"/> (hex, at least 7 digits, without case), else
    /// <see cref="HostingErrorKind.HeadChanged"/>. The method's strategy (<see cref="Strategy"/>) must be one the merge
    /// strategy policies on the target branch allow, else, when none applies or they cannot be read, one of
    /// <see cref="MergeMethods"/>: refused unsent otherwise. Then <c>PATCH {PR}</c> with <c>status</c>
    /// <c>completed</c>, the head just read and the strategy. A 400 or 409 reads the pull request again: a new head is
    /// <see cref="HostingErrorKind.HeadChanged"/>, anything else <see cref="HostingErrorKind.ValidationFailed"/> with
    /// Azure's message. An answer already <c>completed</c> is done; otherwise (its <c>mergeStatus</c> may still be an
    /// earlier attempt's, so it is not judged) the pull request is read again up to <see cref="MergePolls"/> times
    /// until it is <c>completed</c>; a read with a <c>mergeStatus</c> of conflicts, a policy rejection or a failure is
    /// <see cref="HostingErrorKind.ValidationFailed"/> (<see cref="Outcome"/>), and running out of reads too.
    /// </summary>
    public async Task MergeAsync(
        int number, HostedRepository repo, HostedMergeMethod method, string sha,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sha);
        if (sha.Length < 7 || !sha.All(char.IsAsciiHexDigit))
            throw HostingError.HeadChanged();
        var path = PullRequestPath(number, repo);
        var current = await GetAsync<AzureDevOpsPullRequest>(Url(path), cancellationToken).ConfigureAwait(false);
        var latest = current.LastMergeSourceCommit?.CommitId ?? "";
        var head = latest.ToLowerInvariant();
        if (head.Length < 7 || !head.StartsWith(sha.ToLowerInvariant(), StringComparison.Ordinal))
            throw HostingError.HeadChanged();
        if (Strategy(method) is not { } strategy)
            throw HostingError.ValidationFailed("Azure DevOps has no such merge strategy");
        var allowed = await AllowedStrategiesAsync(current, repo, cancellationToken).ConfigureAwait(false);
        if (!(allowed?.Contains(strategy) ?? MergeMethods.Contains(method)))
            throw HostingError.ValidationFailed("this branch's policy does not allow this merge strategy");
        AzureDevOpsPullRequest pr;
        try
        {
            pr = await SendAsync<AzureDevOpsPullRequest>(
                HttpMethod.Patch, Url(path),
                new CompleteBodies.Body("completed", new CompleteBodies.Commit(latest), new CompleteBodies.Options(strategy)),
                cancellationToken).ConfigureAwait(false);
        }
        catch (HostingError error) when (error.Kind == HostingErrorKind.Http && error.Status is 400 or 409)
        {
            var now = await TryAsync(() => GetAsync<AzureDevOpsPullRequest>(Url(path), cancellationToken))
                .ConfigureAwait(false);
            if (now is not null && (now.LastMergeSourceCommit?.CommitId ?? "").ToLowerInvariant() != head)
                throw HostingError.HeadChanged();
            throw HostingError.ValidationFailed(
                string.IsNullOrEmpty(error.Text) ? "Azure DevOps did not merge it" : error.Text);
        }

        if (pr.Status == "completed")
            return;
        for (var poll = 0; poll < MergePolls; poll++)
        {
            await Task.Delay(MergePollDelay, cancellationToken).ConfigureAwait(false);
            var outcome = Outcome(await GetAsync<AzureDevOpsPullRequest>(Url(path), cancellationToken).ConfigureAwait(false));
            switch (outcome)
            {
                case MergeOutcome.Done:
                    return;
                case MergeOutcome.Failed failed:
                    throw HostingError.ValidationFailed(failed.Message);
            }
        }

        throw HostingError.ValidationFailed("Azure DevOps is still completing this pull request: reload it later.");
    }

    /// <summary>Abandons (<c>PATCH {PR}</c> with <c>status</c> <c>abandoned</c>) or reactivates (<c>active</c>) a pull
    /// request; Azure DevOps has no issues.</summary>
    public async Task SetOpenAsync(
        bool open, HostedItem item, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item is not HostedItem.PullRequest)
            throw NoIssues();
        _ = await SendAsync<AzureDevOpsPullRequest>(
            HttpMethod.Patch, Url(PullRequestPath(item.Number, repo)),
            new StatusBodies.Body(open ? "active" : "abandoned"), cancellationToken).ConfigureAwait(false);
    }

    /// <summary><c>PATCH {PR}</c> with the new <c>description</c>; one longer than <see cref="MaxDescriptionLength"/>
    /// is refused unsent.</summary>
    public async Task EditDescriptionAsync(
        HostedItem item, HostedRepository repo, string body, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(body);
        if (item is not HostedItem.PullRequest)
            throw NoIssues();
        if (body.Length > MaxDescriptionLength)
            throw DescriptionTooLong();
        _ = await SendAsync<AzureDevOpsPullRequest>(
            HttpMethod.Patch, Url(PullRequestPath(item.Number, repo)), new DescriptionBodies.Body(body),
            cancellationToken).ConfigureAwait(false);
    }

    private static HostingError NoIssues() => HostingError.ValidationFailed("Azure DevOps issues are not supported");

    private static HostingError DescriptionTooLong() => HostingError.ValidationFailed(
        $"Azure DevOps takes a description of at most {MaxDescriptionLength} characters");

    // Merge strategies

    /// <summary>Where a completion stands: done, failed (with Azure's reason), or still going.</summary>
    internal abstract record MergeOutcome
    {
        private MergeOutcome()
        {
        }

        internal sealed record Done : MergeOutcome;

        internal sealed record Pending : MergeOutcome;

        internal sealed record Failed(string Message) : MergeOutcome;
    }

    /// <summary>A pull request read after its completion was asked for: <c>completed</c> is done; abandoned, or a
    /// <c>mergeStatus</c> of <c>conflicts</c>, <c>rejectedByPolicy</c> or <c>failure</c>, failed with its
    /// <c>mergeFailureMessage</c> (redacted and capped; else a reason of its own); anything else is still
    /// going.</summary>
    internal static MergeOutcome Outcome(AzureDevOpsPullRequest pr)
    {
        ArgumentNullException.ThrowIfNull(pr);
        if (pr.Status == "completed")
            return new MergeOutcome.Done();
        if (pr.Status == "abandoned")
            return new MergeOutcome.Failed("the pull request was abandoned");
        var reason = pr.MergeFailureMessage is { Length: > 0 } message ? HostWords(message) : null;
        return pr.MergeStatus switch
        {
            "conflicts" => new MergeOutcome.Failed(reason ?? "the pull request has merge conflicts"),
            "rejectedByPolicy" => new MergeOutcome.Failed(reason ?? "a branch policy rejected the merge"),
            "failure" => new MergeOutcome.Failed(reason ?? "Azure DevOps could not merge it"),
            _ => new MergeOutcome.Pending(),
        };
    }

    /// <summary>The <c>mergeStrategy</c> a completion takes for <paramref name="method"/>: no fast-forward, squash and
    /// rebase (rebase and fast-forward). Azure's <c>rebaseMerge</c> (rebase with a merge commit) is no method here. The
    /// one map of methods to strategies.</summary>
    internal static string? Strategy(HostedMergeMethod method) => method switch
    {
        HostedMergeMethod.Merge => "noFastForward",
        HostedMergeMethod.Squash => "squash",
        HostedMergeMethod.Rebase => "rebase",
        _ => null,
    };

    /// <summary>The methods of <paramref name="strategies"/> (Azure's names), in the merge dialog's order; null for
    /// null or none left.</summary>
    internal static IReadOnlyList<HostedMergeMethod>? MergeMethodsOf(IReadOnlySet<string>? strategies)
    {
        if (strategies is null)
            return null;
        List<HostedMergeMethod> methods =
        [
            .. new[] { HostedMergeMethod.Merge, HostedMergeMethod.Squash, HostedMergeMethod.Rebase }
                .Where(method => Strategy(method) is { } strategy && strategies.Contains(strategy)),
        ];
        return methods.Count == 0 ? null : methods;
    }

    /// <summary>The strategies the merge strategy policies on <paramref name="pr"/>'s target branch allow, by Azure's
    /// names (<c>GET /&lt;org&gt;/&lt;project&gt;/_apis/policy/configurations?policyType=…</c>, <c>$top</c>, then the
    /// <c>x-ms-continuationtoken</c> answer header as <c>continuationToken</c>, at most <see cref="MaxPages"/> pages;
    /// <see cref="AllowedStrategies"/>). Null when none applies, they allow none, or they cannot be read (any
    /// HostingError).</summary>
    private async Task<IReadOnlySet<string>?> AllowedStrategiesAsync(
        AzureDevOpsPullRequest pr, HostedRepository repo, CancellationToken cancellationToken)
    {
        if (pr.TargetRefName is not { Length: > 0 } target || TryRepoPath(repo) is not { } path)
            return null;
        var configurations = new List<AzureDevOpsPolicyConfiguration>();
        string? continuation = null;
        try
        {
            for (var page = 0; page < MaxPages; page++)
            {
                List<(string, string)> query = [("policyType", MergeStrategyPolicyType), ("$top", "100")];
                if (continuation is not null)
                    query.Add(("continuationToken", continuation));
                var answer = await PerformAsync(
                    HttpMethod.Get, Url([path[0], path[1], "_apis", "policy", "configurations"], query), null,
                    cancellationToken).ConfigureAwait(false);
                configurations.AddRange(
                    HostingHttp.Decode<AzureDevOpsList<AzureDevOpsPolicyConfiguration>>(answer.Body).Value ?? []);
                if (answer.Header("x-ms-continuationtoken") is not { Length: > 0 } next || next == continuation)
                    break;
                continuation = next;
            }
        }
        catch (HostingError)
        {
            return null;
        }

        return AllowedStrategies(configurations, target, pr.Repository?.Id);
    }

    /// <summary>The strategies every enabled, blocking merge strategy policy whose scope takes
    /// <paramref name="targetRef"/> in repository <paramref name="repositoryID"/> allows (Azure checks each policy);
    /// null when none applies or they allow none.</summary>
    internal static IReadOnlySet<string>? AllowedStrategies(
        IReadOnlyList<AzureDevOpsPolicyConfiguration> configurations, string targetRef, string? repositoryID)
    {
        HashSet<string>? allowed = null;
        foreach (var configuration in configurations)
        {
            if (configuration.IsEnabled != true || configuration.IsBlocking == false
                || configuration.Type?.Id?.ToLowerInvariant() != MergeStrategyPolicyType)
            {
                continue;
            }

            if (configuration.PolicySettings is not { } settings
                || !(settings.Scope ?? []).Any(scope => IsInScope(scope, targetRef, repositoryID)))
            {
                continue;
            }

            var names = new[]
                {
                    ("noFastForward", settings.AllowNoFastForward), ("squash", settings.AllowSquash),
                    ("rebase", settings.AllowRebase), ("rebaseMerge", settings.AllowRebaseMerge),
                }
                .Where(flag => flag.Item2 == true).Select(flag => flag.Item1).ToHashSet(StringComparer.Ordinal);
            if (allowed is null)
                allowed = names;
            else
                allowed.IntersectWith(names);
        }

        return allowed is { Count: > 0 } ? allowed : null;
    }

    /// <summary>Whether a policy's scope takes <paramref name="targetRef"/> in repository
    /// <paramref name="repositoryID"/>, without case: a scope without a repository takes every repository of the
    /// project, one without a ref (nor a match kind) every branch; <c>exact</c> is the ref itself, <c>prefix</c> the ref
    /// itself or a ref under it. Another match kind (the default branch) takes none.</summary>
    internal static bool IsInScope(AzureDevOpsPolicyConfiguration.Scope scope, string targetRef, string? repositoryID)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (scope.RepositoryId is { } id && id.ToLowerInvariant() != repositoryID?.ToLowerInvariant())
            return false;
        if (scope.RefName?.ToLowerInvariant() is not { } name)
            return scope.MatchKind is null;
        var reference = targetRef.ToLowerInvariant();
        return scope.MatchKind?.ToLowerInvariant() switch
        {
            "exact" => reference == name,
            "prefix" => reference == name
                || reference.StartsWith(name.EndsWith('/') ? name : name + "/", StringComparison.Ordinal),
            _ => false,
        };
    }

    // Mapping

    /// <summary>
    /// The head's <c>owner:branch</c> label is set only for a branch of the same repository (null with a
    /// <c>forkSource</c>). <c>active</c> is open; <c>completed</c> (merged, at its <c>closedDate</c>, its
    /// <c>lastMergeCommit</c> the merge commit) and <c>abandoned</c> are closed. The requested reviewers are those who
    /// have not voted and not declined. <c>Mergeable</c> and <c>MergeableState</c> from <c>mergeStatus</c>
    /// (<see cref="Mergeable"/>, <see cref="MergeableState"/>); active labels only. The head commit is remembered with
    /// the number and project id, for <see cref="CheckRunsAsync"/>.
    /// </summary>
    private HostedPullRequest PullRequest(AzureDevOpsPullRequest pr, HostedRepository repo)
    {
        var source = BranchName(pr.SourceRefName) ?? "";
        var target = BranchName(pr.TargetRefName) ?? "";
        var merged = pr.Status == "completed";
        var head = pr.LastMergeSourceCommit?.CommitId ?? "";
        if (head.Length > 0)
        {
            lock (_memo.Lock)
                _memo.PullRequestByHead[HeadKey(repo, head)] = (pr.PullRequestId, pr.Repository?.Project?.Id);
        }

        var waiting = (pr.Reviewers ?? []).Where(reviewer => (reviewer.Vote ?? 0) == 0 && reviewer.HasDeclined != true);
        var created = GitLabDate.Parse(pr.CreationDate);
        var closed = GitLabDate.Parse(pr.ClosedDate);
        return new HostedPullRequest
        {
            Id = pr.PullRequestId,
            Number = pr.PullRequestId,
            Title = pr.Title ?? "",
            State = pr.Status == "active" ? "open" : "closed",
            Draft = pr.IsDraft,
            User = pr.CreatedBy?.Hosted,
            Body = pr.Description,
            BodyHTML = pr.Description is { } description ? MarkdownHtml.Html(description) : null,
            HtmlURL = WebURL(new HostedWebTarget.PullRequest(pr.PullRequestId), repo)?.AbsoluteUri ?? "",
            Head = new HostedBranchRef
            {
                Label = pr.ForkSource is null ? repo.Owner + ":" + source : null,
                Ref = source,
                Sha = head,
            },
            Base = new HostedBranchRef
            {
                Label = repo.Owner + ":" + target,
                Ref = target,
                Sha = pr.LastMergeTargetCommit?.CommitId ?? "",
            },
            Labels = [.. (pr.Labels ?? []).Where(label => label.Active != false)
                .Select(label => label.Name).OfType<string>().Where(name => name.Length > 0)
                .Select(name => new HostedLabel { Name = name })],
            RequestedReviewers = [.. waiting.Select(reviewer => reviewer.Identity.Hosted)],
            CreatedAt = created,
            UpdatedAt = closed ?? created,
            MergedAt = merged ? closed : null,
            Merged = merged,
            Mergeable = Mergeable(pr.MergeStatus),
            MergeableState = MergeableState(pr.MergeStatus),
            MergeCommitSHA = merged ? pr.LastMergeCommit?.CommitId : null,
        };
    }

    /// <summary><c>mergeStatus</c> as GitHub's conflict-free <c>mergeable</c>: true for <c>succeeded</c>, false for
    /// <c>conflicts</c>, else unknown.</summary>
    internal static bool? Mergeable(string? status) => status switch
    {
        "succeeded" => true,
        "conflicts" => false,
        _ => null,
    };

    /// <summary><c>mergeStatus</c> in GitHub's <c>mergeable_state</c> words: <c>succeeded</c> is <c>clean</c>,
    /// <c>conflicts</c> <c>dirty</c>, <c>notSet</c> and <c>queued</c> (not yet evaluated) <c>unknown</c>, and
    /// <c>rejectedByPolicy</c>, <c>failure</c> and any newer value <c>blocked</c>.</summary>
    internal static string? MergeableState(string? status) => status switch
    {
        null => null,
        "succeeded" => "clean",
        "conflicts" => "dirty",
        "notSet" or "queued" => "unknown",
        _ => "blocked",
    };

    /// <summary>The pull-request-by-head memo's key: the repository's path and the head commit, without
    /// case.</summary>
    private static string HeadKey(HostedRepository repo, string sha) =>
        string.Join("\n", repo.Path.Append(sha)).ToLowerInvariant();

    /// <summary><see cref="ReviewsAsync"/>' reviews from a pull request's reviewers (each GUID once).</summary>
    internal static IReadOnlyList<HostedReview> Reviews(AzureDevOpsPullRequest pr)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var rows = new List<(string Key, HostedReview Review)>();
        foreach (var reviewer in pr.Reviewers ?? [])
        {
            if (reviewer.Id?.ToLowerInvariant() is not { Length: > 0 } id || !seen.Add(id))
                continue;
            var vote = reviewer.Vote ?? 0;
            if (vote == 0 && reviewer.HasDeclined == true)
                continue;
            rows.Add((id, new HostedReview
            {
                Id = StableID("review", id),
                User = reviewer.Identity.Hosted,
                State = vote > 0 ? "APPROVED" : vote < 0 ? "CHANGES_REQUESTED" : "PENDING",
                Vote = vote,
                IsRequired = reviewer.IsRequired ?? false,
            }));
        }

        return [.. rows.OrderBy(row => row.Key, StringComparer.Ordinal).Select(row => row.Review)];
    }

    /// <summary>The active pull requests of <paramref name="repo"/> whose <paramref name="criterion"/>
    /// (<c>searchCriteria.creatorId</c> or <c>…reviewerId</c>) is the token's user, as issue-shaped rows
    /// (<c>PullRequest</c> and <c>Draft</c> set).</summary>
    private async Task<IReadOnlyList<HostedIssue>> ActivePullRequestsAsync(
        HostedRepository repo, string criterion, CancellationToken cancellationToken)
    {
        string[] path = [.. RepoPath(repo), "pullrequests"];
        var me = await MyIDAsync(cancellationToken).ConfigureAwait(false);
        var prs = await PagedListAsync<AzureDevOpsPullRequest>(
            path, [("searchCriteria.status", "active"), (criterion, me)], cancellationToken).ConfigureAwait(false);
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
                Labels = pull.Labels,
                CreatedAt = pull.CreatedAt,
                UpdatedAt = pull.UpdatedAt,
                PullRequest = new HostedIssue.PullRequestLink { Url = pull.HtmlURL },
                Draft = pull.Draft,
            };
        })];
    }

    // Request bodies (the Swift methods' local types)

    private static class CreateBodies
    {
        internal sealed record Body(
            [property: JsonPropertyName("sourceRefName")] string SourceRefName,
            [property: JsonPropertyName("targetRefName")] string TargetRefName,
            [property: JsonPropertyName("title")] string Title,
            [property: JsonPropertyName("description")] string? Description,
            [property: JsonPropertyName("isDraft")] bool IsDraft);
    }

    private static class VoteBodies
    {
        internal sealed record Body(
            [property: JsonPropertyName("vote")] int Vote,
            [property: JsonPropertyName("id")] string Id);
    }

    private static class LabelBodies
    {
        internal sealed record Body([property: JsonPropertyName("name")] string Name);
    }

    private static class CompleteBodies
    {
        internal sealed record Commit([property: JsonPropertyName("commitId")] string CommitId);

        internal sealed record Options([property: JsonPropertyName("mergeStrategy")] string MergeStrategy);

        internal sealed record Body(
            [property: JsonPropertyName("status")] string Status,
            [property: JsonPropertyName("lastMergeSourceCommit")] Commit LastMergeSourceCommit,
            [property: JsonPropertyName("completionOptions")] Options CompletionOptions);
    }

    private static class StatusBodies
    {
        internal sealed record Body([property: JsonPropertyName("status")] string Status);
    }

    private static class DescriptionBodies
    {
        internal sealed record Body([property: JsonPropertyName("description")] string Description);
    }
}
