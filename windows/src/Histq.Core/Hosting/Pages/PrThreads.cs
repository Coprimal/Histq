// A pull request page's review threads (PrThreads), its changed files with their threads (PrFile), its reviewers
// (PrReviewer), and the general-thread model the page's comment actions use: the comment and reaction targets, the
// placeholder ids, what a page offers on its comments (PrGeneralOptions), a comment action (PrGeneralAction) and the
// optimistic patches of comments and threads (PrTimeline). No HTML here: the Conversation's page is built from these
// (PrTimelineHtml.cs).
//
// Ported from PRDetailView.swift at 76522de (PRFile 40, PRReviewer 102, PRThreads 117-209, the HostedReviewThread
// extension 210, the threads join and reviewers of PullRequestDetailModel 2245-2445) and PRTimelineView.swift at 76522de
// (PRPlaceholderID 104, PRReactionTarget 122, PRCommentTarget 169, PRQuoteTarget 252, PRCommentSuggestion 280,
// PRCommentHide 315, PRHiddenReason 336, PRGeneralOptions 386, PRGeneralAction 474-604, PRTimeline.associationRoles 1569,
// patched/toggled 1627-1808), and GitLabClient.swift at 76522de (`hunk` 1811-1843, which the page's hunk cut uses; phase
// 11's GitLab client reuses PrThreads.Hunk). How the Swift types map:
// - Ids are long (the Swift Int); the Swift OptionSet and enums with payloads are a [Flags] enum and abstract records
//   with nested sealed records.
// - The targets' failable inits that decide a comment's menu (PRCommentTarget.init?, PRReactionTarget.init?,
//   PRCommentSuggestion.init?, PRCommentHide.init?) are the static `For` factories, which return null where Swift's
//   init fails; PRReactionTarget.chipsWidth is ChipsWidth. The page builder (PrTimelineHtml.cs) calls them.
// - "now" (an optimistic comment's date) is passed in: the page model's injected clock.
// - Loadable is the App-wide Swift Loadable (Loadable.swift), declared in PullRequestPage.cs.
using System.Globalization;

namespace Histq.Core;

/// <summary>A changed file of the pull request (<see cref="Change"/> its row's letter and paths) and the review threads
/// on it (joined by path, <see cref="PullRequestPage.Joined"/>), oldest first.</summary>
public sealed record PrFile(HostedPullRequestFile File, FileChange Change)
{
    public IReadOnlyList<HostedReviewThread> Threads { get; init; } = [];

    public string Id => File.Filename;

    /// <summary>The file with its row's change letter from the host's status (A, D, R, C, else M).</summary>
    public static PrFile From(HostedPullRequestFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        var letter = file.Status switch
        {
            "added" => 'A',
            "removed" => 'D',
            "renamed" => 'R',
            "copied" => 'C',
            _ => 'M',
        };
        return new(file, FileChange.FromLetter(letter, file.Filename, file.PreviousFilename));
    }
}

/// <summary>A reviewer and where their review stands: requested (<paramref name="State"/> null, no review yet), or
/// their latest review's state. <paramref name="UserID"/> and <paramref name="AvatarURL"/> are the account's, for its
/// avatar.</summary>
public sealed record PrReviewer(string Login, long? UserID, string? AvatarURL, string? State)
{
    public string Id => Login;

    /// <summary>The requested reviewers, then everyone who reviewed with their latest state (a later comment-only
    /// review does not hide an approval or a change request, as on GitHub).</summary>
    public static IReadOnlyList<PrReviewer> Of(HostedPullRequest pull, IReadOnlyList<HostedReview> reviews)
    {
        ArgumentNullException.ThrowIfNull(pull);
        ArgumentNullException.ThrowIfNull(reviews);
        var latest = new Dictionary<string, string>(StringComparer.Ordinal);
        var order = new List<HostedUser>();
        foreach (var review in reviews)
        {
            if (review.State == "PENDING" || review.User is not { } user)
                continue;
            if (!latest.ContainsKey(user.Login))
                order.Add(user);
            if (review.State != "COMMENTED" || !latest.ContainsKey(user.Login))
                latest[user.Login] = review.State;
        }

        var requested = (pull.RequestedReviewers ?? []).Where(user => !latest.ContainsKey(user.Login));
        return
        [
            .. requested.Select(user => new PrReviewer(user.Login, user.Id, user.AvatarURL, null)),
            .. order.Select(user => new PrReviewer(user.Login, user.Id, user.AvatarURL, latest[user.Login])),
        ];
    }
}

