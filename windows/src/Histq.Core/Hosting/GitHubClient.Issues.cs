// The GitHub client's issues and what an issue and a pull request share: issue lists and the single issue, the
// conversation comments, labels and assignees, closing and reopening, the description, the history entries (timeline),
// the issue and pull request extras (GraphQL), and the reactions on the item itself (GraphQL).
// Ported from GitHubClient.swift at 76522de. Differences from the Swift struct:
// - MarkdownHTML.escape is not ported yet (phase 7): the history entries use `Escaped` here, the same five
//   replacements, but per UTF-16 char rather than per Character (see `Escaped`).
// - The Swift `async let` side reads (the projects beside the extras, the project count beside the titles) start at
//   once as tasks; one still running when its method ends is cancelled and awaited first, as Swift does at scope exit.
// - A `try?` GraphQL read skips only a HostingError, but for the projects' reads, which never fail (they also skip a
//   cancellation): the caller's cancellation is thrown by the main read.
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Histq.Core;

public sealed partial class GitHubClient
{
    public async Task<IReadOnlyList<HostedIssue>> IssuesAsync(
        HostedRepository repo, HostedListState state, CancellationToken cancellationToken = default)
    {
        var url = Url([.. RepoPath(repo), "issues"], new Dictionary<string, string> { ["state"] = state.RawValue });
        var all = await ListAsync<HostedIssue>(url, cancellationToken).ConfigureAwait(false);
        return [.. all.Where(issue => !issue.IsPullRequest)];
    }

    public Task<IReadOnlyList<HostedIssue>> AssignedOpenIssuesAsync(
        HostedRepository repo, CancellationToken cancellationToken = default) =>
        SearchAsync(["is:issue", "is:open", "assignee:@me"], repo, cancellationToken);

    /// <summary>The single issue, with its milestone (the sidebar's) read beside <see cref="HostedIssue"/>'s JSON
    /// keys.</summary>
    public async Task<HostedIssue> IssueAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        var url = Url([.. RepoPath(repo), "issues", Text(number)]);
        var answer = await PerformAsync(HttpMethod.Get, url, null, cancellationToken).ConfigureAwait(false);
        var issue = HostingHttp.Decode<HostedIssue>(answer.Body);
        IssueJson.Extra? extra;
        try
        {
            extra = HostingHttp.Decode<IssueJson.Extra>(answer.Body);
        }
        catch (HostingError)
        {
            extra = null;
        }

