// The GitHub client's reviews and review threads: reviews and their inline comments (REST, with the token's user's
// rights, own reactions and hidden state from GraphQL), the review threads' states, replying, resolving, submitting a
// review, the comment writes (edit, delete, reactions, hide), new inline comments, and the token's user's pending
// review (GraphQL only).
// Ported from GitHubClient.swift at 76522de. Differences from the Swift struct:
// - Swift's lenient custom decoders (`try?` per field: the database id, a thread's first comment, a viewer-state node,
//   a pending comment, the REST `reactions` rollup) read those values from JsonElement with `Lenient`, so one odd field
//   leaves only itself out, as on the Mac; the fields the Mac reads strictly stay strict records.
// - A `try?` GraphQL read skips only a HostingError: the caller's cancellation is thrown, where Swift swallows it too.
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Histq.Core;

public sealed partial class GitHubClient
{
    public async Task<IReadOnlyList<HostedReview>> ReviewsAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        var url = Url([.. RepoPath(repo), "pulls", Text(number), "reviews"]);
        return await ListAsync<HostedReview>(url, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The inline comments of every review of pull request <paramref name="number"/>, roots and replies, on
    /// files and lines. The reviews themselves only hold their summary body: without these, a review's threads never
    /// show.</summary>
    public async Task<IReadOnlyList<HostedReviewComment>> ReviewCommentsAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        var url = Url([.. RepoPath(repo), "pulls", Text(number), "comments"]);
        var page = await ListWithReactionsAsync<HostedReviewComment>(
            url, (comment, reactions) => comment with { Reactions = reactions }, cancellationToken).ConfigureAwait(false);
        return await WithViewerStatesAsync(page, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether each review thread of pull request <paramref name="number"/> is resolved or outdated and whether the
    /// token's user may resolve it, which only GraphQL has; 100 threads a page, up to <see cref="MaxPages"/> pages.
    /// <c>RootCommentID</c> joins a state to the thread's root in <see cref="ReviewCommentsAsync"/>, or, for a thread
    /// of the viewer's pending review (its first comment's <c>state</c> PENDING: GitHub lists those threads too), to
    /// the root <see cref="PendingReviewAsync"/> maps, in <see cref="HostedPendingReview.IdBase"/>'s band
    /// (<see cref="HostedPendingReview.Id"/>): a reply then goes into that thread.
    /// </summary>
    public async Task<IReadOnlyList<HostedReviewThreadState>> ReviewThreadStatesAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        _ = RepoPath(repo);
        var query = $$"""
            query ReviewThreadStates($owner: String!, $name: String!, $number: Int!, $after: String) {
              repository(owner: $owner, name: $name) {
                pullRequest(number: $number) {
                  reviewThreads(first: 100, after: $after) {
                    nodes {
                      id isResolved isOutdated viewerCanResolve viewerCanUnresolve
                      comments(first: 1) { nodes { {{CommentIDField}} state } }
                    }
                    pageInfo { hasNextPage endCursor }
                  }
                }
              }
            }
            """;
        var states = new List<HostedReviewThreadState>();
        string? after = null;
        var pages = 0;
        do
        {
            var answer = await GraphQLAsync<ThreadStatesJson.Answer>(
                query, new ThreadStatesJson.Variables(repo.Owner, repo.Name, number, after), cancellationToken)
                .ConfigureAwait(false);
            if (answer.Repository?.PullRequest?.ReviewThreads is not { } threads)
                throw HostingError.NotFound();
            foreach (var thread in threads.Nodes)
            {
                // A thread's first comment: its database id, and whether it is still pending (a missing state:
                // published).
                var root = thread.Comments.Nodes.Count > 0 ? thread.Comments.Nodes[0] : (JsonElement?)null;
                var rootID = root is { } node ? DatabaseId(node) : null;
                var isPending = root is { } first && Lenient<string>(Property(first, "state")) == "PENDING";
                states.Add(new HostedReviewThreadState(
                    thread.Id, thread.IsResolved, thread.IsOutdated, thread.ViewerCanResolve, thread.ViewerCanUnresolve,
                    rootID is { } id ? (isPending ? HostedPendingReview.Id(id) : id) : null));
            }

            pages++;
            after = threads.PageInfo.HasNextPage ? threads.PageInfo.EndCursor : null;
        }
        while (after is not null && pages < MaxPages);
        return states;
    }

    /// <summary>An unknown field fails the whole query: github.com may drop the deprecated <c>databaseId</c> and older
    /// Enterprise servers may not know <c>fullDatabaseId</c>, so each host is asked only for the one it
    /// serves.</summary>
    private string CommentIDField => Host == "github.com" ? "fullDatabaseId" : "databaseId";

    /// <summary>
    /// The Swift <c>DatabaseID</c> of a GraphQL node: GitHub deprecated <c>databaseId</c> for <c>fullDatabaseId</c>,
    /// a BigInt it sends as a string or a number: the full one wins, else the old one. A value that does not read only
    /// leaves the id null (also for a node that is not an object), so the thread or comment misses its GraphQL state
    /// instead of the whole load failing.
    /// </summary>
    private static long? DatabaseId(JsonElement node)
    {
        var full = Property(node, "fullDatabaseId");
        return (Lenient<string>(full) is { } text
                && long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : (long?)null)
            ?? Lenient<long?>(full) ?? Lenient<long?>(Property(node, "databaseId"));
    }

    /// <summary>The value of <paramref name="name"/> in <paramref name="node"/>; null when the node is not an object
    /// or has no such key.</summary>
    private static JsonElement? Property(JsonElement node, string name) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var value) ? value : null;

    /// <summary>
    /// Every page of a REST list of comments, each with GitHub's <c>reactions</c> rollup (<c>url</c>,
    /// <c>total_count</c> and a count per <c>content</c>) mapped into its reactions: the kinds with a count, in
    /// <see cref="ReactionKinds"/> order. A missing or other-shaped rollup leaves none. (The Swift
    /// <c>WithReactions</c>: the comment itself must decode, the rollup is lenient.)
    /// </summary>
    private Task<IReadOnlyList<T>> ListWithReactionsAsync<T>(
        Uri first, Func<T, IReadOnlyList<HostedReaction>, T> withReactions, CancellationToken cancellationToken)
        where T : class =>
        PaginatedAsync<IReadOnlyList<JsonElement>, T>(
            first, page => page.Select(element => WithReactions(element, withReactions)), cancellationToken);