/// <summary>
/// The pull request's review threads, grouped by <see cref="HostedReviewThread.Group"/>: their comments come from REST
/// and only whether each is resolved from GraphQL, so a GraphQL failure, or states that join no thread, leave the
/// threads without a state and say why.
/// </summary>
/// <param name="ByReview">The threads of each review (its id), each review's oldest root first.</param>
/// <param name="ReplyOnlyReviewIDs">The reviews that only hold replies to other reviews' threads: GitHub hides them
/// from the timeline.</param>
/// <param name="Unattached">The threads whose root has no review, shown in the timeline at their first comment's
/// time.</param>
/// <param name="ResolveUnavailable">Why resolving is unavailable: the GraphQL load failed, or its states joined none of
/// the threads. Null when the states loaded and joined, even only some of the threads, or when there are no
/// threads.</param>
/// <param name="StatesFailed">The GraphQL load failed, which <paramref name="ResolveUnavailable"/> alone does not tell
/// from states that joined nothing.</param>
public sealed record PrThreads(
    IReadOnlyDictionary<long, IReadOnlyList<HostedReviewThread>> ByReview, IReadOnlySet<long> ReplyOnlyReviewIDs,
    IReadOnlyList<HostedReviewThread> Unattached, string? ResolveUnavailable, bool StatesFailed)
{
    /// <summary>Every thread in one stable order: by review id, each review's own order, then the unattached
    /// ones.</summary>
    public IReadOnlyList<HostedReviewThread> All =>
        [.. ByReview.Keys.Order().SelectMany(key => ByReview[key]), .. Unattached];

    /// <summary>The same threads with suggestion <paramref name="id"/> of comment <paramref name="commentID"/> applied
    /// (no longer appliable).</summary>
    public PrThreads ApplyingSuggestion(long id, long commentID) => Mapped(thread => thread with
    {
        Comments =
        [
            .. thread.Comments.Select(comment => comment.Id != commentID ? comment : comment with
            {
                Suggestions =
                [
                    .. comment.Suggestions.Select(suggestion => suggestion.Id != id ? suggestion
                        : suggestion with { Applied = true, Appliable = false }),
                ],
            }),
        ],
    });

    /// <summary>The same threads with <paramref name="reply"/> at the end of thread <paramref name="rootID"/>: an
    /// optimistic reply, until the reload.</summary>
    public PrThreads Replying(HostedReviewComment reply, long rootID) =>
        Mapped(thread => thread.Id != rootID ? thread : thread with { Comments = [.. thread.Comments, reply] });

    /// <summary>
    /// The same threads, each one that <c>AwaitsHunk</c> (GitLab, Bitbucket Cloud and Data Center send none) with the
    /// hunk cut from its file's patch in <paramref name="files"/> (<see cref="Hunk"/>, up to its root's line), on every
    /// comment as those hosts' reads used to set it; a line no longer in the diff keeps none. Null when none was cut.
    /// </summary>
    public PrThreads? CuttingHunks(IReadOnlyList<PrFile> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        var patches = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            if (file.File.Patch is { } patch)
                patches.TryAdd(file.Id, patch);
        }

        var cut = false;
        var threads = Mapped(thread =>
        {
            if (!thread.AwaitsHunk || thread.Comments.FirstOrDefault()?.Line is not { } line
                || !patches.TryGetValue(thread.Path, out var patch)
                || Hunk(patch, thread.Side ?? "RIGHT", line) is not { } hunk)
            {
                return thread;
            }

            cut = true;
            return thread with
            {
                DiffHunk = hunk,
                Comments = [.. thread.Comments.Select(comment => comment with { DiffHunk = hunk })],
            };
        });
        return cut ? threads : null;
    }

    /// <summary>The same threads without their pending comments (a thread of only pending ones goes).</summary>
    public PrThreads WithoutPending => Mapped(thread =>
    {
        var published = thread.Comments.Where(comment => !comment.IsPending).ToList();
        return published.Count == 0 ? null : thread with { Comments = published };
    });

    /// <summary>Each thread through <paramref name="map"/> (null drops it); a review left without threads is dropped
    /// with <paramref name="dropsEmptyReviews"/>, else kept with none (the Swift <c>mapValues</c>).</summary>
    internal PrThreads Mapped(Func<HostedReviewThread, HostedReviewThread?> map, bool dropsEmptyReviews = false)
    {
        var byReview = new Dictionary<long, IReadOnlyList<HostedReviewThread>>();
        foreach (var (review, threads) in ByReview)
        {
            var mapped = threads.Select(map).OfType<HostedReviewThread>().ToList();
            if (!dropsEmptyReviews || mapped.Count > 0)
                byReview[review] = mapped;
        }

        return this with { ByReview = byReview, Unattached = [.. Unattached.Select(map).OfType<HostedReviewThread>()] };
    }

    /// <summary>
    /// Joins the threads' comments (REST) and states (GraphQL): without the comments there are no threads, so their
    /// failure is the part's; without the states the threads still show, only resolving is unavailable. States that
    /// loaded but joined none of the threads make it unavailable too, with a reason (<paramref name="hostName"/>'s),
    /// instead of Resolve going missing without one.
    /// </summary>
    public static Loadable<PrThreads> From(
        Loadable<IReadOnlyList<HostedReviewComment>> comments, Loadable<IReadOnlyList<HostedReviewThreadState>> states,
        string hostName)
    {
        ArgumentNullException.ThrowIfNull(comments);
        ArgumentNullException.ThrowIfNull(states);
        switch (comments.State)
        {
            case LoadableState.Loaded:
                var grouped = HostedReviewThread.Group(comments.Value!, states.Value ?? []);
                string? unavailable = null;
                var failed = false;
                if (states.State == LoadableState.Failed)
                {
                    unavailable = states.Message;
                    failed = true;
                }
                else if (states.Value is not null)
                {
                    var all = grouped.ThreadsByReview.Values.SelectMany(threads => threads)
                        .Concat(grouped.Unattached).ToList();
                    if (all.Count > 0 && all.All(thread => thread.State is null))
                        unavailable = $"{hostName} did not say which conversations these comments belong to.";
                }

                return Loadable<PrThreads>.Loaded(new(
                    grouped.ThreadsByReview, grouped.ReplyOnlyReviewIDs, grouped.Unattached, unavailable, failed));
            case LoadableState.Failed:
                return Loadable<PrThreads>.Failed(comments.Message!);
            default:
                return Loadable<PrThreads>.Idle;
        }
    }

    /// <summary>
    /// The threads of <paramref name="published"/> comments and their <paramref name="states"/>, the
    /// <paramref name="pending"/> review's comments joined in. A pending review's comments never show as published,
    /// even where its read failed or is not made: a host that lists them with the others (and its PENDING review in
    /// <paramref name="reviews"/>) has them left out here.
    /// </summary>
    public static Loadable<PrThreads> From(
        Loadable<IReadOnlyList<HostedReviewComment>> published, Loadable<IReadOnlyList<HostedReviewThreadState>> states,
        IReadOnlyList<HostedReview> reviews, HostedPendingReview? pending, string hostName)
    {
        ArgumentNullException.ThrowIfNull(published);
        ArgumentNullException.ThrowIfNull(reviews);
        if (published.State == LoadableState.Loaded)
        {
            var pendingIDs = reviews.Where(review => review.State == "PENDING").Select(review => review.Id).ToHashSet();
            var kept = published.Value!
                .Where(comment => comment.PullRequestReviewID is not { } review || !pendingIDs.Contains(review))
                .ToList();
            published = Loadable<IReadOnlyList<HostedReviewComment>>.Loaded(pending?.Merged(kept) ?? kept);
        }

        return From(published, states, hostName);
    }

    /// <summary>
    /// The lines of <paramref name="patch"/> from the hunk header (<c>@@</c>) of the hunk holding
    /// <paramref name="line"/> on <paramref name="side"/> (<c>LEFT</c>: the old file, else the new one) down to that
    /// line: the excerpt GitHub's <c>diff_hunk</c> gives. Null when no hunk holds it. (GitLabClient.swift's
    /// <c>hunk</c>.)
    /// </summary>
    public static string? Hunk(string patch, string side, int line)
    {
        ArgumentNullException.ThrowIfNull(patch);
        var lines = patch.Split('\n');
        int? start = null;
        int old = 0, @new = 0;
        for (var index = 0; index < lines.Length; index++)
        {
            var text = lines[index];
            if (text.StartsWith("@@", StringComparison.Ordinal))
            {
                var numbers = HunkStarts(text);
                start = numbers is null ? null : index;
                (old, @new) = numbers ?? (0, 0);
                continue;
            }

            if (start is not { } first)
                continue;
            var isOld = !text.StartsWith('+') && !text.StartsWith('\\');
            var isNew = !text.StartsWith('-') && !text.StartsWith('\\');
            if ((side == "LEFT" && isOld && old == line) || (side != "LEFT" && isNew && @new == line))
                return string.Join('\n', lines[first..(index + 1)]);
            if (isOld)
                old++;
            if (isNew)
                @new++;
        }

        return null;
    }

    /// <summary>The old and new start lines of a <c>@@ -a[,b] +c[,d] @@</c> header.</summary>
    private static (int Old, int New)? HunkStarts(string header)
    {
        var fields = header.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 3 || !fields[1].StartsWith('-') || !fields[2].StartsWith('+'))
            return null;
        static int? Number(string field)
        {
            var text = field[1..];
            var comma = text.IndexOf(',', StringComparison.Ordinal);
            if (comma >= 0)
                text = text[..comma];
            return int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value)
                ? value
                : null;
        }

        return Number(fields[1]) is { } old && Number(fields[2]) is { } @new ? (old, @new) : null;
    }
}

