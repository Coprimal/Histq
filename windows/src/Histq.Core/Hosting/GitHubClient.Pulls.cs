// The GitHub client's pull request reads and writes: lists (the repository's and the @me searches), the single pull
// request with what the merge box and the sidebar read, its commits, files and check runs, opening one, requesting
// reviewers, the merge pinned to the reviewed head, the merge box's update branch and head branch actions, and a merged
// pull request's Revert. Ported from GitHubClient.swift at 76522de, plus the Revert and the push-right fallback
// (0b17218) at ee39bcc.
using System.Globalization;
using System.Text.Json.Serialization;

namespace Histq.Core;

public sealed partial class GitHubClient
{
    public async Task<IReadOnlyList<HostedPullRequest>> PullRequestsAsync(
        HostedRepository repo, HostedListState state, CancellationToken cancellationToken = default)
    {
        var url = Url([.. RepoPath(repo), "pulls"], new Dictionary<string, string> { ["state"] = state.RawValue });
        return await ListAsync<HostedPullRequest>(url, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The single pull request, with what the merge box and the sidebar read beside
    /// <see cref="HostedPullRequest"/>'s JSON keys: who merged it and its merge commit, whether the token's user may
    /// push to the base repository (<c>permissions</c>, only on a single pull request, else the repository's own), and
    /// its milestone. Extras of an unexpected shape are left out.
    /// </summary>
    public async Task<HostedPullRequest> PullRequestAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        var url = Url([.. RepoPath(repo), "pulls", Text(number)]);
        var answer = await PerformAsync(HttpMethod.Get, url, null, cancellationToken).ConfigureAwait(false);
        var pull = HostingHttp.Decode<HostedPullRequest>(answer.Body);
        PullRequestJson.Extra? extra;
        try
        {
            extra = HostingHttp.Decode<PullRequestJson.Extra>(answer.Body);
        }
        catch (HostingError)
        {
            extra = null;
        }

        if (extra is not null)
        {
            pull = pull with
            {
                MergedBy = extra.MergedBy,
                MergeCommitSHA = extra.MergeCommitSHA,
                ViewerCanPush = extra.Base?.Repo?.Permissions?.Push,
                Milestone = extra.Milestone is { } milestone ? new HostedMilestone(milestone.Title, milestone.DueOn) : null,
            };
        }

        // github.com no longer nests `permissions` in the pull request's base repository: read them from the
        // repository itself (kept like the other repository-wide reads). A failure leaves it unknown.
        if (pull.ViewerCanPush is null)
        {
            try
            {
                pull = pull with { ViewerCanPush = await ViewerCanPushAsync(repo, cancellationToken).ConfigureAwait(false) };
            }
            catch (HostingError)
            {
                // Unknown (the Mac's `try?`).
            }
        }

        // A push right edits any description; without it, only the author's own (left to the app).
        return pull.ViewerCanPush == true ? pull with { ViewerCanEditDescription = true } : pull;
    }

    /// <summary>Whether the token's user may push to <paramref name="repo"/> (<c>GET repos/&lt;repo&gt;</c>'s
    /// <c>permissions.push</c>); null when it is not said. Windows: HostingCache keeps the decoded repository rather
    /// than the <c>bool?</c>, whose boxed null would never be found again (the Mac keeps a nil too).</summary>
    private async Task<bool?> ViewerCanPushAsync(HostedRepository repo, CancellationToken cancellationToken)
    {
        var found = await HostingCache.Shared.ListAsync(
            _cacheKey, "viewerCanPush", repo,
            () => GetAsync<ViewerCanPushJson.Repository>(Url(RepoPath(repo)), cancellationToken)).ConfigureAwait(false);
        return found.Permissions?.Push;
    }

    public Task<IReadOnlyList<HostedIssue>> MyOpenPullRequestsAsync(
        HostedRepository repo, CancellationToken cancellationToken = default) =>
        SearchAsync(["is:pr", "is:open", "author:@me"], repo, cancellationToken);

    public Task<IReadOnlyList<HostedIssue>> ReviewRequestedPullRequestsAsync(
        HostedRepository repo, CancellationToken cancellationToken = default) =>
        SearchAsync(["is:pr", "is:open", "review-requested:@me"], repo, cancellationToken);

    public async Task<IReadOnlyList<HostedCommit>> PullRequestCommitsAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        var url = Url([.. RepoPath(repo), "pulls", Text(number), "commits"]);
        return await ListAsync<HostedCommit>(url, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<HostedPullRequestFile>> PullRequestFilesAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        var url = Url([.. RepoPath(repo), "pulls", Text(number), "files"]);
        return await ListAsync<HostedPullRequestFile>(url, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<HostedCheckRun>> CheckRunsAsync(
        string reference, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reference);
        var first = Url([.. RepoPath(repo), "commits", reference, "check-runs"]);
        return await PaginatedAsync<CheckRunsJson.Page, HostedCheckRun>(first, page => page.CheckRuns, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<HostedPullRequest> CreatePullRequestAsync(
        NewPullRequest pullRequest, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pullRequest);
        var body = new CreateJson.Body(
            pullRequest.Title, pullRequest.Head, pullRequest.Base, pullRequest.Body, pullRequest.Draft);
        return await SendAsync<HostedPullRequest>(HttpMethod.Post, Url([.. RepoPath(repo), "pulls"]), body, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task RequestReviewersAsync(
        IReadOnlyList<HostedUser> users, int number, HostedRepository repo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(users);
        var url = Url([.. RepoPath(repo), "pulls", Text(number), "requested_reviewers"]);
        var body = new Dictionary<string, IReadOnlyList<string>>
        {
            ["reviewers"] = [.. users.Select(user => user.ReviewerID ?? user.Login)],
        };
        await SendAsync<NumberJson.Result>(HttpMethod.Post, url, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Merges only while the head is still <paramref name="sha"/>, the commit the user reviewed: a push in
    /// between makes GitHub answer 409, thrown as <see cref="HostingErrorKind.HeadChanged"/>, rather than merging
    /// commits nobody saw.</summary>
    public async Task MergeAsync(
        int number, HostedRepository repo, HostedMergeMethod method, string sha,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sha);
        // A method GitHub has not (Bitbucket's) is refused unsent.
        if (!MergeMethods.Contains(method))
            throw HostingError.ValidationFailed("GitHub has no such merge method");
        var url = Url([.. RepoPath(repo), "pulls", Text(number), "merge"]);
        try
        {
            await SendAsync<MergeJson.Result>(HttpMethod.Put, url, new MergeJson.Body(method.RawValue, sha), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (HostingError error) when (error is { Kind: HostingErrorKind.Http, Status: 409 })
        {
            // Mapped here only: a 409 of another endpoint means something else.
            throw HostingError.HeadChanged();
        }
    }

    // Merge box: update and head branch

    /// <summary><c>PUT .../pulls/{n}/update-branch</c> with <c>expected_head_sha</c>: GitHub merges the base into the
    /// head and answers 202 at once (it finishes later). A 422 that names the expected sha is
    /// <see cref="HostingErrorKind.HeadChanged"/> (pushed to since it was shown); any other 422 stays
    /// <see cref="HostingErrorKind.ValidationFailed"/>.</summary>
    public async Task UpdateBranchAsync(
        int number, HostedRepository repo, string expectedHeadSHA, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expectedHeadSHA);
        var url = Url([.. RepoPath(repo), "pulls", Text(number), "update-branch"]);
        try
        {
            await SendAsync<UpdateBranchJson.Result>(
                HttpMethod.Put, url, new UpdateBranchJson.Body(expectedHeadSHA), cancellationToken).ConfigureAwait(false);
        }
        catch (HostingError error) when (error.Kind == HostingErrorKind.ValidationFailed
            && (error.Text ?? "").Contains("sha", StringComparison.CurrentCultureIgnoreCase))
        {
            throw HostingError.HeadChanged();
        }
    }

    /// <summary><c>GET git/ref/heads/&lt;branch&gt;</c>: whether the branch still exists (404: deleted).</summary>
    public async Task<bool> HeadBranchExistsAsync(
        string branch, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(branch);
        var url = Url([.. RepoPath(repo), "git", "ref", .. HeadsPath(branch)]);
        try
        {
            var found = await GetAsync<BranchJson.Ref>(url, cancellationToken).ConfigureAwait(false);
            return found.Value == $"refs/heads/{branch}";
        }
        catch (HostingError error) when (error.Kind == HostingErrorKind.NotFound)
        {
            return false;
        }
    }

    /// <summary><c>DELETE git/refs/heads/&lt;branch&gt;</c>, answered 204 without a body.</summary>
    public async Task DeleteHeadBranchAsync(
        string branch, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(branch);
        var url = Url([.. RepoPath(repo), "git", "refs", .. HeadsPath(branch)]);
        await PerformAsync(HttpMethod.Delete, url, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary><c>POST git/refs</c> with <c>refs/heads/&lt;branch&gt;</c> at <paramref name="sha"/>: the deleted
    /// branch made again where it was.</summary>
    public async Task RestoreHeadBranchAsync(
        string branch, string sha, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(branch);
        ArgumentNullException.ThrowIfNull(sha);
        _ = HeadsPath(branch);
        var body = new Dictionary<string, string> { ["ref"] = $"refs/heads/{branch}", ["sha"] = sha };
        await SendAsync<BranchJson.Result>(HttpMethod.Post, Url([.. RepoPath(repo), "git", "refs"]), body, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>GraphQL's <c>revertPullRequest</c> (REST has none): GitHub makes a branch with the revert of the merge
    /// and opens a pull request of it into the same base, as the merged box's Revert does on github.com. Returns the
    /// new pull request's number; an answer without it is <see cref="HostingErrorKind.InvalidResponse"/>.</summary>
    public async Task<int> RevertPullRequestAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        var id = await PullRequestNodeIDAsync(number, repo, cancellationToken).ConfigureAwait(false);
        var answer = await GraphQLAsync<RevertJson.Answer>(
            "mutation RevertPullRequest($input: RevertPullRequestInput!) { "
                + "revertPullRequest(input: $input) { revertPullRequest { number } } }",
            new RevertJson.Variables(new RevertJson.Input(id)), cancellationToken).ConfigureAwait(false);
        return answer.RevertPullRequest?.RevertPullRequest?.Number
            ?? throw HostingError.InvalidResponse("a revert without its pull request");
    }

    /// <summary><c>heads</c> then the branch's segments (<c>feature/x</c> is two), each percent-encoded by
    /// <see cref="Url"/>; a branch with an empty, <c>.</c> or <c>..</c> segment is refused, so the path never leaves
    /// <c>git/refs</c>.</summary>
    private static string[] HeadsPath(string branch)
    {
        var segments = branch.Split('/');
        if (segments.Any(segment => segment is "" or "." or ".."))
            throw HostingError.ValidationFailed($"not a branch name: {branch}");
        return ["heads", .. segments];
    }

    private static string Text(int number) => number.ToString(CultureInfo.InvariantCulture);

    // The Swift methods' local request and answer types, one holder per method so each keeps its Swift name.

    private static class PullRequestJson
    {
        internal sealed record Extra(
            [property: JsonPropertyName("merged_by")] HostedUser? MergedBy = null,
            [property: JsonPropertyName("merge_commit_sha")] string? MergeCommitSHA = null,
            [property: JsonPropertyName("base")] Base? Base = null,
            [property: JsonPropertyName("milestone")] Milestone? Milestone = null);

        internal sealed record Base([property: JsonPropertyName("repo")] Repo? Repo = null);

        internal sealed record Repo([property: JsonPropertyName("permissions")] Permissions? Permissions = null);

        internal sealed record Permissions([property: JsonPropertyName("push")] bool? Push = null);

        internal sealed record Milestone(
            [property: JsonPropertyName("title")] string Title,
            [property: JsonPropertyName("due_on")] string? DueOn = null);
    }

    private static class ViewerCanPushJson
    {
        internal sealed record Repository([property: JsonPropertyName("permissions")] Permissions? Permissions = null);

        internal sealed record Permissions([property: JsonPropertyName("push")] bool? Push = null);
    }

    private static class CheckRunsJson
    {
        internal sealed record Page(
            [property: JsonPropertyName("check_runs")] IReadOnlyList<HostedCheckRun> CheckRuns);
    }

    private static class CreateJson
    {
        internal sealed record Body(
            [property: JsonPropertyName("title")] string Title,
            [property: JsonPropertyName("head")] string Head,
            [property: JsonPropertyName("base")] string Base,
            [property: JsonPropertyName("body")] string? Text,
            [property: JsonPropertyName("draft")] bool Draft);
    }

    private static class NumberJson
    {
        internal sealed record Result([property: JsonPropertyName("number")] int Number);
    }

    private static class MergeJson
    {
        internal sealed record Body(
            [property: JsonPropertyName("merge_method")] string Method,
            [property: JsonPropertyName("sha")] string Sha);

        internal sealed record Result([property: JsonPropertyName("merged")] bool? Merged = null);
    }

    private static class UpdateBranchJson
    {
        internal sealed record Body([property: JsonPropertyName("expected_head_sha")] string Sha);

        internal sealed record Result([property: JsonPropertyName("message")] string? Message = null);
    }

    private static class BranchJson
    {
        internal sealed record Ref([property: JsonPropertyName("ref")] string Value);

        internal sealed record Result([property: JsonPropertyName("ref")] string Value);
    }

    private static class RevertJson
    {
        internal sealed record Variables([property: JsonPropertyName("input")] Input Input);

        internal sealed record Input([property: JsonPropertyName("pullRequestId")] string PullRequestId);

        internal sealed record Answer([property: JsonPropertyName("revertPullRequest")] Payload? RevertPullRequest = null);

        internal sealed record Payload([property: JsonPropertyName("revertPullRequest")] Pull? RevertPullRequest = null);

        internal sealed record Pull([property: JsonPropertyName("number")] int Number);
    }
}