    private static T WithReactions<T>(JsonElement element, Func<T, IReadOnlyList<HostedReaction>, T> withReactions)
        where T : class
    {
        T? comment;
        try
        {
            comment = element.Deserialize<T>(HostingHttp.JsonOptions);
        }
        catch (Exception error) when (error is JsonException or NotSupportedException)
        {
            comment = null;
        }

        if (comment is null)
        {
            throw HostingError.InvalidResponse(
                $"unexpected JSON for Array<WithReactions<{HostingHttp.SwiftTypeName(typeof(T))}>>");
        }

        if (Property(element, "reactions") is not { ValueKind: JsonValueKind.Object } rollup)
            return comment;
        var reactions = ReactionContents
            .Select(content => (content.RestName, Count: Lenient<int?>(Property(rollup, content.RestName))))
            .Where(pair => pair.Count > 0)
            .Select(pair => new HostedReaction(pair.RestName, pair.Count!.Value))
            .ToList();
        return withReactions(comment, reactions);
    }

    /// <summary>
    /// <paramref name="comments"/> with the token's user's rights, own reactions and hidden state
    /// (<c>Minimizable</c>), which REST lacks (<see cref="ViewerStatesAsync"/>). Without a token there is no viewer, so
    /// nothing is asked.
    /// </summary>
    private async Task<IReadOnlyList<HostedComment>> WithViewerStatesAsync(
        IReadOnlyList<HostedComment> comments, CancellationToken cancellationToken)
    {
        var ids = comments.Select(comment => comment.HostKey).OfType<string>().ToList();
        if (_token is null || ids.Count == 0)
            return comments;
        var states = await ViewerStatesAsync(ids, cancellationToken).ConfigureAwait(false);
        return
        [
            .. comments.Select(comment => !states.TryGetValue(StateKey("IssueComment", comment.Id), out var state)
                ? comment
                : comment with
                {
                    ViewerCanEdit = state.CanEdit,
                    ViewerCanDelete = state.CanDelete,
                    IsMinimized = state.IsMinimized,
                    MinimizedReason = state.MinimizedReason,
                    ViewerCanMinimize = state.CanMinimize,
                    ViewerCanUnminimize = state.CanUnminimize,
                    Reactions = Reacted(comment.Reactions, state.Reacted),
                }),
        ];
    }

    /// <summary>As the <see cref="HostedComment"/> overload, for review comments
    /// (<c>PullRequestReviewComment</c> nodes).</summary>
    private async Task<IReadOnlyList<HostedReviewComment>> WithViewerStatesAsync(
        IReadOnlyList<HostedReviewComment> comments, CancellationToken cancellationToken)
    {
        var ids = comments.Select(comment => comment.HostKey).OfType<string>().ToList();
        if (_token is null || ids.Count == 0)
            return comments;
        var states = await ViewerStatesAsync(ids, cancellationToken).ConfigureAwait(false);
        return
        [
            .. comments.Select(comment =>
                !states.TryGetValue(StateKey("PullRequestReviewComment", comment.Id), out var state)
                    ? comment
                    : comment with
                    {
                        ViewerCanEdit = state.CanEdit,
                        ViewerCanDelete = state.CanDelete,
                        IsMinimized = state.IsMinimized,
                        MinimizedReason = state.MinimizedReason,
                        ViewerCanMinimize = state.CanMinimize,
                        ViewerCanUnminimize = state.CanUnminimize,
                        Reactions = Reacted(comment.Reactions, state.Reacted),
                    }),
        ];
    }

    private static string StateKey(string typename, long id) =>
        string.Create(CultureInfo.InvariantCulture, $"{typename} {id}");

    private static IReadOnlyList<HostedReaction> Reacted(IReadOnlyList<HostedReaction> reactions, IReadOnlySet<string> kinds) =>
        [.. reactions.Select(reaction => kinds.Contains(reaction.Kind) ? reaction with { ViewerReacted = true } : reaction)];

    /// <summary>
    /// One GraphQL <c>nodes(ids:)</c> query per 100 node ids, without connections (1 point each): each found comment
    /// node's rights, the REST names of the viewer's own reactions and its hidden state, keyed by
    /// <c>"&lt;__typename&gt; &lt;database id&gt;"</c>. A node joins its comment on (<c>__typename</c>, database id), not
    /// on the node id string, which GitHub may return in another format than REST's <c>node_id</c>; the issue-comment
    /// and review-comment ids are separate spaces. A comment gone since the REST read (a <c>NOT_FOUND</c> node), or
    /// every comment of a query that fails, keeps no rights and no viewer reactions, and the page still loads.
    /// </summary>
    private async Task<Dictionary<string, ViewerStatesJson.State>> ViewerStatesAsync(
        IReadOnlyList<string> ids, CancellationToken cancellationToken)
    {
        var fields = $"{CommentIDField} viewerCanUpdate viewerCanDelete reactionGroups {{ content viewerHasReacted }} "
            + "isMinimized minimizedReason viewerCanMinimize viewerCanUnminimize";
        var query = $$"""
            query CommentViewerStates($ids: [ID!]!) {
              nodes(ids: $ids) {
                __typename
                ... on IssueComment { {{fields}} }
                ... on PullRequestReviewComment { {{fields}} }
              }
            }
            """;
        var restByGraphQL = ReactionContents.ToDictionary(
            content => content.GraphQLName, content => content.RestName, StringComparer.Ordinal);
        var states = new Dictionary<string, ViewerStatesJson.State>(StringComparer.Ordinal);
        for (var start = 0; start < ids.Count; start += 100)
        {
            ViewerStatesJson.Answer answer;
            try
            {
                answer = await GraphQLAsync<ViewerStatesJson.Answer>(
                    query, new ViewerStatesJson.Variables([.. ids.Skip(start).Take(100)]), cancellationToken,
                    allowingNotFound: true).ConfigureAwait(false);
            }
            catch (HostingError)
            {
                continue;
            }

            // A node that is neither null nor an object fails the Swift `[Node?]` decode: the whole chunk is skipped.
            if (answer.Nodes.Any(node => node.ValueKind is not (JsonValueKind.Null or JsonValueKind.Object)))
                continue;
            foreach (var node in answer.Nodes)
            {
                if (Lenient<string>(Property(node, "__typename")) is not { } typename || DatabaseId(node) is not { } id)
                    continue;
                var reacted = (Lenient<IReadOnlyList<ViewerStatesJson.Group>>(Property(node, "reactionGroups")) ?? [])
                    .Where(group => group.ViewerHasReacted)
                    .Select(group => restByGraphQL.GetValueOrDefault(group.Content))
                    .OfType<string>()
                    .ToHashSet(StringComparer.Ordinal);
                states[StateKey(typename, id)] = new ViewerStatesJson.State(
                    Lenient<bool?>(Property(node, "viewerCanUpdate")) ?? false,
                    Lenient<bool?>(Property(node, "viewerCanDelete")) ?? false,
                    reacted,
                    Lenient<bool?>(Property(node, "isMinimized")) ?? false,
                    Lenient<string>(Property(node, "minimizedReason")),
                    Lenient<bool?>(Property(node, "viewerCanMinimize")) ?? false,
                    Lenient<bool?>(Property(node, "viewerCanUnminimize")) ?? false);
            }
        }

        return states;
    }