/// <summary>What the page model asks of a review thread.</summary>
public static class PrThreadRules
{
    extension(HostedReviewThread thread)
    {
        /// <summary>A published thread on a line of the current diff without its hunk yet: the page cuts it from the
        /// Files part (<see cref="PrThreads.CuttingHunks"/>). A pending (draft) one never had one on these hosts and
        /// gets none.</summary>
        public bool AwaitsHunk =>
            thread.DiffHunk is null && thread.Comments.FirstOrDefault() is { } first && first.Line is not null
            && !first.IsPending;
    }
}

/// <summary>
/// The id bands of what the host has not given its own id yet. Optimistic comments and threads count up from
/// <see cref="Base"/> (the page model's optimistic ids): no menu, reactions or reply row on them until the reload brings
/// the host's. A pending review's comments (<see cref="HostedPendingReview.IdBase"/>, the band just below) are treated
/// the same by <see cref="IsPlaceholder"/> (Files changed's rows); the Conversation page tells the two apart
/// (<see cref="IsOptimistic"/>, <see cref="IsPending"/>).
/// </summary>
public static class PrPlaceholderID
{
    public const long Base = 1L << 62;

    public static bool IsPlaceholder(long id) => id >= HostedPendingReview.IdBase;

    /// <summary>What the host has not answered yet: an optimistic comment or thread.</summary>
    public static bool IsOptimistic(long id) => id >= Base;

    /// <summary>A comment or thread of the viewer's pending review.</summary>
    public static bool IsPending(long id) => HostedPendingReview.IsPending(id);
}

/// <summary>A comment's reactions on the page, where the host has reactions: the comment (its id space, id and host
/// key), its <paramref name="Reactions"/>, and its author's login (for the screen reader).</summary>
public sealed record PrReactionTarget(
    HostedCommentKind Kind, long Id, string? HostKey, IReadOnlyList<HostedReaction> Reactions, string Author)
{
    /// <summary><see cref="PrCommentTarget.Key"/>'s format: <c>g&lt;id&gt;</c> or <c>r&lt;id&gt;</c>.</summary>
    public string Key => $"{(Kind == HostedCommentKind.General ? "g" : "r")}{Id.ToString(CultureInfo.InvariantCulture)}";

    public HostedCommentRef Ref => new(Kind, Id, HostKey);

    /// <summary>Whether the page has a chip row for it.</summary>
    public bool HasRow => RowOf(Reactions);

    /// <summary>A comment of the viewer's pending review: its reaction goes by its node id (GitHub's GraphQL), as every
    /// one.</summary>
    public bool IsPending => Kind == HostedCommentKind.Review && PrPlaceholderID.IsPending(Id);

    /// <summary>Whether <paramref name="reactions"/> make a chip row (one has a count).</summary>
    public static bool RowOf(IReadOnlyList<HostedReaction> reactions) => reactions.Any(reaction => reaction.Count > 0);

    /// <summary>The width of the chips of <paramref name="reactions"/> in a header
    /// (<see cref="PrGeneralOptions.ReactionsInHeader"/>), a little more than the chips take (7 pt padding each side,
    /// the emoji, 4 pt, about 7 pt a digit) with 6 pt between them: the row sits at the slot's trailing edge.</summary>
    public static int ChipsWidth(IReadOnlyList<HostedReaction> reactions)
    {
        ArgumentNullException.ThrowIfNull(reactions);
        var shown = reactions.Where(reaction => reaction.Count > 0).ToList();
        if (shown.Count == 0)
            return 0;
        return shown.Sum(reaction => 36 + (7 * reaction.Count.ToString(CultureInfo.InvariantCulture).Length))
            + (6 * (shown.Count - 1));
    }

    /// <summary>The comment's reactions when <paramref name="options"/> offer reactions; null otherwise, for an
    /// optimistic comment, and for a pending one unless <paramref name="options"/> give pending comments their chrome
    /// and the host lets the viewer react to it (<paramref name="canReact"/>, <see cref="HostedReviewComment.ViewerCanReact"/>:
    /// GitHub's pending comments yes, GitLab's drafts no).</summary>
    public static PrReactionTarget? For(
        HostedCommentKind kind, long id, string? hostKey, IReadOnlyList<HostedReaction> reactions, HostedUser? user,
        bool? canReact, PrGeneralOptions options)
    {
        ArgumentNullException.ThrowIfNull(reactions);
        ArgumentNullException.ThrowIfNull(options);
        if (options.Reactions.Count == 0 || PrPlaceholderID.IsOptimistic(id))
            return null;
        if (PrPlaceholderID.IsPending(id) && !(options.PendingComments && canReact == true))
            return null;
        return new(kind, id, hostKey, reactions, user?.Login ?? "ghost");
    }

    public bool Equals(PrReactionTarget? other) =>
        other is not null && Kind == other.Kind && Id == other.Id && HostKey == other.HostKey
        && Reactions.SequenceEqual(other.Reactions) && Author == other.Author;

    public override int GetHashCode() => HashCode.Combine(Kind, Id, HostKey);
}

