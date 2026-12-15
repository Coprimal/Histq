// The GitLab client's notes and threads: the general discussions and diff threads (one discussions load per item,
// shared by every read of a detail load, with the GraphQL note states beside it), replying, resolving, editing,
// deleting, award emoji, new diff threads, draft notes (the pending review), starting a thread, and the history
// entries (system notes and resource events).
// Ported from GitLabClient.swift at 76522de (see GitLabClient.cs for the differences). Also here:
// - SystemNoteMarkdown walks the text by text elements (extended grapheme clusters, as Swift's Characters); a
//   Character's isLetter and isNumber are read from its first rune (Rune.IsLetter, Rune.IsNumber), which can differ
//   from Swift's Unicode properties on rare scripts (Alphabetic marks, CJK numerals).
using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace Histq.Core;

public sealed partial class GitLabClient
{
    /// <summary>
    /// The general discussions of an issue or a merge request in GitLab's order, each root followed by its replies
    /// (<c>ParentID</c> the root's id: GitLab nests one level), with HTML from MarkdownHtml (REST notes have none).
    /// <c>HostKey</c> is the discussion id, which replying and resolving take; a root is <c>Resolvable</c> as its note
    /// is. System notes and diff threads, which <see cref="ReviewCommentsAsync"/> shows, are left out. Rights and
    /// reactions come from the load's GraphQL read.
    /// </summary>
    public async Task<IReadOnlyList<HostedComment>> CommentsAsync(
        HostedItem item, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        var threads = await ThreadsAsync(item, repo, cancellationToken).ConfigureAwait(false);
        var page = WebURL(WebTarget(item), repo);
        var itemKey = ItemKey(item, repo);
        var result = new List<HostedComment>();
        foreach (var discussion in threads.Discussions)
        {
            var notes = discussion.Notes.Where(note => note.IsSystem != true).ToList();
            if (notes.Count == 0 || notes[0].IsDiffNote)
                continue;
            var root = notes[0];
            var resolvableNotes = notes.Where(note => note.Resolvable == true).ToList();
            var resolvable = root.Resolvable == true;
            if (resolvable)
            {
                lock (_memo.Lock)
                    _memo.ResolvableDiscussions.Add(itemKey + "\0" + discussion.Id);
            }

            foreach (var note in notes)
            {
                var comment = Comment(note, page) with
                {
                    ParentID = note.Id == root.Id ? null : root.Id,
                    HostKey = discussion.Id,
                };
                if (note.Id == root.Id && resolvable)
                {
                    var resolved = threads.DiscussionResolved is { } read && read.TryGetValue(discussion.Id, out var value)
                        ? value
                        : resolvableNotes.All(entry => entry.Resolved == true);
                    comment = comment with { Resolvable = true, Resolved = resolved };
                    if (resolved)
                    {
                        var (by, at) = Resolution(discussion.Id, resolvableNotes, threads);
                        comment = comment with { ResolvedBy = by, ResolvedAt = at };
                    }
                }

                var (canAdmin, reactions) = ViewerState(note, threads);
                result.Add(comment with { ViewerCanEdit = canAdmin, ViewerCanDelete = canAdmin, Reactions = reactions });
            }
        }

        return result;
    }

    /// <summary>
    /// The notes of every diff thread (discussions whose first note is a <c>DiffNote</c>), roots and replies, each reply
    /// pointing at its thread's first note. The side and line come from the root's <c>position</c>: an added line
    /// (<c>new_line</c> only) is <c>RIGHT</c>, a removed one (<c>old_line</c> only) <c>LEFT</c>, an unchanged one (both)
    /// <c>RIGHT</c> on the new line; a multi-line comment starts at <c>line_range.start</c> on the same side. A position
    /// on another head than the merge request's is outdated: only <c>OriginalLine</c> is set then. No diff hunk (no diff
    /// is read here): the caller cuts it from the file's current patch (PrThreads.Hunk) once it has the files.
    /// <c>HostKey</c> is the discussion id; rights and reactions come from the load's GraphQL read, as in
    /// <see cref="CommentsAsync"/>. The merge request is read beside the discussions (one read shared with the detail
    /// load's other reads).
    /// </summary>
    public async Task<IReadOnlyList<HostedReviewComment>> ReviewCommentsAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        var detail = TryAsync(() => MergeRequestAsync(number, repo, cancellationToken));
        var (threads, load) = await DiffThreadsAsync(number, repo, cancellationToken).ConfigureAwait(false);
        if (threads.Count == 0)
            return [];
        var read = await detail.ConfigureAwait(false);
        var head = read is null ? null : read.DiffRefsValue?.HeadSha ?? read.Sha;
        var page = WebURL(new HostedWebTarget.PullRequest(number), repo);
        var result = new List<HostedReviewComment>();
        foreach (var (id, notes) in threads)
        {
            if (notes.Count == 0 || notes[0].PositionValue is not { } position)
                continue;
            var root = notes[0];
            var resolvable = notes.Where(note => note.Resolvable == true).ToList();
            var resolution = resolvable.Count > 0 && resolvable.All(note => note.Resolved == true)
                ? Resolution(id, resolvable, load)
                : (null, null);
            var place = Place(position);
            var current = IsCurrent(position, head);
            foreach (var note in notes)
            {
                IReadOnlyList<HostedSuggestion> suggestions = [.. (note.Suggestions ?? []).Select(suggestion => suggestion.Hosted)];
                var (canAdmin, reactions) = ViewerState(note, load);
                result.Add(new HostedReviewComment
                {
                    Id = note.Id,
                    InReplyToID = note.Id == root.Id ? null : root.Id,
                    Path = place.Path,
                    Line = current ? place.Line : null,
                    OriginalLine = place.Line,
                    StartLine = current ? place.StartLine : null,
                    OriginalStartLine = place.StartLine,
                    Side = place.Side,
                    Body = note.Body,
                    BodyHTML = note.Body is { } body
                        ? MarkdownHTML(body, [.. suggestions.Select(suggestion => suggestion.FromContent)])
                        : null,
                    User = note.Author?.Hosted,
                    CreatedAt = GitLabDate.Parse(note.CreatedAt),
                    HtmlURL = NoteURL(page, note.Id),
                    HostKey = id,
                    Suggestions = suggestions,
                    ResolvedBy = note.Id == root.Id ? resolution.Item1 : null,
                    ResolvedAt = note.Id == root.Id ? resolution.Item2 : null,
                    ViewerCanEdit = canAdmin,
                    ViewerCanDelete = canAdmin,
                    Reactions = reactions,
                });
            }
        }