        return extra?.Milestone is { } milestone
            ? issue with { Milestone = new HostedMilestone(milestone.Title, milestone.DueOn) }
            : issue;
    }

    /// <summary>A pull request's conversation comments are its issue's. The reaction counts come from each comment's
    /// REST rollup, the viewer's rights and own reactions from the viewer states (GraphQL).</summary>
    public async Task<IReadOnlyList<HostedComment>> CommentsAsync(
        HostedItem item, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        var url = Url([.. RepoPath(repo), "issues", Text(item.Number), "comments"]);
        var page = await ListWithReactionsAsync<HostedComment>(
            url, (comment, reactions) => comment with { Reactions = reactions }, cancellationToken).ConfigureAwait(false);
        return await WithViewerStatesAsync(page, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<HostedLabel>> LabelsAsync(
        HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repo);
        return await HostingCache.Shared.ListAsync(
            _cacheKey, "labels", repo,
            () => ListAsync<HostedLabel>(Url([.. RepoPath(repo), "labels"]), cancellationToken)).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<HostedUser>> AssignableUsersAsync(
        HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repo);
        return await HostingCache.Shared.ListAsync(
            _cacheKey, "assignableUsers", repo,
            () => ListAsync<HostedUser>(Url([.. RepoPath(repo), "assignees"]), cancellationToken)).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<HostedUser>> CollaboratorsAsync(
        HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repo);
        return await HostingCache.Shared.ListAsync(
            _cacheKey, "collaborators", repo,
            () => ListAsync<HostedUser>(Url([.. RepoPath(repo), "collaborators"]), cancellationToken))
            .ConfigureAwait(false);
    }

    /// <summary>An unknown name makes a new label: the repository's labels are read again.</summary>
    public async Task AddLabelsAsync(
        IReadOnlyList<string> names, HostedItem item, HostedRepository repo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(names);
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(repo);
        try
        {
            await SendAsync<IReadOnlyList<HostedLabel>>(
                HttpMethod.Post, Url([.. RepoPath(repo), "issues", Text(item.Number), "labels"]),
                new Dictionary<string, IReadOnlyList<string>> { ["labels"] = names }, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            HostingCache.Shared.Forget(["labels"], _cacheKey, repo);
        }
    }

    public async Task AddAssigneesAsync(
        IReadOnlyList<HostedUser> users, HostedItem item, HostedRepository repo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(users);
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(repo);
        try
        {
            var body = new Dictionary<string, IReadOnlyList<string>>
            {
                ["assignees"] = [.. users.Select(user => user.ReviewerID ?? user.Login)],
            };
            await SendAsync<NumberJson.Result>(
                HttpMethod.Post, Url([.. RepoPath(repo), "issues", Text(item.Number), "assignees"]), body,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            HostingCache.Shared.Forget(["assignableUsers", "collaborators"], _cacheKey, repo);
        }
    }

    public async Task<HostedComment> CommentAsync(
        HostedItem item, HostedRepository repo, string body, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(body);
        return await SendAsync<HostedComment>(
            HttpMethod.Post, Url([.. RepoPath(repo), "issues", Text(item.Number), "comments"]),
            new Dictionary<string, string> { ["body"] = body }, cancellationToken).ConfigureAwait(false);
    }

    public async Task SetOpenAsync(
        bool open, HostedItem item, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        await SendAsync<NumberJson.Result>(
            HttpMethod.Patch, Url([.. RepoPath(repo), "issues", Text(item.Number)]),
            new Dictionary<string, string> { ["state"] = open ? "open" : "closed" }, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary><c>PATCH /pulls/&lt;n&gt;</c> or <c>/issues/&lt;n&gt;</c> with the new <c>body</c>; GitHub refuses a
    /// user without the right (author or push) with a 403.</summary>
    public async Task EditDescriptionAsync(
        HostedItem item, HostedRepository repo, string body, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(body);
        var kind = item is HostedItem.PullRequest ? "pulls" : "issues";
        await SendAsync<IdJson.Result>(
            HttpMethod.Patch, Url([.. RepoPath(repo), kind, Text(item.Number)]),
            new Dictionary<string, string> { ["body"] = body }, cancellationToken).ConfigureAwait(false);
    }

    // History entries

    /// <summary>
    /// <c>GET /repos/{o}/{r}/issues/{n}/timeline</c>, every page: the item's events that are not comments or reviews
    /// (read elsewhere), each in Histq's words (<c>Text</c>, its HTML escaped: a label, title or branch is plain text)
    /// with GitHub's event name as <c>Action</c>. Consecutive commits by the same author are one "added N commits"
    /// entry with a list of their short ids (links to the commits) and subjects. An event GitHub adds later is left
    /// out, and so is an event of an unexpected shape (the Swift <c>Lossy</c>).
    /// </summary>
    public async Task<IReadOnlyList<HostedTimelineEvent>> TimelineEventsAsync(
        HostedItem item, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        var url = Url([.. RepoPath(repo), "issues", Text(item.Number), "timeline"]);
        var read = await PaginatedAsync<IReadOnlyList<JsonElement>, GitHubTimelineEvent?>(
            url, page => page.Select(element => Lenient<GitHubTimelineEvent>(element)), cancellationToken)
            .ConfigureAwait(false);
        var events = read.OfType<GitHubTimelineEvent>().ToList();
        var entries = new List<HostedTimelineEvent>();
        var commits = new List<GitHubTimelineEvent>();

        void FlushCommits()
        {
            if (commits.Count == 0)
                return;
            var first = commits[0];
            var count = commits.Count;
            var text = string.Create(CultureInfo.InvariantCulture, $"added {count} {(count == 1 ? "commit" : "commits")}");
            var items = commits.Select(commit =>
            {
                var sha = commit.Sha ?? "";
                var shortSha = Escaped(Prefix(sha, 7));
                var link = WebURL(new HostedWebTarget.Commit(sha), repo) is { } commitUrl
                    ? $"<a href=\"{Escaped(commitUrl.AbsoluteUri)}\"><code>{shortSha}</code></a>"
                    : $"<code>{shortSha}</code>";
                var subject = SwiftLines(commit.Message ?? "") is { Count: > 0 } lines ? lines[0] : "";
                return $"<li>{link} {Escaped(subject)}</li>";
            });
            // The commits' git author by name only (not an account: no id, avatar or role is looked up for it; the
            // entry shows the name alone).
            var author = first.Author?.Name is { } name ? new HostedUser(0, name) : null;
            entries.Add(new HostedTimelineEvent(
                $"commits-{first.Sha ?? ""}", author, first.Author?.Date, text,
                $"<p>{text}</p><ul>{string.Concat(items)}</ul>", "committed", "commit"));
            commits.Clear();
        }

        for (var index = 0; index < events.Count; index++)
        {
            var timelineEvent = events[index];
            if (timelineEvent.Event == "committed")
            {
                if (commits.Count > 0 && commits[^1].Author?.Name != timelineEvent.Author?.Name)
                    FlushCommits();
                commits.Add(timelineEvent);
                continue;
            }

            FlushCommits();
            if (Wording(timelineEvent, item) is not { } text)
                continue;
            var id = timelineEvent.Id is { } eventID
                ? eventID.ToString(CultureInfo.InvariantCulture)
                : string.Create(CultureInfo.InvariantCulture, $"at{index}");
            entries.Add(new HostedTimelineEvent(
                $"event-{id}", timelineEvent.Actor, timelineEvent.CreatedAt, text, $"<p>{Escaped(text)}</p>",
                timelineEvent.Event, timelineEvent.Event));
        }

        FlushCommits();
        // GitHub lists a merged pull request's `closed` beside its `merged`, at the same time; its page shows only the
        // merge. An earlier close (closed, reopened, then merged) stays.
        var mergedAt = entries.Where(entry => entry.Action == "merged").Select(entry => entry.CreatedAt)
            .OfType<DateTimeOffset>().ToHashSet();
        entries.RemoveAll(entry => entry.Action == "closed" && entry.CreatedAt is { } at && mergedAt.Contains(at));
        return entries;
    }

    /// <summary>An event in GitHub's words, without its actor ("added the bug label"); null for comments, reviews and
    /// events Histq does not word.</summary>
    internal static string? Wording(GitHubTimelineEvent timelineEvent, HostedItem item)
    {
        ArgumentNullException.ThrowIfNull(timelineEvent);
        var noun = item is HostedItem.PullRequest ? "pull request" : "issue";
        var someone = timelineEvent.Assignee?.Login ?? timelineEvent.RequestedReviewer?.Login
            ?? timelineEvent.RequestedTeam?.Name;
        var actor = timelineEvent.Actor?.Login;
        return timelineEvent.Event switch
        {
            "labeled" => timelineEvent.Label is { } label ? $"added the {label.Name} label" : null,
            "unlabeled" => timelineEvent.Label is { } label ? $"removed the {label.Name} label" : null,
            "assigned" => someone is null ? null : someone == actor ? "self-assigned this" : $"assigned {someone}",
            "unassigned" => someone is null
                ? null
                : someone == actor ? "removed their assignment" : $"unassigned {someone}",
            "review_requested" => someone is null ? null : $"requested a review from {someone}",
            "review_request_removed" => someone is null ? null : $"removed the request for review from {someone}",
            "milestoned" => timelineEvent.Milestone is { } milestone
                ? $"added this to the {milestone.Title} milestone"
                : null,
            "demilestoned" => timelineEvent.Milestone is { } milestone
                ? $"removed this from the {milestone.Title} milestone"
                : null,
            "renamed" => timelineEvent.Rename is { } rename
                ? $"changed the title from \"{rename.From}\" to \"{rename.To}\""
                : null,
            "closed" => $"closed this {noun}",
            "reopened" => $"reopened this {noun}",
            "merged" => timelineEvent.CommitID is { } merged
                ? $"merged commit {Prefix(merged, 7)}"
                : "merged this pull request",
            "head_ref_force_pushed" => "force-pushed the branch",
            "head_ref_deleted" => "deleted the branch",
            "head_ref_restored" => "restored the branch",
            "ready_for_review" => "marked this pull request as ready for review",
            "convert_to_draft" => "marked this pull request as draft",
            "base_ref_changed" => "changed the base branch",
            "referenced" => timelineEvent.CommitID is { } commit
                ? $"added a commit that referenced this {noun}: {Prefix(commit, 7)}"
                : null,
            "cross-referenced" => timelineEvent.Source?.Issue is { } source
                ? string.Create(CultureInfo.InvariantCulture, $"mentioned this {noun} in #{source.Number} {source.Title}")
                : null,
            _ => null,
        };
    }

    /// <summary>Swift's <c>prefix(n)</c> of a string: its first <paramref name="count"/> characters (text
    /// elements).</summary>
    private static string Prefix(string text, int count)
    {
        var index = 0;
        for (var taken = 0; taken < count && index < text.Length; taken++)
            index += StringInfo.GetNextTextElementLength(text, index);
        return text[..index];
    }

    /// <summary>
    /// Text for an HTML text node or a quoted attribute value: each UTF-16 char that is <c>&amp;</c>, <c>&lt;</c>,
    /// <c>&gt;</c>, <c>"</c> or <c>'</c> replaced, every other char kept. Ported from the Swift
    /// <c>MarkdownHTML.escape</c>, but deliberately per char, unlike Swift's per-<c>Character</c> loop: a grapheme can
    /// hide a markup char (a Prepend char before <c>&lt;</c>, a combining mark after <c>"</c>), which a per-grapheme
    /// match would leave live.
    /// </summary>
    private static string Escaped(string text)
    {
        var result = new StringBuilder(text.Length);
        foreach (var character in text)
        {
            var replacement = character switch
            {
                '&' => "&amp;",
                '<' => "&lt;",
                '>' => "&gt;",
                '"' => "&quot;",
                '\'' => "&#39;",
                _ => null,
            };
            if (replacement is null)
                result.Append(character);
            else
                result.Append(replacement);
        }

        return result.ToString();
    }

    // Issue extras

    /// <summary>
    /// The issue page's extras from GraphQL: the pinned comment, the type, the fields (the type's pinned ones, else the
    /// repository's, each with its value, then any other field with a value), the relationships, whether the token's
    /// user may edit the issue (<c>viewerCanUpdate</c>), and in a second query the projects (their titles need the
    /// <c>read:project</c> scope: without it, only how many).
    /// </summary>
    public async Task<HostedIssueExtras> IssueExtrasAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        _ = RepoPath(repo);
        var variables = new ItemVariables(repo.Owner, repo.Name, number);
        // Beside the main query, so a token without `read:project` (two reads) adds no round trip after it.
        using var projectsCancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var projects = ProjectsAsync(new HostedItem.Issue(number), repo, projectsCancel.Token);
        try
        {
            var answer = await GraphQLAsync<IssueExtrasJson.Answer>(IssueExtrasQuery, variables, cancellationToken)
                .ConfigureAwait(false);
            if (answer.Repository?.Issue is not { } issue)
                throw HostingError.NotFound();
            var values = (issue.IssueFieldValues?.Nodes ?? []).OfType<IssueExtrasJson.ValueNode>().ToList();
            var typeFields = issue.IssueType?.PinnedFields?.Select(field => field?.Name).OfType<string>().ToList();
            var pinned = typeFields is { Count: > 0 }
                ? typeFields
                : [.. (answer.Repository.PinnedIssueFields?.Nodes ?? []).Select(field => field?.Name).OfType<string>()];
            string? Value(string name) => values.FirstOrDefault(node => node.Field?.Name == name)?.Text;
            List<HostedIssueExtras.Field> fields = [.. pinned.Select(name => new HostedIssueExtras.Field(name, Value(name)))];
            foreach (var node in values)
            {
                if (node.Field?.Name is { } name && !pinned.Contains(name))
                    fields.Add(new HostedIssueExtras.Field(name, node.Text));
            }

            HostedIssueExtras.PinnedComment? pin = null;
            if (issue.PinnedIssueComment is { } pinnedComment && pinnedComment.IssueComment?.DatabaseId is { } commentID)
            {
                var by = pinnedComment.PinnedBy is { } actor
                    ? new HostedUser(actor.DatabaseId ?? 0, actor.Login, actor.AvatarUrl)
                    : null;
                pin = new HostedIssueExtras.PinnedComment(commentID, by, InternetDate(pinnedComment.PinnedAt));
            }

            var (titles, count) = await projects.ConfigureAwait(false);
            return new HostedIssueExtras
            {
                Type = issue.IssueType?.Name,
                SubIssues = issue.SubIssuesSummary?.Total ?? 0,
                SubIssuesCompleted = issue.SubIssuesSummary?.Completed ?? 0,
                BlockedBy = issue.IssueDependenciesSummary?.BlockedBy ?? 0,
                Blocking = issue.IssueDependenciesSummary?.Blocking ?? 0,
                ViewerCanUpdate = issue.ViewerCanUpdate,
                Parent = issue.Parent is { } parent ? new HostedIssueExtras.ParentIssue(parent.Number, parent.Title) : null,
                Pin = pin,
                Fields = fields,
                Projects = titles,
                ProjectCount = count,
            };
        }
        finally
        {
            await EndSideReadAsync(projects, projectsCancel).ConfigureAwait(false);
        }
    }

    /// <summary>The pull request's projects and the issues it closes: one GraphQL query for those issues (each with
    /// its repository, which may be another one; null when that query fails, so the projects still show), the projects
    /// read beside it as for an issue.</summary>
    public async Task<HostedPullRequestExtras> PullRequestExtrasAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        _ = RepoPath(repo);
        const string query = """
            query PullRequestExtras($owner: String!, $name: String!, $number: Int!) {
              repository(owner: $owner, name: $name) {
                pullRequest(number: $number) {
                  closingIssuesReferences(first: 20) {
                    nodes { number title state url repository { nameWithOwner } }
                  }
                }
              }
            }
            """;
        using var projectsCancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var projects = ProjectsAsync(new HostedItem.PullRequest(number), repo, projectsCancel.Token);
        try
        {
            PullRequestExtrasJson.Answer? answer;
            try
            {
                answer = await GraphQLAsync<PullRequestExtrasJson.Answer>(
                    query, new ItemVariables(repo.Owner, repo.Name, number), cancellationToken).ConfigureAwait(false);
            }
            catch (HostingError)
            {
                answer = null;
            }

            IReadOnlyList<HostedPullRequestExtras.ClosingIssue>? closing = answer?.Repository?.PullRequest is { } pull
                ?
                [
                    .. (pull.ClosingIssuesReferences?.Nodes ?? []).OfType<PullRequestExtrasJson.ClosingNode>()
                        .Select(node => new HostedPullRequestExtras.ClosingIssue(
                            node.Number, node.Title, node.State == "OPEN",
                            node.Repository?.NameWithOwner ?? repo.FullName, node.Url)),
                ]
                : null;
            var (titles, count) = await projects.ConfigureAwait(false);
            return new HostedPullRequestExtras { Projects = titles, ProjectCount = count, ClosingIssues = closing };
        }
        finally
        {
            await EndSideReadAsync(projects, projectsCancel).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The item's projects: their titles, or without the <c>read:project</c> scope only how many (null, the count);
    /// null, null when neither could be read. <c>issueOrPullRequest</c>, so both kinds share the query. Both reads run
    /// at once, so a token without the scope waits for no failed request first. Never fails, not even when cancelled.
    /// </summary>
    private async Task<(IReadOnlyList<string>? Titles, int? Count)> ProjectsAsync(
        HostedItem item, HostedRepository repo, CancellationToken cancellationToken)
    {
        var variables = new ItemVariables(repo.Owner, repo.Name, item.Number);
        const string titled = """
            query ItemProjects($owner: String!, $name: String!, $number: Int!) {
              repository(owner: $owner, name: $name) {
                issueOrPullRequest(number: $number) {
                  ... on Issue { projectItems(first: 20) { totalCount nodes { project { title } } } }
                  ... on PullRequest { projectItems(first: 20) { totalCount nodes { project { title } } } }
                }
              }
            }
            """;
        const string counted = """
            query ItemProjectCount($owner: String!, $name: String!, $number: Int!) {
              repository(owner: $owner, name: $name) {
                issueOrPullRequest(number: $number) {
                  ... on Issue { projectItems { totalCount } }
                  ... on PullRequest { projectItems { totalCount } }
                }
              }
            }
            """;
        using var countCancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var titles = ProjectsReadAsync(titled, variables, cancellationToken);
        var count = ProjectsReadAsync(counted, variables, countCancel.Token);
        try
        {
            if ((await titles.ConfigureAwait(false))?.Repository?.IssueOrPullRequest?.ProjectItems is { } items)
            {
                return ([.. (items.Nodes ?? []).Select(node => node?.Project?.Title).OfType<string>()],
                    items.TotalCount);
            }

            return (null, (await count.ConfigureAwait(false))?.Repository?.IssueOrPullRequest?.ProjectItems?.TotalCount);
        }
        finally
        {
            await EndSideReadAsync(count, countCancel).ConfigureAwait(false);
        }
    }

    /// <summary>One of the projects' reads (Swift's <c>try?</c>): null when it fails or is cancelled.</summary>
    private async Task<ProjectsJson.Answer?> ProjectsReadAsync(
        string query, ItemVariables variables, CancellationToken cancellationToken)
    {
        try
        {
            return await GraphQLAsync<ProjectsJson.Answer>(query, variables, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is HostingError or OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>The end of a side read started beside the method's own (a Swift <c>async let</c> at scope exit): when
    /// it still runs, it is cancelled, then awaited, so no request outlives the method. The side read never
    /// fails.</summary>
    private static async Task EndSideReadAsync(Task side, CancellationTokenSource cancel)
    {
        if (side.IsCompleted)
            return;
        await cancel.CancelAsync().ConfigureAwait(false);
        await side.ConfigureAwait(false);
    }

    /// <summary><paramref name="text"/> as the default <c>ISO8601DateFormatter</c> reads it (internet date time,
    /// whole seconds, <c>Z</c> or an offset); null otherwise.</summary>
    private static DateTimeOffset? InternetDate(string? text) =>
        text is not null && DateTimeOffset.TryParseExact(
            text, ["yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:sszzz"], CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var date)
            ? date
            : null;

    private const string IssueExtrasQuery = """
        query IssueExtras($owner: String!, $name: String!, $number: Int!) {
          repository(owner: $owner, name: $name) {
            pinnedIssueFields(first: 20) { nodes { ...FieldName } }
            issue(number: $number) {
              viewerCanUpdate
              issueType { name pinnedFields { ...FieldName } }
              pinnedIssueComment {
                pinnedAt
                pinnedBy { login avatarUrl ... on User { databaseId } }
                issueComment { databaseId }
              }
              parent { number title }
              subIssuesSummary { total completed }
              issueDependenciesSummary { blockedBy blocking }
              issueFieldValues(first: 20) {
                nodes {
                  ... on IssueFieldDateValue { value field { ...FieldName } }
                  ... on IssueFieldTextValue { value field { ...FieldName } }
                  ... on IssueFieldNumberValue { numberValue: value field { ...FieldName } }
                  ... on IssueFieldSingleSelectValue { value field { ...FieldName } }
                  ... on IssueFieldMultiSelectValue { value field { ...FieldName } }
                }
              }
            }
          }
        }
        fragment FieldName on IssueFields {
          ... on IssueFieldDate { name } ... on IssueFieldText { name } ... on IssueFieldNumber { name }
          ... on IssueFieldSingleSelect { name } ... on IssueFieldMultiSelect { name }
        }
        """;

    // Reactions on the item itself

    /// <summary>The pull request's or issue's own reactions, from GraphQL <c>reactionGroups</c> (REST's
    /// <c>reactions</c> rollup has no viewer state): each kind with a reaction, in <see cref="ReactionKinds"/> order,
    /// the token's user's marked.</summary>
    public async Task<IReadOnlyList<HostedReaction>> ItemReactionsAsync(
        HostedItem item, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        var node = await ItemNodeAsync(item, repo, cancellationToken).ConfigureAwait(false);
        return Reactions(node.ReactionGroups ?? []);
    }

    /// <summary>GraphQL reaction groups as <see cref="HostedReaction"/>s: each kind with a reaction, in
    /// <see cref="ReactionKinds"/> order, the token's user's marked.</summary>
    private static IReadOnlyList<HostedReaction> Reactions(IReadOnlyList<ItemNodeJson.Group> groups)
    {
        var result = new List<HostedReaction>();
        foreach (var (restName, graphQLName) in ReactionContents)
        {
            if (groups.FirstOrDefault(group => group.Content == graphQLName) is { Reactors.TotalCount: > 0 and var count } found)
                result.Add(new HostedReaction(restName, count, found.ViewerHasReacted == true));
        }

        return result;
    }

    /// <summary>GraphQL <c>addReaction</c> on the item's node id, read first.</summary>
    public Task AddItemReactionAsync(
        string kind, HostedItem item, HostedRepository repo, CancellationToken cancellationToken = default) =>
        SetItemReactionAsync(kind, item, repo, added: true, cancellationToken);

    /// <summary>GraphQL <c>removeReaction</c> on the item's node id, read first.</summary>
    public Task RemoveItemReactionAsync(
        string kind, HostedItem item, HostedRepository repo, CancellationToken cancellationToken = default) =>
        SetItemReactionAsync(kind, item, repo, added: false, cancellationToken);

    private async Task SetItemReactionAsync(
        string kind, HostedItem item, HostedRepository repo, bool added, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(kind);
        if (!ReactionContents.Any(content => content.RestName == kind))
            throw HostingError.ValidationFailed($"not a GitHub reaction: {kind}");
        var node = await ItemNodeAsync(item, repo, cancellationToken).ConfigureAwait(false);
        await SetReactionAsync(
            kind, new HostedCommentRef(HostedCommentKind.General, item.Number, node.Id), repo, added, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>The item's node id and reaction groups: <c>repository.issueOrPullRequest(number:)</c>, so a pull
    /// request and an issue share one query. A number that names the other kind of item is refused.</summary>
    private async Task<ItemNodeJson.ItemNode> ItemNodeAsync(
        HostedItem item, HostedRepository repo, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        _ = RepoPath(repo);
        const string query = """
            query ItemReactions($owner: String!, $name: String!, $number: Int!) {
              repository(owner: $owner, name: $name) {
                issueOrPullRequest(number: $number) {
                  __typename
                  ... on Issue { id reactionGroups { content viewerHasReacted reactors { totalCount } } }
                  ... on PullRequest { id reactionGroups { content viewerHasReacted reactors { totalCount } } }
                }
              }
            }
            """;
        var answer = await GraphQLAsync<ItemNodeJson.Answer>(
            query, new ItemVariables(repo.Owner, repo.Name, item.Number), cancellationToken).ConfigureAwait(false);
        var typename = item is HostedItem.PullRequest ? "PullRequest" : "Issue";
        return answer.Repository?.IssueOrPullRequest is { } node && node.Typename == typename && node.Id.Length > 0
            ? node
            : throw HostingError.NotFound();
    }

    // The Swift methods' local request and answer types, one holder per method so each keeps its Swift name.

    private static class IssueJson
    {
        internal sealed record Extra([property: JsonPropertyName("milestone")] Milestone? Milestone = null);

        internal sealed record Milestone(
            [property: JsonPropertyName("title")] string Title,
            [property: JsonPropertyName("due_on")] string? DueOn = null);
    }

    private static class IssueExtrasJson
    {
        internal sealed record Answer([property: JsonPropertyName("repository")] Repository? Repository = null);

        internal sealed record FieldName([property: JsonPropertyName("name")] string? Name = null);

        internal sealed record Repository(
            [property: JsonPropertyName("pinnedIssueFields")] Fields? PinnedIssueFields = null,
            [property: JsonPropertyName("issue")] IssueNode? Issue = null);

        internal sealed record Fields([property: JsonPropertyName("nodes")] IReadOnlyList<FieldName?>? Nodes = null);

        internal sealed record IssueNode(
            [property: JsonPropertyName("issueType")] IssueType? IssueType = null,
            [property: JsonPropertyName("pinnedIssueComment")] Pinned? PinnedIssueComment = null,
            [property: JsonPropertyName("parent")] Parent? Parent = null,
            [property: JsonPropertyName("subIssuesSummary")] SubIssues? SubIssuesSummary = null,
            [property: JsonPropertyName("issueDependenciesSummary")] Dependencies? IssueDependenciesSummary = null,
            [property: JsonPropertyName("issueFieldValues")] Values? IssueFieldValues = null,
            [property: JsonPropertyName("viewerCanUpdate")] bool? ViewerCanUpdate = null);

        internal sealed record IssueType(
            [property: JsonPropertyName("name")] string Name,
            [property: JsonPropertyName("pinnedFields")] IReadOnlyList<FieldName>? PinnedFields = null);

        internal sealed record Pinned(
            [property: JsonPropertyName("pinnedAt")] string? PinnedAt = null,
            [property: JsonPropertyName("pinnedBy")] Actor? PinnedBy = null,
            [property: JsonPropertyName("issueComment")] Comment? IssueComment = null);

        internal sealed record Actor(
            [property: JsonPropertyName("login")] string Login,
            [property: JsonPropertyName("avatarUrl")] string? AvatarUrl = null,
            [property: JsonPropertyName("databaseId")] long? DatabaseId = null);

        internal sealed record Comment([property: JsonPropertyName("databaseId")] long? DatabaseId = null);

        internal sealed record Parent(
            [property: JsonPropertyName("number")] int Number,
            [property: JsonPropertyName("title")] string Title);

        internal sealed record SubIssues(
            [property: JsonPropertyName("total")] int? Total = null,
            [property: JsonPropertyName("completed")] int? Completed = null);

        internal sealed record Dependencies(
            [property: JsonPropertyName("blockedBy")] int? BlockedBy = null,
            [property: JsonPropertyName("blocking")] int? Blocking = null);

        internal sealed record Values([property: JsonPropertyName("nodes")] IReadOnlyList<ValueNode?>? Nodes = null);

        internal sealed record ValueNode(
            [property: JsonPropertyName("value")] string? Value = null,
            [property: JsonPropertyName("numberValue")] double? NumberValue = null,
            [property: JsonPropertyName("field")] FieldName? Field = null)
        {
            /// <summary>The value as the page shows it: a number without a trailing ".0" (Swift's <c>String</c> of a
            /// Double otherwise, lowercase exponent included).</summary>
            [JsonIgnore]
            public string? Text => Value ?? (NumberValue is { } number
                ? Math.Round(number) == number && Math.Abs(number) < 1e15
                    ? ((long)number).ToString(CultureInfo.InvariantCulture)
                    : number.ToString(CultureInfo.InvariantCulture).ToLowerInvariant()
                : null);
        }
    }

    private static class PullRequestExtrasJson
    {
        internal sealed record Answer([property: JsonPropertyName("repository")] Repository? Repository = null);

        internal sealed record Repository([property: JsonPropertyName("pullRequest")] Pull? PullRequest = null);

        internal sealed record Pull(
            [property: JsonPropertyName("closingIssuesReferences")] Closing? ClosingIssuesReferences = null);

        internal sealed record Closing([property: JsonPropertyName("nodes")] IReadOnlyList<ClosingNode?>? Nodes = null);

        internal sealed record ClosingNode(
            [property: JsonPropertyName("number")] int Number,
            [property: JsonPropertyName("title")] string Title,
            [property: JsonPropertyName("state")] string? State = null,
            [property: JsonPropertyName("url")] string? Url = null,
            [property: JsonPropertyName("repository")] Owner? Repository = null);

        internal sealed record Owner([property: JsonPropertyName("nameWithOwner")] string NameWithOwner);
    }

    private static class ProjectsJson
    {
        internal sealed record Answer([property: JsonPropertyName("repository")] Repository? Repository = null);

        internal sealed record Repository([property: JsonPropertyName("issueOrPullRequest")] Item? IssueOrPullRequest = null);

        internal sealed record Item([property: JsonPropertyName("projectItems")] Items? ProjectItems = null);

        internal sealed record Items(
            [property: JsonPropertyName("totalCount")] int TotalCount,
            [property: JsonPropertyName("nodes")] IReadOnlyList<ItemNode?>? Nodes = null);

        internal sealed record ItemNode([property: JsonPropertyName("project")] Project? Project = null);

        internal sealed record Project([property: JsonPropertyName("title")] string Title);
    }

    /// <summary>The Swift <c>ItemNode</c> and its reaction group (also a pending comment's).</summary>
    private static class ItemNodeJson
    {
        internal sealed record Answer([property: JsonPropertyName("repository")] Repository? Repository = null);

        internal sealed record Repository(
            [property: JsonPropertyName("issueOrPullRequest")] ItemNode? IssueOrPullRequest = null);

        internal sealed record ItemNode(
            [property: JsonPropertyName("__typename")] string Typename,
            [property: JsonPropertyName("id")] string Id,
            [property: JsonPropertyName("reactionGroups")] IReadOnlyList<Group>? ReactionGroups = null);

        internal sealed record Group(
            [property: JsonPropertyName("content")] string Content,
            [property: JsonPropertyName("viewerHasReacted")] bool? ViewerHasReacted = null,
            [property: JsonPropertyName("reactors")] Reactors? Reactors = null);

        internal sealed record Reactors([property: JsonPropertyName("totalCount")] int TotalCount);
    }
}

/// <summary>An entry of GitHub's issue timeline (<c>GET .../issues/{n}/timeline</c>), only the fields Histq words; every
/// one is optional, as the shape differs per event (a <c>committed</c> entry has <c>sha</c>, <c>message</c> and
/// <c>author</c> instead of an <c>id</c>, <c>actor</c> and <c>created_at</c>). Ported from GitHubClient.swift at
/// 76522de.</summary>
internal sealed record GitHubTimelineEvent
{
    [JsonPropertyName("id")]
    public long? Id { get; init; }

    [JsonPropertyName("event")]
    public string? Event { get; init; }

    [JsonPropertyName("actor")]
    public HostedUser? Actor { get; init; }

    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; init; }

    [JsonPropertyName("label")]
    public NamedValue? Label { get; init; }

    [JsonPropertyName("milestone")]
    public MilestoneValue? Milestone { get; init; }

    [JsonPropertyName("rename")]
    public RenameValue? Rename { get; init; }

    [JsonPropertyName("assignee")]
    public HostedUser? Assignee { get; init; }

    [JsonPropertyName("requested_reviewer")]
    public HostedUser? RequestedReviewer { get; init; }

    [JsonPropertyName("requested_team")]
    public NamedValue? RequestedTeam { get; init; }

    [JsonPropertyName("commit_id")]
    public string? CommitID { get; init; }

    [JsonPropertyName("sha")]
    public string? Sha { get; init; }

    [JsonPropertyName("message")]
    public string? Message { get; init; }

    [JsonPropertyName("author")]
    public Person? Author { get; init; }

    [JsonPropertyName("source")]
    public SourceValue? Source { get; init; }

    /// <summary>The Swift <c>Label</c> and <c>Team</c>: a name.</summary>
    public sealed record NamedValue([property: JsonPropertyName("name")] string Name);

    public sealed record MilestoneValue([property: JsonPropertyName("title")] string Title);

    public sealed record RenameValue(
        [property: JsonPropertyName("from")] string From,
        [property: JsonPropertyName("to")] string To);

    public sealed record Person(
        [property: JsonPropertyName("name")] string? Name = null,
        [property: JsonPropertyName("date")] DateTimeOffset? Date = null);

    public sealed record SourceValue([property: JsonPropertyName("issue")] SourceIssue? Issue = null);

    public sealed record SourceIssue(
        [property: JsonPropertyName("number")] int Number,
        [property: JsonPropertyName("title")] string Title);
}