/// <summary>
/// A comment the viewer may edit or delete on the page (the host's <c>EditComments</c>/<c>DeleteComments</c> and the
/// comment's own rights), or quote in a reply (<see cref="Quote"/>): it has a menu in its header and an in-place editor.
/// <see cref="Body"/> is the raw markdown the editor starts from; <see cref="Author"/> its author's login.
/// </summary>
public sealed record PrCommentTarget(
    HostedCommentKind Kind, long Id, string? HostKey, string Body, string Author, bool CanEdit, bool CanDelete,
    PrQuoteTarget? Quote = null)
{
    /// <summary>What the menu offers on the comment's suggested change; null: nothing.</summary>
    public PrCommentSuggestion? Suggestion { get; init; }

    /// <summary>Apply suggestion is a button under the body with "Add suggestion to batch", not in the menu.</summary>
    public bool SuggestionButtons { get; init; }

    /// <summary>Hide (with a reason) or Unhide in the menu; null: neither.</summary>
    public PrCommentHide? Hide { get; init; }

    /// <summary>The item's own description, not a comment (<see cref="Description"/>): Edit only, saved with
    /// <c>EditDescriptionAsync</c>.</summary>
    public bool IsDescription { get; init; }

    /// <summary>Copy Markdown in the menu: the raw <see cref="Body"/> to the clipboard.</summary>
    public bool CopyMarkdown { get; init; }

    /// <summary><c>g&lt;id&gt;</c> for a general comment, <c>r&lt;id&gt;</c> for a review comment: the two id spaces
    /// apart, as the page's slot ids are; <c>d</c> for the description.</summary>
    public string Key => IsDescription ? "d"
        : $"{(Kind == HostedCommentKind.General ? "g" : "r")}{Id.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>What its Edit says it edits, for help and the screen reader.</summary>
    public string Subject => IsDescription ? "the description" : $"{Author}'s comment";

    public HostedCommentRef Ref => new(Kind, Id, HostKey);

    /// <summary>A comment of the viewer's pending review: Edit and Delete go through the host's pending calls
    /// (<c>EditPendingCommentAsync</c>, <c>DeletePendingCommentAsync</c>), never the comment endpoints.</summary>
    public bool IsPending => Kind == HostedCommentKind.Review && !IsDescription && PrPlaceholderID.IsPending(Id);

    /// <summary>What <paramref name="options"/> offer on a comment with these rights, quoted into
    /// <paramref name="quote"/> (null: the viewer cannot reply to it), with <paramref name="suggestion"/> on its
    /// suggested change and <paramref name="hide"/> on hiding it; null when neither Edit, Delete, Quote reply, Copy
    /// Markdown, a suggestion's item nor Hide or Unhide. A comment without text has no Quote reply or Copy Markdown. An
    /// optimistic comment has none, nor a pending one unless <paramref name="options"/> give pending comments their
    /// chrome.</summary>
    public static PrCommentTarget? For(
        HostedCommentKind kind, long id, string? hostKey, string? body, HostedUser? user, bool canEdit, bool canDelete,
        PrGeneralOptions options, PrQuoteTarget? quote = null, PrCommentSuggestion? suggestion = null,
        PrCommentHide? hide = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (PrPlaceholderID.IsOptimistic(id) || (!options.PendingComments && PrPlaceholderID.IsPending(id)))
            return null;
        var edit = options.Edit && canEdit;
        var delete = options.Delete && canDelete;
        var hasText = !string.IsNullOrWhiteSpace(body);
        var quoted = options.Quote && hasText ? quote : null;
        var copy = options.CopyMarkdown && hasText;
        if (!(edit || delete || quoted is not null || copy || suggestion is not null || hide is not null))
            return null;
        return new(kind, id, hostKey, body ?? "", user?.Login ?? "ghost", edit, delete, quoted)
        {
            CopyMarkdown = copy,
            Suggestion = suggestion,
            Hide = hide,
        };
    }

    /// <summary>The description of an item by <paramref name="user"/>, edited from its raw markdown
    /// <paramref name="body"/> (the host's, never its HTML).</summary>
    public static PrCommentTarget Description(string? body, HostedUser? user) =>
        new(HostedCommentKind.General, 0, null, body ?? "", user?.Login ?? "ghost", true, false)
        {
            IsDescription = true,
        };
}

/// <summary>Where a comment's Quote reply puts its text: its review thread's reply box, its general thread's, or the
/// page's comment box.</summary>
public abstract record PrQuoteTarget
{
    private PrQuoteTarget()
    {
    }

    public sealed record Thread(long Id) : PrQuoteTarget;

    public sealed record General(long Root) : PrQuoteTarget;

    public sealed record Composer : PrQuoteTarget;

    /// <summary>The box's key in <see cref="PullRequestPage.QuoteFocus"/>: its slot id, or <c>composer</c>.</summary>
    public string FocusKey => this switch
    {
        Thread thread => $"reply-{thread.Id.ToString(CultureInfo.InvariantCulture)}",
        General general => $"greply-{general.Root.ToString(CultureInfo.InvariantCulture)}",
        _ => "composer",
    };

    /// <summary><paramref name="draft"/> with <paramref name="body"/> (the comment's raw markdown) quoted after it:
    /// <c>&gt; </c> before every line (<c>&gt;</c> alone on an empty one), then a blank line for the reply; after a
    /// blank line when <paramref name="draft"/> has text.</summary>
    public static string Appending(string body, string draft)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(draft);
        var lines = body.Trim('\n', '\r').ReplaceLineEndings("\n").Split('\n');
        var quoted = string.Join('\n', lines.Select(line => line.Length == 0 ? ">" : "> " + line)) + "\n\n";
        var kept = string.IsNullOrWhiteSpace(draft) ? "" : draft.TrimEnd() + "\n\n";
        return kept + quoted;
    }
}

/// <summary>What a review comment's menu offers on its suggested change: Apply suggestion on the host's suggestion
/// <c>Id</c> (GitLab's apply endpoint), or "Apply on &lt;host&gt;", which opens the comment's page <c>Url</c>.</summary>
public abstract record PrCommentSuggestion
{
    private PrCommentSuggestion()
    {
    }

    public sealed record Apply(long Id) : PrCommentSuggestion;

    public sealed record Open(string Url) : PrCommentSuggestion;

    /// <summary>What <paramref name="options"/> offer on <paramref name="comment"/>: Apply suggestion on its first
    /// appliable, unapplied suggestion, or Apply on &lt;host&gt; on a comment whose raw body holds a suggestion block
    /// and that has a page; null otherwise. Windows: Apply only on one that shows as the host will commit it
    /// (SuggestionGate.MayApply); a comment whose appliable, unapplied suggestions all fail offers Apply on
    /// &lt;host&gt; on its https page instead, else nothing.</summary>
    public static PrCommentSuggestion? For(HostedReviewComment comment, PrGeneralOptions options)
    {
        ArgumentNullException.ThrowIfNull(comment);
        ArgumentNullException.ThrowIfNull(options);
        switch (options.Suggestions)
        {
            case PrSuggestionMenu.Apply:
                var open = Enumerable.Range(0, comment.Suggestions.Count)
                    .Where(index => comment.Suggestions[index] is { Appliable: true, Applied: false })
                    .ToList();
                if (open.Count == 0)
                    return null;
                foreach (var index in open)
                {
                    if (SuggestionGate.MayApply(comment, index))
                        return new Apply(comment.Suggestions[index].Id);
                }

                return Uri.TryCreate(comment.HtmlURL, UriKind.Absolute, out var page) && page.Scheme == Uri.UriSchemeHttps
                    ? new Open(comment.HtmlURL!)
                    : null;
            case PrSuggestionMenu.Open:
                return comment.HtmlURL is { } url && comment.Body is { } body && MarkdownHtml.Suggestions(body).Count > 0
                    ? new Open(url)
                    : null;
            default:
                return null;
        }
    }