        return result;
    }

    /// <summary>
    /// A state for each diff thread with resolvable notes: the discussion id is its key (resolving and replying take
    /// it), resolved when every resolvable note is, outdated as in <see cref="ReviewCommentsAsync"/>. GitLab does not
    /// say whether the token's user may resolve it (Developer and up, and the merge request's author, may): both flags
    /// are true, and GitLab refuses the others. (The load's GraphQL <c>resolveNote</c> is read but not applied yet.)
    /// The merge request is read beside the discussions (shared, as in <see cref="ReviewCommentsAsync"/>).
    /// </summary>
    public async Task<IReadOnlyList<HostedReviewThreadState>> ReviewThreadStatesAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        var detail = TryAsync(() => MergeRequestAsync(number, repo, cancellationToken));
        var (threads, _) = await DiffThreadsAsync(number, repo, cancellationToken).ConfigureAwait(false);
        if (threads.Count == 0)
            return [];
        var read = await detail.ConfigureAwait(false);
        var head = read is null ? null : read.DiffRefsValue?.HeadSha ?? read.Sha;
        var projectID = ProjectID(repo);
        lock (_memo.Lock)
        {
            foreach (var (id, _) in threads)
                _memo.MergeRequestByDiscussion[id] = (projectID, number);
        }

        var result = new List<HostedReviewThreadState>();
        foreach (var (id, notes) in threads)
        {
            if (notes.Count == 0)
                continue;
            var resolvable = notes.Where(note => note.Resolvable == true).ToList();
            if (resolvable.Count == 0)
                continue;
            result.Add(new HostedReviewThreadState(
                id, resolvable.All(note => note.Resolved == true), !IsCurrent(notes[0].PositionValue, head),
                ViewerCanResolve: true, ViewerCanUnresolve: true, RootCommentID: notes[0].Id));
        }

        return result;
    }

    public async Task<HostedComment> CommentAsync(
        HostedItem item, HostedRepository repo, string body, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(body);
        try
        {
            var note = await SendAsync<GitLabNote>(
                HttpMethod.Post, Url([.. ItemPath(item, repo), "notes"]), new Dictionary<string, string> { ["body"] = body },
                cancellationToken).ConfigureAwait(false);
            // The token's user wrote it: theirs to edit and delete. GitLabNote decodes no discussion id, so `HostKey`
            // stays null: the reload after the post maps it.
            return Comment(note, WebURL(WebTarget(item), repo)) with { ViewerCanEdit = true, ViewerCanDelete = true };
        }
        finally
        {
            ForgetThreads(item, repo);
        }
    }

    /// <summary><c>POST .../discussions/:discussion_id/notes</c>: <c>thread.HostKey</c> is the discussion id (the id of
    /// <see cref="ReviewThreadStatesAsync"/>); without one, the discussion of <c>RootCommentID</c> this client mapped in
    /// <see cref="ReviewCommentsAsync"/>. A ref with neither is refused.</summary>
    public async Task<HostedReviewComment> ReplyAsync(
        HostedThreadRef thread, int number, HostedRepository repo, string body,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(thread);
        ArgumentNullException.ThrowIfNull(body);
        var discussion = DiscussionID(thread, number, repo);
        var item = new HostedItem.PullRequest(number);
        try
        {
            var note = await SendAsync<GitLabNote>(
                HttpMethod.Post, Url([.. ItemPath(item, repo), "discussions", discussion, "notes"]),
                new Dictionary<string, string> { ["body"] = body }, cancellationToken).ConfigureAwait(false);
            var place = note.PositionValue is { } position ? Place(position) : ((string Path, string Side, int? Line, int? StartLine)?)null;
            return new HostedReviewComment
            {
                Id = note.Id,
                InReplyToID = thread.RootCommentID,
                Path = place?.Path ?? "",
                Line = place?.Line,
                OriginalLine = place?.Line,
                StartLine = place?.StartLine,
                OriginalStartLine = place?.StartLine,
                Side = place?.Side,
                Body = note.Body,
                BodyHTML = note.Body is { } text ? MarkdownHTML(text) : null,
                User = note.Author?.Hosted,
                CreatedAt = GitLabDate.Parse(note.CreatedAt),
                HtmlURL = NoteURL(WebURL(new HostedWebTarget.PullRequest(number), repo), note.Id),
            };
        }
        finally
        {
            ForgetThreads(item, repo);
        }
    }

    /// <summary>The discussion id of review thread <paramref name="thread"/>: its <c>HostKey</c>, else the one this
    /// client mapped for its root in <see cref="ReviewCommentsAsync"/>; a thread with neither is refused.</summary>
    private string DiscussionID(HostedThreadRef thread, int number, HostedRepository repo)
    {
        var key = ProjectID(repo) + "\0" + Text(number) + "\0" + Text(thread.RootCommentID);
        string? mapped;
        lock (_memo.Lock)
            mapped = _memo.DiscussionByNote.TryGetValue(key, out var value) ? value : null;
        return (string.IsNullOrEmpty(thread.HostKey) ? null : thread.HostKey) ?? mapped
            ?? throw HostingError.ValidationFailed("an unknown GitLab thread: reload the merge request");
    }

    /// <summary><c>PUT .../discussions/:discussion_id?resolved=</c>, for a thread this client mapped in
    /// <see cref="ReviewThreadStatesAsync"/> (the state has no project or merge request); returns whether every
    /// resolvable note is resolved in the answer.</summary>
    public async Task<bool> SetReviewThreadAsync(
        HostedReviewThreadState state, bool resolved, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        (string ProjectID, int Iid) target;
        lock (_memo.Lock)
        {
            if (!_memo.MergeRequestByDiscussion.TryGetValue(state.Id, out target))
                throw HostingError.ValidationFailed("an unknown GitLab thread: reload the merge request");
        }

        try
        {
            string[] path = ["projects", target.ProjectID, "merge_requests", Text(target.Iid), "discussions", state.Id];
            var answer = await PerformAsync(
                HttpMethod.Put, Url(path, new Dictionary<string, string> { ["resolved"] = resolved ? "true" : "false" }),
                null, cancellationToken).ConfigureAwait(false);
            var discussion = HostingHttp.Decode<GitLabDiscussion>(answer.Body);
            var notes = discussion.Notes.Where(note => note.Resolvable == true).ToList();
            return notes.Count > 0 && notes.All(note => note.Resolved == true);
        }
        finally
        {
            ForgetThreads(target.ProjectID + "\0merge_requests\0" + Text(target.Iid));
        }
    }

    // Comment interactions

    /// <summary><c>POST .../discussions/:discussion_id/notes</c> on the merge request or issue:
    /// <paramref name="comment"/> is the thread's root (GitLab nests one level) and its <c>HostKey</c> the discussion
    /// id. An individual note becomes a thread, as on the web page. A ref without a discussion id is refused
    /// unsent.</summary>
    public async Task<HostedComment> ReplyAsync(
        HostedCommentRef comment, HostedItem item, HostedRepository repo, string body,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(comment);
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(body);
        var discussion = DiscussionID(comment);
        string[] path = [.. ItemPath(item, repo), "discussions", discussion, "notes"];
        try
        {
            var note = await SendAsync<GitLabNote>(
                HttpMethod.Post, Url(path), new Dictionary<string, string> { ["body"] = body }, cancellationToken)
                .ConfigureAwait(false);
            return Comment(note, WebURL(WebTarget(item), repo)) with
            {
                ParentID = comment.Id,
                HostKey = discussion,
                ViewerCanEdit = true,
                ViewerCanDelete = true,
            };
        }
        finally
        {
            ForgetThreads(item, repo);
        }
    }

    /// <summary>
    /// Resolves or reopens a general thread the client's last load found resolvable (anything else is refused unsent):
    /// a merge request's with <c>PUT .../discussions/:discussion_id?resolved=</c>, an issue's with GraphQL
    /// <c>discussionToggleResolve</c> (REST has none for issues) on the discussion's global id from that load. Returns
    /// whether the answer says it is resolved.
    /// </summary>
    public async Task<bool> SetGeneralThreadAsync(
        HostedCommentRef root, HostedItem item, HostedRepository repo, bool resolved,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(item);
        var discussion = DiscussionID(root);
        var key = ItemKey(item, repo);
        bool known;
        lock (_memo.Lock)
            known = _memo.ResolvableDiscussions.Contains(key + "\0" + discussion);
        if (!known)
            throw HostingError.ValidationFailed("a GitLab thread that cannot be resolved: reload it");
        if (IsMergeRequest(item))
        {
            string[] path = [.. ItemPath(item, repo), "discussions", discussion];
            try
            {
                var answer = await PerformAsync(
                    HttpMethod.Put, Url(path, new Dictionary<string, string> { ["resolved"] = resolved ? "true" : "false" }),
                    null, cancellationToken).ConfigureAwait(false);
                var read = HostingHttp.Decode<GitLabDiscussion>(answer.Body);
                var notes = read.Notes.Where(note => note.Resolvable == true).ToList();
                return notes.Count > 0 && notes.All(note => note.Resolved == true);
            }
            finally
            {
                ForgetThreads(key);
            }
        }

        string? globalID;
        lock (_memo.Lock)
            globalID = _memo.GlobalIDs.TryGetValue(key + "\0discussion\0" + discussion, out var value) ? value : null;
        if (globalID is null)
            throw HostingError.ValidationFailed("a GitLab thread without its GraphQL id: reload the issue");
        try
        {
            var answer = await GraphQLAsync<ToggleResolveJson.Answer>(
                "mutation DiscussionToggleResolve($id: DiscussionID!, $resolve: Boolean!) { discussionToggleResolve("
                + "input: {id: $id, resolve: $resolve}) { errors discussion { resolved } } }",
                new ToggleResolveJson.Variables(globalID, resolved), cancellationToken).ConfigureAwait(false);
            if (answer.DiscussionToggleResolve is not { } payload)
                throw HostingError.InvalidResponse("a thread resolve without its result");
            ThrowMutationErrors(payload.Errors);
            return payload.Discussion?.Resolved ?? resolved;
        }
        finally
        {
            ForgetThreads(key);
        }
    }

    /// <summary><c>PUT .../notes/:note_id</c> with only the new body (never the deprecated <c>confidential</c>), on the
    /// merge request or issue, a general or a diff note alike; a draft note's id (HostedPendingReview.IdBase's band) is
    /// refused unsent (<see cref="EditPendingCommentAsync"/>).</summary>
    public async Task EditCommentAsync(
        HostedCommentRef comment, HostedItem item, HostedRepository repo, string body,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(comment);
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(body);
        string[] path = [.. ItemPath(item, repo), "notes", NoteID(comment)];
        try
        {
            _ = await SendAsync<EditJson.Edited>(
                HttpMethod.Put, Url(path), new Dictionary<string, string> { ["body"] = body }, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            ForgetThreads(item, repo);
        }
    }

    /// <summary><c>DELETE .../notes/:note_id</c> on the merge request or issue, answered 204 without a body; a draft
    /// note's id is refused unsent (<see cref="DeletePendingCommentAsync"/>).</summary>
    public async Task DeleteCommentAsync(
        HostedCommentRef comment, HostedItem item, HostedRepository repo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(comment);
        ArgumentNullException.ThrowIfNull(item);
        string[] path = [.. ItemPath(item, repo), "notes", NoteID(comment)];
        try
        {
            _ = await PerformAsync(HttpMethod.Delete, Url(path), null, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ForgetThreads(item, repo);
        }
    }

    /// <summary>GraphQL <c>awardEmojiAdd</c> on the note's global id from the client's last load: no award id is
    /// needed, and no REST call per note. <paramref name="kind"/> is an emoji name (one of
    /// <see cref="ReactionKinds"/>, or one a note already has).</summary>
    public Task AddReactionAsync(
        string kind, HostedCommentRef comment, HostedItem item, HostedRepository repo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(comment);
        return SetAwardAsync(kind, "note\0" + NoteID(comment), item, repo, added: true, cancellationToken);
    }

    /// <summary>GraphQL <c>awardEmojiRemove</c> on the note's global id, as <see cref="AddReactionAsync"/>.</summary>
    public Task RemoveReactionAsync(
        string kind, HostedCommentRef comment, HostedItem item, HostedRepository repo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(comment);
        return SetAwardAsync(kind, "note\0" + NoteID(comment), item, repo, added: false, cancellationToken);
    }

    /// <summary>A published note's id as its paths take it; a draft note's (HostedPendingReview.IdBase's band) is
    /// refused: a draft has no note id, no award emoji, and its own endpoints.</summary>
    private static string NoteID(HostedCommentRef comment) =>
        HostedPendingReview.IsPending(comment.Id)
            ? throw HostingError.ValidationFailed("a pending comment is not a note yet: reload the merge request")
            : Text(comment.Id);

    /// <summary>The merge request's or issue's own award emoji, from the load's GraphQL read (the item's
    /// <c>awardEmoji</c> rides the first <c>NoteStates</c> page, so a detail load that reads the comments too makes no
    /// extra request), counted as a note's are. Throws when that read failed: the awards are unknown and no award can be
    /// written without the item's global id.</summary>
    public async Task<IReadOnlyList<HostedReaction>> ItemReactionsAsync(
        HostedItem item, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        var load = await ThreadsAsync(item, repo, cancellationToken).ConfigureAwait(false);
        if (load.ItemAwards is not { } awards)
            throw HostingError.InvalidResponse("GitLab did not give the emoji reactions");
        return Reactions(awards, load.ViewerID);
    }

    /// <summary>GraphQL <c>awardEmojiAdd</c> on the merge request's or issue's global id from the client's last
    /// load.</summary>
    public Task AddItemReactionAsync(
        string kind, HostedItem item, HostedRepository repo, CancellationToken cancellationToken = default) =>
        SetAwardAsync(kind, "item", item, repo, added: true, cancellationToken);

    /// <summary>GraphQL <c>awardEmojiRemove</c> on the merge request's or issue's global id, as
    /// <see cref="AddItemReactionAsync"/>.</summary>
    public Task RemoveItemReactionAsync(
        string kind, HostedItem item, HostedRepository repo, CancellationToken cancellationToken = default) =>
        SetAwardAsync(kind, "item", item, repo, added: false, cancellationToken);

    /// <summary>
    /// <c>POST .../merge_requests/:iid/discussions</c> with a text <c>position</c> on the merge request's current
    /// <c>diff_refs</c> (<c>base_sha</c>, <c>start_sha</c>, <c>head_sha</c>): <c>new_line</c> for an added line,
    /// <c>old_line</c> for a removed one, both for a context line, <c>old_path</c>/<c>new_path</c> (the same without a
    /// rename), and <c>line_range</c> from the start line for a range (each end's <c>type</c> <c>new</c> added,
    /// <c>old</c> removed, none for context; no <c>line_code</c>, which needs both line numbers). Refused unsent when a
    /// line its kind needs is missing, when the merge request has no <c>diff_refs</c>, and
    /// (<see cref="HostingErrorKind.HeadChanged"/>) when its head is not the one the patch was loaded at.
    /// </summary>
    public async Task<HostedReviewComment> CreateInlineCommentAsync(
        HostedInlinePosition position, int number, HostedRepository repo, string body,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(position);
        ArgumentNullException.ThrowIfNull(body);
        var diffPosition = await DiffPositionAsync(position, number, repo, cancellationToken).ConfigureAwait(false);
        var item = new HostedItem.PullRequest(number);
        string[] path = [.. ItemPath(item, repo), "discussions"];
        try
        {
            var discussion = await SendAsync<GitLabDiscussion>(
                HttpMethod.Post, Url(path), new DiffPositionJson.Thread(body, diffPosition), cancellationToken)
                .ConfigureAwait(false);
            if (discussion.Notes.Count == 0)
                throw HostingError.InvalidResponse("a new diff thread without its note");
            var note = discussion.Notes[0];
            var place = note.PositionValue is { } read ? Place(read) : ((string Path, string Side, int? Line, int? StartLine)?)null;
            return new HostedReviewComment
            {
                Id = note.Id,
                Path = place?.Path ?? position.Path,
                Line = place?.Line,
                OriginalLine = place?.Line,
                StartLine = place?.StartLine,
                OriginalStartLine = place?.StartLine,
                Side = place?.Side,
                Body = note.Body,
                BodyHTML = note.Body is { } text ? MarkdownHTML(text) : null,
                User = note.Author?.Hosted,
                CreatedAt = GitLabDate.Parse(note.CreatedAt),
                HtmlURL = NoteURL(WebURL(new HostedWebTarget.PullRequest(number), repo), note.Id),
                HostKey = discussion.Id,
                ViewerCanEdit = true,
                ViewerCanDelete = true,
            };
        }
        finally
        {
            ForgetThreads(item, repo);
        }
    }

    /// <summary>A text <c>position</c> on the merge request's current <c>diff_refs</c>, as
    /// <see cref="CreateInlineCommentAsync"/> describes it, also for a draft note. Refused (unsent) when a line its kind
    /// needs is missing, when the merge request has no <c>diff_refs</c>, and (HeadChanged) when its head is not the one
    /// the patch was loaded at.</summary>
    private async Task<DiffPositionJson.Position> DiffPositionAsync(
        HostedInlinePosition position, int number, HostedRepository repo, CancellationToken cancellationToken)
    {
        static DiffPositionJson.Point Point(HostedLineKind kind, int? old, int? @new) => (kind, old, @new) switch
        {
            (HostedLineKind.Added, _, { } line) => new DiffPositionJson.Point("new", null, line),
            (HostedLineKind.Removed, { } line, _) => new DiffPositionJson.Point("old", line, null),
            (HostedLineKind.Context, { } oldLine, { } newLine) => new DiffPositionJson.Point(null, oldLine, newLine),
            _ => throw HostingError.ValidationFailed("a diff line without the line numbers it needs"),
        };

        var end = Point(position.LineKind, position.OldLine, position.NewLine);
        var range = (position.StartOldLine, position.StartNewLine) switch
        {
            (null, null) => null,
            ({ } old, { } @new) => new DiffPositionJson.LineRange(Point(HostedLineKind.Context, old, @new), end),
            (null, var @new) => new DiffPositionJson.LineRange(Point(HostedLineKind.Added, null, @new), end),
            (var old, null) => new DiffPositionJson.LineRange(Point(HostedLineKind.Removed, old, null), end),
        };
        var detail = await MergeRequestAsync(number, repo, cancellationToken).ConfigureAwait(false);
        if (detail.DiffRefsValue is not { BaseSha: { Length: > 0 } baseSha, StartSha: { Length: > 0 } startSha, HeadSha: { Length: > 0 } headSha })
            throw HostingError.ValidationFailed("the merge request has no diff yet: reload it");
        if (headSha != position.HeadSHA)
            throw HostingError.HeadChanged();
        return new DiffPositionJson.Position(
            "text", baseSha, startSha, headSha, position.OldPath ?? position.Path, position.Path, end.OldLine, end.NewLine,
            range);
    }

    // Draft notes (pending review)

    /// <summary>
    /// The token's user's draft notes (<c>GET .../draft_notes</c>, GitLab 15.11+: an older GitLab answers 404, thrown as
    /// NotFound, and the app hides the feature): a diff note at its position's place, a reply with its discussion id in
    /// <c>HostKey</c> and no path (<see cref="HostedPendingReview.Merged"/> joins it to its thread), each
    /// <c>IsPending</c> with its id in HostedPendingReview.IdBase's band and the token's user as author (drafts name
    /// none); a general draft is left out (published with the others, shown nowhere). No review key: draft notes belong
    /// to no review.
    /// </summary>
    public async Task<HostedPendingReview> PendingReviewAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        var drafts = await DraftNotesAsync(number, repo, cancellationToken).ConfigureAwait(false);
        if (drafts.Count == 0)
            return new HostedPendingReview();
        var me = await TryAsync(() => CurrentUserAsync(cancellationToken)).ConfigureAwait(false);
        var comments = new List<HostedReviewComment>();
        foreach (var draft in drafts)
        {
            HostedReviewComment comment;
            if (draft.DiscussionId is { Length: > 0 } discussion)
            {
                comment = new HostedReviewComment
                {
                    Id = HostedPendingReview.Id(draft.Id),
                    Path = "",
                    Body = draft.Note,
                    BodyHTML = draft.Note is { } note ? MarkdownHTML(note) : null,
                    User = me,
                    HostKey = discussion,
                };
            }
            else if (draft.Position is { } position && (position.NewPath is not null || position.OldPath is not null))
            {
                var place = Place(position);
                comment = new HostedReviewComment
                {
                    Id = HostedPendingReview.Id(draft.Id),
                    Path = place.Path,
                    Line = place.Line,
                    OriginalLine = place.Line,
                    StartLine = place.StartLine,
                    OriginalStartLine = place.StartLine,
                    Side = place.Side,
                    Body = draft.Note,
                    BodyHTML = draft.Note is { } note ? MarkdownHTML(note) : null,
                    User = me,
                };
            }
            else
            {
                continue;
            }

            // The token's user's own drafts: theirs to edit and delete (EditPendingCommentAsync); no award emoji.
            comments.Add(comment with { IsPending = true, ViewerCanEdit = true, ViewerCanDelete = true, ViewerCanReact = false });
        }

        return new HostedPendingReview { Comments = comments };
    }

    /// <summary><c>POST .../draft_notes</c> with <c>note</c> and a diff line's <c>position</c> (as a new diff thread
    /// takes it), or a reply's <c>in_reply_to_discussion_id</c>; drafts are independent of
    /// <paramref name="review"/>. A 404 is a GitLab without draft notes.</summary>
    public async Task AddPendingCommentAsync(
        HostedPendingTarget target, HostedPendingReview review, int number, HostedRepository repo, string body,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(body);
        var draft = target switch
        {
            HostedPendingTarget.Line line => new DraftJson.Body(
                body, await DiffPositionAsync(line.Position, number, repo, cancellationToken).ConfigureAwait(false)),
            HostedPendingTarget.Reply reply => new DraftJson.Body(
                body, InReplyToDiscussionID: DiscussionID(reply.Thread, number, repo)),
            _ => throw new ArgumentOutOfRangeException(nameof(target)),
        };
        await WithoutDraftNotesMessageAsync(async () => _ = await SendAsync<GitLabDraftNote>(
            HttpMethod.Post, Url([.. ItemPath(new HostedItem.PullRequest(number), repo), "draft_notes"]), draft,
            cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
    }

    /// <summary><c>POST .../draft_notes/bulk_publish</c> (no summary: it records no approval either), then the review as
    /// <see cref="ReviewAsync"/> does it today: <c>APPROVE</c> approves and <c>REQUEST_CHANGES</c> requests changes,
    /// each posting a non-empty <paramref name="body"/> as a note; <c>COMMENT</c> posts a non-empty
    /// <paramref name="body"/> as a note.</summary>
    public async Task SubmitPendingReviewAsync(
        HostedPendingReview review, int number, HostedRepository repo, HostedReviewEvent reviewEvent, string? body,
        CancellationToken cancellationToken = default)
    {
        var text = string.IsNullOrEmpty(body) ? null : body;
        var item = new HostedItem.PullRequest(number);
        try
        {
            await WithoutDraftNotesMessageAsync(async () => _ = await PerformAsync(
                HttpMethod.Post, Url([.. ItemPath(item, repo), "draft_notes", "bulk_publish"]), null, cancellationToken)
                .ConfigureAwait(false)).ConfigureAwait(false);
            if (reviewEvent == HostedReviewEvent.Comment)
            {
                if (text is not null)
                    _ = await CommentAsync(item, repo, text, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                _ = await ReviewAsync(number, repo, reviewEvent, text, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            ForgetThreads(item, repo);
        }
    }

    /// <summary>Every draft note of the token's user read again (<c>GET .../draft_notes</c>, so one written elsewhere
    /// goes too), then <c>DELETE .../draft_notes/:id</c> each.</summary>
    public async Task DiscardPendingReviewAsync(
        HostedPendingReview review, int number, HostedRepository repo,
        CancellationToken cancellationToken = default)
    {
        string[] path = [.. ItemPath(new HostedItem.PullRequest(number), repo), "draft_notes"];
        foreach (var draft in await DraftNotesAsync(number, repo, cancellationToken).ConfigureAwait(false))
        {
            await WithoutDraftNotesMessageAsync(async () => _ = await PerformAsync(
                HttpMethod.Delete, Url([.. path, Text(draft.Id)]), null, cancellationToken).ConfigureAwait(false))
                .ConfigureAwait(false);
        }
    }

    /// <summary><c>PUT .../draft_notes/:draft_note_id</c> with the new <c>note</c> (its position kept, as GitLab does
    /// without one); the draft's id is the pending comment's host id, and an id outside HostedPendingReview.IdBase's band
    /// is refused unsent.</summary>
    public async Task EditPendingCommentAsync(
        HostedCommentRef comment, int number, HostedRepository repo, string body,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(body);
        var path = DraftNotePath(comment, number, repo);
        _ = await SendAsync<GitLabDraftNote>(
            HttpMethod.Put, Url(path), new Dictionary<string, string> { ["note"] = body }, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary><c>DELETE .../draft_notes/:draft_note_id</c>, answered 204; refused unsent as
    /// <see cref="EditPendingCommentAsync"/>.</summary>
    public async Task DeletePendingCommentAsync(
        HostedCommentRef comment, int number, HostedRepository repo, CancellationToken cancellationToken = default) =>
        _ = await PerformAsync(HttpMethod.Delete, Url(DraftNotePath(comment, number, repo)), null, cancellationToken)
            .ConfigureAwait(false);

    /// <summary>The path of the draft note behind pending comment <paramref name="comment"/> of merge request
    /// <paramref name="number"/>.</summary>
    private string[] DraftNotePath(HostedCommentRef comment, int number, HostedRepository repo)
    {
        ArgumentNullException.ThrowIfNull(comment);
        if (HostedPendingReview.HostID(comment.Id) is not { } draft)
            throw HostingError.ValidationFailed("not a pending comment: reload the merge request");
        return [.. ItemPath(new HostedItem.PullRequest(number), repo), "draft_notes", Text(draft)];
    }

    private Task<IReadOnlyList<GitLabDraftNote>> DraftNotesAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken) =>
        ListAsync<GitLabDraftNote>(
            Url([.. ItemPath(new HostedItem.PullRequest(number), repo), "draft_notes"]), cancellationToken);

    /// <summary>A write's 404 said in words: draft notes need GitLab 15.11 or later (or the merge request is not
    /// visible).</summary>
    private static async Task WithoutDraftNotesMessageAsync(Func<Task> write)
    {
        try
        {
            await write().ConfigureAwait(false);
        }
        catch (HostingError error) when (error.Kind == HostingErrorKind.NotFound)
        {
            throw HostingError.ValidationFailed(
                "this GitLab has no pending reviews (draft notes need GitLab 15.11 or later), or it cannot "
                + "see this merge request.");
        }
    }

    /// <summary><c>POST .../discussions</c> with only the body: a new resolvable general thread on the merge request or
    /// issue (GitLab's "Start thread"; <c>internal</c> is not taken there, so never sent).</summary>
    public async Task<HostedComment> StartThreadAsync(
        HostedItem item, HostedRepository repo, string body, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(body);
        try
        {
            var discussion = await SendAsync<GitLabDiscussion>(
                HttpMethod.Post, Url([.. ItemPath(item, repo), "discussions"]),
                new Dictionary<string, string> { ["body"] = body }, cancellationToken).ConfigureAwait(false);
            if (discussion.Notes.Count == 0)
                throw HostingError.InvalidResponse("a new thread without its note");
            var note = discussion.Notes[0];
            return Comment(note, WebURL(WebTarget(item), repo)) with
            {
                HostKey = discussion.Id,
                Resolvable = note.Resolvable ?? true,
                Resolved = note.Resolved ?? false,
                ViewerCanEdit = true,
                ViewerCanDelete = true,
            };
        }
        finally
        {
            ForgetThreads(item, repo);
        }
    }

    // History entries

    /// <summary>
    /// The item's system notes (every <c>system</c> note of the load's discussions, inside a thread too, its body as
    /// GitLab sent it, kind and icon from the load's GraphQL read: no extra request) and its state, label and milestone
    /// changes (<c>resource_state_events</c>, <c>resource_label_events</c>, <c>resource_milestone_events</c>, read side
    /// by side, worded by Histq). A resource list GitLab refuses is left out; a failed discussions load fails the read.
    /// </summary>
    public async Task<IReadOnlyList<HostedTimelineEvent>> TimelineEventsAsync(
        HostedItem item, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        var path = ItemPath(item, repo);
        using var sideCancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var load = ThreadsAsync(item, repo, cancellationToken);
        var states = TryAsync(() => ListAsync<GitLabResourceEvent>(Url([.. path, "resource_state_events"]), sideCancel.Token));
        var labels = TryAsync(() => ListAsync<GitLabResourceEvent>(Url([.. path, "resource_label_events"]), sideCancel.Token));
        var milestones = TryAsync(
            () => ListAsync<GitLabResourceEvent>(Url([.. path, "resource_milestone_events"]), sideCancel.Token));
        try
        {
            var threads = await load.ConfigureAwait(false);
            var events = new List<HostedTimelineEvent>();
            foreach (var note in threads.Discussions.SelectMany(discussion => discussion.Notes))
            {
                if (note.IsSystem != true)
                    continue;
                GitLabNoteState? state = null;
                threads.NoteStates?.TryGetValue(note.Id, out state);
                var text = note.Body ?? "";
                events.Add(new HostedTimelineEvent(
                    "note-" + Text(note.Id), note.Author?.Hosted, GitLabDate.Parse(note.CreatedAt), text,
                    SystemNoteHTML(SystemNoteMarkdown(text, sha => WebURL(new HostedWebTarget.Commit(sha), repo))),
                    state?.SystemAction, state?.SystemIcon));
            }

            var mergeRequest = IsMergeRequest(item);
            foreach (var resource in await states.ConfigureAwait(false) ?? [])
            {
                if (StateWording(resource) is not { } text)
                    continue;
                var icon = resource.State switch
                {
                    "closed" => mergeRequest ? "merge-request-close" : "issue-close",
                    "merged" => "merge",
                    _ => "work-item-issue",
                };
                events.Add(Event(resource, "state", text, icon));
            }

            foreach (var resource in await labels.ConfigureAwait(false) ?? [])
            {
                var name = resource.Label is { } label ? " " + Reference("~", label.Name) : "";
                var text = (resource.Action == "remove" ? "removed" : "added") + (name.Length == 0 ? " a label" : name + " label");
                events.Add(Event(resource, "label", text, "label"));
            }

            foreach (var resource in await milestones.ConfigureAwait(false) ?? [])
            {
                var name = resource.MilestoneValue is { } milestone ? Reference("%", milestone.Title) : null;
                var text = resource.Action == "remove"
                    ? "removed milestone" + (name is null ? "" : " " + name)
                    : "changed milestone" + (name is null ? "" : " to " + name);
                events.Add(Event(resource, "milestone", text, "milestone"));
            }

            return events;
        }
        finally
        {
            await EndSideReadAsync(states, sideCancel).ConfigureAwait(false);
            await EndSideReadAsync(labels, sideCancel).ConfigureAwait(false);
            await EndSideReadAsync(milestones, sideCancel).ConfigureAwait(false);
        }
    }

    /// <summary>A state event's words: "closed" (with what closed it), "reopened" (GitLab records a reopen as
    /// <c>opened</c> or <c>reopened</c>), "merged", or the state as sent; null without a state.</summary>
    private static string? StateWording(GitLabResourceEvent resource)
    {
        if (resource.State is not { Length: > 0 } state)
            return null;
        switch (state)
        {
            case "closed":
                if (resource.SourceMergeRequest?.Iid is { } iid)
                    return "closed via merge request !" + Text(iid);
                if (resource.SourceCommit is { Length: > 0 } sha)
                    return "closed via commit " + sha[..Math.Min(sha.Length, 8)];
                return "closed";
            case "opened" or "reopened":
                return "reopened";
            default:
                return state;
        }
    }

    /// <summary>GitLab's reference form of a label (<c>~</c>) or milestone (<c>%</c>): the name alone, quoted when it
    /// has a space.</summary>
    private static string Reference(string sigil, string name) =>
        name.Any(char.IsWhiteSpace) ? $"{sigil}\"{name}\"" : sigil + name;

    private static HostedTimelineEvent Event(GitLabResourceEvent resource, string kind, string text, string icon) =>
        // Histq's own wording around host names (labels, milestones): escaped as plain text, so a name written as
        // Markdown (emphasis, an image) never renders as such.
        new(kind + "-" + Text(resource.Id), resource.User?.Hosted, GitLabDate.Parse(resource.CreatedAt), text,
            $"<p>{MarkdownHtml.Escape(text)}</p>", kind, icon);

    /// <summary>A resolved discussion's resolver and when: GraphQL's (<c>discussionResolution</c>), else the latest
    /// <c>resolved_by</c> of its REST notes (merge requests only).</summary>
    private static (HostedUser? By, DateTimeOffset? At) Resolution(
        string discussion, IReadOnlyList<GitLabNote> notes, GitLabThreads load)
    {
        if (load.DiscussionResolution is { } resolutions && resolutions.TryGetValue(discussion, out var read)
            && (read.User is not null || read.At is not null))
        {
            return (read.User, read.At);
        }

        GitLabNote? latest = null;
        foreach (var note in notes.Where(note => note.ResolvedBy is not null))
        {
            if (latest is null
                || (GitLabDate.Parse(latest.ResolvedAt) ?? DateTimeOffset.MinValue)
                < (GitLabDate.Parse(note.ResolvedAt) ?? DateTimeOffset.MinValue))
            {
                latest = note;
            }
        }

        return (latest?.ResolvedBy?.Hosted, GitLabDate.Parse(latest?.ResolvedAt));
    }

    /// <summary>The discussion id a general write takes: the comment's <c>HostKey</c>; a ref without one is refused
    /// unsent.</summary>
    private static string DiscussionID(HostedCommentRef comment) =>
        comment.HostKey is { Length: > 0 } id ? id : throw HostingError.ValidationFailed("an unknown GitLab thread: reload it");

    /// <summary>Adds or removes the token's user's award <paramref name="kind"/> on <paramref name="awardable"/> of
    /// <paramref name="item"/> (<c>note&lt;NUL&gt;&lt;id&gt;</c> for a note, <c>item</c> for the merge request or issue
    /// itself), by its global id from the client's last load (refused unsent without one, or for an empty name). A
    /// mutation's <c>errors</c> are thrown.</summary>
    private async Task SetAwardAsync(
        string kind, string awardable, HostedItem item, HostedRepository repo, bool added,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(kind);
        ArgumentNullException.ThrowIfNull(item);
        if (kind.Length == 0)
            throw HostingError.ValidationFailed("an empty emoji name");
        var key = ItemKey(item, repo);
        string? awardableID;
        lock (_memo.Lock)
            awardableID = _memo.GlobalIDs.TryGetValue(key + "\0" + awardable, out var value) ? value : null;
        if (awardableID is null)
        {
            var what = awardable == "item" ? "merge request or issue" : "comment";
            throw HostingError.ValidationFailed($"a GitLab {what} without its GraphQL id: reload it");
        }

        var mutation = added ? "awardEmojiAdd" : "awardEmojiRemove";
        try
        {
            var answer = await GraphQLAsync<AwardJson.Answer>(
                $"mutation {(added ? "AwardEmojiAdd" : "AwardEmojiRemove")}($awardableId: AwardableID!, $name: String!) {{ "
                + $"{mutation}(input: {{awardableId: $awardableId, name: $name}}) {{ errors }} }}",
                new AwardJson.Variables(awardableID, kind), cancellationToken).ConfigureAwait(false);
            if ((added ? answer.AwardEmojiAdd : answer.AwardEmojiRemove) is not { } payload)
                throw HostingError.InvalidResponse("an emoji reaction without its result");
            ThrowMutationErrors(payload.Errors);
        }
        finally
        {
            ForgetThreads(key);
        }
    }

    // The discussions load

    /// <summary>The merge request's diff threads, as discussion id and non-system notes, in GitLab's order, from the
    /// shared load (<see cref="ThreadsAsync"/>), which is returned too. Also remembers the discussion of each of their
    /// notes, for a reply without a <c>HostKey</c>.</summary>
    private async Task<(IReadOnlyList<(string Id, IReadOnlyList<GitLabNote> Notes)> Threads, GitLabThreads Load)>
        DiffThreadsAsync(int number, HostedRepository repo, CancellationToken cancellationToken)
    {
        var load = await ThreadsAsync(new HostedItem.PullRequest(number), repo, cancellationToken).ConfigureAwait(false);
        var threads = new List<(string Id, IReadOnlyList<GitLabNote> Notes)>();
        foreach (var discussion in load.Discussions)
        {
            var notes = discussion.Notes.Where(note => note.IsSystem != true).ToList();
            if (notes.Count > 0 && notes[0].IsDiffNote)
                threads.Add((discussion.Id, notes));
        }

        var prefix = ProjectID(repo) + "\0" + Text(number) + "\0";
        lock (_memo.Lock)
        {
            foreach (var (id, notes) in threads)
            {
                foreach (var note in notes)
                    _memo.DiscussionByNote[prefix + Text(note.Id)] = id;
            }
        }

        return (threads, load);
    }

    /// <summary>The item's discussions and their GraphQL states, loaded once for the reads of one detail load: a load
    /// still running for the item is joined, else a new one starts, and it leaves <c>ThreadLoads</c> when it finishes
    /// (only itself, never a newer load that replaced it after a write), so a later detail load fetches again.</summary>
    private Task<GitLabThreads> ThreadsAsync(HostedItem item, HostedRepository repo, CancellationToken cancellationToken)
    {
        var key = ItemKey(item, repo);
        var projectPath = ProjectID(repo);
        var first = Url([.. ItemPath(item, repo), "discussions"]);
        return _memo.ThreadLoads
            .SharedAsync(key, () => LoadThreadsAsync(item, key, projectPath, first))
            .WaitAsync(cancellationToken);
    }

    /// <summary>The REST discussions, the GraphQL note states and the token's user's id, side by side. A failed
    /// GraphQL read or user leaves its part null (rights fall back to the author, reactions are hidden); a failed REST
    /// read fails the load. No caller's cancellation reaches it.</summary>
    private async Task<GitLabThreads> LoadThreadsAsync(HostedItem item, string key, string projectPath, Uri first)
    {
        using var sideCancel = new CancellationTokenSource();
        var discussions = ListAsync<GitLabDiscussion>(first, CancellationToken.None);
        var states = TryAsync(() => NoteStatesAsync(item, key, projectPath, sideCancel.Token));
        var viewerID = TryMyIDAsync(sideCancel.Token);
        try
        {
            var loaded = await discussions.ConfigureAwait(false);
            var read = await states.ConfigureAwait(false);
            return new GitLabThreads(
                loaded, read?.Notes, read?.Resolved, read?.Resolution, read?.ItemAwards,
                await viewerID.ConfigureAwait(false));
        }
        finally
        {
            await EndSideReadAsync(states, sideCancel).ConfigureAwait(false);
            await EndSideReadAsync(viewerID, sideCancel).ConfigureAwait(false);
        }
    }

    /// <summary>Swift's <c>try? myID()</c>: the token's user's id, or null when it cannot be read.</summary>
    private async Task<long?> TryMyIDAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await MyIDAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (HostingError)
        {
            return null;
        }
    }

    /// <summary>Discussions per GraphQL page: the query nests notes and awards (100 each) under each discussion, so
    /// the page stays small to keep under GitLab's complexity limit of 250 per query.</summary>
    internal const int NoteStatePageSize = 20;

    /// <summary>
    /// GraphQL <c>discussions</c> of the merge request or issue, one query per <see cref="NoteStatePageSize"/>
    /// discussions (up to as many discussions as the REST list reads): each note's rights and awards, each
    /// discussion's <c>resolved</c>, joined to REST on the trailing segment of their global ids
    /// (<c>gid://gitlab/&lt;Type&gt;/&lt;id&gt;</c>), and the item's own global id and awards (read from the first page).
    /// The global ids are remembered for the mutations that take them, never built. Values go in <c>variables</c> only.
    /// </summary>
    private async Task<NoteStatesRead> NoteStatesAsync(
        HostedItem item, string key, string projectPath, CancellationToken cancellationToken)
    {
        var field = IsMergeRequest(item) ? "mergeRequest" : "issue";
        var query = $$"""
            query NoteStates($projectPath: ID!, $iid: String!, $after: String) {
              project(fullPath: $projectPath) {
                {{field}}(iid: $iid) {
                  id
                  awardEmoji(first: 100) { nodes { name user { id } } }
                  discussions(first: {{NoteStatePageSize}}, after: $after) {
                    nodes {
                      id resolved resolvedAt
                      resolvedBy { id username name avatarUrl webUrl }
                      notes(first: 100) {
                        nodes {
                          id
                          userPermissions { adminNote resolveNote }
                          awardEmoji(first: 100) { nodes { name user { id } } }
                          systemNoteIconName
                          systemNoteMetadata { action }
                        }
                      }
                    }
                    pageInfo { hasNextPage endCursor }
                  }
                }
              }
            }
            """;
        var notes = new Dictionary<long, GitLabNoteState>();
        var resolved = new Dictionary<string, bool>(StringComparer.Ordinal);
        var resolution = new Dictionary<string, GitLabResolution>(StringComparer.Ordinal);
        var globalIDs = new Dictionary<string, string>(StringComparer.Ordinal);
        List<(string Name, long? UserID)>? itemAwards = null;
        string? after = null;
        for (var index = 0; index < MaxPages * 100 / NoteStatePageSize; index++)
        {
            var answer = await GraphQLAsync<NoteStatesJson.Answer>(
                query, new NoteStatesJson.Variables(projectPath, Text(item.Number), after), cancellationToken)
                .ConfigureAwait(false);
            if ((answer.Project?.MergeRequest ?? answer.Project?.Issue) is not { } read)
                throw HostingError.InvalidResponse("a GraphQL answer without the item's discussions");
            var page = read.Discussions;
            if (itemAwards is null)
            {
                if (read.Id is { } id)
                    globalIDs[key + "\0item"] = id;
                itemAwards = [.. (read.AwardEmoji?.Nodes ?? []).Select(Award)];
            }

            foreach (var discussion in page.Nodes)
            {
                var discussionID = LastSegment(discussion.Id);
                globalIDs[key + "\0discussion\0" + discussionID] = discussion.Id;
                if (discussion.Resolved is { } value)
                    resolved[discussionID] = value;
                if (discussion.ResolvedBy is not null || discussion.ResolvedAt is not null)
                {
                    var user = discussion.ResolvedBy is { } by && ParseID(LastSegment(by.Id)) is { } userID
                        ? new HostedUser(
                            userID, by.Username, AbsoluteAvatarURL(by.AvatarUrl), by.WebUrl, by.Name, Text(userID))
                        : null;
                    resolution[discussionID] = new GitLabResolution(user, GitLabDate.Parse(discussion.ResolvedAt));
                }

                foreach (var note in discussion.Notes.Nodes)
                {
                    if (ParseID(LastSegment(note.Id)) is not { } noteID)
                        continue;
                    globalIDs[key + "\0note\0" + Text(noteID)] = note.Id;
                    notes[noteID] = new GitLabNoteState(
                        note.UserPermissions?.AdminNote ?? false, note.UserPermissions?.ResolveNote,
                        [.. (note.AwardEmoji?.Nodes ?? []).Select(Award)], note.SystemNoteMetadata?.Action,
                        note.SystemNoteIconName);
                }
            }

            if (!page.PageInfo.HasNextPage || page.PageInfo.EndCursor is not { } cursor)
                break;
            after = cursor;
        }

        lock (_memo.Lock)
        {
            foreach (var (name, value) in globalIDs)
                _memo.GlobalIDs[name] = value;
        }

        return new NoteStatesRead(notes, resolved, resolution, itemAwards ?? []);

        static (string Name, long? UserID) Award(NoteStatesJson.Award award) =>
            (award.Name, award.User is { } user ? ParseID(LastSegment(user.Id)) : null);
    }

    /// <summary>What one <see cref="NoteStatesAsync"/> read gives (the Swift method's tuple).</summary>
    private sealed record NoteStatesRead(
        IReadOnlyDictionary<long, GitLabNoteState> Notes, IReadOnlyDictionary<string, bool> Resolved,
        IReadOnlyDictionary<string, GitLabResolution> Resolution, IReadOnlyList<(string Name, long? UserID)> ItemAwards);

    /// <summary>Swift's <c>Int(text)</c>: a whole number with an optional sign, nothing else; null otherwise.</summary>
    private static long? ParseID(string text) =>
        long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value) ? value : null;

    /// <summary>GraphQL's <c>avatarUrl</c> is a path on the host for an uploaded avatar
    /// (<c>/uploads/-/system/user/avatar/...</c>, the relative URL root included) and absolute for Gravatar: the path
    /// becomes <c>https://&lt;host&gt;&lt;path&gt;</c>, as REST's <c>avatar_url</c> gives it.</summary>
    private string? AbsoluteAvatarURL(string? url) =>
        url is not null && url.StartsWith('/') && !url.StartsWith("//", StringComparison.Ordinal)
            ? $"https://{Host}" + url
            : url;

    /// <summary>The text after a global id's last <c>/</c> (<c>gid://gitlab/DiffNote/12</c> is <c>12</c>).</summary>
    private static string LastSegment(string globalID) =>
        globalID.Split('/', StringSplitOptions.RemoveEmptyEntries) is { Length: > 0 } parts ? parts[^1] : globalID;

    /// <summary>A note's rights and reactions in a load: with the GraphQL states, <c>adminNote</c> (edit and delete) and
    /// the awards counted per name, GitLab's default kinds first in <see cref="ReactionKinds"/> order, then the others
    /// as first seen, each marked when one is the token's user's. Without them (the read failed, or a note past the
    /// query's 100 per discussion), the token's user may edit and delete their own notes, and there are no
    /// reactions.</summary>
    private (bool CanAdmin, IReadOnlyList<HostedReaction> Reactions) ViewerState(GitLabNote note, GitLabThreads load)
    {
        if (load.NoteStates is not { } states || !states.TryGetValue(note.Id, out var state))
            return (load.ViewerID is not null && note.Author?.Id == load.ViewerID, []);
        return (state.CanAdmin, Reactions(state.Awards, load.ViewerID));
    }

    /// <summary>Awards counted per name, GitLab's default kinds first in <see cref="ReactionKinds"/> order, then the
    /// others as first seen, each marked when one is <paramref name="viewerID"/>'s.</summary>
    private List<HostedReaction> Reactions(IReadOnlyList<(string Name, long? UserID)> awards, long? viewerID)
    {
        var names = new List<string>();
        var byName = new Dictionary<string, (int Count, bool Viewer)>(StringComparer.Ordinal);
        foreach (var (name, userID) in awards)
        {
            if (!byName.TryGetValue(name, out var entry))
            {
                names.Add(name);
                entry = (0, false);
            }

            byName[name] = (entry.Count + 1, entry.Viewer || (userID is not null && userID == viewerID));
        }

        var kinds = ReactionKinds;
        return
        [
            .. kinds.Where(byName.ContainsKey).Concat(names.Where(name => !kinds.Contains(name)))
                .Select(name => new HostedReaction(name, byName[name].Count, byName[name].Viewer)),
        ];
    }

    /// <summary>Drops the item's running discussions load after a write on it, so the next read fetches
    /// again.</summary>
    private void ForgetThreads(HostedItem item, HostedRepository repo)
    {
        string key;
        try
        {
            key = ItemKey(item, repo);
        }
        catch (HostingError)
        {
            return;
        }

        ForgetThreads(key);
    }

    private void ForgetThreads(string key) => _memo.ThreadLoads.Forget(key);

    /// <summary>The path, side, line and first line of a diff note's position. The path is the file's new path (a
    /// removed line of a renamed file is still under the file's name in the diff).</summary>
    internal static (string Path, string Side, int? Line, int? StartLine) Place(GitLabNote.Position position)
    {
        ArgumentNullException.ThrowIfNull(position);
        var path = position.NewPath ?? position.OldPath ?? "";
        var (side, line) = (position.OldLine, position.NewLine) switch
        {
            ({ } old, null) => ("LEFT", (int?)old),
            _ => ("RIGHT", position.NewLine),
        };
        var start = side == "LEFT" ? position.LineRangeValue?.Start?.OldLine : position.LineRangeValue?.Start?.NewLine;
        int? startLine = start is { } first && line is { } last && first < last ? first : null;
        return (path, side, line, startLine);
    }

    /// <summary>Whether a position is on the merge request's current head; true when either sha is unknown.</summary>
    private static bool IsCurrent(GitLabNote.Position? position, string? head) =>
        position?.HeadSha is not { } positionHead || head is null || positionHead == head;

    // System notes

    /// <summary>
    /// A system note's body with the commit list GitLab writes in HTML ("added 2 commits" then
    /// <c>&lt;ul&gt;&lt;li&gt;&lt;sha&gt;[...&lt;sha&gt;] - &lt;title&gt;&lt;/li&gt;…&lt;/ul&gt;</c>, the titles
    /// HTML-escaped, <c>&lt;code&gt;</c> around a branch name) as a Markdown list: each full sha a link to its commit
    /// (<paramref name="commitURL"/>) showing its first 8 characters, as GitLab's page shows it, <c>&lt;code&gt;</c> a
    /// code span, the rest plain text (entities decoded, Markdown punctuation escaped). Any other HTML stays as it was,
    /// for MarkdownHtml to show as text; a body without such a list is returned unchanged.
    /// </summary>
    internal static string SystemNoteMarkdown(string body, Func<string, Uri?> commitURL)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(commitURL);
        // A loop, not recursion: a hostile host's body with many lists must not overflow the stack.
        var result = new StringBuilder();
        var start = 0;
        while (true)
        {
            var open = body.IndexOf("<ul>", start, StringComparison.Ordinal);
            if (open < 0)
                break;
            var close = body.IndexOf("</ul>", open + 4, StringComparison.Ordinal);
            if (close < 0)
                break;
            var list = body[(open + 4)..close];
            var items = list.Split("<li>").Skip(1)
                .Select(item => "- " + ItemMarkdown(item.Split("</li>")[0], commitURL))
                .ToList();
            if (items.Count == 0)
                break;
            result.Append(body, start, open - start).Append("\n\n").AppendJoin("\n", items).Append("\n\n");
            start = close + 5;
        }

        return start == 0 ? body : result.Append(body, start, body.Length - start).ToString();
    }

    /// <summary>One list item: <c>&lt;code&gt;…&lt;/code&gt;</c> as code spans, full shas as links, the rest
    /// plain.</summary>
    private static string ItemMarkdown(string html, Func<string, Uri?> commitURL)
    {
        var result = new StringBuilder();
        var rest = html;
        int start;
        while ((start = rest.IndexOf("<code>", StringComparison.Ordinal)) >= 0)
        {
            result.Append(PlainMarkdown(rest[..start], commitURL));
            var after = rest[(start + 6)..];
            var end = after.IndexOf("</code>", StringComparison.Ordinal);
            if (end < 0)
            {
                rest = rest[start..];
                break;
            }

            result.Append(CodeSpan(DecodeEntities(after[..end])));
            rest = after[(end + 7)..];
        }

        return result.Append(PlainMarkdown(rest, commitURL)).ToString();
    }

    /// <summary>Text with its entities decoded and every ASCII punctuation mark escaped, each 40-hex word a commit
    /// link.</summary>
    private static string PlainMarkdown(string html, Func<string, Uri?> commitURL)
    {
        var characters = Characters(DecodeEntities(html));
        var result = new StringBuilder();
        var index = 0;
        while (index < characters.Count)
        {
            var character = characters[index];
            var previous = index > 0 ? characters[index - 1] : " ";
            if (IsAsciiHex(character) && !IsLetterOrNumber(previous) && index + 40 <= characters.Count
                && characters.Skip(index).Take(40).All(IsAsciiHex)
                && (index + 40 == characters.Count || !IsLetterOrNumber(characters[index + 40]))
                && commitURL(string.Concat(characters.Skip(index).Take(40)).ToLowerInvariant()) is { } url)
            {
                result.Append("[`").Append(string.Concat(characters.Skip(index).Take(8))).Append("`](")
                    .Append(url.AbsoluteUri).Append(')');
                index += 40;
                continue;
            }

            if (character.Length == 1 && character[0] < 0x80
                && (char.IsPunctuation(character[0]) || char.IsSymbol(character[0])))
            {
                result.Append('\\');
            }

            result.Append(character);
            index++;
        }

        return result.ToString();
    }

    /// <summary><paramref name="text"/> as one code span, fenced with one more backtick than its longest run.</summary>
    private static string CodeSpan(string text)
    {
        var longest = 0;
        var run = 0;
        foreach (var character in Characters(text))
        {
            run = character == "`" ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }

        var fence = new string('`', longest + 1);
        return fence + " " + text + " " + fence;
    }

    /// <summary>The five entities GitLab's <c>escape_html</c> writes, decoded (<c>&amp;amp;</c> last).</summary>
    private static string DecodeEntities(string text) =>
        text.Replace("&lt;", "<", StringComparison.Ordinal).Replace("&gt;", ">", StringComparison.Ordinal)
            .Replace("&quot;", "\"", StringComparison.Ordinal).Replace("&#39;", "'", StringComparison.Ordinal)
            .Replace("&#x27;", "'", StringComparison.Ordinal).Replace("&amp;", "&", StringComparison.Ordinal);

    /// <summary><paramref name="text"/>'s text elements (extended grapheme clusters, Swift's Characters).</summary>
    private static List<string> Characters(string text)
    {
        var result = new List<string>();
        var elements = StringInfo.GetTextElementEnumerator(text);
        while (elements.MoveNext())
            result.Add(elements.GetTextElement());
        return result;
    }

    private static bool IsAsciiHex(string character) => character.Length == 1 && char.IsAsciiHexDigit(character[0]);

    /// <summary>Swift's <c>isLetter || isNumber</c> of a Character, read from its first rune.</summary>
    private static bool IsLetterOrNumber(string character) =>
        character.Length > 0 && Rune.DecodeFromUtf16(character, out var rune, out _) == System.Buffers.OperationStatus.Done
        && (Rune.IsLetter(rune) || Rune.IsNumber(rune));

    /// <summary>The <c>discussionToggleResolve</c> mutation's variables and answer (the Swift method's local
    /// types).</summary>
    private static class ToggleResolveJson
    {
        internal sealed record Variables(
            [property: JsonPropertyName("id")] string Id,
            [property: JsonPropertyName("resolve")] bool Resolve);

        internal sealed record Payload(
            [property: JsonPropertyName("errors")] IReadOnlyList<string>? Errors = null,
            [property: JsonPropertyName("discussion")] Discussion? Discussion = null);

        internal sealed record Discussion([property: JsonPropertyName("resolved")] bool? Resolved = null);

        internal sealed record Answer(
            [property: JsonPropertyName("discussionToggleResolve")] Payload? DiscussionToggleResolve = null);
    }

    /// <summary>An edited note as GitLab answers (the Swift method's local <c>Edited</c>).</summary>
    private static class EditJson
    {
        internal sealed record Edited([property: JsonPropertyName("id")] long Id);
    }

    /// <summary>The award mutations' variables and answer (the Swift method's local types).</summary>
    private static class AwardJson
    {
        internal sealed record Variables(
            [property: JsonPropertyName("awardableId")] string AwardableId,
            [property: JsonPropertyName("name")] string Name);

        internal sealed record Payload([property: JsonPropertyName("errors")] IReadOnlyList<string>? Errors = null);

        internal sealed record Answer(
            [property: JsonPropertyName("awardEmojiAdd")] Payload? AwardEmojiAdd = null,
            [property: JsonPropertyName("awardEmojiRemove")] Payload? AwardEmojiRemove = null);
    }

    /// <summary>A diff note's <c>position</c>, as discussions and draft notes take it, and a new diff thread's body
    /// (the Swift <c>DiffPosition</c> and the method's local <c>Body</c>).</summary>
    private static class DiffPositionJson
    {
        internal sealed record Point(
            [property: JsonPropertyName("type")] string? Type,
            [property: JsonPropertyName("old_line")] int? OldLine,
            [property: JsonPropertyName("new_line")] int? NewLine);

        internal sealed record LineRange(
            [property: JsonPropertyName("start")] Point Start,
            [property: JsonPropertyName("end")] Point End);

        internal sealed record Position(
            [property: JsonPropertyName("position_type")] string PositionType,
            [property: JsonPropertyName("base_sha")] string BaseSHA,
            [property: JsonPropertyName("start_sha")] string StartSHA,
            [property: JsonPropertyName("head_sha")] string HeadSHA,
            [property: JsonPropertyName("old_path")] string OldPath,
            [property: JsonPropertyName("new_path")] string NewPath,
            [property: JsonPropertyName("old_line")] int? OldLine,
            [property: JsonPropertyName("new_line")] int? NewLine,
            [property: JsonPropertyName("line_range")] LineRange? LineRange);

        internal sealed record Thread(
            [property: JsonPropertyName("body")] string Body,
            [property: JsonPropertyName("position")] Position Position);
    }

    /// <summary>A draft note's body (the Swift method's local <c>Body</c>).</summary>
    private static class DraftJson
    {
        internal sealed record Body(
            [property: JsonPropertyName("note")] string Note,
            [property: JsonPropertyName("position")] DiffPositionJson.Position? Position = null,
            [property: JsonPropertyName("in_reply_to_discussion_id")] string? InReplyToDiscussionID = null);
    }

    /// <summary>The <c>NoteStates</c> query's variables and answer (the Swift method's local types).</summary>
    private static class NoteStatesJson
    {
        internal sealed record Variables(
            [property: JsonPropertyName("projectPath")] string ProjectPath,
            [property: JsonPropertyName("iid")] string Iid,
            [property: JsonPropertyName("after")] string? After);

        internal sealed record Answer([property: JsonPropertyName("project")] Project? Project = null);

        internal sealed record Project(
            [property: JsonPropertyName("mergeRequest")] Item? MergeRequest = null,
            [property: JsonPropertyName("issue")] Item? Issue = null);

        internal sealed record Item(
            [property: JsonPropertyName("discussions")] Page Discussions,
            [property: JsonPropertyName("id")] string? Id = null,
            [property: JsonPropertyName("awardEmoji")] Awards? AwardEmoji = null);

        internal sealed record Page(
            [property: JsonPropertyName("nodes")] IReadOnlyList<Discussion> Nodes,
            [property: JsonPropertyName("pageInfo")] PageInfo PageInfo);

        internal sealed record PageInfo(
            [property: JsonPropertyName("hasNextPage")] bool HasNextPage,
            [property: JsonPropertyName("endCursor")] string? EndCursor = null);

        internal sealed record Discussion(
            [property: JsonPropertyName("id")] string Id,
            [property: JsonPropertyName("notes")] Notes Notes,
            [property: JsonPropertyName("resolved")] bool? Resolved = null,
            [property: JsonPropertyName("resolvedAt")] string? ResolvedAt = null,
            [property: JsonPropertyName("resolvedBy")] Resolver? ResolvedBy = null);

        internal sealed record Resolver(
            [property: JsonPropertyName("id")] string Id,
            [property: JsonPropertyName("username")] string Username,
            [property: JsonPropertyName("name")] string? Name = null,
            [property: JsonPropertyName("avatarUrl")] string? AvatarUrl = null,
            [property: JsonPropertyName("webUrl")] string? WebUrl = null);

        internal sealed record Notes([property: JsonPropertyName("nodes")] IReadOnlyList<Note> Nodes);

        internal sealed record Note(
            [property: JsonPropertyName("id")] string Id,
            [property: JsonPropertyName("userPermissions")] Permissions? UserPermissions = null,
            [property: JsonPropertyName("awardEmoji")] Awards? AwardEmoji = null,
            [property: JsonPropertyName("systemNoteIconName")] string? SystemNoteIconName = null,
            [property: JsonPropertyName("systemNoteMetadata")] Metadata? SystemNoteMetadata = null);

        internal sealed record Metadata([property: JsonPropertyName("action")] string? Action = null);

        internal sealed record Permissions(
            [property: JsonPropertyName("adminNote")] bool? AdminNote = null,
            [property: JsonPropertyName("resolveNote")] bool? ResolveNote = null);

        internal sealed record Awards([property: JsonPropertyName("nodes")] IReadOnlyList<Award> Nodes);

        internal sealed record Award(
            [property: JsonPropertyName("name")] string Name,
            [property: JsonPropertyName("user")] User? User = null);

        internal sealed record User([property: JsonPropertyName("id")] string Id);
    }
}
