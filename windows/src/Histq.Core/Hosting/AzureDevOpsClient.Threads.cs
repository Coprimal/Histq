// AzureDevOpsClient's comment threads: the general and inline comments (combined ids: thread id << 20 | comment id),
// the inline threads' states, new threads, replies, resolving (a thread's status), edits, deletes and likes, new inline
// comments on a line or a range, and the history entries (the system threads).
//
// Ported from AzureDevOpsClient.swift at 76522de; the differences are listed in AzureDevOpsClient.cs.
using System.Text.Json.Serialization;

namespace Histq.Core;

public sealed partial class AzureDevOpsClient
{
    /// <summary>
    /// The comments of the threads on the pull request itself (no <c>threadContext</c>), thread by thread (oldest
    /// first), each root then its replies with their direct <c>ParentID</c>. A root is resolvable where its thread has
    /// a status (resolved for every status but <c>active</c>, <c>pending</c> and <c>unknown</c>); <c>HostKey</c> is the
    /// thread id. The token's user may edit and delete their own comments (Azure sends no rights: the author's GUID is
    /// the profile's, read best-effort), and the likes are each comment's one reaction.
    /// </summary>
    public async Task<IReadOnlyList<HostedComment>> CommentsAsync(
        HostedItem item, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item is not HostedItem.PullRequest)
            throw NoIssues();
        var threads = (await ThreadsAsync(item.Number, repo, cancellationToken).ConfigureAwait(false))
            .Where(thread => !thread.IsInline).ToList();
        var viewer = await ViewerAsync(cancellationToken).ConfigureAwait(false);
        return [.. threads.SelectMany(thread => Comments(thread, viewer))];
    }

    /// <summary>
    /// The comments of every thread on a file (a <c>threadContext</c> with a path), roots and replies, each reply
    /// pointing at its thread's root. A thread with <c>rightFileStart</c> is on the new side (<c>RIGHT</c>), else on the
    /// old (<c>LEFT</c>); its line is the end line, and a multi-line one starts at the start line. No diff hunk: Azure
    /// serves no patch. Edit rights and likes as in <see cref="CommentsAsync"/>.
    /// </summary>
    public async Task<IReadOnlyList<HostedReviewComment>> ReviewCommentsAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        var threads = await InlineThreadsAsync(number, repo, cancellationToken).ConfigureAwait(false);
        var viewer = await ViewerAsync(cancellationToken).ConfigureAwait(false);
        return [.. threads.SelectMany(thread => ReviewComments(thread, viewer))];
    }

    /// <summary>A state for each thread on a file: its id the <see cref="ThreadKey"/> (repository, pull request and
    /// thread), joined to its root comment, resolved as in <see cref="CommentsAsync"/>, with Azure's own
    /// <c>status</c>. Azure does not say whether a thread is outdated, nor whether the token's user may resolve it (both
    /// flags true; Azure refuses the others).</summary>
    public async Task<IReadOnlyList<HostedReviewThreadState>> ReviewThreadStatesAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        var threads = await InlineThreadsAsync(number, repo, cancellationToken).ConfigureAwait(false);
        return [.. threads.Select(thread => new HostedReviewThreadState(
            ThreadKey(repo, number, thread.Id), IsResolved(thread.Status), false, true, true,
            thread.Comments[0].Id, thread.Status))];
    }

    /// <summary>A new active thread on the pull request itself (<c>POST {PR}/threads</c>), its root mapped as
    /// <see cref="CommentsAsync"/> maps one, the token's user's own.</summary>
    public async Task<HostedComment> CommentAsync(
        HostedItem item, HostedRepository repo, string body, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(body);
        if (item is not HostedItem.PullRequest)
            throw NoIssues();
        var raw = await SendAsync<AzureDevOpsThread>(
            HttpMethod.Post, Url([.. PullRequestPath(item.Number, repo), "threads"]),
            new ThreadBodies.Body([new ThreadBodies.Comment(0, body, 1)], 1), cancellationToken).ConfigureAwait(false);
        if (Threads([raw]).FirstOrDefault() is not { } thread || Comments(thread, null).FirstOrDefault() is not { } root)
            throw HostingError.InvalidResponse("a thread without a comment");
        return root with { ViewerCanEdit = true, ViewerCanDelete = true };
    }

    /// <summary><c>POST {PR}/threads/&lt;thread&gt;/comments</c> answering the thread's root: both come from the combined
    /// <c>RootCommentID</c> (<see cref="CommentID"/>). A <c>HostKey</c> (the thread state's id, <see cref="ThreadKey"/>,
    /// or the plain thread id) that names another thread, pull request or repository is refused unsent.</summary>
    public async Task<HostedReviewComment> ReplyAsync(
        HostedThreadRef thread, int number, HostedRepository repo, string body,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(thread);
        ArgumentNullException.ThrowIfNull(repo);
        ArgumentNullException.ThrowIfNull(body);
        if (Split(thread.RootCommentID) is not { } parts
            || (thread.HostKey is { } key && !IsKey(key, parts.Thread, number, repo)))
        {
            throw HostingError.ValidationFailed("an unknown Azure DevOps thread: reload the pull request");
        }

        var threadID = parts.Thread;
        var comment = await PostReplyAsync(body, parts.Comment, threadID, number, repo, cancellationToken)
            .ConfigureAwait(false);
        if (comment.Id is not { } local || CommentID(threadID, local) is not { } id)
            throw HostingError.InvalidResponse("a comment without an id");
        return new HostedReviewComment
        {
            Id = id,
            InReplyToID = thread.RootCommentID,
            Path = "",
            Body = comment.Content,
            BodyHTML = comment.Content is { } content ? MarkdownHtml.Html(content) : null,
            User = comment.Author?.Hosted,
            CreatedAt = GitLabDate.Parse(comment.PublishedDate),
            HostKey = Text(threadID),
            ViewerCanEdit = true,
            ViewerCanDelete = true,
        };
    }

    /// <summary>Whether <paramref name="key"/> names thread <paramref name="threadID"/>: the plain thread id, or a
    /// <see cref="ThreadKey"/> of that thread on pull request <paramref name="number"/> of <paramref name="repo"/> (its
    /// path without case).</summary>
    private static bool IsKey(string key, long threadID, int number, HostedRepository repo)
    {
        if (key == Text(threadID))
            return true;
        if (ThreadTarget(key) is not { } target)
            return false;
        return target.Thread == threadID && target.Number == number
            && target.Repo.Path.Select(name => name.ToLowerInvariant())
                .SequenceEqual(repo.Path.Select(name => name.ToLowerInvariant()), StringComparer.Ordinal);
    }

    /// <summary><c>PATCH {PR}/threads/&lt;thread&gt;</c> with <c>status</c> <c>fixed</c> (resolved) or <c>active</c>, on
    /// the repository, pull request and thread the state's id names (<see cref="ThreadKey"/>): an id that is not one, or
    /// names an invalid repository path, is refused unsent.</summary>
    public Task<bool> SetReviewThreadAsync(
        HostedReviewThreadState state, bool resolved, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (ThreadTarget(state.Id) is not { } target)
        {
            return Task.FromException<bool>(
                HostingError.ValidationFailed("an unknown Azure DevOps thread: reload the pull request"));
        }

        return SetThreadAsync(target.Thread, target.Number, target.Repo, resolved, cancellationToken);
    }

    /// <summary><c>PATCH {PR}/threads/&lt;thread&gt;</c> with <c>status</c> <c>fixed</c> or <c>active</c>; whether the
    /// answer's status reads as resolved.</summary>
    private async Task<bool> SetThreadAsync(
        long thread, int number, HostedRepository repo, bool resolved, CancellationToken cancellationToken)
    {
        var answer = await SendAsync<AzureDevOpsThread>(
            HttpMethod.Patch, Url([.. PullRequestPath(number, repo), "threads", Text(thread)]),
            new StatusBodies.Body(resolved ? "fixed" : "active"), cancellationToken).ConfigureAwait(false);
        return answer.Status is { } status ? IsResolved(status) : resolved;
    }

    /// <summary><c>POST {PR}/threads/&lt;thread&gt;/comments</c> with <c>parentCommentId</c> the comment
    /// answered.</summary>
    private Task<AzureDevOpsComment> PostReplyAsync(
        string body, long parent, long thread, int number, HostedRepository repo, CancellationToken cancellationToken) =>
        SendAsync<AzureDevOpsComment>(
            HttpMethod.Post, Url([.. PullRequestPath(number, repo), "threads", Text(thread), "comments"]),
            new ReplyBodies.Body(body, parent, 1), cancellationToken);

    /// <summary><c>POST {PR}/threads/&lt;thread&gt;/comments</c> with <c>parentCommentId</c> the general comment
    /// answered (any comment of the thread: Azure nests to any depth), both from its combined id. A review comment's ref
    /// is refused unsent (<see cref="ReplyAsync(HostedThreadRef, int, HostedRepository, string, CancellationToken)"/>
    /// answers inline threads).</summary>
    public async Task<HostedComment> ReplyAsync(
        HostedCommentRef comment, HostedItem item, HostedRepository repo, string body,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(body);
        var (number, ids) = Target(comment, item, general: true);
        var reply = await PostReplyAsync(body, ids.Comment, ids.Thread, number, repo, cancellationToken)
            .ConfigureAwait(false);
        if (reply.Id is not { } local || CommentID(ids.Thread, local) is not { } id)
            throw HostingError.InvalidResponse("a comment without an id");
        return new HostedComment
        {
            Id = id,
            User = reply.Author?.Hosted,
            Body = reply.Content,
            BodyHTML = reply.Content is { } content ? MarkdownHtml.Html(content) : null,
            CreatedAt = GitLabDate.Parse(reply.PublishedDate),
            UpdatedAt = GitLabDate.Parse(reply.LastUpdatedDate),
            ParentID = comment.Id,
            HostKey = Text(ids.Thread),
            ViewerCanEdit = true,
            ViewerCanDelete = true,
        };
    }

    /// <summary><c>PATCH {PR}/threads/&lt;thread&gt;</c> with <c>status</c> <c>fixed</c> or <c>active</c>, the thread
    /// from the root's combined id.</summary>
    public async Task<bool> SetGeneralThreadAsync(
        HostedCommentRef root, HostedItem item, HostedRepository repo, bool resolved,
        CancellationToken cancellationToken = default)
    {
        var (number, ids) = Target(root, item, general: true);
        return await SetThreadAsync(ids.Thread, number, repo, resolved, cancellationToken).ConfigureAwait(false);
    }

    /// <summary><c>PATCH {PR}/threads/&lt;thread&gt;/comments/&lt;comment&gt;</c> with the new <c>content</c>, a general
    /// or an inline comment alike.</summary>
    public async Task EditCommentAsync(
        HostedCommentRef comment, HostedItem item, HostedRepository repo, string body,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(body);
        var (number, ids) = Target(comment, item);
        _ = await SendAsync<AzureDevOpsComment>(
            HttpMethod.Patch, Url(CommentPath(ids, number, repo)), new EditBodies.Body(body), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary><c>DELETE {PR}/threads/&lt;thread&gt;/comments/&lt;comment&gt;</c> (Azure marks it deleted). What Azure
    /// does with a comment that has replies is not documented: a refusal with a message (other than 401, 403 and 404)
    /// is <see cref="HostingErrorKind.ValidationFailed"/> with it.</summary>
    public async Task DeleteCommentAsync(
        HostedCommentRef comment, HostedItem item, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        var (number, ids) = Target(comment, item);
        try
        {
            _ = await PerformAsync(HttpMethod.Delete, Url(CommentPath(ids, number, repo)), null, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (HostingError error) when (error.Kind == HostingErrorKind.Http && !string.IsNullOrEmpty(error.Text))
        {
            throw HostingError.ValidationFailed(error.Text);
        }
    }

    /// <summary><c>POST {PR}/threads/&lt;thread&gt;/comments/&lt;comment&gt;/likes</c>: a like, the only kind
    /// (<see cref="ReactionKinds"/>); another is refused unsent.</summary>
    public Task AddReactionAsync(
        string kind, HostedCommentRef comment, HostedItem item, HostedRepository repo,
        CancellationToken cancellationToken = default) =>
        SetLikeAsync(kind, comment, item, repo, true, cancellationToken);

    /// <summary><c>DELETE {PR}/threads/&lt;thread&gt;/comments/&lt;comment&gt;/likes</c>, as
    /// <see cref="AddReactionAsync"/>.</summary>
    public Task RemoveReactionAsync(
        string kind, HostedCommentRef comment, HostedItem item, HostedRepository repo,
        CancellationToken cancellationToken = default) =>
        SetLikeAsync(kind, comment, item, repo, false, cancellationToken);

    private async Task SetLikeAsync(
        string kind, HostedCommentRef comment, HostedItem item, HostedRepository repo, bool added,
        CancellationToken cancellationToken)
    {
        if (kind != Like)
            throw HostingError.ValidationFailed("Azure DevOps has likes only");
        var (number, ids) = Target(comment, item);
        _ = await PerformAsync(
            added ? HttpMethod.Post : HttpMethod.Delete, Url([.. CommentPath(ids, number, repo), "likes"]), null,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// <c>POST {PR}/threads</c>: a new active thread whose <c>threadContext</c> names the file (<c>/&lt;path&gt;</c>) and
    /// its lines on the new side (<c>rightFileStart</c>/<c>rightFileEnd</c>, an added or a context line's new line) or
    /// the old side (<c>leftFileStart</c>/<c>leftFileEnd</c>, a removed line's old line), each at offset 1, from the
    /// start line (the end line for one line) to the end line; its <c>pullRequestThreadContext</c> the file's
    /// <c>changeTrackingId</c> in the last iteration's changes and that iteration compared with the first. Refused
    /// unsent (no write) when the end line is missing on its side, a range's start line is not on that side or comes
    /// after the end, or the last iteration has no change tracking id for the file.
    /// </summary>
    public async Task<HostedReviewComment> CreateInlineCommentAsync(
        HostedInlinePosition position, int number, HostedRepository repo, string body,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(position);
        ArgumentNullException.ThrowIfNull(body);
        var newSide = position.LineKind != HostedLineKind.Removed;
        if ((newSide ? position.NewLine : position.OldLine) is not { } end)
            throw HostingError.ValidationFailed($"no line on the {(newSide ? "new" : "old")} side");
        var ranged = position.StartNewLine is not null || position.StartOldLine is not null;
        if ((ranged ? (newSide ? position.StartNewLine : position.StartOldLine) : end) is not { } start
            || start <= 0 || start > end)
        {
            throw HostingError.ValidationFailed("a range of lines must start on its last line's side");
        }

        var path = PullRequestPath(number, repo);
        var changes = await LastIterationChangesAsync(number, repo, cancellationToken).ConfigureAwait(false);
        if (changes is not { } found
            || found.Entries.FirstOrDefault(entry => EntryPath(entry) == position.Path)?.ChangeTrackingId is not { } tracking)
        {
            throw HostingError.ValidationFailed("Azure DevOps does not list this file in the pull request: reload it");
        }

        var first = new AzureDevOpsFilePosition(start, 1);
        var last = new AzureDevOpsFilePosition(end, 1);
        var context = newSide
            ? new AzureDevOpsThreadContext("/" + position.Path, RightFileStart: first, RightFileEnd: last)
            : new AzureDevOpsThreadContext("/" + position.Path, LeftFileStart: first, LeftFileEnd: last);
        var raw = await SendAsync<AzureDevOpsThread>(
            HttpMethod.Post, Url([.. path, "threads"]),
            new InlineBodies.Body(
                [new ThreadBodies.Comment(0, body, 1)], 1, context,
                new InlineBodies.ChangeContext(tracking, new InlineBodies.Iterations(1, found.Iteration))),
            cancellationToken).ConfigureAwait(false);
        if (Threads([raw]).FirstOrDefault() is not { } thread)
            throw HostingError.InvalidResponse("a thread without a comment");
        if (!thread.IsInline)
            thread = thread with { Context = context };
        if (ReviewComments(thread, null).FirstOrDefault() is not { } root)
            throw HostingError.InvalidResponse("a thread without a comment");
        return root with { ViewerCanEdit = true, ViewerCanDelete = true };
    }

    /// <summary>The thread and comment of a write on <paramref name="comment"/> of pull request <paramref name="item"/>,
    /// from its combined id: an issue, a ref that does not split, one whose <c>HostKey</c> names another thread, or
    /// (<paramref name="general"/>) a review comment's ref is refused unsent.</summary>
    private static (int Number, (long Thread, long Comment) Ids) Target(
        HostedCommentRef comment, HostedItem item, bool general = false)
    {
        ArgumentNullException.ThrowIfNull(comment);
        ArgumentNullException.ThrowIfNull(item);
        if (item is not HostedItem.PullRequest)
            throw NoIssues();
        if (general && comment.Kind != HostedCommentKind.General)
            throw HostingError.ValidationFailed("not a general Azure DevOps comment");
        if (Split(comment.Id) is not { } ids || (comment.HostKey is { } key && key != Text(ids.Thread)))
            throw HostingError.ValidationFailed("an unknown Azure DevOps comment: reload the pull request");
        return (item.Number, ids);
    }

    private static string[] CommentPath((long Thread, long Comment) ids, int number, HostedRepository repo) =>
        [.. PullRequestPath(number, repo), "threads", Text(ids.Thread), "comments", Text(ids.Comment)];

    // History

    /// <summary>The pull request's system threads (<c>GET {PR}/threads</c>, <see cref="IsSystem"/>), then "created the
    /// pull request" by its <c>createdBy</c> at its <c>creationDate</c> (<c>GET {PR}</c>), mapped by
    /// <see cref="Events"/>. Both reads are the detail load's shared ones.</summary>
    public async Task<IReadOnlyList<HostedTimelineEvent>> TimelineEventsAsync(
        HostedItem item, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item is not HostedItem.PullRequest)
            throw NoIssues();
        var pr = SharedPullRequestAsync(item.Number, repo, cancellationToken);
        var threads = RawThreadsAsync(item.Number, repo, cancellationToken);
        try
        {
            var read = await threads.ConfigureAwait(false);
            return Events(read, await pr.ConfigureAwait(false));
        }
        finally
        {
            // As Swift's `async let` at scope exit: the other read is awaited (its failure dropped) before leaving.
            try
            {
                await pr.ConfigureAwait(false);
            }
            catch (Exception error) when (error is HostingError or OperationCanceledException)
            {
            }
        }
    }

    /// <summary>
    /// One entry per system thread that is not deleted, from its first system comment (else its first comment), by
    /// <c>CodeReviewThreadType</c>: <c>VoteUpdate</c> "approved" (10), "approved with suggestions" (5), "is waiting for
    /// the author" (-5), "rejected" (-10), "reset their vote" (0) from <c>CodeReviewVoteResult</c> (else the comment's
    /// last word, "… voted -5"), action <c>approved</c>, <c>changes_requested</c> or <c>unapproved</c>;
    /// <c>ReviewersUpdate</c> "joined as a reviewer" (the one added is the one adding), "added &lt;name&gt; as a
    /// reviewer", "removed &lt;name&gt; from the reviewers", action <c>reviewer</c>; <c>RefUpdate</c> "pushed N commits"
    /// (<c>CodeReviewRefNewCommitsCount</c>) or "updated the pull request", action <c>commit</c>; anything else
    /// (<c>MergeAttempt</c>, a newer type, a system comment without a type) the comment's own words, action the type in
    /// lowercase (<c>mergeattempt</c>, else <c>system</c>), none when it has no words. Then "created the pull request",
    /// action <c>opened</c>. The actor is the identity the properties name (<c>…ByTfId</c> and
    /// <c>…ByDisplayName</c>), else the comment's author unless it is a group (Azure's service accounts write these
    /// comments); a comment's words lose a leading actor name (the page puts it first). Histq's words and the comment's
    /// are escaped in <c>TextHTML</c>. Ids are <c>thread-&lt;id&gt;</c> and <c>created</c>.
    /// </summary>
    internal static IReadOnlyList<HostedTimelineEvent> Events(
        IReadOnlyList<AzureDevOpsThread> threads, AzureDevOpsPullRequest pr)
    {
        var events = new List<HostedTimelineEvent>();
        void Add(string id, HostedUser? actor, string? date, string text, string action) =>
            events.Add(new HostedTimelineEvent(
                id, actor, GitLabDate.Parse(date), text, "<p>" + MarkdownHtml.Escape(text) + "</p>", action));

        foreach (var thread in threads)
        {
            if (thread.IsDeleted == true || !IsSystem(thread) || thread.Id is not { } id)
                continue;
            var comments = (thread.Comments ?? []).Where(comment => comment.IsDeleted != true).ToList();
            if ((comments.FirstOrDefault(comment => comment.CommentType == "system") ?? comments.FirstOrDefault())
                is not { } comment)
            {
                continue;
            }

            var properties = thread.PropertyBag;
            string? Property(string name) => properties.TryGetValue(name, out var value) ? value : null;
            AzureDevOpsIdentity? Person(string prefix)
            {
                var name = (Property(prefix + "DisplayName") ?? Property(prefix + "Displayname")) is { Length: > 0 } displayName
                    ? displayName
                    : null;
                var guid = Property(prefix + "TfId") is { } tfId ? Guid(tfId) : null;
                return name is null && guid is null ? null : new AzureDevOpsIdentity(guid, name);
            }

            var type = Property("CodeReviewThreadType");
            var byPrefix = type switch
            {
                "VoteUpdate" => "CodeReviewVotedBy",
                "ReviewersUpdate" => "CodeReviewReviewersUpdatedBy",
                "RefUpdate" => "CodeReviewRefUpdatedBy",
                _ => null,
            };
            var actor = (byPrefix is null ? null : Person(byPrefix))
                ?? (comment.Author?.IsContainer == true ? null : comment.Author);
            var words = comment.Content ?? "";
            if (actor?.DisplayName is { Length: > 0 } actorName
                && words.StartsWith(actorName + " ", StringComparison.Ordinal))
            {
                words = words[(actorName.Length + 1)..];
            }

            var key = "thread-" + Text(id);
            var date = comment.PublishedDate;
            switch (type)
            {
                case "VoteUpdate":
                    var vote = (Property("CodeReviewVoteResult") is { } result ? SwiftInt(result) : null)
                        ?? (words.Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() is { } word
                            ? SwiftInt(word)
                            : null);
                    (string Text, string Action)? shown = vote switch
                    {
                        10 => ("approved", "approved"),
                        5 => ("approved with suggestions", "approved"),
                        -5 => ("is waiting for the author", "changes_requested"),
                        -10 => ("rejected", "changes_requested"),
                        0 => ("reset their vote", "unapproved"),
                        _ => null,
                    };
                    if (shown is { } entry)
                    {
                        Add(key, actor?.Hosted, date, entry.Text, entry.Action);
                        continue;
                    }

                    break;
                case "ReviewersUpdate":
                    var added = Person("CodeReviewReviewersUpdatedAdded");
                    var removed = Person("CodeReviewReviewersUpdatedRemoved");
                    if (added?.Id is { } addedID && addedID == actor?.Id?.ToLowerInvariant())
                        Add(key, actor?.Hosted, date, "joined as a reviewer", "reviewer");
                    else if (added?.DisplayName is { Length: > 0 } addedName)
                        Add(key, actor?.Hosted, date, $"added {addedName} as a reviewer", "reviewer");
                    else if (removed?.DisplayName is { Length: > 0 } removedName)
                        Add(key, actor?.Hosted, date, $"removed {removedName} from the reviewers", "reviewer");
                    else
                        Add(key, actor?.Hosted, date, words.Length == 0 ? "updated the reviewers" : words, "reviewer");
                    continue;
                case "RefUpdate":
                    var count = Property("CodeReviewRefNewCommitsCount") is { } pushed ? SwiftInt(pushed) ?? 0 : 0;
                    Add(
                        key, actor?.Hosted, date,
                        count > 0 ? $"pushed {Text(count)} {(count == 1 ? "commit" : "commits")}" : "updated the pull request",
                        "commit");
                    continue;
            }

            if (words.Length == 0)
                continue;
            Add(key, actor?.Hosted, date, words, type?.ToLowerInvariant() ?? "system");
        }

        Add("created", pr.CreatedBy?.Hosted, pr.CreationDate, "created the pull request", "opened");
        return events;
    }

    /// <summary>A GUID in lowercase with its dashes, from Azure's <c>…TfId</c> (sent with or without dashes); null when
    /// it is not one.</summary>
    internal static string? Guid(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var hex = text.Replace("-", "", StringComparison.Ordinal).ToLowerInvariant();
        if (hex.Length != 32 || !hex.All(char.IsAsciiHexDigit))
            return null;
        return $"{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..]}";
    }

    // Threads

    /// <summary>A comment of a thread, by its combined id, with the comment it answers directly (null for the
    /// root).</summary>
    internal sealed record ThreadComment(AzureDevOpsComment Comment, long Id, long? ParentID);

    /// <summary>A comment thread: its id, status and context (null for one on the pull request itself), and its
    /// comments, the root first, then its replies oldest first.</summary>
    internal sealed record CommentThread(
        long Id, string? Status, AzureDevOpsThreadContext? Context, IReadOnlyList<ThreadComment> Comments)
    {
        /// <summary>A thread on a file: its context names one.</summary>
        public bool IsInline => FilePath(Context?.FilePath) is not null;
    }

    /// <summary>The threads on a file.</summary>
    private async Task<IReadOnlyList<CommentThread>> InlineThreadsAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken) =>
        [.. (await ThreadsAsync(number, repo, cancellationToken).ConfigureAwait(false)).Where(thread => thread.IsInline)];

    private async Task<IReadOnlyList<CommentThread>> ThreadsAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken) =>
        Threads(await RawThreadsAsync(number, repo, cancellationToken).ConfigureAwait(false));

    /// <summary><c>GET {PR}/threads</c>, system threads included, read once for the reads of one detail load
    /// (<c>ThreadLoads</c>, keyed by the pull request's path), without the caller's cancellation.</summary>
    private async Task<IReadOnlyList<AzureDevOpsThread>> RawThreadsAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken)
    {
        var path = PullRequestPath(number, repo);
        var target = Url([.. path, "threads"]);
        return await _memo.ThreadLoads.SharedAsync(Url(path).AbsolutePath, async () =>
            {
                var threads = await GetAsync<AzureDevOpsList<AzureDevOpsThread>>(target, CancellationToken.None)
                    .ConfigureAwait(false);
                return threads.Value ?? [];
            })
            .WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The comment threads of a pull request, oldest root first. Left out: deleted threads and comments, system threads
    /// (a <c>CodeReviewThreadType</c> property, or any comment of type <c>system</c>: votes, pushes, merges), comments
    /// whose combined id cannot be made, and threads with no comment left. The root is the first comment (by id)
    /// without a parent, else the first one left; a reply whose parent was left out answers the root.
    /// </summary>
    internal static IReadOnlyList<CommentThread> Threads(IReadOnlyList<AzureDevOpsThread> raw)
    {
        var threads = new List<CommentThread>();
        foreach (var thread in raw)
        {
            if (thread.IsDeleted == true || thread.Id is not { } threadID || IsSystem(thread))
                continue;
            var kept = new List<(AzureDevOpsComment Comment, long Local, long Id)>();
            foreach (var comment in thread.Comments ?? [])
            {
                if (comment.IsDeleted != true && comment.Id is { } local && CommentID(threadID, local) is { } combined)
                    kept.Add((comment, local, combined));
            }

            kept = [.. kept.OrderBy(entry => entry.Local)];
            if (kept.Count == 0)
                continue;
            var root = kept.FirstOrDefault(entry => (entry.Comment.ParentCommentId ?? 0) == 0);
            if (root.Comment is null)
                root = kept[0];
            var ids = kept.Select(entry => entry.Local).ToHashSet();
            var replies = kept.Where(entry => entry.Id != root.Id).Select(entry =>
            {
                var parent = entry.Comment.ParentCommentId ?? 0;
                var parentID = parent != root.Local && ids.Contains(parent)
                    ? CommentID(threadID, parent) ?? root.Id
                    : root.Id;
                return new ThreadComment(entry.Comment, entry.Id, parentID);
            });
            threads.Add(new CommentThread(
                threadID, thread.Status, thread.ThreadContext,
                [new ThreadComment(root.Comment, root.Id, null), .. replies.OrderBy(Published).ThenBy(reply => reply.Id)]));
        }

        return [.. threads.OrderBy(thread => Published(thread.Comments[0])).ThenBy(thread => thread.Id)];
    }

    /// <summary>A comment's publication date, the earliest date without one (Swift's <c>.distantPast</c>).</summary>
    private static DateTimeOffset Published(ThreadComment comment) =>
        GitLabDate.Parse(comment.Comment.PublishedDate) ?? DateTimeOffset.MinValue;

    /// <summary>A system thread (votes, reviewers, pushes, merge attempts): a <c>CodeReviewThreadType</c> property, or a
    /// comment of type <c>system</c>. <see cref="Threads"/> leaves them out and <see cref="Events"/> reads only
    /// them.</summary>
    internal static bool IsSystem(AzureDevOpsThread thread) =>
        thread.PropertyBag.ContainsKey("CodeReviewThreadType")
        || (thread.Comments ?? []).Any(comment => comment.CommentType == "system");

    /// <summary>Whether a thread status reads as resolved: every status but <c>active</c>, <c>pending</c> and
    /// <c>unknown</c> (<c>fixed</c>, <c>wontFix</c>, <c>closed</c>, <c>byDesign</c>, as Azure's page folds them); none
    /// is not.</summary>
    internal static bool IsResolved(string? status) => status is not (null or "active" or "pending" or "unknown");

    /// <summary>A general thread's comments: <c>ParentID</c> the direct parent, the root resolvable when the thread has a
    /// status, and the thread id as <c>HostKey</c>; edit rights and likes as <see cref="IsOwn"/> and
    /// <see cref="Likes"/> read them.</summary>
    internal static IReadOnlyList<HostedComment> Comments(CommentThread thread, string? viewer) =>
        [.. thread.Comments.Select(entry =>
        {
            var comment = entry.Comment;
            var isRoot = entry.ParentID is null;
            var own = IsOwn(comment, viewer);
            return new HostedComment
            {
                Id = entry.Id,
                User = comment.Author?.Hosted,
                Body = comment.Content,
                BodyHTML = comment.Content is { } content ? MarkdownHtml.Html(content) : null,
                CreatedAt = GitLabDate.Parse(comment.PublishedDate),
                UpdatedAt = GitLabDate.Parse(comment.LastUpdatedDate),
                ParentID = entry.ParentID,
                Resolvable = isRoot ? thread.Status is not null : null,
                Resolved = isRoot && thread.Status is not null ? IsResolved(thread.Status) : null,
                HostKey = Text(thread.Id),
                ThreadStatus = isRoot ? thread.Status : null,
                ViewerCanEdit = own,
                ViewerCanDelete = own,
                Reactions = Likes(comment, viewer),
            };
        })];

    /// <summary>Whether the token's user (<paramref name="viewer"/>, their profile GUID) wrote
    /// <paramref name="comment"/>: Azure sends no edit or delete rights, and lets only the author do either.</summary>
    internal static bool IsOwn(AzureDevOpsComment comment, string? viewer) =>
        viewer is { Length: > 0 } && comment.Author?.Id is { } author
        && author.ToLowerInvariant() == viewer.ToLowerInvariant();

    /// <summary>A comment's likes (<c>usersLiked</c>, each GUID once) as one reaction of kind <see cref="Like"/>,
    /// <c>ViewerReacted</c> when the token's user is one of them; none without a like.</summary>
    internal static IReadOnlyList<HostedReaction> Likes(AzureDevOpsComment comment, string? viewer)
    {
        var ids = (comment.UsersLiked ?? []).Select(user => user.Id?.ToLowerInvariant()).OfType<string>()
            .Where(id => id.Length > 0).ToHashSet(StringComparer.Ordinal);
        if (ids.Count == 0)
            return [];
        var mine = viewer is not null && ids.Contains(viewer.ToLowerInvariant());
        return [new HostedReaction(Like, ids.Count, mine)];
    }

    /// <summary>An inline thread's comments, each reply pointing at the root (<see cref="ReviewCommentsAsync"/>), with
    /// edit rights and likes as <see cref="Comments(CommentThread, string?)"/>.</summary>
    internal static IReadOnlyList<HostedReviewComment> ReviewComments(CommentThread thread, string? viewer)
    {
        var context = thread.Context;
        var right = context?.RightFileStart is not null;
        var start = Positive((right ? context?.RightFileStart : context?.LeftFileStart)?.Line);
        var end = Positive((right ? context?.RightFileEnd : context?.LeftFileEnd)?.Line) ?? start;
        var first = start is { } value && value != end ? start : null;
        var path = FilePath(context?.FilePath) ?? "";
        var rootID = thread.Comments[0].Id;
        return [.. thread.Comments.Select(entry =>
        {
            var comment = entry.Comment;
            var own = IsOwn(comment, viewer);
            return new HostedReviewComment
            {
                Id = entry.Id,
                InReplyToID = entry.Id == rootID ? null : rootID,
                Path = path,
                Line = end,
                OriginalLine = end,
                StartLine = first,
                OriginalStartLine = first,
                Side = right ? "RIGHT" : "LEFT",
                Body = comment.Content,
                BodyHTML = comment.Content is { } content ? MarkdownHtml.Html(content) : null,
                User = comment.Author?.Hosted,
                CreatedAt = GitLabDate.Parse(comment.PublishedDate),
                HostKey = Text(thread.Id),
                ViewerCanEdit = own,
                ViewerCanDelete = own,
                Reactions = Likes(comment, viewer),
            };
        })];
    }

    private static int? Positive(int? line) => line > 0 ? line : null;

    // Request bodies (the Swift methods' local types)

    private static class ThreadBodies
    {
        internal sealed record Comment(
            [property: JsonPropertyName("parentCommentId")] long ParentCommentId,
            [property: JsonPropertyName("content")] string Content,
            [property: JsonPropertyName("commentType")] int CommentType);

        internal sealed record Body(
            [property: JsonPropertyName("comments")] IReadOnlyList<Comment> Comments,
            [property: JsonPropertyName("status")] int Status);
    }

    private static class ReplyBodies
    {
        internal sealed record Body(
            [property: JsonPropertyName("content")] string Content,
            [property: JsonPropertyName("parentCommentId")] long ParentCommentId,
            [property: JsonPropertyName("commentType")] int CommentType);
    }

    private static class EditBodies
    {
        internal sealed record Body([property: JsonPropertyName("content")] string Content);
    }

    private static class InlineBodies
    {
        internal sealed record Iterations(
            [property: JsonPropertyName("firstComparingIteration")] long FirstComparingIteration,
            [property: JsonPropertyName("secondComparingIteration")] long SecondComparingIteration);

        internal sealed record ChangeContext(
            [property: JsonPropertyName("changeTrackingId")] long ChangeTrackingId,
            [property: JsonPropertyName("iterationContext")] Iterations IterationContext);

        internal sealed record Body(
            [property: JsonPropertyName("comments")] IReadOnlyList<ThreadBodies.Comment> Comments,
            [property: JsonPropertyName("status")] int Status,
            [property: JsonPropertyName("threadContext")] AzureDevOpsThreadContext ThreadContext,
            [property: JsonPropertyName("pullRequestThreadContext")] ChangeContext PullRequestThreadContext);
    }
}