    /// <summary>Whether <paramref name="options"/> show <paramref name="comment"/>'s suggestions as applied (an
    /// "Applied" capsule in its header): every one the host lists is.</summary>
    public static bool IsApplied(HostedReviewComment comment, PrGeneralOptions options)
    {
        ArgumentNullException.ThrowIfNull(comment);
        ArgumentNullException.ThrowIfNull(options);
        return options.Suggestions == PrSuggestionMenu.Apply && comment.Suggestions.Count > 0
            && comment.Suggestions.All(suggestion => suggestion.Applied);
    }
}

/// <summary>What a comment's menu offers on hiding it on the host for everyone: Hide with one of the host's reasons, or
/// Unhide.</summary>
public abstract record PrCommentHide
{
    private PrCommentHide()
    {
    }

    public sealed record Hide(IReadOnlyList<string> Reasons) : PrCommentHide
    {
        public bool Equals(Hide? other) => other is not null && Reasons.SequenceEqual(other.Reasons);

        public override int GetHashCode() => Reasons.Count;
    }

    public sealed record Unhide : PrCommentHide;

    /// <summary>What <paramref name="options"/> offer on a comment hidden or not (<paramref name="isMinimized"/>) with
    /// these rights: Unhide on a hidden one, Hide with the host's reasons on a shown one; null without hiding (another
    /// host, <see cref="PrPageLayout.Default"/>) or without the right.</summary>
    public static PrCommentHide? For(bool isMinimized, bool canMinimize, bool canUnminimize, PrGeneralOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.HideReasons.Count == 0)
            return null;
        if (isMinimized)
            return canUnminimize ? new Unhide() : null;
        return canMinimize ? new Hide(options.HideReasons) : null;
    }
}

/// <summary>The words of a hidden comment's reason, read back (<see cref="HostedComment.MinimizedReason"/>: GitHub's
/// <c>outdated</c>, <c>off-topic</c>, <c>low-quality</c>...) or offered by Hide (GitHub's <c>OUTDATED</c>,
/// <c>LOW_QUALITY</c>...), from a fixed table: the host's string itself never reaches the page or a menu.</summary>
public static class PrHiddenReason
{
    private static readonly Dictionary<string, string> Table = new(StringComparer.Ordinal)
    {
        ["abuse"] = "abuse",
        ["off-topic"] = "off-topic",
        ["outdated"] = "outdated",
        ["resolved"] = "resolved",
        ["duplicate"] = "duplicate",
        ["spam"] = "spam",
        ["low-quality"] = "low quality",
    };

    /// <summary>A host value in the read-back form: lowercase, <c>-</c> for <c>_</c> (<c>OFF_TOPIC</c> is
    /// <c>off-topic</c>).</summary>
    public static string ReadBack(string reason) =>
        reason.ToLowerInvariant().Replace('_', '-');

    /// <summary>"outdated", "low quality"; null for no reason or one outside the table.</summary>
    public static string? Words(string? reason) =>
        reason is not null && Table.TryGetValue(ReadBack(reason), out var words) ? words : null;

    /// <summary>The page's header line: "This comment was hidden as outdated", or "This comment was hidden" without
    /// known words.</summary>
    public static string Sentence(string? reason) =>
        Words(reason) is { } words ? $"This comment was hidden as {words}" : "This comment was hidden";

    /// <summary>Files changed's note after the author: "hidden as outdated", or "hidden".</summary>
    public static string Note(string? reason) => Words(reason) is { } words ? $"hidden as {words}" : "hidden";

    /// <summary>Hide's menu item for a reason: "Outdated", "Low quality"; null outside the table (not
    /// offered).</summary>
    public static string? Title(string reason) =>
        Words(reason) is { } words ? char.ToUpperInvariant(words[0]) + words[1..] : null;
}

/// <summary>What a page offers on suggested changes (<see cref="PrGeneralOptions.Suggestions"/>): applying them through
/// the API, or only opening the comment on the host.</summary>
public enum PrSuggestionMenu
{
    Apply,
    Open,
}

/// <summary>
/// What a page offers on its general threads (the host's <c>GeneralReplies</c> and <c>ResolveGeneralThreads</c>), the
/// resolved ones the user expanded or collapsed (<see cref="Expanded"/>, by root comment id), and on every comment (the
/// host's <c>EditComments</c> and <c>DeleteComments</c>, and its reaction kinds where it has <c>Reactions</c>). None by
/// default; <see cref="For"/> is what a client offers.
/// </summary>
public sealed record PrGeneralOptions
{
    public bool Replies { get; init; }

    public bool Resolve { get; init; }

    public IReadOnlyDictionary<long, bool> Expanded { get; init; } = new Dictionary<long, bool>();

    public bool Edit { get; init; }

    public bool Delete { get; init; }

    /// <summary>The kinds the viewer may add, in the host's order; empty without reactions (no reaction row at
    /// all).</summary>
    public IReadOnlyList<string> Reactions { get; init; } = [];

    /// <summary>Quote reply on every comment the viewer may reply to (a host-like layout, never
    /// <see cref="PrPageLayout.Default"/>).</summary>
    public bool Quote { get; init; }

    /// <summary>Edit on the description, where the viewer may: the host's <c>EditDescription</c> on a host-like
    /// layout.</summary>
    public bool EditDescription { get; init; }

    /// <summary>The suggested changes' menu item and "Applied" capsule; null: none.</summary>
    public PrSuggestionMenu? Suggestions { get; init; }

    /// <summary>The reasons Hide offers; empty: no Hide or Unhide.</summary>
    public IReadOnlyList<string> HideReasons { get; init; } = [];

    /// <summary>Each reply row's buttons on a line of their own under its box (a host-like layout).</summary>
    public bool StackedReplies { get; init; }

    /// <summary>A comment whose menu would hold Edit alone gets the Edit pencil instead (a host-like layout).</summary>
    public bool EditAloneAsIcon { get; init; }

    /// <summary>A comment's reaction chips sit in its header, before the add button (a host-like layout).</summary>
    public bool ReactionsInHeader { get; init; }

    /// <summary>Apply suggestion and "Add suggestion to batch" as buttons under a comment's body (where the host applies
    /// them).</summary>
    public bool SuggestionButtons { get; init; }

    /// <summary>Copy Markdown in each comment's menu (a host-like layout with a menu, never Azure DevOps's
    /// icons).</summary>
    public bool CopyMarkdown { get; init; }

    /// <summary>The viewer's pending comments get the others' chrome, through the host's pending calls
    /// (<c>EditPendingComments</c>).</summary>
    public bool PendingComments { get; init; }