    /// <summary>Replies to the review thread whose root comment is <c>thread.RootCommentID</c> on pull request
    /// <paramref name="number"/>. Always the root's id: GitHub refuses a reply to a reply. Only the root's id is needed,
    /// so a reply works without the thread's GraphQL state.</summary>
    public async Task<HostedReviewComment> ReplyAsync(
        HostedThreadRef thread, int number, HostedRepository repo, string body,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(thread);
        ArgumentNullException.ThrowIfNull(body);
        var url = Url([.. RepoPath(repo), "pulls", Text(number), "comments", Text(thread.RootCommentID), "replies"]);
        return await SendAsync<HostedReviewComment>(
            HttpMethod.Post, url, new Dictionary<string, string> { ["body"] = body }, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Resolves (<paramref name="resolved"/> true) or unresolves the review thread whose GraphQL node id is
    /// <c>state.Id</c>, which only GraphQL can, and returns the thread's <c>isResolved</c> as GitHub answers
    /// it.</summary>
    public async Task<bool> SetReviewThreadAsync(
        HostedReviewThreadState state, bool resolved, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        var query = resolved
            ? """
                mutation ResolveReviewThread($threadId: ID!) {
                  resolveReviewThread(input: {threadId: $threadId}) { thread { isResolved } }
                }
                """
            : """
                mutation UnresolveReviewThread($threadId: ID!) {
                  unresolveReviewThread(input: {threadId: $threadId}) { thread { isResolved } }
                }
                """;
        var answer = await GraphQLAsync<ReviewThreadJson.Answer>(
            query, new ReviewThreadJson.Variables(state.Id), cancellationToken).ConfigureAwait(false);
        var payload = resolved ? answer.ResolveReviewThread : answer.UnresolveReviewThread;
        return payload?.Thread?.IsResolved ?? throw HostingError.InvalidResponse("no review thread in the answer");
    }

    public async Task<HostedReview> ReviewAsync(
        int number, HostedRepository repo, HostedReviewEvent reviewEvent, string? body,
        CancellationToken cancellationToken = default)
    {
        var url = Url([.. RepoPath(repo), "pulls", Text(number), "reviews"]);
        return await SendAsync<HostedReview>(
            HttpMethod.Post, url, new ReviewJson.Body(reviewEvent.RawValue, body), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary><c>PATCH</c> the comment's REST path (<c>issues/comments/&lt;id&gt;</c>, a pull request's conversation
    /// comments included, or <c>pulls/comments/&lt;id&gt;</c>): only the body changes.</summary>
    public async Task EditCommentAsync(
        HostedCommentRef comment, HostedItem item, HostedRepository repo, string body,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(body);
        await SendAsync<IdJson.Result>(
            HttpMethod.Patch, Url(CommentPath(comment, repo)), new Dictionary<string, string> { ["body"] = body },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary><c>DELETE</c> the comment's REST path, answered 204 without a body.</summary>
    public async Task DeleteCommentAsync(
        HostedCommentRef comment, HostedItem item, HostedRepository repo,
        CancellationToken cancellationToken = default) =>
        await PerformAsync(HttpMethod.Delete, Url(CommentPath(comment, repo)), null, cancellationToken)
            .ConfigureAwait(false);

    /// <summary>GraphQL <c>addReaction</c> on the comment's node id: REST would need the reaction's own id to remove it
    /// again.</summary>
    public Task AddReactionAsync(
        string kind, HostedCommentRef comment, HostedItem item, HostedRepository repo,
        CancellationToken cancellationToken = default) =>
        SetReactionAsync(kind, comment, repo, added: true, cancellationToken);

    /// <summary>GraphQL <c>removeReaction</c> on the comment's node id, so no reaction id is needed.</summary>
    public Task RemoveReactionAsync(
        string kind, HostedCommentRef comment, HostedItem item, HostedRepository repo,
        CancellationToken cancellationToken = default) =>
        SetReactionAsync(kind, comment, repo, added: false, cancellationToken);

    /// <summary>GraphQL <c>minimizeComment</c> on the comment's node id with <paramref name="reason"/> as its
    /// classifier; a reason this host lacks (<see cref="HideReasons"/>) or a comment without a node id is refused
    /// unsent.</summary>
    public async Task HideCommentAsync(
        HostedCommentRef comment, HostedItem item, HostedRepository repo, string reason,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reason);
        _ = RepoPath(repo);
        if (!HideReasons.Contains(reason))
            throw HostingError.ValidationFailed($"not a reason {Host} hides a comment for: {reason}");
        var subjectId = NodeID(comment);
        const string query = """
            mutation MinimizeComment($subjectId: ID!, $classifier: ReportedContentClassifiers!) {
              minimizeComment(input: {subjectId: $subjectId, classifier: $classifier}) {
                minimizedComment { isMinimized }
              }
            }
            """;
        await GraphQLAsync<HideJson.Answer>(query, new HideJson.Variables(subjectId, reason), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>GraphQL <c>unminimizeComment</c> on the comment's node id; a comment without one is refused
    /// unsent.</summary>
    public async Task UnhideCommentAsync(
        HostedCommentRef comment, HostedItem item, HostedRepository repo,
        CancellationToken cancellationToken = default)
    {
        _ = RepoPath(repo);
        var subjectId = NodeID(comment);
        const string query = """
            mutation UnminimizeComment($subjectId: ID!) {
              unminimizeComment(input: {subjectId: $subjectId}) { unminimizedComment { isMinimized } }
            }
            """;
        await GraphQLAsync<UnhideJson.Answer>(query, new UnhideJson.Variables(subjectId), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary><c>POST /pulls/&lt;n&gt;/comments</c> on <c>line</c> and <c>side</c> (<c>RIGHT</c> for an added or
    /// context line, <c>LEFT</c> for a removed one), and <c>start_line</c>/<c>start_side</c> for a range, on the head the
    /// patch was loaded at; never the deprecated <c>position</c>. A renamed file's comment goes on its new path, LEFT
    /// side included (not stated by GitHub).</summary>
    public async Task<HostedReviewComment> CreateInlineCommentAsync(
        HostedInlinePosition position, int number, HostedRepository repo, string body,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(position);
        ArgumentNullException.ThrowIfNull(body);
        var lines = Lines(position);
        var comment = await SendAsync<HostedReviewComment>(
            HttpMethod.Post, Url([.. RepoPath(repo), "pulls", Text(number), "comments"]),
            new InlineJson.Body(
                body, position.HeadSHA, position.Path, lines.Line, lines.Side, lines.StartLine, lines.StartSide),
            cancellationToken).ConfigureAwait(false);
        // The token's user wrote it: theirs to edit and delete (the REST answer does not say).
        return comment with { ViewerCanEdit = true, ViewerCanDelete = true };
    }

    /// <summary>A position's line and side (<c>RIGHT</c> for an added or context line, <c>LEFT</c> for a removed one)
    /// and a range's first line and side, as REST and GraphQL take them; a position without a line on its side is
    /// refused.</summary>
    private static (int Line, string Side, int? StartLine, string? StartSide) Lines(HostedInlinePosition position)
    {
        var (line, side) = position.LineKind == HostedLineKind.Removed
            ? (position.OldLine, "LEFT")
            : (position.NewLine, "RIGHT");
        if (line is not { } value)
            throw HostingError.ValidationFailed($"no line on the {side} side");
        (int Line, string Side)? start =
            position.StartNewLine is { } newLine ? (newLine, "RIGHT")
            : position.StartOldLine is { } oldLine ? (oldLine, "LEFT")
            : null;
        return (value, side, start?.Line, start?.Side);
    }

    // Pending review

    /// <summary>While the viewer has a pending review, GitHub holds immediate comments back: they go through
    /// it.</summary>
    public bool RoutesThroughPendingReview => true;

    /// <summary>
    /// The viewer's pending review from GraphQL, <c>pullRequest.reviews(states: [PENDING], first: 1)</c> (a pending
    /// review is visible to its author only, so it is the viewer's), and its first 100 comments, each mapped as a
    /// review comment: <c>IsPending</c>, its id in <see cref="HostedPendingReview.IdBase"/>'s band, in no review (so
    /// its thread shows at its time), a reply's root by <c>replyTo</c>, the viewer's rights as GitHub gives them
    /// (<c>viewerCanUpdate</c>, <c>viewerCanDelete</c>, <c>viewerCanReact</c>; none when left out) and its reactions
    /// (<c>reactionGroups</c>, the viewer's marked: a pending comment never goes through the viewer states). GraphQL
    /// comments have no side: the diff hunk ends at the commented line, and a removed one (<c>-</c>) is on the old
    /// side. With the pull request's node id, which a new review is made on. Empty when there is none.
    /// </summary>
    public async Task<HostedPendingReview> PendingReviewAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        _ = RepoPath(repo);
        var query = $$"""
            query ReadPendingReview($owner: String!, $name: String!, $number: Int!) {
              repository(owner: $owner, name: $name) {
                pullRequest(number: $number) {
                  id
                  reviews(states: [PENDING], first: 1) {
                    nodes {
                      id {{CommentIDField}}
                      comments(first: 100) {
                        nodes {
                          id {{CommentIDField}} body bodyHTML path diffHunk line originalLine startLine
                          originalStartLine createdAt viewerCanUpdate viewerCanDelete viewerCanReact
                          reactionGroups { content viewerHasReacted reactors { totalCount } }
                          author { login avatarUrl ... on User { databaseId } }
                          replyTo { {{CommentIDField}} }
                        }
                      }
                    }
                  }
                }
              }
            }
            """;
        var answer = await GraphQLAsync<PendingJson.Answer>(
            query, new ItemVariables(repo.Owner, repo.Name, number), cancellationToken).ConfigureAwait(false);
        if (answer.Repository?.PullRequest is not { } pull)
            throw HostingError.NotFound();
        if ((pull.Reviews?.Nodes ?? []).OfType<PendingJson.Review>().FirstOrDefault() is not { } review)
            return new HostedPendingReview { PullRequestKey = pull.Id };

        var nodes = PendingComments(review.Comments) ?? [];
        var pendingIDs = nodes.Select(node => DatabaseId(node)).OfType<long>().ToHashSet();
        var comments = new List<HostedReviewComment>();
        foreach (var node in nodes)
        {
            if (DatabaseId(node) is not { } id)
                continue;
            var diffHunk = Lenient<string>(Property(node, "diffHunk"));
            var removed = diffHunk is not null && SwiftLines(diffHunk) is { Count: > 0 } hunk && hunk[^1].StartsWith('-');
            var line = Lenient<int?>(Property(node, "line"));
            var startLine = Lenient<int?>(Property(node, "startLine"));
            var replyTo = Property(node, "replyTo") is { ValueKind: JsonValueKind.Object } reply ? DatabaseId(reply) : null;
            var author = Lenient<PendingJson.Author>(Property(node, "author"));
            comments.Add(new HostedReviewComment
            {
                Id = HostedPendingReview.Id(id),
                InReplyToID = replyTo is { } root ? (pendingIDs.Contains(root) ? HostedPendingReview.Id(root) : root) : null,
                Path = Lenient<string>(Property(node, "path")) ?? "",
                Line = line,
                OriginalLine = Lenient<int?>(Property(node, "originalLine")) ?? line,
                StartLine = startLine,
                OriginalStartLine = Lenient<int?>(Property(node, "originalStartLine")) ?? startLine,
                Side = removed ? "LEFT" : "RIGHT",
                DiffHunk = diffHunk,
                Body = Lenient<string>(Property(node, "body")),
                BodyHTML = Lenient<string>(Property(node, "bodyHTML")),
                User = author is null ? null : new HostedUser(author.DatabaseId ?? 0, author.Login, author.AvatarUrl),
                CreatedAt = Lenient<DateTimeOffset?>(Property(node, "createdAt")),
                HostKey = node.GetProperty("id").GetString(),
                IsPending = true,
                ViewerCanEdit = Lenient<bool?>(Property(node, "viewerCanUpdate")) ?? false,
                ViewerCanDelete = Lenient<bool?>(Property(node, "viewerCanDelete")) ?? false,
                ViewerCanReact = Lenient<bool?>(Property(node, "viewerCanReact")) ?? false,
                Reactions = Reactions(Lenient<IReadOnlyList<ItemNodeJson.Group>>(Property(node, "reactionGroups")) ?? []),
            });
        }

        return new HostedPendingReview
        {
            HostKey = review.Id,
            ReviewID = DatabaseId(review.Node),
            PullRequestKey = pull.Id,
            Comments = comments,
        };
    }

    /// <summary>The Swift <c>try? Nodes&lt;Comment&gt;</c> of a pending review: its comment nodes, nulls left out;
    /// null when <c>nodes</c> is not a list or one of them is neither null nor an object with a string
    /// <c>id</c>.</summary>
    private static List<JsonElement>? PendingComments(JsonElement? comments)
    {
        if (comments is not { } value || Property(value, "nodes") is not { ValueKind: JsonValueKind.Array } nodes)
            return null;
        var result = new List<JsonElement>();
        foreach (var node in nodes.EnumerateArray())
        {
            if (node.ValueKind == JsonValueKind.Null)
                continue;
            if (Property(node, "id") is not { ValueKind: JsonValueKind.String })
                return null;
            result.Add(node);
        }

        return result;
    }

    /// <summary>Swift's <c>split(separator: "\n")</c>: the pieces between <c>\n</c> characters, empty ones left out
    /// (a <c>\r\n</c> is one character there, so not a separator).</summary>
    private static List<string> SwiftLines(string text)
    {
        var lines = new List<string>();
        var start = 0;
        var index = 0;
        while (index < text.Length)
        {
            var length = StringInfo.GetNextTextElementLength(text, index);
            if (length == 1 && text[index] == '\n')
            {
                if (index > start)
                    lines.Add(text[start..index]);
                start = index + 1;
            }

            index += length;
        }

        if (index > start)
            lines.Add(text[start..]);
        return lines;
    }

    /// <summary>
    /// Into <paramref name="review"/> where it exists: <c>addPullRequestReviewThread</c> on a line (and a range's first
    /// line) or <c>addPullRequestReviewThreadReply</c> to the thread whose node id is <c>thread.HostKey</c> (the thread
    /// state's id; a reply without one is refused unsent). Without one, a new pending review on the pull request's
    /// node id: one <c>addPullRequestReview</c> with the line's thread (no <c>event</c>, so it stays pending; never the
    /// deprecated <c>comments</c>), or one without, then the reply into it.
    /// </summary>
    public async Task AddPendingCommentAsync(
        HostedPendingTarget target, HostedPendingReview review, int number, HostedRepository repo, string body,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(review);
        ArgumentNullException.ThrowIfNull(body);
        PendingJson.Thread NewThread(HostedInlinePosition position)
        {
            var lines = Lines(position);
            return new PendingJson.Thread(position.Path, lines.Line, lines.Side, lines.StartLine, lines.StartSide, body);
        }

        if (target is HostedPendingTarget.Reply { Thread.HostKey: null or "" })
            throw HostingError.ValidationFailed("an unknown GitHub thread: reload the pull request");
        var reviewKey = review.HostKey;
        if (reviewKey is null)
        {
            var pullRequestKey = review.PullRequestKey
                ?? await PullRequestNodeIDAsync(number, repo, cancellationToken).ConfigureAwait(false);
            var start = target is HostedPendingTarget.Line first
                ? new PendingJson.Start(pullRequestKey, first.Position.HeadSHA, [NewThread(first.Position)])
                : new PendingJson.Start(pullRequestKey);
            var key = await ReviewMutationAsync(
                "mutation StartPendingReview($input: AddPullRequestReviewInput!) { "
                    + "addPullRequestReview(input: $input) { pullRequestReview { id } } }",
                "addPullRequestReview", start, cancellationToken).ConfigureAwait(false);
            if (target is HostedPendingTarget.Line)
                return;
            reviewKey = key;
        }

        switch (target)
        {
            case HostedPendingTarget.Line { Position: var position }:
            {
                var line = NewThread(position);
                var input = new PendingJson.ThreadInput(
                    reviewKey, line.Path, line.Line, line.Side, line.StartLine, line.StartSide, body);
                var answer = await GraphQLAsync<PendingJson.ThreadAnswer>(
                    "mutation AddPendingThread($input: AddPullRequestReviewThreadInput!) { "
                        + "addPullRequestReviewThread(input: $input) { thread { id } } }",
                    Input(input), cancellationToken).ConfigureAwait(false);
                if (answer.AddPullRequestReviewThread?.Thread is null)
                    throw HostingError.InvalidResponse("no review thread in the answer");
                break;
            }

            case HostedPendingTarget.Reply { Thread: var thread }:
            {
                var input = new PendingJson.ReplyInput(reviewKey, thread.HostKey ?? "", body);
                var answer = await GraphQLAsync<PendingJson.ReplyAnswer>(
                    "mutation AddPendingReply($input: AddPullRequestReviewThreadReplyInput!) { "
                        + "addPullRequestReviewThreadReply(input: $input) { comment { id } } }",
                    Input(input), cancellationToken).ConfigureAwait(false);
                if (answer.AddPullRequestReviewThreadReply?.Comment is null)
                    throw HostingError.InvalidResponse("no reply in the answer");
                break;
            }
        }
    }

    /// <summary><c>submitPullRequestReview</c> of <paramref name="review"/> with <paramref name="reviewEvent"/>
    /// (COMMENT, APPROVE, REQUEST_CHANGES) and the summary <paramref name="body"/> (left out when empty); a review
    /// without its node id is refused unsent.</summary>
    public async Task SubmitPendingReviewAsync(
        HostedPendingReview review, int number, HostedRepository repo, HostedReviewEvent reviewEvent, string? body,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(review);
        if (review.HostKey is not { } key)
            throw HostingError.ValidationFailed("no pending review to submit: reload the pull request");
        await ReviewMutationAsync(
            "mutation SubmitPendingReview($input: SubmitPullRequestReviewInput!) { "
                + "submitPullRequestReview(input: $input) { pullRequestReview { id } } }",
            "submitPullRequestReview",
            new PendingJson.SubmitInput(key, reviewEvent.RawValue, string.IsNullOrEmpty(body) ? null : body),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary><c>deletePullRequestReview</c> of <paramref name="review"/>, its comments with it; a review without its
    /// node id is refused unsent.</summary>
    public async Task DiscardPendingReviewAsync(
        HostedPendingReview review, int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(review);
        if (review.HostKey is not { } key)
            throw HostingError.ValidationFailed("no pending review to discard: reload the pull request");
        await ReviewMutationAsync(
            "mutation DiscardPendingReview($input: DeletePullRequestReviewInput!) { "
                + "deletePullRequestReview(input: $input) { pullRequestReview { id } } }",
            "deletePullRequestReview", new Dictionary<string, string> { ["pullRequestReviewId"] = key },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>GraphQL <c>updatePullRequestReviewComment</c> on the pending comment's node id (<c>HostKey</c>) with
    /// the new <paramref name="body"/>: a pending comment has no REST id. One without a node id, or whose id is not a
    /// pending one, is refused unsent.</summary>
    public async Task EditPendingCommentAsync(
        HostedCommentRef comment, int number, HostedRepository repo, string body,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(body);
        _ = RepoPath(repo);
        var key = PendingNodeID(comment);
        var answer = await GraphQLAsync<PendingJson.EditAnswer>(
            "mutation EditPendingComment($input: UpdatePullRequestReviewCommentInput!) { "
                + "updatePullRequestReviewComment(input: $input) { pullRequestReviewComment { id } } }",
            Input(new PendingJson.EditInput(key, body)), cancellationToken).ConfigureAwait(false);
        if (answer.UpdatePullRequestReviewComment?.PullRequestReviewComment is null)
            throw HostingError.InvalidResponse("no review comment in the answer");
    }

    /// <summary>GraphQL <c>deletePullRequestReviewComment</c> on the pending comment's node id (<c>HostKey</c>); the
    /// review stays, with its other comments. Refused unsent as <see cref="EditPendingCommentAsync"/>.</summary>
    public async Task DeletePendingCommentAsync(
        HostedCommentRef comment, int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        _ = RepoPath(repo);
        var key = PendingNodeID(comment);
        var answer = await GraphQLAsync<PendingJson.DeleteAnswer>(
            "mutation DeletePendingComment($input: DeletePullRequestReviewCommentInput!) { "
                + "deletePullRequestReviewComment(input: $input) { clientMutationId } }",
            Input(new Dictionary<string, string> { ["id"] = key }), cancellationToken).ConfigureAwait(false);
        if (answer.DeletePullRequestReviewComment is null)
            throw HostingError.InvalidResponse("no deleted comment in the answer");
    }

    /// <summary>A pending comment's node id: refused for an id outside <see cref="HostedPendingReview.IdBase"/>'s band
    /// (a published comment's writes are REST) or without its node id.</summary>
    private static string PendingNodeID(HostedCommentRef comment)
    {
        ArgumentNullException.ThrowIfNull(comment);
        if (comment.Kind != HostedCommentKind.Review || !HostedPendingReview.IsPending(comment.Id))
            throw HostingError.ValidationFailed("not a pending comment: reload the pull request");
        return NodeID(comment);
    }

    /// <summary>The variables of a mutation whose only one is <c>input</c>.</summary>
    private static Dictionary<string, object> Input(object input) => new() { ["input"] = input };

    /// <summary>Runs a review mutation whose payload <paramref name="field"/> holds <c>pullRequestReview { id }</c>,
    /// with <paramref name="input"/> as its only variable, and returns that id; a payload without one is an invalid
    /// answer.</summary>
    private async Task<string> ReviewMutationAsync(
        string query, string field, object input, CancellationToken cancellationToken)
    {
        var answer = await GraphQLAsync<Dictionary<string, PendingJson.ReviewPayload?>>(
            query, Input(input), cancellationToken).ConfigureAwait(false);
        return answer.GetValueOrDefault(field)?.PullRequestReview?.Id
            ?? throw HostingError.InvalidResponse("no pending review in the answer");
    }

    /// <summary>The pull request's GraphQL node id, which a new review is made on.</summary>
    private async Task<string> PullRequestNodeIDAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken)
    {
        _ = RepoPath(repo);
        var answer = await GraphQLAsync<NodeIDJson.Answer>(
            "query PullRequestNodeID($owner: String!, $name: String!, $number: Int!) { "
                + "repository(owner: $owner, name: $name) { pullRequest(number: $number) { id } } }",
            new ItemVariables(repo.Owner, repo.Name, number), cancellationToken).ConfigureAwait(false);
        return answer.Repository?.PullRequest?.Id ?? throw HostingError.NotFound();
    }

    // Comment requests

    /// <summary>The REST path of a conversation (<c>issues/comments/&lt;id&gt;</c>) or review
    /// (<c>pulls/comments/&lt;id&gt;</c>) comment; a pending comment's id (<see cref="HostedPendingReview.IdBase"/>'s
    /// band, not a REST id) is refused: its writes are <see cref="EditPendingCommentAsync"/> and
    /// <see cref="DeletePendingCommentAsync"/>.</summary>
    private string[] CommentPath(HostedCommentRef comment, HostedRepository repo)
    {
        ArgumentNullException.ThrowIfNull(comment);
        if (HostedPendingReview.IsPending(comment.Id))
            throw HostingError.ValidationFailed("a pending comment has no REST path: reload the pull request");
        return [.. RepoPath(repo), comment.Kind == HostedCommentKind.General ? "issues" : "pulls", "comments", Text(comment.Id)];
    }

    /// <summary>The comment's GraphQL node id (<c>HostKey</c>); a comment without one is refused.</summary>
    private static string NodeID(HostedCommentRef comment)
    {
        ArgumentNullException.ThrowIfNull(comment);
        return comment.HostKey ?? throw HostingError.ValidationFailed("the comment has no node id");
    }

    /// <summary>Adds or removes the token's user's reaction <paramref name="kind"/> (a REST name of
    /// <see cref="ReactionKinds"/>) on the comment's node id; a kind GitHub lacks or a comment without a node id is
    /// refused unsent.</summary>
    private async Task SetReactionAsync(
        string kind, HostedCommentRef comment, HostedRepository repo, bool added, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(kind);
        _ = RepoPath(repo);
        if (ReactionContents.FirstOrDefault(content => content.RestName == kind).GraphQLName is not { } content)
            throw HostingError.ValidationFailed($"not a GitHub reaction: {kind}");
        var subjectId = NodeID(comment);
        var operation = added ? "AddReaction" : "RemoveReaction";
        var name = added ? "addReaction" : "removeReaction";
        var query = $$"""
            mutation {{operation}}($subjectId: ID!, $content: ReactionContent!) {
              {{name}}(input: {subjectId: $subjectId, content: $content}) { reaction { content } }
            }
            """;
        await GraphQLAsync<ReactionJson.Answer>(query, new ReactionJson.Variables(subjectId, content), cancellationToken)
            .ConfigureAwait(false);
    }

    private static string Text(long id) => id.ToString(CultureInfo.InvariantCulture);

    // The Swift methods' local request and answer types, one holder per method so each keeps its Swift name.

    /// <summary>The Swift <c>ItemVariables</c> (and the methods' identical local <c>Variables</c>).</summary>
    private sealed record ItemVariables(
        [property: JsonPropertyName("owner")] string Owner,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("number")] int Number);

    private static class ThreadStatesJson
    {
        internal sealed record Variables(
            [property: JsonPropertyName("owner")] string Owner,
            [property: JsonPropertyName("name")] string Name,
            [property: JsonPropertyName("number")] int Number,
            [property: JsonPropertyName("after")] string? After);

        internal sealed record Answer([property: JsonPropertyName("repository")] Repository? Repository = null);

        internal sealed record Repository([property: JsonPropertyName("pullRequest")] PullRequest? PullRequest = null);

        internal sealed record PullRequest([property: JsonPropertyName("reviewThreads")] Threads ReviewThreads);

        internal sealed record Threads(
            [property: JsonPropertyName("nodes")] IReadOnlyList<ThreadNode> Nodes,
            [property: JsonPropertyName("pageInfo")] PageInfo PageInfo);

        internal sealed record PageInfo(
            [property: JsonPropertyName("hasNextPage")] bool HasNextPage,
            [property: JsonPropertyName("endCursor")] string? EndCursor = null);

        internal sealed record ThreadNode(
            [property: JsonPropertyName("id")] string Id,
            [property: JsonPropertyName("isResolved")] bool IsResolved,
            [property: JsonPropertyName("isOutdated")] bool IsOutdated,
            [property: JsonPropertyName("viewerCanResolve")] bool ViewerCanResolve,
            [property: JsonPropertyName("viewerCanUnresolve")] bool ViewerCanUnresolve,
            [property: JsonPropertyName("comments")] Comments Comments);

        /// <summary>The thread's first comment as it came: read leniently (the Swift <c>Root</c>).</summary>
        internal sealed record Comments([property: JsonPropertyName("nodes")] IReadOnlyList<JsonElement> Nodes);
    }

    private static class ViewerStatesJson
    {
        internal sealed record Variables([property: JsonPropertyName("ids")] IReadOnlyList<string> Ids);

        /// <summary>The nodes as they came: each read leniently (the Swift <c>Node</c>).</summary>
        internal sealed record Answer([property: JsonPropertyName("nodes")] IReadOnlyList<JsonElement> Nodes);

        internal sealed record Group(
            [property: JsonPropertyName("content")] string Content,
            [property: JsonPropertyName("viewerHasReacted")] bool ViewerHasReacted);

        /// <summary>A comment node's state (the Swift <c>GitHubViewerState</c>): the token's user's rights, the REST
        /// names of their own reactions, and the comment's hidden state (<c>Minimizable</c>).</summary>
        internal sealed record State(
            bool CanEdit, bool CanDelete, IReadOnlySet<string> Reacted, bool IsMinimized, string? MinimizedReason,
            bool CanMinimize, bool CanUnminimize);
    }

    private static class ReviewThreadJson
    {
        internal sealed record Variables([property: JsonPropertyName("threadId")] string ThreadId);

        internal sealed record Answer(
            [property: JsonPropertyName("resolveReviewThread")] Payload? ResolveReviewThread = null,
            [property: JsonPropertyName("unresolveReviewThread")] Payload? UnresolveReviewThread = null);

        internal sealed record Payload([property: JsonPropertyName("thread")] ThreadNode? Thread = null);

        internal sealed record ThreadNode([property: JsonPropertyName("isResolved")] bool IsResolved);
    }

    private static class ReviewJson
    {
        internal sealed record Body(
            [property: JsonPropertyName("event")] string Event,
            [property: JsonPropertyName("body")] string? Text);
    }

    private static class IdJson
    {
        internal sealed record Result([property: JsonPropertyName("id")] long Id);
    }

    private static class HideJson
    {
        internal sealed record Variables(
            [property: JsonPropertyName("subjectId")] string SubjectId,
            [property: JsonPropertyName("classifier")] string Classifier);

        internal sealed record Answer([property: JsonPropertyName("minimizeComment")] Payload? MinimizeComment = null);

        internal sealed record Payload;
    }

    private static class UnhideJson
    {
        internal sealed record Variables([property: JsonPropertyName("subjectId")] string SubjectId);

        internal sealed record Answer(
            [property: JsonPropertyName("unminimizeComment")] Payload? UnminimizeComment = null);

        internal sealed record Payload;
    }

    private static class InlineJson
    {
        internal sealed record Body(
            [property: JsonPropertyName("body")] string Text,
            [property: JsonPropertyName("commit_id")] string CommitID,
            [property: JsonPropertyName("path")] string Path,
            [property: JsonPropertyName("line")] int Line,
            [property: JsonPropertyName("side")] string Side,
            [property: JsonPropertyName("start_line")] int? StartLine,
            [property: JsonPropertyName("start_side")] string? StartSide);
    }

    private static class PendingJson
    {
        internal sealed record Answer([property: JsonPropertyName("repository")] Repository? Repository = null);

        internal sealed record Repository([property: JsonPropertyName("pullRequest")] PullRequest? PullRequest = null);

        internal sealed record PullRequest(
            [property: JsonPropertyName("id")] string Id,
            [property: JsonPropertyName("reviews")] Reviews? Reviews = null);

        internal sealed record Reviews([property: JsonPropertyName("nodes")] IReadOnlyList<Review?> Nodes);

        /// <summary>A pending review: its node id (strict, as on the Mac), and the rest read leniently from the node
        /// itself (<see cref="Node"/>: its database id, <see cref="Comments"/>).</summary>
        [JsonConverter(typeof(ReviewConverter))]
        internal sealed record Review(string Id, JsonElement Node, JsonElement? Comments);

        internal sealed record Author(
            [property: JsonPropertyName("login")] string Login,
            [property: JsonPropertyName("avatarUrl")] string? AvatarUrl = null,
            [property: JsonPropertyName("databaseId")] long? DatabaseId = null);

        internal sealed record Thread(
            [property: JsonPropertyName("path")] string Path,
            [property: JsonPropertyName("line")] int Line,
            [property: JsonPropertyName("side")] string Side,
            [property: JsonPropertyName("startLine")] int? StartLine,
            [property: JsonPropertyName("startSide")] string? StartSide,
            [property: JsonPropertyName("body")] string Body);

        internal sealed record Start(
            [property: JsonPropertyName("pullRequestId")] string PullRequestId,
            [property: JsonPropertyName("commitOID")] string? CommitOID = null,
            [property: JsonPropertyName("threads")] IReadOnlyList<Thread>? Threads = null);

        internal sealed record ThreadInput(
            [property: JsonPropertyName("pullRequestReviewId")] string PullRequestReviewId,
            [property: JsonPropertyName("path")] string Path,
            [property: JsonPropertyName("line")] int Line,
            [property: JsonPropertyName("side")] string Side,
            [property: JsonPropertyName("startLine")] int? StartLine,
            [property: JsonPropertyName("startSide")] string? StartSide,
            [property: JsonPropertyName("body")] string Body);

        internal sealed record ThreadAnswer(
            [property: JsonPropertyName("addPullRequestReviewThread")] ThreadPayload? AddPullRequestReviewThread = null);

        internal sealed record ThreadPayload([property: JsonPropertyName("thread")] Node? Thread = null);

        internal sealed record ReplyInput(
            [property: JsonPropertyName("pullRequestReviewId")] string PullRequestReviewId,
            [property: JsonPropertyName("pullRequestReviewThreadId")] string PullRequestReviewThreadId,
            [property: JsonPropertyName("body")] string Body);

        internal sealed record ReplyAnswer(
            [property: JsonPropertyName("addPullRequestReviewThreadReply")] ReplyPayload? AddPullRequestReviewThreadReply = null);

        internal sealed record ReplyPayload([property: JsonPropertyName("comment")] Node? Comment = null);

        internal sealed record SubmitInput(
            [property: JsonPropertyName("pullRequestReviewId")] string PullRequestReviewId,
            [property: JsonPropertyName("event")] string Event,
            [property: JsonPropertyName("body")] string? Body);

        internal sealed record EditInput(
            [property: JsonPropertyName("pullRequestReviewCommentId")] string PullRequestReviewCommentId,
            [property: JsonPropertyName("body")] string Body);

        internal sealed record EditAnswer(
            [property: JsonPropertyName("updatePullRequestReviewComment")] EditPayload? UpdatePullRequestReviewComment = null);

        internal sealed record EditPayload(
            [property: JsonPropertyName("pullRequestReviewComment")] Node? PullRequestReviewComment = null);

        internal sealed record DeleteAnswer(
            [property: JsonPropertyName("deletePullRequestReviewComment")] Empty? DeletePullRequestReviewComment = null);

        internal sealed record Empty;

        internal sealed record Node([property: JsonPropertyName("id")] string Id);

        /// <summary>The Swift <c>ReviewPayload</c>.</summary>
        internal sealed record ReviewPayload(
            [property: JsonPropertyName("pullRequestReview")] Node? PullRequestReview = null);

        /// <summary>Reads a <see cref="Review"/> as the Swift custom init does: an object with a string <c>id</c>
        /// (else the whole answer fails), the rest kept as it came.</summary>
        internal sealed class ReviewConverter : JsonConverter<Review>
        {
            public override Review Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            {
                var node = JsonElement.ParseValue(ref reader);
                if (Property(node, "id") is not { ValueKind: JsonValueKind.String } id)
                    throw new JsonException("a review without its id");
                return new Review(id.GetString()!, node, Property(node, "comments"));
            }

            public override void Write(Utf8JsonWriter writer, Review value, JsonSerializerOptions options) =>
                throw new NotSupportedException();
        }
    }

    private static class NodeIDJson
    {
        internal sealed record Answer([property: JsonPropertyName("repository")] Repository? Repository = null);

        internal sealed record Repository(
            [property: JsonPropertyName("pullRequest")] PendingJson.Node? PullRequest = null);
    }

    private static class ReactionJson
    {
        internal sealed record Variables(
            [property: JsonPropertyName("subjectId")] string SubjectId,
            [property: JsonPropertyName("content")] string Content);

        internal sealed record Answer(
            [property: JsonPropertyName("addReaction")] Payload? AddReaction = null,
            [property: JsonPropertyName("removeReaction")] Payload? RemoveReaction = null);

        internal sealed record Payload;
    }
}