    /// <summary>A thread of the pending review gets its reply row, the reply going into the pending review (GitHub's
    /// <c>RoutesThroughPendingReview</c>).</summary>
    public bool PendingReplies { get; init; }

    /// <summary>The threads the viewer started in their pending review come first (a host-like layout).</summary>
    public bool PendingFirst { get; init; }

    /// <summary>What <paramref name="client"/> offers, with <paramref name="expanded"/>.</summary>
    public static PrGeneralOptions For(IHostingProvider client, IReadOnlyDictionary<long, bool> expanded)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(expanded);
        var capabilities = client.Capabilities;
        bool Has(HostingCapabilities capability) => (capabilities & capability) == capability;
        var layout = PrPageLayout.For(client.Kind);
        var hostLike = !layout.Equals(PrPageLayout.Default);
        var options = new PrGeneralOptions
        {
            Replies = Has(HostingCapabilities.GeneralReplies),
            Resolve = Has(HostingCapabilities.ResolveGeneralThreads),
            Expanded = expanded,
            Edit = Has(HostingCapabilities.EditComments),
            Delete = Has(HostingCapabilities.DeleteComments),
            Reactions = Has(HostingCapabilities.Reactions) ? client.ReactionKinds : [],
            Quote = hostLike,
            EditDescription = Has(HostingCapabilities.EditDescription) && hostLike,
        };
        if (!hostLike)
            return options;
        var pendingComments = Has(HostingCapabilities.EditPendingComments);
        var suggestions = Has(HostingCapabilities.ApplySuggestions) ? PrSuggestionMenu.Apply
            : Has(HostingCapabilities.Suggestions) ? PrSuggestionMenu.Open
            : (PrSuggestionMenu?)null;
        return options with
        {
            StackedReplies = true,
            EditAloneAsIcon = true,
            ReactionsInHeader = true,
            CopyMarkdown = !layout.HeaderDelete,
            PendingComments = pendingComments,
            PendingReplies = pendingComments && client.RoutesThroughPendingReview,
            PendingFirst = true,
            Suggestions = suggestions,
            HideReasons = Has(HostingCapabilities.HideComments) ? client.HideReasons : [],
            SuggestionButtons = suggestions == PrSuggestionMenu.Apply,
        };
    }
}

/// <summary>
/// A comment action of the Conversation page, on a pull request or an issue: a general thread's reply or resolve, an
/// edit or delete of the viewer's own comment (general or inline), the viewer's reaction added to or removed from any
/// comment, or a comment hidden or shown again on the host.
/// </summary>
public abstract record PrGeneralAction
{
    private PrGeneralAction()
    {
    }

    /// <summary><paramref name="Root"/>: the thread's root comment, which the reply goes under.</summary>
    public sealed record Reply(HostedComment Root, string Body) : PrGeneralAction;

    public sealed record Resolve(HostedComment Root, bool Resolved) : PrGeneralAction;

    /// <summary><paramref name="Body"/>: the new raw markdown.</summary>
    public sealed record Edit(PrCommentTarget Target, string Body) : PrGeneralAction;

    public sealed record Delete(PrCommentTarget Target) : PrGeneralAction;

    /// <summary><paramref name="Kind"/>: the host's name of the reaction; <paramref name="Add"/> false removes the
    /// viewer's.</summary>
    public sealed record React(PrReactionTarget Target, string Kind, bool Add) : PrGeneralAction;

    /// <summary>Hides the comment on the host for everyone; <paramref name="Reason"/>: one of the host's.</summary>
    public sealed record Hide(PrCommentTarget Target, string Reason) : PrGeneralAction;

    public sealed record Unhide(PrCommentTarget Target) : PrGeneralAction;

    /// <summary>What the host's write takes: the root, a general comment, with its host key (GitLab's discussion id),
    /// or the edited, deleted or reacted comment.</summary>
    public HostedCommentRef Ref => this switch
    {
        Reply reply => new(HostedCommentKind.General, reply.Root.Id, reply.Root.HostKey),
        Resolve resolve => new(HostedCommentKind.General, resolve.Root.Id, resolve.Root.HostKey),
        Edit edit => edit.Target.Ref,
        Delete delete => delete.Target.Ref,
        React react => react.Target.Ref,
        Hide hide => hide.Target.Ref,
        Unhide unhide => unhide.Target.Ref,
        _ => throw new InvalidOperationException(),
    };

    public string ProgressTitle => this switch
    {
        Reply => "Replying…",
        Resolve resolve => resolve.Resolved ? "Resolving…" : "Unresolving…",
        Edit edit => edit.Target.IsDescription ? "Saving the description…" : "Saving the comment…",
        Delete => "Deleting the comment…",
        React react => react.Add ? "Adding the reaction…" : "Removing the reaction…",
        Hide => "Hiding the comment…",
        _ => "Unhiding the comment…",
    };

    public string FailureTitle => this switch
    {
        Reply => "The reply was not posted",
        Resolve resolve => resolve.Resolved ? "Resolve failed" : "Unresolve failed",
        Edit edit => edit.Target.IsDescription ? "The description was not saved" : "The comment was not saved",
        Delete => "The comment was not deleted",
        React react => react.Add ? "The reaction was not added" : "The reaction was not removed",
        Hide => "The comment was not hidden",
        _ => "The comment was not unhidden",
    };

    /// <summary>The failure's title when another item shows by the time it returns: it names
    /// <paramref name="number"/> (<c>#12</c>, <c>!12</c>).</summary>
    public string FailureTitleOf(string number) => this switch
    {
        Reply => $"The reply on {number} was not posted",
        Resolve resolve => resolve.Resolved ? $"Resolve on {number} failed" : $"Unresolve on {number} failed",
        Edit edit => edit.Target.IsDescription
            ? $"The description of {number} was not saved"
            : $"The comment on {number} was not saved",
        Delete => $"The comment on {number} was not deleted",
        React react => react.Add ? $"The reaction on {number} was not added" : $"The reaction on {number} was not removed",
        Hide => $"The comment on {number} was not hidden",
        _ => $"The comment on {number} was not unhidden",
    };

    /// <summary>The timing log's word (<c>content pr 1 action greply ok</c>).</summary>
    public string TimingName => this switch
    {
        Reply => "greply",
        Resolve resolve => resolve.Resolved ? "gresolve" : "gunresolve",
        Edit edit => edit.Target.IsDescription ? "edit-description" : edit.Target.IsPending ? "pending-edit" : "edit-save",
        Delete delete => delete.Target.IsPending ? "pending-delete" : "delete-confirm",
        React react => react.Target.IsPending ? "pending-react" : "react",
        Hide => "hide",
        _ => "unhide",
    };

    /// <summary>Runs it on <paramref name="item"/> through <paramref name="client"/>.</summary>
    public async Task RunAsync(
        IHostingProvider client, HostedItem item, HostedRepository repository,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        switch (this)
        {
            case Reply reply:
                await client.ReplyAsync(Ref, item, repository, reply.Body, cancellationToken).ConfigureAwait(false);
                break;
            case Resolve resolve:
                await client.SetGeneralThreadAsync(Ref, item, repository, resolve.Resolved, cancellationToken)
                    .ConfigureAwait(false);
                break;
            case Edit edit when edit.Target.IsDescription:
                await client.EditDescriptionAsync(item, repository, edit.Body, cancellationToken).ConfigureAwait(false);
                break;
            // A pending comment's own calls (GitHub's GraphQL by node id, GitLab's draft notes): its id is no comment id.
            case Edit edit when edit.Target.IsPending:
                await client.EditPendingCommentAsync(Ref, PullRequest(item), repository, edit.Body, cancellationToken)
                    .ConfigureAwait(false);
                break;
            case Delete delete when delete.Target.IsPending:
                await client.DeletePendingCommentAsync(Ref, PullRequest(item), repository, cancellationToken)
                    .ConfigureAwait(false);
                break;
            case Edit edit:
                await client.EditCommentAsync(Ref, item, repository, edit.Body, cancellationToken).ConfigureAwait(false);
                break;
            case Delete:
                await client.DeleteCommentAsync(Ref, item, repository, cancellationToken).ConfigureAwait(false);
                break;
            case React { Add: true } react:
                await client.AddReactionAsync(react.Kind, Ref, item, repository, cancellationToken).ConfigureAwait(false);
                break;
            case React react:
                await client.RemoveReactionAsync(react.Kind, Ref, item, repository, cancellationToken)
                    .ConfigureAwait(false);
                break;
            case Hide hide:
                await client.HideCommentAsync(Ref, item, repository, hide.Reason, cancellationToken).ConfigureAwait(false);
                break;
            case Unhide:
                await client.UnhideCommentAsync(Ref, item, repository, cancellationToken).ConfigureAwait(false);
                break;
        }
    }

    /// <summary>A pending comment's pull request number; an issue has no pending review.</summary>
    private static int PullRequest(HostedItem item) =>
        item is HostedItem.PullRequest pull
            ? pull.Number
            : throw HostingError.ValidationFailed("an issue has no pending review");

    /// <summary>
    /// <paramref name="message"/> (the error's text), and when GitHub refused a reaction, which permission a
    /// fine-grained token needs for it: Issues on a conversation comment, Pull requests on a review comment. The
    /// reaction is a GraphQL mutation, so the refusal may come as a 403 or as a GraphQL error naming the token's
    /// access. Another action, host or error: <paramref name="message"/> alone.
    /// </summary>
    public static string WithPermissionHint(string message, PrGeneralAction action, Exception error, HostingKind kind)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (action is not React react || kind != HostingKind.GitHub)
            return message;
        var refused = error is HostingError hosting && hosting.Kind switch
        {
            HostingErrorKind.Forbidden => true,
            HostingErrorKind.GraphQL => (hosting.Text ?? "").Contains("not accessible", StringComparison.OrdinalIgnoreCase)
                || (hosting.Text ?? "").Contains("permission", StringComparison.OrdinalIgnoreCase),
            _ => false,
        };
        if (!refused)
            return message;
        var permission = react.Target.Kind == HostedCommentKind.General ? "Issues" : "Pull requests";
        return message + (message.EndsWith('.') ? " " : ". ")
            + $"A fine-grained token needs the {permission} permission (read and write) to react to this comment.";
    }
}

/// <summary>The optimistic patches of a page's comments and threads (PRTimeline's data side; the page itself comes
/// with the page builder) and the role badges GitHub's comments say.</summary>
public static partial class PrTimeline
{
    /// <summary>GitHub's badge words for each author's <c>author_association</c> (the first said wins), by user id:
    /// "Owner", "Member", "Collaborator", "Contributor", "First-time contributor"; none for NONE, MANNEQUIN or an
    /// unknown value.</summary>
    public static Dictionary<long, string> AssociationRoles(IEnumerable<(HostedUser? User, string? Association)> said)
    {
        ArgumentNullException.ThrowIfNull(said);
        var roles = new Dictionary<long, string>();
        foreach (var (user, association) in said)
        {
            if (user is null || association is null || roles.ContainsKey(user.Id))
                continue;
            string? word = association switch
            {
                "OWNER" => "Owner",
                "MEMBER" => "Member",
                "COLLABORATOR" => "Collaborator",
                "CONTRIBUTOR" => "Contributor",
                "FIRST_TIME_CONTRIBUTOR" or "FIRST_TIMER" => "First-time contributor",
                _ => null,
            };
            if (word is not null)
                roles[user.Id] = word;
        }

        return roles;
    }

    /// <summary>
    /// <paramref name="comments"/> as they are once <paramref name="action"/> is done, for the optimistic page: a reply
    /// appended under its root, by <paramref name="viewer"/> (a copy of the root with the reply's values, id
    /// <paramref name="replyID"/>, dated <paramref name="now"/>), the root's <c>Resolved</c> flipped, a general
    /// comment's new body (as plain text until the reload brings the host's HTML), a general comment removed: a comment
    /// with replies stays as "This comment was deleted" where the host keeps it (<paramref name="keepsDeleted"/>:
    /// Bitbucket), the viewer's reaction toggled on a general comment (<see cref="Toggled"/>, in the order of the host's
    /// <paramref name="kinds"/>), or a general comment hidden or shown again.
    /// </summary>
    public static IReadOnlyList<HostedComment> Patched(
        IReadOnlyList<HostedComment> comments, PrGeneralAction action, HostedUser? viewer, long replyID,
        DateTimeOffset now, bool keepsDeleted = false, IReadOnlyList<string>? kinds = null)
    {
        ArgumentNullException.ThrowIfNull(comments);
        ArgumentNullException.ThrowIfNull(action);
        kinds ??= [];
        IReadOnlyList<HostedComment> Each(long id, Func<HostedComment, HostedComment> change) =>
            [.. comments.Select(comment => comment.Id == id ? change(comment) : comment)];
        switch (action)
        {
            case PrGeneralAction.Reply reply:
                return
                [
                    .. comments,
                    reply.Root with
                    {
                        Id = replyID,
                        User = viewer ?? new HostedUser(0, "you"),
                        Body = reply.Body,
                        BodyHTML = null,
                        HtmlURL = null,
                        CreatedAt = now,
                        UpdatedAt = null,
                        ParentID = reply.Root.Id,
                        Resolvable = null,
                        Resolved = null,
                        ResolvedBy = null,
                        ResolvedAt = null,
                        ViewerCanEdit = false,
                        ViewerCanDelete = false,
                        Reactions = [],
                    },
                ];
            case PrGeneralAction.Resolve resolve:
                // "Resolved just now by <viewer>" until the reload brings the host's.
                return Each(resolve.Root.Id, comment => comment with
                {
                    Resolved = resolve.Resolved,
                    ResolvedBy = resolve.Resolved ? viewer : null,
                    ResolvedAt = resolve.Resolved ? now : null,
                });
            case PrGeneralAction.Edit edit when edit.Target.Kind == HostedCommentKind.General && !edit.Target.IsDescription:
                return Each(edit.Target.Id, comment => comment with { Body = edit.Body, BodyHTML = null, UpdatedAt = now });
            case PrGeneralAction.Delete delete when delete.Target.Kind == HostedCommentKind.General:
                if (!keepsDeleted || !comments.Any(comment => comment.ParentID == delete.Target.Id))
                    return [.. comments.Where(comment => comment.Id != delete.Target.Id)];
                return Each(delete.Target.Id, comment => comment with
                {
                    Body = "This comment was deleted",
                    BodyHTML = null,
                    Resolvable = false,
                    ViewerCanEdit = false,
                    ViewerCanDelete = false,
                    Reactions = [],
                });
            case PrGeneralAction.React react when react.Target.Kind == HostedCommentKind.General:
                return Each(react.Target.Id, comment => comment with
                {
                    Reactions = Toggled(comment.Reactions, react.Kind, react.Add, kinds),
                });
            case PrGeneralAction.Hide hide when hide.Target.Kind == HostedCommentKind.General:
                // Who may hide it may show it again (the reload brings the host's rights).
                return Each(hide.Target.Id, comment => comment with
                {
                    IsMinimized = true,
                    MinimizedReason = PrHiddenReason.ReadBack(hide.Reason),
                    ViewerCanUnminimize = true,
                });
            case PrGeneralAction.Unhide unhide when unhide.Target.Kind == HostedCommentKind.General:
                return Each(unhide.Target.Id, comment => comment with
                {
                    IsMinimized = false,
                    MinimizedReason = null,
                    ViewerCanMinimize = true,
                });
            default:
                return comments;
        }
    }

    /// <summary><paramref name="reactions"/> with the viewer's <paramref name="kind"/> added (count + 1, highlighted; a
    /// new kind goes where the host's <paramref name="kinds"/> order puts it, one outside them last) or removed (count
    /// - 1, a chip at 0 gone). Already as asked: unchanged.</summary>
    public static IReadOnlyList<HostedReaction> Toggled(
        IReadOnlyList<HostedReaction> reactions, string kind, bool add, IReadOnlyList<string> kinds)
    {
        ArgumentNullException.ThrowIfNull(reactions);
        ArgumentNullException.ThrowIfNull(kinds);
        var list = reactions.ToList();
        var index = list.FindIndex(reaction => reaction.Kind == kind);
        if (index >= 0)
        {
            if (list[index].ViewerReacted == add)
                return reactions;
            var changed = list[index] with { Count = list[index].Count + (add ? 1 : -1), ViewerReacted = add };
            if (changed.Count <= 0)
                list.RemoveAt(index);
            else
                list[index] = changed;
        }
        else if (add)
        {
            int Rank(string name)
            {
                for (var rank = 0; rank < kinds.Count; rank++)
                {
                    if (kinds[rank] == name)
                        return rank;
                }

                return kinds.Count;
            }

            var at = list.FindIndex(reaction => Rank(reaction.Kind) > Rank(kind));
            list.Insert(at < 0 ? list.Count : at, new HostedReaction(kind, 1, true));
        }

        return list;
    }

    /// <summary>
    /// <paramref name="threads"/> as they are once an edit, delete, reaction or hide of a review comment is done, for
    /// the optimistic page: the comment's new body, or the comment removed (a thread left empty with it); a thread's
    /// first comment with replies stays without a body where the host keeps it (<paramref name="keepsDeleted"/>:
    /// Bitbucket); the viewer's reaction toggled (in the order of the host's <paramref name="kinds"/>). Any other action
    /// leaves them as they are.
    /// </summary>
    public static Loadable<PrThreads> Patched(
        Loadable<PrThreads> threads, PrGeneralAction action, bool keepsDeleted, IReadOnlyList<string>? kinds = null)
    {
        ArgumentNullException.ThrowIfNull(threads);
        ArgumentNullException.ThrowIfNull(action);
        if (threads.State != LoadableState.Loaded)
            return threads;
        kinds ??= [];
        static HostedReviewThread Each(HostedReviewThread thread, long id, Func<HostedReviewComment, HostedReviewComment> change) =>
            thread with { Comments = [.. thread.Comments.Select(comment => comment.Id == id ? change(comment) : comment)] };
        Func<HostedReviewThread, HostedReviewThread?> patch;
        switch (action)
        {
            case PrGeneralAction.Edit edit when edit.Target.Kind == HostedCommentKind.Review:
                patch = thread => Each(thread, edit.Target.Id, comment => comment with { Body = edit.Body, BodyHTML = null });
                break;
            case PrGeneralAction.Delete delete when delete.Target.Kind == HostedCommentKind.Review:
                patch = thread =>
                {
                    if (keepsDeleted && thread.Comments.Count > 1 && thread.Comments[0].Id == delete.Target.Id)
                    {
                        var first = thread.Comments[0] with
                        {
                            Body = null,
                            BodyHTML = null,
                            ViewerCanEdit = false,
                            ViewerCanDelete = false,
                        };
                        return thread with { Comments = [first, .. thread.Comments.Skip(1)] };
                    }

                    var kept = thread.Comments.Where(comment => comment.Id != delete.Target.Id).ToList();
                    return kept.Count == 0 ? null : thread with { Comments = kept };
                };
                break;
            case PrGeneralAction.React react when react.Target.Kind == HostedCommentKind.Review:
                patch = thread => Each(thread, react.Target.Id, comment => comment with
                {
                    Reactions = Toggled(comment.Reactions, react.Kind, react.Add, kinds),
                });
                break;
            case PrGeneralAction.Hide hide when hide.Target.Kind == HostedCommentKind.Review:
                patch = thread => Each(thread, hide.Target.Id, comment => comment with
                {
                    IsMinimized = true,
                    MinimizedReason = PrHiddenReason.ReadBack(hide.Reason),
                    ViewerCanUnminimize = true,
                });
                break;
            case PrGeneralAction.Unhide unhide when unhide.Target.Kind == HostedCommentKind.Review:
                patch = thread => Each(thread, unhide.Target.Id, comment => comment with
                {
                    IsMinimized = false,
                    MinimizedReason = null,
                    ViewerCanMinimize = true,
                });
                break;
            default:
                return threads;
        }

        return Loadable<PrThreads>.Loaded(threads.Value!.Mapped(patch, dropsEmptyReviews: true));
    }
}
